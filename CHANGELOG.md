# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.3.0] - 2026-12-10

### Added
- Azure Artifacts feed support via `FeedPackages` and `FeedSources` (`Auto`, `NuGet`, `Npm`, `PyPi`, and `Cargo` protocols, supporting both organization-scoped and project-scoped feeds with optional `@view` filtering).
- `AdoFeedClient` with WAM token refresh on `401` and cross-host `302`/`303` SAS redirect handling, short-lived archive leases, and `.nuspec` / `package.json` metadata extraction.
- `FeedArchiveHelper` and `FeedCatalogService` supporting direct `.nupkg`/`.whl` streaming as `zip`, single-entry extraction (`FilePath` / `FilePattern`), `FolderPath` scoped sub-zip synthesis, and on-the-fly `.tgz`/`.tar.gz`/`.crate` to deterministic `.zip` conversion (`System.Formats.Tar`).
- Signed `GET`/`HEAD` `/feed-artifacts/{packageIdentifier}/{version}/{installerKey}` endpoint with domain-separated HMAC query tokens.

## [0.2.0] - 2026-12-10

### Added
- Fluent application icon (`assets/icon.svg`, `assets/icon.png`, and multi-size `src/WingetRedirector.Server/Assets/app.ico`) wired as the Win32 `<ApplicationIcon>` and system-tray `NotifyIcon` / owner form icon.
- `WingetRedirector.Tray` (`OutputType=WinExe`) GUI launcher that starts `WingetRedirector.Server.exe --tray` with `CreateNoWindow = true` so Explorer/Start Menu/Startup launches never flash a console window.

### Changed
- Switch `WingetRedirector.Server` to `OutputType=Exe` (`IMAGE_SUBSYSTEM_WINDOWS_CUI`) so `--version`, `--help`, `--console`, and detached tray launches natively block in PowerShell, `cmd.exe`, and scripts without `AttachConsole` timing races.

## [0.1.3] - 2026-12-09

### Fixed
- Buffer `DeterministicZipBuilder` reads into fixed 64 KiB blocks so compressed `.zip` synthesis produces byte-for-byte identical output and SHA-256 hashes regardless of upstream HTTP read chunk sizes.
- Fix `FolderPath: "/"` normalization in `CatalogService` so root-level artifact folders resolve cleanly without producing a `"//"` prefix.

## [0.1.2] - 2026-12-09

### Fixed
- Attach to or allocate a Windows console in `--version`, `--help`, and `--console` modes so `WinExe` CLI output and startup errors are visible in terminals.
- Automatically detach tray launches started from a terminal into a background `--tray` process after waiting for Kestrel startup (override with `--no-detach`), so launching without `--console` no longer blocks the terminal.
- Fix a UI-thread shutdown deadlock when exiting from the tray icon by clearing the WinForms `SynchronizationContext` and running `WebApplication.StopAsync`/`DisposeAsync` off the UI thread after `Application.Run` completes.

## [0.1.1] - 2026-12-09

### Fixed
- Gate GitHub Actions build provenance attestation on public repositories so private-repo releases complete cleanly.

## [0.1.0] - 2026-12-09

### Added
- Localhost .NET 10 ASP.NET Core WinGet REST Source (`1.10.0`) hosted in a Windows system-tray application (with `--console` / `--headless` and `--version` support).
- Multi-org / multi-tenant Azure DevOps authentication using the user's local Windows Entra ID credentials via MSAL WAM broker (`Microsoft.Identity.Client.Broker`).
- Support for any WinGet-installable artifact type (`msix`, `appx`, `msixbundle`, `msi`, `wix`, `burn`, `exe`, `inno`, `nullsoft`, `portable`, and `zip`) including on-the-fly deterministic `.zip` synthesis for loose artifact folders.
- Support for WinGet YAML (single-file and multi-file) and REST JSON manifests hosted on disk or inside ADO build artifacts, plus `PipelineSources` auto-discovery.
- Persistent SHA-256 and metadata cache (`metadata-cache.json`) with direct ADO artifact streaming and optional HMAC-signed `InstallerUrl` authorization.

[Unreleased]: https://github.com/shmuelie/winget-local-redirector/compare/v0.3.0...HEAD
[0.3.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.3...v0.2.0
[0.1.3]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.2...v0.1.3
[0.1.2]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/shmuelie/winget-local-redirector/releases/tag/v0.1.0
