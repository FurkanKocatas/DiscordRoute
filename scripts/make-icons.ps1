#Requires -Version 5.1
<#
.SYNOPSIS
  Generates DiscordRoute's icons (multi-size .ico with PNG frames) into src\DiscordRoute.App\Assets:
    app.ico   - blurple tile, used for the exe, the window and the tray when routing is on
    off.ico   - grey tile, tray when off
    error.ico - amber tile, tray when retrying / service unavailable
  Glyph: a route (start node, curved path, arrow head). Original artwork, no third-party logos.
#>
param([string]$OutDir = (Join-Path $PSScriptRoot '..\src\DiscordRoute.App\Assets'))
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-Frame([int]$s, [System.Drawing.Color]$bg) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded tile (full bleed at tiny sizes so the glyph stays readable)
    $pad = if ($s -le 20) { 0.5 } else { $s * 0.04 }
    $r = $s * 0.24; $w = $s - 2 * $pad
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($pad, $pad, 2 * $r, 2 * $r, 180, 90)
    $path.AddArc($pad + $w - 2 * $r, $pad, 2 * $r, 2 * $r, 270, 90)
    $path.AddArc($pad + $w - 2 * $r, $pad + $w - 2 * $r, 2 * $r, 2 * $r, 0, 90)
    $path.AddArc($pad, $pad + $w - 2 * $r, 2 * $r, 2 * $r, 90, 90)
    $path.CloseFigure()
    $top = [System.Drawing.Color]::FromArgb(255, [Math]::Min(255, $bg.R + 28), [Math]::Min(255, $bg.G + 28), [Math]::Min(255, $bg.B + 18))
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($s, $s)), $top, $bg
    $g.FillPath($brush, $path)

    # Route glyph: node bottom-left, S-curve, arrow head top-right
    $white = [System.Drawing.Color]::White
    $lw = [Math]::Max(1.6, $s * 0.11)
    $pen = New-Object System.Drawing.Pen $white, $lw
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $p0 = [System.Drawing.PointF]::new($s * 0.27, $s * 0.73)
    $c1 = [System.Drawing.PointF]::new($s * 0.27, $s * 0.44)
    $c2 = [System.Drawing.PointF]::new($s * 0.65, $s * 0.60)
    $p3 = [System.Drawing.PointF]::new($s * 0.65, $s * 0.31)
    $g.DrawBezier($pen, $p0, $c1, $c2, $p3)
    # arrow head
    $ah = $s * 0.17
    $head = New-Object System.Drawing.Drawing2D.GraphicsPath
    $head.AddLines([System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($p3.X - $ah, $p3.Y + $ah * 0.15),
        [System.Drawing.PointF]::new($p3.X, $p3.Y - $ah * 0.9),
        [System.Drawing.PointF]::new($p3.X + $ah, $p3.Y + $ah * 0.15)))
    $g.DrawPath($pen, $head)
    # start node
    $nr = [Math]::Max(1.8, $s * 0.10)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $white), $p0.X - $nr, $p0.Y - $nr, 2 * $nr, 2 * $nr)
    $g.Dispose()
    return $bmp
}

function Save-Ico([string]$file, [System.Drawing.Color]$bg) {
    $sizes = 16, 20, 24, 32, 40, 48, 64, 256
    # 256 px as PNG (Vista+), smaller sizes as 32-bit DIB: GDI+ and NotifyIcon cannot decode small PNG frames.
    $pngs = foreach ($s in $sizes) {
        $b = New-Frame $s $bg
        if ($s -ge 256) {
            $ms = New-Object IO.MemoryStream
            $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        } else {
            $ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $ms
            $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32]($s * 2)); $w.Write([UInt16]1); $w.Write([UInt16]32)
            $w.Write([UInt32]0); $w.Write([UInt32]($s * $s * 4)); $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
            for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $px = $b.GetPixel($x, $y); $w.Write([byte]$px.B); $w.Write([byte]$px.G); $w.Write([byte]$px.R); $w.Write([byte]$px.A) } }
            $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
            $w.Write((New-Object byte[] ($maskRow * $s)))   # AND mask: all zero, alpha channel decides
            $w.Flush()
        }
        $b.Dispose()
        , $ms.ToArray()
    }
    $out = New-Object IO.MemoryStream
    $bw = New-Object IO.BinaryWriter $out
    $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $len = $pngs[$i].Length
        $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $bw.Write([byte]0); $bw.Write([byte]0)
        $bw.Write([UInt16]1); $bw.Write([UInt16]32)   # planes, bpp
        $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
        $offset += $len
    }
    foreach ($p in $pngs) { $bw.Write($p) }
    $bw.Flush()
    [IO.File]::WriteAllBytes($file, $out.ToArray())
    # Preview PNG (256) for review
    $prev = New-Frame 256 $bg; $prev.Save([IO.Path]::ChangeExtension($file, '.png'), [System.Drawing.Imaging.ImageFormat]::Png); $prev.Dispose()
}

Save-Ico (Join-Path $OutDir 'app.ico')   ([System.Drawing.Color]::FromArgb(255, 79, 91, 230))
Save-Ico (Join-Path $OutDir 'off.ico')   ([System.Drawing.Color]::FromArgb(255, 96, 102, 118))
Save-Ico (Join-Path $OutDir 'error.ico') ([System.Drawing.Color]::FromArgb(255, 214, 138, 40))
Get-ChildItem $OutDir | Select-Object Name, Length
