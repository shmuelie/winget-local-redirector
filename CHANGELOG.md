# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.8.0] - 2027-01-01

### Added
- **Start with Windows auto-start (`#36`)**: Toggle automatic startup from the tray menu, `wlr startup` CLI, or Microsoft DSC v3.
  Added `IStartupTaskService` / `WindowsStartupTaskService` using Windows `StartupTask` (`WingetLocalRedirectorTray`), `wlr startup <status|enable|disable> [--json]`, and the `Shmuelie.WinGetLocalRedirector/Startup` DSC v3 resource.
- **NuGet v3 feeds and .NET tools (`#37`)**: Serve Windows CLI tools from NuGet v3 and Azure Artifacts feeds with automatic .NET runtime dependencies.
  Added `DotnetToolInspector`, `DotnetToolPackageResolver`, `DotnetAppHostBuilder` (embedding GZip-compressed `Microsoft.NETCore.App.Host` templates), `DotNetRuntimeCatalogService`, `NuGetV3Client`, `NuGetCatalogService`, `NuGetPackages`/`NuGetSources` configuration, and `Shmuelie.WinGetLocalRedirector/{NuGetPackage,NuGetSource}` DSC v3 resources.
- **Enterprise MDM and Group Policy (`#38`)**: Centrally configure and lock down settings and sources via Policy Registry, ProgramData JSON, and ADMX/ADML templates.
  Added `PolicyConfigurationResolver` and `PolicyEnforcementPostConfigureOptions` with 6-layer precedence (HKLM Policy, HKCU Policy, Machine JSON, CLI/env, User JSON, defaults), `AllowUserConfig`/`AllowUserSources` lockdown flags, tray MDM status display, and `packaging/admx/` templates bundled as `*-admx.zip`.
- **Custom HTTPS certificates (`#61`)**: Use a custom localhost certificate from the Windows certificate store, a PFX file, or PEM files.
  Added `Redirector:HttpsCertificate` (`HttpsCertificateConfig`) with thumbprint/subject lookup, PFX `PasswordEnvironmentVariable`, PEM re-import for Windows SChannel, `Kestrel:Certificates` support, MDM/ADMX `HttpsCertificateJson`, and DSC v3 exposure.

### Changed
- **Compact, theme-aware tray menu (`#52`, `#56`)**: Modernized the tray menu with stacked status headers, concise labels, keyboard navigation, and Light/Dark/High Contrast themes.
  Migrated the notification area context menu to WinUI 3 XAML Islands (`WinUiTrayContextMenuHost`, `DesktopWindowXamlSource`, `MenuFlyout`, and Segoe Fluent Icons) with automatic fallback to the native Win32 popup menu.
- **Default port 47443 and startup diagnostics (`#50`)**: Moved the default port to `47443` to avoid Windows excluded port ranges and added a `Retry Start Server` tray action.
  Updated `RedirectorOptions.DefaultPort` to `47443`, added `ServerStartupDiagnostics` for port-conflict and excluded-range guidance, and prevented Kestrel bind failures from exiting the tray host.
- **Display name and live Windows 11 screenshots (`#54`, `#58`, `#59`, `#64`)**: Restored the display name to `WinGet Local Redirector` and refreshed Store screenshots, overview trailer, and docs with live Windows 11 captures.
- **CI artifact retention and PR cache cleanup (`#57`)** <!-- internal -->: Lowered release artifact retention to 1 day in `.github/workflows/release.yml` and added `.github/workflows/cleanup-pr-caches.yml`.

### Fixed
- **Startup crashes and MSIX log path (`#60`, `#63`)**: Fixed startup crashes when no HTTPS certificate is installed or when initializing the tray menu, and fixed MSIX log folder resolution.
  Skipped Kestrel HTTPS listener setup in `BuildWebApplicationInternal` when certificate resolution returns null, removed premature `UISettings`/`AccessibilitySettings` subscriptions in `WinUiTrayContextMenuHost`, merged WinUI PRI resources into `resources.pri`, and resolved MSIX AppData VFS log paths via `GetCurrentPackageFamilyName`.

## [0.7.1] - 2026-12-26

### Changed
- **Deferred in-use Microsoft Store updates (`#28`, `#29`)**: Microsoft Store updates now defer while the app is running so background updates do not interrupt active local WinGet operations.
  Hardened `packaging/Package.appxmanifest.in` with `uap17:UpdateWhileInUse=defer`, `uap10:TrustLevel=mediumIL`, and `uap10:RuntimeBehavior=packagedClassicApp`, and verified them in `packaging/Verify-Msix.ps1`.
- **Refreshed Windows app icons (`#28`, `#29`)**: Regenerated taskbar, Start menu, and system-tray icons across Windows DPI scales for sharper rendering.
  Consolidated icon and Store artwork generation into `scripts/New-StoreAssets.ps1` and regenerated MRT scale variants alongside `src/WingetRedirector.Server/Assets/app.ico`.
