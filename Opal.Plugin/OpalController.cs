using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Opal.Plugin;

[ApiController, Authorize, Route("Opal")]
public sealed class OpalController(IUserManager users, ILibraryManager library, IDtoService dto,
    ITVSeriesManager tv, IUserViewManager views, IPlaylistManager playlists, ChangeJournal journal, PushNotificationService push) : ControllerBase
{
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
    // The fields Opal stores for a list item, so Home and Changes keep full details on demand.
    private static DtoOptions ListOptions => new() { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
        ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds], EnableUserData = true };
    internal static DtoOptions ChangesOptions => ListOptions;
    internal static DtoOptions PersonCreditOptions => new() { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
        ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds, ItemFields.People], EnableUserData = true };
    private static DtoOptions MinimalOptions => new() { Fields = [], EnableUserData = false };
    // Never accept a user ID from the caller, including administrator/API-key callers.
    private User? CurrentUser => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
        ? users.GetUserById(id) : null;

    [HttpGet("Capabilities")]
    public IActionResult Capabilities() => CurrentUser is null ? Unauthorized() : Ok(new
    {
        Version = 1,
        Home = true,
        Changes = true,
        Push = true,
        Collections = true,
        Playlists = true,
        Person = true,
    });

    internal static DtoOptions HomeOptions => ListOptions;

    [HttpGet("Home")]
    public IActionResult Home([FromQuery] int limit = 24)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        limit = Math.Clamp(limit, 1, 50);
        var options = HomeOptions;
        var excluded = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes);
        var resume = library.GetItemsResult(new InternalItemsQuery(user) { Recursive = true, IsResumable = true,
            IncludeItemTypes = Kinds, MediaTypes = [MediaType.Video],
            Limit = limit, IsVirtualItem = false, DtoOptions = options,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)], EnableTotalRecordCount = false });
        var next = tv.GetNextUp(new NextUpQuery { User = user, Limit = limit, EnableTotalRecordCount = false,
            EnableResumable = true }, options);
        List<Tuple<BaseItem, List<BaseItem>>> Latest(BaseItemKind[] kinds, Guid parent) => views.GetLatestItems(new LatestItemsQuery {
            User = user, ParentId = parent, IncludeItemTypes = kinds, Limit = limit, GroupItems = true,
            IsPlayed = user.HidePlayedInLatest ? false : null }, options);
        BaseItemDto[] Dtos(IEnumerable<BaseItem> items) => items.Select(item => dto.GetBaseItemDto(item, options, user)).ToArray();
        BaseItemKind[] showKinds = [BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
        // Ask each TV library separately so Jellyfin groups shows before applying the limit,
        // and one busy library can't crowd out the others.
        var tvLibraries = views.GetUserViews(new UserViewQuery { User = user })
            .Where(view => !excluded.Contains(view.Id)
                && view is IHasCollectionType { CollectionType: null or CollectionType.tvshows or CollectionType.unknown })
            .Select(view => view.Id).ToArray();
        var showGroups = tvLibraries.Length == 0 ? Latest(showKinds, Guid.Empty) : tvLibraries.SelectMany(id => Latest(showKinds, id));
        return Ok(new { ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user),
            LatestMovies = Dtos(Latest([BaseItemKind.Movie], Guid.Empty).Select(Representative).OfType<BaseItem>()),
            LatestShows = Dtos(NewestFirst(showGroups, limit)) });
    }

    /// The item a Latest row shows: the group's show or season when it holds several additions, otherwise the addition itself.
    internal static BaseItem? Representative(Tuple<BaseItem, List<BaseItem>> group) =>
        group.Item2.Count == 0 ? group.Item1
        : group.Item1 is not null && group.Item2.Count > 1 ? group.Item1 : group.Item2[0];

    /// Merges Latest groups from several libraries, newest addition first. Ties keep their response order.
    internal static BaseItem[] NewestFirst(IEnumerable<Tuple<BaseItem, List<BaseItem>>> groups, int limit) => groups
        .Where(group => group.Item2.Count > 0 || group.Item1 is not null)
        .Select(group =>
        {
            var item = Representative(group)!;
            var added = group.Item2.Count > 0 ? group.Item2.Max(addition => addition.DateCreated) : item.DateCreated;
            return (Item: item, Added: added);
        })
        .OrderByDescending(entry => entry.Added)
        .DistinctBy(entry => entry.Item.Id)
        .Take(limit)
        .Select(entry => entry.Item)
        .ToArray();

    [HttpGet("Changes")]
    public IActionResult Changes([FromQuery] string? cursor = null, [FromQuery] int limit = 200)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        // Includes library, rating, tags, unrated and schedule restrictions. Folder events also expire cursors.
        var policy = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(users.GetUserDto(user).Policy))));
        try
        {
            var batch = journal.Read(user.Id, policy, cursor, limit);
            var items = batch.Ids.Length == 0 ? [] : library.GetUserRootFolder().GetItems(new InternalItemsQuery(user) {
                Recursive = true, ItemIds = batch.Ids, IncludeItemTypes = Kinds, DtoOptions = ChangesOptions,
                EnableTotalRecordCount = false }).Items;
            var visible = items.Select(i => i.Id).ToHashSet();
            return Ok(new { batch.Cursor, batch.HasMore, ResetRequired = cursor is null,
                Items = dto.GetBaseItemDtos(items, ChangesOptions, user),
                MetadataChangedIds = batch.MetadataIds.Where(visible.Contains).Select(id => id.ToString("N")).ToArray(),
                RemovedIds = batch.Ids.Where(id => !visible.Contains(id)).Select(id => id.ToString("N")).ToArray(),
                batch.CollectionsChanged,
                batch.PlaylistsChanged });
        }
        catch (CursorExpiredException) { return StatusCode(410); }
    }

    [HttpGet("Collections")]
    public IActionResult Collections()
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var boxes = library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.BoxSet],
            OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending)],
            EnableTotalRecordCount = false,
        }).Items;

        var result = new List<CollectionBundleItem>(boxes.Count);
        var seenBoxes = new HashSet<Guid>();
        foreach (var item in boxes)
        {
            if (item is not BoxSet box || string.IsNullOrEmpty(box.Name) || !seenBoxes.Add(box.Id))
            {
                continue;
            }
            var children = box.GetChildren(user, true, new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                EnableTotalRecordCount = false,
            });
            var seenMembers = new HashSet<Guid>();
            var memberIds = new List<string>(children.Count);
            var seriesIds = new List<string>();
            foreach (var child in children)
            {
                if (child is not (Movie or Series) || !seenMembers.Add(child.Id))
                {
                    continue;
                }
                var childId = FormatId(child.Id);
                memberIds.Add(childId);
                if (child is Series)
                {
                    seriesIds.Add(childId);
                }
            }
            var primaryImageTag = dto.GetBaseItemDto(box, MinimalOptions, user)?.ImageTags?.GetValueOrDefault(ImageType.Primary);
            result.Add(new CollectionBundleItem(
                FormatId(box.Id),
                box.Name,
                primaryImageTag,
                memberIds.ToArray(),
                seriesIds.ToArray()));
        }

        return Ok(new { Collections = result });
    }

    [HttpGet("Playlists")]
    public IActionResult Playlists()
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var userPlaylists = playlists.GetPlaylists(user.Id)
            .Where(playlist => IsVideoPlaylist(playlist) && CanReadPlaylist(playlist, user))
            .ToArray();
        var normalizedByPlaylist = new List<(Playlist Playlist, NormalizedPlaylist Normalized)>(userPlaylists.Length);
        var cacheableItems = new Dictionary<Guid, BaseItem>();
        var referencedSeriesIds = new HashSet<Guid>();

        foreach (var playlist in userPlaylists)
        {
            var entries = playlist.GetManageableItems()
                .Where(entry => entry.Item2.IsVisibleStandalone(user))
                .Select(entry => (EntryId: entry.Item1.ItemId, Item: entry.Item2));
            var normalized = NormalizePlaylistEntries(entries);
            normalizedByPlaylist.Add((playlist, normalized));
            foreach (var item in normalized.CacheableItems)
            {
                cacheableItems.TryAdd(item.Id, item);
            }
            foreach (var seriesId in normalized.ReferencedSeriesIds)
            {
                referencedSeriesIds.Add(seriesId);
            }
        }

        var missingSeriesIds = referencedSeriesIds.Where(id => !cacheableItems.ContainsKey(id)).ToArray();
        if (missingSeriesIds.Length > 0)
        {
            var fetchedSeries = library.GetItemsResult(new InternalItemsQuery(user)
            {
                Recursive = true,
                ItemIds = missingSeriesIds,
                IncludeItemTypes = [BaseItemKind.Series],
                CollapseBoxSetItems = false,
                DtoOptions = ListOptions,
                EnableTotalRecordCount = false,
            }).Items;
            foreach (var series in fetchedSeries)
            {
                if (series.IsVisibleStandalone(user))
                {
                    cacheableItems.TryAdd(series.Id, series);
                }
            }
        }

        var visibleTitleIds = cacheableItems.Keys.Select(FormatId).ToHashSet(StringComparer.Ordinal);
        var bundle = new List<PlaylistBundleItem>(normalizedByPlaylist.Count);
        foreach (var (playlist, normalized) in normalizedByPlaylist)
        {
            var itemIds = normalized.ItemIds.Where(visibleTitleIds.Contains).ToArray();
            var entryIdsByItem = normalized.EntryIdsByItem
                .Where(kv => visibleTitleIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            var primaryImageTag = dto.GetBaseItemDto(playlist, MinimalOptions, user)?.ImageTags?.GetValueOrDefault(ImageType.Primary);
            bundle.Add(new PlaylistBundleItem(
                FormatId(playlist.Id),
                playlist.Name ?? string.Empty,
                playlist.Overview,
                playlist.DateCreated == default ? null : playlist.DateCreated,
                primaryImageTag,
                itemIds,
                entryIdsByItem));
        }

        var itemDtos = cacheableItems.Count == 0
            ? []
            : dto.GetBaseItemDtos(cacheableItems.Values.ToArray(), ListOptions, user);
        return Ok(new { Playlists = bundle, Items = itemDtos });
    }

    [HttpDelete("Playlists/{playlistId:guid}/Items/{itemId:guid}")]
    public async Task<IActionResult> RemovePlaylistItem(Guid playlistId, Guid itemId)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var playlist = playlists.GetPlaylistForUser(playlistId, user.Id);
        if (playlist is null) return NotFound();
        if (!CanEditPlaylist(playlist, user)) return StatusCode(403);

        var entryIds = MatchingPlaylistEntryIds(
            playlist.GetManageableItems()
                .Where(entry => entry.Item2.IsVisibleStandalone(user))
                .Select(entry => (EntryId: entry.Item1.ItemId, Item: entry.Item2)),
            itemId);
        if (entryIds.Length > 0)
        {
            await playlists.RemoveItemFromPlaylistAsync(FormatId(playlistId), entryIds).ConfigureAwait(false);
        }
        return NoContent();
    }

    [HttpGet("Person/{id:guid}")]
    public IActionResult Person(Guid id)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var person = library.GetItemById(id);
        if (person is not MediaBrowser.Controller.Entities.Person || !person.IsVisible(user))
        {
            return NotFound();
        }

        var root = library.GetUserRootFolder();
        var creditOptions = PersonCreditOptions;
        var titles = root.GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            PersonIds = [id],
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            CollapseBoxSetItems = false,
            OrderBy = [(ItemSortBy.ProductionYear, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Descending)],
            DtoOptions = creditOptions,
            EnableTotalRecordCount = false,
        }).Items;

        var episodes = root.GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            PersonIds = [id],
            IncludeItemTypes = [BaseItemKind.Episode],
            EnableTotalRecordCount = false,
        }).Items;
        var episodeCounts = AggregateEpisodeCounts(episodes);

        var titleIds = titles.Select(item => item.Id).ToHashSet();
        var guestSeriesIds = episodeCounts.Keys.Where(seriesId => !titleIds.Contains(seriesId)).ToArray();
        IReadOnlyList<BaseItem> guestSeries = guestSeriesIds.Length == 0
            ? []
            : library.GetItemsResult(new InternalItemsQuery(user)
            {
                Recursive = true,
                ItemIds = guestSeriesIds,
                IncludeItemTypes = [BaseItemKind.Series],
                CollapseBoxSetItems = false,
                DtoOptions = ListOptions,
                EnableTotalRecordCount = false,
            }).Items.Where(item => item.IsVisibleStandalone(user)).ToArray();

        var visibleSeriesIds = titleIds.Concat(guestSeries.Select(item => item.Id)).ToHashSet();
        return Ok(new
        {
            Person = dto.GetBaseItemDto(person, new DtoOptions { EnableUserData = true }, user),
            Credits = dto.GetBaseItemDtos(titles, creditOptions, user),
            EpisodeCountsBySeries = episodeCounts
                .Where(kv => visibleSeriesIds.Contains(kv.Key))
                .ToDictionary(kv => FormatId(kv.Key), kv => kv.Value),
            GuestSeries = guestSeries.Count == 0 ? [] : dto.GetBaseItemDtos(guestSeries, ListOptions, user),
        });
    }

    internal static string FormatId(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    internal static bool IsVideoPlaylist(Playlist playlist) =>
        playlist.PlaylistMediaType != MediaType.Audio && playlist.MediaType != MediaType.Audio;

    internal static bool CanReadPlaylist(Playlist playlist, User user) =>
        playlist.IsVisibleStandalone(user)
        && (playlist.OpenAccess
            || playlist.OwnerUserId == user.Id
            || playlist.Shares.Any(share => share.UserId == user.Id));

    internal static bool CanEditPlaylist(Playlist playlist, User user) =>
        playlist.OwnerUserId == user.Id
        || playlist.Shares.Any(share => share.UserId == user.Id && share.CanEdit);

    internal static NormalizedPlaylist NormalizePlaylistEntries(IEnumerable<(Guid? EntryId, BaseItem Item)> entries)
    {
        var orderedIds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entryIdsByItem = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var cacheable = new List<BaseItem>();
        var cachedIds = new HashSet<Guid>();
        var seriesFromEpisodes = new HashSet<Guid>();

        void Record(string titleId, Guid? entryGuid)
        {
            if (seen.Add(titleId))
            {
                orderedIds.Add(titleId);
            }
            if (entryGuid is { } guid && guid != Guid.Empty)
            {
                var entryId = FormatId(guid);
                if (!entryIdsByItem.TryGetValue(titleId, out var list))
                {
                    list = [];
                    entryIdsByItem[titleId] = list;
                }
                if (!list.Contains(entryId, StringComparer.Ordinal))
                {
                    list.Add(entryId);
                }
            }
        }

        foreach (var (entryId, item) in entries)
        {
            switch (item)
            {
                case Movie or Series:
                    Record(FormatId(item.Id), entryId);
                    if (cachedIds.Add(item.Id))
                    {
                        cacheable.Add(item);
                    }
                    break;
                case Episode episode when episode.SeriesId != Guid.Empty:
                    Record(FormatId(episode.SeriesId), entryId);
                    seriesFromEpisodes.Add(episode.SeriesId);
                    break;
            }
        }

        var referencedSeries = seriesFromEpisodes.Where(id => !cachedIds.Contains(id)).ToArray();
        return new NormalizedPlaylist(
            orderedIds.ToArray(),
            entryIdsByItem.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal),
            cacheable,
            referencedSeries);
    }

    internal static string[] MatchingPlaylistEntryIds(IEnumerable<(Guid? EntryId, BaseItem Item)> entries, Guid targetItemId)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (entryId, item) in entries)
        {
            if (entryId is not { } guid || guid == Guid.Empty) continue;
            var matches = item.Id == targetItemId || (item is Episode ep && ep.SeriesId == targetItemId);
            if (!matches) continue;
            var formatted = FormatId(guid);
            if (seen.Add(formatted))
            {
                result.Add(formatted);
            }
        }
        return result.ToArray();
    }

    internal static Dictionary<Guid, int> AggregateEpisodeCounts(IEnumerable<BaseItem> episodes)
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var item in episodes)
        {
            if (item is Episode episode && episode.SeriesId != Guid.Empty)
            {
                counts[episode.SeriesId] = counts.GetValueOrDefault(episode.SeriesId) + 1;
            }
        }
        return counts;
    }

    internal sealed record CollectionBundleItem(
        string Id,
        string Name,
        string? PrimaryImageTag,
        string[] MemberIds,
        string[] SeriesIds);

    internal sealed record PlaylistBundleItem(
        string Id,
        string Name,
        string? Overview,
        DateTime? DateCreated,
        string? PrimaryImageTag,
        string[] ItemIds,
        Dictionary<string, string[]> EntryIdsByItem);

    internal sealed record NormalizedPlaylist(
        string[] ItemIds,
        Dictionary<string, string[]> EntryIdsByItem,
        List<BaseItem> CacheableItems,
        Guid[] ReferencedSeriesIds);

    [HttpPost("Push/Register")]
    public IActionResult RegisterPush([FromBody] PushRegistrationRequest? request)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        return push.Register(user.Id, request, out var error) switch
        {
            PushMutationStatus.Ok => Ok(new { Registered = true }),
            PushMutationStatus.InvalidInput => BadRequest(new { Error = error }),
            _ => StatusCode(500, new { Error = error }),
        };
    }

    [HttpDelete("Push/Register")]
    public IActionResult UnregisterPush([FromQuery] string? deviceId)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (string.IsNullOrWhiteSpace(deviceId)) return BadRequest(new { Error = "deviceId is required." });
        return push.TryUnregister(user.Id, deviceId, out var removed, out var error) switch
        {
            PushMutationStatus.Ok => Ok(new { Removed = removed }),
            PushMutationStatus.InvalidInput => BadRequest(new { Error = error }),
            _ => StatusCode(500, new { Error = error }),
        };
    }

    [HttpPost("Push/Test")]
    public async Task<IActionResult> TestPush([FromQuery] string? deviceId = null, CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var (sent, failed) = await push.SendTestAsync(user.Id, deviceId, cancellationToken).ConfigureAwait(false);
        return Ok(new { Sent = sent, Failed = failed });
    }
}
