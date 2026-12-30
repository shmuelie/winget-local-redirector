---
title: Enterprise MDM & Group Policy
description: Centrally deploy, merge, and lock down WinGet Local Redirector settings using Microsoft Intune custom ADMX, Windows Group Policy, and machine-managed ProgramData JSON files.
---

# Enterprise MDM & Group Policy Deployment

IT administrators can centrally configure and enforce WinGet Local Redirector across Windows devices using **Windows Policy Registry** (via Microsoft Intune **Import custom ADMX**, Policy CSP, or Active Directory GPO) and **machine-managed JSON** (`%ProgramData%`). Both MSIX (`mediumIL`, `packagedClassicApp`) and unpackaged installations honor these policy layers automatically.

## Configuration Precedence (Highest to Lowest)

1. **Machine Policy Registry**: `HKLM\Software\Policies\Shmuelie\WingetLocalRedirector`
2. **User Policy Registry**: `HKCU\Software\Policies\Shmuelie\WingetLocalRedirector`
3. **Machine-managed JSON**: `PolicyConfigPath` (when specified in Policy Registry) or `%ProgramData%\winget-local-redirector\appsettings.json` (hot-reloads on edit)
4. **CLI arguments & environment variables** *(honored when permitted by `AllowUserConfig` / `AllowUserSources`)*
5. **User configuration**: `%APPDATA%\winget-local-redirector\appsettings.json` *(honored when permitted by `AllowUserConfig` / `AllowUserSources`)*
6. **Bundled `appsettings.json` / code defaults**

## Collection Merging & Lockdown Controls

By default (`AllowUserConfig = 1`, `AllowUserSources = 1`), policy-defined entries in `Packages`, `PipelineSources`, `FeedPackages`, `FeedSources`, `NuGetPackages`, `NuGetSources`, `GitHubPackages`, and `GitHubSources` **merge deterministically** with user entries, with higher-precedence policy entries winning on matching keys (`PackageIdentifier` or composite source identity).

Two independent MDM lockdown switches control user overrides:

| Registry Value (`REG_DWORD`) | Default | Effect when set to `0` |
|---|---|---|
| `AllowUserConfig` | `1` (enabled) | Ignores user scalar overrides (`Port`, `SourceIdentifier`, `DefaultOrganization`, `RequireBranchFilter`, `HttpsCertificate`, and user-file `Kestrel` certificate settings) from `%APPDATA%`, environment variables, and CLI arguments. |
| `AllowUserSources` | `1` (enabled) | Ignores user-defined packages and sources so only policy-approved catalogs are served. |

Malformed policy JSON, invalid policy DWORD types, or a missing/unreadable `PolicyConfigPath` **fail closed** at startup with actionable diagnostics rather than falling back to unrestricted user configuration. `CallerHeaderSecret` is never logged.

## Microsoft Intune (Import Custom ADMX) & Active Directory GPO

Official Administrative Templates ship in `packaging/admx/` and as `winget-local-redirector-vX.Y.Z-admx.zip` on GitHub Releases:

- `WingetLocalRedirector.admx`
- `en-US\WingetLocalRedirector.adml`

### Importing into Microsoft Intune

1. Open **Microsoft Intune admin center → Devices → Configuration → Import ADMX**.
2. Upload `WingetLocalRedirector.admx` and `en-US\WingetLocalRedirector.adml`.
3. Create a **Templates → Imported Administrative templates** profile, configure policies under **WinGet Local Redirector** (**Governance & Lockdown**, **Server & Cache Settings**, **Catalog Policies (JSON)**), and assign to target device/user groups.

### Deploying Large Catalogs via `%ProgramData%`

For large package catalogs that exceed ADMX text limits, deploy `%ProgramData%\winget-local-redirector\appsettings.json` (or point `PolicyConfigPath` to a read-only IT-managed JSON file) via an Intune Win32 package, remediation script, or Group Policy Preferences.

## Interaction with CLI, Tray, and DSC v3

- **`wlr source add|remove|status`**: Automatically resolves policy-merged `SourceIdentifier`, `Port`, and `CallerHeaderSecret`.
- **System Tray**: Displays `| MDM Policy` (or `| MDM Policy (locked)`) in the status item and disables **Open User Config** when both `AllowUserConfig` and `AllowUserSources` are disabled.
- **DSC v3 (`Shmuelie.WinGetLocalRedirector/*`)**: DSC resources continue reading and writing the user/explicit `appsettings.json` file (never writing to `HKLM` or `%ProgramData%`). At runtime, MDM policy layers still take precedence over `%APPDATA%\winget-local-redirector\appsettings.json`.
