# Shared GnuPG helpers for Linux AppImage release signing and verification.

function Stop-GpgTempAgent([string]$HomeDir) {
    if (-not $HomeDir -or -not (Test-Path -LiteralPath $HomeDir -PathType Container)) { return }
    $gpgconf = Get-Command 'gpgconf' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($gpgconf) { & $gpgconf.Source --homedir $HomeDir --kill all *> $null }
}

function Invoke-Gpg {
    param([Parameter(Mandatory)][string[]]$Arguments, [string]$HomeDir = '', [string]$Passphrase = '', [switch]$Batch)
    $gpg = (Get-Command 'gpg' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $gpg) { throw 'GnuPG (gpg) is required for Linux release signing and verification.' }

    $cmdArgs = @()
    if ($HomeDir) { $cmdArgs += @('--homedir', $HomeDir) }
    $hasPass = -not [string]::IsNullOrEmpty($Passphrase)
    if ($Batch -or $hasPass) { $cmdArgs += @('--batch', '--yes', '--pinentry-mode', 'loopback') }
    if ($hasPass) { $cmdArgs += @('--passphrase-fd', '0') }
    $cmdArgs += $Arguments

    # Passphrase goes through stdin only (never CLI arguments) so it never leaks in process listings.
    $output = if ($hasPass) {
        $Passphrase.TrimEnd("`r", "`n") | & $gpg @cmdArgs 2>&1
    } else {
        & $gpg @cmdArgs 2>&1
    }
    if ($LASTEXITCODE -ne 0) {
        $detail = (@($output | ForEach-Object { $_.ToString() }) -join "`n").Trim()
        throw "gpg failed (exit $LASTEXITCODE): $detail"
    }
    return @($output | ForEach-Object { $_.ToString() })
}

function Resolve-GpgSecretFingerprint([string]$HomeDir = '', [string]$RequestedKeyId = '') {
    $lines = Invoke-Gpg -HomeDir $HomeDir -Batch -Arguments @('--list-secret-keys', '--with-colons')
    $primary = @()
    $signing = @()
    $section = ''
    $canSign = $false
    foreach ($line in $lines) {
        $f = $line.Split(':')
        if ($f[0] -in @('sec', 'ssb')) {
            $section = $f[0]
            $canSign = $f.Length -gt 11 -and $f[11] -cmatch '[sS]'
        } elseif ($f[0] -eq 'fpr' -and $section -and $f.Length -gt 9) {
            $fpr = ($f[9] -replace '\s+', '').ToUpperInvariant()
            if ($section -eq 'sec') { $primary += $fpr }
            if ($canSign) { $signing += $fpr }
            $section = ''
        }
    }
    if (-not $primary) { throw 'No GPG secret key found in keyring.' }

    $wanted = ($RequestedKeyId -replace '\s+|^0[xX]', '').ToUpperInvariant()
    if ($wanted) {
        $hits = @((@($primary) + @($signing) | Select-Object -Unique) | Where-Object { $_ -eq $wanted -or $_.EndsWith($wanted, [StringComparison]::Ordinal) })
        if ($hits.Count -eq 1) { return $hits[0] }
        if ($hits.Count -gt 1) { throw "LINUX_GPG_KEY_ID '$RequestedKeyId' matches multiple keys; pass the full 40-char fingerprint." }
        throw "Requested GPG secret key '$RequestedKeyId' was not found in the keyring."
    }
    if ($primary.Count -eq 1) { return $primary[0] }
    throw "Multiple GPG secret keys found ($($primary -join ', ')). Specify LINUX_GPG_KEY_ID."
}

function Assert-GpgArmoredSignatureFile([Parameter(Mandatory)][string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing GPG signature file: $Path" }
    $text = Get-Content -Raw -LiteralPath $Path
    if (-not $text -or $text -notmatch '-----BEGIN PGP SIGNATURE-----' -or $text -notmatch '-----END PGP SIGNATURE-----') {
        throw "Invalid ASCII-armored PGP signature file: $Path"
    }
}

function New-LinuxDetachedSignature {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string]$KeyId,
        [string]$OutputPath = '',
        [string]$HomeDir = '',
        [string]$Passphrase = '',
        [switch]$Batch
    )
    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) { throw "Cannot sign missing file: $FilePath" }
    if (-not $OutputPath) { $OutputPath = $FilePath + '.asc' }
    if (Test-Path -LiteralPath $OutputPath) { Remove-Item -LiteralPath $OutputPath -Force }
    $null = Invoke-Gpg -HomeDir $HomeDir -Passphrase $Passphrase -Batch:$Batch -Arguments @(
        '--armor', '--detach-sign', '--digest-algo', 'SHA256', '--local-user', $KeyId, '--output', $OutputPath, $FilePath
    )
    Assert-GpgArmoredSignatureFile $OutputPath
    return $OutputPath
}
