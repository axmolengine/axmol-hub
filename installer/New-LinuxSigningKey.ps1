# Generates a dedicated GPG release signing key in an isolated temporary GNUPGHOME (never touches ~/.gnupg).
# Outputs private/public/base64/revocation files under /tmp/axmol-hub-gpg by default.
param(
    [string]$Name = 'Simdsoft Limited',
    [string]$Comment = 'Axmol Hub Release Signing',
    [string]$Email = 'support@simdsoft.com',
    [ValidateSet('ed25519', 'rsa4096')][string]$KeyType = 'ed25519',
    [string]$ExpireDate = '0',
    [string]$OutputDir = '/tmp/axmol-hub-gpg',
    [string]$Passphrase = ''
)
$ErrorActionPreference = 'Stop'
if (-not $IsLinux -and -not $IsMacOS) { throw 'This script requires a Unix host with gpg and chmod.' }
. "$PSScriptRoot/LinuxGpgSigning.ps1"

if (-not $Passphrase) {
    $bytes = [byte[]]::new(24)
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    $Passphrase = [Convert]::ToBase64String($bytes)
}
$Passphrase = $Passphrase.TrimEnd("`r", "`n")

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$work = Join-Path ([IO.Path]::GetTempPath()) ('axmolhub-gpg-gen-' + [Guid]::NewGuid().ToString('N'))
$homeDir = Join-Path $work 'gnupg'
New-Item -ItemType Directory -Force -Path $homeDir | Out-Null
& /bin/chmod 700 $homeDir

try {
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText((Join-Path $homeDir 'gpg-agent.conf'), "allow-loopback-pinentry`n", $utf8)
    $keySpec = if ($KeyType -eq 'ed25519') { "Key-Type: eddsa`nKey-Curve: ed25519`nKey-Usage: sign" } else { "Key-Type: RSA`nKey-Length: 4096`nKey-Usage: sign" }
    $batchFile = Join-Path $work 'keygen.batch'
    [IO.File]::WriteAllText($batchFile, "$keySpec`nName-Real: $Name`nName-Comment: $Comment`nName-Email: $Email`nExpire-Date: $ExpireDate`nPassphrase: $Passphrase`n%commit`n", $utf8)
    & /bin/chmod 600 $batchFile (Join-Path $homeDir 'gpg-agent.conf')

    $null = Invoke-Gpg -HomeDir $homeDir -Batch -Arguments @('--generate-key', $batchFile)
    $fpr = Resolve-GpgSecretFingerprint -HomeDir $homeDir

    $secPath = Join-Path $OutputDir 'axmol-hub-linux-signing.sec.asc'
    $secB64Path = $secPath + '.b64'
    $pubPath = Join-Path $OutputDir 'axmol-hub-linux-signing.pub.asc'
    $revPath = Join-Path $OutputDir 'axmol-hub-linux-signing.rev.asc'

    $null = Invoke-Gpg -HomeDir $homeDir -Passphrase $Passphrase -Batch -Arguments @('--armor', '--export-secret-keys', '--output', $secPath, $fpr)
    $null = Invoke-Gpg -HomeDir $homeDir -Batch -Arguments @('--armor', '--export', '--output', $pubPath, $fpr)
    [IO.File]::WriteAllText($secB64Path, [Convert]::ToBase64String([IO.File]::ReadAllBytes($secPath)) + "`n", $utf8)

    $autoRev = Join-Path $homeDir "openpgp-revocs.d/$fpr.rev"
    if (Test-Path -LiteralPath $autoRev -PathType Leaf) {
        Copy-Item -LiteralPath $autoRev -Destination $revPath -Force
        & /bin/chmod 600 $revPath
    }
    & /bin/chmod 600 $secPath $secB64Path
    & /bin/chmod 644 $pubPath

    Write-Host "Generated Linux GPG signing key ($KeyType): $fpr"
    Write-Host "  Public key : $pubPath"
    Write-Host "  Private key: $secPath (back up offline and remove after setting Secrets)"
    if (Test-Path -LiteralPath $revPath -PathType Leaf) { Write-Host "  Revocation : $revPath (back up offline)" }
    Write-Host ''
    Write-Host "  gh secret set LINUX_GPG_PRIVATE_KEY_BASE64 < `"$secB64Path`""
    Write-Host "  printf '%s' '$Passphrase' | gh secret set LINUX_GPG_PASSPHRASE"
    Write-Host "  printf '%s' '$fpr' | gh secret set LINUX_GPG_KEY_ID"
    Write-Host "  cp `"$pubPath`" installer/axmol-hub-linux-signing.pub.asc"
}
finally {
    Stop-GpgTempAgent $homeDir
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
