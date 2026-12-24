# Security Policy

## Supported Versions

Security fixes are provided for the latest released version on the `main` branch.

| Version | Supported |
| ------- | --------- |
| Latest (`0.x`) | Yes |
| Older releases | No |

## Security Architecture & Threat Boundaries

`winget-local-redirector` (**Local Redirector for WinGet**) is designed as a single-user, loopback-only local proxy:

- **Loopback-only HTTPS listener**: Kestrel binds exclusively to `127.0.0.1` and `[::1]` over HTTPS (`https://localhost:<port>`). Non-loopback bindings and plain HTTP listeners are rejected at startup.
- **Optional caller authentication**: `Redirector:CallerHeaderSecret` enables a shared-secret header (`X-WinGet-Local-Redirector`) check so only callers configured with the secret (such as WinGet via custom headers) can query the local REST source.
- **Zero-secret credential handling**:
  - Azure DevOps access tokens are acquired on demand through the Windows Account Manager (WAM) MSAL broker (`Microsoft.Identity.Client.Broker`) and held only in memory. No Entra ID tokens or refresh tokens are written to disk, configuration files, or logs.
  - GitHub tokens are resolved at runtime from an environment variable or `gh auth token` and cached in memory for up to 5 minutes; tokens are never persisted in `appsettings.json` or logs.
- **Cross-host `Authorization` stripping**: When upstream APIs redirect downloads to external storage hosts (such as Azure Storage SAS blob URLs or `objects.githubusercontent.com`), the `Authorization` header is stripped before following the redirect.
- **Domain-separated HMAC artifact URLs**: Streamed artifact endpoints (`/artifacts/...`, `/feed-artifacts/...`, `/github-artifacts/...`) require short-lived, per-process HMAC-SHA256 signed query tokens so arbitrary upstream URLs cannot be proxied.
- **No long-term binary persistence**: Only SHA-256 hashes and extracted installer metadata are stored in `metadata-cache.json`. Temporary inspection files are deleted immediately after hashing/inspection.
- **Full-trust MSIX packaging**: The Microsoft Store MSIX package declares `runFullTrust` strictly to run the local Kestrel HTTPS server, invoke WAM broker and local CLI tools (`gh`, `winget`), and expose the `wlr.exe` CLI and DSC v3 resource executable.

## Reporting a Vulnerability

If you discover a security vulnerability, please report it privately using [GitHub Security Advisories](https://github.com/shmuelie/winget-local-redirector/security/advisories/new) rather than opening a public issue.

Please include:
- A clear description of the vulnerability and its potential impact.
- Steps to reproduce or a minimal proof of concept.
- Affected version(s) and Windows environment details.

We will acknowledge receipt and work with you on a coordinated fix and disclosure timeline.
