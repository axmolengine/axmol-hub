param(
    [string]$LogoSource = "$PSScriptRoot/../src/AxmolHub/Assets/hub-icon.png",
    [string]$WizardOutput = "$PSScriptRoot/nsis-wizard.bmp",
    [string]$HeaderOutput = "$PSScriptRoot/nsis-header.bmp",
    [string]$PreviewDir = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Add-RadialGlow([Drawing.Graphics]$g, [float]$cx, [float]$cy, [float]$radius, [Drawing.Color]$centerColor) {
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    try {
        $path.AddEllipse($cx - $radius, $cy - $radius, $radius * 2, $radius * 2)
        $brush = New-Object Drawing.Drawing2D.PathGradientBrush($path)
        try {
            $brush.CenterPoint = New-Object Drawing.PointF($cx, $cy)
            $brush.CenterColor = $centerColor
            $brush.SurroundColors = @([Drawing.Color]::FromArgb(0, $centerColor.R, $centerColor.G, $centerColor.B))
            $g.FillPath($brush, $path)
        } finally { $brush.Dispose() }
    } finally { $path.Dispose() }
}

function Save-Bmp24([Drawing.Bitmap]$source, [string]$path) {
    $bmp24 = New-Object Drawing.Bitmap($source.Width, $source.Height, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
    try {
        $g24 = [Drawing.Graphics]::FromImage($bmp24)
        try {
            $g24.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
            $g24.DrawImageUnscaled($source, 0, 0)
        } finally { $g24.Dispose() }
        $bmp24.Save([IO.Path]::GetFullPath($path), [Drawing.Imaging.ImageFormat]::Bmp)
    } finally { $bmp24.Dispose() }
}

$logo = [Drawing.Image]::FromFile((Resolve-Path -LiteralPath $LogoSource).Path)
try {
    # 1. Wizard sidebar artwork (328x628 = 2x of 164x314 for sharp HiDPI rendering in MUI2).
    $w = 328
    $h = 628
    $wizard = New-Object Drawing.Bitmap($w, $h, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [Drawing.Graphics]::FromImage($wizard)
        try {
            $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit

            # Deep obsidian-slate vertical base matching Hub.SurfaceChrome (#14161A) and icon obsidian (#101216).
            $bgRect = New-Object Drawing.RectangleF(0, 0, $w, $h)
            $bgBrush = New-Object Drawing.Drawing2D.LinearGradientBrush(
                (New-Object Drawing.PointF(0, 0)),
                (New-Object Drawing.PointF($w, $h)),
                [Drawing.Color]::FromArgb(255, 16, 18, 24),
                [Drawing.Color]::FromArgb(255, 18, 22, 32)
            )
            try {
                $blend = New-Object Drawing.Drawing2D.ColorBlend
                $blend.Colors = @(
                    [Drawing.Color]::FromArgb(255, 16, 18, 24),
                    [Drawing.Color]::FromArgb(255, 22, 26, 38),
                    [Drawing.Color]::FromArgb(255, 15, 19, 28)
                )
                $blend.Positions = @(0.0, 0.45, 1.0)
                $bgBrush.InterpolationColors = $blend
                $g.FillRectangle($bgBrush, $bgRect)
            } finally { $bgBrush.Dispose() }

            # Subtle brand spectrum aurora glows derived from hub-icon.svg (#A845D8, #6470EE, #3EC8F5).
            $logoCenterX = 164.0
            $logoCenterY = 292.0
            Add-RadialGlow $g 48 150 245 ([Drawing.Color]::FromArgb(52, 168, 69, 216))
            Add-RadialGlow $g $logoCenterX $logoCenterY 210 ([Drawing.Color]::FromArgb(48, 100, 112, 238))
            Add-RadialGlow $g 292 485 260 ([Drawing.Color]::FromArgb(46, 62, 200, 245))
            Add-RadialGlow $g $logoCenterX $logoCenterY 125 ([Drawing.Color]::FromArgb(32, 159, 232, 255))

            # Minimal precision dot matrix (developer-tool atmosphere, ultra-low contrast).
            $dotBrush = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb(14, 236, 239, 244))
            try {
                for ($gy = 24; $gy -lt $h; $gy += 24) {
                    for ($gx = 20; $gx -lt $w; $gx += 24) {
                        $g.FillEllipse($dotBrush, [float]($gx - 1), [float]($gy - 1), 2.0, 2.0)
                    }
                }
            } finally { $dotBrush.Dispose() }

            # Delicate concentric halo rings centered behind the main logo.
            foreach ($ring in @(
                @{ R = 108.0; Alpha = 28 },
                @{ R = 148.0; Alpha = 15 }
            )) {
                $ringPen = New-Object Drawing.Pen([Drawing.Color]::FromArgb($ring.Alpha, 159, 232, 255), 2.4)
                try {
                    $r = $ring.R
                    $g.DrawEllipse($ringPen, [float]($logoCenterX - $r), [float]($logoCenterY - $r), [float]($r * 2), [float]($r * 2))
                } finally { $ringPen.Dispose() }
            }

            # Soft drop shadow and crisp Axmol Hub logo (minimal, no extra chrome).
            $logoSize = 152.0
            $logoX = [float]($logoCenterX - $logoSize / 2.0)
            $logoY = [float]($logoCenterY - $logoSize / 2.0)
            for ($s = 5; $s -ge 1; $s--) {
                $pad = $s * 3.5
                $shadowPath = New-RoundedRectPath ($logoX - $pad) ($logoY - $pad + 7) ($logoSize + $pad * 2) ($logoSize + $pad * 2) (34.0 + $pad * 0.4)
                $shadowBrush = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb(18, 0, 0, 0))
                try { $g.FillPath($shadowBrush, $shadowPath) } finally { $shadowBrush.Dispose(); $shadowPath.Dispose() }
            }
            $g.DrawImage($logo, $logoX, $logoY, $logoSize, $logoSize)

            # Crisp right divider edge against the white MUI2 dialog surface.
            $edgePen = New-Object Drawing.Pen([Drawing.Color]::FromArgb(255, 38, 42, 54), 2.0)
            try { $g.DrawLine($edgePen, $w - 1, 0, $w - 1, $h) } finally { $edgePen.Dispose() }
        } finally { $g.Dispose() }

        Save-Bmp24 $wizard $WizardOutput
        if (-not [string]::IsNullOrWhiteSpace($PreviewDir)) {
            New-Item -ItemType Directory -Force -Path $PreviewDir | Out-Null
            $wizard.Save((Join-Path $PreviewDir 'nsis-wizard-preview.png'), [Drawing.Imaging.ImageFormat]::Png)
        }
    } finally { $wizard.Dispose() }

    # 2. Header banner artwork (300x114 = 2x of 150x57, right-aligned on white MUI2 header).
    $hw = 300
    $hh = 114
    $header = New-Object Drawing.Bitmap($hw, $hh, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $hg = [Drawing.Graphics]::FromImage($header)
        try {
            $hg.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $hg.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $hg.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $hg.Clear([Drawing.Color]::White)

            # Subtle cool-tint wash fading from transparent left to faint brand tint on the right.
            $washBrush = New-Object Drawing.Drawing2D.LinearGradientBrush(
                (New-Object Drawing.PointF(120, 0)),
                (New-Object Drawing.PointF($hw, $hh)),
                [Drawing.Color]::FromArgb(0, 100, 112, 238),
                [Drawing.Color]::FromArgb(16, 62, 200, 245)
            )
            try { $hg.FillRectangle($washBrush, 120, 0, $hw - 120, $hh) } finally { $washBrush.Dispose() }

            $hLogoSize = 76.0
            $hLogoX = [float]($hw - $hLogoSize - 24.0)
            $hLogoY = [float](($hh - $hLogoSize) / 2.0)
            $hg.DrawImage($logo, $hLogoX, $hLogoY, $hLogoSize, $hLogoSize)
        } finally { $hg.Dispose() }

        Save-Bmp24 $header $HeaderOutput
        if (-not [string]::IsNullOrWhiteSpace($PreviewDir)) {
            $header.Save((Join-Path $PreviewDir 'nsis-header-preview.png'), [Drawing.Imaging.ImageFormat]::Png)
        }
    } finally { $header.Dispose() }
} finally {
    $logo.Dispose()
}

Write-Output "Built NSIS artwork: $WizardOutput ($( (Get-Item -LiteralPath $WizardOutput).Length ) bytes), $HeaderOutput ($( (Get-Item -LiteralPath $HeaderOutput).Length ) bytes)"
