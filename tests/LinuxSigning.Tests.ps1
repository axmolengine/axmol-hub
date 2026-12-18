$ErrorActionPreference = 'Stop'
if (-not $IsLinux) { Write-Host 'SKIP: Linux GPG signing test runs on Linux.'; return }

$installer = Join-Path $PSScriptRoot '../installer'
. (Join-Path $installer 'LinuxGpgSigning.ps1')

function Assert-Throws([string]$Message, [scriptblock]$Action) {
    try { & $Action | Out-Null } catch { return }
    throw $Message
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-gpg-test-' + [Guid]::NewGuid().ToString('N'))
$keyOut = Join-Path $work 'keys'
$importHome = Join-Path $work 'ci-gnupg'
$fakeEnv = Join-Path $work 'github.env'
$savedEnv, $savedTemp = $env:GITHUB_ENV, $env:RUNNER_TEMP
New-Item -ItemType Directory -Force -Path $work | Out-Null

try {
    $env:RUNNER_TEMP = $work
    $env:GITHUB_ENV = $fakeEnv
    [IO.File]::WriteAllText($fakeEnv, '', [Text.UTF8Encoding]::new($false))

    # Missing secret skips cleanly unless -RequireKey is set.
    & "$installer/Import-LinuxSigningKey.ps1" -PrivateKeyBase64 '' -HomeDir $importHome | Out-Null
    if (Test-Path -LiteralPath $importHome) { throw 'Skipping import must not create a keyring directory.' }
    Assert-Throws 'Import-LinuxSigningKey.ps1 -RequireKey must fail without a key.' {
        & "$installer/Import-LinuxSigningKey.ps1" -PrivateKeyBase64 '' -HomeDir $importHome -RequireKey
    }

    # Generate isolated key pair and verify wrong passphrase fails fast with cleanup.
    $pass = 'test-pass-' + [Guid]::NewGuid().ToString('N')
    & "$installer/New-LinuxSigningKey.ps1" -Name 'Axmol Hub Test' -Email 'test@example.invalid' -ExpireDate '1d' -OutputDir $keyOut -Passphrase $pass | Out-Null
    $pubKey = Join-Path $keyOut 'axmol-hub-linux-signing.pub.asc'
    $secB64 = (Get-Content -Raw -LiteralPath (Join-Path $keyOut 'axmol-hub-linux-signing.sec.asc.b64')).Trim()

    Assert-Throws 'Import-LinuxSigningKey.ps1 must fail on wrong passphrase.' {
        & "$installer/Import-LinuxSigningKey.ps1" -PrivateKeyBase64 $secB64 -Passphrase 'wrong' -HomeDir $importHome
    }
    if (Test-Path -LiteralPath $importHome) { throw 'Failed import must clean up its temporary keyring.' }

    # Valid import exports HOMEDIR and 40-char KEY_ID without leaking the passphrase.
    & "$installer/Import-LinuxSigningKey.ps1" -PrivateKeyBase64 $secB64 -Passphrase $pass -HomeDir $importHome | Out-Null
    $exported = Get-Content -Raw -LiteralPath $fakeEnv
    if ($exported -match [regex]::Escape($pass)) { throw 'Passphrase must never be written to GITHUB_ENV.' }
    if ($exported -notmatch "(?m)^LINUX_GPG_HOMEDIR=$([regex]::Escape($importHome))$" -or $exported -notmatch '(?m)^LINUX_GPG_KEY_ID=([0-9A-F]{40})$') {
        throw "Unexpected GITHUB_ENV output: $exported"
    }
    $fpr = $Matches[1]

    # Sign dummy AppImage, verify with keyring and isolated public key, and reject mismatch/tampering.
    $app = Join-Path $work 'axmol-hub-linux-x64.AppImage'
    [IO.File]::WriteAllText($app, "dummy-appimage`n", [Text.UTF8Encoding]::new($false))
    $sig = New-LinuxDetachedSignature -FilePath $app -KeyId $fpr -HomeDir $importHome -Passphrase $pass -Batch
    & "$installer/Test-LinuxPackageSignature.ps1" -PackagePath $app -SignaturePath $sig -GpgHomeDir $importHome -ExpectedFingerprint $fpr | Out-Null
    & "$installer/Test-LinuxPackageSignature.ps1" -PackagePath $app -SignaturePath $sig -PublicKeyPath $pubKey -ExpectedFingerprint $fpr | Out-Null
    Assert-Throws 'Mismatched fingerprint must fail.' {
        & "$installer/Test-LinuxPackageSignature.ps1" -PackagePath $app -SignaturePath $sig -PublicKeyPath $pubKey -ExpectedFingerprint ('0' * 40)
    }
    [IO.File]::AppendAllText($app, 'tampered', [Text.UTF8Encoding]::new($false))
    Assert-Throws 'Tampered package must fail.' {
        & "$installer/Test-LinuxPackageSignature.ps1" -PackagePath $app -SignaturePath $sig -PublicKeyPath $pubKey
    }

    & "$installer/Import-LinuxSigningKey.ps1" -Cleanup -HomeDir $importHome
    if (Test-Path -LiteralPath $importHome) { throw 'Cleanup did not remove the temporary keyring.' }
    Write-Host "PASS: Linux GPG signing, verification, and cleanup ($fpr)."
}
finally {
    $env:GITHUB_ENV, $env:RUNNER_TEMP = $savedEnv, $savedTemp
    Stop-GpgTempAgent $importHome
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
