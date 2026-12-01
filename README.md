# Opal Jellyfin Companion

**Faster library syncing for Opal.**

Browse locally on Apple TV, iPhone and iPad, with resumable library updates from Jellyfin.

Visual identity work is tracked in [TODO.md](TODO.md).

Optional companion for Opal on Apple TV, iPhone and iPad. Targets **Jellyfin 10.11.11 / .NET 9**. Earlier Jellyfin versions continue to work with Opal's standard sync; this binary is not intended for 10.10.

## Build and install

```sh
dotnet build Opal.Plugin -c Release
dotnet test Opal.Plugin.Tests
```

Copy `Opal.Plugin/bin/Release/net9.0/Opal.Plugin.dll` into an `Opal` directory under Jellyfin's plugin directory and restart Jellyfin. Do not copy Jellyfin's dependency assemblies. No configuration, credentials or client setup is needed. Removing the plugin restores standard sync automatically.

Upgrading from a build named Chroma: delete the old `Chroma` plugin directory before adding `Opal`. The plugin ID is unchanged, so Jellyfin treats it as the same plugin; two copies must not be installed at once.

## Protocol v1

All endpoints require the normal Jellyfin authenticated **user** session. The user comes from the authenticated principal; callers cannot supply another user ID. Administrative API keys without a user are rejected.

Endpoints live under `/Opal`. The same endpoints are also served under the legacy `/Chroma` prefix so Opal builds released before the rename keep working; keep both until no supported app build uses `/Chroma`.

* `GET /Opal/Capabilities` → `Version`, `Home`, `Changes`.
* `GET /Opal/Home?limit=24` → `ContinueWatching`, `NextUp`, `LatestMovies`, `LatestShows`, each containing Jellyfin item DTOs. Limits are independent and capped at 50. Jellyfin's own Next Up and grouped latest algorithms are used.
* `GET /Opal/Changes?cursor=…&limit=200` → `Cursor`, `HasMore`, `ResetRequired`, `Items`, `RemovedIds`. Each page examines at most 200 journal entries, coalesces repeated IDs and resolves current item data through the user's authorised root. Items that disappeared or became inaccessible are tombstones. Watch-state events are user-specific, including affected season/show summaries.

Omitting the cursor returns an empty bootstrap page with `ResetRequired=true` and a cursor captured **before** an authorised standard catalogue inventory. After inventory, replay from that cursor to catch concurrent changes. Never replace a local inventory from an incomplete page. Clients commit each page and its new cursor atomically; replay is safe.

Cursors are HMAC-protected and bound to the user, policy and server epoch. HTTP 410 requires a new bootstrap and inventory. Policy changes (libraries, ratings, tags, unrated content or schedules), folder changes, retention expiry and server/plugin restarts invalidate cursors. Restart expiry is deliberate: events while the plugin was stopped cannot be observed. Each paginated batch has a fixed upper bound, so continuous playback updates cannot prevent completion.

The journal appends compact IDs to Jellyfin's data directory, retains roughly 10,000 events and compacts after another 1,000. It keeps no media files or per-user catalogue copies. There are no timers, library scans, transcoding requests or loopback HTTP requests. A folder change conservatively requests reconciliation instead of enumerating every affected descendant on the Pi. Disk errors disable feed reads and leave standard Jellyfin available.

## Opal integration

The companion client is implemented in [Opal’s shared JellyfinKit package](https://github.com/applifted/opal/tree/main/Packages/JellyfinKit), used by all three device families. The server plugin lives in [applifted/opal-jellyfin-plugin](https://github.com/applifted/opal-jellyfin-plugin). Browsing still reads the local database immediately. Capability probing and refresh happen in the existing sync pipeline. Unsupported versions, absent endpoints and plugin failures silently fall back to standard sync; authentication failures retain existing session handling.

`SyncRecord.companionCursor` lives in the existing server/user-scoped SwiftData database. Page application uses the existing metadata merge, shelf reconciliation and removal rules, preserving optimistic edits and the durable action queue for accessible content. Revoked/deleted content follows existing removal semantics. Failed page requests do not advance the cursor; if standard fallback also fails, the last committed cursor survives. Reset does not clear the whole database or action queue.

Mock mode can exercise the companion with `MockServer(companionEnabled: true)`; the default remains the standard Jellyfin fixture. Tests use fixtures only, never a real Jellyfin server.

API integration follows the [Jellyfin 10.11.11 server source](https://github.com/jellyfin/jellyfin/tree/v10.11.11). Server integration and Raspberry Pi performance still require validation on a disposable Jellyfin instance before release; no production server was contacted during development.
