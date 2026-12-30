# Opal Companion protocol

## Protocol v1

All endpoints require the normal Jellyfin authenticated **user** session. The user comes from the authenticated principal; callers cannot supply another user ID. Administrative API keys without a user are rejected.

* `GET /Opal/Capabilities` → `Version`, `Home`, `Changes`, `Push`, `Reconcile`, `Inventory`, `VisualHints`.
* `GET /Opal/Home?limit=24` → `ContinueWatching`, `NextUp`, `LatestMovies`, `LatestShows`, and optional `VisualHints` keyed by item ID (`LogoTag`, `LogoTrim: { X, Y, W, H }`, `BackdropTag`, `HeroEdgeColour: { R, G, B }`), each containing Jellyfin item DTOs. Limits are independent and capped at 50. Jellyfin's own Next Up and grouped latest algorithms are used.
* `GET /Opal/Changes?cursor=…&limit=200` → `Cursor`, `HasMore`, `ResetRequired`, `Items`, `MetadataChangedIds`, `RemovedIds`, and optional `DateLastSavedTicksById`. Each page examines at most 200 journal entries, coalesces repeated IDs and resolves current item data through the user's authorised root. Items carry `Overview`, `Genres`, `DateCreated`, `Studios`, `OriginalTitle`, `ProviderIds` and user data; clients load full details separately. Items that disappeared or became inaccessible are tombstones. Watch-state events are user-specific, including affected season/show summaries. `MetadataChangedIds` lists the items in `Items` whose metadata changed; the rest changed only the user's watch state.
* `GET /Opal/Reconcile` → `Cursor`, `BucketScheme` (`kind-hex1-v1`), `Buckets` (`[{ Key, Count, Hash }]`). Captures a live `ChangeJournal` cursor before reading items and returns deterministic 128-bit SHA-256 hashes over sorted `(Id, DateLastSavedTicks, UserDataHash)` rows partitioned into up to 64 buckets (`{Kind}:{hexNibble}`). Calling `GET /Opal/Reconcile?buckets=Movie:0,Episode:f` (up to 16 keys) returns compact item DTOs (with `DateLastSavedTicks`) for only those buckets.
* `GET /Opal/Inventory?afterKind=…&afterId=…&limit=500` → `Cursor` (captured atomically on page 1 before reading items), `Items` (compact DTOs with `DateLastSavedTicks`, stripping unused episode bloat), `HasMore`, `NextAfterKind`, `NextAfterId`, and page-1 `TotalTitles` / `TotalEpisodes`. Paginates deterministically by `(Kind, Id)` in order `Movie`, `Series`, `Season`, `Episode` so titles unlock before episodes finish.
* **Visual & playback hints:** `VisualHints` are computed lazily on demand via Jellyfin's `IImageProcessor` (never via a background scanner) and cached in a bounded LRU/file keyed strictly by `(ItemId, ImageType, ImageTag)`. Inline playback startup hints (`MediaSegments` for Intro/Outro/Recap and `Trickplay` manifests) degrade gracefully to `null` when unavailable.
* `POST /Opal/Push/Register` → registers or updates the calling user's device push channel (`DeviceId`, `ChannelId`, `WebhookSecret`, `NewEpisodes`, `NewMovies`, `NewShows`, `EpisodesScope`).
* `DELETE /Opal/Push/Register?deviceId=…` → removes the calling user's device registration.
* `POST /Opal/Push/Test` → sends a test notification through the push relay for the calling user's registered channel(s).

Home rows carry `Overview`, `Genres`, `DateCreated`, `Studios`, `OriginalTitle`, `ProviderIds` and user data. `LatestShows` is requested per TV or mixed-content library, so Jellyfin groups each library's shows before applying the limit, then merged newest addition first.

For push delivery, the plugin posts arrival batches exclusively to Opal's fixed HTTPS relay endpoint (`https://opal-push-relay.sajadxabedi.workers.dev`); callers never supply arbitrary outbound URLs. Events wait briefly (and hold up to a bounded metadata timeout when titles, episode numbers, or movie artwork are still populating) so metadata finishes populating and multi-episode imports arrive as a single notification, carrying concise overview/runtime metadata when available, with bounded retries on transient relay errors. Events are filtered strictly through the user's authorised library folders, standalone item visibility, parental schedule, and watch/favourite history. Registration and removal persist atomically before acknowledging success.

Omitting the cursor returns an empty bootstrap page with `ResetRequired=true` and a cursor captured **before** an authorised standard catalogue inventory. After inventory, replay from that cursor to catch concurrent changes. Never replace a local inventory from an incomplete page. Clients commit each page and its new cursor atomically; replay is safe.

Cursors are HMAC-protected and bound to the user, policy and server epoch. HTTP 410 requires a new bootstrap and inventory. Policy changes (libraries, ratings, tags, unrated content or schedules), folder changes, retention expiry and server/plugin restarts invalidate cursors. Restart expiry is deliberate: events while the plugin was stopped cannot be observed. Each paginated batch has a fixed upper bound, so continuous playback updates cannot prevent completion.

The journal appends compact IDs to Jellyfin's data directory, retains roughly 10,000 events and compacts after another 1,000. It keeps no media files or per-user catalogue copies. There are no timers, library scans, transcoding requests or loopback HTTP requests. A folder change conservatively requests reconciliation instead of enumerating every affected descendant. Disk errors disable feed reads and leave standard Jellyfin available.

## Client behaviour

Opal reads its local library first and refreshes in the background, using the plugin when `Capabilities` reports it. Clients of this protocol should:

- Fall back to standard Jellyfin sync when the plugin is absent, reports an unsupported `Version`, or a request fails. Authentication failures are handled like any other Jellyfin request.
- Advance the stored cursor only after a page has been applied. A failed request leaves the last committed cursor in place.
- Treat removed or inaccessible items like deletions in standard sync, and keep pending local changes for content the user can still access.
- On `ResetRequired` or HTTP 410, run a standard inventory and replay from the new cursor, without discarding pending local changes.

The endpoints follow the [Jellyfin 12.0 server source](https://github.com/jellyfin/jellyfin/tree/v12.0).
