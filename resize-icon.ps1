# Resizes icon.png to exactly 256x256 (Thunderstore requirement).
# Uses MemoryStream + temp file so GDI+ does not fail overwriting the source (Errore generico in GDI+).
param(
    [string]$Path = (Join-Path $PSScriptRoot "icon.png")
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

if (!(Test-Path $Path)) {
    throw "File not found: $Path"
}

$resolved = (Resolve-Path $Path).Path
$dir = [System.IO.Path]::GetDirectoryName($resolved)
$tmpOut = Join-Path $dir ("icon-resize-{0}.png" -f [Guid]::NewGuid().ToString("N"))

$bytes = [System.IO.File]::ReadAllBytes($resolved)
$ms = New-Object System.IO.MemoryStream(,$bytes)
$src = $null
$bmp = $null
$g = $null

try {
    $src = [System.Drawing.Image]::FromStream($ms, $false, $true)
    $bmp = New-Object System.Drawing.Bitmap 256, 256
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.DrawImage($src, 0, 0, 256, 256)
    }
    finally {
        if ($g) { $g.Dispose() }
    }
    $bmp.Save($tmpOut, [System.Drawing.Imaging.ImageFormat]::Png)
}
finally {
    if ($bmp) { $bmp.Dispose() }
    if ($src) { $src.Dispose() }
    $ms.Dispose()
}

Remove-Item -LiteralPath $resolved -Force
Move-Item -LiteralPath $tmpOut -Destination $resolved -Force
Write-Host "Saved 256x256: $resolved"
