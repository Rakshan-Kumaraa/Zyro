Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
$appAssetsDir = Join-Path $repoRoot "src\Zyro.App\Assets"
New-Item -ItemType Directory -Force -Path $appAssetsDir | Out-Null

function New-RoundedRectPath {
    param([float]$X, [float]$Y, [float]$Width, [float]$Height, [float]$Radius)

    $diameter = $Radius * 2.0
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $path.AddArc($X, $Y, $diameter, $diameter, 180, 90)
    $path.AddArc($X + $Width - $diameter, $Y, $diameter, $diameter, 270, 90)
    $path.AddArc($X + $Width - $diameter, $Y + $Height - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($X, $Y + $Height - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    return $path
}

function Draw-ZyroEmblem {
    param([System.Drawing.Graphics]$Graphics, [float]$X, [float]$Y, [float]$Size)

    $padding = $Size * 0.04
    $box = $Size - ($padding * 2.0)
    $radius = $box * 0.24
    $rect = [System.Drawing.RectangleF]::new($X + $padding, $Y + $padding, $box, $box)
    $squircle = New-RoundedRectPath $rect.X $rect.Y $rect.Width $rect.Height $radius

    $background = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
        $rect,
        [System.Drawing.Color]::FromArgb(255, 22, 28, 42),
        [System.Drawing.Color]::FromArgb(255, 11, 14, 22),
        45.0
    )
    $Graphics.FillPath($background, $squircle)
    $background.Dispose()

    $Graphics.SetClip($squircle)
    $glow1 = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(55, 45, 140, 255))
    $Graphics.FillEllipse($glow1, $X + $Size * 0.10, $Y - $Size * 0.12, $Size * 0.95, $Size * 0.75)
    $glow1.Dispose()
    $glow2 = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(40, 99, 102, 241))
    $Graphics.FillEllipse($glow2, $X - $Size * 0.15, $Y + $Size * 0.45, $Size * 0.85, $Size * 0.70)
    $glow2.Dispose()
    $Graphics.ResetClip()

    $rim = [System.Drawing.Pen]::new(
        [System.Drawing.Color]::FromArgb(115, 145, 200, 255),
        [Math]::Max(1.0, $Size * 0.032)
    )
    $Graphics.DrawPath($rim, $squircle)
    $rim.Dispose()
    $squircle.Dispose()

    $glyph = [System.Drawing.Pen]::new([System.Drawing.Color]::White, [Math]::Max(1.8, $Size * 0.115))
    $glyph.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $glyph.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $glyph.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $points = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($X + $Size * 0.28, $Y + $Size * 0.30),
        [System.Drawing.PointF]::new($X + $Size * 0.72, $Y + $Size * 0.30),
        [System.Drawing.PointF]::new($X + $Size * 0.28, $Y + $Size * 0.70),
        [System.Drawing.PointF]::new($X + $Size * 0.72, $Y + $Size * 0.70)
    )
    $Graphics.DrawLines($glyph, $points)
    $glyph.Dispose()

    if ($Size -ge 24) {
        $dotSize = $Size * 0.125
        $dots = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(255, 72, 180, 255))
        $Graphics.FillEllipse($dots, $X + $Size * 0.17, $Y + $Size * 0.48, $dotSize, $dotSize)
        $Graphics.FillEllipse($dots, $X + $Size * 0.70, $Y + $Size * 0.39, $dotSize, $dotSize)
        $dots.Dispose()
    }
}

function Convert-BitmapToDibPayload {
    param([System.Drawing.Bitmap]$Bitmap)

    $size = $Bitmap.Width
    $stream = [System.IO.MemoryStream]::new()
    $writer = [System.IO.BinaryWriter]::new($stream)
    $writer.Write([int32]40)
    $writer.Write([int32]$size)
    $writer.Write([int32]($size * 2))
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([int32]0)
    $writer.Write([int32]($size * $size * 4))
    $writer.Write([int32]0)
    $writer.Write([int32]0)
    $writer.Write([int32]0)
    $writer.Write([int32]0)

    for ($y = $size - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $size; $x++) {
            $color = $Bitmap.GetPixel($x, $y)
            $writer.Write([byte]$color.B)
            $writer.Write([byte]$color.G)
            $writer.Write([byte]$color.R)
            $writer.Write([byte]$color.A)
        }
    }

    $rowBytes = [int]([Math]::Floor(($size + 31) / 32) * 4)
    $writer.Write([byte[]]::new($rowBytes * $size))
    $writer.Flush()
    $payload = $stream.ToArray()
    $writer.Dispose()
    $stream.Dispose()
    return ,$payload
}

$sizes = @(16, 32, 48, 64, 256)
$entries = @()
foreach ($size in $sizes) {
    $bitmap = [System.Drawing.Bitmap]::new(
        $size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb
    )
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.Clear([System.Drawing.Color]::Transparent)
    Draw-ZyroEmblem $graphics 0 0 $size
    $graphics.Dispose()

    if ($size -eq 256) {
        $pngStream = [System.IO.MemoryStream]::new()
        $bitmap.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
        $data = $pngStream.ToArray()
        $pngStream.Dispose()
    }
    else {
        $data = Convert-BitmapToDibPayload $bitmap
    }

    $bitmap.Dispose()
    $entries += [PSCustomObject]@{ Size = $size; Data = $data }
}

