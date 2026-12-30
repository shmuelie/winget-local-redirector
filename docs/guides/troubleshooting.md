---
title: Troubleshooting & Security
description: Security architecture, loopback TLS setup, token isolation, CallerHeaderSecret HMAC signing, and troubleshooting for WinGet Local Redirector.
---

# Troubleshooting & Security

## Security Architecture

- **Loopback-only binding**: Kestrel enforces loopback HTTPS (`127.0.0.1` / `[::1]` / `localhost`) and rejects non-loopback or plain HTTP URLs at startup.
- **No PATs in configuration**: Azure DevOps authentication uses local Windows Entra ID WAM broker tokens; GitHub authentication uses `gh auth token` or environment variables.
- **Cross-host token isolation**: `Authorization: Bearer` headers are stripped before following redirects to Azure Storage SAS URLs or `objects.githubusercontent.com`.
- **Optional caller authorization (`CallerHeaderSecret`)**: When set in `appsettings.json`, `/manifestSearch` and `/packageManifests/{id}` require the matching `Windows-Package-Manager` HTTP header (`winget source add ... --header "<secret>"`), and installer download URLs are signed with short-lived, domain-separated HMAC-SHA256 query tokens (`sig` + `exp`).
- **No long-term binary caching**: Only SHA-256 hashes and extracted package metadata are persisted in `%LOCALAPPDATA%\winget-local-redirector\metadata-cache.json`.

## Common Issues

### WinGet fails with TLS / certificate error (or tray shows "HTTPS certificate required")

WinGet rejects untrusted localhost HTTPS certificates. Either:

- Right-click the system-tray icon and select **Install & Trust Certificate** (works with or without the .NET SDK installed, and starts the HTTPS server automatically), or
- Run `dotnet dev-certs https --trust` in a terminal, or
- Configure an enterprise/custom localhost certificate via `Redirector:HttpsCertificate` or `Kestrel:Certificates:Default` (see [Configuration Reference](../reference/configuration.md#custom-https-certificates-redirectorhttpscertificate-or-kestrelcertificatesdefault)). If a custom certificate fails validation (missing file, expired, missing private key, missing `localhost`/`127.0.0.1` SAN, or untrusted CA), the tray stays in degraded mode with **Retry Start Server** and logs the exact reason in `redirector.log`.

Verify the server is reachable over HTTPS:

```powershell
Invoke-RestMethod https://localhost:47443/information
```

### Server fails to start with `SocketException (10013)` or port blocked by Windows

Windows services such as Hyper-V, WSL2, Docker Desktop, and Windows Sandbox (`hns` / `winnat`) reserve random excluded TCP port blocks inside the Windows dynamic port range (`49152`–`65535`). If your configured `Redirector:Port` (for example the legacy `50443` port) falls inside an excluded range, Kestrel fails to bind with `SocketException (10013 / WSAEACCES)` and the system tray stays running in degraded mode.

1. Inspect currently excluded TCP port ranges:
   ```powershell
   netsh interface ipv4 show excludedportrange protocol=tcp
   ```
2. Right-click the tray icon and select **Open User Config** to choose an unblocked port below `49152` (default is `47443`):
   ```json
   {
     "Redirector": {
       "Port": 47443
     }
   }
   ```
3. Save `appsettings.json`, then right-click the tray icon and select **Retry Start Server**.
4. If you changed ports from an earlier registration, update your WinGet source with **Remove from WinGet Sources** followed by **Add to WinGet Sources** (or `wlr source remove --elevate && wlr source add --elevate`).

### Azure DevOps authentication expired or wrong tenant

Right-click the system-tray icon and select **Sign In / Refresh ADO Credentials** to trigger an interactive WAM sign-in across all configured tenants and invalidate stale discovery caches.

### WinGet reports `source add` requires administrator privileges

Registering or removing a WinGet source requires elevation:
- From the tray icon: click **Add to WinGet Sources** (automatically prompts for UAC).
- From a terminal: run `sudo wlr source add` or `wlr source add --elevate`.

### Where are logs and config files stored?

| Artifact | Default Path |
|---|---|
| User configuration | `%APPDATA%\winget-local-redirector\appsettings.json` |
| Application logs | `%LOCALAPPDATA%\winget-local-redirector\logs\redirector.log` |
| Metadata/SHA-256 cache | `%LOCALAPPDATA%\winget-local-redirector\metadata-cache.json` |

Under an MSIX install, Desktop Bridge transparently redirects `%APPDATA%` / `%LOCALAPPDATA%` writes to the package's virtualized storage while preserving reads from existing unpackaged files.

### Force refreshing builds or hashes

Use the tray menu items:
- **Refresh Build List** — clears timed discovery caches (builds, feed versions, GitHub releases) without wiping inspected SHA-256 metadata.
- **Clear Metadata Cache** — clears both discovery caches and persisted `metadata-cache.json` SHA-256/metadata entries.
