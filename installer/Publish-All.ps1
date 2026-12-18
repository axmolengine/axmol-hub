# Merge and upload all platforms' artifacts under one tag into the same GitHub Release.
# Supports two modes:
#   1) Pre-built artifacts (invoked by dist.yml in CI):
#      ./installer/Publish-All.ps1 -Version 0.2.1 -ArtifactDir ./downloaded `
#        -TargetCommit <sha> -NotesFile ./release-notes.md
#   2) Local signed release (run from a clean checkout of the release commit on the Windows signing host):
#      ./installer/Publish-All.ps1 -BuildRunId <runId> -Commit <sha> `
#        -SigningThumbprint <sha1> -TimestampUrl <url> -SignToolPath <signtool.exe>
[CmdletBinding(DefaultParameterSetName = 'Artifacts')]
param(
    [Parameter(ParameterSetName = 'Artifacts')]
    [string]$Version,
    [string]$RepoUrl = 'https://github.com/axmolengine/axmol-hub',
    [Parameter(ParameterSetName = 'Artifacts', Mandatory)]
    [string]$ArtifactDir,
    [Parameter(ParameterSetName = 'Artifacts')]
    [string]$TargetCommit,
    [Parameter(ParameterSetName = 'Artifacts')]
    [string]$NotesFile,
    [Parameter(ParameterSetName = 'Artifacts')]
    [switch]$RequireLinuxSignature,
    [Parameter(ParameterSetName = 'Artifacts')]
    [switch]$Prerelease,
    [Parameter(ParameterSetName = 'SignedRun', Mandatory)]
    [ValidateRange(1, [long]::MaxValue)]
    [long]$BuildRunId,
    [Parameter(ParameterSetName = 'SignedRun', Mandatory)]
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')]
    [string]$Commit,
    [Parameter(ParameterSetName = 'SignedRun', Mandatory)]
    [ValidatePattern('\A[0-9a-fA-F]{40}\z')]
    [string]$SigningThumbprint,
    [Parameter(ParameterSetName = 'SignedRun', Mandatory)]
    [ValidatePattern('\Ahttps?://[a-zA-Z0-9.-]+(?::[0-9]+)?(?:/[a-zA-Z0-9._~/-]*)?\z')]
    [string]$TimestampUrl,
    [Parameter(ParameterSetName = 'SignedRun', Mandatory)]
    [string]$SignToolPath,
    [string]$LinuxPublicKeyPath = ''
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/GitHubRelease.ps1"
. "$PSScriptRoot/AssetNames.ps1"
. "$PSScriptRoot/LinuxGpgSigning.ps1"
$taskRoot = (Resolve-Path "$PSScriptRoot/..").Path
$taskManifest = Get-Content -Raw -LiteralPath "$PSScriptRoot/packaging-manifest.json" | ConvertFrom-Json
$taskPackId = $taskManifest.packId
# Public release filenames stay stable across changes to the Velopack installation identity.
$taskAssetPrefix = $taskManifest.assetPrefix
$taskSlug = ($RepoUrl -replace '^https?://[^/]+/', '') -replace '\.git$', ''
$taskIsSignedRelease = ($PSCmdlet.ParameterSetName -eq 'SignedRun')

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'The GitHub CLI (gh) is required.' }

