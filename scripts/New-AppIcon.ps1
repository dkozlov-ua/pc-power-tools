<#
.SYNOPSIS
    Draws PC power tools's icon: src\PcPowerTools\app.ico.

.DESCRIPTION
    The icon is a rounded tile with an electrical plug, the same geometry the tray icon is drawn
    from at run time (src\PcPowerTools\Services\TrayIconRenderer.cs, PlugPath), so the two match.
    The tray tile is one flat colour, the active profile's; this one, the app's (window, setup,
    Start menu, Installed apps), runs from blue to violet: no single profile.

    Every size is drawn from the same geometry rather than scaled from one bitmap, so the small
    sizes stay sharp. The .ico holds 16-64 px as 32-bit DIBs, which every consumer (the shell,
    WPF, System.Drawing) reads, and 256 px as PNG.

    Runs in Windows PowerShell 5.1 or PowerShell 7 on Windows; needs no other tools.

.PARAMETER PreviewPath
    Also writes the 256 px icon as a PNG, to look at.
#>
[CmdletBinding()]
param(
    [string]$PreviewPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase

$Root = Split-Path -Parent $PSScriptRoot
$IcoPath = Join-Path $Root 'src\PcPowerTools\app.ico'
$Sizes = 16, 20, 24, 32, 40, 48, 64, 256

# TrayIconRenderer.PlugPath: the plug on a 16-unit square.
$PlugPath = 'F1 M 5.1,1.4 H 6.9 V 5.2 H 5.1 Z M 9.1,1.4 H 10.9 V 5.2 H 9.1 Z M 3.4,5.2 H 12.6 V 7.9 C 12.6,10.1 10.9,11.5 8.9,11.5 H 7.1 C 5.1,11.5 3.4,10.1 3.4,7.9 Z M 7.05,11.5 H 8.95 V 14.9 H 7.05 Z'
$TileFrom = '#FF3B82F6'
$TileTo = '#FFA855F7'

function New-Color([string]$Hex) { [System.Windows.Media.ColorConverter]::ConvertFromString($Hex) }

# Draws the icon at $Size px and returns it as straight-alpha BGRA.
function New-IconBitmap([int]$Size) {
    $tile = New-Object System.Windows.Media.LinearGradientBrush((New-Color $TileFrom), (New-Color $TileTo), 45)
    $tile.Freeze()
    $plug = [System.Windows.Media.Geometry]::Parse($PlugPath)
    $plug.Freeze()

    $visual = New-Object System.Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    $radius = $Size * 0.22
    $dc.DrawRoundedRectangle($tile, $null, (New-Object System.Windows.Rect(0, 0, $Size, $Size)), $radius, $radius)
    $dc.PushTransform((New-Object System.Windows.Media.ScaleTransform(($Size / 16.0), ($Size / 16.0))))
    $dc.DrawGeometry([System.Windows.Media.Brushes]::White, $null, $plug)
    $dc.Pop()
    $dc.Close()

    $target = New-Object System.Windows.Media.Imaging.RenderTargetBitmap($Size, $Size, 96, 96, [System.Windows.Media.PixelFormats]::Pbgra32)
    $target.Render($visual)
    $straight = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap($target, [System.Windows.Media.PixelFormats]::Bgra32, $null, 0)
    $straight.Freeze()
    $straight
}

function Get-PngBytes($Bitmap) {
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($Bitmap))
    $stream = New-Object System.IO.MemoryStream
    $encoder.Save($stream)
    $stream.ToArray()
}

# BITMAPINFOHEADER, the pixels bottom-up, and an empty AND mask (the alpha says it all).
function Get-DibBytes($Bitmap) {
    $size = $Bitmap.PixelWidth
    $stride = $size * 4
    $pixels = New-Object byte[] ($stride * $size)
    $Bitmap.CopyPixels($pixels, $stride, 0)
    $maskStride = [int]([math]::Floor(($size + 31) / 32)) * 4

    $stream = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($stream)
    $w.Write([int]40); $w.Write([int]$size); $w.Write([int]($size * 2))
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([int]0)
    $w.Write([int]($stride * $size + $maskStride * $size))
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($row = $size - 1; $row -ge 0; $row--) { $w.Write($pixels, $row * $stride, $stride) }
    $w.Write((New-Object byte[] ($maskStride * $size)))
    $w.Flush()
    $stream.ToArray()
}

$images = foreach ($size in $Sizes) {
    $bitmap = New-IconBitmap $size
    $bytes = if ($size -ge 256) { Get-PngBytes $bitmap } else { Get-DibBytes $bitmap }
    [pscustomobject]@{ Size = $size; Bytes = [byte[]]$bytes; Bitmap = $bitmap }
}

$stream = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($stream)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($image in $images) {
    $dim = if ($image.Size -ge 256) { 0 } else { $image.Size }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([int]$image.Bytes.Length); $w.Write([int]$offset)
    $offset += $image.Bytes.Length
}
foreach ($image in $images) { $w.Write($image.Bytes) }
$w.Flush()
[System.IO.File]::WriteAllBytes($IcoPath, $stream.ToArray())
Write-Host "Wrote $IcoPath ($($Sizes -join ', ') px)"

if ($PreviewPath) {
    $large = ($images | Where-Object { $_.Size -eq 256 }).Bitmap
    [System.IO.File]::WriteAllBytes($PreviewPath, (Get-PngBytes $large))
    Write-Host "Wrote $PreviewPath"
}