- **Updated Microsoft Store listing, screenshots, and overview trailer (`#28`, `#29`, `#30`, `#31`)**: Refreshed Store copy, artwork, 6 desktop screenshots, and the captioned overview trailer for clearer user-facing guidance.
- **Microsoft Store listing automation and validation (`#28`, `#29`, `#30`, `#31`)** <!-- internal -->:
  - Migrated `store/listing.schema.json` and `store/listing.json` to the canonical Partner Center Draft 2020-12 schema and moved Store scripts (`New-StoreAssets.ps1`, `New-StoreScreenshots.ps1`, `New-StoreTrailers.ps1`, `New-StoreReleaseNotes.ps1`, `Test-StoreListing.ps1`, `Build-StoreSubmissionBundle.ps1`) under `scripts/`.
  - Added true-delta submission bundling, Partner Center Submission API client (`scripts/Ci/Submit-MicrosoftStore.mjs`), cross-PowerShell UTF-8 parity checks, and hard-error implementation-jargon validation in `scripts/Test-StoreListing.ps1`.

## [0.7.0] - 2026-12-23

### Added
- **Initial Microsoft Store release (`#6`, `#25`)**: Available on the Microsoft Store for Windows x64 and ARM64 (`winget install --id 9PPSMF6G2GCF --source msstore`) with high-DPI support, complete Windows 11 taskbar/tile icons, `wlr.exe` CLI alias, opt-in Startup Apps integration, and automatic DSC v3 discovery.
- **WinGet `1.12.0` manifest & `1.28.0` REST Source support (`#22`)**: Upgrade WinGet manifest parsing/generation and REST source responses to the latest WinGet schemas (`1.12.0` / `1.28.0`), including `font` installer type support.
- **Microsoft Store submission packaging & listing automation (`#6`, `#25`)** <!-- internal -->:
  - Add `PerMonitorV2` DPI awareness (`SetProcessDpiAwarenessContext`) to `WingetRedirector.Tray` and `WingetRedirector.Server` so MSIX packages pass Windows App Certification Kit (`OVERALL_RESULT=PASS` for `x64` and `arm64`).
  - Align `packaging/Package.appxmanifest.in` and `packaging/New-MsixPackage.ps1` with the Partner Center reservation (`56889Shmuelie.LocalRedirectorforWinGet`, `CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C`, publisher display name `Shmuelie`, display name `Local Redirector for WinGet`, Store ID `9PPSMF6G2GCF`) while preserving local dev signing (`-Sign`).
  - Expand `packaging/Assets/` with full `targetsize-{16,24,32,48,256}` standard, `altform-unplated`, and `altform-lightunplated` icons and add headless Microsoft Edge SVG rasterization fallback in `packaging/Generate-MsixAssets.ps1`.
  - Add deterministic builds (`<Deterministic>true</Deterministic>`, `<PathMap>`, and Native AOT `/PDBALTPATH:%_PDB%`), `THIRD-PARTY-NOTICES.txt` (bundled in MSIX and ZIP payloads), `SECURITY.md`, per-arch `.appxsym` Native AOT PDB archives, unsigned Partner Center `.msixupload` assembly, and `packaging/Verify-Msix.ps1` (verifying identity, payload completeness, PDB parity, and zero leaked local paths).
  - Add source-controlled Store listing metadata (`store/listing.schema.json`, `store/listing.json`, `store/privacy-policy.txt`, `store/release-notes/v*.txt`), 7 Partner Center artwork PNGs (`packaging/New-StoreAssets.ps1`), 4 `1920x1080` desktop screenshots (`packaging/New-StoreScreenshots.ps1`), cross-PowerShell (PS 7 + Windows PowerShell 5.1) validation (`packaging/Test-StoreListing.ps1`), and delta submission bundling (`packaging/Build-StoreSubmissionBundle.ps1`).
  - Update `.github/workflows/ci.yml` and `.github/workflows/release.yml` with cross-PowerShell Store validation, `Verify-Msix.ps1`, `.msixupload` and delta `*-store-listing.zip` release assets, explicit artifact retention, and an optional gated `microsoft-store` (`microsoft/microsoft-store-apppublisher@v1.1` / `msstore publish`) job.
  - Add Microsoft Store install badge, link (`9PPSMF6G2GCF`), and `winget install --id 9PPSMF6G2GCF --source msstore` instructions to `README.md` and `docs/guides/getting-started.md`, and align `PRIVACY.md` with the Partner Center package family name and WinGet REST Source `1.28.0`.

### Changed
- **Microsoft DSC v3 enhancements (`#20`)**: Add `--what-if` support, persistent JSON-RPC 2.0 (`dsc rpc`), and `dsc manifest export` across native DSC v3 resources.
  Migrated native DSC v3 resource hosting and schema generation to `Shmuelie.Dsc.Hosting` and `Shmuelie.Dsc.SchemaGen`.
