# Copilot Instructions

## Overview
`winget-local-redirector` is a localhost .NET 11 ASP.NET Core WinGet REST Source (`1.10.0`) hosted in a Windows system-tray application (with optional `--console` mode). It serves Azure Pipelines build artifacts (`msix`, `appx`, `msi`, `wix`, `burn`, `exe`, `inno`, `nullsoft`, `portable`, and `zip`) using the user's local Entra ID credentials via MSAL WAM broker (`Microsoft.Identity.Client.Broker`).

## Build & Test
- Build solution: `dotnet build WingetLocalRedirector.slnx`
- Run tests: `dotnet test WingetLocalRedirector.slnx` (uses `Microsoft.Testing.Platform` with `xunit.v3`)
- `TreatWarningsAsErrors` is enabled in `Directory.Build.props`.

## Architecture & Conventions
- **`src/WingetRedirector.Core`**:
  - `Ado/`: `BrokerAdoTokenProvider` (multi-org/tenant WAM broker auth), `ExtendedBuildHttpClient` (ADO artifact location `1db06c96-014e-44e1-ac91-90b2d4b3e984` + SAS redirect handling + `Container` zip fallback), `AdoFeedClient` (Azure Artifacts `NuGet`, `Npm`, `PyPi`, `Cargo` feed discovery/streaming + SAS redirect handling), and `FeedArchiveHelper` (`ZipArchive` + `System.Formats.Tar.TarReader`).
  - `Inspection/`: Pluggable `IInstallerMetadataInspector` implementations (`MsixMetadataInspector`, `MsiMetadataInspector` via CsWin32 `msi.dll`, `PeMetadataInspector`, `ZipMetadataInspector`) and `DeterministicZipBuilder` (uses `System.IO.Pipelines.Pipe` + fixed timestamps so inspected hashes match streamed HTTP zip downloads byte-for-byte).
  - `Cache/`: `JsonFileMetadataCache` persists only SHA-256 hashes and inspected metadata; binaries are never persisted long-term.
  - `Catalog/`: `CatalogService`, `FeedCatalogService`, and `WinGetYamlManifestLoader` (`YamlDotNet` + WinGet REST JSON), supporting `Packages`, `PipelineSources`, `FeedPackages`, `FeedSources`, `TrustManifestHashes`, and `ado_only` artifact resolution.
- **`src/WingetRedirector.Server`**:
  - WinGet requires HTTPS (`https://localhost:<port>`) and PascalCase JSON (`PropertyNamingPolicy = null`).
  - Built as `OutputType=Exe` so terminal invocations (`--version`, `--help`, `--console`, detached `--tray` startup) natively block and wire stdio; `Program.cs` hosts Kestrel on loopback (`127.0.0.1` / `[::1]`) with `TrayApplicationContext` by default, or foreground console when `--console` is passed.
- **`src/WingetRedirector.Tray`**:
  - Minimal `OutputType=WinExe` GUI launcher that spawns `WingetRedirector.Server.exe --tray` with `CreateNoWindow = true` so Explorer/Start Menu/Startup launches never flash a console window.
- **`packaging/`**:
  - `Package.appxmanifest.in`, `Generate-MsixAssets.ps1`, `Assets/*.png`, and `New-MsixPackage.ps1` (`makepri` + `makeappx pack` + `makeappx bundle`) producing `win-x64`/`win-arm64` `.msix` packages and `.msixbundle` with `wlr.exe` App Execution Alias and opt-in `windows.startupTask`.
