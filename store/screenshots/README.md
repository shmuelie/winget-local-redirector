# Microsoft Store Screenshots

Screenshots for the Local Redirector for WinGet [Microsoft Store listing](https://apps.microsoft.com/detail/9PPSMF6G2GCF).

All 6 images are **1920x1080 PNG** (16:9), showing clean, authentic Windows Terminal, Windows 11 system-tray, and VS Code UI with no marketing headers or overlay badges, and key visuals framed in the upper two-thirds.

| File | Shows |
|------|-------|
| `01-tray-and-source-setup.png` | Windows 11 system-tray menu alongside `wlr --version`, `wlr source add --elevate`, `wlr source status`, and `winget source list` |
| `02-winget-install-pipelines.png` | `winget search` and `winget install` for an Azure Pipelines MSIX artifact beside live loopback server logs |
| `03-feeds-and-github-releases.png` | `winget show` / `winget install` for Azure Artifacts feeds and private GitHub Releases |
| `04-https-cert-and-cli.png` | `wlr --help` and `wlr source status --json` alongside the Windows 11 HTTPS certificate trust notification |
| `05-dsc-v3-configuration.png` | Declarative `redirector.dsc.yaml` beside `dsc resource list`, `dsc config set --what-if`, `dsc config set`, and `dsc config test` |
| `06-appsettings-schema-intellisense.png` | Editing `%APPDATA%\winget-local-redirector\appsettings.json` in VS Code with Draft 2020-12 JSON Schema IntelliSense |

Regenerate with `pwsh .\scripts\New-StoreScreenshots.ps1`.
