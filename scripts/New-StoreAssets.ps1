<#
.SYNOPSIS
    Generates MSIX package icons, app.ico, and all 7 Microsoft Store Partner
    Center artwork PNGs from assets/logo.svg.

.DESCRIPTION
    Deterministically rasterizes assets/logo.svg via headless Microsoft Edge
    and composites high-quality 32-bit PNGs and the multi-resolution Win32
    application icon (src/WingetRedirector.Server/Assets/app.ico) using Windows
    GDI+ (System.Drawing). Works under both Windows PowerShell 5.1 and
    PowerShell 7 (delegating to Windows PowerShell 5.1 when invoked from
    PowerShell 7 so System.Drawing requires no external packages).

    Generated outputs:
    - MSIX package assets in packaging/Assets/ (unsuffixed base scale-100 plus
      scale-125/150/200/400 variants, and Square44x44Logo targetsize
      16/24/32/48/256 plain, unplated, and light-unplated variants) plus
      src/WingetRedirector.Server/Assets/app.ico.
    - Partner Center Store listing artwork in store/assets/:
        * store-logo-300x300.png    (Icon, 1:1 300x300, no text)
        * poster-art-1440x2160.png  (StoreLogo9x16, 2:3 1440x2160, titled)
        * box-art-1080x1080.png     (StoreLogoSquare, 1:1 1080x1080, titled)
        * super-hero-1920x1080.png  (PromotionalArt16x9, 16:9 1920x1080, text-free)
        * square-icon-358x358.png   (SquareIcon358X358, 358x358, no text)
        * background-1000x800.png   (BackgroundImage1000X800, 1000x800, text-free)
        * promotional-414x180.png   (PromotionalArtwork414X180, 414x180, horizontal)

.PARAMETER Scope
    Which asset groups to generate: 'All' (default), 'Store', or 'Msix'.

.PARAMETER RepoRoot
    Optional repository root path. Defaults to the parent of scripts/.

.EXAMPLE
    pwsh .\scripts\New-StoreAssets.ps1
#>
[CmdletBinding()]
param(
    [ValidateSet('All', 'Store', 'Msix')]
    [string] $Scope = 'All',
    [string] $RepoRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $RepoRoot) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}
$RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path

if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $winPs = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (-not (Test-Path -LiteralPath $winPs)) {
        throw "Windows PowerShell 5.1 not found at $winPs."
    }
    & $winPs -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath -Scope $Scope -RepoRoot $RepoRoot
    if ($LASTEXITCODE -ne 0) {
        throw "New-StoreAssets.ps1 failed under Windows PowerShell with exit code $LASTEXITCODE."
    }
    return
}

Add-Type -AssemblyName System.Drawing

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
    throw 'Microsoft Edge (msedge.exe) is required to render SVG visual assets.'
}

