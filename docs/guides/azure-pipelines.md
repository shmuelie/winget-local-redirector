# Azure Pipelines Build Artifacts

WinGet Local Redirector serves succeeded Azure Pipelines builds directly using your signed-in Windows Entra ID account via the MSAL Windows Account Manager (WAM) broker.

## Authentication

- Uses `AcquireTokenSilent` with your signed-in Windows Entra ID account and falls back to an interactive WAM broker prompt parented to the tray window when needed.
- Supports multi-organization and multi-tenant configurations via `DefaultOrganization` / `DefaultTenantId` with per-package `Organization` / `TenantId` overrides.
- Automatically strips `Authorization: Bearer` headers on cross-host redirects to Azure Storage SAS download URLs.

## Explicit Packages (`Packages`)

Map a `PackageIdentifier` to an Azure Pipelines `Project` and `DefinitionId`:

```json
{
  "Redirector": {
    "DefaultOrganization": "https://dev.azure.com/myorg/",
    "Packages": [
      {
        "PackageIdentifier": "Contoso.MyApp",
        "PackageName": "Contoso MyApp",
        "Publisher": "Contoso",
        "License": "Proprietary",
        "ShortDescription": "MyApp daily MSIX build",
        "Project": "MyProject",
        "DefinitionId": 12345,
        "Branch": "refs/heads/main",
        "BuildTags": ["release", "signed"],
        "BuildReasons": ["Manual", "PullRequest"],
        "BuildNumberPattern": "release-*",
        "BuildNumberRegex": "^release-\\d+$",
        "BuildsCount": 5,
        "VersionSource": "PackageMetadata",
        "Installers": [
          {
            "ArtifactName": "drop",
            "FilePattern": "**/*.msixbundle",
            "InstallerType": "msix"
          }
        ]
      }
    ]
  }
}
```

### Selecting Files or Synthesizing Deterministic ZIPs

Each entry in `Installers` supports three mutually compatible selection modes:

| Property | Behavior |
|---|---|
| `FilePath` | Exact path inside the build artifact (e.g., `/x64/setup.msi`). |
| `FilePattern` | Glob pattern matched across all files in the artifact (e.g., `**/*.msix`). |
| `FolderPath` | Synthesizes a **deterministic `.zip`** on-the-fly from all matching files under that folder (`FolderFilePattern` defaults to `*`). Fixed timestamps and 64 KiB read buffering ensure the inspected SHA-256 matches streamed downloads byte-for-byte. |

### Supported Installer Types & Inspection

Built-in inspectors automatically extract metadata and SHA-256 hashes:

- **MSIX / APPX / MSIXBundle**: `PackageFamilyName`, `PackageName`, `Publisher`, `PackageVersion`, `SignatureSha256`, `Architecture`, `MinimumOSVersion`, `Capabilities`, `RestrictedCapabilities`.
- **MSI**: `ProductCode`, `UpgradeCode`, `AppsAndFeaturesEntries`, `PackageVersion`, `Publisher`, `Architecture` (via native `msi.dll`).
- **PE (`.exe`)**: Machine architecture (`x64`, `arm64`, `x86`) and version info.
- **ZIP**: Inspects nested `.exe`/`.msi` installers and discovers portable executables (`NestedInstallerType`, `NestedInstallerFiles`).

## WinGet YAML / JSON Manifests

Attach existing WinGet manifests (single-file YAML, multi-file YAML directory, or WinGet REST JSON):

- **From disk**: Set `YamlManifestPath` to a local file or folder.
- **From a build artifact**: Set `ManifestArtifactName` and `ArtifactYamlPath`.
- **`TrustManifestHashes`** (default `true`): Trusts pre-populated `InstallerSha256` values in artifact manifests without downloading installers during inspection.
- **Strict artifact resolution**: Every installer in a manifest must resolve to a file in the Azure Pipelines build (external URLs not present in the build are skipped).

### Build Discovery Filters

`Packages` and `PipelineSources` support additional Azure Pipelines build filters:

- **`BuildTags`**: forwarded to `_apis/build/builds?tagFilters=...` (comma-separated) and requires all listed tags.
- **`BuildReasons`**: forwarded to `reasonFilter` (for example `Manual`, `PullRequest`, `Schedule`).
- **`BuildNumberPattern`**: forwarded to `buildNumber` and matched client-side using glob rules.
- **`BuildNumberRegex`**: matched client-side with a 1-second regex timeout.
- **Wildcard `Branch`** (`release/*`, `refs/heads/release/*`): disables server-side `branchName` filtering, over-fetches a bounded window, then filters by `SourceBranch` locally.

## Multi-Package Auto-Discovery (`PipelineSources`)

For pipelines that publish WinGet YAML/JSON manifests for multiple packages in one artifact, configure `PipelineSources`:

```json
{
  "Redirector": {
    "PipelineSources": [
      {
        "Project": "MyProject",
        "DefinitionId": 54321,
        "Branch": "refs/heads/release/*",
        "BuildTags": ["release"],
        "BuildReasons": ["BuildCompletion", "ResourceTrigger"],
        "BuildNumberPattern": "release-*",
        "BuildNumberRegex": "^release-\\d+$",
        "ManifestArtifactName": "winget-manifests",
        "ManifestRootPath": "/",
        "InstallerArtifactName": "drop",
        "TrustManifestHashes": true,
        "AllowedPackageIdentifiers": [
          "Contoso.AppA",
          "Contoso.AppB"
        ]
      }
    ]
  }
}
```

Use `AllowedPackageIdentifiers` to restrict which discovered package identifiers a pipeline is permitted to publish.
