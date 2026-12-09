# winget-local-redirector

A localhost .NET 10 ASP.NET Core **WinGet REST Source (`1.10.0`)** hosted in a Windows system-tray application that serves **Azure Pipelines build artifacts** using your signed-in Windows Entra ID credentials (MSAL WAM broker).

## Features
- **Any WinGet-installable artifact**: Supports `msix`, `appx`, `msixbundle`, `msi`, `wix`, `burn`, `exe`, `inno`, `nullsoft`, `portable`, and `zip` (including synthesizing deterministic `.zip` archives on-the-fly from loose ADO artifact folders).
- **Local Entra ID auth (no PATs)**: Multi-org / multi-tenant MSAL Windows Account Manager (WAM) broker authentication (`AcquireTokenSilent` with interactive fallback parented to the tray host).
- **Metadata/Hash cache + direct streaming**: Computes and caches only `InstallerSha256` and extracted package metadata (`PackageFamilyName`, `SignatureSha256`, `ProductCode`, `UpgradeCode`, `AppsAndFeaturesEntries`); downloads stream directly from Azure DevOps.
- **Config + WinGet YAML manifests**: Configure pipelines in JSON (`%APPDATA%\winget-local-redirector\appsettings.json` or `appsettings.json`) and optionally merge WinGet YAML manifests from disk or directly from an ADO build artifact.

## Prerequisites
1. Trust the ASP.NET Core HTTPS development certificate (WinGet requires `https://` for REST sources):
   ```powershell
   dotnet dev-certs https --trust
   ```
2. Build and run the server:
   ```powershell
   dotnet run --project src\WingetRedirector.Server\WingetRedirector.Server.csproj
   ```
   Pass `--console` to run in the foreground console instead of the system tray.
3. Register the source with WinGet:
   ```powershell
   winget source add -n "local-ado" -a "https://localhost:50443" -t "Microsoft.Rest"
   ```

## Configuration Example
Edit `%APPDATA%\winget-local-redirector\appsettings.json` (or `Open User Config` from the tray menu):

```json
{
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
    ]
  }
}
```
