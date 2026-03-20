param(
    [string]$OutwardDir = "D:\SteamLibrary\steamapps\common\Outward",
    [string]$BepInExDir = "C:\Users\leona\AppData\Roaming\Thunderstore Mod Manager\DataFolder\Outward\profiles\Default",
    [string]$PackageName = "MeleeBuff",
    [string]$Version = "2.2.4"
)

$ErrorActionPreference = "Stop"

function Resize-IconTo256 {
    param([string]$IconPath)
    # GDI+ often fails saving over the same path used by FromFile (file lock / generic error).
    # Load bytes into MemoryStream, save to a temp file, then replace the original.
    Add-Type -AssemblyName System.Drawing
    $resolved = (Resolve-Path $IconPath).Path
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
    Write-Host "icon.png normalized to 256x256"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$buildDll = Join-Path $root "bin\Release\net472\MeleeBuff.dll"
$iconPng = Join-Path $root "icon.png"
$packageRoot = Join-Path $root "dist\$PackageName"
$pluginsDir = Join-Path $packageRoot "plugins"
$zipPath = Join-Path $root "dist\$PackageName-$Version.zip"

Write-Host "Building plugin..."
& dotnet build -c Release -p:OutwardDir="$OutwardDir" -p:BepInExDir="$BepInExDir"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed (exit $LASTEXITCODE). Fix errors before packaging. An old MeleeBuff.dll may still be in bin\Release."
}

if (!(Test-Path $buildDll)) {
    throw "Build output not found: $buildDll"
}

if (!(Test-Path $iconPng)) {
    throw "Missing icon.png. Add it at: $iconPng"
}

Resize-IconTo256 -IconPath $iconPng

Write-Host "Preparing package structure..."
if (Test-Path $packageRoot) {
    Remove-Item $packageRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $pluginsDir -Force | Out-Null

Copy-Item (Join-Path $root "manifest.json") (Join-Path $packageRoot "manifest.json")
Copy-Item (Join-Path $root "README.md") (Join-Path $packageRoot "README.md")
Copy-Item (Join-Path $root "CHANGELOG.md") (Join-Path $packageRoot "CHANGELOG.md")
Copy-Item $iconPng (Join-Path $packageRoot "icon.png")
Copy-Item $buildDll (Join-Path $pluginsDir "MeleeBuff.dll")

Write-Host "Creating zip..."
$distDir = Join-Path $root "dist"
if (!(Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir | Out-Null
}
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}

Compress-Archive -Path (Join-Path $packageRoot "*") -DestinationPath $zipPath -Force

Write-Host ""
Write-Host "Done. Upload this file to Thunderstore:"
Write-Host $zipPath
