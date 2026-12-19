<#
Tạo icon Coanda Get (hướng 4 "Tải tiếp") từ hình học gốc trên lưới 128, ra:
  src/IdmFake.App/Assets/CoandaGet.ico   (16..256, dùng cho exe, cửa sổ, thanh tác vụ)
  src/IdmFake.App/Assets/CoandaGet-mark.png (256, logo trong app)
  extension/icons/icon-{16,32,48,128}.png
Vẽ bằng WPF để không cần thư viện ngoài. Chạy lại script này khi đổi hình.
#>
Add-Type -AssemblyName PresentationCore, WindowsBase

$root = Split-Path -Parent $PSScriptRoot
$fg = [Windows.Media.Color]::FromRgb(0xF5, 0xF5, 0xF5)
$tileColor = [Windows.Media.Color]::FromRgb(0x0A, 0x0A, 0x0A)
$edgeColor = [Windows.Media.Color]::FromRgb(0x33, 0x33, 0x33)

# Vẽ hình trên lưới 128. Cỡ nhỏ (<= 24 px) dùng nét dày hơn và ít lề hơn,
# vì nét 12/128 ở 16 px chỉ còn 1,5 px và bị mờ khi khử răng cưa.
function New-IconBitmap([int]$size, [bool]$tile) {
    $small = $size -le 24
    $stroke = if ($small) { 16 } else { 12 }
    $glyphScale = if ($tile) { if ($small) { 0.92 } else { 0.84 } } else { 1.0 }
    $dv = New-Object Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    if ($tile) {
        $r = $size * 0.22
        $edge = [Windows.Media.Pen]::new([Windows.Media.SolidColorBrush]::new($edgeColor), [Math]::Max(1, $size / 128))
        $half = $edge.Thickness / 2
        $dc.DrawRoundedRectangle([Windows.Media.SolidColorBrush]::new($tileColor), $edge,
            ([Windows.Rect]::new($half, $half, $size - 2 * $half, $size - 2 * $half)), $r, $r)
    }
    $s = $size / 128.0 * $glyphScale
    $off = ($size - 128 * $s) / 2
    $dc.PushTransform(([Windows.Media.MatrixTransform]::new($s, 0, 0, $s, $off, $off + 4 * $s)))
    $brush = [Windows.Media.SolidColorBrush]::new($fg)
    $pen = [Windows.Media.Pen]::new($brush, $stroke)
    $pen.StartLineCap = 'Flat'; $pen.EndLineCap = 'Flat'; $pen.LineJoin = 'Miter'
    $dc.DrawGeometry($null, $pen, [Windows.Media.Geometry]::Parse('M64,14 V70'))
    $dc.DrawGeometry($null, $pen, [Windows.Media.Geometry]::Parse('M38,46 L64,72 L90,46'))
    $barH = if ($small) { 16 } else { 12 }
    $dc.DrawRectangle($brush, $null, ([Windows.Rect]::new(16, 94, 62, $barH)))
    $dc.PushOpacity(0.4)
    $dc.DrawRectangle($brush, $null, ([Windows.Rect]::new(84, 94, 28, $barH)))
    $dc.Pop(); $dc.Pop(); $dc.Close()
    $bmp = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($dv)
    return $bmp
}

function Get-PngBytes($bmp) {
    $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object IO.MemoryStream
    $enc.Save($ms)
    return , $ms.ToArray()
}

# ICO chứa ảnh PNG cho từng cỡ (Windows Vista trở lên đọc được).
function Write-Ico([string]$path, [int[]]$sizes) {
    $images = foreach ($sz in $sizes) { , (Get-PngBytes (New-IconBitmap $sz $true)) }
    $fs = [IO.File]::Create($path)
    $w = New-Object IO.BinaryWriter $fs
    $w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([UInt16]1); $w.Write([UInt16]32)
        $w.Write([UInt32]$images[$i].Length); $w.Write([UInt32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($img in $images) { $w.Write($img) }
    $w.Close()
}

$assets = Join-Path $root 'src\IdmFake.App\Assets'
$extIcons = Join-Path $root 'extension\icons'
New-Item -ItemType Directory -Force $assets, $extIcons | Out-Null

Write-Ico (Join-Path $assets 'CoandaGet.ico') @(16, 20, 24, 32, 40, 48, 64, 128, 256)
[IO.File]::WriteAllBytes((Join-Path $assets 'CoandaGet-mark.png'), (Get-PngBytes (New-IconBitmap 256 $false)))
foreach ($sz in 16, 32, 48, 128) {
    [IO.File]::WriteAllBytes((Join-Path $extIcons "icon-$sz.png"), (Get-PngBytes (New-IconBitmap $sz $true)))
}
"Da tao icon trong $assets va $extIcons"
