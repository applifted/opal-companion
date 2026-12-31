using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Primitives;

namespace Opal.Plugin;

internal interface ICompanionEntityAccess
{
    IReadOnlyList<BaseItem> GetSeasons(Series series, User user, DtoOptions options);
    IReadOnlyList<BaseItem> GetEpisodes(Series series, User user, DtoOptions options, bool includeMissing);
    IReadOnlyList<BaseItem> GetLocalTrailers(BaseItem item, User user);
    IReadOnlyList<BaseItem> GetSpecialFeatures(BaseItem item, User user);
    bool IsVisibleStandalone(BaseItem item, User user);
    IReadOnlyList<Tuple<LinkedChild, BaseItem>> GetManageableItems(Playlist playlist);
    Task RefreshMetadataAsync(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken);
}

internal sealed class JellyfinCompanionEntityAccess : ICompanionEntityAccess
{
    public static JellyfinCompanionEntityAccess Instance { get; } = new();

    public IReadOnlyList<BaseItem> GetSeasons(Series series, User user, DtoOptions options) =>
        series.GetSeasons(user, options);

    public IReadOnlyList<BaseItem> GetEpisodes(Series series, User user, DtoOptions options, bool includeMissing) =>
        series.GetEpisodes(user, options, includeMissing).ToList();

    public IReadOnlyList<BaseItem> GetLocalTrailers(BaseItem item, User user) =>
        item.GetExtras([ExtraType.Trailer], user).ToList();

    public IReadOnlyList<BaseItem> GetSpecialFeatures(BaseItem item, User user) =>
        item.GetExtras(user)
            .Where(i => i.ExtraType.HasValue && BaseItem.DisplayExtraTypes.Contains(i.ExtraType.Value))
            .ToList();

    public bool IsVisibleStandalone(BaseItem item, User user) => item.IsVisibleStandalone(user);

    public IReadOnlyList<Tuple<LinkedChild, BaseItem>> GetManageableItems(Playlist playlist) =>
        playlist.GetManageableItems();

    public Task RefreshMetadataAsync(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        item.RefreshMetadata(options, cancellationToken);
}

public sealed class HydrateRequest
{
    public string[]? ItemIds { get; set; }
}

public sealed class CompanionDetailResponse
{
    public required BaseItemDto Item { get; set; }
    public BaseItemDto? OpenedEpisode { get; set; }
    public BaseItemDto[] Seasons { get; set; } = [];
    public BaseItemDto[] Episodes { get; set; } = [];
    public string? SelectedSeasonId { get; set; }
    public string? ActionEpisodeId { get; set; }
    public BaseItemDto[]? Similar { get; set; }
    public Dictionary<string, BaseItemDto[]> LocalTrailers { get; set; } = [];
    public Dictionary<string, BaseItemDto[]> SpecialFeatures { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, PlaybackStartupHintsDto>? PlaybackHints { get; set; }
}

public sealed class CompanionHydrateShow
{
    public required BaseItemDto Item { get; set; }
    public BaseItemDto[] Seasons { get; set; } = [];
    public BaseItemDto[] Episodes { get; set; } = [];
}

public sealed class CompanionHydrateResponse
{
    public BaseItemDto[] Movies { get; set; } = [];
    public CompanionHydrateShow[] Shows { get; set; } = [];
}

/// Maps episodes to listed seasons, matching Opal's SeasonLookup semantics
/// (explicit listed SeasonId first, then unique season index number).
internal sealed class SeasonLookup
{
    private readonly HashSet<Guid> ids = [];
    private readonly Dictionary<int, Guid> uniqueNumbers = [];
    private readonly HashSet<int> duplicateNumbers = [];

    public SeasonLookup(IReadOnlyList<BaseItem> seasons)
    {
        foreach (var season in seasons)
        {
            ids.Add(season.Id);
            if (season.IndexNumber is not int number || duplicateNumbers.Contains(number))
            {
                continue;
            }
            if (uniqueNumbers.ContainsKey(number))
            {
                uniqueNumbers.Remove(number);
                duplicateNumbers.Add(number);
            }
            else
            {
                uniqueNumbers[number] = season.Id;
            }
        }
    }

    public bool Contains(Guid seasonId) => ids.Contains(seasonId);

