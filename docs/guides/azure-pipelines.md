---
title: Azure Pipelines Build Artifacts
description: Serve Azure Pipelines build artifacts in WinGet using Entra ID WAM broker authentication, Packages, PipelineSources, and WinGet manifests.
---

# Azure Pipelines Build Artifacts

WinGet Local Redirector serves succeeded Azure Pipelines builds directly using your signed-in Windows Entra ID account via the MSAL Windows Account Manager (WAM) broker.

<figure class="app-screenshot">
  <a href="../../store/screenshots/02-winget-install-pipelines.png">
    <img src="../../store/screenshots/02-winget-install-pipelines.png" alt="Search and install private Azure Pipelines build artifacts directly with standard winget commands." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Search and install private Azure Pipelines build artifacts directly with standard winget commands.</figcaption>
</figure>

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
        "BuildResults": ["Succeeded", "PartiallySucceeded"],
        "BuildNumberPattern": "release-*",
        "BuildNumberRegex": "^release-\\d+$",
        "RequiredStages": ["Deploy"],
        "AllowStageWarnings": false,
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
- **`BuildResults`**: forwarded to `statusFilter=completed&resultFilter=...` (for example `Succeeded`, `PartiallySucceeded`, `Failed`, `Canceled`).
- **`BuildNumberPattern`**: forwarded to `buildNumber` and matched client-side using glob rules.
- **`BuildNumberRegex`**: matched client-side with a 1-second regex timeout.
- **`RequiredStages`**: validates build timeline stage records (`type=Stage`) by `identifier`/`name`, requiring `state=completed` and successful results.
- **`AllowStageWarnings`**: when `true`, required stages may finish as `succeededWithIssues`; otherwise they must be `succeeded`.
- **Wildcard `Branch`** (`release/*`, `refs/heads/release/*`): disables server-side `branchName` filtering, over-fetches a bounded window, then filters by `SourceBranch` locally.
- **Artifact presence checks**: builds are skipped unless required manifest/installer artifacts are present; bounded over-fetching still returns up to `BuildsCount` usable builds.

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
        "BuildResults": ["Succeeded"],
        "BuildNumberPattern": "release-*",
        "BuildNumberRegex": "^release-\\d+$",
        "RequiredStages": ["Deploy"],
        "AllowStageWarnings": true,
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
