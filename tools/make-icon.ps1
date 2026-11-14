# Draws the Bontot app icon (a dock with the middle item magnified) and writes assets\Bontot.ico.
# Run it again after changing the drawing; build.ps1 embeds the .ico into Bontot.exe.
# Windows PowerShell 5.1 or PowerShell 7 on Windows (uses WPF, which ships with Windows).
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'assets\Bontot.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function C([string]$hex, [double]$a = 1) {
  $c = [Windows.Media.ColorConverter]::ConvertFromString($hex)
  $c.A = [byte][Math]::Round(255 * $a); $c
}
function Lin($a, $b) { New-Object Windows.Media.LinearGradientBrush ($a, $b, (New-Object Windows.Point 0, 0), (New-Object Windows.Point 0, 1)) }
function Rc([double]$x, [double]$y, [double]$w, [double]$h) { New-Object Windows.Rect $x, $y, $w, $h }

# small = 16-32 px: fewer, bigger shapes so it stays readable
function Draw([Windows.Media.DrawingContext]$dc, [bool]$small) {
  $accent = C '#5CC8FF'
  $bg = Lin (C '#252F55') (C '#0E1326')
  $dc.DrawRoundedRectangle($bg, (New-Object Windows.Media.Pen ((New-Object Windows.Media.SolidColorBrush (C '#5C74B8' 0.55)), 4)), (Rc 8 8 240 240), 58, 58)
  $bloom = New-Object Windows.Media.RadialGradientBrush ((C '#5CC8FF' 0.55), (C '#5CC8FF' 0))
  $dc.DrawEllipse($bloom, $null, (New-Object Windows.Point 128, 142), 92, 80)
  $tile = Lin (C '#F7F9FF') (C '#A3B3E3')
  $hot = Lin (C '#C9EEFF') $accent
  if ($small) {
    $dc.DrawRoundedRectangle($tile, $null, (Rc 26 112 58 58), 16, 16)
    $dc.DrawRoundedRectangle($hot, $null, (Rc 92 84 72 86), 20, 20)
    $dc.DrawRoundedRectangle($tile, $null, (Rc 172 112 58 58), 16, 16)
    $dc.DrawRoundedRectangle((New-Object Windows.Media.SolidColorBrush (C '#FFFFFF' 0.32)), $null, (Rc 26 186 204 22), 11, 11)
  } else {
    $dc.DrawRoundedRectangle((New-Object Windows.Media.SolidColorBrush (C '#FFFFFF' 0.14)), (New-Object Windows.Media.Pen ((New-Object Windows.Media.SolidColorBrush (C '#FFFFFF' 0.32)), 3)), (Rc 32 156 192 48), 24, 24)
    $dc.DrawRoundedRectangle($tile, $null, (Rc 46 144 44 44), 13, 13)
    $dc.DrawRoundedRectangle($hot, $null, (Rc 98 120 60 68), 17, 17)
    $dc.DrawRoundedRectangle($tile, $null, (Rc 166 144 44 44), 13, 13)
    $dc.DrawEllipse((New-Object Windows.Media.SolidColorBrush $accent), $null, (New-Object Windows.Point 128, 196), 4, 4)
  }
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) {
  $v = New-Object Windows.Media.DrawingVisual
  $dc = $v.RenderOpen()
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($s / 256), ($s / 256)))
  Draw $dc ($s -le 32)
  $dc.Pop(); $dc.Close()
  $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $s, $s, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
  $bmp.Render($v)
  $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
  $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
  $ms = New-Object IO.MemoryStream
  $enc.Save($ms)
  , $ms.ToArray()
}

# ICO container with PNG-compressed images (Windows Vista and later)
$fs = [IO.File]::Create($out)
$w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $s = $sizes[$i]; $len = $pngs[$i].Length
  $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
  $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
  $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Close()
Write-Host "OK -> $out"