    public Guid? SeasonIdFor(Episode episode)
    {
        if (episode.SeasonId != Guid.Empty && ids.Contains(episode.SeasonId))
        {
            return episode.SeasonId;
        }
        return episode.ParentIndexNumber is int number && uniqueNumbers.TryGetValue(number, out var mapped)
            ? mapped
            : null;
    }
}

/// Matches Opal's PrimaryAction.nextEpisodeImpl selection rules.
internal static class CompanionEpisodeSelector
{
    public static List<Episode> SortEpisodes(IEnumerable<Episode> episodes) =>
        episodes
            .OrderBy(ep => ep.ParentIndexNumber ?? 0)
            .ThenBy(ep => ep.IndexNumber ?? 0)
            .ThenBy(ep => ep.Id.ToString("N"), StringComparer.Ordinal)
            .ToList();

    public static bool HasFile(Episode episode) =>
        CompanionDetailSupport.SafeLocationType(episode) != LocationType.Virtual && !episode.IsVirtualItem;

    private static List<Episode> ViewingOrder(IReadOnlyList<Episode> sortedEpisodes)
    {
        var available = sortedEpisodes.Where(HasFile).ToList();
        var main = available.Where(ep => ep.ParentIndexNumber != 0).ToList();
        return main.Count > 0 ? main : available;
    }

    private static (bool Played, long PositionTicks, DateTime? LastPlayedDate) State(
        Episode episode,
        IReadOnlyDictionary<Guid, UserItemData> userDataMap)
    {
        if (userDataMap.TryGetValue(episode.Id, out var data) && data is not null)
        {
            return (data.Played, data.PlaybackPositionTicks, data.LastPlayedDate);
        }
        return (false, 0, null);
    }

    private static int? LastFinishedIndex(
        IReadOnlyList<Episode> episodes,
        IReadOnlyDictionary<Guid, UserItemData> userDataMap)
    {
        int? lastFinished = null;
        var lastFinishedDate = DateTime.MinValue;
        for (var i = 0; i < episodes.Count; i++)
        {
            var (played, ticks, lastPlayed) = State(episodes[i], userDataMap);
            var date = lastPlayed ?? DateTime.MinValue;
            if (played && ticks <= 0 && (lastFinished is null || date >= lastFinishedDate))
            {
                lastFinished = i;
                lastFinishedDate = date;
            }
        }
        return lastFinished;
    }

    public static Episode? SelectActionEpisode(
        IReadOnlyList<Episode> sortedEpisodes,
        IReadOnlyDictionary<Guid, UserItemData> userDataMap)
    {
        var episodes = ViewingOrder(sortedEpisodes);
        Episode? inProgress = null;
        var inProgressDate = DateTime.MinValue;
        DateTime? inProgressLastPlayed = null;

        foreach (var episode in sortedEpisodes)
        {
            if (!HasFile(episode)) continue;
            var (_, ticks, lastPlayed) = State(episode, userDataMap);
            if (ticks <= 0) continue;
            var date = lastPlayed ?? DateTime.MinValue;
            if (inProgress is null || date > inProgressDate)
            {
                inProgress = episode;
                inProgressDate = date;
                inProgressLastPlayed = lastPlayed;
            }
        }

        var lastFinished = LastFinishedIndex(episodes, userDataMap);
        if (inProgress is not null)
        {
            var finishedSince = false;
            if (lastFinished is int idx && inProgressLastPlayed is DateTime resumed)
            {
                var (_, _, doneDate) = State(episodes[idx], userDataMap);
                if (doneDate is DateTime done && done > resumed)
                {
                    finishedSince = true;
                }
            }
            if (!finishedSince)
            {
                return inProgress;
            }
        }

        if (lastFinished is int finishedIndex)
        {
            for (var i = finishedIndex + 1; i < episodes.Count; i++)
            {
                if (!State(episodes[i], userDataMap).Played)
                {
                    return episodes[i];
                }
            }
            for (var i = 0; i < episodes.Count; i++)
            {
                if (!State(episodes[i], userDataMap).Played)
                {
                    return episodes[i];
                }
            }
            return finishedIndex + 1 < episodes.Count
                ? episodes[finishedIndex + 1]
                : episodes.Count > 0 ? episodes[0] : null;
        }

        return episodes.Count > 0 ? episodes[0] : null;
    }

