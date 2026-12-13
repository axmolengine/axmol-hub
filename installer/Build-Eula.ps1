param(
    [string]$SourceDir = "$PSScriptRoot/eula",
    [string]$OutputDir = "$PSScriptRoot/eula"
)
$ErrorActionPreference = 'Stop'

# Pure PowerShell Markdown-to-RTF generator for NSIS MUI2 LicenseLangString pages.
# Compatible with both Windows PowerShell 5.1 and PowerShell 7+ with zero external dependencies.

function ConvertTo-RtfEscaped([string]$Text) {
    $sb = [Text.StringBuilder]::new($Text.Length * 2)
    foreach ($ch in $Text.ToCharArray()) {
        $code = [int]$ch
        if ($ch -eq '\') {
            [void]$sb.Append('\\')
        } elseif ($ch -eq '{') {
            [void]$sb.Append('\{')
        } elseif ($ch -eq '}') {
            [void]$sb.Append('\}')
        } elseif ($code -ge 0x20 -and $code -le 0x7E) {
            [void]$sb.Append($ch)
        } else {
            # RTF \uN expects a signed 16-bit integer followed by \uc1 fallback char '?'.
            $signed = if ($code -gt 32767) { $code - 65536 } else { $code }
            [void]$sb.Append('\u').Append($signed).Append('?')
        }
    }
    return $sb.ToString()
}

function ConvertTo-RtfInline([string]$Text) {
    # Normalize inline Markdown links [label](url) before escaping.
    $normalized = [regex]::Replace($Text, '\[([^\]]+)\]\(([^)]+)\)', {
        param($m)
        $label = $m.Groups[1].Value
        $url = $m.Groups[2].Value
        if ($label -eq $url) { return $url }
        return "$label ($url)"
    })

    # Support **bold** and `code` spans without introducing nested parser complexity.
    $pattern = '\*\*([^*]+)\*\*|`([^`]+)`'
    $sb = [Text.StringBuilder]::new($normalized.Length * 2)
    $pos = 0
    foreach ($match in [regex]::Matches($normalized, $pattern)) {
        if ($match.Index -gt $pos) {
            [void]$sb.Append((ConvertTo-RtfEscaped $normalized.Substring($pos, $match.Index - $pos)))
        }
        if ($match.Groups[1].Success) {
            [void]$sb.Append('{\b ').Append((ConvertTo-RtfEscaped $match.Groups[1].Value)).Append('}')
        } else {
            [void]$sb.Append((ConvertTo-RtfEscaped $match.Groups[2].Value))
        }
        $pos = $match.Index + $match.Length
    }
    if ($pos -lt $normalized.Length) {
        [void]$sb.Append((ConvertTo-RtfEscaped $normalized.Substring($pos)))
    }
    return $sb.ToString()
}

function Convert-MarkdownToRtf {
    param(
        [Parameter(Mandatory)][string]$MarkdownPath,
        [Parameter(Mandatory)][string]$RtfPath,
        [Parameter(Mandatory)][int]$CodePage,
        [Parameter(Mandatory)][int]$Charset,
        [Parameter(Mandatory)][string]$FontName
    )

    if (-not (Test-Path -LiteralPath $MarkdownPath -PathType Leaf)) {
        throw "EULA Markdown source not found: $MarkdownPath"
    }

    $raw = [IO.File]::ReadAllText($MarkdownPath, [Text.UTF8Encoding]::new($false))
    $lines = $raw.Replace("`r`n", "`n").Replace("`r", "`n").Split("`n")

    $blocks = [System.Collections.Generic.List[string]]::new()
    $paraLines = [System.Collections.Generic.List[string]]::new()

    $flushParagraph = {
        if ($paraLines.Count -gt 0) {
            $joined = ($paraLines -join ' ').Trim()
            if ($joined.Length -gt 0) {
                $blocks.Add('\pard\sa100\sl250\slmult1\cf2\f0\fs18 ' + (ConvertTo-RtfInline $joined) + '\par')
            }
            $paraLines.Clear()
        }
    }

    foreach ($line in $lines) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0) {
            & $flushParagraph
            continue
        }
        if ($trimmed -match '^#\s+(.+)$') {
            & $flushParagraph
            $blocks.Add('\pard\sa160\sl260\slmult1\cf1\f0\b\fs22 ' + (ConvertTo-RtfInline $Matches[1].Trim()) + '\b0\par')
            continue
        }
        if ($trimmed -match '^##\s+(.+)$') {
            & $flushParagraph
            $blocks.Add('\pard\sb120\sa60\sl250\slmult1\cf1\f0\b\fs19 ' + (ConvertTo-RtfInline $Matches[1].Trim()) + '\b0\par')
            continue
        }
        if ($trimmed -match '^###\s+(.+)$') {
            & $flushParagraph
            $blocks.Add('\pard\sb80\sa40\sl250\slmult1\cf1\f0\b\fs18 ' + (ConvertTo-RtfInline $Matches[1].Trim()) + '\b0\par')
            continue
        }
        if ($trimmed -match '^[-*]\s+(.+)$') {
            & $flushParagraph
            $blocks.Add('\pard\li240\fi-160\sa80\sl250\slmult1\cf2\f0\fs18 \u8226?  ' + (ConvertTo-RtfInline $Matches[1].Trim()) + '\par')
            continue
        }
        $paraLines.Add($trimmed)
    }
    & $flushParagraph

    if ($blocks.Count -eq 0) {
        throw "EULA Markdown source produced no content: $MarkdownPath"
    }

    $header = "{\rtf1\ansi\ansicpg$CodePage\deff0\nouicompat{\fonttbl{\f0\fnil\fcharset$Charset $FontName;}}{\colortbl;\red24\green28\blue36;\red68\green76\blue92;}\viewkind4\uc1"
    $rtfLines = [System.Collections.Generic.List[string]]::new()
    $rtfLines.Add($header + $blocks[0])
    for ($i = 1; $i -lt $blocks.Count; $i++) {
        $rtfLines.Add($blocks[$i])
    }
    $rtfLines.Add('}')

    $outDir = Split-Path -Parent $RtfPath
    if (-not [string]::IsNullOrWhiteSpace($outDir)) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    }
    $content = ($rtfLines -join "`n") + "`n"
    [IO.File]::WriteAllText($RtfPath, $content, [Text.Encoding]::ASCII)
}

$targets = @(
    @{ Name = 'eula-en-us'; CodePage = 1252; Charset = 0;   Font = 'Segoe UI' },
    @{ Name = 'eula-zh-cn'; CodePage = 936;  Charset = 134; Font = 'Microsoft YaHei' }
)

$built = [System.Collections.Generic.List[string]]::new()
foreach ($t in $targets) {
    $src = Join-Path $SourceDir ($t.Name + '.md')
    $dst = Join-Path $OutputDir ($t.Name + '.rtf')
    Convert-MarkdownToRtf -MarkdownPath $src -RtfPath $dst -CodePage $t.CodePage -Charset $t.Charset -FontName $t.Font
    $built.Add("$dst ($((Get-Item -LiteralPath $dst).Length) bytes)")
}

Write-Output ("Built NSIS EULA RTFs: " + ($built -join ', '))
