---
title: GitHub Releases
description: Serve installers from public or private GitHub Releases and GitHub Enterprise Server using local gh CLI or environment token authentication.
---

# GitHub Releases

Serve installers (`.msix`, `.msixbundle`, `.appx`, `.msi`, `.exe`, `.zip`) directly from **public or private GitHub Releases** — including GitHub Enterprise Server instances via `ApiBaseUrl`.

<figure class="app-screenshot">
  <a href="../../store/screenshots/03-feeds-and-github-releases.png">
    <img src="../../store/screenshots/03-feeds-and-github-releases.png" alt="Install Windows tools from Azure Artifacts NuGet, npm, PyPI, and Cargo feeds alongside private GitHub Releases." width="1920" height="1080" loading="lazy" />
  </a>
  <figcaption>Install Windows tools from Azure Artifacts NuGet, npm, PyPI, and Cargo feeds alongside private GitHub Releases.</figcaption>
</figure>

## Authentication (No Secrets in Config)

`GitHubTokenProvider` resolves credentials in order without persisting secrets in `appsettings.json`:

1. **`TokenEnvironmentVariable`**: If configured on the package/source, reads that environment variable.
2. **`GITHUB_TOKEN` / `GH_TOKEN`**: For `github.com` / `api.github.com`, checks standard environment variables.
3. **GitHub CLI (`gh auth token --hostname <host>`)**: When `UseGhCliAuth` is `true` (the default), calls the locally authenticated `gh` CLI and caches the token in memory for 5 minutes (with automatic refresh on `401`).
4. **Anonymous fallback**: Public repositories work without any token.

When downloading release assets, `GitHubReleasesClient` follows redirects from `api.github.com` to `objects.githubusercontent.com` while stripping `Authorization` and `X-GitHub-Api-Version` headers on cross-host hops.

## Explicit GitHub Packages (`GitHubPackages`)

```json
{
  "Redirector": {
    "GitHubPackages": [
      {
        "PackageIdentifier": "Contoso.PrivateReleaseApp",
        "PackageName": "Contoso Private App",
        "Publisher": "Contoso",
        "License": "Proprietary",
        "Repository": "contoso/private-app",
        "TagPattern": "v*",
        "ExcludeTagPattern": "*-nightly*",
        "TagRegex": "^v\\d+\\.\\d+\\.\\d+$",
        "ReleaseNamePattern": "Release *",
        "TargetBranch": "refs/heads/main",
        "ReleasesCount": 5,
        "IncludePrerelease": false,
        "Installers": [
          {
            "AssetPattern": "*-win-x64.msix",
            "InstallerType": "msix",
            "Architecture": "x64"
          },
          {
            "AssetPattern": "*-win-arm64.msix",
            "InstallerType": "msix",
            "Architecture": "arm64"
          }
        ]
      }
    ]
  }
}
```

### Release-Attached WinGet Manifests

If your release attaches WinGet YAML or JSON manifests as release assets, set `ManifestAssetPattern` (e.g., `"*.yaml"`). With `TrustManifestHashes: true` (default), pre-populated `InstallerSha256` values are trusted without downloading the installer assets during manifest lookup. Every installer must resolve to an actual asset attached to the same release.

## Auto-Discovery (`GitHubSources`)

Automatically discover packages from a repository's releases:

```json
{
  "Redirector": {
    "GitHubSources": [
      {
        "Repository": "contoso/internal-tools",
        "TagPattern": "v*",
        "ExcludeTagPattern": "*-nightly*",
        "TagRegex": "^v",
        "ReleaseNamePattern": "Release*",
        "TargetBranch": "main",
        "ReleasesCount": 3,
        "IncludePrerelease": false,
        "AllowedPackageIdentifiers": [
          "Contoso.ToolA",
          "Contoso.ToolB"
        ],
        "ExcludedPackageIdentifiers": [
          "Contoso.ToolB.Legacy*"
        ]
      }
    ]
  }
}
```

- If a release includes WinGet YAML/JSON manifest assets, packages are grouped and exposed by their manifest `PackageIdentifier`.
- Otherwise, direct installable assets (`.msixbundle`, `.msix`, `.appxbundle`, `.appx`, `.msi`, `.exe`, `.zip` — excluding symbol/checksum files) are automatically exposed under `PackageIdentifier`, `<PackageIdentifierPrefix>.<Repo>`, or `<Owner>.<Repo>`.

## GitHub Release Filtering Options

- `TagPattern` + `ExcludeTagPattern`: include/exclude glob filters on release tags.
- `TagRegex`: regex filter on `TagName`.
- `ReleaseNamePattern`: glob filter on release `Name`.
- `TargetBranch`: exact/glob filter on `target_commitish` (case-insensitive).
- `ExcludedPackageIdentifiers` (`GitHubSources`): optional blocklist applied after `AllowedPackageIdentifiers`.
