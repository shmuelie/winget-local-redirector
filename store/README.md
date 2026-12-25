# Microsoft Store Listing Assets & Metadata

This directory is the single source of truth for everything submitted for the **Local Redirector for WinGet** (`wlr`, Store ID `9PPSMF6G2GCF`) listing in Microsoft Partner Center.

## Contents

| Path | Purpose |
|------|---------|
| `listing.json` | Canonical Partner Center metadata: product identity alignment, app properties, certification notes, `en-US` Store copy, features, keywords, hardware notes, visual asset inventory, and trailer metadata |
| `listing.schema.json` | Draft 2020-12 JSON Schema for `listing.json` |
| `privacy-policy.txt` | Plain-text mirror of the public Privacy Policy (`PRIVACY.md`) |
| `assets/` | Partner Center Store logos and promotional artwork (`Icon` 300x300, `StoreLogo9x16` 1440x2160, `StoreLogoSquare` 1080x1080, text-free `PromotionalArt16x9` 1920x1080, `SquareIcon358X358` 358x358, text-free `BackgroundImage1000X800` 1000x800, and `PromotionalArtwork414X180` 414x180) |
| `screenshots/` | 6 clean desktop screenshots (1920x1080 PNG) |
| `trailers/` | Partner Center-compliant 1920x1080 H.264 High Profile / AAC-LC stereo trailer, 1920x1080 PNG thumbnail, and WebVTT captions |
| `release-notes/` | Per-release plain-text "What's new" notes (`vX.Y.Z.txt`, <= 1500 characters) shared verbatim with GitHub Releases |

## Scripts

```powershell
# Regenerate MSIX package icons (packaging/Assets + app.ico) and Store artwork (store/assets/)
pwsh .\scripts\New-StoreAssets.ps1

# Regenerate the 6 clean 1920x1080 desktop screenshots (store/screenshots/)
pwsh .\scripts\New-StoreScreenshots.ps1

# Regenerate the Partner Center MP4 trailer, thumbnail, and WebVTT captions (requires ffmpeg)
pwsh .\scripts\New-StoreTrailers.ps1

# Draft plain-text "What's new" release notes from CHANGELOG.md
pwsh .\scripts\New-StoreReleaseNotes.ps1

# Validate all Partner Center text limits, dimensions, MP4/VTT specs, and manifest alignment
pwsh .\scripts\Test-StoreListing.ps1

# Run validator policy regression self-tests
pwsh .\scripts\Test-StoreListing.ps1 -SelfTest

# Build an incremental delta submission bundle (only items changed since baseline)
pwsh .\scripts\Build-StoreSubmissionBundle.ps1

# Build a delta bundle against a specific prior release ZIP or listing-state.json
pwsh .\scripts\Build-StoreSubmissionBundle.ps1 -PreviousStatePath .\winget-local-redirector-v0.7.0-store-listing.zip

# Force a full baseline bundle containing every asset and field
pwsh .\scripts\Build-StoreSubmissionBundle.ps1 -Full

# Run bundler delta/full self-tests
pwsh .\scripts\Build-StoreSubmissionBundle.ps1 -SelfTest

# Run offline tests for the direct Partner Center Submission API client
node --test scripts/Ci/Submit-MicrosoftStore.test.mjs
```

## Outputs for Manual & Automated Submission

`scripts/Build-StoreSubmissionBundle.ps1` produces `artifacts/store-listing/winget-local-redirector-v<version>-store-listing.zip` (or the path passed to `-OutputPath`). By default, each run compares against `-PreviousStatePath` (a prior `*-store-listing.zip` or `listing-state.json`) or `artifacts/store-listing/last-listing-state.json` from the previous local run so **only changed fields and binary assets are packaged**:

- `listing-state.json` -- Complete canonical cross-PowerShell SHA-256 snapshot of all listing fields and source assets.
- `changes.json` -- Structured diff summary (`mode`, `baselineVersion`, `hasChanges`, added/updated/removed fields & media, and unchanged counts).
- `partner-center-guide.md` -- Copy-paste worksheet showing only the sections and assets changed since the baseline (or everything in `-Full` mode).
- `bundle-manifest.json` -- SHA-256 checksums of every file included in the ZIP.
- **Included only when changed (or `-Full`)**: `submission-api.json` (true delta Submission API patch with `PendingUpload`/`Uploaded`/`PendingDelete` statuses), `properties.json`, `release-notes.txt`, `privacy-policy.txt`, and only added/modified files under `assets/`, `screenshots/`, and `trailers/`.
