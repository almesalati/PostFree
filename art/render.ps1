using namespace System.Windows
using namespace System.Windows.Media
using namespace System.Windows.Media.Imaging
# Renders the logo (src/PostFree.Desktop/Assets/Logo.xaml) to every raster the build uses:
#   src/PostFree.Desktop/Assets/PostFree.ico   app/exe/installer icon, 16-256 px
#   art/png/postfree-<size>.png                docs and listings
#   installer/wizard-*.bmp                     Inno Setup wizard images (100% and 200% DPI)
# Run after editing Logo.xaml:  pwsh -STA -File art/render.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$root = Split-Path $PSScriptRoot
$logo = ([Markup.XamlReader]::Parse((Get-Content -Raw "$root/src/PostFree.Desktop/Assets/Logo.xaml")))['LogoImage']

function Render([int]$w, [int]$h, $background, [Rect]$logoRect) {
    $visual = [DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    if ($background) { $dc.DrawRectangle($background, $null, [Rect]::new(0, 0, $w, $h)) }
    $dc.DrawImage($logo, $logoRect)
    $dc.Close()
    $bmp = [RenderTargetBitmap]::new($w, $h, 96, 96, [PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $bmp
}

function Save($encoder, $bitmap, [string]$path) {
    $encoder.Frames.Add([BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    $encoder.Save($stream)
    if ($path) { [IO.File]::WriteAllBytes($path, $stream.ToArray()) }
    $stream.ToArray()
}

function Square([int]$size) { Render $size $size $null ([Rect]::new(0, 0, $size, $size)) }

# ICO with PNG-compressed entries (supported since Vista; the compiler embeds it as-is).
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$pngs = foreach ($s in $sizes) { , (Save ([PngBitmapEncoder]::new()) (Square $s) $null) }
$ico = [IO.MemoryStream]::new()
$w = [IO.BinaryWriter]::new($ico)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = [byte]($sizes[$i] % 256)   # 0 means 256
    $w.Write($dim); $w.Write($dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write([byte[]]$p) }
$w.Flush()
[IO.File]::WriteAllBytes("$root/src/PostFree.Desktop/Assets/PostFree.ico", $ico.ToArray())

New-Item -ItemType Directory -Force "$root/art/png" | Out-Null
foreach ($s in 32, 64, 128, 256, 512, 1024) {
    Save ([PngBitmapEncoder]::new()) (Square $s) "$root/art/png/postfree-$s.png" | Out-Null
}

# Inno Setup wants opaque 24-bit bitmaps: the tall side panel and the small header image.
$panel = [SolidColorBrush]::new([Color]::FromRgb(0x0F, 0x17, 0x2A))
foreach ($scale in 1, 2) {
    $pw = 164 * $scale; $ph = 314 * $scale; $ls = 112 * $scale
    $large = Render $pw $ph $panel ([Rect]::new(($pw - $ls) / 2, ($ph - $ls) / 2 - 24 * $scale, $ls, $ls))
    Save ([BmpBitmapEncoder]::new()) ([FormatConvertedBitmap]::new($large, [PixelFormats]::Bgr24, $null, 0)) "$root/installer/wizard-$(100 * $scale).bmp" | Out-Null
    $sw = 55 * $scale; $sh = 58 * $scale; $ss = 48 * $scale
    $small = Render $sw $sh ([Brushes]::White) ([Rect]::new(($sw - $ss) / 2, ($sh - $ss) / 2, $ss, $ss))
    Save ([BmpBitmapEncoder]::new()) ([FormatConvertedBitmap]::new($small, [PixelFormats]::Bgr24, $null, 0)) "$root/installer/wizard-small-$(100 * $scale).bmp" | Out-Null
}
"Rendered icon, PNGs and installer bitmaps."
