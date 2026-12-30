<#
.SYNOPSIS
    Generates 6 clean, authentic 1920x1080 desktop screenshots for Microsoft
    Store Partner Center under store/screenshots/.

.DESCRIPTION
    Renders six deterministic 1920x1080 PNG views matching real Windows Terminal,
    Windows 11 system-tray context menu, and VS Code editor chrome without any
    marketing headers, hero banners, or pill badges. Key UI content is framed in
    the upper two-thirds per Partner Center screenshot guidelines.

    Works under both Windows PowerShell 5.1 and PowerShell 7 using headless
    Microsoft Edge.

.PARAMETER RepoRoot
    Optional repository root path. Defaults to the parent of scripts/.

.EXAMPLE
    pwsh .\scripts\New-StoreScreenshots.ps1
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
    throw 'Microsoft Edge (msedge.exe) is required to render Store screenshots.'
}

function Render-Screenshot {
    param(
        [string] $EdgePath,
        [string] $Html,
        [string] $DestinationPath
    )

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-store-ss-' + [guid]::NewGuid().ToString('N'))
    $profileDir = Join-Path $tempDir 'profile'
    New-Item -ItemType Directory -Path $profileDir -Force | Out-Null
    try {
        $htmlPath = Join-Path $tempDir 'shot.html'
        [System.IO.File]::WriteAllText($htmlPath, $Html, (New-Object System.Text.UTF8Encoding($false)))
        $uri = ([System.Uri]$htmlPath).AbsoluteUri
        $edgeArgs = @(
            '--headless',
            '--disable-gpu',
            '--no-first-run',
            '--no-default-browser-check',
            "--user-data-dir=$profileDir",
            '--hide-scrollbars',
            '--force-device-scale-factor=1',
            '--default-background-color=ff0c0c0c',
            '--window-size=1920,1080',
            "--screenshot=$DestinationPath",
            $uri
        )
        $proc = Start-Process -FilePath $EdgePath -ArgumentList $edgeArgs -Wait -PassThru -WindowStyle Hidden
        if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $DestinationPath)) {
            throw "Headless Edge failed to render '$DestinationPath' (exit code $($proc.ExitCode))."
        }
    }
    finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$svgPath = Join-Path $RepoRoot 'assets\logo.svg'
if (-not (Test-Path -LiteralPath $svgPath -PathType Leaf)) {
    throw "Master vector logo not found at '$svgPath'."
}
$svgMarkup = [System.IO.File]::ReadAllText($svgPath, [System.Text.Encoding]::UTF8)
$outputDir = Join-Path $RepoRoot 'store\screenshots'
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
$edgeExe = Find-EdgeExecutable

