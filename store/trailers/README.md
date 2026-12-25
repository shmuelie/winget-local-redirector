# Microsoft Store Trailers

Product trailer for the Local Redirector for WinGet [Microsoft Store listing](https://apps.microsoft.com/detail/9PPSMF6G2GCF), encoded to Microsoft Store Partner Center MP4 specifications:

- **Video**: 1920x1080 progressive H.264 (`avc1`), High Profile Level 4.1, `yuv420p`, 30 fps, closed GOP = 15 (half frame rate), 2 consecutive B-frames (`b-pyramid=none`), CABAC
- **Container**: MP4 with Fast Start (`moov` atom before `mdat`) and no edit lists
- **Audio**: AAC-LC stereo, 48 kHz, 384 kbps
- **Thumbnail**: Distinct 1920x1080 PNG
- **Closed captions**: Synchronized WebVTT (`.vtt`)

| Trailer | Thumbnail | Captions | Covers |
|---------|-----------|----------|--------|
| `01-wlr-overview.mp4` | `01-wlr-overview-thumbnail.png` | `01-wlr-overview.en-US.vtt` | Tray/CLI source setup, Azure Pipelines `winget install`, Azure Artifacts feeds, GitHub Releases, DSC v3, and `appsettings.json` schema IntelliSense |

Regenerate with `pwsh .\scripts\New-StoreTrailers.ps1` (requires `ffmpeg` on `PATH`).
Note: Partner Center requires the 16:9 Super Hero Art image (`store/assets/super-hero-1920x1080.png`) for trailers to display at the top of the Store listing.
