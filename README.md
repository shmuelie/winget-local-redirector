# winget-local-redirector

[![Microsoft Store](https://img.shields.io/badge/Microsoft%20Store-Local%20Redirector%20for%20WinGet-0078D4?logo=microsoft&logoColor=white)](https://apps.microsoft.com/detail/9PPSMF6G2GCF)

A localhost .NET 11 ASP.NET Core **WinGet REST Source (`1.28.0`)** hosted in a Windows system-tray application that serves **Azure Pipelines build artifacts**, **Azure Artifacts feeds**, and **GitHub Releases** using your local Windows credentials.

**Microsoft Store:** [Local Redirector for WinGet (`9PPSMF6G2GCF`)](https://apps.microsoft.com/detail/9PPSMF6G2GCF) · **Documentation:** [https://shmuelie.github.io/winget-local-redirector/](https://shmuelie.github.io/winget-local-redirector/) · **Privacy Policy:** [PRIVACY.md](PRIVACY.md) ([Web](https://shmuelie.github.io/winget-local-redirector/PRIVACY.html)) · **Security:** [SECURITY.md](SECURITY.md)

## Features
- **Any WinGet-installable artifact**: Supports `msix`, `appx`, `msixbundle`, `msi`, `wix`, `burn`, `exe`, `inno`, `nullsoft`, `portable`, and `zip` (including synthesizing deterministic `.zip` archives on-the-fly from loose ADO artifact folders).
- **Local Entra ID auth (no PATs)**: Multi-org / multi-tenant MSAL Windows Account Manager (WAM) broker authentication (`AcquireTokenSilent` with interactive fallback parented to the tray host).
- **Metadata/Hash cache + direct streaming**: Computes and caches only `InstallerSha256` and extracted package metadata (`PackageFamilyName`, `SignatureSha256`, `ProductCode`, `UpgradeCode`, `AppsAndFeaturesEntries`); downloads stream directly from Azure DevOps.
- **Config + WinGet YAML/JSON manifests**: Configure pipelines per package (`Packages`) or auto-discover multi-package pipelines (`PipelineSources`), and merge single-file/multi-file WinGet YAML or WinGet REST JSON manifests from disk or directly from an ADO build artifact (`ManifestArtifactName` + `ArtifactYamlPath`). Pre-populated `InstallerSha256` values in artifact manifests are trusted by default (`TrustManifestHashes: true`), and every installer resolves strictly to an ADO build artifact file.
- **Azure Artifacts feeds**: Serve Windows binaries/installers and `.NET` tools from `NuGet` (`.nupkg`), `Npm` (`.tgz`), `PyPi` (`.whl`/`.tar.gz`), and `Cargo` (`.crate`) feeds via `FeedPackages` and `FeedSources` (org-scoped or project-scoped, with optional `@view` filtering, `.nuspec`/`package.json` metadata extraction, `FolderPath` scoped sub-zips, and on-the-fly `.tgz` → `.zip` transcoding).
- **NuGet v3 feeds & `.NET` tools**: Serve classic (`Version="1"`, `any`) and `.NET 10+` RID-specific (`Version="2"` pointer + `DotnetToolRidPackage`) `.NET` tools from `nuget.org`, GitHub Packages, private NuGet v3 feeds (`NuGetPackages` / `NuGetSources`), and Azure Artifacts NuGet feeds with deterministic per-arch `.NET` AppHost `.exe` shims, automatic `runtimeconfig.json` → `Microsoft.DotNet.*` `PackageDependencies`, and same-source proxied `.NET` runtime manifests.
- **GitHub Releases**: Serve public and private GitHub Releases assets via `GitHubPackages` and `GitHubSources` using local `gh auth token` (or `GITHUB_TOKEN`/`GH_TOKEN`/custom env var, no secrets stored in config), supporting tag/prerelease/draft filters, release-attached WinGet YAML/JSON manifests (`ManifestAssetPattern`, `TrustManifestHashes`), direct asset auto-discovery, and HMAC-signed `/github-artifacts/...` streaming.
- **Enterprise MDM & Group Policy**: Centrally deploy, merge, and enforce settings via Windows Policy Registry (`HKLM`/`HKCU\Software\Policies\Shmuelie\WingetLocalRedirector`), machine-managed `%ProgramData%\winget-local-redirector\appsettings.json` (or `PolicyConfigPath`), separate `AllowUserConfig`/`AllowUserSources` lockdown controls, and official Intune/GPO `.admx`/`.adml` templates (`packaging/admx/`).

## Prerequisites
1. Trust the ASP.NET Core HTTPS development certificate (WinGet requires `https://` for REST sources):
   ```powershell
   dotnet dev-certs https --trust
   ```
2. Install from the **Microsoft Store**, via WinGet, from [GitHub Releases](https://github.com/shmuelie/winget-local-redirector/releases), or from source:
   - **Microsoft Store (recommended MSIX)**: Install [Local Redirector for WinGet](https://apps.microsoft.com/detail/9PPSMF6G2GCF) from the Microsoft Store or via WinGet:
     ```powershell
     winget install --id 9PPSMF6G2GCF --source msstore
     ```
     Provides Microsoft-signed automatic updates, registers the **`wlr.exe`** App Execution Alias on `PATH`, adds an opt-in **Startup Apps** entry (disabled by default), and enables automatic DSC v3 discovery via `Microsoft.Windows.Appx/Discover`.
   - **WinGet (Community Repository)**:
     ```powershell
     winget install Shmuelie.WinGetLocalRedirector
     ```
     Registers `wlr` (`WingetRedirector.Server.exe`) and `wlr-tray` (`WingetRedirector.Tray.exe`) on `PATH`.
   - **Standalone ZIP**: Download `winget-local-redirector-vX.Y.Z-win-x64.zip` (or `win-arm64`), verify with `SHA256SUMS.txt`, and extract:
     - Run `WingetRedirector.Tray.exe` from Explorer, Start Menu, or `shell:startup` to launch the system-tray host with no console window flash.
     - Run `WingetRedirector.Server.exe` from a terminal (`pwsh`, `cmd.exe`, scripts) for native blocking CLI output (`--version`, `--help`, `--console`, `--no-detach`, or default detached `--tray` startup).
   - **Local MSIX / `.msixbundle` / `.msixupload`**: Build locally with `.\packaging\New-MsixPackage.ps1 -Architecture both -StoreUpload -Sign` (produces per-arch `.msix`, `.appxsym`, `.msixbundle`, and unsigned Partner Center `.msixupload`, and dev-signs local copies when `-Sign` is passed).
   - **From source**:
     ```powershell
     dotnet run --project src\WingetRedirector.Server\WingetRedirector.Server.csproj
     ```
     Pass `--console` to run in the foreground console instead of the system tray.
3. Register the source with WinGet — either from the system-tray menu (**Add to WinGet Sources**), via the built-in CLI command, or manually:
   ```powershell
   # Built-in CLI (reads SourceIdentifier, Port, and CallerHeaderSecret from appsettings.json)
   wlr source add --elevate
   wlr source status
   wlr source remove --elevate

   # Or manually via winget
   winget source add -n "local-ado" -a "https://localhost:50443" -t "Microsoft.Rest"
   ```

## Cutting a Release
1. Update `CHANGELOG.md` (move `[Unreleased]` entries to `## [X.Y.Z] - YYYY-MM-DD`).
2. Generate plain-text Microsoft Store / GitHub Release notes at `store/release-notes/vX.Y.Z.txt` (`<= 1,500` characters, resolved by version convention without editing `store/listing.json`):
   ```powershell
   pwsh .\scripts\New-StoreReleaseNotes.ps1 -Version X.Y.Z
   ```
3. Bump `<Version>` in `Directory.Build.props` to `X.Y.Z` and commit on `main`.
4. Create and push the matching tag (`git tag vX.Y.Z && git push origin main --tags`) to trigger `.github/workflows/release.yml`, which validates Store listing metadata (`scripts/Test-StoreListing.ps1`), publishes Native AOT `win-x64` / `win-arm64` archives, symbol ZIPs, per-arch `.msix` packages, `.msixbundle`, Partner Center `.msixupload` (with real Native AOT `.appxsym` PDBs), a true-delta Store listing bundle (`*-store-listing.zip`), `SHA256SUMS.txt`, build provenance attestations, and submits both `.msixupload` and listing deltas via the Partner Center Submission API (`scripts/Ci/Submit-MicrosoftStore.mjs`, `targetPublishMode=Manual`, gated on latest stable tag or manual `submit_to_store=true`) when `MSSTORE_TENANT_ID`, `MSSTORE_CLIENT_ID`, and `MSSTORE_CLIENT_SECRET` secrets are configured.

## Configuration Example
Edit `%APPDATA%\winget-local-redirector\appsettings.json` (or `Open User Config` from the tray menu). Include `"$schema"` for IDE IntelliSense, autocomplete, and validation (or run `WingetRedirector.Server.exe --schema` to print the schema locally):

```json
{
  "$schema": "https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json",
  "Redirector": {
    "SourceIdentifier": "Local.AdoRedirector",
    "Port": 50443,
    "DefaultOrganization": "https://dev.azure.com/myorg/",
    "DefaultTenantId": "organizations",
    "BuildsPerPackage": 5,
    "Packages": [
      {
        "PackageIdentifier": "Contoso.MyApp",
        "PackageName": "Contoso MyApp",
        "Publisher": "Contoso",
        "License": "Proprietary",
        "ShortDescription": "MyApp from CI",
        "Project": "MyProject",
        "DefinitionId": 12345,
        "Branch": "refs/heads/main",
        "Channel": "Daily",
        "Installers": [
          {
            "ArtifactName": "drop",
            "FilePattern": "**/*.msix",
            "InstallerType": "msix"
          }
        ]
      }
    ],
    "FeedPackages": [
      {
        "PackageIdentifier": "Contoso.CliTool",
        "Project": "MyProject",
        "Feed": "Tools-feed",
        "FeedPackageName": "Contoso.CliTool",
        "Moniker": "clitool",
        "Installers": [
          {
            "FolderPath": "/tools/x64",
            "Architecture": "x64",
            "InstallerType": "zip",
            "NestedInstallerType": "portable",
            "NestedInstallerFiles": [
              {
                "RelativeFilePath": "CliTool.exe",
                "PortableCommandAlias": "clitool"
              }
            ]
          }
        ]
      }
    ],
    "GitHubPackages": [
      {
        "PackageIdentifier": "Contoso.PrivateReleaseApp",
        "Repository": "contoso/private-app",
        "TagPattern": "v*",
        "Installers": [
          {
            "AssetPattern": "*-win-x64.msix",
            "InstallerType": "msix",
            "Architecture": "x64"
          }
        ]
      }
    ]
  }
}
```

## Declarative Configuration (DSC v3 / WinGet Configuration)
`winget-local-redirector` ships native **DSC v3 command-based resources** (`Shmuelie.WinGetLocalRedirector/*`) for managing `%APPDATA%\winget-local-redirector\appsettings.json` declaratively via `dsc` or `winget configure`:

| Resource | Purpose | Operations |
|---|---|---|
| `Shmuelie.WinGetLocalRedirector/Config` | Manage the complete `Redirector` section | `get`, `test`, `set`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Settings` | Manage top-level scalar settings without touching package/source arrays | `get`, `test`, `set`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Package` | Manage a single `Packages[]` entry (keyed by `PackageIdentifier`) | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/PipelineSource` | Manage a single `PipelineSources[]` entry | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/FeedPackage` | Manage a single `FeedPackages[]` entry (keyed by `PackageIdentifier`) | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/FeedSource` | Manage a single `FeedSources[]` entry | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/NuGetPackage` | Manage a single `NuGetPackages[]` entry (keyed by `PackageIdentifier`) | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/NuGetSource` | Manage a single `NuGetSources[]` entry | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/GitHubPackage` | Manage a single `GitHubPackages[]` entry (keyed by `PackageIdentifier`) | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/GitHubSource` | Manage a single `GitHubSources[]` entry | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Startup` | Manage MSIX Windows auto-start (`WingetLocalRedirectorTray`) | `get`, `test`, `set`, `export`, `schema` |

- **Discovery**: MSIX installs place `*.dsc.resource.json` at the package root (`wlr.exe`) for automatic discovery by DSC v3 (`Microsoft.Windows.Appx/Discover`). For standalone ZIP installs, add the extracted folder to `PATH` or `DSC_RESOURCE_PATH`.
- **Optional `ConfigPath`**: Every `appsettings.json` resource defaults to `%APPDATA%\winget-local-redirector\appsettings.json` and accepts an optional `ConfigPath` property (or CLI `--config <path>`).

For MSIX-packaged installs, auto-start with Windows remains opt-in (`Enabled="false"`) and can also be toggled from the system tray menu (**Start with Windows**) or the CLI (`wlr startup status|enable|disable`).

Example DSC v3 document (`redirector.dsc.yaml`):
```yaml
$schema: https://aka.ms/dsc/schemas/v3/bundled/config/document.json
resources:
  - name: Configure Redirector Settings
    type: Shmuelie.WinGetLocalRedirector/Settings
    properties:
      DefaultOrganization: https://dev.azure.com/myorg/
      Port: 50443
      BuildsPerPackage: 5
  - name: Add MyApp Pipeline Package
    type: Shmuelie.WinGetLocalRedirector/Package
    properties:
      PackageIdentifier: Contoso.MyApp
      Project: MyProject
      DefinitionId: 12345
      Branch: refs/heads/main
      Installers:
        - ArtifactName: drop
          FilePattern: "**/*.msix"
          InstallerType: msix
```

Apply, test, or export existing configuration:
```powershell
dsc config set -f redirector.dsc.yaml
dsc config test -f redirector.dsc.yaml
dsc resource export -r Shmuelie.WinGetLocalRedirector/Package
```
