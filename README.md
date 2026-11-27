# Chroma Jellyfin Companion

**Faster library syncing for Chroma.**

Browse locally on Apple TV, iPhone and iPad, with resumable library updates from Jellyfin.

Visual identity work is tracked in [TODO.md](TODO.md).

Optional companion for Chroma on Apple TV, iPhone and iPad. Targets **Jellyfin 12.4.0 / .NET 10**. Earlier Jellyfin versions continue to work with Chroma's standard sync.

## Build and install

```sh
dotnet build Chroma.Plugin -c Release
dotnet test Chroma.Plugin.Tests
```

### Option A: Manual install (works while this repository is private)

Run `./scripts/package-plugin.sh 1.1.0.0`, unzip `dist/chroma-companion_1.1.0.0.zip` into a `Chroma` directory under Jellyfin's plugin directory (`Chroma.Plugin.dll` plus its bundled `YoutubeExplode`/`AngleSharp` dependencies — never Jellyfin's own assemblies), and restart Jellyfin.

### Option B: Jellyfin Plugin Repository (requires this repository to be public)

Jellyfin fetches plugin repository manifests and release `.zip` files without GitHub authentication, so `applifted/chroma-jellyfin-plugin` must be **public** to install via **Dashboard → Plugins → Repositories**.

1. Build the release archive and print its MD5 checksum:
   ```sh
   ./scripts/package-plugin.sh 1.1.0.0
   ```
2. Update `checksum` in `manifest.json`, commit/push, and attach `dist/chroma-companion_1.1.0.0.zip` to a matching GitHub Release (`v1.1.0`).
3. Add `https://raw.githubusercontent.com/applifted/chroma-jellyfin-plugin/main/manifest.json` under **Dashboard → Plugins → Repositories** in Jellyfin.

No extra plugins, Python, `yt-dlp`, or client credentials are required. Trailers work out of the box using Jellyfin's built-in `ffmpeg` and a hybrid resolver: a fast built-in C# YouTube resolver (`YoutubeExplode`) first, with automatic fallback to standalone `yt-dlp` + `deno` (auto-downloaded and SHA-256 verified into Jellyfin's `chroma-tools/` directory only if needed). Removing the plugin restores standard sync and fallback trailer handling automatically.

## Protocol v1

All endpoints require the normal Jellyfin authenticated **user** session. The user comes from the authenticated principal; callers cannot supply another user ID. Administrative API keys without a user are rejected.

* `GET /Chroma/Capabilities` → `Version`, `Home`, `Changes`, `Trailers`. `Trailers` is `true` when trailers are enabled in plugin settings and `ffmpeg` (Jellyfin's built-in encoder) is available.
* `GET /Chroma/Home?limit=24` → `ContinueWatching`, `NextUp`, `LatestMovies`, `LatestShows`, each containing Jellyfin item DTOs. Limits are independent and capped at 50. Jellyfin's own Next Up and grouped latest algorithms are used.
* `GET /Chroma/Changes?cursor=…&limit=200` → `Cursor`, `HasMore`, `ResetRequired`, `Items`, `RemovedIds`. Each page examines at most 200 journal entries, coalesces repeated IDs and resolves current item data through the user's authorised root. Items that disappeared or became inaccessible are tombstones. Watch-state events are user-specific, including affected season/show summaries.
* `GET /Chroma/Trailers/{itemId}/Stream?index=0` → Authenticated MP4 stream for the authorised Movie, Series or Season item's `RemoteTrailers[index]`. Serves cached trailers directly with HTTP Range support; on a cache miss, resolves streams via the built-in C# resolver (automatically falling back to host or auto-managed `yt-dlp` + `deno` if needed), remuxes with `ffmpeg -c copy` into fragmented MP4 (`frag_keyframe+empty_moov+default_base_moof`), and streams live while writing to a bounded LRU disk cache (`chroma-trailers/`, default 2 GB, configurable in Jellyfin's plugin settings). Concurrent callers for the same trailer coalesce onto a single pipeline.
* `POST /Chroma/Trailers/{itemId}/Prewarm?index=0` → Optionally warms a remote trailer into the server cache in the background (capped at 2 concurrent pre-warms). Returns `200` with `{ "Cached": true }` if already cached, or `202` with `{ "Cached": false }` when warming starts.

Omitting the cursor returns an empty bootstrap page with `ResetRequired=true` and a cursor captured **before** an authorised standard catalogue inventory. After inventory, replay from that cursor to catch concurrent changes. Never replace a local inventory from an incomplete page. Clients commit each page and its new cursor atomically; replay is safe.

Cursors are HMAC-protected and bound to the user, policy and server epoch. HTTP 410 requires a new bootstrap and inventory. Policy changes (libraries, ratings, tags, unrated content or schedules), folder changes, retention expiry and server/plugin restarts invalidate cursors. Restart expiry is deliberate: events while the plugin was stopped cannot be observed. Each paginated batch has a fixed upper bound, so continuous playback updates cannot prevent completion.

The journal appends compact IDs to Jellyfin's data directory, retains roughly 10,000 events and compacts after another 1,000. It keeps no media files or per-user catalogue copies. There are no timers, library scans, transcoding requests or loopback HTTP requests. A folder change conservatively requests reconciliation instead of enumerating every affected descendant on the Pi. Disk errors disable feed reads and leave standard Jellyfin available.

## Chroma integration

The companion client is implemented in [Chroma’s shared JellyfinKit package](https://github.com/applifted/chroma-tv/tree/main/Packages/JellyfinKit), used by all three device families. The server plugin lives in [applifted/chroma-jellyfin-plugin](https://github.com/applifted/chroma-jellyfin-plugin). Browsing still reads the local database immediately. Capability probing and refresh happen in the existing sync pipeline. Unsupported versions, absent endpoints and plugin failures silently fall back to standard sync; authentication failures retain existing session handling.

`SyncRecord.companionCursor` lives in the existing server/user-scoped SwiftData database. Page application uses the existing metadata merge, shelf reconciliation and removal rules, preserving optimistic edits and the durable action queue for accessible content. Revoked/deleted content follows existing removal semantics. Failed page requests do not advance the cursor; if standard fallback also fails, the last committed cursor survives. Reset does not clear the whole database or action queue.

Mock mode can exercise the companion with `MockServer(companionEnabled: true)`; the default remains the standard Jellyfin fixture. Tests use fixtures only, never a real Jellyfin server.

API integration targets Jellyfin 12.4.0 (.NET 10).
