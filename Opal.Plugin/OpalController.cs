using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
        Fields = [ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
            ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.RemoteTrailers,
            ItemFields.ProviderIds, ItemFields.ParentId, ItemFields.MediaSources],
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
    private readonly ChangeJournal journal;
    private readonly PushNotificationService push;
    private readonly ICompanionEntityAccess entityAccess;

    [ActivatorUtilitiesConstructor]
    public OpalController(
        IUserManager users,
        ILibraryManager library,
        IDtoService dto,
        ITVSeriesManager tv,
        IUserViewManager views,
        IUserDataManager userData,
        ISimilarItemsManager similarItems,
        ChangeJournal journal,
        PushNotificationService push)
        : this(users, library, dto, tv, views, userData, similarItems, journal, push, entityAccess: null)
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
        ChangeJournal journal,
        PushNotificationService push,
        ICompanionEntityAccess? entityAccess)
    {
        this.users = users;
        this.library = library;
        this.dto = dto;
        this.tv = tv;
        this.views = views;
        this.userData = userData;
        this.similarItems = similarItems;
        this.journal = journal;
        this.push = push;
        this.entityAccess = entityAccess ?? JellyfinCompanionEntityAccess.Instance;
    }

    // Never accept a user ID from the caller, including administrator/API-key callers.
    private User? CurrentUser => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
        ? users.GetUserById(id) : null;

    [HttpGet("Capabilities")]
    public IActionResult Capabilities() => CurrentUser is null
        ? Unauthorized()
        : Ok(new { Version = 1, Home = true, Changes = true, Push = true, Detail = true, Hydrate = true });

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
        var parentSeriesIds = resume.Items.Concat(next.Items)
            .OfType<Episode>()
            .Select(ep => ep.SeriesId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        BaseItemDto[] parentSeriesDtos = [];
        if (parentSeriesIds.Length > 0)
        {
            var parentSeries = library.GetItemsResult(new InternalItemsQuery(user)
            {
                Recursive = true,
                ItemIds = parentSeriesIds,
                IncludeItemTypes = [BaseItemKind.Series],
                CollapseBoxSetItems = false,
                DtoOptions = options,
                EnableTotalRecordCount = false,
            }).Items.Where(item => entityAccess.IsVisibleStandalone(item, user)).DistinctBy(i => i.Id).ToArray();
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
        return Ok(new { ContinueWatching = dto.GetBaseItemDtos(resume.Items, options, user),
            NextUp = dto.GetBaseItemDtos(next.Items, options, user),
            ParentSeries = parentSeriesDtos,
            LatestMovies = Dtos(Latest([BaseItemKind.Movie], Guid.Empty).Select(Representative).OfType<BaseItem>()),
            LatestShows = Dtos(NewestFirst(showGroups, limit)) });
    }

    [HttpGet("Detail/{id}")]
    public async Task<IActionResult> Detail(
        string id,
        [FromQuery] string? seasonId = null,
        [FromQuery] bool includeSimilar = false,
        [FromQuery] int limit = 12,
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

        var etag = CompanionDetailSupport.ComputeDetailETag(user, root, resolvedSeasonId, seasons, sortedEpisodes, userDataMap);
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

        void AppendClips(BaseItem scopeItem, BaseItemDto scopeDto)
        {
            var key = scopeItem.Id.ToString("N");
            if ((scopeDto.LocalTrailerCount ?? 0) > 0)
            {
                var trailers = entityAccess.GetLocalTrailers(scopeItem, user);
                localTrailers[key] = trailers
                    .Select(clip => dto.GetBaseItemDto(clip, fullOptions, user, scopeItem))
                    .ToArray();
            }
            if ((scopeDto.SpecialFeatureCount ?? 0) > 0)
            {
                var features = entityAccess.GetSpecialFeatures(scopeItem, user);
                specialFeatures[key] = features
                    .Select(clip => dto.GetBaseItemDto(clip, fullOptions, user, scopeItem))
                    .ToArray();
            }
        }

        AppendClips(root, itemDto);
        for (var i = 0; i < seasons.Count && i < seasonDtos.Length; i++)
        {
            AppendClips(seasons[i], seasonDtos[i]);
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
        });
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
                RemovedIds = batch.Ids.Where(id => !visible.Contains(id)).Select(id => id.ToString("N")).ToArray() });
        }
        catch (CursorExpiredException) { return StatusCode(410); }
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
