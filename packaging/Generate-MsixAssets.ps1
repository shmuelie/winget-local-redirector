<#
.SYNOPSIS
    Generates MSIX visual PNG assets from assets/logo.svg (or an optional PNG fallback) into packaging/Assets.
#>
param(
    [string]$SvgPath = (Join-Path $PSScriptRoot '..\assets\logo.svg'),
    [string]$PngMasterPath = '',
    [string]$OutputDir = (Join-Path $PSScriptRoot 'Assets')
)

$ErrorActionPreference = 'Stop'

$resolvedSvg = (Resolve-Path $SvgPath).Path
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$magick = Get-Command magick -ErrorAction SilentlyContinue
$inkscape = Get-Command inkscape -ErrorAction SilentlyContinue

$squareSpecs = @(
    @{ Name = 'Square44x44Logo.png'; Size = 44 },
    @{ Name = 'Square44x44Logo.targetsize-16.png'; Size = 16 },
    @{ Name = 'Square44x44Logo.targetsize-24_altform-unplated.png'; Size = 24 },
    @{ Name = 'Square44x44Logo.targetsize-32_altform-unplated.png'; Size = 32 },
    @{ Name = 'Square44x44Logo.targetsize-48_altform-unplated.png'; Size = 48 },
    @{ Name = 'Square44x44Logo.targetsize-256_altform-unplated.png'; Size = 256 },
    @{ Name = 'Square150x150Logo.png'; Size = 150 },
    @{ Name = 'StoreLogo.png'; Size = 50 }
)

Add-Type -AssemblyName System.Drawing

function Resize-SquarePng {
    param([System.Drawing.Bitmap]$Source, [int]$Size, [string]$DestinationPath)

    $dest = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($dest)
        try {
            $g.Clear([System.Drawing.Color]::Transparent)
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.DrawImage($Source, 0, 0, $Size, $Size)
        }
        finally {
            $g.Dispose()
        }
        $dest.Save($DestinationPath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $dest.Dispose()
    }
}

if ($inkscape) {
    foreach ($spec in $squareSpecs) {
        $outFile = Join-Path $OutputDir $spec.Name
        & $inkscape.Source $resolvedSvg --export-type=png --export-width=$($spec.Size) --export-height=$($spec.Size) --export-filename=$outFile | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "inkscape failed for $($spec.Name)" }
    }
}
elseif ($magick) {
    foreach ($spec in $squareSpecs) {
        $sz = $spec.Size
        $outFile = Join-Path $OutputDir $spec.Name
        & $magick.Source -background none $resolvedSvg -resize "${sz}x${sz}" $outFile
        if ($LASTEXITCODE -ne 0) { throw "magick failed for $($spec.Name)" }
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($PngMasterPath) -and (Test-Path $PngMasterPath)) {
    $master = [System.Drawing.Bitmap]::FromFile((Resolve-Path $PngMasterPath).Path)
    try {
        foreach ($spec in $squareSpecs) {
            Resize-SquarePng -Source $master -Size $spec.Size -DestinationPath (Join-Path $OutputDir $spec.Name)
        }
    }
    finally {
        $master.Dispose()
    }
}
else {
    throw "No SVG rasterizer (inkscape, magick) and no PNG master found at '$PngMasterPath'."
}

$wideOut = Join-Path $OutputDir 'Wide310x150Logo.png'
$src256 = Join-Path $OutputDir 'Square44x44Logo.targetsize-256_altform-unplated.png'
$bmp256 = [System.Drawing.Bitmap]::FromFile($src256)
try {
    $wideBmp = [System.Drawing.Bitmap]::new(310, 150, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($wideBmp)
        try {
            $g.Clear([System.Drawing.Color]::Transparent)
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.DrawImage($bmp256, 95, 15, 120, 120)
        }
        finally {
            $g.Dispose()
        }
        $wideBmp.Save($wideOut, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $wideBmp.Dispose()
    }
}
finally {
    $bmp256.Dispose()
}

Write-Host "Generated MSIX assets in $OutputDir"