- **Documentation site polish (`#24`)** <!-- internal -->: Align the DocFX GitHub Pages site (`docs/`) with the modern template style guide, social previews, canonical URLs, Web Share controls, and surfaced root `CHANGELOG.md`/`PRIVACY.md`.

### Fixed
- Fix release workflow secrets expression and `workflow_dispatch` tag checkout in `.github/workflows/release.yml` (`#18`). <!-- internal -->

## [0.6.0] - 2026-12-22

### Added
- **Graceful startup without HTTPS dev certificate & tray installation (`#10`)**: Starts in the system tray in a clear degraded (server stopped) state instead of crashing when no trusted localhost HTTPS certificate is installed, adds an **Install & Trust HTTPS Certificate** tray menu action (no extra runtimes required) that starts the HTTPS listener automatically once trusted, updates the tray tooltip live, and prints actionable guidance in `--console`/`--headless` mode.
  Uses `dotnet dev-certs https --trust` when available with a `CertificateRequest` fallback for standalone ZIP and MSIX users without the .NET SDK.
- **Azure Pipelines build filtering (`#11`, `#13`)**: Adds optional `BuildTags` (`tagFilters`), `BuildReasons` (`reasonFilter`), `BuildNumberPattern`/`BuildNumberRegex`, wildcard `Branch` glob matching (preserving `RequireBranchFilter`), `BuildResults` (`Succeeded`, `PartiallySucceeded`, `Failed`, `Canceled`), `RequiredStages` + `AllowStageWarnings` (verified via the ADO build timeline API), and artifact-presence eligibility skipping with bounded over-fetching and discovery cache-key isolation across `Packages`, `PipelineSources`, JSON Schema, and DSC v3 resources.
- **Azure Artifacts feed & GitHub Releases filtering (`#12`)**: Adds `VersionPattern`, `ExcludeVersionPattern`, `VersionFilterRegex`, `PackageNamePattern`, and `ExcludedPackageIdentifiers` for `FeedPackages`/`FeedSources`, plus `ExcludeTagPattern`, `TagRegex`, `ReleaseNamePattern`, `TargetBranch` (`target_commitish`), `ExcludedPackageIdentifiers`, and bounded same-host HTTPS pagination in `GitHubReleasesClient` for `GitHubPackages`/`GitHubSources`, wired through validation, JSON Schema, and DSC v3 resources.
- Product privacy policy (`PRIVACY.md`, published to GitHub Pages at `PRIVACY.html`) covering local credentials, metadata cache, log rotation, retention/deletion, and network disclosures.
- MIT `LICENSE` file at repository root.
- Automated `microsoft/winget-pkgs` update job (`winget`) in `.github/workflows/release.yml` for `Shmuelie.WinGetLocalRedirector` (gated when `WINGET_TOKEN` secret is configured), plus `winget install Shmuelie.WinGetLocalRedirector` documentation. <!-- internal -->

### Security
- Upgrade `YamlDotNet` and `Vecc.YamlDotNet.Analyzers.StaticGenerator` to `18.1.2` to address `GHSA-r5w3-c3gf-w53h` (`CVE-2026-142212`).

## [0.5.0] - 2026-12-14

### Added
- **DocFX GitHub Pages documentation site** (`docs/` + `.github/workflows/docs.yml`) covering Getting Started, Azure Pipelines, Azure Artifacts Feeds, GitHub Releases, DSC v3 resources, CLI reference, REST API endpoints, `appsettings.json` schema, and Troubleshooting/Security.
- **CLI WinGet source management (`source add|remove|status`)**: Built-in `WinGetSourceManager` and `SourceCommandRunner` subcommands reading `SourceIdentifier`, `Port`, and `CallerHeaderSecret` from `appsettings.json` (with `--name`, `--url`, `--config`, `--explicit`, `--trust-level`, `--force`, `--elevate`, and `--json` options, never echoing secrets).
- **Tray menu WinGet source actions**: Added **Add to WinGet Sources** and **Remove from WinGet Sources** directly to `TrayApplicationContext` with UAC elevation support, concurrent-click guarding, balloon notifications, and redacted clipboard balloon previews.
- **JSON Schema for `appsettings.json`** (`schemas/appsettings.schema.json`, generated via `AppSettingsSchemaGenerator` / `--schema`), referenced via `"$schema"` in the default `appsettings.json` template and verified in `AppSettingsSchemaTests` to stay synchronized with `RedirectorOptions` and `RedirectorOptionsValidator`.
- **GitHub Releases source support** (`GitHubPackages` and `GitHubSources`) via `GitHubTokenProvider` (`TokenEnvironmentVariable`, `GITHUB_TOKEN`/`GH_TOKEN`, or `gh auth token` with anonymous fallback for public repos), `GitHubReleasesClient` (with `401` token refresh and cross-host redirect `Authorization` stripping), `GitHubCatalogService` (supporting release-attached WinGet YAML/JSON manifests, `TrustManifestHashes`, explicit asset mappings, and direct installer asset auto-discovery), signed `GET`/`HEAD` `/github-artifacts/{packageIdentifier}/{releaseTag}/{installerKey}` endpoint, and `Shmuelie.WinGetLocalRedirector/{GitHubPackage,GitHubSource}` DSC v3 resources.
- Native **DSC v3 command-based resources** (`Shmuelie.WinGetLocalRedirector/{Config,Settings,Package,PipelineSource,FeedPackage,FeedSource}`) exposed via `wlr dsc <resource> <get|test|set|delete|export|schema>` with optional `ConfigPath` property, `JsonSchemaExporter` Draft 2020-12 schemas, process-safe atomic `appsettings.json` updates preserving unrelated sections, and stamped `*.dsc.resource.json` manifests in both MSIX packages (`wlr.exe`, auto-discovered by `Microsoft.Windows.Appx/Discover`) and standalone ZIP archives.

