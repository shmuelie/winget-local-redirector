# Microsoft Store Screenshots

Screenshots for the Local Redirector for WinGet [Microsoft Store listing](https://apps.microsoft.com/detail/9PPSMF6G2GCF).

All 6 images are **1920x1080 PNG** (16:9), captured live on Windows 11 showing authentic Windows Terminal and Windows 11 system-tray UI with no marketing headers or overlay badges.

| File | Shows |
|------|-------|
| `01-tray-and-source-setup.png` | Live Windows 11 system-tray context menu (`Running`, `https://localhost:47443`) alongside `wlr --version`, `wlr source status`, and `winget source list` |
| `02-winget-install-pipelines.png` | Live `winget search` and `winget install` through the loopback REST source beside live Kestrel HTTPS server logs |
| `03-feeds-and-github-releases.png` | Side-by-side live `winget show` metadata served from GitHub Releases packages and auto-discovered sources on `Local.AdoRedirector` |
| `04-https-cert-and-cli.png` | Live `wlr --help` alongside `wlr source status --json` and the trusted `CN=localhost` certificate in `Cert:\LocalMachine\Root` |
| `05-dsc-v3-configuration.png` | Declarative `redirector.dsc.yaml` beside live `wlr dsc settings get`, `wlr dsc settings test` (`_inDesiredState: true`), and `wlr dsc github-package export` |
| `06-appsettings-schema-intellisense.png` | Live `appsettings.json` configuration alongside `wlr --schema` Draft 2020-12 JSON Schema output |

Regenerate synthetic fallback screenshots with `pwsh .\scripts\New-StoreScreenshots.ps1`, or recapture live screenshots on a clean Windows 11 VM.
