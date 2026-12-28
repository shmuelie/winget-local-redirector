---
title: NuGet Feeds & .NET Tools
description: Expose .NET tools (classic and .NET 10+ RID-specific) from nuget.org, GitHub Packages, private NuGet v3 feeds, and Azure Artifacts NuGet feeds with automatic .NET runtime dependencies.
---

# NuGet Feeds & .NET Tools

WinGet Local Redirector can expose **NuGet `.NET` tool packages** (`DotnetTool` and `.NET 10+` `DotnetToolRidPackage`) from both **generic NuGet v3 feeds** (`nuget.org`, GitHub Packages, and private HTTPS NuGet v3 servers via `NuGetPackages` / `NuGetSources`) and **Azure Artifacts NuGet feeds** (`FeedPackages` / `FeedSources`).

## How .NET Tool Packaging Works

1. **Classic `DotnetTool` (`DotnetToolSettings.xml` `Version="1"`, `tools/<tfm>/any/`)**:
   - Synthesizes a deterministic `.NET` AppHost `<CommandName>.exe` per Windows architecture (`x64`, `arm64`, `x86`) stamped with the tool's `<EntryPoint>.dll` inside a deterministic `.zip` (`InstallerType: "zip"`, `NestedInstallerType: "portable"`).
   - Reads the adjacent `<EntryPoint>.runtimeconfig.json` (ignoring nested auxiliary runtimeconfigs) and maps `Microsoft.NETCore.App`, `Microsoft.WindowsDesktop.App`, and `Microsoft.AspNetCore.App` to `Dependencies.PackageDependencies` (`Microsoft.DotNet.Runtime.<N>`, `Microsoft.DotNet.DesktopRuntime.<N>`, `Microsoft.DotNet.AspNetCore.<N>`).
2. **`.NET 10+` RID-Specific Tools (`Version="2"` pointer + `DotnetToolRidPackage`)**:
   - Follows `<RuntimeIdentifierPackages>` for `win-x64`, `win-arm64`, `win-x86`, and `any` fallback into per-architecture installers under one WinGet package.
   - Self-contained / Native AOT `Runner="executable"` RID sub-packages are served directly with **no** AppHost synthesis and **no** `.NET` runtime dependency.
   - Standalone `DotnetToolRidPackage` siblings are skipped during `FeedSources` / `NuGetSources` auto-discovery to prevent duplicate packages.
3. **Same-Source `.NET` Runtime Dependency Proxying**:
   - Because `winget` resolves `PackageDependencies` strictly against the same source that served the package, WinGet Local Redirector dynamically serves proxied `Microsoft.DotNet.*` runtime manifests (sourced from `microsoft/winget-pkgs` with `builds.dotnet.microsoft.com` release-metadata fallback, cached locally) with official Microsoft CDN URLs, SHA-256 hashes, silent switches, and `AppsAndFeaturesEntries` / `ProductCode` correlation so already-installed runtimes are skipped and missing ones install automatically.

## Explicit NuGet v3 Packages (`NuGetPackages`)

```json
{
  "Redirector": {
    "NuGetPackages": [
      {
        "PackageIdentifier": "Contoso.Complog",
        "ServiceIndexUrl": "https://api.nuget.org/v3/index.json",
        "NuGetPackageId": "complog",
        "VersionsCount": 3
      },
      {
        "PackageIdentifier": "Contoso.PrivateTool",
        "ServiceIndexUrl": "https://nuget.pkg.github.com/contoso/index.json",
        "NuGetPackageId": "Contoso.PrivateTool",
        "UseGhCliAuth": true
      }
    ]
  }
}
```

## Generic NuGet v3 Auto-Discovery (`NuGetSources`)

```json
{
  "Redirector": {
    "NuGetSources": [
      {
        "ServiceIndexUrl": "https://nuget.pkg.github.com/contoso/index.json",
        "UseGhCliAuth": true,
        "PackageNameQuery": "Contoso",
        "PackageNamePattern": "Contoso.*",
        "MaxPackages": 25,
        "VersionsCount": 2
      }
    ]
  }
}
```

## Authentication & Security

- `ServiceIndexUrl` must use `https://`.
- Secrets are never stored in `appsettings.json`: use `TokenEnvironmentVariable` (with optional `UsernameEnvironmentVariable` for HTTP Basic or `ApiKeyHeaderName` for custom API-key headers), or `UseGhCliAuth: true` for `nuget.pkg.github.com`.
- `Authorization` headers are automatically stripped on cross-host CDN redirects.
