# Verifies a detached ASCII-armored GPG signature (.asc) for a Linux release package.
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$SignaturePath = '',
    [string]$PublicKeyPath = '',
    [string]$GpgHomeDir = '',
    [string]$ExpectedFingerprint = ''
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/LinuxGpgSigning.ps1"

if (-not (Test-Path -LiteralPath $PackagePath -PathType Leaf)) { throw "Linux package not found: $PackagePath" }
if (-not $SignaturePath) { $SignaturePath = $PackagePath + '.asc' }
Assert-GpgArmoredSignatureFile $SignaturePath

$tempHome = ''
$verifyHome = $GpgHomeDir
try {
    if ($PublicKeyPath) {
        if (-not (Test-Path -LiteralPath $PublicKeyPath -PathType Leaf)) { throw "Public key file not found: $PublicKeyPath" }
        $tempHome = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-gpg-verify-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Force -Path $tempHome | Out-Null
        if ($IsLinux -or $IsMacOS) { & /bin/chmod 700 $tempHome }
        $null = Invoke-Gpg -HomeDir $tempHome -Batch -Arguments @('--import', $PublicKeyPath)
        $verifyHome = $tempHome
    }

    $lines = Invoke-Gpg -HomeDir $verifyHome -Batch -Arguments @('--status-fd', '1', '--verify', $SignaturePath, $PackagePath)
    $good = [bool]($lines | Where-Object { $_ -match '^\[GNUPG:\]\s+GOODSIG\s+' })
    $valid = $lines | Where-Object { $_ -match '^\[GNUPG:\]\s+VALIDSIG\s+(\S+)(?:\s+\S+){8}(?:\s+(\S+))?' } | Select-Object -First 1
    if (-not $good -or -not $valid) { throw "GPG verification did not report GOODSIG and VALIDSIG for '$PackagePath'." }

    $m = [regex]::Match($valid, '^\[GNUPG:\]\s+VALIDSIG\s+(\S+)(?:\s+\S+){8}(?:\s+(\S+))?')
    $sigFpr = $m.Groups[1].Value.ToUpperInvariant()
    $priFpr = if ($m.Groups[2].Success) { $m.Groups[2].Value.ToUpperInvariant() } else { $sigFpr }
    $expected = ($ExpectedFingerprint -replace '\s+|^0[xX]', '').ToUpperInvariant()
    if ($expected -and $sigFpr -ne $expected -and $priFpr -ne $expected -and -not $sigFpr.EndsWith($expected) -and -not $priFpr.EndsWith($expected)) {
        throw "GPG signature fingerprint mismatch for '$PackagePath': expected '$expected', got '$priFpr'."
    }
    Write-Host "Verified Linux GPG signature: $SignaturePath ($priFpr)"
}
finally {
    if ($tempHome) {
        Stop-GpgTempAgent $tempHome
        if (Test-Path -LiteralPath $tempHome) { Remove-Item -LiteralPath $tempHome -Recurse -Force }
    }
}
