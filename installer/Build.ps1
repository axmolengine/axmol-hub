param(
    [string]$Runtime,
    [string]$Version,
    [string]$Channel,
    [string]$PackId,
    [string]$PackTitle,
    [string]$OutputDir,
    [string]$PublishDir,
    [switch]$PrereleaseBuild,
    [switch]$ReleaseAssetNames,
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')]
    [string]$SigningThumbprint,
    [ValidatePattern('\Ahttps?://[a-zA-Z0-9.-]+(?::[0-9]+)?(?:/[a-zA-Z0-9._~/-]*)?\z')]
    [string]$TimestampUrl,
    # Optional signtool.exe path for signing the final Windows NSIS installer; defaults to vpk's vendored signtool.exe.
    [string]$SignToolPath,
    # Optional path to the pinned NSIS bundle archive (forwarded to --prepare-packaging on Windows).
    [string]$NsisArchive,
    # Optional macOS code-signing identity (subject name, SHA-1, 'auto' for the best matching
    # code-signing identity in the login keychain, or '-' for ad-hoc bundle signing).
    # When omitted: local non-CI builds check HUB_MAC_SIGN_IDENTITY, then auto-select the best
    # keychain identity (Developer ID -> Simdsoft Limited -> first valid identity) and fall
    # back to ad-hoc ('-'); CI builds default to ad-hoc ('-') unless -MacSignIdentity is supplied.
    [string]$MacSignIdentity,
    # Optional macOS Developer ID Installer identity (subject name or SHA-1) for signing the .pkg.
    # When omitted on local non-CI builds with a Developer ID Application identity, auto-selects
    # the matching Developer ID Installer identity from the login keychain.
    [string]$MacSignInstallIdentity,
    # Optional keychain path passed to Velopack / codesign (used by CI temporary keychains).
    [string]$MacSignKeychain,
    # Optional notarytool keychain profile name (e.g. 'axmol-notary') for macOS notarization.
    [string]$MacNotaryProfile,
    # Optional Linux GPG signing key ID / fingerprint for creating a detached .asc signature on the .AppImage.
    # When omitted on local non-CI builds, checks HUB_LINUX_GPG_KEY_ID; otherwise Linux builds remain unsigned.
    [string]$LinuxGpgKeyId,
    # Optional GNUPGHOME directory containing the Linux GPG signing key (used by CI temporary keyrings).
    [string]$LinuxGpgHomeDir,
    # Optional passphrase for the Linux GPG signing key (passed to gpg via stdin, never on the command line).
    [string]$LinuxGpgPassphrase,
    # Delta packages presuppose the previous version's .nupkg already present in the output
    # directory at pack time. Publish.ps1 first fetches it with `vpk download github`, then
    # calls this script with -NoClean; the default still cleans, because releases.<channel>.json is a single index and leftover old versions would be pulled into the release content.
    [switch]$NoClean
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Runtime)) {
    $taskArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    $Runtime = if ($IsMacOS) {
        if ($taskArch -eq [System.Runtime.InteropServices.Architecture]::Arm64) { 'osx-arm64' } else { 'osx-x64' }
    } elseif ($IsLinux) {
        if ($taskArch -eq [System.Runtime.InteropServices.Architecture]::Arm64) { 'linux-arm64' } else { 'linux-x64' }
    } else {
        if ($taskArch -eq [System.Runtime.InteropServices.Architecture]::Arm64) { 'win-arm64' } else { 'win-x64' }
    }
}
if ([bool]$SigningThumbprint -ne [bool]$TimestampUrl) { throw 'Signing requires both -SigningThumbprint and -TimestampUrl.' }
if ($SigningThumbprint -and (-not $IsWindows -or $Runtime -notlike 'win-*')) { throw 'USB Token signing requires a Windows host and target.' }
if ($SigningThumbprint -and -not (Test-Path -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint")) {
    throw "Signing certificate $SigningThumbprint is not in the current user's Personal certificate store."
}
if (($LinuxGpgKeyId -or $LinuxGpgHomeDir -or $LinuxGpgPassphrase) -and (-not $IsLinux -or $Runtime -notlike 'linux-*')) {
    throw 'Linux GPG signing requires a Linux host and target (linux-*).'
}
if ($LinuxGpgHomeDir -and -not (Test-Path -LiteralPath $LinuxGpgHomeDir -PathType Container)) {
    throw "Linux GPG home directory does not exist: $LinuxGpgHomeDir"
}
. "$PSScriptRoot/AssetNames.ps1"
. "$PSScriptRoot/LinuxGpgSigning.ps1"
$taskRoot = (Resolve-Path "$PSScriptRoot/..").Path
$taskManifest = Get-Content -Raw -LiteralPath "$PSScriptRoot/packaging-manifest.json" | ConvertFrom-Json
$taskPack = $taskManifest.packages[0]
if (-not $PackId) { $PackId = $taskManifest.packId }
if (-not $PackTitle) {
    # One packTitle value decides three things, and all three must consistently show 'Axmol Hub':
    #   1) the installer exe's version resources ProductName / FileDescription (vpk writes them from the nuspec);
    #   2) the desktop / Start menu shortcut .lnk file names;
    #   3) the stable launcher stub file name at the install root ({packTitle}.exe, see WindowsPackCommandRunner).
    # The download name and the update payload name come from packId / assetPrefix (AssetNames.ps1), unrelated to packTitle,
    # so renaming here does not affect release asset naming.
    $PackTitle = 'Axmol Hub'
}

# Single source of the version: Directory.Build.props at the repo root (auto-imported by MSBuild, one value shared by five projects).
# The hand-copied HubVersion in the old .iss was removed along with Inno; this no longer reads the App project file either.
[xml]$taskProduct = Get-Content -LiteralPath "$taskRoot/Directory.Build.props"
if (-not $Version) {
    $Version = @($taskProduct.Project.PropertyGroup.Version) | Where-Object { $_ } | Select-Object -First 1
}
if (-not $Version) { throw 'Version was not supplied and could not be read from Directory.Build.props.' }
$taskCopyright = @($taskProduct.Project.PropertyGroup.Copyright) | Where-Object { $_ } | Select-Object -First 1
if ([string]::IsNullOrWhiteSpace($taskCopyright)) { $taskCopyright = 'Copyright (c) 2026 Simdsoft Limited' }
$taskCopyright = $taskCopyright.Replace([string][char]0x00A9, '(c)')

if (-not $Channel) {
    # channel uses the full RID (win-x64/osx-arm64/osx-x64/linux-x64): each architecture is an independent update stream,
    # the feed name releases.<rid>.json is naturally unique (fixes the two osx architectures colliding on one name), and the client looks up
    # releases.<channel>.json exactly by the installed package's channel, so the packaging side must name it identically.
    $Channel = $Runtime
}

# Pinned packager tools, installed inside the workspace: does not touch PATH, and does not reuse any tool on the system.
$taskVpk = Join-Path $taskRoot 'cache/packaging-tools/vpk/vpk.exe'
if (-not (Test-Path -LiteralPath $taskVpk)) { $taskVpk = Join-Path $taskRoot 'cache/packaging-tools/vpk/vpk' }
$taskVpkExpected = [regex]::Escape("Velopack CLI $($taskPack.version)")
$taskNeedVpk = (-not (Test-Path -LiteralPath $taskVpk)) -or ((& $taskVpk --help 2>&1 | Out-String) -notmatch $taskVpkExpected)
$taskMakeNsis = Join-Path $taskRoot 'cache/packaging-tools/nsis/makensis.exe'
$taskNeedNsis = $false
if ($Runtime -like 'win-*') {
    $taskNsisManifest = $taskManifest.nsis
    if (-not $taskNsisManifest) { throw 'Missing nsis tool entry in installer/packaging-manifest.json.' }
    $taskNsisReceiptPath = Join-Path $taskRoot 'cache/packaging-tools/nsis/.hub-install.json'
    $taskNeedNsis = $true
    if ((Test-Path -LiteralPath $taskMakeNsis -PathType Leaf) -and (Test-Path -LiteralPath $taskNsisReceiptPath -PathType Leaf)) {
        try {
            $taskNsisReceipt = Get-Content -Raw -LiteralPath $taskNsisReceiptPath | ConvertFrom-Json
            if ($taskNsisReceipt.Id -eq $taskNsisManifest.id -and
                $taskNsisReceipt.Version -eq $taskNsisManifest.version -and
                $taskNsisReceipt.Sha256 -ieq $taskNsisManifest.sha256) {
                $taskNeedNsis = $false
            }
        } catch {
            $taskNeedNsis = $true
        }
    }
}
if ($taskNeedVpk -or $taskNeedNsis) {
    Write-Host "Preparing pinned packaging tools (vpk $($taskPack.version))..."
    Push-Location -LiteralPath $taskRoot
    try {
        $taskPrepArgs = @('run', '--project', (Join-Path $taskRoot 'tests/AxmolHub.Checks'), '-c', 'Release', '--', (Join-Path $taskRoot 'cache/packaging-tools'), '--prepare-packaging')
        if (-not [string]::IsNullOrWhiteSpace($NsisArchive)) {
            $taskPrepArgs += @('--nsis-archive', $NsisArchive)
        }
        & dotnet @taskPrepArgs
        if ($LASTEXITCODE -ne 0) { throw "Failed to prepare pinned packaging tools." }
    }
    finally {
        Pop-Location
    }
    $taskVpk = Join-Path $taskRoot 'cache/packaging-tools/vpk/vpk.exe'
    if (-not (Test-Path -LiteralPath $taskVpk)) { $taskVpk = Join-Path $taskRoot 'cache/packaging-tools/vpk/vpk' }
}
if (-not (Test-Path -LiteralPath $taskVpk)) { throw "Prepare the pinned Velopack CLI $($taskPack.version) first: dotnet run --project tests/AxmolHub.Checks -- cache/packaging-tools --prepare-packaging" }
if ((& $taskVpk --help 2>&1 | Out-String) -notmatch $taskVpkExpected) { throw "The workspace Velopack CLI is not the pinned $($taskPack.version)." }
if ($Runtime -like 'win-*' -and -not (Test-Path -LiteralPath $taskMakeNsis -PathType Leaf)) {
    throw "Prepare the pinned NSIS $($taskManifest.nsis.version) tool first: dotnet run --project tests/AxmolHub.Checks -- cache/packaging-tools --prepare-packaging"
}

# All three platforms run `vpk pack` on their native runner: Windows yields Setup.exe, macOS yields .pkg,
# Linux yields .AppImage. Velopack's osx/linux packaging runners depend on platform tools (pkgbuild/codesign,
# mksquashfs) and cannot cross-pack from Windows, so no platform guard is set here anymore.

$taskPublish = if ($PublishDir) { $PublishDir } else { Join-Path $taskRoot "artifacts/app/$Runtime" }
$taskOutput = if ($OutputDir) { $OutputDir } else { Join-Path $taskRoot "artifacts/releases/$Runtime" }
if ($NoClean) {
    # The previous version's .nupkg already in the directory must stay: vpk uses it to generate the delta and merges the previous version into the feed.
    # Only safe when Publish.ps1 has run `vpk download github` beforehand.
    New-Item -ItemType Directory -Force -Path $taskOutput | Out-Null
} else {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $taskOutput
}
# The publish directory is only overwritten, never cleaned by publish: files with stale names or abnormal size
# (old exe names, huge native PDBs) survive publish, get swept into the package by vpk, and cause bloated or stale-named packages. Wipe the
# directory before every pack — this cures the "overwrite only, never clean" relapse; no manual deletion of artifacts/app is needed after a rename or a native dependency upgrade.
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $taskPublish
$taskIsPrereleaseBuild = $PrereleaseBuild -or $Version.StartsWith('0.', [StringComparison]::Ordinal) -or $Version.Contains('-')
$taskPrereleaseValue = $taskIsPrereleaseBuild.ToString().ToLowerInvariant()
dotnet publish "$taskRoot/src/AxmolHub/AxmolHub.csproj" -c Release -r $Runtime --self-contained true -o $taskPublish "-p:Version=$Version" "-p:HubIsPrereleaseBuild=$taskPrereleaseValue"
if ($LASTEXITCODE -ne 0) { throw 'Hub publish failed.' }

# Local packages may omit deployment IDs; release CI must never ship a half-configured provider.
& "$PSScriptRoot/Set-ProviderAppIds.ps1" -PublishDir $taskPublish -RequireAll:($env:CI -in @('true', '1') -or $env:GITHUB_ACTIONS -eq 'true')

# When a publish has to rewrite packages.lock.json — a package version changed, or the file is not there — a
# restore carrying a RID writes only the base node plus that RID. Measured: 2 nodes out against the 5 this
# tracked file carries. Repair the full shape here, before vpk pack and the guards below can fail, so a run
# that did bump a package cannot leave a pruned lock to be committed by accident. On an ordinary run the lock
# is up to date, this restore changes nothing, and it costs about a fifth of a second. A warning and not a
# throw: an offline machine must still finish the package it has already published.
# Three alternatives deliberately not taken: turning generation off for this publish (a lock file is consumed
# whether or not it is written, so that silently freezes the one pin that matters); snapshot and restore it
# around the publish (that reverts legitimate updates too, leaving the artifact and its lock disagreeing); a
# RID-less restore first and then a publish without restore (the self-contained runtime pack is an implicit
# package reference that only a restore carrying a RID injects, so it fails).
dotnet restore "$taskRoot/src/AxmolHub/AxmolHub.csproj"
if ($LASTEXITCODE -ne 0) {
    Write-Warning "RID-less restore failed: src/AxmolHub/packages.lock.json may be pruned to net8.0 and net8.0/$Runtime. Run 'dotnet restore src/AxmolHub/AxmolHub.csproj' before committing."
}

# Icon format per platform: Windows uses a multi-size ICO, macOS requires ICNS (.app bundle icon), Linux uses a single-size PNG.
# Linux takes 512 rather than the 1254 original: vpk writes this one file as .DirIcon, {packId}.png at the AppDir root, and
# usr/share/icons/hicolor/scalable/apps/{packId}.png (LinuxPackCommandRunner.PreprocessPackDir),
# all three are icons meant to be scaled down; the original would just waste package size. Both PNG sizes are generated by installer/Build-Icon.ps1.
$taskIcon = Join-Path $taskRoot 'src/AxmolHub/Assets/hub-icon-512.png'
if ($Runtime -like 'win-*') { $taskIcon = Join-Path $taskRoot 'src/AxmolHub/Assets/hub-icon.ico' }
if ($Runtime -like 'osx-*') { $taskIcon = Join-Path $taskRoot 'src/AxmolHub/Assets/hub-icon.icns' }

# Main executable name per platform: the Windows build carries .exe, macOS/Linux use Avalonia's suffix-less executable of the same name.
# The argument is --mainExe on all three platforms (the cross-platform flag of official vpk 1.2.x; the --exeName
# seen in the master source is an unreleased new name that does not exist in 1.2.161). The macOS entry point actually comes from the .app's Info.plist,
# Linux from the generated .desktop; --mainExe is accepted on all three platforms.
$taskMainExe = 'AxmolHub.exe'
if ($Runtime -like 'osx-*' -or $Runtime -like 'linux-*') { $taskMainExe = 'AxmolHub' }

$taskArguments = @(
    '--skip-updates', 'pack',
    '--packId', $PackId,
    '--packVersion', $Version,
    '--packDir', $taskPublish,
    '--packTitle', $PackTitle,
    '--packAuthors', 'Simdsoft Limited',
    '--icon', $taskIcon,
    '--outputDir', $taskOutput,
    '--channel', $Channel,
    '--runtime', $Runtime,
    '--mainExe', $taskMainExe
)
# Only --shortcuts is Windows/Inno-specific (only Velopack.Packaging.Windows.dll has it);
# passing it to the Linux/macOS vpk errors with "Unrecognized command or argument" and also messes up the parsing that follows.
if ($Runtime -like 'win-*') {
    # Windows skips vpk's Setup.exe (--noInst; vpk disallows combining --noInst with --noPortable,
    # so the unused *-Portable.zip is deleted right after packing): NSIS compiles the user-facing
    # installer directly from the signed Velopack layout inside full.nupkg so users can choose the install
    # folder on first install, while Velopack still owns in-app full/delta updates and Update.exe uninstall.
    # Keep --shortcuts so sq.version preserves shortcutLocations for Update.exe apply/uninstall.
    $taskArguments += @('--noInst', '--shortcuts', 'Desktop,StartMenuRoot')
    if ($SigningThumbprint) {
        # vpk signs the staged payload binaries (AxmolHub.exe, ExecutionStub, Squirrel.exe, DLLs) before
        # packing full.nupkg/delta.nupkg. The final NSIS installer .exe is signed with signtool below.
        # The token middleware prompts in the release operator's Windows session; no PIN is passed.
        $taskArguments += @('--signParams', "/sha1 $SigningThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256")
    }
}
if ($Runtime -like 'linux-*') {
    # vpk's generated desktop entry defaults Categories to Utility, so the app grid files Hub under system tools.
    # This .desktop only lives inside the AppDir (Velopack's runtime library does no Linux menu integration);
    # the one actually installed into ~/.local/share/applications is written by the app itself, see Services/LinuxDesktopIdentity.
    $taskArguments += @('--categories', 'Development;Utility')
}
$taskMacPlist = $null
if ($Runtime -like 'osx-*') {
    $taskIsCi = $env:CI -in @('true', '1') -or $env:GITHUB_ACTIONS -eq 'true'
    $taskMacSignIdentity = $MacSignIdentity
    if ([string]::IsNullOrWhiteSpace($taskMacSignIdentity) -and -not $taskIsCi -and -not [string]::IsNullOrWhiteSpace($env:HUB_MAC_SIGN_IDENTITY)) {
        $taskMacSignIdentity = $env:HUB_MAC_SIGN_IDENTITY.Trim()
    }
    $taskExplicitAuto = $taskMacSignIdentity -eq 'auto'
    if ($taskExplicitAuto -or ([string]::IsNullOrWhiteSpace($taskMacSignIdentity) -and -not $taskIsCi)) {
        # Prefer Developer ID, then the dedicated self-signed project identity (even if untrusted in keychain),
        # then the first valid code-signing identity (e.g. Apple Development).
        $taskValidIds = @(
            & /usr/bin/security find-identity -v -p codesigning |
                Select-String -Pattern '^\s*\d+\)\s+[0-9A-Fa-f]{40}\s+"([^"]+)"' |
                ForEach-Object { [regex]::Match($_.Line, '"([^"]+)"').Groups[1].Value }
        )
        $taskAllIds = @(
            & /usr/bin/security find-identity -p codesigning |
                Select-String -Pattern '^\s*\d+\)\s+[0-9A-Fa-f]{40}\s+"([^"]+)"' |
                ForEach-Object { [regex]::Match($_.Line, '"([^"]+)"').Groups[1].Value }
        )
        $taskPicked = ($taskValidIds | Where-Object { $_ -like 'Developer ID Application:*' } | Select-Object -First 1)
        if (-not $taskPicked) { $taskPicked = ($taskAllIds | Where-Object { $_ -eq 'Simdsoft Limited' } | Select-Object -First 1) }
        if (-not $taskPicked) { $taskPicked = ($taskValidIds | Select-Object -First 1) }

        if ($taskPicked) {
            $taskMacSignIdentity = $taskPicked
        }
        elseif ($taskExplicitAuto) {
            throw 'No code-signing identity found in the login keychain. Run pwsh installer/New-MacSelfSignedCert.ps1 -ImportToLoginKeychain, or pass -MacSignIdentity - for ad-hoc signing.'
        }
        else {
            # No signing certificate in the local keychain; fall back to ad-hoc bundle signing so Info.plist
            # and CFBundleIdentifier are still bound into the code signature (required by macOS notifications).
            $taskMacSignIdentity = '-'
        }
    }
    elseif ([string]::IsNullOrWhiteSpace($taskMacSignIdentity)) {
        # CI builds without a configured signing certificate fall back to ad-hoc bundle signing so Info.plist
        # and CFBundleIdentifier are bound in both the .pkg installer and the .nupkg update payload.
        $taskMacSignIdentity = '-'
    }

    # The same custom plist goes into both the installer and Velopack's update payload. Editing only the .pkg after
    # `vpk pack` leaves the .nupkg used by in-app updates without the URL scheme.
    # The bundle id is macOS's identity for this app: TCC (screen recording / accessibility), notification
    # authorization and the LaunchServices registration of the axmolhub:// scheme are all keyed by it. $PackId is
    # Velopack's install/update identity instead, and the two are deliberately not derived from each other —
    # deriving this one from $PackId produced com.Simdsoft_Limited.dev.axmol.hubapp, a company prefix in front of
    # an id that is already reverse-DNS, with an underscore and capitals Apple's rules do not cover. Changing this
    # value costs every user one re-grant in System Settings; changing $PackId would cut existing installs off
    # from updates, which is exactly why the two live apart.
    $taskMacBundleId = 'dev.axmol.hub'
    $taskMacPlist = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-' + [Guid]::NewGuid().ToString('N') + '.plist')
    $taskPlistContents = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'HubMacInfo.plist')
    $taskPlistContents = $taskPlistContents.Replace('__PACK_TITLE__', [System.Security.SecurityElement]::Escape($PackTitle))
    $taskPlistContents = $taskPlistContents.Replace('__BUNDLE_ID__', [System.Security.SecurityElement]::Escape($taskMacBundleId))
    $taskPlistContents = $taskPlistContents.Replace('__VERSION__', [System.Security.SecurityElement]::Escape($Version))
    $taskPlistContents = $taskPlistContents.Replace('__SHORT_VERSION__', [System.Security.SecurityElement]::Escape($Version + '.0'))
    [IO.File]::WriteAllText($taskMacPlist, $taskPlistContents, [Text.UTF8Encoding]::new($false))
    # --plist only. vpk treats --bundleId and --plist as alternatives for the same slot (the bundle identity it writes
    # into Info.plist) and aborts with "Cannot use 'bundleId' and 'plist' options together, please choose one." before
    # packing anything. The plist is the one we need, so the identity travels in it as __BUNDLE_ID__ above.
    $taskArguments += @('--plist', $taskMacPlist)

    $taskMacSignInstallIdentity = $MacSignInstallIdentity
    if ([string]::IsNullOrWhiteSpace($taskMacSignInstallIdentity) -and -not $taskIsCi -and -not [string]::IsNullOrWhiteSpace($env:HUB_MAC_SIGN_INSTALL_IDENTITY)) {
        $taskMacSignInstallIdentity = $env:HUB_MAC_SIGN_INSTALL_IDENTITY.Trim()
    }
    if ($taskMacSignInstallIdentity -eq 'auto' -or ([string]::IsNullOrWhiteSpace($taskMacSignInstallIdentity) -and ($taskExplicitAuto -or -not $taskIsCi) -and $taskMacSignIdentity -like 'Developer ID Application:*')) {
        $taskValidBasicIds = @(
            & /usr/bin/security find-identity -v -p basic |
                Select-String -Pattern '^\s*\d+\)\s+[0-9A-Fa-f]{40}\s+"([^"]+)"' |
                ForEach-Object { [regex]::Match($_.Line, '"([^"]+)"').Groups[1].Value }
        )
        $taskPickedInstaller = ($taskValidBasicIds | Where-Object { $_ -like 'Developer ID Installer:*' } | Select-Object -First 1)
        $taskMacSignInstallIdentity = if ($taskPickedInstaller) { $taskPickedInstaller } else { '' }
    }

    $taskMacNotaryProfile = $MacNotaryProfile
    if ([string]::IsNullOrWhiteSpace($taskMacNotaryProfile) -and -not $taskIsCi -and -not [string]::IsNullOrWhiteSpace($env:HUB_MAC_NOTARY_PROFILE)) {
        $taskMacNotaryProfile = $env:HUB_MAC_NOTARY_PROFILE.Trim()
    }

    # Sign directly inside vpk pack with .NET JIT entitlements for all identities (Developer ID, Apple Development,
    # self-signed project certificate, or ad-hoc '-'), so the .dmg drag-and-drop bundle, .nupkg update payloads,
    # and the portable zip all share the exact same application identity and designated requirement.
    # Use --noInst to skip .pkg generation: .pkg installs into /Applications as root:wheel, which forces Velopack
    # in-app updates to invoke osascript admin elevation; shipping a signed + notarized .dmg lets users drag the
    # app into /Applications as their own user so subsequent Velopack updates stay completely silent.
    $taskMacEntitlements = Join-Path $PSScriptRoot 'HubMacEntitlements.entitlements'
    $taskArguments += @('--noInst', '--signAppIdentity', $taskMacSignIdentity, '--signEntitlements', $taskMacEntitlements)
    if (-not [string]::IsNullOrWhiteSpace($MacSignKeychain)) {
        $taskArguments += @('--keychain', $MacSignKeychain)
    }
    if (-not [string]::IsNullOrWhiteSpace($taskMacNotaryProfile)) {
        $taskArguments += @('--notaryProfile', $taskMacNotaryProfile)
    }
    Write-Host "macOS app signing identity: $taskMacSignIdentity"
    if (-not [string]::IsNullOrWhiteSpace($taskMacNotaryProfile)) {
        Write-Host "macOS notary profile: $taskMacNotaryProfile"
    }
}
try {
    & $taskVpk @taskArguments
    if ($LASTEXITCODE -ne 0) { throw 'Velopack packaging failed.' }
}
finally {
    if ($taskMacPlist -and (Test-Path -LiteralPath $taskMacPlist)) {
        Remove-Item -LiteralPath $taskMacPlist -Force
    }
}
if ($Runtime -like 'win-*') {
    # Remove vpk's unused portable bundle so Windows outputs only the NSIS installer and update payloads.
    Get-ChildItem -LiteralPath $taskOutput -File -Filter '*-Portable.zip' | Remove-Item -Force
    $taskFullUpdatePackage = Join-Path $taskOutput "$PackId-$Version-$Channel-full.nupkg"
    if (-not (Test-Path -LiteralPath $taskFullUpdatePackage)) {
        $taskFullUpdatePackage = Join-Path $taskOutput "$PackId-$Version-full.nupkg"
    }
    if (-not (Test-Path -LiteralPath $taskFullUpdatePackage)) {
        throw "Velopack did not produce the Windows full update package for $PackId $Version ($Channel)."
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $taskNsisStage = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-nsis-stage-' + [Guid]::NewGuid().ToString('N'))
    $taskNsisEulaDir = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-nsis-eula-' + [Guid]::NewGuid().ToString('N'))
    $taskNsisCurrent = Join-Path $taskNsisStage 'current'
    New-Item -ItemType Directory -Force -Path $taskNsisCurrent | Out-Null
    try {
        $taskStubEntryName = "${PackTitle}_ExecutionStub.exe"
        $taskNuspecEntry = $null
        $taskZip = [IO.Compression.ZipFile]::OpenRead($taskFullUpdatePackage)
        try {
            foreach ($entry in $taskZip.Entries) {
                $normalized = $entry.FullName.Replace('\', '/')
                if ($normalized.EndsWith('/')) { continue }
                if (-not $normalized.Contains('/') -and $normalized -like '*.nuspec') {
                    $taskNuspecEntry = $entry
                    continue
                }
                if (-not $normalized.StartsWith('lib/app/', [StringComparison]::OrdinalIgnoreCase)) { continue }
                $relative = $normalized.Substring('lib/app/'.Length)
                if ([string]::IsNullOrWhiteSpace($relative)) { continue }
                if ($relative -ieq 'Squirrel.exe') {
                    $dest = Join-Path $taskNsisStage 'Update.exe'
                } elseif ($relative -ieq $taskStubEntryName) {
                    $dest = Join-Path $taskNsisStage ($PackTitle + '.exe')
                } else {
                    $dest = Join-Path $taskNsisCurrent ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
                }
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dest) | Out-Null
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
            }
            $taskSqVersion = Join-Path $taskNsisCurrent 'sq.version'
            if (-not (Test-Path -LiteralPath $taskSqVersion -PathType Leaf)) {
                if (-not $taskNuspecEntry) { throw "Missing sq.version and nuspec in $taskFullUpdatePackage." }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($taskNuspecEntry, $taskSqVersion, $true)
            }
        }
        finally {
            $taskZip.Dispose()
        }

        foreach ($required in @(
            (Join-Path $taskNsisStage 'Update.exe'),
            (Join-Path $taskNsisStage ($PackTitle + '.exe')),
            (Join-Path $taskNsisCurrent $taskMainExe),
            (Join-Path $taskNsisCurrent 'sq.version')
        )) {
            if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
                throw "Staged Velopack payload is missing required file: $required"
            }
        }

        $taskStageBytes = (Get-ChildItem -LiteralPath $taskNsisStage -Recurse -File | Measure-Object -Property Length -Sum).Sum
        $taskEstimatedSizeKb = [Math]::Max(1, [int][Math]::Ceiling([double]$taskStageBytes / 1024.0))
        $taskInstallDate = (Get-Date).ToString('yyyyMMdd')
        $taskNumericVersion = ($Version -split '-', 2)[0]
        $taskVersionParts = @($taskNumericVersion.Split('.') | Where-Object { $_ -match '^\d+$' })
        while ($taskVersionParts.Count -lt 4) { $taskVersionParts += '0' }
        $taskViVersion = ($taskVersionParts[0..3] -join '.')

        & "$PSScriptRoot/Build-Eula.ps1" -SourceDir (Join-Path $PSScriptRoot 'eula') -OutputDir $taskNsisEulaDir

        $taskNsisOutput = Join-Path $taskOutput "$PackId-$Channel-Setup.exe"
        if (Test-Path -LiteralPath $taskNsisOutput) { Remove-Item -LiteralPath $taskNsisOutput -Force }
        $taskNsiScript = Join-Path $PSScriptRoot 'AxmolHub.nsi'
        $taskNsisArgs = @(
            '/INPUTCHARSET', 'UTF8',
            '/V3',
            "/DPACK_ID=$PackId",
            "/DPACK_TITLE=$PackTitle",
            "/DPACK_VERSION=$Version",
            "/DTARGET_RID=$Runtime",
            "/DVI_VERSION=$taskViVersion",
            '/DPACK_AUTHORS=Simdsoft Limited',
            "/DLEGAL_COPYRIGHT=$taskCopyright",
            "/DMAIN_EXE=$taskMainExe",
            "/DSTAGE_DIR=$taskNsisStage",
            "/DEULA_DIR=$taskNsisEulaDir",
            "/DAPP_ICON=$taskIcon",
            "/DOUT_FILE=$taskNsisOutput",
            "/DESTIMATED_SIZE_KB=$taskEstimatedSizeKb",
            "/DINSTALL_DATE=$taskInstallDate",
            $taskNsiScript
        )
        & $taskMakeNsis @taskNsisArgs
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $taskNsisOutput -PathType Leaf)) {
            throw "NSIS installer build failed (exit $LASTEXITCODE)."
        }

        if ($SigningThumbprint) {
            $taskResolvedSignTool = $SignToolPath
            if ([string]::IsNullOrWhiteSpace($taskResolvedSignTool)) {
                $taskVendoredSignTool = Join-Path $taskRoot "cache/packaging-tools/vpk/.store/vpk/$($taskPack.version)/vpk/$($taskPack.version)/vendor/signing/signtool.exe"
                if (Test-Path -LiteralPath $taskVendoredSignTool -PathType Leaf) {
                    $taskResolvedSignTool = $taskVendoredSignTool
                } else {
                    $taskSignCmd = Get-Command 'signtool.exe' -CommandType Application -ErrorAction SilentlyContinue
                    if ($taskSignCmd) { $taskResolvedSignTool = $taskSignCmd.Source }
                }
            }
            if ([string]::IsNullOrWhiteSpace($taskResolvedSignTool) -or -not (Test-Path -LiteralPath $taskResolvedSignTool -PathType Leaf)) {
                throw 'Could not locate signtool.exe to sign the Windows NSIS installer. Pass -SignToolPath.'
            }
            & $taskResolvedSignTool sign /sha1 $SigningThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $taskNsisOutput
            if ($LASTEXITCODE -ne 0) { throw "SignTool failed to sign Windows NSIS installer (exit $LASTEXITCODE)." }
        }
    }
    finally {
        if (Test-Path -LiteralPath $taskNsisStage) { Remove-Item -LiteralPath $taskNsisStage -Recurse -Force }
        if (Test-Path -LiteralPath $taskNsisEulaDir) { Remove-Item -LiteralPath $taskNsisEulaDir -Recurse -Force }
    }
}
if ($Runtime -like 'osx-*') {
    $taskFullUpdatePackage = Join-Path $taskOutput "$PackId-$Version-$Channel-full.nupkg"
    if (-not (Test-Path -LiteralPath $taskFullUpdatePackage)) {
        $taskFullUpdatePackage = Join-Path $taskOutput "$PackId-$Version-full.nupkg"
    }
    if (-not (Test-Path -LiteralPath $taskFullUpdatePackage)) {
        throw "Velopack did not produce the macOS full update package for $PackId $Version ($Channel)."
    }
    & "$PSScriptRoot/Test-MacUpdatePackage.ps1" -PackagePath $taskFullUpdatePackage

    # Build a signed (+ notarized when configured) drag-and-drop .dmg from the signed/notarized .app inside
    # Velopack's Portable zip so users own /Applications/Axmol Hub.app after dragging it in.
    $taskPortableZips = @(Get-ChildItem -LiteralPath $taskOutput -File -Filter '*-Portable.zip')
    if ($taskPortableZips.Count -ne 1) {
        throw "Expected exactly one macOS portable zip in $taskOutput, found $($taskPortableZips.Count)."
    }
    $taskDmgStage = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-dmg-stage-' + [Guid]::NewGuid().ToString('N'))
    $taskDmgRawPath = Join-Path $taskOutput "$PackId-$Channel.dmg"
    New-Item -ItemType Directory -Force -Path $taskDmgStage | Out-Null
    try {
        # Use ditto (not Expand-Archive) to preserve symlinks, executable bits, code signatures, and stapled tickets.
        & /usr/bin/ditto -x -k $taskPortableZips[0].FullName $taskDmgStage
        if ($LASTEXITCODE -ne 0) { throw "Failed to extract macOS portable zip: $($taskPortableZips[0].FullName)" }
        $taskAppBundles = @(Get-ChildItem -LiteralPath $taskDmgStage -Directory -Filter '*.app')
        if ($taskAppBundles.Count -ne 1) {
            throw "Expected exactly one .app bundle in $($taskPortableZips[0].Name), found $($taskAppBundles.Count)."
        }
        & /bin/ln -s '/Applications' (Join-Path $taskDmgStage 'Applications')
        if ($LASTEXITCODE -ne 0) { throw 'Failed to create Applications symlink in DMG staging directory.' }

        if (Test-Path -LiteralPath $taskDmgRawPath) { Remove-Item -LiteralPath $taskDmgRawPath -Force }
        & /usr/bin/hdiutil create -volname $PackTitle -srcfolder $taskDmgStage -ov -format ULMO $taskDmgRawPath
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $taskDmgRawPath)) {
            throw "hdiutil failed to create macOS disk image at $taskDmgRawPath."
        }
    }
    finally {
        if (Test-Path -LiteralPath $taskDmgStage) { Remove-Item -LiteralPath $taskDmgStage -Recurse -Force }
    }

    if ($taskMacSignIdentity -ne '-') {
        $taskDmgSignArgs = @('--force', '--sign', $taskMacSignIdentity)
        if ($taskMacSignIdentity -like 'Developer ID Application:*') {
            $taskDmgSignArgs += '--timestamp'
        } else {
            $taskDmgSignArgs += '--timestamp=none'
        }
        if (-not [string]::IsNullOrWhiteSpace($MacSignKeychain)) {
            $taskDmgSignArgs += @('--keychain', $MacSignKeychain)
        }
        $taskDmgSignArgs += $taskDmgRawPath
        & /usr/bin/codesign @taskDmgSignArgs
        if ($LASTEXITCODE -ne 0) { throw "codesign failed to sign macOS disk image: $taskDmgRawPath." }
    }

    if (-not [string]::IsNullOrWhiteSpace($taskMacNotaryProfile)) {
        Write-Host "Notarizing macOS disk image: $taskDmgRawPath"
        $taskNotaryArgs = @('notarytool', 'submit', $taskDmgRawPath, '--keychain-profile', $taskMacNotaryProfile, '--wait')
        if (-not [string]::IsNullOrWhiteSpace($MacSignKeychain)) {
            $taskNotaryArgs += @('--keychain', $MacSignKeychain)
        }
        & /usr/bin/xcrun @taskNotaryArgs
        if ($LASTEXITCODE -ne 0) { throw "notarytool failed to notarize macOS disk image: $taskDmgRawPath." }
        & /usr/bin/xcrun stapler staple $taskDmgRawPath
        if ($LASTEXITCODE -ne 0) { throw "stapler failed to staple macOS disk image: $taskDmgRawPath." }
        & /usr/bin/xcrun stapler validate $taskDmgRawPath
        if ($LASTEXITCODE -ne 0) { throw "stapler validation failed for macOS disk image: $taskDmgRawPath." }
    }

    & "$PSScriptRoot/Test-MacPackage.ps1" -PackagePath $taskDmgRawPath
}