if ($taskIsSignedRelease) {
    if (-not $IsWindows) { throw 'Run the signed release on the Windows host with the USB Token.' }
    . "$PSScriptRoot/ReleaseMetadata.ps1"
    $SignToolPath = (Get-Command $SignToolPath -CommandType Application | Select-Object -First 1).Source
    $head = & git -C $taskRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $head -ne $Commit) { throw "Check out $Commit before releasing." }
    $changes = & git -C $taskRoot status --porcelain
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'The release checkout must be clean.' }
    $message = @(& git -C $taskRoot show -s --format=%B $Commit) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "Could not read release commit $Commit." }
    $release = Get-ReleaseMetadata -CommitMessage $message
    [xml]$taskProduct = Get-Content -LiteralPath "$taskRoot/Directory.Build.props"
    $Version = @($taskProduct.Project.PropertyGroup.Version) | Where-Object { $_ } | Select-Object -First 1
    if (-not $release.IsVersionCommit -or $release.Version -cne $Version) {
        throw 'The release commit title must be a ver: marker matching Directory.Build.props.'
    }
    foreach ($name in 'ORCAROUTER_APP_ID', 'GH_OAUTH_CLIENT_ID') {
        if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) { throw "Set $name as for the CI packages." }
    }
    if (-not (Test-Path -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint")) {
        throw 'The signing certificate is not in the current user Personal certificate store.'
    }
    $cutover = & gh variable get WINDOWS_SIGNED_RELEASES --repo $taskSlug
    if ($LASTEXITCODE -ne 0 -or $cutover -ne 'true') { throw 'Enable WINDOWS_SIGNED_RELEASES=true before using the signed publisher.' }
    $linuxSignedCutover = & gh variable get LINUX_GPG_SIGNED_RELEASES --repo $taskSlug 2>$null
    $RequireLinuxSignature = ($LASTEXITCODE -eq 0 -and $linuxSignedCutover -eq 'true')

    $runJson = & gh api "repos/$taskSlug/actions/runs/$BuildRunId"
    if ($LASTEXITCODE -ne 0) { throw "Could not read Build run $BuildRunId." }
    $run = $runJson | ConvertFrom-Json
    if ($run.path -notmatch '\A\.github/workflows/build\.yml(?:@.*)?\z' -or $run.conclusion -ne 'success' -or
        $run.head_repository.full_name -ne $taskSlug -or $run.head_branch -ne 'master' -or
        $run.event -notin @('push', 'workflow_dispatch') -or $run.head_sha -ne $Commit) {
        throw "Run $BuildRunId must be a successful Build of $Commit on $taskSlug master."
    }

    $work = Join-Path $taskRoot "artifacts/signed-release/$BuildRunId/$([Guid]::NewGuid().ToString('N'))"
    $ArtifactDir = Join-Path $work 'artifacts'
    & gh run download $BuildRunId --repo $taskSlug --dir $ArtifactDir --name osx-arm64 --name osx-x64 --name linux-arm64 --name linux-x64
    if ($LASTEXITCODE -ne 0) { throw "Could not download the non-Windows artifacts from Build run $BuildRunId." }
    foreach ($rid in @('osx-arm64', 'osx-x64', 'linux-arm64', 'linux-x64')) {
        if (-not (Test-Path -LiteralPath (Join-Path $ArtifactDir $rid) -PathType Container)) { throw "Build run $BuildRunId has no $rid artifact." }
    }

    & dotnet run --project (Join-Path $taskRoot 'tests/AxmolHub.Checks') -c Release -- (Join-Path $taskRoot 'cache/packaging-tools') --prepare-packaging
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare pinned Windows packaging tools (vpk + NSIS).' }
    foreach ($rid in @('win-x64', 'win-arm64')) {
        & "$PSScriptRoot/Publish.ps1" -Stage Build -Runtime $rid -Version $Version -PrereleaseBuild:$release.IsPrerelease `
            -OutputDir (Join-Path $ArtifactDir $rid) -SigningThumbprint $SigningThumbprint -TimestampUrl $TimestampUrl -SignToolPath $SignToolPath
    }

    $notes = Get-ReleaseNotesForCommit -Root $taskRoot -Commit $Commit -Tag "v$Version" -RepositoryUrl $RepoUrl
    foreach ($warning in $notes.Warnings) { Write-Warning $warning }
    $NotesFile = Join-Path $work 'release-notes.md'
    [IO.File]::WriteAllText($NotesFile, ($notes.Lines -join "`n") + "`n")
    $TargetCommit = $Commit
    $Prerelease = $release.IsPrerelease
} else {
    if (-not $Version) {
        [xml]$taskProduct = Get-Content -LiteralPath "$taskRoot/Directory.Build.props"
        $Version = @($taskProduct.Project.PropertyGroup.Version) | Where-Object { $_ } | Select-Object -First 1
    }
    if (-not $Version) { throw 'Version was not supplied and could not be read from Directory.Build.props.' }
    if ($NotesFile) {
        if (-not (Test-Path -LiteralPath $NotesFile -PathType Leaf)) { throw "Release notes file not found: $NotesFile" }
        $NotesFile = (Resolve-Path -LiteralPath $NotesFile).Path
    }
    if (-not $env:GH_TOKEN) { throw 'GH_TOKEN is not set.' }
}

$taskTag = "v$Version"
$taskIsPrerelease = $Prerelease -or $Version.StartsWith('0.', [StringComparison]::Ordinal) -or $Version.Contains('-')

# Platform -> (channel=full RID, installer suffix, artifact directory). channel uses the RID so the feed name
# releases.<rid>.json is naturally unique (osx-arm64/osx-x64 no longer collide) and equals the releases.<channel>.json the client looks up.
$taskPlatforms = @(
    @{ Channel = 'win-x64';    Suffix = '.exe';      Dir = 'win-x64' },
    @{ Channel = 'win-arm64';  Suffix = '.exe';      Dir = 'win-arm64' },
    @{ Channel = 'linux-arm64'; Suffix = '.AppImage'; Dir = 'linux-arm64' },
    @{ Channel = 'osx-arm64';  Suffix = '.dmg';      Dir = 'osx-arm64' },
    @{ Channel = 'osx-x64';    Suffix = '.dmg';      Dir = 'osx-x64' },
    @{ Channel = 'linux-x64';  Suffix = '.AppImage'; Dir = 'linux-x64' }
)

$taskLinuxPublicKey = $LinuxPublicKeyPath
if ([string]::IsNullOrWhiteSpace($taskLinuxPublicKey)) {
    $taskDefaultPubKey = Join-Path $PSScriptRoot 'axmol-hub-linux-signing.pub.asc'
    if (Test-Path -LiteralPath $taskDefaultPubKey -PathType Leaf) {
        $taskLinuxPublicKey = $taskDefaultPubKey
    }
}
elseif (-not (Test-Path -LiteralPath $taskLinuxPublicKey -PathType Leaf)) {
    throw "Linux public key file not found: $taskLinuxPublicKey"
}
$taskHasGpg = [bool](Get-Command 'gpg' -CommandType Application -ErrorAction SilentlyContinue)
$taskLinuxSignedPlatforms = @()
$taskLinuxUnsignedPlatforms = @()

$taskUpload = @()
foreach ($taskPlat in $taskPlatforms) {
    $taskDir = Join-Path $ArtifactDir $taskPlat.Dir
    if (-not (Test-Path -LiteralPath $taskDir)) {
        if ($SigningThumbprint) { throw "Missing $($taskPlat.Dir) artifacts for signed release." }
        Write-Warning "Skipping $($taskPlat.Dir): artifact directory not found."
        continue
    }

    # Installer + checksum: same-channel multi-arch builds under one tag (osx-arm64/osx-x64) don't clash, their file names carry the full runtime.
    $taskSetup = Get-HubAssetName -AssetPrefix $taskAssetPrefix -Version $Version -Runtime $taskPlat.Dir -Extension $taskPlat.Suffix -ReleaseAssetNames
    $taskSetupPath = Join-Path $taskDir $taskSetup
    $taskFeed = Join-Path $taskDir "releases.$($taskPlat.Channel).json"

    if (-not (Test-Path -LiteralPath $taskSetupPath)) {
        throw "Missing installer $taskSetupPath for $($taskPlat.Dir)."
    }
    if (-not (Test-Path -LiteralPath $taskFeed)) {
        throw "Missing release feed $taskFeed for $($taskPlat.Dir)."
    }

    # Trim the feed to this version's entries only (rationale: see the matching comment in Publish.ps1 -Stage Upload).
    $taskParsed = Get-Content -Raw -LiteralPath $taskFeed | ConvertFrom-Json
    $taskKept = @($taskParsed.Assets | Where-Object { $_.Version -eq $Version })
    $taskFull = @($taskKept | Where-Object Type -EQ Full)
    $taskDelta = @($taskKept | Where-Object Type -EQ Delta)
    if ($taskFull.Count -ne 1 -or $taskDelta.Count -gt 1 -or $taskKept.Count -ne ($taskFull.Count + $taskDelta.Count)) {
        throw "Expected exactly one full entry and at most one delta entry for $Version ($($taskPlat.Dir))."
    }
    $taskChecksum = (Get-Content -Raw -LiteralPath ($taskSetupPath + '.sha256')).TrimEnd()
    $taskSetupHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $taskSetupPath).Hash
    if ($taskChecksum -ine "$taskSetupHash  $taskSetup") { throw "Installer checksum mismatch: $taskSetupPath" }

    $taskUpload += $taskSetupPath
    $taskUpload += ($taskSetupPath + '.sha256')
    if ($taskPlat.Dir -like 'linux-*') {
        $taskSigPath = $taskSetupPath + '.asc'
        if (Test-Path -LiteralPath $taskSigPath -PathType Leaf) {
            Assert-GpgArmoredSignatureFile -Path $taskSigPath
            if ($taskLinuxPublicKey -and $taskHasGpg) {
                & "$PSScriptRoot/Test-LinuxPackageSignature.ps1" -PackagePath $taskSetupPath -SignaturePath $taskSigPath -PublicKeyPath $taskLinuxPublicKey
            }
            $taskUpload += $taskSigPath
            $taskLinuxSignedPlatforms += $taskPlat.Dir
        }
        else {
            if ($RequireLinuxSignature) {
                throw "Missing Linux GPG signature $taskSigPath for $($taskPlat.Dir)."
            }
            $taskLinuxUnsignedPlatforms += $taskPlat.Dir
        }
    }

    # vpk's nupkg name = {packId}-{version}[-{channel}]-{full|delta}.nupkg; the channel segment is omitted **only when
    # os==Windows and channel is exactly the platform default "win"** (Velopack DefaultName.GetSuggestedReleaseName).
    # We use channel=rid (win-x64/osx-arm64/...), which is not "win", so all our release channels carry a -<rid>- segment.
    # A retry may already refer to the public asset name.
    # Renaming purpose: unify with the installer as axmol-hub-<ver>-<rid>-<full|delta>.nupkg (prefix: see $taskAssetPrefix).
    # After renaming, the FileName/URL referenced in the feed must be fixed in sync, otherwise the client 404s looking up the nupkg via the feed.
    foreach ($taskNupkg in @('full', 'delta')) {
        $taskEntry = $taskKept | Where-Object Type -EQ $taskNupkg
        if (-not $taskEntry) { continue }
        $taskOrigName = $taskEntry.FileName
        $taskNewName = "$taskAssetPrefix-$Version-$($taskPlat.Dir)-$taskNupkg.nupkg"
        if ($taskOrigName -cnotin @(
            "$taskPackId-$Version-$($taskPlat.Channel)-$taskNupkg.nupkg", "$taskPackId-$Version-$taskNupkg.nupkg", $taskNewName
        )) { throw "Unexpected $taskNupkg filename in the $($taskPlat.Dir) feed: $taskOrigName" }
        $taskNupkgPath = Join-Path $taskDir $taskOrigName
        if ($taskEntry.PackageId -cne $taskPackId -or
            $taskEntry.Size -ne (Get-Item -LiteralPath $taskNupkgPath).Length -or
            $taskEntry.SHA256 -ine (Get-FileHash -Algorithm SHA256 -LiteralPath $taskNupkgPath).Hash) {
            throw "Package does not match its feed entry: $taskNupkgPath"
        }
        if ($SigningThumbprint -and $taskPlat.Dir -like 'win-*' -and $taskNupkg -eq 'full') {
            & "$PSScriptRoot/Test-WindowsReleaseSignature.ps1" -SetupPath $taskSetupPath -PackagePath $taskNupkgPath -Thumbprint $SigningThumbprint -SignToolPath $SignToolPath
        }
        $taskTarget = Join-Path $taskDir $taskNewName
        if ($taskOrigName -cne $taskNewName) { Copy-Item -LiteralPath $taskNupkgPath -Destination $taskTarget -Force }
        $taskUpload += $taskTarget
        $taskEntry.FileName = $taskNewName
        if ($taskEntry.URL) { $taskEntry.URL = $taskEntry.URL -replace [regex]::Escape($taskOrigName), $taskNewName }
        if ($taskEntry.DownloadUrl) { $taskEntry.DownloadUrl = $taskEntry.DownloadUrl -replace [regex]::Escape($taskOrigName), $taskNewName }
    }

    # Write the fixed feed back (feed name = releases.<channel>.json = releases.<rid>.json), uploaded together with the installer.
    Set-Content -LiteralPath $taskFeed -Encoding UTF8 -Value ([pscustomobject]@{ Assets = @($taskKept) } | ConvertTo-Json -Depth 6)
    $taskUpload += $taskFeed
}

if ($taskLinuxSignedPlatforms.Count -gt 0 -and $taskLinuxUnsignedPlatforms.Count -gt 0) {
    throw "Inconsistent Linux GPG signatures across architectures: signed=$($taskLinuxSignedPlatforms -join ', '), unsigned=$($taskLinuxUnsignedPlatforms -join ', ')."
}

if (-not $taskUpload) { throw 'No assets collected for upload; is ArtifactDir populated?' }

# Confirm every file exists before uploading.
foreach ($taskFile in $taskUpload) {
    if (-not (Test-Path -LiteralPath $taskFile)) { throw "Missing release asset: $taskFile" }
}

function Assert-ReleaseTagTarget {
    # An existing tag takes precedence over --target, so check it independently of the draft.
    $tagRef = "refs/tags/$taskTag"
    $refsJson = & gh api "repos/$taskSlug/git/matching-refs/tags/$taskTag"
    if ($LASTEXITCODE -ne 0) { throw "Could not check the target of $taskTag." }
    $target = ($refsJson | ConvertFrom-Json) | Where-Object ref -CEQ $tagRef | Select-Object -ExpandProperty object
    if (-not $target) { return }
    while ($target.type -eq 'tag') {
        $tagJson = & gh api "repos/$taskSlug/git/tags/$($target.sha)"
        if ($LASTEXITCODE -ne 0) { throw "Could not dereference $taskTag." }
        $target = ($tagJson | ConvertFrom-Json).object
    }
    if ($target.type -ne 'commit' -or $target.sha -ne $TargetCommit) { throw "$taskTag does not point to $TargetCommit." }
}

if ($SigningThumbprint) { Assert-ReleaseTagTarget }
$taskReleaseJson = & gh release view $taskTag --repo $taskSlug --json isDraft,targetCommitish 2>$null
$taskExists = $LASTEXITCODE -eq 0
if ($taskExists) {
    if ($SigningThumbprint) {
        $taskRelease = $taskReleaseJson | ConvertFrom-Json
        if (-not $taskRelease.isDraft -or $taskRelease.targetCommitish -ne $TargetCommit) {
            throw "Refusing to overwrite ${taskTag}: it is already public or targets another commit."
        }
    }
    Write-Warning "Release $taskTag already exists; uploading into it."
    if ($NotesFile) {
        & gh release edit $taskTag --repo $taskSlug --notes-file $NotesFile
        if ($LASTEXITCODE -ne 0) { throw "gh release edit failed with $LASTEXITCODE." }
    }
} else {
    $taskCreateArgs = @('release', 'create', $taskTag, '--repo', $taskSlug, '--title', "Axmol Hub $Version")
    if ($TargetCommit) { $taskCreateArgs += @('--target', $TargetCommit) }
    if ($SigningThumbprint) { $taskCreateArgs += '--draft' }
    if ($taskIsPrerelease) { $taskCreateArgs += '--prerelease' }
    if ($NotesFile) {
        $taskCreateArgs += @('--notes-file', $NotesFile)
    } else {
        $taskCreateArgs += '--generate-notes'
    }
    & gh @taskCreateArgs
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed with $LASTEXITCODE." }
}
if (-not $SigningThumbprint) { Set-GitHubReleasePrerelease -RepoSlug $taskSlug -Tag $taskTag -Prerelease $taskIsPrerelease }
& gh release upload $taskTag --repo $taskSlug --clobber $taskUpload
if ($LASTEXITCODE -ne 0) { throw "gh release upload failed with $LASTEXITCODE." }

$taskReleaseJson = & gh release view $taskTag --repo $taskSlug --json assets,isDraft,targetCommitish
if ($LASTEXITCODE -ne 0) { throw "Could not read back release $taskTag after upload." }
$taskRelease = $taskReleaseJson | ConvertFrom-Json
$taskAssets = @($taskRelease.assets)
foreach ($taskFile in $taskUpload) {
    $taskItem = Get-Item -LiteralPath $taskFile
    $taskUploaded = @($taskAssets | Where-Object name -CEQ $taskItem.Name)
    if ($taskUploaded.Count -ne 1 -or $taskUploaded[0].size -ne $taskItem.Length -or $taskUploaded[0].state -ne 'uploaded') {
        throw "Missing or incomplete asset in release ${taskTag}: $($taskItem.Name)"
    }
}
if ($SigningThumbprint) {
    if (-not $taskRelease.isDraft -or $taskRelease.targetCommitish -ne $TargetCommit -or $taskAssets.Count -ne $taskUpload.Count) {
        throw "Release $taskTag is no longer the expected draft or contains unexpected assets."
    }
    Assert-ReleaseTagTarget
    $taskPreFlag = "--prerelease=$($taskIsPrerelease.ToString().ToLowerInvariant())"
    & gh release edit $taskTag --repo $taskSlug --draft=false $taskPreFlag
    if ($LASTEXITCODE -ne 0) { throw "Could not publish draft $taskTag." }
}

[pscustomobject]@{
    Tag = $taskTag
    Version = $Version
    AssetCount = $taskUpload.Count
    Assets = $taskUpload | ForEach-Object { [System.IO.Path]::GetFileName($_) }
} | ConvertTo-Json -Depth 4
