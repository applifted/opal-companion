# Opal Companion protocol

## Protocol v1

All endpoints require the normal Jellyfin authenticated **user** session. The user comes from the authenticated principal; callers cannot supply another user ID. Administrative API keys without a user are rejected.

* `GET /Opal/Capabilities` → `Version`, `Home`, `Changes`, `Push`, `Detail`, `Hydrate`, `Collections`, `Playlists`, `Person`.
* `GET /Opal/Home?limit=24` → `ContinueWatching`, `NextUp`, `ParentSeries`, `LatestMovies`, `LatestShows`, each containing Jellyfin item DTOs. Limits are independent and capped at 50. Jellyfin's own Next Up and grouped latest algorithms are used, and `ParentSeries` returns deduplicated authorised series DTOs referenced by `ContinueWatching` and `NextUp` episodes.
* `GET /Opal/Changes?cursor=…&limit=200` → `Cursor`, `HasMore`, `ResetRequired`, `Items`, `MetadataChangedIds`, `RemovedIds`, `CollectionsChanged`, `PlaylistsChanged`. Each page examines at most 200 journal entries, coalesces repeated IDs and resolves current item data through the user's authorised root. Items carry `Overview`, `Genres`, `DateCreated`, `Studios`, `OriginalTitle`, `RemoteTrailers`, `ProviderIds` and user data; clients load full details separately. Items that disappeared or became inaccessible are tombstones. Watch-state events are user-specific, including affected season/show summaries. `MetadataChangedIds` lists the items in `Items` whose metadata changed; the rest changed only the user's watch state. `CollectionsChanged` and `PlaylistsChanged` signal `BoxSet` and `Playlist` mutations without polluting `Items` or expiring cursors.
* `GET /Opal/Detail/{id}?seasonId=…&includeSimilar=false&limit=12` → `Item`, `OpenedEpisode`, `Seasons`, `Episodes`, `SelectedSeasonId`, `ActionEpisodeId`, `Similar` (optional, capped at 24), `LocalTrailers`, `SpecialFeatures`. When `{id}` is an episode, `Item` is the authorised parent series and `OpenedEpisode` is the full episode DTO. Episodes use tiered fields (lightweight inventory across all seasons, summaries and `MediaSources` on the selected season, and full detail on the action/opened episode). `LocalTrailers` and `SpecialFeatures` are keyed by item or season ID and queried only when the server's counts are greater than zero. Responses include a strong `ETag` derived from item/child `DateLastSaved` and user data, and honour `If-None-Match` with `304 Not Modified`.
* `POST /Opal/Hydrate` → accepts `{ ItemIds }` (1–32 unique GUIDs) and returns compact authorised `{ Movies, Shows }` payloads (`People`, `MediaSources`, `RemoteTrailers`, `ProviderIds`, clip counts for movies; `People`, `RemoteTrailers`, `ProviderIds`, clip counts, thin `Seasons` with trailers/counts, and the user's action episode plus up to 3 subsequent file-backed episodes with `Overview` and `MediaSources` for shows).
* `GET /Opal/Collections` → `Collections`, each `{ Id, Name, PrimaryImageTag, MemberIds, SeriesIds }` for all authorised `BoxSet` collections, with members filtered through the calling user's permissions in-process.
* `GET /Opal/Playlists` → `Playlists` (`{ Id, Name, Overview, DateCreated, PrimaryImageTag, ItemIds, EntryIdsByItem }`) and `Items` (referenced movie and series DTOs with list fields) for all authorised video playlists, already collapsed to movie and TV show IDs in first-seen order.
* `DELETE /Opal/Playlists/{playlistId}/Items/{itemId}` → atomically removes all expanded episode entries (or direct movie/show entries) for `itemId` from an editable playlist in a single request.
* `GET /Opal/Person/{id}` → `Person` (bio DTO), `Credits` (authorised movie and series DTOs including `People` for character/role), `EpisodeCountsBySeries` (`{ SeriesId: EpisodeCount }`), and `GuestSeries` (authorised series DTOs for episode-only guest appearances).
* `POST /Opal/Push/Register` → registers or updates the calling user's device push channel (`DeviceId`, `ChannelId`, `WebhookSecret`, `NewEpisodes`, `NewMovies`, `NewShows`, `EpisodesScope`).
* `DELETE /Opal/Push/Register?deviceId=…` → removes the calling user's device registration.
* `POST /Opal/Push/Test` → sends a test notification through the push relay for the calling user's registered channel(s).

Home rows carry `Overview`, `Genres`, `DateCreated`, `Studios`, `OriginalTitle`, `RemoteTrailers`, `ProviderIds` and user data. `LatestShows` is requested per TV or mixed-content library, so Jellyfin groups each library's shows before applying the limit, then merged newest addition first.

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