### Changed
- Upgrade solution target framework (`net11.0-windows10.0.19041.0`), `global.json` SDK (`11.0.100`), Microsoft.AspNetCore/Extensions/Cryptography packages (`11.0.1`), and GitHub Actions workflows (`11.0.x`) to .NET 11. <!-- internal -->
- Enable **Native AOT** (`<PublishAot>true</PublishAot>`) across `WingetRedirector.Server` and `WingetRedirector.Tray` (with `<IsAotCompatible>true</IsAotCompatible>` on `WingetRedirector.Core`) <!-- internal -->:
  - Replace the WinForms tray host (`NotifyIcon`, `ContextMenuStrip`, `Clipboard`, `MessageBox`, `Icon`) with pure Win32 P/Invoke (`CsWin32` + `Shell_NotifyIconW` `[LibraryImport]`) in `Win32TrayHost`.
  - Replace `Microsoft.TeamFoundationServer.Client` / `VssConnection` (`Newtonsoft.Json`) with a direct `HttpClient` + source-generated `System.Text.Json` ADO Builds/Artifacts REST client (`AdoArtifactClient` + `AdoJsonContext`).
  - Switch `System.Text.Json`, `YamlDotNet` (`Vecc.YamlDotNet.Analyzers.StaticGenerator` + `WinGetYamlStaticContext`), configuration binding (`EnableConfigurationBindingGenerator`), and Minimal APIs (`CreateSlimBuilder` + `EnableRequestDelegateGenerator`) to compile-time source generation.
  - Update `packaging/New-MsixPackage.ps1`, `.github/workflows/ci.yml`, and `.github/workflows/release.yml` to publish Native AOT binaries with adjacent native runtime DLLs (`msalruntime*.dll`) and build `win-arm64` natively on `windows-11-arm`.

## [0.4.0] - 2026-12-10

### Added
- MSIX / `.msixbundle` packaging (`packaging/Package.appxmanifest.in`, `packaging/New-MsixPackage.ps1`, `packaging/Generate-MsixAssets.ps1`, and `packaging/Assets/*.png`) for `win-x64` and `win-arm64`.
- `wlr.exe` App Execution Alias pointing to `WingetRedirector.Server.exe` for direct CLI usage from any terminal, and opt-in `windows.startupTask` (`WingetRedirector.Tray.exe`, disabled by default) toggleable in Windows Settings → Startup Apps.
- CI (`ci.yml`) validation for `x64` MSIX packaging and `.msix` / `.msixbundle` publication in `release.yml` (signed when `MSIX_SIGNING_CERT_BASE64` is configured).

### Fixed
- Anchor `WebApplicationOptions.ContentRootPath` to `AppContext.BaseDirectory` and filter Windows/MSIX activation flags (`-Embedding`, `/Startup`, `--startup`, `-ServerName:*`) in `FilterHostArgs` so packaged Start Menu and Startup Task launches resolve `appsettings.json` cleanly regardless of working directory.
- Skip loading `%APPDATA%\winget-local-redirector\appsettings.json` when `Program.BuildWebApplication` receives a custom test configuration callback so integration tests remain isolated from local user configuration.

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

[Unreleased]: https://github.com/shmuelie/winget-local-redirector/compare/v0.8.0...HEAD
[0.8.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.7.1...v0.8.0
[0.7.1]: https://github.com/shmuelie/winget-local-redirector/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.3...v0.2.0
[0.1.3]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.2...v0.1.3
[0.1.2]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/shmuelie/winget-local-redirector/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/shmuelie/winget-local-redirector/releases/tag/v0.1.0
