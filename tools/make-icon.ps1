# Genera assets/icon.ico (16-256 px) dibujado con System.Drawing. Uso: powershell -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot "..\assets\icon.ico"

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return $p
}

function New-Frame([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
    $k = $s / 256.0
    # fondo: cuadrado redondeado azul con degradado
    $bg = New-RoundRect (8*$k) (8*$k) (240*$k) (240*$k) (52*$k)
    $br = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0,0)), ([System.Drawing.PointF]::new($s,$s)), ([System.Drawing.Color]::FromArgb(0,150,230)), ([System.Drawing.Color]::FromArgb(0,80,170))
    $g.FillPath($br, $bg)
    # unidad: bloque blanco
    $drv = New-RoundRect (44*$k) (112*$k) (168*$k) (76*$k) (16*$k)
    $g.FillPath([System.Drawing.Brushes]::White, $drv)
    $sep = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(205,225,245))
    $g.FillRectangle($sep, 60*$k, 160*$k, 96*$k, 8*$k)
    # led verde
    $led = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(40,200,110))
    $g.FillEllipse($led, 172*$k, 150*$k, 24*$k, 24*$k)
    # nube encima (red)
    $c = New-Object System.Drawing.Drawing2D.GraphicsPath
    $c.AddEllipse(78*$k, 62*$k, 56*$k, 56*$k); $c.AddEllipse(112*$k, 44*$k, 70*$k, 70*$k); $c.AddEllipse(160*$k, 74*$k, 40*$k, 40*$k)
    $c.AddRectangle([System.Drawing.RectangleF]::new(100*$k, 86*$k, 82*$k, 28*$k))
    $cb = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(235,245,255))
    $g.FillPath($cb, $c)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$frames = $sizes | % { ,(New-Frame $_) }
$fs = [System.IO.File]::Create($out); $w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $frames[$i].Length
    $w.Write([byte]($sz % 256)); $w.Write([byte]($sz % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($f in $frames) { $w.Write($f) }
$w.Close()
"Icono creado: $out"
