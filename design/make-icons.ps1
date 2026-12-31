# Draws the app icon for both apps from the same boat the apps animate.
#   powershell -STA -File design\make-icons.ps1
Add-Type -AssemblyName PresentationCore, WindowsBase
$root = Split-Path -Parent $PSScriptRoot

function Get-Brush([string]$hex) { New-Object Windows.Media.SolidColorBrush ([Windows.Media.ColorConverter]::ConvertFromString($hex)) }
function Get-Shape([string]$path) { [Windows.Media.Geometry]::Parse($path) }
function New-Box($x, $y, $w, $h) { New-Object Windows.Rect $x, $y, $w, $h }

function New-Icon([int]$size, [bool]$rounded) {
  $visual = New-Object Windows.Media.DrawingVisual
  $dc = $visual.RenderOpen()
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 1024), ($size / 1024)))
  $corner = if ($rounded) { 220 } else { 0 }
  $dc.PushClip((New-Object Windows.Media.RectangleGeometry (New-Box 0 0 1024 1024), $corner, $corner))
  $sky = New-Object Windows.Media.LinearGradientBrush ([Windows.Media.ColorConverter]::ConvertFromString('#0B3A49')), ([Windows.Media.ColorConverter]::ConvertFromString('#1D8390')), 90
  $dc.DrawRectangle($sky, $null, (New-Box 0 0 1024 1024))
  $dc.DrawEllipse((Get-Brush '#F8DDA8'), $null, (New-Object Windows.Point 512, 430), 270, 270)
  $dc.DrawGeometry((Get-Brush '#2A98A4'), $null, (Get-Shape 'M0,640 C130,590 240,590 370,640 S610,690 740,640 S930,590 1024,630 L1024,1024 L0,1024 Z'))

  $dc.PushTransform((New-Object Windows.Media.TranslateTransform 505, 668))
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform 8.6, 8.6))
  $white = Get-Brush '#F6FBFB'; $ink = Get-Brush '#0B2B37'
  $dc.DrawRoundedRectangle((Get-Brush '#0E6373'), $null, (New-Box -2 -40 9 30), 2, 2)
  $dc.DrawRectangle($white, $null, (New-Box -2 -34 9 5))
  $dc.DrawRoundedRectangle($white, $null, (New-Box 10 -28 27 19), 3, 3)
  $dc.DrawRoundedRectangle($white, $null, (New-Box 17 -38 15 13), 3, 3)
  $dc.DrawRoundedRectangle($ink, $null, (New-Box 21 -34 9 5), 1, 1)
  foreach ($i in 0..2) { $dc.DrawEllipse($ink, $null, (New-Object Windows.Point (16.5 + $i * 7), -18), 2.3, 2.3) }
  $tiles = @(@(-41, -24, '#F8DDA8'), @(-27.5, -24, '#F2643A'), @(-14, -24, '#F6FBFB'), @(-34, -37.5, '#F6FBFB'), @(-20.5, -37.5, '#0E6373'))
  foreach ($t in $tiles) { $dc.DrawRoundedRectangle((Get-Brush $t[2]), $null, (New-Box $t[0] $t[1] 12.5 12.5), 2.5, 2.5) }
  $dc.DrawGeometry((Get-Brush '#F2643A'), $null, (Get-Shape 'M-46,-10 L48,-10 C43,6 36,13 27,13 L-33,13 C-41,13 -45,4 -46,-10 Z'))
  $dc.DrawRectangle((Get-Brush '#CF4B25'), $null, (New-Box -44 -3 88 3.5))
  $dc.Pop(); $dc.Pop()

  $dc.DrawGeometry((Get-Brush '#136C7A'), $null, (Get-Shape 'M0,760 C140,700 260,710 390,755 S650,810 780,755 S950,710 1024,745 L1024,1024 L0,1024 Z'))
  $dc.DrawGeometry((Get-Brush '#0C4A58'), $null, (Get-Shape 'M0,880 C150,830 270,830 420,875 S700,920 830,872 S970,840 1024,860 L1024,1024 L0,1024 Z'))
  $dc.Pop(); $dc.Pop(); $dc.Close()
  $image = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
  $image.Render($visual)
  $image
}

function ConvertTo-Png($image, [bool]$opaque) {
  if ($opaque) { $image = New-Object Windows.Media.Imaging.FormatConvertedBitmap $image, ([Windows.Media.PixelFormats]::Rgb24), $null, 0 }
  $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
  $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($image))
  $stream = New-Object IO.MemoryStream; $encoder.Save($stream); , $stream.ToArray()
}

# iPhone: one opaque 1024 px square, iOS rounds it.
$ios = "$root\ios\Ferry\Assets.xcassets\AppIcon.appiconset"
New-Item -ItemType Directory -Force $ios, "$root\windows\Ferry.App\Assets" | Out-Null
[IO.File]::WriteAllBytes("$ios\icon-1024.png", (ConvertTo-Png (New-Icon 1024 $false) $true))

# Windows: an .ico holding PNGs, plus a picture for the title bar and the README.
[IO.File]::WriteAllBytes("$root\windows\Ferry.App\Assets\ferry.png", (ConvertTo-Png (New-Icon 256 $true) $false))
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { , (ConvertTo-Png (New-Icon $s $true) $false) }
$out = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $b = [byte]($sizes[$i] % 256)
  $w.Write($b); $w.Write($b); $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
  $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset); $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write([byte[]]$p) }
$w.Flush(); [IO.File]::WriteAllBytes("$root\windows\Ferry.App\Assets\ferry.ico", $out.ToArray())
"Icons written."
