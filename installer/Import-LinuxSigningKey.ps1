# Imports a base64-encoded GPG private key into an isolated temporary keyring for CI builds, or cleans it up.
# Exports LINUX_GPG_HOMEDIR and LINUX_GPG_KEY_ID to GITHUB_ENV (never the passphrase).
param(
    [string]$PrivateKeyBase64 = $env:LINUX_GPG_PRIVATE_KEY_BASE64,
    [string]$Passphrase = $env:LINUX_GPG_PASSPHRASE,
    [string]$KeyId = $env:LINUX_GPG_KEY_ID,
    [string]$HomeDir = '',
    [switch]$RequireKey,
    [switch]$Cleanup
)
$ErrorActionPreference = 'Stop'
if (-not $IsLinux) { throw 'Linux GPG signing keyring setup is only supported on Linux.' }
. "$PSScriptRoot/LinuxGpgSigning.ps1"

$tempRoot = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
if (-not $HomeDir) { $HomeDir = if ($env:LINUX_GPG_HOMEDIR) { $env:LINUX_GPG_HOMEDIR } else { Join-Path $tempRoot 'axmolhub-gpg-signing' } }
$keyPath = Join-Path $tempRoot 'axmolhub-linux-signing.key'

if ($Cleanup) {
    if (Test-Path -LiteralPath $keyPath) { Remove-Item -LiteralPath $keyPath -Force }
    Stop-GpgTempAgent $HomeDir
    if (Test-Path -LiteralPath $HomeDir) { Remove-Item -LiteralPath $HomeDir -Recurse -Force }
    return
}
if ([string]::IsNullOrWhiteSpace($PrivateKeyBase64)) {
    if ($RequireKey) { throw 'LINUX_GPG_PRIVATE_KEY_BASE64 is required when Linux GPG release signing is enforced.' }
    Write-Host 'LINUX_GPG_PRIVATE_KEY_BASE64 is not set; skipping GPG key import (Linux build will remain unsigned).'
    return
}

$Passphrase = if ($null -ne $Passphrase) { $Passphrase.TrimEnd("`r", "`n") } else { '' }
Stop-GpgTempAgent $HomeDir
if (Test-Path -LiteralPath $HomeDir) { Remove-Item -LiteralPath $HomeDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $HomeDir | Out-Null
& /bin/chmod 700 $HomeDir

$succeeded = $false
try {
    $utf8 = [Text.UTF8Encoding]::new($false)
    $agentConf = Join-Path $HomeDir 'gpg-agent.conf'
    [IO.File]::WriteAllText($agentConf, "allow-loopback-pinentry`ndefault-cache-ttl 7200`nmax-cache-ttl 7200`n", $utf8)
    [IO.File]::WriteAllBytes($keyPath, [Convert]::FromBase64String(($PrivateKeyBase64 -replace '\s+', '')))
    & /bin/chmod 600 $agentConf $keyPath

    $null = Invoke-Gpg -HomeDir $HomeDir -Passphrase $Passphrase -Batch -Arguments @('--import', $keyPath)
    $resolvedKeyId = Resolve-GpgSecretFingerprint -HomeDir $HomeDir -RequestedKeyId $KeyId

    # Sign-and-verify probe fails fast before packaging if the passphrase or key is invalid.
    $probe = Join-Path $tempRoot ('axmolhub-gpg-probe-' + [Guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($probe, "axmol-hub-gpg-probe`n", $utf8)
        $probeSig = New-LinuxDetachedSignature -FilePath $probe -KeyId $resolvedKeyId -HomeDir $HomeDir -Passphrase $Passphrase -Batch
        & "$PSScriptRoot/Test-LinuxPackageSignature.ps1" -PackagePath $probe -SignaturePath $probeSig -GpgHomeDir $HomeDir -ExpectedFingerprint $resolvedKeyId | Out-Null
    } finally {
        Remove-Item -LiteralPath $probe, ($probe + '.asc') -Force -ErrorAction SilentlyContinue
    }

    Write-Host "Imported Linux GPG signing key: $resolvedKeyId"
    if ($env:GITHUB_ENV) {
        Add-Content -LiteralPath $env:GITHUB_ENV -Value "LINUX_GPG_HOMEDIR=$HomeDir"
        Add-Content -LiteralPath $env:GITHUB_ENV -Value "LINUX_GPG_KEY_ID=$resolvedKeyId"
    }
    $succeeded = $true
}
finally {
    if (Test-Path -LiteralPath $keyPath) { Remove-Item -LiteralPath $keyPath -Force }
    if (-not $succeeded) {
        Stop-GpgTempAgent $HomeDir
        if (Test-Path -LiteralPath $HomeDir) { Remove-Item -LiteralPath $HomeDir -Recurse -Force }
    }
}
