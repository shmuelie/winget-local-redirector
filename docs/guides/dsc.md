# Declarative Configuration (DSC v3)

WinGet Local Redirector ships **8 native DSC v3 command-based resources** under the `Shmuelie.WinGetLocalRedirector` namespace so you can manage `%APPDATA%\winget-local-redirector\appsettings.json` declaratively via `dsc` or `winget configure`.

Because they are native command-based resources (not legacy MOF scripts), they run in the invoking user's context, work under MSIX Desktop Bridge `%APPDATA%` redirection, preserve unrelated JSON keys (`$schema`, `Logging`, `Kestrel`), validate every change with `RedirectorOptionsValidator` before atomic save, and trigger live hot-reload in the running tray server.

## Available Resources

| Resource Type | Scope / Key | Operations |
|---|---|---|
| `Shmuelie.WinGetLocalRedirector/Config` | Complete `Redirector` section | `get`, `test`, `set`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Settings` | Top-level scalar settings only (preserves all arrays) | `get`, `test`, `set`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/Package` | `Packages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/PipelineSource` | `PipelineSources[]` entry (composite key) | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/FeedPackage` | `FeedPackages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/FeedSource` | `FeedSources[]` entry (composite key) | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/GitHubPackage` | `GitHubPackages[]` entry keyed by `PackageIdentifier` | `get`, `test`, `set`, `delete`, `export`, `schema` |
| `Shmuelie.WinGetLocalRedirector/GitHubSource` | `GitHubSources[]` entry (composite key) | `get`, `test`, `set`, `delete`, `export`, `schema` |

## Discovery

- **MSIX Install**: All 8 `*.dsc.resource.json` manifests are packaged at the MSIX root pointing to `wlr.exe` and are discovered automatically by DSC v3's `Microsoft.Windows.Appx/Discover` extension — no `PATH` edits required.
- **Standalone ZIP**: All 8 manifests ship in the ZIP root pointing to `WingetRedirector.Server.exe`. Add the install folder to `PATH` or `DSC_RESOURCE_PATH`.

## Example DSC v3 Configuration (`redirector.dsc.yaml`)

```yaml
$schema: https://aka.ms/dsc/schemas/v3/bundled/config/document.json
resources:
  - name: Configure Redirector Settings
    type: Shmuelie.WinGetLocalRedirector/Settings
    properties:
      SourceIdentifier: Local.AdoRedirector
      Port: 50443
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

# Apply or test a configuration document
dsc config set -f redirector.dsc.yaml
dsc config test -f redirector.dsc.yaml

# Export existing config into reusable DSC YAML/JSON
dsc resource export -r Shmuelie.WinGetLocalRedirector/Settings
dsc resource export -r Shmuelie.WinGetLocalRedirector/Package

# Remove a package using _exist: false or delete
dsc resource delete -r Shmuelie.WinGetLocalRedirector/Package --input '{"PackageIdentifier":"Contoso.MyApp"}'

# Inspect a resource's Draft 2020-12 JSON Schema
dsc resource schema -r Shmuelie.WinGetLocalRedirector/Package
```

Every resource also supports an optional `ConfigPath` property (defaulting to `%APPDATA%\winget-local-redirector\appsettings.json`) for targeting non-default configuration files.
