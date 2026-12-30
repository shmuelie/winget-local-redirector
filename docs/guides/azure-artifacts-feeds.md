---
title: Azure Artifacts Feeds
description: Serve Windows binaries from NuGet, npm, PyPI, and Cargo Azure Artifacts feeds with view filtering and on-the-fly archive transcoding.
---

# Azure Artifacts Feeds

WinGet Local Redirector can serve Windows binaries and installers stored in **Azure Artifacts** feeds (`NuGet`, `Npm`, `PyPi`, and `Cargo`) using your local Entra ID WAM credentials.

<figure class="app-screenshot">
  <a href="../../store/screenshots/03-feeds-and-github-releases.png">
    <img src="../../store/screenshots/03-feeds-and-github-releases.png" alt="Install Windows tools from Azure Artifacts NuGet, npm, PyPI, and Cargo feeds alongside private GitHub Releases." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Install Windows tools from Azure Artifacts NuGet, npm, PyPI, and Cargo feeds alongside private GitHub Releases.</figcaption>
</figure>

## Supported Protocols

| Protocol | Archive Format | Extracted Metadata | Transcoding / Streaming |
|---|---|---|---|
| `NuGet` | `.nupkg` (ZIP) | `.nuspec` (`id`, `version`, `authors`, `description`, `license`, `projectUrl`, `tags`) | Direct ZIP streaming, single-entry extraction, or `FolderPath` sub-zip synthesis |
| `Npm` | `.tgz` (`.tar.gz`) | `package/package.json` (`name`, `version`, `author`, `description`, `license`, `keywords`) | On-the-fly deterministic `.tgz` → `.zip` transcoding (`StripArchiveRoot: true` strips `package/`) |
| `PyPi` | `.whl` (ZIP) / `.tar.gz` | Feed package metadata | Direct ZIP streaming, single-entry extraction, or `.tar.gz` → `.zip` |
| `Cargo` | `.crate` (`.tar.gz`) | Feed package metadata | On-the-fly deterministic `.crate` → `.zip` transcoding |
| `Auto` | Detected from feed protocol | Protocol-appropriate | Automatically selects the matching protocol |

## Feed Views (`@view`)

Append `@<view>` to `Feed` (for example, `Tools-feed@Release`) to restrict discovery and version resolution to packages promoted into that Azure Artifacts view.

## Explicit Feed Packages (`FeedPackages`)

Example serving a multi-architecture portable CLI from a project-scoped NuGet feed:

```json
{
  "Redirector": {
    "FeedPackages": [
      {
        "PackageIdentifier": "Contoso.CliTool",
        "Project": "MyProject",
        "Feed": "Tools-feed",
        "FeedPackageName": "Contoso.CliTool",
        "Protocol": "Auto",
        "VersionsCount": 3,
        "VersionPattern": "2.*",
        "ExcludeVersionPattern": "*-rc.*",
        "VersionFilterRegex": "^(?<version>2\\.[0-9]+\\.[0-9]+)$",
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
          },
          {
            "FolderPath": "/tools/arm64",
            "Architecture": "arm64",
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
    ]
  }
}
```

Omit `Project` for organization-scoped feeds.

## Feed Auto-Discovery (`FeedSources`)

Automatically discover packages from an Azure Artifacts feed:

```json
{
  "Redirector": {
    "FeedSources": [
      {
        "Project": "MyProject",
        "Feed": "Tools-feed@Release",
        "Protocol": "NuGet",
        "PackageNameQuery": "Contoso",
        "PackageNamePattern": "Contoso.*",
        "PackageIdentifierPrefix": "Contoso",
        "AllowedPackageIdentifiers": [ "Contoso.Tool*" ],
        "ExcludedPackageIdentifiers": [ "Contoso.Tool.Legacy*" ],
        "MaxPackages": 25,
        "VersionsCount": 2,
        "VersionPattern": "2.*",
        "ExcludeVersionPattern": "*-preview.*",
        "VersionFilterRegex": "^2\\.",
        "IncludePrerelease": false
      }
    ]
  }
}
```

If an archive contains embedded WinGet YAML/JSON manifest files, they are automatically merged and validated.

## NuGet `.NET` Tools (`DotnetTool`)

NuGet `DotnetTool` packages (both classic `Version="1"` `any` packages and `.NET 10+` `Version="2"` pointer + `DotnetToolRidPackage` packages) on Azure Artifacts NuGet feeds are automatically detected in `FeedSources` and require no manual `Installers` entries in `FeedPackages`. See [NuGet Feeds & .NET Tools](nuget-feeds.md) for AppHost shims, runtime dependency proxying, and generic NuGet v3 feed configuration.

## Feed Filtering Options

- `VersionPattern`: include only versions matching a glob (`2.*`, `*-rc.*`).
- `ExcludeVersionPattern`: remove versions matching a glob exclusion.
- `VersionFilterRegex`: apply regex filtering to the feed version string.
- `PackageNamePattern` (`FeedSources`): glob include filter for discovered feed package names.
- `ExcludedPackageIdentifiers` (`FeedSources`): glob/exact package identifier blocklist applied after allowlist checks.
