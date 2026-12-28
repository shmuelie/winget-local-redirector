---
title: REST API Endpoints
description: WinGet REST Source 1.28.0 HTTP endpoints and streaming artifact download routes exposed by WinGet Local Redirector over loopback HTTPS.
---

# REST API Endpoints

WinGet Local Redirector implements the **WinGet REST Source `1.28.0`** contract (also advertising `1.4.0`, `1.6.0`, `1.10.0`, and `1.12.0`) over loopback HTTPS with PascalCase JSON serialization.

When a client sends the standard WinGet `Version` contract header to `GET /packageManifests/{packageIdentifier}`, responses automatically stay backwards-compatible with older clients (for example, omitting `1.28.0` `DesiredStateConfiguration` metadata for `< 1.28.0` clients and excluding `1.12.0` `font` installers for `< 1.12.0` clients).

## WinGet REST Source Endpoints

| Method | Route | Auth | Description |
|---|---|---|---|
| `GET` | `/information` | None | Returns `SourceIdentifier`, `ServerSupportedVersions`, unsupported fields/parameters, and `AuthenticationType: "none"`. |
| `POST` | `/manifestSearch` | `Windows-Package-Manager` header (when `CallerHeaderSecret` is set) | Searches configured and auto-discovered packages across Azure Pipelines, Azure Artifacts feeds, and GitHub Releases. Returns `204 No Content` when no matches are found. |
| `GET` | `/packageManifests/{packageIdentifier}` | `Windows-Package-Manager` header (when `CallerHeaderSecret` is set) | Returns full WinGet package manifest with inspected `InstallerSha256`, package metadata, and localhost installer URLs. Supports optional `?Version=` query filter. |

## Streaming Artifact Download Endpoints

All download endpoints support both `GET` and `HEAD`, stream directly from upstream with `Content-Type: application/octet-stream`, and accept either the `Windows-Package-Manager` header or a valid, unexpired, domain-separated HMAC-SHA256 query signature (`?sig=<hex>&exp=<unixSeconds>`) when `CallerHeaderSecret` is configured.

| Method | Route | Provider |
|---|---|---|
| `GET`, `HEAD` | `/artifacts/{packageIdentifier}/{buildId}/{installerKey}` | Azure Pipelines build artifact files and synthesized deterministic `.zip` archives. |
| `GET`, `HEAD` | `/feed-artifacts/{packageIdentifier}/{version}/{installerKey}` | Azure Artifacts feed archives, single extracted files, scoped sub-zips, synthesized `.NET` tool AppHost zips, and transcoded `.tgz` → `.zip` streams. |
| `GET`, `HEAD` | `/nuget-artifacts/{packageIdentifier}/{version}/{installerKey}` | Generic NuGet v3 feed `.nupkg` archives, extracted files, and synthesized `.NET` tool AppHost zips. |
| `GET`, `HEAD` | `/github-artifacts/{packageIdentifier}/{releaseTag}/{installerKey}` | GitHub Releases assets (authenticated via `GitHubTokenProvider` for private repositories). |
