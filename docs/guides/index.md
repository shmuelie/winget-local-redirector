---
title: Guides
description: Step-by-step guides for installing WinGet Local Redirector and serving packages from Azure Pipelines, Azure Artifacts feeds, GitHub Releases, and DSC v3.
---

# Guides

Step-by-step guides for setting up WinGet Local Redirector and connecting it to your package sources without storing Personal Access Tokens (PATs).

## Setup & Sources

- **[Getting Started](getting-started.md)** — Trust the localhost HTTPS certificate, install via WinGet, ZIP, or MSIX, and register the WinGet REST source.
- **[Azure Pipelines Build Artifacts](azure-pipelines.md)** — Serve build artifacts using local Windows Entra ID WAM broker authentication, `Packages`, `PipelineSources`, and WinGet manifests.
- **[Azure Artifacts Feeds](azure-artifacts-feeds.md)** — Serve Windows binaries from `NuGet`, `Npm`, `PyPi`, and `Cargo` feeds with `@view` filtering and on-the-fly `.tgz` → `.zip` transcoding.
- **[GitHub Releases](github-releases.md)** — Serve public and private GitHub Releases assets using local `gh auth token` or environment variables.

## Automation & Operations

- **[DSC v3 Configuration](dsc.md)** — Manage `%APPDATA%\winget-local-redirector\appsettings.json` declaratively using the 8 native `Shmuelie.WinGetLocalRedirector/*` DSC v3 resources.
- **[Troubleshooting & Security](troubleshooting.md)** — Loopback TLS, token isolation, optional `CallerHeaderSecret` HMAC signing, and diagnostics for common issues.