    public static List<Episode> SelectHydrationEpisodes(
        IReadOnlyList<Episode> sortedEpisodes,
        IReadOnlyDictionary<Guid, UserItemData> userDataMap)
    {
        var action = SelectActionEpisode(sortedEpisodes, userDataMap);
        if (action is null)
        {
            return [];
        }

        var viewingOrder = ViewingOrder(sortedEpisodes);
        var actionIndex = viewingOrder.FindIndex(ep => ep.Id == action.Id);
        if (actionIndex >= 0)
        {
            return viewingOrder.Skip(actionIndex).Take(4).ToList();
        }

        // Part-watched special (season 0) outside main viewing order: include it plus up to 3 main episodes.
        var result = new List<Episode>(4) { action };
        var lastFinished = LastFinishedIndex(viewingOrder, userDataMap);
        var startIndex = 0;
        if (lastFinished is int finishedIndex)
        {
            var found = -1;
            for (var i = finishedIndex + 1; i < viewingOrder.Count; i++)
            {
                if (!State(viewingOrder[i], userDataMap).Played)
                {
                    found = i;
                    break;
                }
            }
            if (found < 0)
            {
                for (var i = 0; i < viewingOrder.Count; i++)
                {
                    if (!State(viewingOrder[i], userDataMap).Played)
                    {
                        found = i;
                        break;
                    }
                }
            }
            startIndex = found >= 0
                ? found
                : (finishedIndex + 1 < viewingOrder.Count ? finishedIndex + 1 : 0);
        }

        for (var i = startIndex; i < viewingOrder.Count && result.Count < 4; i++)
        {
            if (viewingOrder[i].Id != action.Id)
            {
                result.Add(viewingOrder[i]);
            }
        }
        return result;
    }
}

internal static class CompanionDetailSupport
{
    public static LocationType SafeLocationType(BaseItem item)
    {
        try
        {
            return item.LocationType;
        }
        catch (NullReferenceException)
        {
            return string.IsNullOrEmpty(item.Path) ? LocationType.Virtual : LocationType.FileSystem;
        }
    }

    public static string ComputeDetailETag(
        User user,
        BaseItem root,
        Guid? resolvedSeasonId,
        IReadOnlyList<BaseItem> seasons,
        IReadOnlyList<Episode> sortedEpisodes,
        IReadOnlyDictionary<Guid, UserItemData> userDataMap,
        bool includePlaybackHints = false,
        bool includeExtras = false)
    {
        var sb = new StringBuilder(256);
        sb.Append("v1|")
            .Append(user.Id.ToString("N")).Append('|')
            .Append(user.DisplayMissingEpisodes ? '1' : '0').Append('|')
            .Append(root.Id.ToString("N")).Append('|')
            .Append(resolvedSeasonId?.ToString("N") ?? string.Empty).Append('|')
            .Append(root.DateLastSaved.Ticks).Append('|');
        AppendUserData(sb, root.Id, userDataMap);
        if (includePlaybackHints)
        {
            sb.Append("|PH:1");
        }
        if (includeExtras)
        {
            sb.Append("|EX:1");
        }

        foreach (var season in seasons)
        {
            sb.Append("|S:").Append(season.Id.ToString("N"))
                .Append(':').Append(season.DateLastSaved.Ticks)
                .Append(':');
            AppendUserData(sb, season.Id, userDataMap);
        }

        foreach (var episode in sortedEpisodes)
        {
            sb.Append("|E:").Append(episode.Id.ToString("N"))
                .Append(':').Append(episode.SeasonId.ToString("N"))
                .Append(':').Append(episode.ParentIndexNumber?.ToString() ?? string.Empty)
                .Append(':').Append(episode.IndexNumber?.ToString() ?? string.Empty)
                .Append(':').Append((int)SafeLocationType(episode))
                .Append(':').Append(episode.DateLastSaved.Ticks)
                .Append(':');
            AppendUserData(sb, episode.Id, userDataMap);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return $"\"{Convert.ToHexString(hash[..16]).ToLowerInvariant()}\"";
    }

    private static void AppendUserData(StringBuilder sb, Guid itemId, IReadOnlyDictionary<Guid, UserItemData> userDataMap)
    {
        if (!userDataMap.TryGetValue(itemId, out var data) || data is null)
        {
            sb.Append('-');
            return;
        }
        sb.Append(data.Played ? '1' : '0').Append(',')
            .Append(data.PlaybackPositionTicks).Append(',')
            .Append(data.IsFavorite ? '1' : '0').Append(',')
            .Append(data.LastPlayedDate?.Ticks.ToString() ?? string.Empty).Append(',')
            .Append(data.PlayCount);
    }

    public static bool MatchesIfNoneMatch(StringValues ifNoneMatch, string etag)
    {
        if (StringValues.IsNullOrEmpty(ifNoneMatch))
        {
            return false;
        }

        foreach (var header in ifNoneMatch)
        {
            if (string.IsNullOrWhiteSpace(header))
            {
                continue;
            }
            foreach (var raw in header.Split(','))
            {
                var token = raw.Trim();
                if (token.Length == 0)
                {
                    continue;
                }
                if (token == "*")
                {
                    return true;
                }
                if (token.StartsWith("W/", StringComparison.Ordinal))
                {
                    token = token[2..].TrimStart();
                }
                if (string.Equals(token, etag, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
