---
title: Getting Started
description: Trust the localhost HTTPS certificate, install WinGet Local Redirector via WinGet, ZIP, or MSIX, and register the WinGet REST source.
---

# Getting Started

This guide walks through trusting the localhost HTTPS certificate, installing WinGet Local Redirector, and registering it as a WinGet REST source.

## 1. Trust the Localhost HTTPS Certificate

WinGet requires HTTPS (`https://`) for REST sources. You can install and trust the localhost HTTPS certificate in either of two ways:

- **From the System Tray (no .NET SDK required)**: Launch WinGet Local Redirector. If no trusted localhost HTTPS certificate is installed yet, the app starts in the system tray with the HTTPS server paused—right-click the tray icon and choose **Install & Trust HTTPS Certificate**. Once you confirm the Windows trust dialog, the HTTPS listener starts automatically.
- **From a Terminal (with the .NET SDK)**:
  ```powershell
  dotnet dev-certs https --trust
  ```
- **Using a custom or enterprise PKI certificate**: Configure `Redirector:HttpsCertificate` (Windows certificate store thumbprint/subject in `CurrentUser` or `LocalMachine`, PFX file, or PEM cert+key) or `Kestrel:Certificates:Default` in `appsettings.json` — see the [Configuration Reference](../reference/configuration.md#custom-https-certificates-redirectorhttpscertificate-or-kestrelcertificatesdefault).

<figure class="app-screenshot">
  <a href="../../store/screenshots/04-https-cert-and-cli.png">
    <img src="../../store/screenshots/04-https-cert-and-cli.png" alt="Trust a localhost HTTPS certificate from the system tray and inspect source diagnostics with wlr.exe." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Trust a localhost HTTPS certificate from the system tray and inspect source diagnostics with wlr.exe.</figcaption>
</figure>

## 2. Install WinGet Local Redirector

Choose one of the following installation methods:

### Microsoft Store (Recommended)

<script type="module" src="https://get.microsoft.com/badge/ms-store-badge.bundled.js"></script>
<ms-store-badge productid="9PPSMF6G2GCF" window-mode="direct" theme="auto" size="large"></ms-store-badge>

Install [WinGet Local Redirector](https://apps.microsoft.com/detail/9PPSMF6G2GCF) directly from the Microsoft Store or with WinGet:

```powershell
winget install --id 9PPSMF6G2GCF --source msstore
```

Installing from the Microsoft Store provides:
- Microsoft-signed MSIX installs with automatic background updates (no self-signed certificate trust required).
- The **`wlr.exe`** App Execution Alias on `PATH` (mapped to `WingetRedirector.Server.exe`).
- An opt-in **Startup Apps** entry (`WingetRedirector.Tray.exe`, disabled by default; toggle via the tray menu **Start with Windows**, `wlr startup enable|disable|status`, DSC `Shmuelie.WinGetLocalRedirector/Startup`, or **Windows Settings → Apps → Startup**).
- Automatic DSC v3 resource discovery via `Microsoft.Windows.Appx/Discover`.

### WinGet (Community Repository)

```powershell
winget install Shmuelie.WinGetLocalRedirector
```

Installs the Native AOT portable archive and exposes **`wlr`** (`WingetRedirector.Server.exe`) and **`wlr-tray`** (`WingetRedirector.Tray.exe`) on `PATH`.

### Standalone ZIP (GitHub Releases)

1. Download `winget-local-redirector-vX.Y.Z-win-x64.zip` (or `win-arm64`) from [GitHub Releases](https://github.com/shmuelie/winget-local-redirector/releases) and verify its hash against `SHA256SUMS.txt`.
2. Extract to a folder such as `%LOCALAPPDATA%\Programs\winget-local-redirector`.
3. Launch:
   - **`WingetRedirector.Tray.exe`** from Explorer, Start Menu, or `shell:startup` to start the system-tray host without flashing a console window.
   - **`WingetRedirector.Server.exe`** from PowerShell, `cmd.exe`, or scripts for native blocking CLI output (`--version`, `--help`, `--console`, `source ...`, `dsc ...`, or default detached tray startup).

### MSIX / `.msixbundle`

Build and sign locally with:

```powershell
.\packaging\New-MsixPackage.ps1 -Architecture both -Bundle -Sign
```

Installing the MSIX package provides:
- The **`wlr.exe`** App Execution Alias on `PATH` (mapped to `WingetRedirector.Server.exe`).
- An opt-in **Startup Apps** entry (`WingetRedirector.Tray.exe`, disabled by default; toggle via the tray menu **Start with Windows**, `wlr startup enable|disable|status`, DSC `Shmuelie.WinGetLocalRedirector/Startup`, or **Windows Settings → Apps → Startup**).
- Automatic DSC v3 resource discovery via `Microsoft.Windows.Appx/Discover`.

### From Source

Requires the .NET 11 SDK (`global.json` pins `11.0.100`):

```powershell
dotnet run --project src\WingetRedirector.Server\WingetRedirector.Server.csproj -- --console
```

## 3. Configure Packages

Edit `%APPDATA%\winget-local-redirector\appsettings.json` (or right-click the tray icon and choose **Open User Config**). Add `"$schema"` for IDE IntelliSense and validation:

```json
{
  "$schema": "https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json",
  "Redirector": {
    "SourceIdentifier": "Local.AdoRedirector",
    "Port": 47443,
    "DefaultOrganization": "https://dev.azure.com/myorg/",
    "DefaultTenantId": "organizations",
    "Packages": []
  }
}
```

Configuration changes hot-reload automatically for a running server (only `Port` changes require restarting).

<figure class="app-screenshot">
  <a href="../../store/screenshots/06-appsettings-schema-intellisense.png">
    <img src="../../store/screenshots/06-appsettings-schema-intellisense.png" alt="Author appsettings.json with Draft 2020-12 JSON Schema IntelliSense for pipelines, feeds, and GitHub releases." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Author appsettings.json with Draft 2020-12 JSON Schema IntelliSense for pipelines, feeds, and GitHub releases.</figcaption>
</figure>

## 4. Register the Source with WinGet

Use any of three equivalent options:

- **Tray Context Menu**: Right-click the tray icon → **Add to WinGet Sources** (prompts for UAC elevation when required and displays a balloon confirmation).
- **Built-in CLI**:
  ```powershell
  wlr source add --elevate
  wlr source status
  ```
- **Manual `winget` command** (or **Copy 'winget source add'** from the tray menu):
  ```powershell
  winget source add -n "Local.AdoRedirector" -a "https://localhost:47443" -t "Microsoft.Rest"
  ```

<figure class="app-screenshot">
  <a href="../../store/screenshots/01-tray-and-source-setup.png">
    <img src="../../store/screenshots/01-tray-and-source-setup.png" alt="Manage the localhost WinGet REST source and source registration from the Windows system tray or wlr CLI." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Manage the localhost WinGet REST source and source registration from the Windows system tray or wlr CLI.</figcaption>
</figure>

## 5. Search & Install

```powershell
winget search --source Local.AdoRedirector
winget show Contoso.MyApp --source Local.AdoRedirector
winget install Contoso.MyApp --source Local.AdoRedirector
```
