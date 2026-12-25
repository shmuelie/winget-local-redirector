# Privacy Policy — Local Redirector for WinGet

**Effective Date:** December 23, 2026  
**Publisher:** Shmuelie (Shmueli Englard)  
**Repository:** [https://github.com/shmuelie/winget-local-redirector](https://github.com/shmuelie/winget-local-redirector)

Local Redirector for WinGet (`winget-local-redirector` / `Shmuelie.WinGetLocalRedirector`) is a local, open-source Windows system-tray application and CLI that exposes a loopback-only (`localhost`) WinGet REST Source (`1.28.0`) for your own configured Azure Pipelines build artifacts, Azure Artifacts feeds, and GitHub Releases.

## 1. No Telemetry or Publisher Data Collection

Local Redirector for WinGet does **not** collect telemetry, analytics, crash reports, or usage metrics, and does **not** transmit any personal data, credentials, package lists, or artifact contents to the publisher (`Shmueli Englard`) or any third-party tracking service.

All processing runs locally on your machine under your Windows user account.

## 2. Credentials & Authentication

Local Redirector for WinGet uses your existing local credentials solely to authenticate requests to the package sources you configure:

- **Azure DevOps (Pipelines & Artifacts Feeds):** Acquires short-lived Microsoft Entra ID access tokens using the Microsoft Authentication Library (MSAL) Windows Account Manager (WAM) broker (`Microsoft.Identity.Client.Broker`). Tokens are managed by Windows WAM and held in process memory; Local Redirector for WinGet never writes Entra ID tokens or refresh tokens to `appsettings.json`, the metadata cache, or log files.
- **GitHub Releases:** Resolves tokens from a user-configured environment variable (`TokenEnvironmentVariable`), `GITHUB_TOKEN`/`GH_TOKEN`, or the locally authenticated GitHub CLI (`gh auth token --hostname <host>`). CLI tokens are cached in memory for up to 5 minutes and are never written to disk. Public repositories are accessed anonymously when no token is present.
- **Cross-host token isolation:** `Authorization` headers are stripped automatically before following HTTP redirects to external storage hosts (such as Azure Storage SAS blob URLs or `objects.githubusercontent.com`).

## 3. Data Stored Locally on Your Device

Local Redirector for WinGet writes only the following files under your Windows user profile:

| File / Location | What Is Stored | Retention & Size Limits |
|---|---|---|
| `%APPDATA%\winget-local-redirector\appsettings.json` | User-authored configuration (configured organizations, projects, build definition IDs, feeds, GitHub repositories, port, source identifier, and optional `CallerHeaderSecret`). | Retained until edited or deleted by the user. |
| `%LOCALAPPDATA%\winget-local-redirector\metadata-cache.json` *(or custom `MetadataCachePath`)* | SHA-256 hashes, file sizes, and extracted installer metadata (`InstallerType`, `Architecture`, `PackageVersion`, `PackageName`, `Publisher`, `MinimumOSVersion`, `PackageFamilyName`, `SignatureSha256`, `ProductCode`, `UpgradeCode`, `Capabilities`, `RestrictedCapabilities`, `AppsAndFeaturesEntries`, `NestedInstallerType`, `NestedInstallerFiles`), keyed by source/build/release/asset identifiers. **No installer binaries are stored long-term.** | Bounded by `MaxInspectedCacheEntries` (default `500` entries; oldest entries are evicted). |
| `%LOCALAPPDATA%\winget-local-redirector\logs\redirector.log` (and rotated `redirector.log.1`) | Operational and diagnostic log messages (`Information` level and above: startup, listening URL, discovery/inspection warnings, and errors). Access tokens and `CallerHeaderSecret` are not logged. | Rotates automatically to `redirector.log.1` when exceeding 5 MiB (at most 1 rotated backup file is kept). |
| `%TEMP%\winget-inspect-*` and short-lived archive extraction temp files | Temporary files used only while streaming an artifact to compute its SHA-256 hash or inspect MSIX/MSI/PE/ZIP metadata, or while extracting files from container/feed archives. | Deleted immediately upon completion in cleanup (`finally`) blocks or upon short-lived lease expiration. |

> **MSIX installs:** When installed as an MSIX package (including from the Microsoft Store), Windows Desktop Bridge transparently redirects `%APPDATA%` and `%LOCALAPPDATA%` writes to the package's virtualized storage under `%LOCALAPPDATA%\Packages\56889Shmuelie.LocalRedirectorforWinGet_*\LocalCache\`.

## 4. How to Delete or Clear Local Data

You remain in full control of all locally stored data and can remove it at any time:

- **Clear metadata cache in-app:** Right-click the system-tray icon and select **Clear Metadata Cache** to immediately delete `metadata-cache.json` and clear in-memory caches (or **Refresh Build List** to clear in-memory discovery caches only).
- **Delete logs and cache manually:** Delete `%LOCALAPPDATA%\winget-local-redirector\` (removes `metadata-cache.json`, `logs\redirector.log`, and `logs\redirector.log.1`).
- **Delete configuration manually:** Delete `%APPDATA%\winget-local-redirector\` (removes `appsettings.json`).
- **MSIX uninstall:** Uninstalling the MSIX package automatically removes its virtualized `LocalCache` storage.
- **Revoke credentials:** Sign out of your Entra ID account in Windows Settings or revoke GitHub CLI credentials with `gh auth logout`.

## 5. Network Disclosures

Local Redirector for WinGet makes network connections **only** to:

1. **Loopback (`localhost`):** Listens exclusively on `https://localhost:<port>` (`127.0.0.1` and `[::1]`) to serve local WinGet REST Source requests. Non-loopback bindings and plain HTTP listeners are rejected at startup.
2. **User-configured upstream services:**
   - **Microsoft Entra ID / WAM** (`login.microsoftonline.com`) when authenticating for configured Azure DevOps organizations.
   - **Azure DevOps & Azure Artifacts** (`dev.azure.com`, `feeds.dev.azure.com`, `pkgs.dev.azure.com`, or your configured `DefaultOrganization`/`Organization` host, plus Azure Storage SAS redirect hosts) for configured `Packages`, `PipelineSources`, `FeedPackages`, and `FeedSources`.
   - **GitHub API & Release Asset Hosts** (`api.github.com`, `objects.githubusercontent.com`, or your configured `ApiBaseUrl`) for configured `GitHubPackages` and `GitHubSources`.

Each upstream service handles your requests under its own privacy policy (for example, the [Microsoft Privacy Statement](https://privacy.microsoft.com/privacystatement) and the [GitHub Privacy Statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement)).

## 6. Changes & Contact

Updates to this privacy policy will be published in this repository and on the documentation site with an updated effective date.

If you have questions or privacy concerns, please open an issue at [https://github.com/shmuelie/winget-local-redirector/issues](https://github.com/shmuelie/winget-local-redirector/issues).
