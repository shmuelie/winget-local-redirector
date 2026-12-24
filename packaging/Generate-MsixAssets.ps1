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

function Find-EdgeExecutable {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
        "${env:ProgramFiles}\Microsoft\Edge\Application\msedge.exe"
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return $candidate
        }
    }
    $cmd = Get-Command msedge -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

$magick = Get-Command magick -ErrorAction SilentlyContinue
$inkscape = Get-Command inkscape -ErrorAction SilentlyContinue
$edgeExe = Find-EdgeExecutable

$squareSpecs = @(
    @{ Name = 'Square44x44Logo.png'; Size = 44 },
    @{ Name = 'Square44x44Logo.targetsize-16.png'; Size = 16 },
    @{ Name = 'Square44x44Logo.targetsize-24.png'; Size = 24 },
    @{ Name = 'Square44x44Logo.targetsize-32.png'; Size = 32 },
    @{ Name = 'Square44x44Logo.targetsize-48.png'; Size = 48 },
    @{ Name = 'Square44x44Logo.targetsize-256.png'; Size = 256 },
    @{ Name = 'Square44x44Logo.targetsize-16_altform-unplated.png'; Size = 16 },
    @{ Name = 'Square44x44Logo.targetsize-24_altform-unplated.png'; Size = 24 },
    @{ Name = 'Square44x44Logo.targetsize-32_altform-unplated.png'; Size = 32 },
    @{ Name = 'Square44x44Logo.targetsize-48_altform-unplated.png'; Size = 48 },
    @{ Name = 'Square44x44Logo.targetsize-256_altform-unplated.png'; Size = 256 },
    @{ Name = 'Square44x44Logo.targetsize-16_altform-lightunplated.png'; Size = 16 },
    @{ Name = 'Square44x44Logo.targetsize-24_altform-lightunplated.png'; Size = 24 },
    @{ Name = 'Square44x44Logo.targetsize-32_altform-lightunplated.png'; Size = 32 },
    @{ Name = 'Square44x44Logo.targetsize-48_altform-lightunplated.png'; Size = 48 },
    @{ Name = 'Square44x44Logo.targetsize-256_altform-lightunplated.png'; Size = 256 },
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

function Render-SvgWithEdge {
    param([string]$EdgePath, [string]$SvgFile, [int]$Width, [int]$Height, [string]$DestinationPath)

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-svg-' + [guid]::NewGuid().ToString('N'))
    $profileDir = Join-Path $tempDir 'profile'
    New-Item -ItemType Directory -Path $profileDir -Force | Out-Null
    try {
        $svgText = Get-Content -LiteralPath $SvgFile -Raw
        $html = "<!doctype html><html><head><meta charset=`"utf-8`"><style>html,body{margin:0;padding:0;width:${Width}px;height:${Height}px;background:transparent;overflow:hidden;}svg{width:${Width}px;height:${Height}px;display:block;}</style></head><body>$svgText</body></html>"
        $htmlPath = Join-Path $tempDir 'render.html'
        [System.IO.File]::WriteAllText($htmlPath, $html, [System.Text.UTF8Encoding]::new($false))
        $uri = ([System.Uri]$htmlPath).AbsoluteUri
        $edgeArgs = @(
            '--headless',
            '--disable-gpu',
            '--no-first-run',
            '--no-default-browser-check',
            "--user-data-dir=$profileDir",
            '--hide-scrollbars',
            '--force-device-scale-factor=1',
            '--default-background-color=00000000',
            "--window-size=$Width,$Height",
            "--screenshot=$DestinationPath",
            $uri
        )
        $proc = Start-Process -FilePath $EdgePath -ArgumentList $edgeArgs -Wait -PassThru -WindowStyle Hidden
        if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $DestinationPath)) {
            throw "Headless Edge failed to render '$DestinationPath' (${Width}x${Height}, exit code $($proc.ExitCode))."
        }
    }
    finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$uniqueSizes = $squareSpecs | ForEach-Object { $_.Size } | Sort-Object -Unique
$sizeCache = @{}

if ($inkscape) {
    foreach ($sz in $uniqueSizes) {
        $first = ($squareSpecs | Where-Object { $_.Size -eq $sz } | Select-Object -First 1).Name
        $outFile = Join-Path $OutputDir $first
        & $inkscape.Source $resolvedSvg --export-type=png --export-width=$sz --export-height=$sz --export-filename=$outFile | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "inkscape failed for $first" }
        $sizeCache[$sz] = $outFile
    }
}
elseif ($magick) {
    foreach ($sz in $uniqueSizes) {
        $first = ($squareSpecs | Where-Object { $_.Size -eq $sz } | Select-Object -First 1).Name
        $outFile = Join-Path $OutputDir $first
        & $magick.Source -background none $resolvedSvg -resize "${sz}x${sz}" $outFile
        if ($LASTEXITCODE -ne 0) { throw "magick failed for $first" }
        $sizeCache[$sz] = $outFile
    }
}
elseif ($edgeExe) {
    $masterPng = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-msix-master-' + [guid]::NewGuid().ToString('N') + '.png')
    try {
        Render-SvgWithEdge -EdgePath $edgeExe -SvgFile $resolvedSvg -Width 1024 -Height 1024 -DestinationPath $masterPng
        $master = [System.Drawing.Bitmap]::FromFile($masterPng)
        try {
            foreach ($sz in $uniqueSizes) {
                $first = ($squareSpecs | Where-Object { $_.Size -eq $sz } | Select-Object -First 1).Name
                $outFile = Join-Path $OutputDir $first
                Resize-SquarePng -Source $master -Size $sz -DestinationPath $outFile
                $sizeCache[$sz] = $outFile
            }
        }
        finally {
            $master.Dispose()
        }
    }
    finally {
        Remove-Item -LiteralPath $masterPng -Force -ErrorAction SilentlyContinue
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($PngMasterPath) -and (Test-Path $PngMasterPath)) {
    $master = [System.Drawing.Bitmap]::FromFile((Resolve-Path $PngMasterPath).Path)
    try {
        foreach ($sz in $uniqueSizes) {
            $first = ($squareSpecs | Where-Object { $_.Size -eq $sz } | Select-Object -First 1).Name
            $outFile = Join-Path $OutputDir $first
            Resize-SquarePng -Source $master -Size $sz -DestinationPath $outFile
            $sizeCache[$sz] = $outFile
        }
    }
    finally {
        $master.Dispose()
    }
}
else {
    throw "No SVG rasterizer (inkscape, magick, msedge) and no PNG master found at '$PngMasterPath'."
}

foreach ($spec in $squareSpecs) {
    $dest = Join-Path $OutputDir $spec.Name
    $cached = $sizeCache[$spec.Size]
    if ($dest -ne $cached) {
        Copy-Item -LiteralPath $cached -Destination $dest -Force
    }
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

Write-Host "Generated $($squareSpecs.Count + 1) MSIX assets in $OutputDir"
