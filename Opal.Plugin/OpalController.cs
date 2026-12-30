using Jellyfin.Data;

using MediaBrowser.Controller.TV;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Opal.Plugin;

[ApiController, Authorize, Route("Opal")]
public sealed class OpalController(IUserManager users, ILibraryManager library, IDtoService dto,
    ITVSeriesManager tv, IUserViewManager views, IUserDataManager userData, ChangeJournal journal,
    PushNotificationService push, VisualHintsService? visualHints = null, PlaybackHintsService? playbackHints = null) : ControllerBase
{
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
    // The fields Opal stores for a list item, so Home and Changes keep full details on demand.
    private static DtoOptions ListOptions => new() { Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
        ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds], EnableUserData = true };
    internal static DtoOptions ChangesOptions => ListOptions;
    // Never accept a user ID from the caller, including administrator/API-key callers.
    private User? CurrentUser => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
        ? users.GetUserById(id) : null;

    internal Func<InternalItemsQuery, IReadOnlyList<BaseItem>>? QueryItemsOverride { get; init; }

    private IReadOnlyList<BaseItem> QueryUserRootItems(InternalItemsQuery query) =>
        QueryItemsOverride is not null
            ? QueryItemsOverride(query)
            : library.GetUserRootFolder().GetItems(query).Items;

    private string PolicyHash(User user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(users.GetUserDto(user).Policy))));

    [HttpGet("Capabilities")]
    public IActionResult Capabilities() => CurrentUser is null ? Unauthorized() : Ok(new
    {
        Version = 1,
        Home = true,
        Changes = true,
        Push = true,
        Reconcile = true,
        Inventory = true,
        VisualHints = true,
    });

    internal static DtoOptions HomeOptions => ListOptions;

    [HttpGet("Home")]
    public async Task<IActionResult> Home([FromQuery] int limit = 24, CancellationToken cancellationToken = default)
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
        var latestMovieItems = Latest([BaseItemKind.Movie], Guid.Empty).Select(Representative).OfType<BaseItem>().ToArray();
        var latestShowItems = NewestFirst(showGroups, limit);

        Dictionary<string, VisualHintDto>? hints = null;
        if (visualHints is not null)
        {
            var hintCandidates = CollectVisualHintTargets(
                resume.Items.Concat(next.Items).Concat(latestMovieItems).Concat(latestShowItems));
            var computed = await visualHints.GetHintsAsync(hintCandidates, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (computed.Count > 0)
            {
                hints = computed;
            }
        }

        return Ok(new { ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user),
            LatestMovies = Dtos(latestMovieItems),
            LatestShows = Dtos(latestShowItems),
            VisualHints = hints });
    }

    internal IEnumerable<BaseItem> CollectVisualHintTargets(IEnumerable<BaseItem> items)
    {
        var seen = new HashSet<Guid>();
        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty) continue;
            if (item is Episode episode && episode.SeriesId != Guid.Empty)
            {
                if (seen.Add(episode.SeriesId) && library.GetItemById(episode.SeriesId) is { } parent)
                {
                    yield return parent;
                }
                continue;
            }
            if (item is Season season && season.SeriesId != Guid.Empty)
            {
                if (seen.Add(season.SeriesId) && library.GetItemById(season.SeriesId) is { } parent)
                {
                    yield return parent;
                }
                continue;
            }
            if (seen.Add(item.Id))
            {
                yield return item;
            }
        }
    }

    /// Reusable helper for Phase 1's Detail endpoint to attach optional playback startup hints.
    internal Task<PlaybackStartupHintsDto?> GetPlaybackHintsAsync(BaseItem item, CancellationToken cancellationToken = default) =>
        playbackHints is null ? Task.FromResult<PlaybackStartupHintsDto?>(null) : playbackHints.GetHintsAsync(item, cancellationToken);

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
        var policy = PolicyHash(user);
        try
        {
            var batch = journal.Read(user.Id, policy, cursor, limit);
            var items = batch.Ids.Length == 0 ? [] : QueryUserRootItems(new InternalItemsQuery(user) {
                Recursive = true, ItemIds = batch.Ids, IncludeItemTypes = Kinds, DtoOptions = ChangesOptions,
                EnableTotalRecordCount = false });
            var visible = items.Select(i => i.Id).ToHashSet();
            return Ok(new { batch.Cursor, batch.HasMore, ResetRequired = cursor is null,
                Items = dto.GetBaseItemDtos(items, ChangesOptions, user),
                MetadataChangedIds = batch.MetadataIds.Where(visible.Contains).Select(id => id.ToString("N")).ToArray(),
                RemovedIds = batch.Ids.Where(id => !visible.Contains(id)).Select(id => id.ToString("N")).ToArray(),
                DateLastSavedTicksById = items.Count == 0
                    ? null
                    : items.ToDictionary(i => ReconcileService.FormatId(i.Id), ReconcileService.DateLastSavedTicks) });
        }
        catch (CursorExpiredException) { return StatusCode(410); }
    }

    [HttpGet("Reconcile")]
    public IActionResult Reconcile([FromQuery] string? buckets = null)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();

        if (!string.IsNullOrWhiteSpace(buckets))
        {
            if (!ReconcileService.TryParseBucketKeys(buckets, out var parsed, out var error))
            {
                return BadRequest(new { Error = error });
            }

            var requestedKinds = parsed.Select(p => p.Kind).Distinct().ToArray();
            var requestedKeys = parsed.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            var candidates = QueryUserRootItems(new InternalItemsQuery(user)
            {
                Recursive = true,
                IncludeItemTypes = requestedKinds,
                CollapseBoxSetItems = false,
                EnableTotalRecordCount = false,
            });

            var matched = new List<BaseItem>();
            foreach (var item in candidates)
            {
                if (ReconcileService.ItemKindOf(item) is { } kind
                    && requestedKeys.Contains(ReconcileService.BucketKey(kind, item.Id)))
                {
                    matched.Add(item);
                }
            }

            return Ok(new
            {
                Buckets = parsed.Select(p => p.Key).ToArray(),
                Items = ReconcileService.ToCompactDtos(matched, dto, user),
            });
        }

        // Capture a live cursor before reading items so concurrent edits during reconciliation replay cleanly.
        var policy = PolicyHash(user);
        string cursor;
        try
        {
            cursor = journal.Read(user.Id, policy, cursor: null, limit: 0).Cursor;
        }
        catch (IOException)
        {
            return StatusCode(503, new { Error = "Change journal unavailable." });
        }

        var allItems = QueryUserRootItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = Kinds,
            CollapseBoxSetItems = false,
            EnableTotalRecordCount = false,
        });

        var computed = ReconcileService.ComputeBuckets(allItems, user, userData);
        return Ok(new
        {
            Cursor = cursor,
            BucketScheme = ReconcileService.BucketScheme,
            Buckets = computed,
        });
    }

    [HttpGet("Inventory")]
    public IActionResult Inventory(
        [FromQuery] string? afterKind = null,
        [FromQuery] string? afterId = null,
        [FromQuery] int limit = 500)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        limit = Math.Clamp(limit, 1, 1000);

        var hasAfterKind = !string.IsNullOrWhiteSpace(afterKind);
        var hasAfterId = !string.IsNullOrWhiteSpace(afterId);
        if (hasAfterKind != hasAfterId)
        {
            return BadRequest(new { Error = "afterKind and afterId must both be provided or both omitted." });
        }

        BaseItemKind? parsedKind = null;
        if (hasAfterKind)
        {
            if (!ReconcileService.TryParseKind(afterKind, out var k))
            {
                return BadRequest(new { Error = $"Invalid afterKind '{afterKind}'." });
            }
            parsedKind = k;
        }

        var isFirstPage = parsedKind is null;
        string? cursor = null;
        if (isFirstPage)
        {
            try
            {
                cursor = journal.Read(user.Id, PolicyHash(user), cursor: null, limit: 0).Cursor;
            }
            catch (IOException)
            {
                // Still serve compact inventory if the journal is degraded.
            }
        }

        var remainingKinds = parsedKind is { } startKind
            ? ReconcileService.OrderedKinds.Where(k => ReconcileService.KindOrder(k) >= ReconcileService.KindOrder(startKind)).ToArray()
            : ReconcileService.OrderedKinds;

        var items = QueryUserRootItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = remainingKinds,
            CollapseBoxSetItems = false,
            EnableTotalRecordCount = false,
        });

        var slice = ReconcileService.SliceByKeyset(items, parsedKind, afterId, limit);
        var compact = ReconcileService.ToCompactDtos(slice.Items, dto, user);
        return Ok(new
        {
            Cursor = cursor,
            Items = compact,
            slice.HasMore,
            slice.NextAfterKind,
            slice.NextAfterId,
            TotalTitles = isFirstPage ? slice.TotalTitles : (int?)null,
            TotalEpisodes = isFirstPage ? slice.TotalEpisodes : (int?)null,
        });
    }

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
