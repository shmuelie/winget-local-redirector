<#
.SYNOPSIS
    Generates a Partner Center-compliant 1920x1080 MP4 product trailer,
    1920x1080 PNG thumbnail, and WebVTT closed captions under store/trailers/.

.DESCRIPTION
    Builds store/trailers/01-wlr-overview.mp4 from the generated Store hero
    artwork and screenshots using ffmpeg, strictly following Microsoft Store
    Partner Center MP4 specifications:
    - Container: MP4, Fast Start (moov atom before mdat), no edit lists
    - Video: 1920x1080 progressive H.264 (avc1), High Profile Level 4.1,
      yuv420p, 30 fps, closed GOP = 15 (half frame rate), 2 consecutive
      B-frames (no B-pyramid), CABAC
    - Audio: AAC-LC stereo, 48 kHz, 384 kbps (silent stereo track)
    - Thumbnail: distinct 1920x1080 PNG
    - Closed captions: synchronized WebVTT (.vtt)

    Requires ffmpeg on PATH.

.PARAMETER RepoRoot
    Optional repository root path. Defaults to the parent of scripts/.

.EXAMPLE
    pwsh .\scripts\New-StoreTrailers.ps1
#>
[CmdletBinding()]
param(
    [string] $RepoRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path

$ffmpeg = Get-Command ffmpeg -ErrorAction SilentlyContinue
if (-not $ffmpeg) {
    throw 'ffmpeg was not found on PATH. Install ffmpeg (e.g. winget install Gyan.FFmpeg) to generate Store trailers.'
}

$trailersDir = Join-Path $RepoRoot 'store\trailers'
$screenshotsDir = Join-Path $RepoRoot 'store\screenshots'
$assetsDir = Join-Path $RepoRoot 'store\assets'
New-Item -ItemType Directory -Force -Path $trailersDir | Out-Null

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-trailers-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

function New-CardImage {
    param(
        [string] $OutputPath,
        [string] $BackgroundImage,
        [string] $Heading,
        [string] $Subtitle,
        [string] $Badge = ''
    )

    $scriptPath = Join-Path $tempDir ('card-' + [guid]::NewGuid().ToString('N') + '.ps1')
    $code = @'
param($OutPath, $BgPath, $Heading, $Subtitle, $Badge)
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap(1920, 1080, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
try {
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

    if ($BgPath -and (Test-Path -LiteralPath $BgPath)) {
        $bg = [System.Drawing.Image]::FromFile($BgPath)
        try { $g.DrawImage($bg, 0, 0, 1920, 1080) } finally { $bg.Dispose() }
        $scrim = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(182, 7, 21, 38))
        try { $g.FillRectangle($scrim, 0, 0, 1920, 1080) } finally { $scrim.Dispose() }
    } else {
        $g.Clear([System.Drawing.Color]::FromArgb(255, 7, 21, 38))
    }

    $cardRect = [System.Drawing.Rectangle]::new(220, 290, 1480, 440)
    $cardBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(228, 11, 35, 64))
    $cardPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(220, 108, 224, 255), 2.5)
    try {
        $g.FillRectangle($cardBrush, $cardRect)
        $g.DrawRectangle($cardPen, $cardRect)
    } finally {
        $cardPen.Dispose(); $cardBrush.Dispose()
    }

    $fmt = New-Object System.Drawing.StringFormat
    $fmt.Alignment = [System.Drawing.StringAlignment]::Center
    $fmt.LineAlignment = [System.Drawing.StringAlignment]::Near

    $titleFont = New-Object System.Drawing.Font('Segoe UI', 68, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $subFont = New-Object System.Drawing.Font('Segoe UI Semibold', 34, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $badgeFont = New-Object System.Drawing.Font('Cascadia Mono', 24, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 240, 246, 252))
    $cyanBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 108, 224, 255))
    $tealBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 46, 230, 206))
    try {
        if ($Badge) {
            $g.DrawString($Badge, $badgeFont, $tealBrush, 960, 345, $fmt)
        }
        $g.DrawString($Heading, $titleFont, $whiteBrush, 960, 415, $fmt)
        $g.DrawString($Subtitle, $subFont, $cyanBrush, 960, 540, $fmt)
    } finally {
        $fmt.Dispose(); $titleFont.Dispose(); $subFont.Dispose(); $badgeFont.Dispose()
        $whiteBrush.Dispose(); $cyanBrush.Dispose(); $tealBrush.Dispose()
    }

    $bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
} finally {
    $g.Dispose(); $bmp.Dispose()
}
'@
    [System.IO.File]::WriteAllText($scriptPath, $code, (New-Object System.Text.UTF8Encoding($false)))
    $winPs = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $winPs -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath $OutputPath $BackgroundImage $Heading $Subtitle $Badge
    if ($LASTEXITCODE -ne 0) { throw "Failed generating trailer card '$OutputPath'." }
}