$iconPath = Join-Path $appAssetsDir "Zyro.ico"
$iconStream = [System.IO.File]::Open($iconPath, [System.IO.FileMode]::Create)
$iconWriter = [System.IO.BinaryWriter]::new($iconStream)
$iconWriter.Write([uint16]0)
$iconWriter.Write([uint16]1)
$iconWriter.Write([uint16]$entries.Count)
$offset = 6 + (16 * $entries.Count)
foreach ($entry in $entries) {
    $dimension = if ($entry.Size -eq 256) { [byte]0 } else { [byte]$entry.Size }
    $iconWriter.Write($dimension)
    $iconWriter.Write($dimension)
    $iconWriter.Write([byte]0)
    $iconWriter.Write([byte]0)
    $iconWriter.Write([uint16]1)
    $iconWriter.Write([uint16]32)
    $iconWriter.Write([uint32]$entry.Data.Length)
    $iconWriter.Write([uint32]$offset)
    $offset += $entry.Data.Length
}
foreach ($entry in $entries) {
    $iconWriter.Write($entry.Data)
}
$iconWriter.Dispose()
$iconStream.Dispose()

$sidebar = [System.Drawing.Bitmap]::new(164, 314, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$sidebarGraphics = [System.Drawing.Graphics]::FromImage($sidebar)
$sidebarGraphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$sidebarGraphics.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$sidebarRect = [System.Drawing.RectangleF]::new(0, 0, 164, 314)
$sidebarBackground = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
    $sidebarRect,
    [System.Drawing.Color]::FromArgb(255, 13, 16, 24),
    [System.Drawing.Color]::FromArgb(255, 19, 24, 38),
    110.0
)
$sidebarGraphics.FillRectangle($sidebarBackground, $sidebarRect)
$sidebarBackground.Dispose()

foreach ($orb in @(
    @{ X = -35; Y = -20; W = 180; H = 180; A = 40; R = 45; G = 140; B = 255 },
    @{ X = 35; Y = 175; W = 170; H = 170; A = 35; R = 99; G = 102; B = 241 }
)) {
    $brush = [System.Drawing.SolidBrush]::new(
        [System.Drawing.Color]::FromArgb($orb.A, $orb.R, $orb.G, $orb.B)
    )
    $sidebarGraphics.FillEllipse($brush, $orb.X, $orb.Y, $orb.W, $orb.H)
    $brush.Dispose()
}

$card = New-RoundedRectPath 14 24 136 266 18
$cardFill = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(46, 255, 255, 255))
$cardRim = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(72, 255, 255, 255), 1.0)
$sidebarGraphics.FillPath($cardFill, $card)
$sidebarGraphics.DrawPath($cardRim, $card)
$cardFill.Dispose()
$cardRim.Dispose()
$card.Dispose()

Draw-ZyroEmblem $sidebarGraphics 46 58 72
$format = [System.Drawing.StringFormat]::new()
$format.Alignment = [System.Drawing.StringAlignment]::Center
$titleFont = [System.Drawing.Font]::new("Segoe UI", 16, [System.Drawing.FontStyle]::Bold)
$subtitleFont = [System.Drawing.Font]::new("Segoe UI", 8.5, [System.Drawing.FontStyle]::Regular)
$versionFont = [System.Drawing.Font]::new("Segoe UI", 8, [System.Drawing.FontStyle]::Bold)
$white = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(245, 248, 255))
$muted = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(175, 190, 215))
$accent = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(90, 180, 255))
$sidebarGraphics.DrawString("ZYRO", $titleFont, $white, [System.Drawing.RectangleF]::new(14, 144, 136, 30), $format)
$sidebarGraphics.DrawString("Dual Audio Router", $subtitleFont, $muted, [System.Drawing.RectangleF]::new(14, 174, 136, 22), $format)
$sidebarGraphics.DrawString("Bluetooth - USB-C - Wired", $subtitleFont, $muted, [System.Drawing.RectangleF]::new(14, 216, 136, 22), $format)
$sidebarGraphics.DrawString("v1.0.0 - Windows", $versionFont, $accent, [System.Drawing.RectangleF]::new(14, 256, 136, 20), $format)
$titleFont.Dispose()
$subtitleFont.Dispose()
$versionFont.Dispose()
$white.Dispose()
$muted.Dispose()
$accent.Dispose()
$format.Dispose()
$sidebarGraphics.Dispose()
$sidebarPath = Join-Path $PSScriptRoot "WizardSidebar.bmp"
$sidebar.Save($sidebarPath, [System.Drawing.Imaging.ImageFormat]::Bmp)
$sidebar.Dispose()

$small = [System.Drawing.Bitmap]::new(55, 55, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$smallGraphics = [System.Drawing.Graphics]::FromImage($small)
$smallGraphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$smallGraphics.Clear([System.Drawing.Color]::FromArgb(255, 16, 20, 30))
Draw-ZyroEmblem $smallGraphics 4 4 47
$smallGraphics.Dispose()
$smallPath = Join-Path $PSScriptRoot "WizardSmall.bmp"
$small.Save($smallPath, [System.Drawing.Imaging.ImageFormat]::Bmp)
$small.Dispose()

Write-Host "Generated successfully:" -ForegroundColor Green
Write-Host "  - $iconPath"
Write-Host "  - $sidebarPath"
Write-Host "  - $smallPath"
