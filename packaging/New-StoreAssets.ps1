<#
.SYNOPSIS
    Generates all 7 Microsoft Store Partner Center artwork PNGs into store/assets/
    from assets/logo.svg using headless Microsoft Edge.
#>
param(
    [string]$SvgPath = (Join-Path $PSScriptRoot '..\assets\logo.svg'),
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\store\assets')
)

$ErrorActionPreference = 'Stop'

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
    throw 'Microsoft Edge (msedge.exe) is required to render Store artwork PNGs.'
}

function Render-HtmlToPng {
    param(
        [string]$EdgePath,
        [string]$Html,
        [int]$Width,
        [int]$Height,
        [string]$DestinationPath,
        [switch]$Transparent
    )

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-store-art-' + [guid]::NewGuid().ToString('N'))
    $profileDir = Join-Path $tempDir 'profile'
    New-Item -ItemType Directory -Path $profileDir -Force | Out-Null
    try {
        $htmlPath = Join-Path $tempDir 'art.html'
        [System.IO.File]::WriteAllText($htmlPath, $Html, [System.Text.UTF8Encoding]::new($false))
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

$resolvedSvg = (Resolve-Path -LiteralPath $SvgPath).Path
$svgMarkup = Get-Content -LiteralPath $resolvedSvg -Raw
$edgeExe = Find-EdgeExecutable
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

# 1. Icon (300x300, transparent)
$iconHtml = @"
<!doctype html>
<html><head><meta charset="utf-8"><style>
html,body{margin:0;padding:0;width:300px;height:300px;background:transparent;overflow:hidden;display:flex;align-items:center;justify-content:center;}
svg{width:276px;height:276px;display:block;}
</style></head><body>$svgMarkup</body></html>
"@
Render-HtmlToPng -EdgePath $edgeExe -Html $iconHtml -Width 300 -Height 300 -DestinationPath (Join-Path $OutputDir 'Icon.png') -Transparent

function New-BrandedArtHtml {
    param(
        [int]$Width,
        [int]$Height,
        [int]$CardSize,
        [int]$LogoSize,
        [int]$CardRadius,
        [switch]$ShowFlowNodes
    )

    $flowMarkup = ''
    if ($ShowFlowNodes) {
        $flowMarkup = @'
<svg class="flow" viewBox="0 0 1920 1080" fill="none" xmlns="http://www.w3.org/2000/svg">
  <defs>
    <linearGradient id="lineL" x1="220" y1="540" x2="730" y2="540" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#1E8AE8" stop-opacity="0.15"/>
      <stop offset="100%" stop-color="#6CE0FF" stop-opacity="0.7"/>
    </linearGradient>
    <linearGradient id="lineR" x1="1190" y1="540" x2="1700" y2="540" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#2EE6CE" stop-opacity="0.75"/>
      <stop offset="100%" stop-color="#6CE0FF" stop-opacity="0.2"/>
    </linearGradient>
  </defs>
  <path d="M220 330 C440 330, 520 470, 740 490" stroke="url(#lineL)" stroke-width="4" stroke-linecap="round"/>
  <path d="M190 540 C410 540, 520 540, 740 540" stroke="url(#lineL)" stroke-width="4" stroke-linecap="round"/>
  <path d="M220 750 C440 750, 520 610, 740 590" stroke="url(#lineL)" stroke-width="4" stroke-linecap="round"/>
  <path d="M1180 540 C1380 540, 1480 540, 1690 540" stroke="url(#lineR)" stroke-width="5" stroke-linecap="round"/>
  <circle cx="220" cy="330" r="24" fill="#0E2E52" stroke="#6CE0FF" stroke-opacity="0.65" stroke-width="3"/>
  <circle cx="220" cy="330" r="9" fill="#6CE0FF"/>
  <circle cx="190" cy="540" r="24" fill="#0E2E52" stroke="#6CE0FF" stroke-opacity="0.65" stroke-width="3"/>
  <circle cx="190" cy="540" r="9" fill="#1E8AE8"/>
  <circle cx="220" cy="750" r="24" fill="#0E2E52" stroke="#2EE6CE" stroke-opacity="0.65" stroke-width="3"/>
  <circle cx="220" cy="750" r="9" fill="#2EE6CE"/>
  <rect x="1630" y="476" width="128" height="128" rx="28" fill="#0E2E52" fill-opacity="0.85" stroke="#2EE6CE" stroke-opacity="0.6" stroke-width="3"/>
  <path d="M1672 520 L1706 540 L1672 560" stroke="#2EE6CE" stroke-width="7" stroke-linecap="round" stroke-linejoin="round"/>
  <line x1="1712" y1="560" x2="1736" y2="560" stroke="#6CE0FF" stroke-width="7" stroke-linecap="round"/>
</svg>
'@
    }

    return @"
<!doctype html>
<html><head><meta charset="utf-8"><style>
html,body{
  margin:0;padding:0;width:${Width}px;height:${Height}px;overflow:hidden;position:relative;
  background:
    radial-gradient(ellipse 65% 55% at 85% 18%, rgba(46,230,206,0.24), transparent 70%),
    radial-gradient(ellipse 60% 55% at 15% 86%, rgba(30,138,232,0.28), transparent 70%),
    linear-gradient(135deg, #071526 0%, #0B2340 52%, #06172B 100%);
  display:flex;align-items:center;justify-content:center;
}
.grid{
  position:absolute;inset:0;
  background-image:
    linear-gradient(to right, rgba(108,224,255,0.06) 1px, transparent 1px),
    linear-gradient(to bottom, rgba(108,224,255,0.06) 1px, transparent 1px);
  background-size: 96px 96px;
}
.bar{
  position:absolute;top:0;left:0;right:0;height:8px;
  background:linear-gradient(90deg, #1E8AE8 0%, #6CE0FF 50%, #2EE6CE 100%);
}
.flow{position:absolute;inset:0;width:100%;height:100%;}
.card{
  position:relative;z-index:2;
  width:${CardSize}px;height:${CardSize}px;border-radius:${CardRadius}px;
  background:rgba(14,46,82,0.78);
  border:2px solid rgba(108,224,255,0.34);
  box-shadow:0 28px 80px rgba(0,12,28,0.6), inset 0 1px 0 rgba(255,255,255,0.16);
  display:flex;align-items:center;justify-content:center;
}
.card svg{width:${LogoSize}px;height:${LogoSize}px;display:block;}
</style></head><body>
<div class="grid"></div>
<div class="bar"></div>
$flowMarkup
<div class="card">$svgMarkup</div>
</body></html>
"@
}

# 2. StoreLogoSquare (1080x1080, text-free)
Render-HtmlToPng -EdgePath $edgeExe -Html (New-BrandedArtHtml -Width 1080 -Height 1080 -CardSize 580 -LogoSize 430 -CardRadius 92) -Width 1080 -Height 1080 -DestinationPath (Join-Path $OutputDir 'StoreLogoSquare.png')

# 3. StoreLogo9x16 (1440x2160, text-free)
Render-HtmlToPng -EdgePath $edgeExe -Html (New-BrandedArtHtml -Width 1440 -Height 2160 -CardSize 720 -LogoSize 540 -CardRadius 112) -Width 1440 -Height 2160 -DestinationPath (Join-Path $OutputDir 'StoreLogo9x16.png')

# 4. PromotionalArt16x9 (1920x1080, strictly text-free)
Render-HtmlToPng -EdgePath $edgeExe -Html (New-BrandedArtHtml -Width 1920 -Height 1080 -CardSize 440 -LogoSize 330 -CardRadius 72 -ShowFlowNodes) -Width 1920 -Height 1080 -DestinationPath (Join-Path $OutputDir 'PromotionalArt16x9.png')

# 5. BoxArt (358x358, text-free)
Render-HtmlToPng -EdgePath $edgeExe -Html (New-BrandedArtHtml -Width 358 -Height 358 -CardSize 210 -LogoSize 156 -CardRadius 36) -Width 358 -Height 358 -DestinationPath (Join-Path $OutputDir 'BoxArt.png')

# 6. FeatureBanner (1000x800, text-free)
Render-HtmlToPng -EdgePath $edgeExe -Html (New-BrandedArtHtml -Width 1000 -Height 800 -CardSize 420 -LogoSize 310 -CardRadius 68) -Width 1000 -Height 800 -DestinationPath (Join-Path $OutputDir 'FeatureBanner.png')

# 7. CompactBanner (414x180, text-free)
Render-HtmlToPng -EdgePath $edgeExe -Html (New-BrandedArtHtml -Width 414 -Height 180 -CardSize 124 -LogoSize 92 -CardRadius 22) -Width 414 -Height 180 -DestinationPath (Join-Path $OutputDir 'CompactBanner.png')

Write-Host "Generated 7 Partner Center artwork PNGs in $OutputDir"
