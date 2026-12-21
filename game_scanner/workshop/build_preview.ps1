$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$modRoot = Join-Path $PSScriptRoot 'DubSync Teardown PTBR'
$background = Join-Path $PSScriptRoot 'preview_art.png'
$output = Join-Path $modRoot 'preview.jpg'

if (-not (Test-Path -LiteralPath $background)) { throw "Arte de fundo não encontrada: $background" }
New-Item -ItemType Directory -Force -Path $modRoot | Out-Null

$canvas = [System.Drawing.Bitmap]::new(960, 540, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$graphics = [System.Drawing.Graphics]::FromImage($canvas)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
$graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$sourceImage = [System.Drawing.Image]::FromFile($background)
try {
    $targetRatio = 16.0 / 9.0
    $sourceRatio = $sourceImage.Width / [double]$sourceImage.Height
    if ($sourceRatio -gt $targetRatio) {
        $cropWidth = [int]($sourceImage.Height * $targetRatio)
        $cropX = [int](($sourceImage.Width - $cropWidth) / 2)
        $sourceRect = [System.Drawing.Rectangle]::new($cropX, 0, $cropWidth, $sourceImage.Height)
    } else {
        $cropHeight = [int]($sourceImage.Width / $targetRatio)
        $cropY = [int](($sourceImage.Height - $cropHeight) / 2)
        $sourceRect = [System.Drawing.Rectangle]::new(0, $cropY, $sourceImage.Width, $cropHeight)
    }
    $graphics.DrawImage($sourceImage, [System.Drawing.Rectangle]::new(0, 0, 960, 540), $sourceRect, [System.Drawing.GraphicsUnit]::Pixel)

    $panelRect = [System.Drawing.Rectangle]::new(0, 0, 560, 540)
    $panel = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
        $panelRect,
        [System.Drawing.Color]::FromArgb(238, 6, 14, 30),
        [System.Drawing.Color]::FromArgb(0, 6, 14, 30),
        0.0
    )
    $graphics.FillRectangle($panel, $panelRect)
    $panel.Dispose()

    $titleFont = [System.Drawing.Font]::new('Segoe UI', 14, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $gameNameFont = [System.Drawing.Font]::new('Segoe UI', 54, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $subtitleFont = [System.Drawing.Font]::new('Segoe UI', 37, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $detailFont = [System.Drawing.Font]::new('Segoe UI', 17, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $white = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(248, 250, 255))
    $muted = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(175, 195, 221))
    $cyan = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(25, 180, 255))

    $graphics.DrawString('DUBSYNC  |  LOCALIZACAO DE JOGOS', $titleFont, $cyan, 54, 92)
    $graphics.DrawString('TEARDOWN', $gameNameFont, $white, 54, 157)
    $graphics.DrawString('Tradução Pt-Br', $subtitleFont, $white, 52, 260)
    $graphics.FillRectangle($cyan, [System.Drawing.RectangleF]::new(56, 324, 168, 5))
    $graphics.DrawString('Jogo base + DLC Folkrace', $detailFont, $muted, 53, 347)

    $encoder = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -eq 'image/jpeg' | Select-Object -First 1
    $parameters = [System.Drawing.Imaging.EncoderParameters]::new(1)
    $parameters.Param[0] = [System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality, [long]94)
    $canvas.Save($output, $encoder, $parameters)
    $parameters.Dispose()
    $titleFont.Dispose(); $gameNameFont.Dispose(); $subtitleFont.Dispose(); $detailFont.Dispose()
    $white.Dispose(); $muted.Dispose(); $cyan.Dispose()
} finally {
    $sourceImage.Dispose()
    $graphics.Dispose()
    $canvas.Dispose()
}
Get-Item -LiteralPath $output | Select-Object FullName, Length