# The artifact users download directly is renamed; the rule lives in one place, installer/AssetNames.ps1 — Publish.ps1 and
# Publish-All.ps1 look this file up by the same name, so writing the rule out twice means "rename in one place, release job red in the other".
# vpk's native names are {packId}-{channel}-Setup.exe / {packId}-{channel}.dmg / {packId}-{channel}-Portable etc. —
# they carry neither the version nor the architecture; on the GitHub Release page versions can only be told apart by the release title,
# while same-named files recur in every release. Rename only this one file: auto-update reads releases.<channel>.json
# and the .nupkg entries it references, independent of what the downloaded file is called (measured: releases.linux-x64.json holds only nupkgs, the AppImage
# is not in the update source at all). Side effect: assets.<channel>.json still records vpk's native names —
# that is `vpk upload`'s upload manifest, and this project lists its own files with gh release upload, so it is never consumed.
# Installer picked per platform: Windows is *-Setup.exe, macOS is *.dmg, Linux is *.AppImage.
$taskSetup = switch -Wildcard ($Runtime) {
    'win-*'   { @(Get-ChildItem -LiteralPath $taskOutput -File -Filter '*-Setup.exe') }
    'osx-*'   { @(Get-ChildItem -LiteralPath $taskOutput -File -Filter '*.dmg') }
    default   { @(Get-ChildItem -LiteralPath $taskOutput -File -Filter '*.AppImage') }
}
if ($taskSetup.Count -ne 1) { throw "Expected exactly one installer in $taskOutput for $Runtime, found $($taskSetup.Count)." }
$taskSetupName = Get-HubAssetName -AssetPrefix $taskManifest.assetPrefix -Version $Version -Runtime $Runtime `
    -Extension $taskSetup[0].Extension -ReleaseAssetNames:$ReleaseAssetNames
$taskRenamedSetupPath = Join-Path $taskOutput $taskSetupName
Move-Item -LiteralPath $taskSetup[0].FullName -Destination $taskRenamedSetupPath -Force

# Write checksums only for the artifacts users download directly; .nupkg is the update payload, referenced by releases.<channel>.json.
$taskAssets = @(Get-ChildItem -LiteralPath $taskOutput -File | Where-Object {
    $_.Extension -in @('.exe', '.zip', '.pkg', '.dmg') -or $_.Name -like '*.AppImage'
})
if (-not $taskAssets) { throw "No user-facing release asset was produced in $taskOutput." }
foreach ($taskAsset in $taskAssets) {
    $taskHash = Get-FileHash -Algorithm SHA256 -LiteralPath $taskAsset.FullName
    Set-Content -Encoding ASCII -LiteralPath ($taskAsset.FullName + '.sha256') -Value ($taskHash.Hash.ToLowerInvariant() + '  ' + $taskAsset.Name)
    $taskHash | Format-List Path, Hash
}

if ($Runtime -like 'linux-*') {
    $taskIsCi = $env:CI -in @('true', '1') -or $env:GITHUB_ACTIONS -eq 'true'
    $taskLinuxGpgKeyId = $LinuxGpgKeyId
    if ([string]::IsNullOrWhiteSpace($taskLinuxGpgKeyId) -and -not $taskIsCi -and -not [string]::IsNullOrWhiteSpace($env:HUB_LINUX_GPG_KEY_ID)) {
        $taskLinuxGpgKeyId = $env:HUB_LINUX_GPG_KEY_ID.Trim()
    }
    if (-not [string]::IsNullOrWhiteSpace($taskLinuxGpgKeyId)) {
        $taskBatchSigning = $taskIsCi -or -not [string]::IsNullOrWhiteSpace($LinuxGpgHomeDir) -or -not [string]::IsNullOrEmpty($LinuxGpgPassphrase)
        $taskLinuxSigPath = New-LinuxDetachedSignature -FilePath $taskRenamedSetupPath -KeyId $taskLinuxGpgKeyId `
            -HomeDir $LinuxGpgHomeDir -Passphrase $LinuxGpgPassphrase -Batch:$taskBatchSigning
        & "$PSScriptRoot/Test-LinuxPackageSignature.ps1" -PackagePath $taskRenamedSetupPath -SignaturePath $taskLinuxSigPath `
            -GpgHomeDir $LinuxGpgHomeDir -ExpectedFingerprint $taskLinuxGpgKeyId
    }
}
