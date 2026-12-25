# Copilot Instructions

## Overview
`winget-local-redirector` is a localhost .NET 11 ASP.NET Core WinGet REST Source (`1.28.0`) hosted in a Windows system-tray application (with optional `--console` mode). It serves Azure Pipelines build artifacts (`msix`, `appx`, `msi`, `wix`, `burn`, `exe`, `inno`, `nullsoft`, `portable`, `zip`, and `font`) using the user's local Entra ID credentials via MSAL WAM broker (`Microsoft.Identity.Client.Broker`).

## Build & Test
- Build solution: `dotnet build WingetLocalRedirector.slnx`
- Run tests: `dotnet test WingetLocalRedirector.slnx` (uses `Microsoft.Testing.Platform` with `xunit.v3`)
- `TreatWarningsAsErrors` is enabled in `Directory.Build.props`.

## Architecture & Conventions
- **`src/WingetRedirector.Core`**:
  - `IsAotCompatible` + `EnableConfigurationBindingGenerator` + `CsWin32` (`NativeMethods.txt`) + `Vecc.YamlDotNet.Analyzers.StaticGenerator`.
  - `Ado/`: `BrokerAdoTokenProvider` (multi-org/tenant WAM broker auth), `AdoArtifactClient` (direct `HttpClient` REST client for `_apis/build/...` with `AdoJsonContext`, SAS redirect `Authorization` stripping, and `Container` zip fallback), `AdoFeedClient` (Azure Artifacts `NuGet`, `Npm`, `PyPi`, `Cargo` feed discovery/streaming + SAS redirect handling), and `FeedArchiveHelper` (`ZipArchive` + `System.Formats.Tar.TarReader`).
  - `GitHub/`: `GitHubTokenProvider` (env var + `gh auth token` + anonymous fallback), `GitHubReleasesClient` (direct REST client with `GitHubJsonContext`, `401` refresh, and cross-host redirect `Authorization` stripping).
  - `Inspection/`: Pluggable `IInstallerMetadataInspector` implementations (`MsixMetadataInspector`, `MsiMetadataInspector` via CsWin32 `msi.dll`, `PeMetadataInspector`, `ZipMetadataInspector`) and `DeterministicZipBuilder` (uses `System.IO.Pipelines.Pipe` + fixed timestamps so inspected hashes match streamed HTTP zip downloads byte-for-byte).
  - `Cache/`: `JsonFileMetadataCache` persists only SHA-256 hashes and inspected metadata via `CacheJsonContext`; binaries are never persisted long-term.
  - `Catalog/`: `CatalogService`, `FeedCatalogService`, `GitHubCatalogService`, and `WinGetYamlManifestLoader` (`YamlDotNet` `WinGetYamlStaticContext` + `WinGetJsonContext`), supporting `Packages`, `PipelineSources`, `FeedPackages`, `FeedSources`, `GitHubPackages`, `GitHubSources`, `TrustManifestHashes`, and `ado_only` artifact resolution.
  - `Dsc/`: Native DSC v3 resource implementation powered by `Shmuelie.Dsc.Hosting` and `Shmuelie.Dsc.SchemaGen` (`DscCommandRunner`, `ConfigFileStore`, compile-time `[DscResourceSchema]` models in `DscModels.cs`, and 8 `Shmuelie.WinGetLocalRedirector/*` handlers supporting CLI, `--what-if`, persistent JSON-RPC 2.0 via `dsc rpc`, and `dsc manifest` generation) with source-generated `DscJsonContext`.
  - `Configuration/AppSettingsSchemaGenerator.cs` & `schemas/appsettings.schema.json`: Draft 2020-12 JSON Schema for `appsettings.json` (exposed via `--schema` and drift-tested in `AppSettingsSchemaTests`).
  - `Win32TrayHost.cs`: Pure Win32 system-tray icon, popup menu, clipboard, icon loader, and message dialogs (no WinForms dependency).
- **`src/WingetRedirector.Server`**:
  - WinGet requires HTTPS (`https://localhost:<port>`) and PascalCase JSON (`PropertyNamingPolicy = null`).
  - Built as `OutputType=Exe` with `PublishAot=true`, `EnableRequestDelegateGenerator`, and `WebApplication.CreateSlimBuilder` + `UseKestrelHttpsConfiguration()`, so terminal invocations (`--version`, `--help`, `--console`, `dsc ...`, detached `--tray` startup) natively block and wire stdio; `Program.cs` hosts Kestrel on loopback (`127.0.0.1` / `[::1]`) with `TrayApplicationContext` by default, or foreground console when `--console` is passed.
- **`src/WingetRedirector.Tray`**:
  - Minimal `OutputType=WinExe` Native AOT GUI launcher (`PublishAot=true`, `InvariantGlobalization=true`) that spawns `WingetRedirector.Server.exe --tray` with `CreateNoWindow = true` so Explorer/Start Menu/Startup launches never flash a console window.
- **`packaging/`, `store/` & `scripts/`**:
  - `packaging/Package.appxmanifest.in` (Partner Center identity `56889Shmuelie.LocalRedirectorforWinGet`, publisher `CN=B6D01DFD-4799-4299-9BB8-DC2EB384E18C`, `Shmuelie`, `Local Redirector for WinGet`, `uap17:UpdateWhileInUse=defer`, `uap10:TrustLevel=mediumIL`, `uap10:RuntimeBehavior=packagedClassicApp`), `packaging/Assets/*.png` (base `scale-100` + `scale-{125,150,200,400}` + `targetsize-{16,24,32,48,256}`), `Stage-DscManifests.ps1` (generates `*.dsc.resource.json` manifests via `dsc manifest export`), `New-MsixPackage.ps1` (`makepri` + `makeappx pack` + `makeappx bundle` + `.appxsym` + `.msixupload`), and `Verify-Msix.ps1` (identity, payload, PDB parity, and leaked-path verification).
  - Canonical Microsoft Store listing (`store/listing.schema.json`, `store/listing.json`, `store/privacy-policy.txt`, `store/release-notes/v*.txt`, `store/assets/*.png`, `store/screenshots/*.png`, `store/trailers/*`, and `store/**/README.md`) plus pure-ASCII PS 7 / PS 5.1 scripts under `scripts/` (`New-StoreAssets.ps1 -Scope All|Store|Msix`, `New-StoreScreenshots.ps1`, `New-StoreTrailers.ps1`, `New-StoreReleaseNotes.ps1`, `Test-StoreListing.ps1`, `Build-StoreSubmissionBundle.ps1`) and zero-dep Partner Center Submission API client `scripts/Ci/Submit-MicrosoftStore.mjs` (+ `Submit-MicrosoftStore.test.mjs`).
- **`docs/`**:
  - DocFX (`modern` template + `docs/template/` overlay, pinned in `.config/dotnet-tools.json`) documentation site (`docs/docfx.json`, `docs/guides/*`, `docs/reference/*`, `docs/robots.txt`, plus root `CHANGELOG.md`, `PRIVACY.md`, and `schemas/appsettings.schema.json`), built and deployed to GitHub Pages via `.github/workflows/pages.yml`.
