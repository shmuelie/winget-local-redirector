---
title: Declarative Configuration (DSC v3)
description: Manage appsettings.json and MSIX auto-start declaratively with the 11 native Shmuelie.WinGetLocalRedirector DSC v3 resources via dsc or winget configure.
---

# Declarative Configuration (DSC v3)

WinGet Local Redirector ships **11 native DSC v3 resources** under the `Shmuelie.WinGetLocalRedirector` namespace, powered by [`Shmuelie.Dsc.Hosting`](https://github.com/shmuelie/Shmuelie.Dsc) and `Shmuelie.Dsc.SchemaGen`, so you can manage `%APPDATA%\winget-local-redirector\appsettings.json` and MSIX auto-start declaratively via `dsc` or `winget configure`.

Because they are native command-based (and JSON-RPC 2.0) resources rather than legacy MOF scripts, they run in the invoking user's context, work under MSIX Desktop Bridge `%APPDATA%` redirection, preserve unrelated JSON keys (`$schema`, `Logging`, `Kestrel`), validate every change with `RedirectorOptionsValidator` before atomic save, support `--what-if` dry runs, and trigger live hot-reload in the running tray server.

<figure class="app-screenshot">
  <a href="../../store/screenshots/05-dsc-v3-configuration.png">
    <img src="../../store/screenshots/05-dsc-v3-configuration.png" alt="Configure settings, pipelines, feeds, and GitHub sources declaratively using built-in Microsoft DSC v3 resources." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Configure settings, pipelines, feeds, and GitHub sources declaratively using built-in Microsoft DSC v3 resources.</figcaption>
</figure>

## Available Resources

| Resource Type | Scope / Key | Operations |
|---|---|---|
| `Shmuelie.WinGetLocalRedirector/Config` | Complete `Redirector` section | `get`, `test`, `set` (`--what-if`), `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Settings` | Top-level scalar settings only (preserves all arrays) | `get`, `test`, `set` (`--what-if`), `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Package` | `Packages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/PipelineSource` | `PipelineSources[]` entry (composite key) | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/FeedPackage` | `FeedPackages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/FeedSource` | `FeedSources[]` entry (composite key) | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/NuGetPackage` | `NuGetPackages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/NuGetSource` | `NuGetSources[]` entry (composite key) | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/GitHubPackage` | `GitHubPackages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/GitHubSource` | `GitHubSources[]` entry (composite key) | `get`, `test`, `set` (`--what-if`), `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Startup` | MSIX `StartupTask` (`WingetLocalRedirectorTray`) auto-start state (`Enabled`, read-only `State`) | `get`, `test`, `set` (`--what-if`), `export`, `schema` |

## Discovery

- **MSIX Install**: All 11 `*.dsc.resource.json` manifests are generated via `wlr dsc manifest export` and packaged at the MSIX root pointing to `wlr.exe` (CLI transport by default for DSC 3.3+ compatibility), where DSC v3's `Microsoft.Windows.Appx/Discover` extension finds them automatically — no `PATH` edits required.
- **Standalone ZIP**: All 11 manifests ship in the ZIP root pointing to `WingetRedirector.Server.exe`. Add the install folder to `PATH` or `DSC_RESOURCE_PATH`.
- **Custom / JSON-RPC 2.0 Manifests (DSC 3.4+)**: Export manifests directly with `wlr dsc manifest export --dir <path> --transport both` (or `--bundle`) to opt into the persistent newline-delimited JSON-RPC 2.0 server (`wlr dsc rpc`).

## Example DSC v3 Configuration (`redirector.dsc.yaml`)

```yaml
$schema: https://aka.ms/dsc/schemas/v3/bundled/config/document.json
resources:
  - name: Configure Redirector Settings
    type: Shmuelie.WinGetLocalRedirector/Settings
    properties:
      SourceIdentifier: Local.AdoRedirector
      Port: 47443
      DefaultOrganization: https://dev.azure.com/myorg/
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

  - name: Add Private GitHub Release Package
    type: Shmuelie.WinGetLocalRedirector/GitHubPackage
    properties:
      PackageIdentifier: Contoso.PrivateTool
      Repository: contoso/private-tool
      TagPattern: "v*"
      Installers:
        - AssetPattern: "*-win-x64.zip"
          InstallerType: zip
```

## Common Commands

```powershell
# List discovered resources
dsc resource list 'Shmuelie.WinGetLocalRedirector/*'

# Apply, simulate (--what-if), or test a configuration document
dsc config set -f redirector.dsc.yaml
dsc config set --what-if -f redirector.dsc.yaml
dsc config test -f redirector.dsc.yaml

# Export existing config into reusable DSC YAML/JSON
dsc resource export -r Shmuelie.WinGetLocalRedirector/Settings
dsc resource export -r Shmuelie.WinGetLocalRedirector/Package

# Remove a package using _exist: false or delete
dsc resource delete -r Shmuelie.WinGetLocalRedirector/Package --input '{"PackageIdentifier":"Contoso.MyApp"}'

# Inspect a resource's compile-time Draft 2020-12 JSON Schema
dsc resource schema -r Shmuelie.WinGetLocalRedirector/Package

# Print or export manifests (including optional DSC 3.4+ JSON-RPC 2.0 transport)
wlr dsc manifest list
wlr dsc manifest print --resource package --transport both
wlr dsc manifest export --dir .\manifests --transport both
```

Every resource also supports an optional `ConfigPath` property (defaulting to `%APPDATA%\winget-local-redirector\appsettings.json`) for targeting non-default configuration files. When enterprise MDM or Group Policy settings are present in `HKLM`/`HKCU\Software\Policies\Shmuelie\WingetLocalRedirector` or `%ProgramData%\winget-local-redirector\appsettings.json`, DSC continues managing only the target JSON file and policy layers take runtime precedence (see [Enterprise MDM & Group Policy](enterprise-mdm.md)).
