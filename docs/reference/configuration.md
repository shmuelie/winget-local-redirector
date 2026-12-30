---
title: Configuration Reference
description: Complete appsettings.json configuration schema, options, and validation rules for WinGet Local Redirector.
---

# Configuration Reference (`appsettings.json`)

User configuration lives at `%APPDATA%\winget-local-redirector\appsettings.json` and hot-reloads automatically when saved. In enterprise-managed environments, Windows Policy Registry (`HKLM`/`HKCU\Software\Policies\Shmuelie\WingetLocalRedirector`) and `%ProgramData%\winget-local-redirector\appsettings.json` take precedence over user settings — see [Enterprise MDM & Group Policy](../guides/enterprise-mdm.md).

## JSON Schema (IDE IntelliSense & Validation)

Add `"$schema"` to the top of your `appsettings.json` for autocomplete, descriptions, enum hints, and constraint validation:

```json
{
  "$schema": "https://raw.githubusercontent.com/shmuelie/winget-local-redirector/main/schemas/appsettings.schema.json",
  "Redirector": {
    "SourceIdentifier": "Local.AdoRedirector",
    "Port": 47443
  }
}
```

- [Download / view `appsettings.schema.json`](../../schemas/appsettings.schema.json)
- Or emit locally with `wlr --schema`.

## Top-Level `Redirector` Settings

| Property | Type | Default | Description |
|---|---|---|---|
| `SourceIdentifier` | `string` (min length 3) | `"Local.AdoRedirector"` | WinGet REST Source identifier returned by `/information`. |
| `Port` | `integer` (`1`–`65535`) | `47443` | Loopback HTTPS listen port (defaults below the Windows dynamic port range `49152`–`65535`). Requires server restart to take effect. |
| `DefaultOrganization` | `string` (HTTPS URI) | `"https://dev.azure.com/myorg/"` | Default Azure DevOps organization URL for ADO packages and sources. |
| `DefaultTenantId` | `string` | `"organizations"` | Default Entra ID tenant ID (or `"organizations"`). |
| `BuildsPerPackage` | `integer` (`>= 1`) | `5` | Default number of recent builds / versions / releases exposed per package. |
| `MetadataCacheTtlSeconds` | `integer` (`>= 0`) | `300` | Discovery cache TTL (builds, feed versions, GitHub releases). |
| `MaxInspectedCacheEntries` | `integer` (`>= 1`) | `500` | Maximum persisted SHA-256 / inspected metadata cache entries. |
| `CallerHeaderSecret` | `string?` | `null` | Optional secret required in `Windows-Package-Manager` header and used to HMAC-sign download URLs. |
| `RequireBranchFilter` | `boolean` | `false` | When `true`, requires every `Packages` and `PipelineSources` entry to specify `Branch` (exact refs and wildcard patterns are both accepted). |
| `MetadataCachePath` | `string` | `%LOCALAPPDATA%\winget-local-redirector\metadata-cache.json` | Path to the persisted metadata cache file. |
| `HttpsCertificate` | `object?` | `null` | Optional custom localhost HTTPS certificate configuration (Windows certificate store `Thumbprint` or `Subject` with `Store`/`Location`, PFX `Path` + `PasswordEnvironmentVariable`, or PEM `Path` + `KeyPath`). Overrides `Kestrel:Certificates:Default` and the ASP.NET Core dev certificate. |

### Custom HTTPS Certificates (`Redirector:HttpsCertificate` or `Kestrel:Certificates:Default`)

By default, WinGet Local Redirector uses the ASP.NET Core localhost development certificate in `CurrentUser\My`. To use an enterprise PKI, ADCS, `mkcert`, or file-based certificate instead, configure `Redirector:HttpsCertificate` (or standard `Kestrel:Certificates:Default`):

```json
{
  "Redirector": {
    "HttpsCertificate": {
      "Thumbprint": "0123456789ABCDEF0123456789ABCDEF01234567",
      "Store": "My",
      "Location": "LocalMachine"
    }
  }
}
```

Or load a PFX / PEM certificate from disk (environment variables are expanded; passwords are read from `PasswordEnvironmentVariable` rather than stored in `appsettings.json`):

```json
{
  "Redirector": {
    "HttpsCertificate": {
      "Path": "%ProgramData%\\contoso\\certs\\localhost.pem",
      "KeyPath": "%ProgramData%\\contoso\\certs\\localhost.key",
      "PasswordEnvironmentVariable": "WLR_CERT_PASSWORD"
    }
  }
}
```

