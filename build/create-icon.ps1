$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
$size = 256
$bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)
$blue = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
  (New-Object System.Drawing.Rectangle(18, 24, 164, 150)),
  [System.Drawing.Color]::FromArgb(0, 205, 255), [System.Drawing.Color]::FromArgb(0, 72, 235), 45)
$green = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
  (New-Object System.Drawing.Rectangle(82, 92, 154, 140)),
  [System.Drawing.Color]::FromArgb(75, 255, 130), [System.Drawing.Color]::FromArgb(0, 170, 105), 45)
$outline = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(18, 28, 48), 9)
function New-RoundedPath([int]$x, [int]$y, [int]$w, [int]$h, [int]$r) {
  $p = New-Object System.Drawing.Drawing2D.GraphicsPath
  $d = $r * 2
  $p.AddArc($x, $y, $d, $d, 180, 90)
  $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
  $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
  $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
  $p.CloseFigure()
  return $p
}
$pathGreen = New-RoundedPath 82 92 154 140 32
$g.FillPath($green, $pathGreen); $g.DrawPath($outline, $pathGreen)
$pathBlue = New-RoundedPath 18 24 164 150 34
$g.FillPath($blue, $pathBlue); $g.DrawPath($outline, $pathBlue)
$pathGreen.Dispose(); $pathBlue.Dispose()
$white = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 13)
$white.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$white.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
foreach ($x in @(52, 72, 92, 112, 132)) { $h = if ($x -eq 92) { 64 } elseif ($x -eq 72 -or $x -eq 112) { 44 } else { 25 }; $g.DrawLine($white, $x, 96 - $h/2, $x, 96 + $h/2) }
foreach ($x in @(125, 145, 165, 185, 205)) { $h = if ($x -eq 165) { 60 } elseif ($x -eq 145 -or $x -eq 185) { 42 } else { 24 }; $g.DrawLine($white, $x, 165 - $h/2, $x, 165 + $h/2) }
$png = Join-Path $env:RUNNER_TEMP "rob-run-translator-icon.png"
$ico = Join-Path $env:GITHUB_WORKSPACE "src/RobRunTranslator/app.ico"
$bmp.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose(); $blue.Dispose(); $green.Dispose(); $outline.Dispose(); $white.Dispose()
$pngBytes = [System.IO.File]::ReadAllBytes($png)
$stream = [System.IO.File]::Create($ico)
$writer = New-Object System.IO.BinaryWriter($stream)
$writer.Write([UInt16]0); $writer.Write([UInt16]1); $writer.Write([UInt16]1)
$writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([byte]0)
$writer.Write([UInt16]1); $writer.Write([UInt16]32)
$writer.Write([UInt32]$pngBytes.Length); $writer.Write([UInt32]22)
$writer.Write($pngBytes)
$writer.Dispose(); $stream.Dispose()
Write-Host "Generated $ico"
