# Shared Windows Authenticode signing and cross-platform PE verification helpers.
# Used by Build.ps1 (simdsoft-win11) and Publish-All.ps1 (dist.yml).

$script:HubWindowsDefaultCsp = 'eToken Base Cryptographic Provider'
$script:HubWindowsDefaultTimestampUrl = 'http://timestamp.digicert.com'
# Exclude third-party and .NET BCL DLLs while keeping all executables and AxmolHub*.dll signed.
$script:HubWindowsSignExcludeRegex = '(?i)(?:^|[\\/])(?!AxmolHub(?:\.[^\\/]+)*\.dll$)[^\\/]+\.dll$'

function Get-WindowsSignedPackageEntries {
    param([string]$PackTitle = 'Axmol Hub')
    # vpk renames Update.exe to Squirrel.exe inside lib/app/ of the Windows update payload.
    return @('AxmolHub.exe', 'AxmolHub.dll', 'AxmolHub.Core.dll', 'AxmolHub.Agent.dll', "${PackTitle}_ExecutionStub.exe", 'Squirrel.exe')
}

function Resolve-XsToolsPath {
    foreach ($name in @('xstools.exe', 'xstools')) {
        $cmd = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($cmd -and $cmd.Source) { return $cmd.Source }
    }
    throw 'Could not locate xstools.exe on PATH.'
}

function ConvertTo-NormalizedThumbprint {
    param([string]$Thumbprint = '')
    if ([string]::IsNullOrWhiteSpace($Thumbprint)) { return '' }
    $normalized = ($Thumbprint -replace '\s+', '').ToUpperInvariant()
    if ($normalized -notmatch '\A[0-9A-F]{40}\z') {
        throw "Invalid signing certificate thumbprint '$Thumbprint'. Expected 40 hexadecimal characters."
    }
    return $normalized
}

function Get-WindowsSigningConfig {
    param(
        [string]$SigningContainer = '',
        [string]$SigningThumbprint = ''
    )
    $container = if ($null -ne $SigningContainer) { $SigningContainer.Trim() } else { '' }
    $thumbprint = ConvertTo-NormalizedThumbprint -Thumbprint $SigningThumbprint

    if (-not [string]::IsNullOrWhiteSpace($container)) {
        $mode = 'CspContainer'
    }
    elseif (-not [string]::IsNullOrWhiteSpace($thumbprint)) {
        $mode = 'Sha1Store'
        if (-not $IsWindows) { throw 'Certificate store signing (/sha1) requires a Windows host.' }
        if (-not (Test-Path -LiteralPath "Cert:\CurrentUser\My\$thumbprint")) {
            throw "Signing certificate $thumbprint is not in the current user's Personal certificate store."
        }
    }
    else {
        return [pscustomobject]@{ Enabled = $false; Mode = 'None'; XsToolsPath = ''; Csp = ''; Container = ''; Thumbprint = ''; TimestampUrl = '' }
    }

    $resolvedTool = Resolve-XsToolsPath
    # Reject control characters and cmd.exe metacharacters because vpk runs --signTemplate via cmd.exe /S /C.
    foreach ($entry in @(@('SigningContainer', $container), @('XsToolsPath', $resolvedTool))) {
        if ($entry[1] -match '[\x00-\x1F\r\n"&|<>^%;!]') {
            throw "$($entry[0]) contains unsupported control or cmd.exe metacharacters."
        }
    }

    return [pscustomobject]@{
        Enabled = $true
        Mode = $mode
        XsToolsPath = $resolvedTool
        Csp = $script:HubWindowsDefaultCsp
        Container = $container
        Thumbprint = $thumbprint
        TimestampUrl = $script:HubWindowsDefaultTimestampUrl
    }
}