| Property | Type | Default | Description |
|---|---|---|---|
| `Thumbprint` | `string?` | `null` | 40-character SHA-1 or 64-character SHA-256 hex thumbprint in the Windows certificate store. |
| `Subject` | `string?` | `null` | Subject CN or DNS SAN (for example `"localhost"`) in the Windows certificate store. |
| `Store` | `string?` | `"My"` | Windows certificate store name. |
| `Location` | `"CurrentUser" \| "LocalMachine"` | `"CurrentUser"` | Windows certificate store location. |
| `Path` | `string?` | `null` | Path to a PFX/PKCS#12 (`.pfx`/`.p12`) or PEM (`.pem`/`.crt`) certificate file. |
| `KeyPath` | `string?` | `null` | Path to the PEM private key file (`.key`/`.pem`) when `Path` is a PEM certificate. |
| `PasswordEnvironmentVariable` | `string?` | `null` | Environment variable name holding the password for an encrypted PFX or PEM private key. |
| `AllowInvalid` | `boolean` | `false` | When `true`, allows an untrusted certificate chain (expired certificates, missing private keys, and non-loopback certificates are still rejected). |

## Package & Source Collections

| Collection | Provider | Purpose |
|---|---|---|
| `Packages` | Azure Pipelines | Explicit package-to-pipeline mappings (`Project`, `DefinitionId`, `Installers`, optional YAML/JSON manifests). |
| `PipelineSources` | Azure Pipelines | Multi-package auto-discovery from a pipeline's manifest artifact (`ManifestArtifactName`, `ManifestRootPath`). |
| `FeedPackages` | Azure Artifacts | Explicit package mappings for `NuGet`, `Npm`, `PyPi`, and `Cargo` feeds (`Feed`, `FeedPackageName`, `Protocol`, `VersionPattern`, `ExcludeVersionPattern`, `VersionFilterRegex`). |
| `FeedSources` | Azure Artifacts | Auto-discovery across an Azure Artifacts feed (`Feed`, `Protocol`, `PackageNameQuery`, `PackageNamePattern`, `AllowedPackageIdentifiers`, `ExcludedPackageIdentifiers`, `VersionPattern`, `ExcludeVersionPattern`, `VersionFilterRegex`, `MaxPackages`). |
| `GitHubPackages` | GitHub Releases | Explicit package mappings for a `owner/repo` (`Repository`, `TagPattern`, `ExcludeTagPattern`, `TagRegex`, `ReleaseNamePattern`, `TargetBranch`, `Installers`, `ManifestAssetPattern`). |
| `GitHubSources` | GitHub Releases | Auto-discovery across a GitHub repository's releases (manifest assets or direct installer assets) with include/exclude package identifier filtering. |

### Version Resolution (`VersionSource`)

| Value | Behavior |
|---|---|
| `BuildNumber` | Uses the ADO build number or normalized GitHub release tag (leading `v` stripped). |
| `BuildNumberRegex` | Extracts the first capture group (or full match) of `VersionRegex`. |
| `PackageMetadata` | Prefers manifest `PackageVersion` or inspected MSIX/MSI/PE package version before falling back. |

### Azure Pipelines Build Filters (`Packages`, `PipelineSources`)

| Property | Type | Description |
|---|---|---|
| `Branch` | `string?` | Exact branch (`refs/heads/main`) uses server-side `branchName` filtering. Wildcards (`release/*`, `refs/heads/release/*`) are filtered client-side with bounded over-fetching. |
| `BuildTags` | `string[]?` | Forwarded as `tagFilters` (comma-separated). All configured tags must be present on the build. |
| `BuildReasons` | `AdoBuildReason[]?` | Forwarded as `reasonFilter` (for example `Manual`, `PullRequest`, `Schedule`, `ResourceTrigger`). |
| `BuildResults` | `AdoBuildResult[]?` | Forwarded as `statusFilter=completed` + `resultFilter` (for example `Succeeded`, `PartiallySucceeded`, `Failed`, `Canceled`). |
| `BuildNumberPattern` | `string?` | Forwarded as `buildNumber` when querying Azure DevOps and matched client-side with glob semantics. |
| `BuildNumberRegex` | `string?` | Additional client-side regex match against `BuildNumber` (validated at startup, 1-second timeout). |
| `RequiredStages` | `string[]?` | Required stage identifiers/names validated from build timeline records (`type=Stage`). |
| `AllowStageWarnings` | `bool` | When `true`, required stages may complete with `succeededWithIssues`; otherwise they must be `succeeded`. |

Build discovery also skips builds missing required manifest/installer artifacts and uses bounded over-fetching so client-side filtering can still return up to `BuildsCount` usable builds.

### Precedence

When the same `PackageIdentifier` appears in multiple places, resolution follows this precedence order:

1. Explicit `Packages`
2. Explicit `FeedPackages`
3. Explicit `GitHubPackages`
4. Auto-discovered `PipelineSources`
5. Auto-discovered `FeedSources`
6. Auto-discovered `GitHubSources`