function Render-HtmlToPng {
    param(
        [string] $EdgePath,
        [string] $Html,
        [int] $Width,
        [int] $Height,
        [string] $DestinationPath,
        [switch] $Transparent
    )

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-art-' + [guid]::NewGuid().ToString('N'))
    $profileDir = Join-Path $tempDir 'profile'
    New-Item -ItemType Directory -Path $profileDir -Force | Out-Null
    try {
        $htmlPath = Join-Path $tempDir 'art.html'
        [System.IO.File]::WriteAllText($htmlPath, $Html, (New-Object System.Text.UTF8Encoding($false)))
        $uri = ([System.Uri]$htmlPath).AbsoluteUri
        $bgArg = if ($Transparent) { '--default-background-color=00000000' } else { '--default-background-color=ff071526' }
        $edgeArgs = @(
            '--headless',
            '--disable-gpu',
            '--no-first-run',
            '--no-default-browser-check',
            "--user-data-dir=$profileDir",
            '--hide-scrollbars',
            '--force-device-scale-factor=1',
            $bgArg,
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

function Set-HighQualityGraphics {
    param([System.Drawing.Graphics] $G)
    $G.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $G.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $G.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $G.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
}

function Save-ResizedSquarePng {
    param(
        [System.Drawing.Bitmap] $Source,
        [int] $Size,
        [string] $DestinationPath
    )
    $dest = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($dest)
    try {
        Set-HighQualityGraphics -G $g
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.DrawImage($Source, 0, 0, $Size, $Size)
        $dest.Save($DestinationPath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $g.Dispose()
        $dest.Dispose()
    }
}

function Save-WideTilePng {
    param(
        [System.Drawing.Bitmap] $Source,
        [int] $Width,
        [int] $Height,
        [string] $DestinationPath
    )
    $dest = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($dest)
    try {
        Set-HighQualityGraphics -G $g
        $g.Clear([System.Drawing.Color]::Transparent)
        $iconSize = [int][Math]::Round($Height * 0.80)
        $x = [int][Math]::Round(($Width - $iconSize) / 2.0)
        $y = [int][Math]::Round(($Height - $iconSize) / 2.0)
        $g.DrawImage($Source, $x, $y, $iconSize, $iconSize)
        $dest.Save($DestinationPath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $g.Dispose()
        $dest.Dispose()
    }
}

function Save-MultiSizeIco {
    param(
        [System.Drawing.Bitmap] $Source,
        [string] $Path,
        [int[]] $Sizes = @(16, 24, 32, 48, 256)
    )
    $pngBuffers = New-Object 'System.Collections.Generic.List[byte[]]'
    foreach ($sz in $Sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $ms = New-Object System.IO.MemoryStream
        try {
            Set-HighQualityGraphics -G $g
            $g.Clear([System.Drawing.Color]::Transparent)
            $g.DrawImage($Source, 0, 0, $sz, $sz)
            $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
            $pngBuffers.Add($ms.ToArray())
        }
        finally {
            $ms.Dispose()
            $g.Dispose()
            $bmp.Dispose()
        }
    }

    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    $fs = [System.IO.File]::Create($Path)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([uint16]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]$Sizes.Count)

        $offset = 6 + (16 * $Sizes.Count)
        for ($i = 0; $i -lt $Sizes.Count; $i++) {
            $dim = if ($Sizes[$i] -ge 256) { [byte]0 } else { [byte]$Sizes[$i] }
            $data = $pngBuffers[$i]
            $bw.Write($dim)
            $bw.Write($dim)
            $bw.Write([byte]0)
            $bw.Write([byte]0)
            $bw.Write([uint16]1)
            $bw.Write([uint16]32)
            $bw.Write([uint32]$data.Length)
            $bw.Write([uint32]$offset)
            $offset += $data.Length
        }
        foreach ($data in $pngBuffers) {
            $bw.Write($data)
        }
    }
    finally {
        $bw.Dispose()
        $fs.Dispose()
    }
}

$svgPath = Join-Path $RepoRoot 'assets\logo.svg'
if (-not (Test-Path -LiteralPath $svgPath -PathType Leaf)) {
    throw "Master vector logo not found at '$svgPath'."
}
$svgMarkup = [System.IO.File]::ReadAllText($svgPath, [System.Text.Encoding]::UTF8)
$edgeExe = Find-EdgeExecutable
$generated = New-Object 'System.Collections.Generic.List[string]'

if ($Scope -in @('All', 'Msix')) {
    $assetsDir = Join-Path $RepoRoot 'packaging\Assets'
    New-Item -ItemType Directory -Path $assetsDir -Force | Out-Null

    $masterPng = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-msix-master-' + [guid]::NewGuid().ToString('N') + '.png')
    try {
        $masterHtml = "<!doctype html><html><head><meta charset=`"utf-8`"><style>html,body{margin:0;padding:0;width:1024px;height:1024px;background:transparent;overflow:hidden;}svg{width:1024px;height:1024px;display:block;}</style></head><body>$svgMarkup</body></html>"
        Render-HtmlToPng -EdgePath $edgeExe -Html $masterHtml -Width 1024 -Height 1024 -DestinationPath $masterPng -Transparent

        $masterBmp = [System.Drawing.Bitmap]::FromFile($masterPng)
        try {
            # Base (scale-100, unsuffixed) + MRT high-DPI scale variants (125, 150, 200, 400).
            # Omit explicit .scale-100 filenames so MakePri has no duplicate scale-100 candidates.
            $squareSpecs = @(
                @{ File = 'StoreLogo.png';                 Size = 50 },
                @{ File = 'StoreLogo.scale-125.png';       Size = 63 },
                @{ File = 'StoreLogo.scale-150.png';       Size = 75 },
                @{ File = 'StoreLogo.scale-200.png';       Size = 100 },
                @{ File = 'StoreLogo.scale-400.png';       Size = 200 },
                @{ File = 'Square44x44Logo.png';           Size = 44 },
                @{ File = 'Square44x44Logo.scale-125.png'; Size = 55 },
                @{ File = 'Square44x44Logo.scale-150.png'; Size = 66 },
                @{ File = 'Square44x44Logo.scale-200.png'; Size = 88 },
                @{ File = 'Square44x44Logo.scale-400.png'; Size = 176 },
                @{ File = 'Square150x150Logo.png';           Size = 150 },
                @{ File = 'Square150x150Logo.scale-125.png'; Size = 188 },
                @{ File = 'Square150x150Logo.scale-150.png'; Size = 225 },
                @{ File = 'Square150x150Logo.scale-200.png'; Size = 300 },
                @{ File = 'Square150x150Logo.scale-400.png'; Size = 600 }
            )
            foreach ($spec in $squareSpecs) {
                $out = Join-Path $assetsDir $spec.File
                Save-ResizedSquarePng -Source $masterBmp -Size $spec.Size -DestinationPath $out
                $generated.Add($out)
            }

            foreach ($ts in @(16, 24, 32, 48, 256)) {
                foreach ($suffix in @('', '_altform-unplated', '_altform-lightunplated')) {
                    $out = Join-Path $assetsDir "Square44x44Logo.targetsize-${ts}${suffix}.png"
                    Save-ResizedSquarePng -Source $masterBmp -Size $ts -DestinationPath $out
                    $generated.Add($out)
                }
            }

            $wideSpecs = @(
                @{ File = 'Wide310x150Logo.png';           W = 310;  H = 150 },
                @{ File = 'Wide310x150Logo.scale-125.png'; W = 388;  H = 188 },
                @{ File = 'Wide310x150Logo.scale-150.png'; W = 465;  H = 225 },
                @{ File = 'Wide310x150Logo.scale-200.png'; W = 620;  H = 300 },
                @{ File = 'Wide310x150Logo.scale-400.png'; W = 1240; H = 600 }
            )
            foreach ($spec in $wideSpecs) {
                $out = Join-Path $assetsDir $spec.File
                Save-WideTilePng -Source $masterBmp -Width $spec.W -Height $spec.H -DestinationPath $out
                $generated.Add($out)
            }

            $icoPath = Join-Path $RepoRoot 'src\WingetRedirector.Server\Assets\app.ico'
            Save-MultiSizeIco -Source $masterBmp -Path $icoPath -Sizes @(16, 24, 32, 48, 256)
            $generated.Add($icoPath)
        }
        finally {
            $masterBmp.Dispose()
        }
    }
    finally {
        Remove-Item -LiteralPath $masterPng -Force -ErrorAction SilentlyContinue
    }
}

if ($Scope -in @('All', 'Store')) {
    $storeAssetsDir = Join-Path $RepoRoot 'store\assets'
    New-Item -ItemType Directory -Path $storeAssetsDir -Force | Out-Null

    function New-FullBleedSquarePlateHtml {
        param([int] $Size)
        $logoSize = [int][Math]::Round($Size * 0.72)
        return @"
<!doctype html>
<html><head><meta charset="utf-8"><style>
html,body{
  margin:0;padding:0;width:${Size}px;height:${Size}px;overflow:hidden;position:relative;
  background:
    radial-gradient(ellipse 75% 65% at 82% 18%, rgba(46,230,206,0.22), transparent 72%),
    radial-gradient(ellipse 70% 65% at 18% 85%, rgba(30,138,232,0.26), transparent 72%),
    linear-gradient(135deg, #071526 0%, #0C2544 52%, #06172B 100%);
  display:flex;align-items:center;justify-content:center;
}
svg{width:${logoSize}px;height:${logoSize}px;display:block;filter:drop-shadow(0 14px 28px rgba(0,10,24,0.55));}
</style></head><body>$svgMarkup</body></html>
"@
    }

    function New-TitledCardHtml {
        param(
            [int] $Width,
            [int] $Height
        )
        # Keep icon + title + subtitle strictly inside the upper two-thirds safe
        # zone (<= 66% height) with a dark bottom-third gradient fade for Store
        # UI overlays.
        $isPortrait = $Height -gt $Width
        $gridSize = [int][Math]::Max(48, [Math]::Round([Math]::Min($Width, $Height) / 12.0))
        $cardSize = if ($isPortrait) { [int][Math]::Round($Width * 0.44) } else { [int][Math]::Round($Width * 0.34) }
        $logoSize = [int][Math]::Round($cardSize * 0.74)
        $cardRadius = [int][Math]::Round($cardSize * 0.17)
        $topPad = if ($isPortrait) { [int][Math]::Round($Height * 0.11) } else { [int][Math]::Round($Height * 0.075) }
        $titleSize = if ($isPortrait) { [int][Math]::Round($Width * 0.086) } else { [int][Math]::Round($Width * 0.078) }
        $subSize = if ($isPortrait) { [int][Math]::Round($Width * 0.036) } else { [int][Math]::Round($Width * 0.034) }
        $titleGap = if ($isPortrait) { [int][Math]::Round($Height * 0.032) } else { [int][Math]::Round($Height * 0.036) }
        $subGap = if ($isPortrait) { [int][Math]::Round($Height * 0.018) } else { [int][Math]::Round($Height * 0.018) }

        return @"
<!doctype html>
<html><head><meta charset="utf-8"><style>
*{box-sizing:border-box;}
html,body{
  margin:0;padding:0;width:${Width}px;height:${Height}px;overflow:hidden;position:relative;
  font-family:'Segoe UI', -apple-system, BlinkMacSystemFont, sans-serif;
  background:
    radial-gradient(ellipse 68% 52% at 84% 16%, rgba(46,230,206,0.24), transparent 70%),
    radial-gradient(ellipse 62% 52% at 16% 52%, rgba(30,138,232,0.28), transparent 70%),
    linear-gradient(145deg, #071526 0%, #0B2340 50%, #061324 100%);
}
.grid{
  position:absolute;inset:0;
  background-image:
    linear-gradient(to right, rgba(108,224,255,0.055) 1px, transparent 1px),
    linear-gradient(to bottom, rgba(108,224,255,0.055) 1px, transparent 1px);
  background-size:${gridSize}px ${gridSize}px;
}
.safe-zone{
  position:relative;z-index:2;
  width:100%;height:66%;
  padding-top:${topPad}px;
  display:flex;flex-direction:column;align-items:center;justify-content:flex-start;
  text-align:center;
}
.card{
  width:${cardSize}px;height:${cardSize}px;border-radius:${cardRadius}px;
  background:rgba(14,46,82,0.80);
  border:2px solid rgba(108,224,255,0.34);
  box-shadow:0 26px 72px rgba(0,12,28,0.60), inset 0 1px 0 rgba(255,255,255,0.16);
  display:flex;align-items:center;justify-content:center;
}
.card svg{width:${logoSize}px;height:${logoSize}px;display:block;}
.title{
  margin-top:${titleGap}px;
  font-size:${titleSize}px;font-weight:700;line-height:1.12;letter-spacing:-0.02em;
  color:#F0F6FC;
  text-shadow:0 6px 22px rgba(0,10,24,0.55);
}
.subtitle{
  margin-top:${subGap}px;
  font-size:${subSize}px;font-weight:600;line-height:1.25;
  color:#6CE0FF;
}
.fade{
  position:absolute;left:0;right:0;bottom:0;height:34%;z-index:3;
  background:linear-gradient(180deg, rgba(6,19,36,0) 0%, rgba(6,19,36,0.72) 100%);
}
</style></head><body>
<div class="grid"></div>
<div class="safe-zone">
  <div class="card">$svgMarkup</div>
  <div class="title">Local Redirector<br>for WinGet</div>
  <div class="subtitle">Private CI, Feeds &amp; Releases on Localhost</div>
</div>
<div class="fade"></div>
</body></html>
"@
    }

    function New-TextFreeHeroHtml {
        param(
            [int] $Width,
            [int] $Height
        )
        # Strictly text-free and UI-free geometric brand motif centered in the
        # upper two-thirds (y ~ 42%) with a subtle bottom-third gradient fade.
        $gridSize = [int][Math]::Max(48, [Math]::Round([Math]::Min($Width, $Height) / 11.0))
        $cardSize = [int][Math]::Round([Math]::Min($Width, $Height) * 0.42)
        $logoSize = [int][Math]::Round($cardSize * 0.74)
        $cardRadius = [int][Math]::Round($cardSize * 0.17)
        $centerY = [int][Math]::Round($Height * 0.42)

        return @"
<!doctype html>
<html><head><meta charset="utf-8"><style>
*{box-sizing:border-box;}
html,body{
  margin:0;padding:0;width:${Width}px;height:${Height}px;overflow:hidden;position:relative;
  background:
    radial-gradient(ellipse 65% 52% at 82% 20%, rgba(46,230,206,0.24), transparent 70%),
    radial-gradient(ellipse 58% 50% at 18% 48%, rgba(30,138,232,0.28), transparent 70%),
    linear-gradient(135deg, #071526 0%, #0B2340 50%, #061324 100%);
}
.grid{
  position:absolute;inset:0;
  background-image:
    linear-gradient(to right, rgba(108,224,255,0.06) 1px, transparent 1px),
    linear-gradient(to bottom, rgba(108,224,255,0.06) 1px, transparent 1px);
  background-size:${gridSize}px ${gridSize}px;
}
.flow{position:absolute;inset:0;width:100%;height:100%;z-index:1;}
.depth-back,.depth-front,.card{
  position:absolute;left:50%;top:${centerY}px;
  width:${cardSize}px;height:${cardSize}px;border-radius:${cardRadius}px;
}
.depth-back{
  transform:translate(calc(-50% - 34px), calc(-50% - 22px));
  background:rgba(14,46,82,0.28);
  border:1.5px solid rgba(108,224,255,0.22);
  z-index:1;
}
.depth-front{
  transform:translate(calc(-50% + 34px), calc(-50% + 22px));
  background:rgba(14,46,82,0.34);
  border:1.5px solid rgba(46,230,206,0.26);
  z-index:1;
}
.card{
  transform:translate(-50%, -50%);
  z-index:2;
  background:rgba(14,46,82,0.84);
  border:2px solid rgba(108,224,255,0.38);
  box-shadow:0 28px 80px rgba(0,12,28,0.62), inset 0 1px 0 rgba(255,255,255,0.16);
  display:flex;align-items:center;justify-content:center;
}
.card svg{width:${logoSize}px;height:${logoSize}px;display:block;}
.fade{
  position:absolute;left:0;right:0;bottom:0;height:34%;z-index:3;
  background:linear-gradient(180deg, rgba(6,19,36,0) 0%, rgba(6,19,36,0.72) 100%);
}
</style></head><body>
<div class="grid"></div>
<svg class="flow" viewBox="0 0 1920 1080" preserveAspectRatio="xMidYMid slice" fill="none" xmlns="http://www.w3.org/2000/svg">
  <defs>
    <linearGradient id="lineL" x1="200" y1="454" x2="730" y2="454" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#1E8AE8" stop-opacity="0.16"/>
      <stop offset="100%" stop-color="#6CE0FF" stop-opacity="0.72"/>
    </linearGradient>
    <linearGradient id="lineR" x1="1190" y1="454" x2="1720" y2="454" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#2EE6CE" stop-opacity="0.78"/>
      <stop offset="100%" stop-color="#6CE0FF" stop-opacity="0.18"/>
    </linearGradient>
  </defs>
  <path d="M220 260 C440 260, 520 390, 740 410" stroke="url(#lineL)" stroke-width="4" stroke-linecap="round"/>
  <path d="M180 454 C410 454, 520 454, 740 454" stroke="url(#lineL)" stroke-width="4" stroke-linecap="round"/>
  <path d="M220 648 C440 648, 520 518, 740 498" stroke="url(#lineL)" stroke-width="4" stroke-linecap="round"/>
  <path d="M1180 454 C1380 454, 1500 454, 1710 454" stroke="url(#lineR)" stroke-width="5" stroke-linecap="round"/>
  <circle cx="220" cy="260" r="24" fill="#0E2E52" stroke="#6CE0FF" stroke-opacity="0.65" stroke-width="3"/>
  <circle cx="220" cy="260" r="9" fill="#6CE0FF"/>
  <circle cx="180" cy="454" r="24" fill="#0E2E52" stroke="#6CE0FF" stroke-opacity="0.65" stroke-width="3"/>
  <circle cx="180" cy="454" r="9" fill="#1E8AE8"/>
  <circle cx="220" cy="648" r="24" fill="#0E2E52" stroke="#2EE6CE" stroke-opacity="0.65" stroke-width="3"/>
  <circle cx="220" cy="648" r="9" fill="#2EE6CE"/>
  <circle cx="1710" cy="454" r="34" fill="#0E2E52" fill-opacity="0.88" stroke="#2EE6CE" stroke-opacity="0.68" stroke-width="3.5"/>
  <circle cx="1710" cy="454" r="13" fill="#2EE6CE"/>
</svg>
<div class="depth-back"></div>
<div class="depth-front"></div>
<div class="card">$svgMarkup</div>
<div class="fade"></div>
</body></html>
"@
    }

    function New-CompactBannerHtml {
        return @"
<!doctype html>
<html><head><meta charset="utf-8"><style>
*{box-sizing:border-box;}
html,body{
  margin:0;padding:0;width:414px;height:180px;overflow:hidden;position:relative;
  font-family:'Segoe UI', -apple-system, BlinkMacSystemFont, sans-serif;
  background:
    radial-gradient(ellipse 68% 70% at 88% 20%, rgba(46,230,206,0.24), transparent 70%),
    radial-gradient(ellipse 60% 70% at 14% 85%, rgba(30,138,232,0.28), transparent 70%),
    linear-gradient(135deg, #071526 0%, #0B2340 52%, #061324 100%);
  display:flex;align-items:center;padding:0 20px;gap:16px;
}
.grid{
  position:absolute;inset:0;
  background-image:
    linear-gradient(to right, rgba(108,224,255,0.06) 1px, transparent 1px),
    linear-gradient(to bottom, rgba(108,224,255,0.06) 1px, transparent 1px);
  background-size:28px 28px;
}
.icon-wrap{
  position:relative;z-index:2;flex:0 0 116px;width:116px;height:116px;border-radius:20px;
  background:rgba(14,46,82,0.82);border:1.5px solid rgba(108,224,255,0.36);
  display:flex;align-items:center;justify-content:center;
  box-shadow:0 12px 32px rgba(0,12,28,0.55);
}
.icon-wrap svg{width:88px;height:88px;display:block;}
.copy{position:relative;z-index:2;display:flex;flex-direction:column;gap:4px;}
.title{font-size:23px;font-weight:700;line-height:1.18;color:#F0F6FC;letter-spacing:-0.02em;white-space:nowrap;}
.sub{font-size:13px;font-weight:600;color:#6CE0FF;margin-top:4px;white-space:nowrap;}
</style></head><body>
<div class="grid"></div>
<div class="icon-wrap">$svgMarkup</div>
<div class="copy">
  <div class="title">Local Redirector<br>for WinGet</div>
  <div class="sub">Private WinGet REST Source</div>
</div>
</body></html>
"@
    }

    $storeSpecs = @(
        @{ File = 'store-logo-300x300.png';   W = 300;  H = 300;  Html = (New-FullBleedSquarePlateHtml -Size 300) },
        @{ File = 'poster-art-1440x2160.png'; W = 1440; H = 2160; Html = (New-TitledCardHtml -Width 1440 -Height 2160) },
        @{ File = 'box-art-1080x1080.png';    W = 1080; H = 1080; Html = (New-TitledCardHtml -Width 1080 -Height 1080) },
        @{ File = 'super-hero-1920x1080.png'; W = 1920; H = 1080; Html = (New-TextFreeHeroHtml -Width 1920 -Height 1080) },
        @{ File = 'square-icon-358x358.png';  W = 358;  H = 358;  Html = (New-FullBleedSquarePlateHtml -Size 358) },
        @{ File = 'background-1000x800.png';  W = 1000; H = 800;  Html = (New-TextFreeHeroHtml -Width 1000 -Height 800) },
        @{ File = 'promotional-414x180.png';  W = 414;  H = 180;  Html = (New-CompactBannerHtml) }
    )
    foreach ($spec in $storeSpecs) {
        $out = Join-Path $storeAssetsDir $spec.File
        Render-HtmlToPng -EdgePath $edgeExe -Html $spec.Html -Width $spec.W -Height $spec.H -DestinationPath $out
        $generated.Add($out)
    }
}

Write-Host "Generated $($generated.Count) visual asset file(s) (Scope=$Scope)."
