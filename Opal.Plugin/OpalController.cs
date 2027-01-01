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
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Opal.Plugin;

[ApiController, Authorize, Route("Opal")]
public sealed class OpalController : ControllerBase
{
    private const int MaxHydrateItems = 32;
    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode];
    // The fields Opal stores for a list item, so Home and Changes match ItemField.list.
    private static DtoOptions ListOptions => new()
    {
        Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
            ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.RemoteTrailers, ItemFields.ProviderIds],
        EnableUserData = true,
    };
    internal static DtoOptions ChangesOptions => ListOptions;
    internal static DtoOptions HomeOptions => ListOptions;
    internal static DtoOptions PersonCreditOptions => new()
    {
        Fields = [.. ListOptions.Fields, ItemFields.People],
        EnableUserData = true,
    };
    internal static DtoOptions MinimalOptions => new()
    {
        Fields = [],
        EnableUserData = false,
        EnableImages = true,
        ImageTypes = [ImageType.Primary],
        ImageTypeLimit = 1,
    };
    internal static DtoOptions FullDetailOptions => new();
    internal static DtoOptions SeasonDetailOptions => new()
    {
        Fields = [ItemFields.DateCreated, ItemFields.ParentId, ItemFields.OriginalTitle,
            ItemFields.RemoteTrailers, ItemFields.LocalTrailerCount, ItemFields.SpecialFeatureCount],
        EnableUserData = true,
    };
    internal static DtoOptions EpisodeInventoryOptions => new()
    {
        Fields = [ItemFields.DateCreated, ItemFields.ParentId, ItemFields.OriginalTitle],
        EnableUserData = true,
    };
    internal static DtoOptions EpisodeSummaryOptions => new()
    {
        Fields = [.. ListOptions.Fields, ItemFields.ParentId],
        EnableUserData = true,
    };
    internal static DtoOptions HydrateMovieOptions => new()
    {
        Fields = [ItemFields.People, ItemFields.MediaSources, ItemFields.RemoteTrailers,
            ItemFields.ProviderIds, ItemFields.LocalTrailerCount, ItemFields.SpecialFeatureCount],
        EnableImages = false,
        EnableUserData = false,
    };
    internal static DtoOptions HydrateSeriesOptions => new()
    {
        Fields = [ItemFields.People, ItemFields.RemoteTrailers, ItemFields.ProviderIds,
            ItemFields.LocalTrailerCount, ItemFields.SpecialFeatureCount],
        EnableImages = false,
        EnableUserData = false,
    };
    internal static DtoOptions HydrateSeasonOptions => new()
    {
        Fields = [ItemFields.RemoteTrailers, ItemFields.LocalTrailerCount, ItemFields.SpecialFeatureCount],
        EnableImages = false,
        EnableUserData = false,
    };
    internal static DtoOptions HydrateEpisodeOptions => new()
    {
        Fields = [ItemFields.Overview, ItemFields.MediaSources],
        EnableImages = false,
        EnableUserData = false,
    };

    private readonly IUserManager users;
    private readonly ILibraryManager library;
    private readonly IDtoService dto;
    private readonly ITVSeriesManager tv;
    private readonly IUserViewManager views;
    private readonly IUserDataManager userData;
    private readonly ISimilarItemsManager similarItems;
    private readonly IPlaylistManager playlists;
    private readonly ChangeJournal journal;
    private readonly PushNotificationService push;
    private readonly VisualHintsService? visualHints;
    private readonly PlaybackHintsService? playbackHints;
    private readonly TrailerResolverService? trailers;
    private readonly InventoryIndexCache inventoryCache;
    private readonly IProviderManager? providerManager;
    private readonly IFileSystem? fileSystem;
    private readonly ICompanionEntityAccess entityAccess;

    internal TimeSpan PersonRefreshOnDemandTimeout { get; init; } = TimeSpan.FromSeconds(3);

    [ActivatorUtilitiesConstructor]
    public OpalController(
        IUserManager users,
        ILibraryManager library,
        IDtoService dto,
        ITVSeriesManager tv,
        IUserViewManager views,
        IUserDataManager userData,
        ISimilarItemsManager similarItems,
        IPlaylistManager playlists,
        ChangeJournal journal,
        PushNotificationService push,
        VisualHintsService? visualHints = null,
        PlaybackHintsService? playbackHints = null,
        IProviderManager? providerManager = null,
        IFileSystem? fileSystem = null,
        InventoryIndexCache? inventoryCache = null,
        TrailerResolverService? trailers = null)
        : this(users, library, dto, tv, views, userData, similarItems, playlists, journal, push, visualHints, playbackHints, entityAccess: null, providerManager, fileSystem, inventoryCache, trailers)
    {
    }

    internal OpalController(
        IUserManager users,
        ILibraryManager library,
        IDtoService dto,
        ITVSeriesManager tv,
        IUserViewManager views,
        IUserDataManager userData,
        ISimilarItemsManager similarItems,
        IPlaylistManager playlists,
        ChangeJournal journal,
        PushNotificationService push,
        VisualHintsService? visualHints,
        PlaybackHintsService? playbackHints,
        ICompanionEntityAccess? entityAccess,
        IProviderManager? providerManager = null,
        IFileSystem? fileSystem = null,
        InventoryIndexCache? inventoryCache = null,
        TrailerResolverService? trailers = null)
    {
        this.users = users;
        this.library = library;
        this.dto = dto;
        this.tv = tv;
        this.views = views;
        this.userData = userData;
        this.similarItems = similarItems;
        this.playlists = playlists;
        this.journal = journal;
        this.push = push;
        this.visualHints = visualHints;
        this.playbackHints = playbackHints;
        this.trailers = trailers;
        this.inventoryCache = inventoryCache ?? new InventoryIndexCache();
        this.providerManager = providerManager;
        this.fileSystem = fileSystem;
        this.entityAccess = entityAccess ?? JellyfinCompanionEntityAccess.Instance;
    }

    internal OpalController(
        IUserManager users,
        ILibraryManager library,
        IDtoService dto,
        ITVSeriesManager tv,
        IUserViewManager views,
        IUserDataManager userData,
        ISimilarItemsManager similarItems,
        IPlaylistManager playlists,
        ChangeJournal journal,
        PushNotificationService push,
        ICompanionEntityAccess? entityAccess)
        : this(users, library, dto, tv, views, userData, similarItems, playlists, journal, push, null, null, entityAccess)
    {
    }

    // Never accept a user ID from the caller, including administrator/API-key callers.
    private User? CurrentUser => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
        ? users.GetUserById(id) : null;

    internal Func<InternalItemsQuery, IReadOnlyList<BaseItem>>? QueryItemsOverride { get; init; }

    private IReadOnlyList<BaseItem> QueryUserRootItems(InternalItemsQuery query) =>
        QueryItemsOverride is not null
            ? QueryItemsOverride(query)
            : library.GetUserRootFolder().GetItems(query).Items;

    private int QueryUserRootCount(User user, BaseItemKind[] kinds)
    {
        var query = new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = kinds,
            CollapseBoxSetItems = false,
            Limit = 0,
            EnableTotalRecordCount = true,
        };
        return QueryItemsOverride is not null
            ? QueryItemsOverride(query).Count
            : library.GetUserRootFolder().GetItems(query).TotalRecordCount;
    }

    private string PolicyHash(User user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(users.GetUserDto(user).Policy))));

    [HttpGet("Capabilities")]
    public IActionResult Capabilities() => CurrentUser is null
        ? Unauthorized()
        : Ok(new
        {
            Version = 1,
            Home = true,
            Changes = true,
            Push = true,
            Detail = true,
            Hydrate = true,
            Collections = true,
            Playlists = true,
            Person = true,
            Reconcile = true,
            Inventory = true,
            VisualHints = true,
            Trailers = true,
        });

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
        var parentSeriesIds = resume.Items.Concat(next.Items)
            .OfType<Episode>()
            .Select(ep => ep.SeriesId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        BaseItem[] parentSeries = [];
        BaseItemDto[] parentSeriesDtos = [];
        if (parentSeriesIds.Length > 0)
        {
            parentSeries = library.GetItemsResult(new InternalItemsQuery(user)
            {
                Recursive = true,
                ItemIds = parentSeriesIds,
                IncludeItemTypes = [BaseItemKind.Series],
                CollapseBoxSetItems = false,
                DtoOptions = options,
                EnableTotalRecordCount = false,
            }).Items.OfType<Series>().Where(item => entityAccess.IsVisibleStandalone(item, user)).DistinctBy(i => i.Id).ToArray();
            if (parentSeries.Length > 0)
            {
                parentSeriesDtos = dto.GetBaseItemDtos(parentSeries, options, user).ToArray();
            }
        }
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
            var authorizedParents = parentSeries.ToDictionary(s => s.Id);
            var alreadyCheckedParentIds = parentSeriesIds.ToHashSet();
            var hintCandidates = CollectVisualHintTargets(
                resume.Items.Concat(next.Items).Concat(latestMovieItems).Concat(latestShowItems),
                user,
                authorizedParents,
                alreadyCheckedParentIds);
            var computed = await visualHints.GetHintsAsync(hintCandidates, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (computed.Count > 0)
            {
                hints = computed;
            }
        }

        return Ok(new { ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user),
            ParentSeries = parentSeriesDtos,
            LatestMovies = Dtos(latestMovieItems),
            LatestShows = Dtos(latestShowItems),
            VisualHints = hints });
    }

    internal IEnumerable<BaseItem> CollectVisualHintTargets(
        IEnumerable<BaseItem> items,
        User user,
        IReadOnlyDictionary<Guid, BaseItem>? authorizedParents = null,
        IReadOnlySet<Guid>? alreadyCheckedParentIds = null)
    {
        var seen = new HashSet<Guid>();
        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty) continue;
            var parentId = item switch
            {
                Episode ep => ep.SeriesId,
                Season sn => sn.SeriesId,
                _ => Guid.Empty,
            };
            if (parentId != Guid.Empty)
            {
                if (!seen.Add(parentId)) continue;
                if (authorizedParents is not null && authorizedParents.TryGetValue(parentId, out var knownParent))
                {
                    yield return knownParent;
                }
                else if (alreadyCheckedParentIds is null || !alreadyCheckedParentIds.Contains(parentId))
                {
                    if (library.GetItemById<Series>(parentId, user) is { } parent
                        && entityAccess.IsVisibleStandalone(parent, user))
                    {
                        yield return parent;
                    }
                }
                continue;
            }
            if (seen.Add(item.Id) && entityAccess.IsVisibleStandalone(item, user))
            {
                yield return item;
            }
        }
    }

    [HttpGet("Detail/{id}")]
    public async Task<IActionResult> Detail(
        string id,
        [FromQuery] string? seasonId = null,
        [FromQuery] bool includeSimilar = false,
        [FromQuery] int limit = 12,
        [FromQuery] bool includePlaybackHints = false,
        [FromQuery] bool includeExtras = false,
        CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (!Guid.TryParse(id, out var itemId) || itemId == Guid.Empty) return NotFound();

        var requested = library.GetItemById<BaseItem>(itemId, user);
        if (requested is null) return NotFound();

        BaseItem root;
        Episode? openedEpisode = null;
        if (requested is Episode ep && ep.SeriesId != Guid.Empty)
        {
            var parentSeries = library.GetItemById<Series>(ep.SeriesId, user);
            if (parentSeries is null) return NotFound();
            root = parentSeries;
            openedEpisode = ep;
        }
        else
        {
            root = requested;
        }

        Guid? requestedSeasonGuid = Guid.TryParse(seasonId, out var parsedSeasonId) && parsedSeasonId != Guid.Empty
            ? parsedSeasonId
            : null;

        IReadOnlyList<BaseItem> seasons = [];
        List<Episode> sortedEpisodes = [];
        SeasonLookup? seasonLookup = null;
        Episode? actionEpisode = null;
        Guid? resolvedSeasonId = null;
        Dictionary<Guid, UserItemData> userDataMap;

        if (root is Series series)
        {
            seasons = entityAccess.GetSeasons(series, user, SeasonDetailOptions);
            var rawEpisodes = entityAccess.GetEpisodes(series, user, EpisodeInventoryOptions, user.DisplayMissingEpisodes);
            sortedEpisodes = CompanionEpisodeSelector.SortEpisodes(rawEpisodes.OfType<Episode>());
            seasonLookup = new SeasonLookup(seasons);

            var allEntities = new List<BaseItem>(1 + seasons.Count + sortedEpisodes.Count) { root };
            allEntities.AddRange(seasons);
            allEntities.AddRange(sortedEpisodes);
            userDataMap = GetUserDataMap(allEntities, user);

            actionEpisode = CompanionEpisodeSelector.SelectActionEpisode(sortedEpisodes, userDataMap);
            if (requestedSeasonGuid is Guid explicitId && seasonLookup.Contains(explicitId))
            {
                resolvedSeasonId = explicitId;
            }
            else if (openedEpisode is not null && seasonLookup.SeasonIdFor(openedEpisode) is Guid openedSeason)
            {
                resolvedSeasonId = openedSeason;
            }
            else if (actionEpisode is not null && seasonLookup.SeasonIdFor(actionEpisode) is Guid actionSeason)
            {
                resolvedSeasonId = actionSeason;
            }
            else if (seasons.Count > 0)
            {
                resolvedSeasonId = seasons[0].Id;
            }
        }
        else
        {
            userDataMap = GetUserDataMap([root], user);
        }

        var etag = CompanionDetailSupport.ComputeDetailETag(
            user, root, resolvedSeasonId, seasons, sortedEpisodes, userDataMap, includePlaybackHints, includeExtras);
        Response.Headers.ETag = etag;
        if (CompanionDetailSupport.MatchesIfNoneMatch(Request.Headers.IfNoneMatch, etag))
        {
            return StatusCode(304);
        }

        var fullOptions = FullDetailOptions;
        var itemDto = dto.GetBaseItemDto(root, fullOptions, user);
        BaseItemDto[] seasonDtos = [];
        BaseItemDto[] episodeDtos = [];
        BaseItemDto? openedEpisodeDto = null;

        if (root is Series && seasonLookup is not null)
        {
            var seasonOptions = SeasonDetailOptions;
            seasonDtos = seasons.Count == 0 ? [] : dto.GetBaseItemDtos(seasons, seasonOptions, user).ToArray();

            var fullBucket = new List<BaseItem>(2);
            var fullIds = new HashSet<Guid>();
            if (actionEpisode is not null && fullIds.Add(actionEpisode.Id)) fullBucket.Add(actionEpisode);
            if (openedEpisode is not null && fullIds.Add(openedEpisode.Id)) fullBucket.Add(openedEpisode);

            var summaryBucket = new List<BaseItem>();
            var inventoryBucket = new List<BaseItem>();
            foreach (var episode in sortedEpisodes)
            {
                if (fullIds.Contains(episode.Id)) continue;
                if (resolvedSeasonId is Guid selected && seasonLookup.SeasonIdFor(episode) == selected)
                {
                    summaryBucket.Add(episode);
                }
                else
                {
                    inventoryBucket.Add(episode);
                }
            }

            var episodeDtoById = new Dictionary<Guid, BaseItemDto>(sortedEpisodes.Count + 1);
            if (fullBucket.Count > 0)
            {
                foreach (var entry in dto.GetBaseItemDtos(fullBucket, fullOptions, user))
                {
                    episodeDtoById[entry.Id] = entry;
                }
            }
            if (summaryBucket.Count > 0)
            {
                foreach (var entry in dto.GetBaseItemDtos(summaryBucket, EpisodeSummaryOptions, user))
                {
                    episodeDtoById[entry.Id] = entry;
                }
            }
            if (inventoryBucket.Count > 0)
            {
                foreach (var entry in dto.GetBaseItemDtos(inventoryBucket, EpisodeInventoryOptions, user))
                {
                    episodeDtoById[entry.Id] = entry;
                }
            }

            var assembled = new List<BaseItemDto>(sortedEpisodes.Count);
            foreach (var episode in sortedEpisodes)
            {
                if (episodeDtoById.TryGetValue(episode.Id, out var entry))
                {
                    assembled.Add(entry);
                }
            }
            episodeDtos = assembled.ToArray();

            if (openedEpisode is not null)
            {
                openedEpisodeDto = episodeDtoById.TryGetValue(openedEpisode.Id, out var existingOpened)
                    ? existingOpened
                    : dto.GetBaseItemDto(openedEpisode, fullOptions, user);
            }
        }

        var localTrailers = new Dictionary<string, BaseItemDto[]>(StringComparer.Ordinal);
        var specialFeatures = new Dictionary<string, BaseItemDto[]>(StringComparer.Ordinal);

        if (includeExtras)
        {
            foreach (var (scopeItem, scopeDto) in seasons.Zip(seasonDtos).Prepend((root, itemDto)))
            {
                var key = scopeItem.Id.ToString("N");
                if ((scopeDto.LocalTrailerCount ?? 0) > 0)
                {
                    localTrailers[key] = entityAccess.GetLocalTrailers(scopeItem, user)
                        .Select(clip => dto.GetBaseItemDto(clip, fullOptions, user, scopeItem))
                        .ToArray();
                }
                if ((scopeDto.SpecialFeatureCount ?? 0) > 0)
                {
                    specialFeatures[key] = entityAccess.GetSpecialFeatures(scopeItem, user)
                        .Select(clip => dto.GetBaseItemDto(clip, fullOptions, user, scopeItem))
                        .ToArray();
                }
            }
        }

        BaseItemDto[]? similarDtos = null;
        if (includeSimilar && root is not Episode)
        {
            var clampedLimit = Math.Clamp(limit, 1, 24);
            var listOptions = ListOptions;
            var similarList = await similarItems.GetSimilarItemsAsync(
                root,
                [],
                user,
                listOptions,
                clampedLimit,
                library.GetLibraryOptions(root),
                cancellationToken).ConfigureAwait(false);
            similarDtos = similarList.Count == 0
                ? []
                : dto.GetBaseItemDtos(similarList, listOptions, user).ToArray();
        }

        Dictionary<string, PlaybackStartupHintsDto>? playbackHintsById = null;
        if (includePlaybackHints && playbackHints is not null)
        {
            IEnumerable<BaseItem> hintTargets = root is Series
                ? new BaseItem?[] { actionEpisode, openedEpisode }.OfType<BaseItem>().DistinctBy(i => i.Id)
                : [root];
            foreach (var target in hintTargets)
            {
                var hint = await playbackHints.GetHintsAsync(target, cancellationToken).ConfigureAwait(false);
                if (hint is not null)
                {
                    playbackHintsById ??= new Dictionary<string, PlaybackStartupHintsDto>(StringComparer.Ordinal);
                    playbackHintsById[FormatId(target.Id)] = hint;
                }
            }
        }

        return Ok(new CompanionDetailResponse
        {
            Item = itemDto,
            OpenedEpisode = openedEpisodeDto,
            Seasons = seasonDtos,
            Episodes = episodeDtos,
            SelectedSeasonId = resolvedSeasonId?.ToString("N"),
            ActionEpisodeId = actionEpisode?.Id.ToString("N"),
            Similar = similarDtos,
            LocalTrailers = localTrailers,
            SpecialFeatures = specialFeatures,
            PlaybackHints = playbackHintsById,
        });
    }

    [HttpGet("Trailers/{itemId}")]
    public async Task<IActionResult> Trailers(string itemId, CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (!Guid.TryParse(itemId, out var parsedId) || parsedId == Guid.Empty) return NotFound();

        var requested = library.GetItemById<BaseItem>(parsedId, user);
        if (requested is null) return NotFound();

        string? imdbId = null;
        switch (requested)
        {
            case Movie or Series:
                if (TrailerResolverService.TryExtractImdbId(requested, out var directId))
                {
                    imdbId = directId;
                }
                break;
            case Season season:
                if (TrailerResolverService.TryExtractImdbId(season, out var seasonImdbId))
                {
                    imdbId = seasonImdbId;
                }
                else if (season.SeriesId != Guid.Empty)
                {
                    // Seasons rarely carry their own IMDb ID; fall back to the authorised parent series.
                    var parentSeries = library.GetItemById<Series>(season.SeriesId, user);
                    if (parentSeries is null) return NotFound();
                    if (TrailerResolverService.TryExtractImdbId(parentSeries, out var seriesImdbId))
                    {
                        imdbId = seriesImdbId;
                    }
                }
                break;
            default:
                return Ok(new CompanionTrailersResponse());
        }

        if (imdbId is null || trailers is null)
        {
            return Ok(new CompanionTrailersResponse());
        }

        var resolved = await trailers.ResolveByImdbIdAsync(imdbId, cancellationToken).ConfigureAwait(false);
        return Ok(new CompanionTrailersResponse { Trailers = resolved });
    }

    [HttpPost("Hydrate")]
    public IActionResult Hydrate([FromBody] HydrateRequest? request)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (request?.ItemIds is null || request.ItemIds.Length == 0 || request.ItemIds.Length > MaxHydrateItems)
        {
            return BadRequest(new { Error = $"itemIds must contain between 1 and {MaxHydrateItems} IDs." });
        }

        var requestedIds = new List<Guid>(request.ItemIds.Length);
        var seen = new HashSet<Guid>();
        foreach (var rawId in request.ItemIds)
        {
            if (!Guid.TryParse(rawId, out var parsed) || parsed == Guid.Empty)
            {
                return BadRequest(new { Error = "itemIds must contain valid non-empty GUIDs." });
            }
            if (seen.Add(parsed))
            {
                requestedIds.Add(parsed);
            }
        }

        var visible = library.GetItemsResult(new InternalItemsQuery(user)
        {
            Recursive = true,
            ItemIds = requestedIds.ToArray(),
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            CollapseBoxSetItems = false,
            EnableTotalRecordCount = false,
        }).Items.Where(item => entityAccess.IsVisibleStandalone(item, user)).ToArray();

        var movies = visible.OfType<Movie>().DistinctBy(m => m.Id).ToArray();
        var seriesList = visible.OfType<Series>().DistinctBy(s => s.Id).ToArray();

        BaseItemDto[] movieDtos = movies.Length == 0
            ? []
            : dto.GetBaseItemDtos(movies, HydrateMovieOptions, user).ToArray();

        var showPlans = new List<(Series Series, IReadOnlyList<BaseItem> Seasons, List<Episode> Episodes)>(seriesList.Length);
        var allSeasons = new List<BaseItem>();
        var allEpisodes = new List<BaseItem>();

        foreach (var series in seriesList)
        {
            var seasons = entityAccess.GetSeasons(series, user, HydrateSeasonOptions);
            var rawEpisodes = entityAccess.GetEpisodes(series, user, EpisodeInventoryOptions, includeMissing: false);
            var sortedEpisodes = CompanionEpisodeSelector.SortEpisodes(rawEpisodes.OfType<Episode>());
            var userDataMap = sortedEpisodes.Count == 0 ? [] : GetUserDataMap(sortedEpisodes, user);
            var selectedEpisodes = CompanionEpisodeSelector.SelectHydrationEpisodes(sortedEpisodes, userDataMap);

            showPlans.Add((series, seasons, selectedEpisodes));
            allSeasons.AddRange(seasons);
            allEpisodes.AddRange(selectedEpisodes);
        }

        var showDtoById = seriesList.Length == 0
            ? new Dictionary<Guid, BaseItemDto>()
            : dto.GetBaseItemDtos(seriesList, HydrateSeriesOptions, user).ToDictionary(entry => entry.Id);
        var seasonDtoById = allSeasons.Count == 0
            ? new Dictionary<Guid, BaseItemDto>()
            : dto.GetBaseItemDtos(allSeasons, HydrateSeasonOptions, user).ToDictionary(entry => entry.Id);
        var episodeDtoById = allEpisodes.Count == 0
            ? new Dictionary<Guid, BaseItemDto>()
            : dto.GetBaseItemDtos(allEpisodes, HydrateEpisodeOptions, user).ToDictionary(entry => entry.Id);

        var showEntries = new List<CompanionHydrateShow>(showPlans.Count);
        foreach (var plan in showPlans)
        {
            if (!showDtoById.TryGetValue(plan.Series.Id, out var showDto)) continue;
            var seasonsOut = plan.Seasons
                .Select(s => seasonDtoById.TryGetValue(s.Id, out var entry) ? entry : null)
                .OfType<BaseItemDto>()
                .ToArray();
            var episodesOut = plan.Episodes
                .Select(e => episodeDtoById.TryGetValue(e.Id, out var entry) ? entry : null)
                .OfType<BaseItemDto>()
                .ToArray();
            showEntries.Add(new CompanionHydrateShow
            {
                Item = showDto,
                Seasons = seasonsOut,
                Episodes = episodesOut,
            });
        }

        return Ok(new CompanionHydrateResponse
        {
            Movies = movieDtos,
            Shows = showEntries.ToArray(),
        });
    }

    private Dictionary<Guid, UserItemData> GetUserDataMap(IReadOnlyList<BaseItem> items, User user)
    {
        if (items.Count == 0) return [];
        var batch = userData.GetUserDataBatch(items, user);
        if (batch is not null) return batch;

        var fallback = new Dictionary<Guid, UserItemData>(items.Count);
        foreach (var item in items)
        {
            var data = userData.GetUserData(user, item);
            if (data is not null) fallback[item.Id] = data;
        }
        return fallback;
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
                    : items.ToDictionary(i => ReconcileService.FormatId(i.Id), ReconcileService.DateLastSavedTicks),
                batch.CollectionsChanged,
                batch.PlaylistsChanged });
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
        var policy = PolicyHash(user);
        string? cursor = null;
        int? totalTitles = null;
        int? totalEpisodes = null;
        if (isFirstPage)
        {
            try
            {
                cursor = journal.Read(user.Id, policy, cursor: null, limit: 0).Cursor;
            }
            catch (IOException)
            {
                // Still serve compact inventory if the journal is degraded.
            }
            inventoryCache.InvalidateUser(user.Id);
            totalTitles = QueryUserRootCount(user, [BaseItemKind.Movie, BaseItemKind.Series]);
            totalEpisodes = QueryUserRootCount(user, [BaseItemKind.Episode]);
        }

        var normalizedAfterId = afterId?.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var collected = new List<BaseItem>(limit);
        var hasMore = false;
        BaseItemKind? lastKind = null;
        string? lastId = null;

        var startKindIdx = parsedKind is { } pk ? ReconcileService.KindOrder(pk) : 0;
        for (var kindIdx = startKindIdx; kindIdx < ReconcileService.OrderedKinds.Length; kindIdx++)
        {
            var kind = ReconcileService.OrderedKinds[kindIdx];
            var floorId = parsedKind == kind ? normalizedAfterId : null;

            var wasCached = inventoryCache.TryGet(user.Id, policy, kind, out var cachedIds);
            bool hasRemainingInKind;
            (string Id, Guid Guid)[]? toCache = null;

            if (wasCached)
            {
                var pos = InventoryIndexCache.FindFirstAfter(cachedIds, e => e.Id, floorId);
                while (pos < cachedIds.Length && collected.Count < limit)
                {
                    var sliceLen = Math.Min(limit - collected.Count, cachedIds.Length - pos);
                    var batchGuids = cachedIds[pos..(pos + sliceLen)].Select(e => e.Guid).ToArray();
                    var fetched = QueryUserRootItems(new InternalItemsQuery(user)
                    {
                        Recursive = true,
                        ItemIds = batchGuids,
                        IncludeItemTypes = [kind],
                        CollapseBoxSetItems = false,
                        EnableTotalRecordCount = false,
                    });
                    var byId = fetched
                        .Where(i => ReconcileService.ItemKindOf(i) == kind)
                        .DistinctBy(i => i.Id)
                        .ToDictionary(i => i.Id);
                    for (var i = 0; i < sliceLen; i++)
                    {
                        if (byId.TryGetValue(cachedIds[pos + i].Guid, out var item))
                        {
                            collected.Add(item);
                            lastKind = kind;
                            lastId = cachedIds[pos + i].Id;
                        }
                    }
                    pos += sliceLen;
                }
                hasRemainingInKind = pos < cachedIds.Length;
            }
            else
            {
                var kindItems = QueryUserRootItems(new InternalItemsQuery(user)
                {
                    Recursive = true,
                    IncludeItemTypes = [kind],
                    CollapseBoxSetItems = false,
                    EnableTotalRecordCount = false,
                });
                var sorted = kindItems
                    .Where(item => ReconcileService.ItemKindOf(item) == kind)
                    .Select(item => (Id: FormatId(item.Id), Item: item))
                    .OrderBy(entry => entry.Id, StringComparer.Ordinal)
                    .DistinctBy(entry => entry.Id, StringComparer.Ordinal)
                    .ToArray();
                var startPos = InventoryIndexCache.FindFirstAfter(sorted, entry => entry.Id, floorId);
                var take = Math.Min(limit - collected.Count, sorted.Length - startPos);
                for (var i = 0; i < take; i++)
                {
                    var entry = sorted[startPos + i];
                    collected.Add(entry.Item);
                    lastKind = kind;
                    lastId = entry.Id;
                }
                hasRemainingInKind = startPos + take < sorted.Length;
                if (hasRemainingInKind || collected.Count == limit)
                {
                    toCache = sorted.Select(e => (e.Id, e.Item.Id)).ToArray();
                }
            }

            if (hasRemainingInKind)
            {
                hasMore = true;
            }
            else if (collected.Count == limit)
            {
                hasMore = kindIdx + 1 < ReconcileService.OrderedKinds.Length
                    && QueryUserRootCount(user, ReconcileService.OrderedKinds[(kindIdx + 1)..]) > 0;
            }
            else
            {
                if (wasCached) inventoryCache.Remove(user.Id, policy, kind);
                continue;
            }

            if (hasMore && !wasCached && toCache is not null)
            {
                inventoryCache.Set(user.Id, policy, kind, toCache);
            }
            else if (!hasMore && wasCached)
            {
                inventoryCache.Remove(user.Id, policy, kind);
            }
            break;
        }

        var compact = ReconcileService.ToCompactDtos(collected, dto, user);
        return Ok(new
        {
            Cursor = cursor,
            Items = compact,
            HasMore = hasMore,
            NextAfterKind = hasMore && lastKind is { } lk ? ReconcileService.KindName(lk) : null,
            NextAfterId = hasMore ? lastId : null,
            TotalTitles = totalTitles,
            TotalEpisodes = totalEpisodes,
        });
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

        var validBoxes = new List<BoxSet>(boxes.Count);
        var seenBoxes = new HashSet<Guid>();
        foreach (var item in boxes)
        {
            if (item is BoxSet box && !string.IsNullOrEmpty(box.Name) && seenBoxes.Add(box.Id))
            {
                validBoxes.Add(box);
            }
        }

        var primaryImageTags = GetPrimaryImageTags(validBoxes.ToArray<BaseItem>(), user);
        var result = new List<CollectionBundleItem>(validBoxes.Count);
        foreach (var box in validBoxes)
        {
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
            result.Add(new CollectionBundleItem(
                FormatId(box.Id),
                box.Name,
                primaryImageTags.GetValueOrDefault(box.Id),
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
            .Where(playlist => IsVideoPlaylist(playlist) && CanReadPlaylist(playlist, user, entityAccess))
            .OrderBy(p => string.IsNullOrEmpty(p.SortName) ? p.Name ?? string.Empty : p.SortName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id)
            .ToArray();
        var normalizedByPlaylist = new List<(Playlist Playlist, NormalizedPlaylist Normalized)>(userPlaylists.Length);
        var cacheableItems = new Dictionary<Guid, BaseItem>();
        var referencedSeriesIds = new HashSet<Guid>();

        foreach (var playlist in userPlaylists)
        {
            var entries = entityAccess.GetManageableItems(playlist)
                .Where(entry => entityAccess.IsVisibleStandalone(entry.Item2, user))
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
                if (entityAccess.IsVisibleStandalone(series, user))
                {
                    cacheableItems.TryAdd(series.Id, series);
                }
            }
        }

        var primaryImageTags = GetPrimaryImageTags(userPlaylists.ToArray<BaseItem>(), user);
        var visibleTitleIds = cacheableItems.Keys.Select(FormatId).ToHashSet(StringComparer.Ordinal);
        var bundle = new List<PlaylistBundleItem>(normalizedByPlaylist.Count);
        foreach (var (playlist, normalized) in normalizedByPlaylist)
        {
            var itemIds = normalized.ItemIds.Where(visibleTitleIds.Contains).ToArray();
            var entryIdsByItem = normalized.EntryIdsByItem
                .Where(kv => visibleTitleIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            bundle.Add(new PlaylistBundleItem(
                FormatId(playlist.Id),
                playlist.Name ?? string.Empty,
                playlist.Overview,
                playlist.DateCreated == default ? null : playlist.DateCreated,
                primaryImageTags.GetValueOrDefault(playlist.Id),
                itemIds,
                entryIdsByItem));
        }

        var itemDtos = cacheableItems.Count == 0
            ? []
            : dto.GetBaseItemDtos(cacheableItems.Values.ToArray(), ListOptions, user);
        return Ok(new { Playlists = bundle, Items = itemDtos });
    }

    private Dictionary<Guid, string?> GetPrimaryImageTags(IReadOnlyList<BaseItem> items, User user)
    {
        if (items.Count == 0)
        {
            return [];
        }
        var dtos = dto.GetBaseItemDtos(items, MinimalOptions, user);
        if (dtos is null)
        {
            return [];
        }
        var tags = new Dictionary<Guid, string?>(dtos.Count);
        foreach (var entry in dtos)
        {
            tags.TryAdd(entry.Id, entry.ImageTags?.GetValueOrDefault(ImageType.Primary));
        }
        return tags;
    }

    [HttpDelete("Playlists/{playlistId:guid}/Items/{itemId:guid}")]
    public async Task<IActionResult> RemovePlaylistItem(Guid playlistId, Guid itemId)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        var playlist = playlists.GetPlaylistForUser(playlistId, user.Id);
        if (playlist is null || !entityAccess.IsVisibleStandalone(playlist, user)) return NotFound();
        if (!CanEditPlaylist(playlist, user)) return StatusCode(403);

        var entryIds = MatchingPlaylistEntryIds(
            entityAccess.GetManageableItems(playlist)
                .Where(entry => entityAccess.IsVisibleStandalone(entry.Item2, user))
                .Select(entry => (EntryId: entry.Item1.ItemId, Item: entry.Item2)),
            itemId);
        if (entryIds.Length > 0)
        {
            try
            {
                await playlists.RemoveItemFromPlaylistAsync(FormatId(playlistId), entryIds).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                return NotFound();
            }
        }
        return NoContent();
    }

    [HttpGet("Person/{id:guid}")]
    public async Task<IActionResult> Person(Guid id, CancellationToken cancellationToken = default)
    {
        var user = CurrentUser;
        if (user is null) return Unauthorized();
        if (library.GetItemById(id) is not MediaBrowser.Controller.Entities.Person person || !person.IsVisible(user))
        {
            return NotFound();
        }

        await RefreshPersonOnDemandIfNeededAsync(person, cancellationToken).ConfigureAwait(false);

        var root = library.GetUserRootFolder();
        var creditOptions = PersonCreditOptions;
        var titles = root.GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            PersonIds = [id],
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            CollapseBoxSetItems = false,
            OrderBy = [(ItemSortBy.ProductionYear, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)],
            DtoOptions = creditOptions,
            EnableTotalRecordCount = false,
        }).Items;

        var episodes = root.GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            PersonIds = [id],
            IncludeItemTypes = [BaseItemKind.Episode],
            IsVirtualItem = false,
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
            }).Items
                .Where(item => entityAccess.IsVisibleStandalone(item, user))
                .DistinctBy(item => item.Id)
                .OrderBy(item => string.IsNullOrEmpty(item.SortName) ? item.Name ?? string.Empty : item.SortName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Id)
                .ToArray();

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

    private async Task RefreshPersonOnDemandIfNeededAsync(MediaBrowser.Controller.Entities.Person person, CancellationToken cancellationToken)
    {
        if (fileSystem is null || providerManager is null)
        {
            return;
        }

        var hasMetadata = !string.IsNullOrWhiteSpace(person.Overview) && person.HasImage(ImageType.Primary, 0);
        if (hasMetadata || (DateTime.UtcNow - person.DateLastRefreshed).TotalDays < 3)
        {
            return;
        }

        var options = new MetadataRefreshOptions(new DirectoryService(fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ForceSave = true,
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PersonRefreshOnDemandTimeout);

        try
        {
            await entityAccess.RefreshMetadataAsync(person, options, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            providerManager.QueueRefresh(person.Id, options, RefreshPriority.High);
        }
    }

    internal static string FormatId(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    internal static bool IsVideoPlaylist(Playlist playlist) =>
        playlist.PlaylistMediaType is MediaType.Video or MediaType.Unknown;

    internal static bool CanReadPlaylist(Playlist playlist, User user, ICompanionEntityAccess? access = null) =>
        (access?.IsVisibleStandalone(playlist, user) ?? playlist.IsVisibleStandalone(user))
        && (playlist.OpenAccess
            || playlist.OwnerUserId == user.Id
            || playlist.Shares?.Any(share => share.UserId == user.Id) == true);

    internal static bool CanEditPlaylist(Playlist playlist, User user) =>
        playlist.OwnerUserId == user.Id
        || playlist.Shares?.Any(share => share.UserId == user.Id && share.CanEdit) == true;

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