# Clean, authentic Windows Terminal + Windows 11 desktop / VS Code CSS (no marketing chrome)
$wtBaseCss = @'
* { box-sizing: border-box; }
html, body {
  margin: 0; padding: 0; width: 1920px; height: 1080px; overflow: hidden;
  font-family: 'Segoe UI', -apple-system, BlinkMacSystemFont, sans-serif;
  background: #0C0C0C; color: #CCCCCC;
}
.wt-frame {
  width: 1920px; height: 1080px; display: flex; flex-direction: column;
  background: #0C0C0C;
}
.wt-tabbar {
  height: 44px; background: #202020; display: flex; align-items: flex-end;
  justify-content: space-between; padding: 0 0 0 12px;
  border-bottom: 1px solid #2D2D2D;
}
.wt-tabs { display: flex; align-items: flex-end; gap: 4px; height: 44px; }
.wt-tab {
  height: 36px; padding: 0 16px; border-radius: 8px 8px 0 0;
  display: flex; align-items: center; gap: 10px; font-size: 13.5px; color: #9E9E9E;
  background: transparent; min-width: 240px; justify-content: space-between;
}
.wt-tab.active { background: #0C0C0C; color: #F2F2F2; font-weight: 500; }
.wt-tab-left { display: flex; align-items: center; gap: 10px; }
.ps-glyph {
  width: 18px; height: 15px; border-radius: 3px; background: #012456;
  border: 1px solid #3B78FF; color: #FFFFFF; font-family: 'Cascadia Mono', Consolas, monospace;
  font-size: 10px; font-weight: 700; display: flex; align-items: center; justify-content: center;
}
.wt-plus { width: 32px; height: 32px; display: flex; align-items: center; justify-content: center; color: #CCCCCC; font-size: 18px; margin-bottom: 2px; }
.wt-caption { display: flex; height: 44px; }
.wt-cap-btn {
  width: 46px; height: 44px; display: flex; align-items: center; justify-content: center;
  color: #CCCCCC; font-size: 12px; font-family: 'Segoe UI', sans-serif;
}
.wt-body { flex: 1; display: flex; background: #0C0C0C; position: relative; overflow: hidden; }
.wt-pane {
  flex: 1; padding: 24px 32px;
  font-family: 'Cascadia Code', 'Cascadia Mono', Consolas, monospace;
  font-size: 20px; line-height: 1.56; color: #CCCCCC; white-space: pre;
  overflow: hidden;
}
.wt-pane + .wt-pane { border-left: 2px solid #2D2D2D; }
.wt-pane.active-border { box-shadow: inset 0 0 0 1px rgba(59,120,255,0.45); }
.c-white { color: #F2F2F2; }
.c-dim { color: #767676; }
.c-green { color: #16C60C; }
.c-softgreen { color: #56D364; }
.c-cyan { color: #61D6D6; }
.c-blue { color: #3B78FF; }
.c-sky { color: #79C0FF; }
.c-yellow { color: #F9F1A5; }
.c-amber { color: #E3B341; }
.c-red { color: #E74856; }
.c-teal { color: #2EE6CE; }

/* Authentic Windows 11 WinUI 3 MenuFlyout tray context menu */
.win11-menu {
  position: absolute; right: 44px; top: 32px; width: 296px;
  background: rgba(44, 44, 44, 0.97);
  border: 1px solid rgba(255, 255, 255, 0.10);
  border-radius: 10px;
  box-shadow: 0 20px 56px rgba(0, 0, 0, 0.72);
  padding: 5px;
  font-family: 'Segoe UI Variable', 'Segoe UI', sans-serif;
  color: #F3F3F3;
}
.win11-mi {
  padding: 7px 12px; border-radius: 5px; font-size: 13.5px; color: #F3F3F3;
  display: flex; align-items: center; gap: 11px;
}
.win11-mi.hover { background: rgba(255,255,255,0.09); }
.win11-mi.header { color: #B4B4B4; font-size: 12.5px; padding: 4px 12px; }
.win11-mi.header.primary { color: #E8E8E8; font-weight: 600; font-size: 13px; padding-top: 6px; }
.win11-glyph {
  width: 16px; text-align: center; font-size: 13px; color: #D0D0D0; flex-shrink: 0;
  font-family: 'Segoe Fluent Icons', 'Segoe MDL2 Assets', 'Segoe UI Symbol', sans-serif;
}
.win11-glyph.ok { color: #6CCB5F; }
.win11-sep { height: 1px; background: rgba(255,255,255,0.08); margin: 4px 6px; }

/* Authentic Windows 11 notification toast */
.win11-toast {
  position: absolute; right: 36px; top: 32px; width: 420px;
  background: rgba(38, 38, 38, 0.97);
  border: 1px solid rgba(255,255,255,0.12);
  border-radius: 10px; padding: 18px 20px;
  box-shadow: 0 18px 48px rgba(0,0,0,0.7);
  font-family: 'Segoe UI', sans-serif;
}
.toast-app { display: flex; align-items: center; gap: 10px; font-size: 13px; color: #C8C8C8; margin-bottom: 10px; }
.toast-app svg { width: 20px; height: 20px; }
.toast-title { font-size: 16px; font-weight: 600; color: #FFFFFF; margin-bottom: 4px; }
.toast-body { font-size: 14px; color: #D0D0D0; line-height: 1.45; }

/* Authentic Windows 11 taskbar strip */
.win11-taskbar {
  height: 48px; background: #1C1C1C; border-top: 1px solid rgba(255,255,255,0.08);
  display: flex; align-items: center; justify-content: flex-end; padding: 0 18px; gap: 18px;
  font-size: 12.5px; color: #E5E5E5;
}
.tray-icon-active {
  width: 32px; height: 32px; border-radius: 6px; background: rgba(255,255,255,0.12);
  display: flex; align-items: center; justify-content: center;
}
.tray-icon-active svg { width: 20px; height: 20px; }

/* Authentic VS Code dark modern window */
.vsc-frame {
  width: 1920px; height: 1080px; display: flex; flex-direction: column;
  background: #1F1F1F; color: #CCCCCC; font-family: 'Segoe UI', sans-serif;
}
.vsc-titlebar {
  height: 38px; background: #181818; border-bottom: 1px solid #2B2B2B;
  display: flex; align-items: center; justify-content: space-between; padding: 0 14px;
  font-size: 13px; color: #CCCCCC;
}
.vsc-main { flex: 1; display: flex; overflow: hidden; }
.vsc-actbar {
  width: 48px; background: #181818; border-right: 1px solid #2B2B2B;
  display: flex; flex-direction: column; align-items: center; padding-top: 14px; gap: 22px;
  color: #858585; font-size: 18px;
}
.vsc-sidebar {
  width: 280px; background: #181818; border-right: 1px solid #2B2B2B;
  padding: 12px 0; font-size: 13.5px;
}
.vsc-side-head { padding: 0 16px 10px 16px; font-size: 11px; letter-spacing: 0.8px; color: #969696; text-transform: uppercase; }
.vsc-tree-item { padding: 5px 16px; color: #CCCCCC; display: flex; align-items: center; gap: 8px; }
.vsc-tree-item.active { background: #37373D; color: #FFFFFF; }
.vsc-editor-col { flex: 1; display: flex; flex-direction: column; background: #1F1F1F; position: relative; }
.vsc-tabs { height: 38px; background: #181818; border-bottom: 1px solid #2B2B2B; display: flex; }
.vsc-tab {
  padding: 0 18px; display: flex; align-items: center; gap: 8px; font-size: 13.5px;
  background: #1F1F1F; color: #FFFFFF; border-top: 1px solid #0078D4; border-right: 1px solid #2B2B2B;
}
.vsc-breadcrumb {
  height: 28px; padding: 0 18px; display: flex; align-items: center; font-size: 12.5px; color: #969696;
  border-bottom: 1px solid #262626;
}
.vsc-code-wrap { flex: 1; display: flex; overflow: hidden; padding-top: 12px; }
.vsc-gutter {
  width: 64px; text-align: right; padding-right: 18px;
  font-family: 'Cascadia Code', Consolas, monospace; font-size: 19px; line-height: 1.54; color: #6E7681;
  user-select: none; white-space: pre;
}
.vsc-code {
  flex: 1; font-family: 'Cascadia Code', Consolas, monospace; font-size: 19px; line-height: 1.54;
  color: #D4D4D4; white-space: pre; padding-right: 24px;
}
.vsc-suggest {
  position: absolute; left: 530px; top: 345px; width: 620px;
  background: #252526; border: 1px solid #454545; border-radius: 6px;
  box-shadow: 0 14px 36px rgba(0,0,0,0.65); overflow: hidden;
  font-family: 'Cascadia Code', Consolas, monospace; font-size: 15px;
}
.vsc-sug-row { padding: 7px 14px; display: flex; justify-content: space-between; color: #CCCCCC; }
.vsc-sug-row.sel { background: #04395E; color: #FFFFFF; }
.vsc-sug-doc {
  background: #1E1E1E; border-top: 1px solid #3C3C3C; padding: 10px 14px;
  font-family: 'Segoe UI', sans-serif; font-size: 13.5px; color: #CCCCCC; line-height: 1.45;
}
.vsc-statusbar {
  height: 26px; background: #0078D4; color: #FFFFFF; font-size: 12.5px;
  display: flex; align-items: center; justify-content: space-between; padding: 0 14px;
}
.j-key { color: #9CDCFE; }
.j-str { color: #CE9178; }
.j-num { color: #B5CEA8; }
.j-bool { color: #569CD6; }
.j-com { color: #6A9955; }
'@

$winButtons = '<div class="wt-caption"><div class="wt-cap-btn">&#x2500;</div><div class="wt-cap-btn">&#x25A1;</div><div class="wt-cap-btn">&#x2715;</div></div>'

# 1. System tray context menu + wlr CLI source setup
$s1 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$wtBaseCss</style></head><body>
<div class="wt-frame">
  <div class="wt-tabbar">
    <div class="wt-tabs">
      <div class="wt-tab active"><div class="wt-tab-left"><span class="ps-glyph">&gt;_</span><span>PowerShell 7</span></div><span>&#x2715;</span></div>
      <div class="wt-plus">+</div>
    </div>
    $winButtons
  </div>
  <div class="wt-body">
    <div class="wt-pane"><span class="c-teal">PS C:\&gt;</span> <span class="c-white">wlr --version</span>
<span class="c-cyan">0.7.1+win-x64</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">wlr source add --elevate</span>
<span class="c-softgreen">Registered WinGet REST source 'Local.AdoRedirector'</span>
  URL:         <span class="c-cyan">https://localhost:47443</span>
  Type:        Microsoft.Rest
  Trust Level: Trusted

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">wlr source status</span>
  Source Name: <span class="c-cyan">Local.AdoRedirector</span>
  Endpoint:    <span class="c-cyan">https://localhost:47443</span>
  Registered:  <span class="c-softgreen">Yes</span>
  Server:      <span class="c-softgreen">Healthy (WinGet REST Source 1.28.0)</span>
  HTTPS Cert:  <span class="c-softgreen">Trusted (CurrentUser\Root)</span>
  Auth:        <span class="c-sky">Entra ID WAM Broker + GitHub CLI</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget source list</span>
Name                Argument                Explicit
----------------------------------------------------
Local.AdoRedirector https://localhost:47443 false
msstore             https://storeedgefd...  false
winget              https://cdn.winget...   false</div>

    <div class="win11-menu">
      <div class="win11-mi header primary"><span class="win11-glyph ok">&#xE73E;</span><span>v0.7.1 &middot; Running</span></div>
      <div class="win11-mi header"><span class="win11-glyph"></span><span>https://localhost:47443</span></div>
      <div class="win11-mi header"><span class="win11-glyph"></span><span>4 pkgs, 2 sources &middot; 12 cached</span></div>
      <div class="win11-sep"></div>
      <div class="win11-mi hover"><span class="win11-glyph">&#xE710;</span><span>Add to WinGet Sources</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE74D;</span><span>Remove WinGet Source</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE8C8;</span><span>Copy 'winget source add'</span></div>
      <div class="win11-sep"></div>
      <div class="win11-mi"><span class="win11-glyph">&#xEB95;</span><span>Install &amp; Trust Certificate</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE77B;</span><span>Sign In / Refresh ADO</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE73E;</span><span>Start with Windows</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE713;</span><span>Open User Config</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE9F5;</span><span>Open Logs</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE72C;</span><span>Refresh Build List</span></div>
      <div class="win11-mi"><span class="win11-glyph">&#xEA99;</span><span>Clear Metadata Cache</span></div>
      <div class="win11-sep"></div>
      <div class="win11-mi"><span class="win11-glyph">&#xE7E8;</span><span>Exit</span></div>
    </div>
  </div>
  <div class="win11-taskbar">
    <span>^</span>
    <div class="tray-icon-active">$svgMarkup</div>
    <span>ENG</span>
    <span>4:02 PM</span>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s1 -DestinationPath (Join-Path $outputDir '01-tray-and-source-setup.png')

# 2. Azure Pipelines search & install with winget + live server request log split pane
$s2 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$wtBaseCss</style></head><body>
<div class="wt-frame">
  <div class="wt-tabbar">
    <div class="wt-tabs">
      <div class="wt-tab active"><div class="wt-tab-left"><span class="ps-glyph">&gt;_</span><span>PowerShell 7 - winget</span></div><span>&#x2715;</span></div>
      <div class="wt-plus">+</div>
    </div>
    $winButtons
  </div>
  <div class="wt-body">
    <div class="wt-pane active-border" style="flex:1.25;"><span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget search --source Local.AdoRedirector</span>
Name                  Id                        Version        Match
--------------------------------------------------------------------------
Contoso Desktop App   <span class="c-cyan">Contoso.DesktopApp</span>        2.14.0.482     Pipeline
Contoso Build Helper  <span class="c-cyan">Contoso.BuildHelper</span>       1.4.2.910      Pipeline
Contoso CLI Tool      <span class="c-cyan">Contoso.CliTool</span>           1.8.3          Feed
Contoso Private Agent <span class="c-cyan">Contoso.PrivateAgent</span>      3.2.1          GitHub

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget install Contoso.DesktopApp --source Local.AdoRedirector</span>
Found Contoso Desktop App [<span class="c-cyan">Contoso.DesktopApp</span>] Version 2.14.0.482
This application is licensed to you by its owner.
Downloading <span class="c-sky">https://localhost:47443/artifacts/Contoso.DesktopApp/482/msix-x64</span>
  <span class="c-softgreen">&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;</span>  48.2 MB / 48.2 MB
<span class="c-softgreen">Successfully verified installer hash</span>
Starting package install...
<span class="c-softgreen">Successfully installed</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget upgrade --source Local.AdoRedirector</span>
No applicable upgrade found.</div>

    <div class="wt-pane" style="flex:0.75;font-size:17px;"><span class="c-dim"># Live loopback server log (wlr --console)</span>
<span class="c-dim">16:02:11</span> <span class="c-softgreen">info</span>  Listening on https://localhost:47443
<span class="c-dim">16:02:14</span> <span class="c-softgreen">info</span>  GET /information -&gt; 200 (REST 1.28.0)
<span class="c-dim">16:02:14</span> <span class="c-softgreen">info</span>  POST /manifestSearch -&gt; 4 packages
<span class="c-dim">16:02:15</span> <span class="c-cyan">auth</span>  Entra ID WAM silent token acquired
               org=https://dev.azure.com/contoso/
<span class="c-dim">16:02:15</span> <span class="c-softgreen">info</span>  Pipeline def=12345 branch=refs/heads/main
               tags=[signed] stages=[Build,Package]
               matched build #482 (2.14.0.482)
<span class="c-dim">16:02:16</span> <span class="c-softgreen">info</span>  Cache hit: SHA-256 + MSIX metadata
               PackageFamilyName=Contoso.DesktopApp_8wekyb3d8bbwe
<span class="c-dim">16:02:17</span> <span class="c-softgreen">info</span>  GET /packageManifests/Contoso.DesktopApp -&gt; 200
<span class="c-dim">16:02:18</span> <span class="c-softgreen">info</span>  GET /artifacts/Contoso.DesktopApp/482/msix-x64
               streaming directly from ADO storage
               (Authorization stripped on SAS redirect)
<span class="c-dim">16:02:20</span> <span class="c-softgreen">info</span>  Stream completed: 50,541,312 bytes (200)</div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s2 -DestinationPath (Join-Path $outputDir '02-winget-install-pipelines.png')

# 3. Azure Artifacts Feeds (NuGet/npm/PyPI/Cargo) + GitHub Releases
$s3 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$wtBaseCss</style></head><body>
<div class="wt-frame">
  <div class="wt-tabbar">
    <div class="wt-tabs">
      <div class="wt-tab active"><div class="wt-tab-left"><span class="ps-glyph">&gt;_</span><span>PowerShell 7 - Feeds &amp; GitHub</span></div><span>&#x2715;</span></div>
      <div class="wt-plus">+</div>
    </div>
    $winButtons
  </div>
  <div class="wt-body">
    <div class="wt-pane active-border"><span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget show Contoso.CliTool --source Local.AdoRedirector</span>
Found Contoso CLI Tool [<span class="c-cyan">Contoso.CliTool</span>]
Version: 1.8.3
Publisher: Contoso Engineering
Description: Internal CLI package from Azure Artifacts feed Tools@Release
Installer:
  Installer Type: zip (nested portable)
  Architecture: x64
  Download Url: <span class="c-sky">https://localhost:47443/feed-artifacts/Contoso.CliTool/1.8.3/x64</span>
  SHA256: <span class="c-yellow">8e4c1a9f2d7b...39c4</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget install Contoso.CliTool --source Local.AdoRedirector</span>
Found Contoso CLI Tool [<span class="c-cyan">Contoso.CliTool</span>] Version 1.8.3
Downloading <span class="c-sky">https://localhost:47443/feed-artifacts/Contoso.CliTool/1.8.3/x64</span>
  <span class="c-softgreen">&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;</span>  14.6 MB / 14.6 MB
<span class="c-softgreen">Successfully verified installer hash</span>
Extracting archive...
<span class="c-softgreen">Successfully installed</span></div>

    <div class="wt-pane"><span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget install Contoso.PrivateAgent --source Local.AdoRedirector</span>
Found Contoso Private Agent [<span class="c-cyan">Contoso.PrivateAgent</span>] Version 3.2.1
Downloading <span class="c-sky">https://localhost:47443/github-artifacts/Contoso.PrivateAgent/v3.2.1/msi-x64</span>
  <span class="c-softgreen">&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;</span>  29.1 MB / 29.1 MB
<span class="c-softgreen">Successfully verified installer hash</span>
Starting package install...
<span class="c-softgreen">Successfully installed</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">winget list --source Local.AdoRedirector</span>
Name                  Id                    Version
-----------------------------------------------------
Contoso Desktop App   <span class="c-cyan">Contoso.DesktopApp</span>    2.14.0.482
Contoso CLI Tool      <span class="c-cyan">Contoso.CliTool</span>       1.8.3
Contoso Private Agent <span class="c-cyan">Contoso.PrivateAgent</span>  3.2.1</div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s3 -DestinationPath (Join-Path $outputDir '03-feeds-and-github-releases.png')

# 4. Guided HTTPS certificate trust & wlr CLI diagnostics
$s4 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$wtBaseCss</style></head><body>
<div class="wt-frame">
  <div class="wt-tabbar">
    <div class="wt-tabs">
      <div class="wt-tab active"><div class="wt-tab-left"><span class="ps-glyph">&gt;_</span><span>PowerShell 7 - wlr CLI</span></div><span>&#x2715;</span></div>
      <div class="wt-plus">+</div>
    </div>
    $winButtons
  </div>
  <div class="wt-body">
    <div class="wt-pane"><span class="c-teal">PS C:\&gt;</span> <span class="c-white">wlr --help</span>
<span class="c-white">Local Redirector for WinGet (0.7.1)</span>
Loopback HTTPS WinGet REST Source (1.28.0) for Azure Pipelines,
Azure Artifacts feeds, and GitHub Releases.

<span class="c-cyan">Usage:</span>
  wlr [options]
  wlr source &lt;add|remove|status&gt; [options]
  wlr dsc &lt;resource&gt; &lt;get|test|set|delete|export|schema&gt;
  wlr dsc rpc

<span class="c-cyan">Options:</span>
  --console          Run in foreground console mode
  --tray             Run in Windows system tray (default)
  --schema           Print Draft 2020-12 JSON Schema for appsettings.json
  --version          Print application version and architecture

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">wlr source status --json</span>
{
  <span class="c-sky">"SourceName"</span>: <span class="c-yellow">"Local.AdoRedirector"</span>,
  <span class="c-sky">"Endpoint"</span>: <span class="c-yellow">"https://localhost:47443"</span>,
  <span class="c-sky">"Registered"</span>: <span class="c-softgreen">true</span>,
  <span class="c-sky">"ServerHealthy"</span>: <span class="c-softgreen">true</span>,
  <span class="c-sky">"RestApiVersion"</span>: <span class="c-yellow">"1.28.0"</span>,
  <span class="c-sky">"CertificateTrusted"</span>: <span class="c-softgreen">true</span>
}</div>

    <div class="win11-toast">
      <div class="toast-app">$svgMarkup<span>Local Redirector for WinGet</span></div>
      <div class="toast-title">HTTPS certificate installed and trusted</div>
      <div class="toast-body">Localhost TLS certificate added to CurrentUser\Root. Server is now listening on https://localhost:47443 (WinGet REST Source 1.28.0).</div>
    </div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s4 -DestinationPath (Join-Path $outputDir '04-https-cert-and-cli.png')

# 5. Declarative DSC v3 / WinGet Configuration (split editor + terminal)
$s5 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$wtBaseCss</style></head><body>
<div class="wt-frame">
  <div class="wt-tabbar">
    <div class="wt-tabs">
      <div class="wt-tab active"><div class="wt-tab-left"><span class="ps-glyph">&gt;_</span><span>PowerShell 7 - Microsoft DSC v3</span></div><span>&#x2715;</span></div>
      <div class="wt-plus">+</div>
    </div>
    $winButtons
  </div>
  <div class="wt-body">
    <div class="wt-pane" style="flex:0.95;"><span class="c-dim"># redirector.dsc.yaml</span>
<span class="c-cyan">`$schema</span>: https://aka.ms/dsc/schemas/v3/bundled/config/document.json
<span class="c-cyan">resources</span>:
  - <span class="c-sky">name</span>: Configure Redirector Settings
    <span class="c-sky">type</span>: <span class="c-teal">Shmuelie.WinGetLocalRedirector/Settings</span>
    <span class="c-sky">properties</span>:
      DefaultOrganization: https://dev.azure.com/contoso/
      Port: <span class="c-amber">47443</span>
      BuildsPerPackage: <span class="c-amber">5</span>

  - <span class="c-sky">name</span>: Add Desktop App Pipeline
    <span class="c-sky">type</span>: <span class="c-teal">Shmuelie.WinGetLocalRedirector/Package</span>
    <span class="c-sky">properties</span>:
      PackageIdentifier: Contoso.DesktopApp
      Project: Engineering
      DefinitionId: <span class="c-amber">12345</span>
      Branch: refs/heads/main
      BuildTags: [ signed ]
      RequiredStages: [ Build, Package ]</div>

    <div class="wt-pane active-border" style="flex:1.05;"><span class="c-teal">PS C:\&gt;</span> <span class="c-white">dsc resource list -a *WinGetLocalRedirector*</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/Config</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/Settings</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/Package</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/PipelineSource</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/FeedPackage</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/FeedSource</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/GitHubPackage</span>
<span class="c-cyan">Shmuelie.WinGetLocalRedirector/GitHubSource</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">dsc config set --what-if -f redirector.dsc.yaml</span>
<span class="c-yellow">[what-if]</span> Update Shmuelie.WinGetLocalRedirector/Settings
<span class="c-yellow">[what-if]</span> Add    Shmuelie.WinGetLocalRedirector/Package (Contoso.DesktopApp)

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">dsc config set -f redirector.dsc.yaml</span>
<span class="c-softgreen">Applied 2 resources cleanly (inDesiredState: true)</span>

<span class="c-teal">PS C:\&gt;</span> <span class="c-white">dsc config test -f redirector.dsc.yaml</span>
<span class="c-softgreen">All resources are in desired state.</span></div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s5 -DestinationPath (Join-Path $outputDir '05-dsc-v3-configuration.png')

# 6. Authentic VS Code editor with Draft 2020-12 JSON Schema IntelliSense
$lineNums = (1..27 | ForEach-Object { "$_" }) -join "`n"
$s6 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$wtBaseCss</style></head><body>
<div class="vsc-frame">
  <div class="vsc-titlebar">
    <span>appsettings.json - winget-local-redirector - Visual Studio Code</span>
    <span style="color:#858585;">&#x2500; &nbsp;&nbsp; &#x25A1; &nbsp;&nbsp; &#x2715;</span>
  </div>
  <div class="vsc-main">
    <div class="vsc-actbar">
      <span style="color:#FFFFFF;">&#x25A3;</span>
      <span>&#x2315;</span>
      <span>&#x2387;</span>
    </div>
    <div class="vsc-sidebar">
      <div class="vsc-side-head">Explorer</div>
      <div class="vsc-tree-item" style="color:#969696;">v winget-local-redirector</div>
      <div class="vsc-tree-item active" style="padding-left:32px;"><span style="color:#E3B341;">{}</span> appsettings.json</div>
      <div class="vsc-tree-item" style="padding-left:32px;"><span style="color:#9CDCFE;">[]</span> metadata-cache.json</div>
      <div class="vsc-tree-item" style="padding-left:32px;"><span style="color:#969696;">&gt;</span> logs</div>
    </div>
    <div class="vsc-editor-col">
      <div class="vsc-tabs">
        <div class="vsc-tab"><span style="color:#E3B341;">{}</span> appsettings.json <span style="color:#858585;margin-left:8px;">&#x2715;</span></div>
      </div>
      <div class="vsc-breadcrumb">%APPDATA% &gt; winget-local-redirector &gt; appsettings.json &gt; Redirector &gt; Packages</div>
      <div class="vsc-code-wrap">
        <div class="vsc-gutter">$lineNums</div>
        <div class="vsc-code">{
  <span class="j-key">"`$schema"</span>: <span class="j-str">"https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json"</span>,
  <span class="j-key">"Redirector"</span>: {
    <span class="j-key">"SourceIdentifier"</span>: <span class="j-str">"Local.AdoRedirector"</span>,
    <span class="j-key">"Port"</span>: <span class="j-num">47443</span>,
    <span class="j-key">"DefaultOrganization"</span>: <span class="j-str">"https://dev.azure.com/contoso/"</span>,
    <span class="j-key">"Packages"</span>: [
      {
        <span class="j-key">"PackageIdentifier"</span>: <span class="j-str">"Contoso.DesktopApp"</span>,
        <span class="j-key">"Project"</span>: <span class="j-str">"Engineering"</span>,
        <span class="j-key">"DefinitionId"</span>: <span class="j-num">12345</span>,
        <span class="j-key">"Branch"</span>: <span class="j-str">"refs/heads/release/*"</span>,
        <span class="j-key">"BuildTags"</span>: [ <span class="j-str">"signed"</span> ],
        <span class="j-key">"RequiredStages"</span>: [ <span class="j-str">"Build"</span>, <span class="j-str">"Package"</span> ],
        <span class="j-key">"Installers"</span>: [
          { <span class="j-key">"ArtifactName"</span>: <span class="j-str">"drop"</span>, <span class="j-key">"FilePattern"</span>: <span class="j-str">"**/*.msix"</span>, <span class="j-key">"InstallerType"</span>: <span class="j-str">"msix"</span> }
        ]
      }
    ],
    <span class="j-key">"FeedPackages"</span>: [
      { <span class="j-key">"PackageIdentifier"</span>: <span class="j-str">"Contoso.CliTool"</span>, <span class="j-key">"Feed"</span>: <span class="j-str">"Tools@Release"</span>, <span class="j-key">"VersionPattern"</span>: <span class="j-str">"1.*"</span> }
    ],
    <span class="j-key">"GitHubPackages"</span>: [
      { <span class="j-key">"PackageIdentifier"</span>: <span class="j-str">"Contoso.PrivateAgent"</span>, <span class="j-key">"Repository"</span>: <span class="j-str">"contoso/private-agent"</span>, <span class="j-key">"TagPattern"</span>: <span class="j-str">"v*"</span> }
    ]
  }
}</div>
      </div>

      <div class="vsc-suggest">
        <div class="vsc-sug-row sel"><span>RequiredStages</span><span style="color:#9CDCFE;">string[]</span></div>
        <div class="vsc-sug-row"><span>AllowStageWarnings</span><span style="color:#9CDCFE;">boolean</span></div>
        <div class="vsc-sug-row"><span>BuildNumberPattern</span><span style="color:#9CDCFE;">string</span></div>
        <div class="vsc-sug-row"><span>BuildReasons</span><span style="color:#9CDCFE;">string[]</span></div>
        <div class="vsc-sug-row"><span>BuildResults</span><span style="color:#9CDCFE;">string[]</span></div>
        <div class="vsc-sug-doc"><strong>RequiredStages</strong> &mdash; Azure Pipelines stages that must succeed in the build timeline before a build is eligible for WinGet discovery (appsettings.schema.json, Draft 2020-12).</div>
      </div>
    </div>
  </div>
  <div class="vsc-statusbar">
    <span>appsettings.schema.json (Draft 2020-12) &nbsp;|&nbsp; 0 Problems</span>
    <span>Ln 14, Col 25 &nbsp;&nbsp; Spaces: 2 &nbsp;&nbsp; UTF-8 &nbsp;&nbsp; JSON</span>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s6 -DestinationPath (Join-Path $outputDir '06-appsettings-schema-intellisense.png')

Write-Host "Generated 6 clean desktop screenshots (1920x1080) in $outputDir"