function Get-VpkSignTemplate {
    param([Parameter(Mandatory)][object]$Config)
    if (-not $Config.Enabled) { throw 'Windows signing is not enabled.' }
    $certSegment = if ($Config.Mode -eq 'CspContainer') {
        "/csp `"$($Config.Csp)`" /k `"$($Config.Container)`""
    } else {
        "/sha1 $($Config.Thumbprint)"
    }
    # Leave {{file}} unquoted because Velopack's CodeSign.QuoteFileArgsWindows already wraps each path in double quotes.
    return "`"$($Config.XsToolsPath)`" -sign $certSegment /tr $($Config.TimestampUrl) /td sha256 /fd sha256 {{file}}"
}

function Invoke-XsToolsSignFile {
    param(
        [Parameter(Mandatory)][object]$Config,
        [Parameter(Mandatory)][string]$FilePath
    )
    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) { throw "File to sign does not exist: $FilePath" }
    $certArgs = if ($Config.Mode -eq 'CspContainer') { @('/csp', $Config.Csp, '/k', $Config.Container) } else { @('/sha1', $Config.Thumbprint) }
    # Never place PIN on the command line and never auto-retry failed attempts (avoids USB Token lockout).
    & $Config.XsToolsPath -sign @certArgs /tr $Config.TimestampUrl /td sha256 /fd sha256 $FilePath | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "xstools.exe -sign failed for '$FilePath' (exit $LASTEXITCODE)." }
}

function Get-PeAuthenticodeInfo {
    param([Parameter(Mandatory)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "PE file not found: $Path" }
    Add-Type -AssemblyName System.Reflection.Metadata, System.Formats.Asn1, System.Security.Cryptography.Pkcs -ErrorAction SilentlyContinue

    $fs = [IO.File]::OpenRead((Resolve-Path -LiteralPath $Path).ProviderPath)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($fs)
        try {
            if (-not $pe.PEHeaders.PEHeader) { throw "File is not a valid PE image: $Path" }
            $certDir = $pe.PEHeaders.PEHeader.CertificateTableDirectory
            if ($certDir.Size -le 8 -or $certDir.RelativeVirtualAddress -le 0) {
                return [pscustomobject]@{ IsSigned = $false; Thumbprint = ''; HasTimestamp = $false }
            }
            if (($certDir.RelativeVirtualAddress + $certDir.Size) -gt $fs.Length) {
                throw "PE certificate table extends beyond end of file: $Path"
            }
            $fs.Position = $certDir.RelativeVirtualAddress
            $br = [IO.BinaryReader]::new($fs)
            $certLength = $br.ReadInt32()
            $revision = $br.ReadInt16()
            $certType = $br.ReadInt16()
            if ($certLength -le 8 -or $certLength -gt $certDir.Size -or $revision -ne 0x0200 -or $certType -ne 0x0002) {
                throw "Invalid or unsupported WIN_CERTIFICATE header in: $Path"
            }
            $pkcs = $br.ReadBytes($certLength - 8)
        }
        finally { $pe.Dispose() }
    }
    finally { $fs.Dispose() }

    # Trim trailing 8-byte alignment zero-padding so OpenSSL/SignedCms on Linux accepts the BER envelope.
    $contentOffset = 0; $contentLength = 0; $bytesConsumed = 0
    $null = [System.Formats.Asn1.AsnDecoder]::ReadEncodedValue(
        $pkcs, [System.Formats.Asn1.AsnEncodingRules]::BER, [ref]$contentOffset, [ref]$contentLength, [ref]$bytesConsumed
    )
    if ($bytesConsumed -le 0 -or $bytesConsumed -gt $pkcs.Length) { throw "Invalid PKCS#7 Authenticode payload in: $Path" }
    $trimmed = [byte[]]::new($bytesConsumed)
    [Array]::Copy($pkcs, 0, $trimmed, 0, $bytesConsumed)

    $cms = [System.Security.Cryptography.Pkcs.SignedCms]::new()
    $cms.Decode($trimmed)
    if ($cms.SignerInfos.Count -lt 1) { throw "Authenticode signature contains no SignerInfo entries: $Path" }
    $signerInfo = $cms.SignerInfos[0]
    $thumbprint = if ($signerInfo.Certificate) { $signerInfo.Certificate.Thumbprint.ToUpperInvariant() } else { '' }
    $hasTimestamp = [bool](@($signerInfo.UnsignedAttributes | Where-Object {
        $_.Oid -and $_.Oid.Value -in @('1.3.6.1.4.1.311.3.3.1', '1.2.840.113549.1.9.6')
    }).Count -gt 0)

    return [pscustomobject]@{ IsSigned = $true; Thumbprint = $thumbprint; HasTimestamp = $hasTimestamp }
}

function Assert-PeAuthenticode {
    param(
        [Parameter(Mandatory)][string]$Path,
        [string]$ExpectedThumbprint = '',
        [switch]$VerifyWithXsTools
    )
    $expected = ConvertTo-NormalizedThumbprint -Thumbprint $ExpectedThumbprint
    $info = Get-PeAuthenticodeInfo -Path $Path
    if (-not $info.IsSigned -or -not $info.HasTimestamp -or [string]::IsNullOrWhiteSpace($info.Thumbprint)) {
        throw "Expected a valid timestamped embedded Authenticode signature on: $Path"
    }
    if ($expected -and $info.Thumbprint -ine $expected) {
        throw "Authenticode certificate thumbprint mismatch on '$Path': got $($info.Thumbprint), expected $expected."
    }
    if ($VerifyWithXsTools) {
        if (-not $IsWindows) { throw 'Windows trust verification requires Windows.' }
        $sig = Get-AuthenticodeSignature -LiteralPath $Path
        if ($sig.Status -ne 'Valid' -or -not $sig.TimeStamperCertificate) {
            throw "Expected a valid timestamped Authenticode signature on $Path (status: $($sig.Status))."
        }
        if ($expected -and $sig.SignerCertificate.Thumbprint -ine $expected) {
            throw "Expected signer certificate $expected on $Path, got $($sig.SignerCertificate.Thumbprint)."
        }
        $xsTools = Resolve-XsToolsPath
        & $xsTools -verify $Path | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "xstools.exe -verify failed for $Path (exit $LASTEXITCODE)."
        }
    }
    return $info
}

function Assert-WindowsPackageHasAuthenticode {
    param(
        [Parameter(Mandatory)][string]$SetupPath,
        [Parameter(Mandatory)][string]$PackagePath,
        [string]$ExpectedThumbprint = '',
        [string]$PackTitle = 'Axmol Hub',
        [switch]$VerifyWithXsTools
    )
    $null = Assert-PeAuthenticode -Path $SetupPath -ExpectedThumbprint $ExpectedThumbprint -VerifyWithXsTools:$VerifyWithXsTools
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $work = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-pe-verify-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    try {
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).ProviderPath)
        try {
            foreach ($name in (Get-WindowsSignedPackageEntries -PackTitle $PackTitle)) {
                $matches = @($zip.Entries | Where-Object { $_.FullName.Replace('\', '/') -ieq "lib/app/$name" })
                if ($matches.Count -ne 1) { throw "Expected exactly one lib/app/$name in $PackagePath, found $($matches.Count)." }
                $dest = Join-Path $work $name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($matches[0], $dest, $true)
                $null = Assert-PeAuthenticode -Path $dest -ExpectedThumbprint $ExpectedThumbprint -VerifyWithXsTools:$VerifyWithXsTools
            }
        }
        finally { $zip.Dispose() }
    }
    finally {
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    }
}
