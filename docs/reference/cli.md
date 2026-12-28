---
title: CLI Reference
description: Command-line options for wlr / WingetRedirector.Server.exe and WingetRedirector.Tray.exe, including server flags, source management, and dsc commands.
---

# CLI Reference

WinGet Local Redirector ships two Native AOT executables:

- **`WingetRedirector.Server.exe`** (aliased as **`wlr.exe`** in MSIX installs): Console-subsystem (`Exe`) binary that natively blocks and wires stdio in PowerShell, `cmd.exe`, and CI scripts.
- **`WingetRedirector.Tray.exe`**: Minimal GUI-subsystem (`WinExe`) launcher that spawns `WingetRedirector.Server.exe --tray` with `CreateNoWindow = true` for Explorer, Start Menu, and Startup Apps launches with zero console window flash.

## Server Options

```text
wlr [options]
```

| Option | Description |
|---|---|
| *(default)* | Start in the Windows system tray; when launched from a terminal, detaches into a background `--tray` worker after Kestrel is listening. |
| `--console`, `--headless` | Run in the foreground console with live logging. |
| `--no-detach`, `--foreground` | Keep the system-tray process attached to the current terminal session. |
| `--urls <URLS>` | Override loopback HTTPS listen URL(s) (must be `https://localhost`, `https://127.0.0.1`, or `https://[::1]`). |
| `--version` | Print application version and exit. |
| `--schema` | Print the Draft 2020-12 JSON Schema for `appsettings.json` and exit. |
| `--help`, `-h`, `-?` | Print usage information and exit. |

## WinGet Source Management (`source`)

```text
wlr source <add|remove|status> [options]
```

| Subcommand | Description |
|---|---|
| `add` | Register the configured redirector URL as a `Microsoft.Rest` WinGet source (idempotent if already registered with the same URL). |
| `remove` | Unregister the configured WinGet source (idempotent if already absent). |
| `status` | Check whether the configured WinGet source is registered and matches the expected URL (returns exit code `0` when registered and matching, `1` otherwise). |

| Option | Description |
|---|---|
| `-n`, `--name <NAME>` | Override WinGet source name (default: `Redirector:SourceIdentifier`). |
| `-a`, `--url <URL>` | Override source HTTPS URL (default: `https://localhost:<Port>`). |
| `-c`, `--config <PATH>` | Override `appsettings.json` path. |
| `--explicit` | Register source with WinGet `--explicit` (`add` only). |
| `--trust-level <LEVEL>` | Set WinGet trust level (`none` or `trusted`, `add` only). |
| `--force` | Remove and re-add an existing source with the same name (`add` only). |
| `--elevate` | Prompt for UAC elevation when not running as administrator (`add` / `remove`). |
| `--json` | Emit status as JSON (`status` only). |

## Windows Auto-Start Management (`startup`)

Manage the MSIX `StartupTask` (`WingetLocalRedirectorTray`, opt-in by default) for MSIX-packaged installations:

```text
wlr startup <status|enable|disable> [options]
```

| Subcommand | Description |
|---|---|
| `status` | Print the current `StartupTaskState` (`Enabled`, `Disabled`, `DisabledByUser`, `DisabledByPolicy`, `EnabledByPolicy`, or `Unpackaged`). |
| `enable` | Request enabling auto-start with Windows. Returns exit code `1` with actionable guidance if `DisabledByUser`, `DisabledByPolicy`, or `Unpackaged`. |
| `disable` | Disable auto-start with Windows. Returns exit code `1` with guidance if `EnabledByPolicy` or `Unpackaged`. |

| Option | Description |
|---|---|
| `--json` | Emit structured status JSON (`TaskId`, `State`, `Enabled`, `Available`, `Message`). |

## DSC v3 Command-Based Resources (`dsc`)

```text
wlr dsc <resource> <operation> [--config <path>] [--input <json>]
```

- **Resources**: `config`, `settings`, `package`, `pipeline-source`, `feed-package`, `feed-source`, `nuget-package`, `nuget-source`, `github-package`, `github-source`, `startup`
- **Operations**: `get`, `test`, `set`, `delete`, `export`, `schema`

### DSC Exit Codes

| Exit Code | Meaning |
|---|---|
| `0` | Success |
| `1` | Unexpected error |
| `2` | Invalid CLI arguments or malformed JSON input |
| `3` | Configuration validation failed (`RedirectorOptionsValidator`) |
| `4` | Configuration file I/O error |