function Build-TrailerMp4 {
    param(
        [string[]] $SlidePaths,
        [double] $SlideSeconds,
        [double] $FadeSeconds,
        [string] $OutputMp4
    )

    $inputArgs = New-Object 'System.Collections.Generic.List[string]'
    foreach ($slide in $SlidePaths) {
        if (-not (Test-Path -LiteralPath $slide -PathType Leaf)) {
            throw "Trailer slide not found: '$slide'."
        }
        $inputArgs.Add('-loop'); $inputArgs.Add('1')
        $inputArgs.Add('-t'); $inputArgs.Add([string]$SlideSeconds)
        $inputArgs.Add('-framerate'); $inputArgs.Add('30')
        $inputArgs.Add('-i'); $inputArgs.Add($slide)
    }

    $totalDuration = ($SlidePaths.Count * $SlideSeconds) - (($SlidePaths.Count - 1) * $FadeSeconds)
    $inputArgs.Add('-f'); $inputArgs.Add('lavfi')
    $inputArgs.Add('-t'); $inputArgs.Add([string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:0.###}', $totalDuration))
    $inputArgs.Add('-i'); $inputArgs.Add('anullsrc=channel_layout=stereo:sample_rate=48000')

    $filters = New-Object 'System.Collections.Generic.List[string]'
    for ($i = 0; $i -lt $SlidePaths.Count; $i++) {
        $filters.Add("[$i`:v]scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=#0c0c0c,setsar=1,fps=30,format=yuv420p[v$i]")
    }
    $prev = '[v0]'
    for ($i = 1; $i -lt $SlidePaths.Count; $i++) {
        $offset = $i * ($SlideSeconds - $FadeSeconds)
        $offsetStr = [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:0.###}', $offset)
        $fadeStr = [string]::Format([System.Globalization.CultureInfo]::InvariantCulture, '{0:0.###}', $FadeSeconds)
        $next = if ($i -eq $SlidePaths.Count - 1) { '[vout]' } else { "[x$i]" }
        $filters.Add("$prev[v$i]xfade=transition=fade:duration=${fadeStr}:offset=${offsetStr}$next")
        $prev = $next
    }
    $filterComplex = $filters -join ';'
    $audioInputIdx = $SlidePaths.Count

    $ffArgs = New-Object 'System.Collections.Generic.List[string]'
    $ffArgs.Add('-y')
    $ffArgs.Add('-hide_banner')
    $ffArgs.Add('-loglevel'); $ffArgs.Add('error')
    foreach ($a in $inputArgs) { $ffArgs.Add($a) }
    $ffArgs.Add('-filter_complex'); $ffArgs.Add($filterComplex)
    $ffArgs.Add('-map'); $ffArgs.Add('[vout]')
    $ffArgs.Add('-map'); $ffArgs.Add("${audioInputIdx}:a")
    # Partner Center H.264 (avc1) High L4.1, progressive, yuv420p, 30fps, closed GOP=15, 2 B-frames, CABAC
    $ffArgs.Add('-c:v'); $ffArgs.Add('libx264')
    $ffArgs.Add('-profile:v'); $ffArgs.Add('high')
    $ffArgs.Add('-level:v'); $ffArgs.Add('4.1')
    $ffArgs.Add('-pix_fmt'); $ffArgs.Add('yuv420p')
    $ffArgs.Add('-r'); $ffArgs.Add('30')
    $ffArgs.Add('-g'); $ffArgs.Add('15')
    $ffArgs.Add('-keyint_min'); $ffArgs.Add('15')
    $ffArgs.Add('-sc_threshold'); $ffArgs.Add('0')
    $ffArgs.Add('-bf'); $ffArgs.Add('2')
    $ffArgs.Add('-flags'); $ffArgs.Add('+cgop')
    $ffArgs.Add('-coder'); $ffArgs.Add('1')
    $ffArgs.Add('-crf'); $ffArgs.Add('23')
    $ffArgs.Add('-x264-params'); $ffArgs.Add('b-pyramid=none:b-adapt=0:closed-gop=1:cabac=1')
    $ffArgs.Add('-tag:v'); $ffArgs.Add('avc1')
    # Partner Center AAC-LC stereo 48kHz 384kbps
    $ffArgs.Add('-c:a'); $ffArgs.Add('aac')
    $ffArgs.Add('-profile:a'); $ffArgs.Add('aac_low')
    $ffArgs.Add('-ac'); $ffArgs.Add('2')
    $ffArgs.Add('-ar'); $ffArgs.Add('48000')
    $ffArgs.Add('-b:a'); $ffArgs.Add('384k')
    $ffArgs.Add('-shortest')
    $ffArgs.Add('-use_editlist'); $ffArgs.Add('0')
    $ffArgs.Add('-movflags'); $ffArgs.Add('+faststart')
    $ffArgs.Add($OutputMp4)

    & $ffmpeg.Source @ffArgs
    if ($LASTEXITCODE -ne 0) {
        throw "ffmpeg failed encoding '$OutputMp4' (exit code $LASTEXITCODE)."
    }
}

try {
    $heroBg = Join-Path $assetsDir 'super-hero-1920x1080.png'
    $introCard = Join-Path $tempDir 'intro.png'
    $outroCard = Join-Path $tempDir 'outro.png'

    New-CardImage -OutputPath $introCard -BackgroundImage $heroBg `
        -Heading 'Local Redirector for WinGet' `
        -Subtitle 'Private Azure Pipelines, Feeds & GitHub Releases on Localhost' `
        -Badge 'WINGET REST SOURCE 1.28.0  |  ZERO STORED PATS'

    New-CardImage -OutputPath $outroCard -BackgroundImage $heroBg `
        -Heading 'Install with WinGet' `
        -Subtitle 'winget install --id 9PPSMF6G2GCF --source msstore' `
        -Badge 'FAST & LIGHTWEIGHT  |  X64 & ARM64  |  DSC V3 READY'

    $thumbPath = Join-Path $trailersDir '01-wlr-overview-thumbnail.png'
    New-CardImage -OutputPath $thumbPath -BackgroundImage $heroBg `
        -Heading 'Local Redirector for WinGet' `
        -Subtitle 'Serve Private CI Builds & Feeds with Local Credentials' `
        -Badge 'OVERVIEW TRAILER'

    $slides = @(
        $introCard,
        (Join-Path $screenshotsDir '01-tray-and-source-setup.png'),
        (Join-Path $screenshotsDir '02-winget-install-pipelines.png'),
        (Join-Path $screenshotsDir '03-feeds-and-github-releases.png'),
        (Join-Path $screenshotsDir '05-dsc-v3-configuration.png'),
        (Join-Path $screenshotsDir '06-appsettings-schema-intellisense.png'),
        $outroCard
    )

    $mp4Path = Join-Path $trailersDir '01-wlr-overview.mp4'
    Build-TrailerMp4 -SlidePaths $slides -SlideSeconds 4.5 -FadeSeconds 0.5 -OutputMp4 $mp4Path

    # Total duration: 7 * 4.5 - 6 * 0.5 = 28.5 seconds; each transition at 4.0s steps.
    $vttContent = @"
WEBVTT

00:00:00.000 --> 00:00:04.200
Local Redirector for WinGet hosts a loopback WinGet REST Source from your Windows system tray.

00:00:04.200 --> 00:00:08.200
Register the local source and manage HTTPS certificate trust from the tray menu or wlr CLI.

00:00:08.200 --> 00:00:12.200
Search and install private Azure Pipelines artifacts directly with standard winget commands.

00:00:12.200 --> 00:00:16.200
Serve Azure Artifacts feeds and private GitHub Releases with zero stored Personal Access Tokens.

00:00:16.200 --> 00:00:20.200
Configure settings, pipelines, feeds, and GitHub sources declaratively with Microsoft DSC v3.

00:00:20.200 --> 00:00:24.200
Edit appsettings.json with Draft 2020-12 JSON Schema IntelliSense and live hot-reload.

00:00:24.200 --> 00:00:28.500
Install Local Redirector for WinGet from the Microsoft Store for Windows x64 and ARM64.
"@
    $vttPath = Join-Path $trailersDir '01-wlr-overview.en-US.vtt'
    $vttNormalized = ($vttContent -replace "`r`n", "`n").TrimEnd("`n") + "`n"
    [System.IO.File]::WriteAllText($vttPath, $vttNormalized, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "Generated trailer assets in ${trailersDir}:"
    Write-Host "  $mp4Path"
    Write-Host "  $thumbPath"
    Write-Host "  $vttPath"
}
finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
