<#
.SYNOPSIS
    Generates deterministic 1920x1080 desktop screenshots for Microsoft Store Partner Center
    into store/screenshots/ using headless Microsoft Edge.
#>
param(
    [string]$SvgPath = (Join-Path $PSScriptRoot '..\assets\logo.svg'),
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\store\screenshots')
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
    throw 'Microsoft Edge (msedge.exe) is required to render Store screenshots.'
}

function Render-Screenshot {
    param(
        [string]$EdgePath,
        [string]$Html,
        [string]$DestinationPath
    )

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('wlr-store-ss-' + [guid]::NewGuid().ToString('N'))
    $profileDir = Join-Path $tempDir 'profile'
    New-Item -ItemType Directory -Path $profileDir -Force | Out-Null
    try {
        $htmlPath = Join-Path $tempDir 'shot.html'
        [System.IO.File]::WriteAllText($htmlPath, $Html, [System.Text.UTF8Encoding]::new($false))
        $uri = ([System.Uri]$htmlPath).AbsoluteUri
        $edgeArgs = @(
            '--headless',
            '--disable-gpu',
            '--no-first-run',
            '--no-default-browser-check',
            "--user-data-dir=$profileDir",
            '--hide-scrollbars',
            '--force-device-scale-factor=1',
            '--default-background-color=ff071526',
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

$resolvedSvg = (Resolve-Path -LiteralPath $SvgPath).Path
$svgMarkup = Get-Content -LiteralPath $resolvedSvg -Raw
$edgeExe = Find-EdgeExecutable
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$baseCss = @'
* { box-sizing: border-box; }
html, body {
  margin: 0; padding: 0; width: 1920px; height: 1080px; overflow: hidden;
  font-family: 'Segoe UI', -apple-system, BlinkMacSystemFont, sans-serif;
  color: #EAF4FF;
  background:
    radial-gradient(ellipse 60% 50% at 88% 14%, rgba(46,230,206,0.20), transparent 70%),
    radial-gradient(ellipse 55% 50% at 12% 88%, rgba(30,138,232,0.24), transparent 70%),
    linear-gradient(135deg, #071526 0%, #0B2340 52%, #06172B 100%);
}
.topbar {
  height: 6px; width: 100%;
  background: linear-gradient(90deg, #1E8AE8 0%, #6CE0FF 50%, #2EE6CE 100%);
}
.header {
  display: flex; align-items: center; justify-content: space-between;
  padding: 36px 68px 20px 68px;
}
.brand { display: flex; align-items: center; gap: 18px; }
.brand svg { width: 52px; height: 52px; }
.brand-title { font-size: 32px; font-weight: 700; letter-spacing: -0.4px; }
.brand-sub { font-size: 18px; color: #9CC8F0; margin-top: 2px; }
.pill {
  padding: 10px 20px; border-radius: 999px;
  background: rgba(18,58,97,0.85); border: 1px solid rgba(46,230,206,0.45);
  color: #6CE0FF; font-size: 15px; font-weight: 600; letter-spacing: 0.8px;
}
.workspace {
  display: flex; gap: 36px; padding: 14px 68px 48px 68px; height: 910px;
}
.window {
  background: #0D1117; border: 1px solid rgba(108,224,255,0.24);
  border-radius: 16px; overflow: hidden;
  box-shadow: 0 24px 64px rgba(0,0,0,0.55);
  display: flex; flex-direction: column;
}
.win-bar {
  height: 46px; background: #161B22; border-bottom: 1px solid rgba(255,255,255,0.08);
  display: flex; align-items: center; justify-content: space-between; padding: 0 18px;
  font-size: 15px; color: #C9D1D9; font-weight: 600;
}
.win-dots { display: flex; gap: 10px; }
.dot { width: 12px; height: 12px; border-radius: 50%; background: #30363D; }
.code {
  flex: 1; padding: 28px 32px;
  font-family: 'Cascadia Code', Consolas, monospace;
  font-size: 20px; line-height: 1.62; color: #E6EDF3; white-space: pre;
}
.dim { color: #7D8590; }
.cyan { color: #6CE0FF; }
.teal { color: #2EE6CE; }
.green { color: #56D364; }
.amber { color: #E3B341; }
.blue { color: #79C0FF; }
.tray-panel {
  width: 500px; background: #161B22; border: 1px solid rgba(108,224,255,0.28);
  border-radius: 16px; box-shadow: 0 24px 64px rgba(0,0,0,0.55);
  display: flex; flex-direction: column; padding: 24px;
}
.tray-head {
  display: flex; align-items: center; gap: 14px; padding-bottom: 18px;
  border-bottom: 1px solid rgba(255,255,255,0.09);
}
.tray-head svg { width: 40px; height: 40px; }
.status-ok { color: #56D364; font-size: 15px; font-weight: 600; }
.menu-item {
  padding: 14px 16px; border-radius: 10px; font-size: 19px; color: #E6EDF3;
  display: flex; align-items: center; justify-content: space-between;
}
.menu-item.active { background: rgba(30,138,232,0.25); border: 1px solid rgba(108,224,255,0.35); }
.menu-sep { height: 1px; background: rgba(255,255,255,0.09); margin: 10px 0; }
.tag { font-size: 13px; color: #6CE0FF; background: rgba(108,224,255,0.12); padding: 4px 10px; border-radius: 6px; }
.card-col { width: 520px; display: flex; flex-direction: column; gap: 22px; }
.info-card {
  background: rgba(14,46,82,0.68); border: 1px solid rgba(108,224,255,0.24);
  border-radius: 16px; padding: 26px 28px;
}
.info-card h3 { margin: 0 0 10px 0; font-size: 22px; color: #6CE0FF; }
.info-card p { margin: 0; font-size: 18px; line-height: 1.5; color: #D4E7FB; }
'@

# Screenshot 1: System tray + CLI source management
$s1 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$baseCss</style></head><body>
<div class="topbar"></div>
<div class="header">
  <div class="brand">$svgMarkup<div><div class="brand-title">Local Redirector for WinGet</div><div class="brand-sub">System Tray Host &amp; One-Step WinGet Source Setup</div></div></div>
  <div class="pill">HTTPS LOOPBACK &#x00B7; WINGET REST 1.28.0</div>
</div>
<div class="workspace">
  <div class="window" style="flex:1;">
    <div class="win-bar"><span>Windows Terminal - PowerShell 7</span><div class="win-dots"><span class="dot"></span><span class="dot"></span><span class="dot"></span></div></div>
    <div class="code"><span class="teal">PS C:\&gt;</span> wlr --version
<span class="cyan">0.6.0+win-x64</span>

<span class="teal">PS C:\&gt;</span> wlr source add --elevate
<span class="green">Registered WinGet REST source 'Local.AdoRedirector'</span>
  URL:         <span class="cyan">https://localhost:50443</span>
  Type:        Microsoft.Rest
  Trust Level: Trusted

<span class="teal">PS C:\&gt;</span> wlr source status
  Source Name: <span class="cyan">Local.AdoRedirector</span>
  Endpoint:    <span class="cyan">https://localhost:50443</span>
  Registered:  <span class="green">Yes</span>
  Server:      <span class="green">Healthy (WinGet REST Source 1.28.0)</span>
  HTTPS Cert:  <span class="green">Trusted (CurrentUser\Root)</span>
  Auth:        <span class="teal">Entra ID WAM Broker + GitHub CLI</span></div>
  </div>
  <div class="tray-panel">
    <div class="tray-head">
      $svgMarkup
      <div>
        <div style="font-size:21px;font-weight:700;">Local Redirector for WinGet</div>
        <div class="status-ok">Running on https://localhost:50443</div>
      </div>
    </div>
    <div style="margin-top:14px;">
      <div class="menu-item active"><span>Add to WinGet Sources</span><span class="tag">UAC</span></div>
      <div class="menu-item"><span>Remove from WinGet Sources</span></div>
      <div class="menu-item"><span>Copy 'winget source add' Command</span></div>
      <div class="menu-sep"></div>
      <div class="menu-item"><span>Install &amp; Trust HTTPS Certificate</span><span class="tag">Trusted</span></div>
      <div class="menu-item"><span>Open User Config (appsettings.json)</span></div>
      <div class="menu-item"><span>Open Log Folder</span></div>
      <div class="menu-sep"></div>
      <div class="menu-item"><span>Refresh Build List</span></div>
      <div class="menu-item"><span>Clear Metadata Cache</span></div>
      <div class="menu-sep"></div>
      <div class="menu-item" style="color:#F85149;"><span>Exit</span></div>
    </div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s1 -DestinationPath (Join-Path $OutputDir '01-tray-and-source-setup.png')

# Screenshot 2: winget search & install across Pipelines, Feeds, and GitHub Releases
$s2 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$baseCss</style></head><body>
<div class="topbar"></div>
<div class="header">
  <div class="brand">$svgMarkup<div><div class="brand-title">Local Redirector for WinGet</div><div class="brand-sub">Install Private CI Artifacts, Feeds &amp; Releases with Standard WinGet Commands</div></div></div>
  <div class="pill">ZERO STORED PATS &#x00B7; DIRECT STREAMING</div>
</div>
<div class="workspace">
  <div class="window" style="flex:1;">
    <div class="win-bar"><span>Windows Terminal - winget</span><div class="win-dots"><span class="dot"></span><span class="dot"></span><span class="dot"></span></div></div>
    <div class="code"><span class="teal">PS C:\&gt;</span> winget search --source Local.AdoRedirector
Name                  Id                        Version        Match
--------------------------------------------------------------------------------
Contoso Desktop App   <span class="cyan">Contoso.DesktopApp</span>        2.14.0.482     Pipeline (main)
Contoso CLI Tool      <span class="cyan">Contoso.CliTool</span>           1.8.3          Artifacts Feed
Contoso Private Agent <span class="cyan">Contoso.PrivateAgent</span>      3.2.1          GitHub Release

<span class="teal">PS C:\&gt;</span> winget install Contoso.DesktopApp --source Local.AdoRedirector
Found Contoso Desktop App [<span class="cyan">Contoso.DesktopApp</span>] Version 2.14.0.482
Downloading <span class="blue">https://localhost:50443/artifacts/Contoso.DesktopApp/482/msix-x64</span>
  <span class="green">&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;&#x2588;</span>  48.2 MB / 48.2 MB
<span class="green">Successfully verified installer hash</span>
Starting package install...
<span class="green">Successfully installed</span></div>
  </div>
  <div class="card-col">
    <div class="info-card">
      <h3>Azure Pipelines Artifacts</h3>
      <p>Stream MSIX, MSI, WiX, Burn, EXE, Inno, Nullsoft, portable binaries, and on-the-fly deterministic folder ZIPs with branch, tag, and stage filters.</p>
    </div>
    <div class="info-card">
      <h3>Azure Artifacts Feeds</h3>
      <p>Install tools directly from NuGet (.nupkg), npm (.tgz), PyPI (.whl), and Cargo (.crate) feeds with @view and version-pattern filtering.</p>
    </div>
    <div class="info-card">
      <h3>GitHub Releases</h3>
      <p>Serve public and private repository assets authenticated via local gh auth token, merging attached WinGet YAML or JSON manifests automatically.</p>
    </div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s2 -DestinationPath (Join-Path $OutputDir '02-winget-install-artifacts.png')

# Screenshot 3: Declarative DSC v3 / WinGet Configuration
$s3 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$baseCss</style></head><body>
<div class="topbar"></div>
<div class="header">
  <div class="brand">$svgMarkup<div><div class="brand-title">Local Redirector for WinGet</div><div class="brand-sub">Native Microsoft DSC v3 &amp; WinGet Configuration Resources</div></div></div>
  <div class="pill">8 AUTO-DISCOVERED DSC V3 RESOURCES</div>
</div>
<div class="workspace">
  <div class="window" style="flex:1;">
    <div class="win-bar"><span>redirector.dsc.yaml</span><div class="win-dots"><span class="dot"></span><span class="dot"></span><span class="dot"></span></div></div>
    <div class="code"><span class="dim"># Declarative WinGet Local Redirector setup</span>
<span class="cyan">`$schema</span>: https://aka.ms/dsc/schemas/v3/bundled/config/document.json
<span class="cyan">resources</span>:
  - <span class="blue">name</span>: Configure Redirector Settings
    <span class="blue">type</span>: <span class="teal">Shmuelie.WinGetLocalRedirector/Settings</span>
    <span class="blue">properties</span>:
      DefaultOrganization: https://dev.azure.com/contoso/
      Port: <span class="amber">50443</span>
      BuildsPerPackage: <span class="amber">5</span>

  - <span class="blue">name</span>: Add Desktop App Pipeline
    <span class="blue">type</span>: <span class="teal">Shmuelie.WinGetLocalRedirector/Package</span>
    <span class="blue">properties</span>:
      PackageIdentifier: Contoso.DesktopApp
      Project: Engineering
      DefinitionId: <span class="amber">12345</span>
      Branch: refs/heads/main
      BuildTags: [ signed ]
      RequiredStages: [ Build, Package ]</div>
  </div>
  <div class="window" style="width:760px;">
    <div class="win-bar"><span>Windows Terminal - dsc</span><div class="win-dots"><span class="dot"></span><span class="dot"></span><span class="dot"></span></div></div>
    <div class="code"><span class="teal">PS C:\&gt;</span> dsc resource list -a *WinGetLocalRedirector*
<span class="cyan">Shmuelie.WinGetLocalRedirector/Config</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/Settings</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/Package</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/PipelineSource</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/FeedPackage</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/FeedSource</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/GitHubPackage</span>
<span class="cyan">Shmuelie.WinGetLocalRedirector/GitHubSource</span>

<span class="teal">PS C:\&gt;</span> dsc config set -f redirector.dsc.yaml
<span class="green">Applied 2 resources cleanly (inDesiredState: true)</span>

<span class="teal">PS C:\&gt;</span> dsc config test -f redirector.dsc.yaml
<span class="green">All resources are in desired state.</span></div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s3 -DestinationPath (Join-Path $OutputDir '03-dsc-v3-configuration.png')

# Screenshot 4: appsettings.json with Draft 2020-12 JSON Schema IntelliSense
$s4 = @"
<!doctype html><html><head><meta charset="utf-8"><style>$baseCss</style></head><body>
<div class="topbar"></div>
<div class="header">
  <div class="brand">$svgMarkup<div><div class="brand-title">Local Redirector for WinGet</div><div class="brand-sub">Hot-Reloadable appsettings.json with Draft 2020-12 JSON Schema IntelliSense</div></div></div>
  <div class="pill">LIVE CONFIG HOT-RELOAD &#x00B7; ZERO RESTARTS</div>
</div>
<div class="workspace">
  <div class="window" style="flex:1;">
    <div class="win-bar"><span>%APPDATA%\winget-local-redirector\appsettings.json</span><div class="win-dots"><span class="dot"></span><span class="dot"></span><span class="dot"></span></div></div>
    <div class="code">{
  <span class="cyan">"`$schema"</span>: <span class="green">"https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json"</span>,
  <span class="cyan">"Redirector"</span>: {
    <span class="blue">"SourceIdentifier"</span>: <span class="green">"Local.AdoRedirector"</span>,
    <span class="blue">"Port"</span>: <span class="amber">50443</span>,
    <span class="blue">"DefaultOrganization"</span>: <span class="green">"https://dev.azure.com/contoso/"</span>,
    <span class="blue">"Packages"</span>: [
      {
        <span class="blue">"PackageIdentifier"</span>: <span class="green">"Contoso.DesktopApp"</span>,
        <span class="blue">"Project"</span>: <span class="green">"Engineering"</span>,
        <span class="blue">"DefinitionId"</span>: <span class="amber">12345</span>,
        <span class="blue">"Branch"</span>: <span class="green">"refs/heads/release/*"</span>,
        <span class="blue">"BuildTags"</span>: [ <span class="green">"signed"</span> ],
        <span class="blue">"RequiredStages"</span>: [ <span class="green">"Build"</span>, <span class="green">"Package"</span> ],
        <span class="blue">"Installers"</span>: [ { <span class="blue">"ArtifactName"</span>: <span class="green">"drop"</span>, <span class="blue">"FilePattern"</span>: <span class="green">"**/*.msix"</span>, <span class="blue">"InstallerType"</span>: <span class="green">"msix"</span> } ]
      }
    ],
    <span class="blue">"FeedPackages"</span>: [
      { <span class="blue">"PackageIdentifier"</span>: <span class="green">"Contoso.CliTool"</span>, <span class="blue">"Feed"</span>: <span class="green">"Tools@Release"</span>, <span class="blue">"VersionPattern"</span>: <span class="green">"1.*"</span> }
    ],
    <span class="blue">"GitHubPackages"</span>: [
      { <span class="blue">"PackageIdentifier"</span>: <span class="green">"Contoso.PrivateAgent"</span>, <span class="blue">"Repository"</span>: <span class="green">"contoso/private-agent"</span>, <span class="blue">"TagPattern"</span>: <span class="green">"v*"</span> }
    ]
  }
}</div>
  </div>
</div>
</body></html>
"@
Render-Screenshot -EdgePath $edgeExe -Html $s4 -DestinationPath (Join-Path $OutputDir '04-appsettings-schema-intellisense.png')

Write-Host "Generated 4 desktop screenshots (1920x1080) in $OutputDir"
