---
_layout: landing
title: WinGet Local Redirector
description: Localhost Native AOT WinGet REST Source (1.28.0) for Azure Pipelines build artifacts, Azure Artifacts feeds, and GitHub Releases using local Windows credentials.
---

# WinGet Local Redirector

A lightweight, Native AOT localhost .NET 11 ASP.NET Core **WinGet REST Source (`1.28.0`)** hosted in a Windows system-tray application. Install and update internal or private packages directly with `winget` using your existing local Windows credentials — **no Personal Access Tokens (PATs) stored in configuration**.

<script type="module" src="https://get.microsoft.com/badge/ms-store-badge.bundled.js"></script>
<ms-store-badge productid="9PPSMF6G2GCF" window-mode="direct" theme="auto" size="large"></ms-store-badge>

<figure class="app-screenshot">
  <a href="../store/screenshots/01-tray-and-source-setup.png">
    <img src="../store/screenshots/01-tray-and-source-setup.png" alt="Manage the localhost WinGet REST source and source registration from the Windows system tray or wlr CLI." width="1920" height="1080" />
  </a>
  <figcaption>Manage the localhost WinGet REST source and source registration from the Windows system tray or wlr CLI.</figcaption>
</figure>

## Why WinGet Local Redirector?

- **Azure Pipelines Build Artifacts**: Serve `msix`, `appx`, `msixbundle`, `msi`, `wix`, `burn`, `exe`, `inno`, `nullsoft`, `portable`, and `zip` installers (including on-the-fly deterministic `.zip` synthesis from loose artifact folders) authenticated via MSAL Windows Account Manager (WAM) Entra ID broker.
- **Azure Artifacts Feeds**: Serve Windows binaries directly from `NuGet` (`.nupkg`), `Npm` (`.tgz`), `PyPi` (`.whl`/`.tar.gz`), and `Cargo` (`.crate`) feeds, with `@view` filtering, `.nuspec`/`package.json` metadata extraction, and transparent `.tgz` → `.zip` transcoding.
- **GitHub Releases**: Serve public and private GitHub Releases assets using local `gh auth token` or environment variables, with release-attached WinGet YAML/JSON manifest discovery or direct asset inspection.
- **Metadata-only cache + direct streaming**: Computes and caches only SHA-256 hashes and installer metadata (`PackageFamilyName`, `SignatureSha256`, `ProductCode`, `UpgradeCode`, `AppsAndFeaturesEntries`); installer binaries stream directly through loopback without long-term disk persistence.
- **Declarative Configuration (DSC v3)**: Ships 8 native DSC v3 command-based resources (`Shmuelie.WinGetLocalRedirector/*`) and a full Draft 2020-12 JSON Schema for `appsettings.json`.

## In Action

<div class="screenshot-grid">
  <figure class="app-screenshot">
    <a href="../store/screenshots/02-winget-install-pipelines.png">
      <img src="../store/screenshots/02-winget-install-pipelines.png" alt="Search and install private Azure Pipelines build artifacts directly with standard winget commands." width="1920" height="1080" loading="lazy" />
    </a>
    <figcaption>Search and install private Azure Pipelines build artifacts directly with standard winget commands.</figcaption>
  </figure>
  <figure class="app-screenshot">
    <a href="../store/screenshots/03-feeds-and-github-releases.png">
      <img src="../store/screenshots/03-feeds-and-github-releases.png" alt="Install Windows tools from Azure Artifacts NuGet, npm, PyPI, and Cargo feeds alongside private GitHub Releases." width="1920" height="1080" loading="lazy" />
    </a>
    <figcaption>Install Windows tools from Azure Artifacts NuGet, npm, PyPI, and Cargo feeds alongside private GitHub Releases.</figcaption>
  </figure>
  <figure class="app-screenshot">
    <a href="../store/screenshots/05-dsc-v3-configuration.png">
      <img src="../store/screenshots/05-dsc-v3-configuration.png" alt="Configure settings, pipelines, feeds, and GitHub sources declaratively using built-in Microsoft DSC v3 resources." width="1920" height="1080" loading="lazy" />
    </a>
    <figcaption>Configure settings, pipelines, feeds, and GitHub sources declaratively using built-in Microsoft DSC v3 resources.</figcaption>
  </figure>
  <figure class="app-screenshot">
    <a href="../store/screenshots/06-appsettings-schema-intellisense.png">
      <img src="../store/screenshots/06-appsettings-schema-intellisense.png" alt="Author appsettings.json with Draft 2020-12 JSON Schema IntelliSense for pipelines, feeds, and GitHub releases." width="1920" height="1080" loading="lazy" />
    </a>
    <figcaption>Author appsettings.json with Draft 2020-12 JSON Schema IntelliSense for pipelines, feeds, and GitHub releases.</figcaption>
  </figure>
</div>

## Quick Links

- [Getting Started](guides/getting-started.md) — Trust HTTPS dev cert, install ZIP or MSIX, and register the WinGet source in one step.
- [Azure Pipelines Guide](guides/azure-pipelines.md) — Configure `Packages`, `PipelineSources`, and WinGet YAML/JSON manifests.
- [Azure Artifacts Feeds Guide](guides/azure-artifacts-feeds.md) — Serve tools from NuGet, npm, PyPI, and Cargo feeds.
- [GitHub Releases Guide](guides/github-releases.md) — Serve private or prerelease GitHub Release assets.
- [DSC v3 Configuration Guide](guides/dsc.md) — Manage `appsettings.json` declaratively with `dsc` or `winget configure`.
- [Configuration Reference](reference/configuration.md) — Complete `appsettings.json` options and [JSON Schema](../schemas/appsettings.schema.json).
- [CLI Reference](reference/cli.md) — `wlr` / `WingetRedirector.Server.exe` flags, `source`, and `dsc` commands.
