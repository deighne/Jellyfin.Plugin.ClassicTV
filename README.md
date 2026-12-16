# Jellyfin.Plugin.ClassicTV

The schedule engine plugin for **[Classic TV](https://github.com/deighne/ClassicTV)** — turns your Jellyfin media library into 24/7, wall-clock-synchronized broadcast television channels for Kodi/CRT, Roku, iOS/tvOS, and Web clients.

---

## Features

- **Deterministic 24/7 Schedule Engine** — Full-catalog round-robin rotation anchored to a fixed timestamp (`startAnchor`), so tuning in drops viewers mid-episode like real cable/OTA TV.
- **48-Hour Schedule Cache & Startup Duration Refresh** — Precomputes upcoming slots and resolves episode runtimes from Jellyfin's `ILibraryManager` on startup and daily schedule.
- **Dashboard Channel Editor** — Built-in Jellyfin Dashboard configuration page to create channels, arrange time-of-day blocks, pick TV series and movies, and set channel numbers/weights.
- **Mirror Channels** — Follow another Jellyfin user's live playback session on a dedicated channel (`mirrorUser`).
- **Pre-Rendered Guide Channel Support** — In-plugin `GuideRenderWorker` renders 90-second scrolling TV Guide chunks (Channel 1) via `ffmpeg`, paired with a byte-range MP4 streaming endpoint (`/ClassicTV/guide/stream/{chunkId}`) and timestamp-aware schedule queries (`?t=`).
- **Missing-Item Pruning** — Automatically skips deleted or missing library items so channels never stall.

---

## Compatibility

| Plugin Version | Jellyfin Server | Target Framework |
|---|---|---|
| `12.0.0.x` | Jellyfin 12.x | `net10.0` |
| `10.11.0.x` | Jellyfin 10.11.x | `net9.0` |

---

## Installation

### Option 1: Jellyfin Plugin Repository (Recommended)

1. In Jellyfin, go to **Dashboard → Plugins → Repositories → Add**.
2. Set **Repository Name** to `Classic TV` and **Repository URL** to your `manifest.json` URL (for example, `https://raw.githubusercontent.com/deighne/ClassicTV/main/web/plugins/manifest.json` or your self-hosted `/plugins/manifest.json`).
3. Open **Catalog**, find **ClassicTV**, click **Install**, and restart Jellyfin.

### Option 2: Manual / Release Zip Install

1. Download `classictv_<version>.zip` from [GitHub Releases](https://github.com/deighne/Jellyfin.Plugin.ClassicTV/releases) (or build from source below).
2. Extract it into `<jellyfin-data>/plugins/ClassicTV_<version>/`:
   - **macOS:** `~/Library/Application Support/jellyfin/plugins/ClassicTV_<version>/`
   - **Linux:** `/var/lib/jellyfin/plugins/ClassicTV_<version>/` (or `/config/plugins/ClassicTV_<version>/` in Docker)
   > **Important:** Keep only **one** `ClassicTV_*` folder in `plugins/` at a time.
3. Restart Jellyfin and verify the plugin loaded:
   ```bash
   curl -s http://localhost:8096/ClassicTV/channels
   # Expect: [] (empty JSON array until you create your first channel)
   ```

---

## First-Time Setup (After Installing)

1. **Create your first channel:** Open **Dashboard → Plugins → ClassicTV** in Jellyfin to open the built-in Channel Editor (or use `/manage/` in the Classic TV web UI). Add a channel, assign a channel number (`1`–`999`), and pick TV series or movies from your library.
2. **Wait for duration caching:** On startup (and daily at 03:00), `RefreshDurationsTask` caches episode runtimes from `ILibraryManager`. You can also trigger **ClassicTV → Refresh Episode Durations** immediately under **Dashboard → Scheduled Tasks**.
3. **Optional — Channel 1 Pre-Rendered Guide:** Ensure `ffmpeg` is installed and on Jellyfin's `PATH`, then add a guide channel (`id: "guide"`, `number: 1`). `GuideRenderWorker` will automatically render and serve scrolling guide chunks.
4. **Optional — Reverse Proxy & Clients:** Connect the [Classic TV](https://github.com/deighne/ClassicTV) web dashboard, Kodi addon, Roku, Tizen, or Apple apps to your Jellyfin server URL.

---

## Building from Source

Requires the .NET 10 SDK (or .NET 11 SDK with `DOTNET_ROLL_FORWARD=Major`) and [`jprm`](https://github.com/jellyfin/jellyfin-plugin-repo-manifest) for packaging plugin zips.

```bash
# Run unit tests
dotnet test --configuration Release
# If using .NET 11 SDK:
DOTNET_ROLL_FORWARD=Major dotnet test --configuration Release

# Build release zip
mkdir -p artifacts
jprm plugin build "Jellyfin.Plugin.ClassicTV/" --output=./artifacts \
  --dotnet-configuration Release --dotnet-framework net10.0 --version 12.0.0.17
python3 scripts/patch_meta.py artifacts/classictv_12.0.0.17.zip
```

---

## REST API Endpoints

| Method | Route | Auth | Description |
|---|---|---|---|
| `GET` | `/ClassicTV/channels` | Anonymous (LAN) | List enabled channels (number, name, flags) |
| `GET` | `/ClassicTV/channel/{id}` | Anonymous (LAN) | Current + next item, offset, and stream metadata (optional `?t=<unix>`) |
| `GET` | `/ClassicTV/guide/stream/{chunkId}` | Anonymous (LAN) | Byte-range MP4 stream for pre-rendered Channel 1 guide chunks |
| `GET`/`PUT` | `/ClassicTV/manage/channels` | Admin (`RequiresElevation`) | Admin channel configuration CRUD |
| `GET` | `/ClassicTV/manage/library/series` | Admin (`RequiresElevation`) | List TV series for channel picker |
| `GET` | `/ClassicTV/manage/library/movies` | Admin (`RequiresElevation`) | List movies for channel picker |

---

## License

MIT — see [`LICENSE`](LICENSE).
