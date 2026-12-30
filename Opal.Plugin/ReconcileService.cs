using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace Opal.Plugin;

/// Deterministic partitioned reconciliation buckets and compact inventory DTOs for Opal.
public static class ReconcileService
{
    public const string BucketScheme = "kind-hex1-v1";
    public const int MaxBucketsPerRequest = 16;

    public static readonly BaseItemKind[] OrderedKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Series,
        BaseItemKind.Season,
        BaseItemKind.Episode,
    ];

    private static readonly Dictionary<string, BaseItemKind> KindByName = new(StringComparer.Ordinal)
    {
        ["Movie"] = BaseItemKind.Movie,
        ["Series"] = BaseItemKind.Series,
        ["Season"] = BaseItemKind.Season,
        ["Episode"] = BaseItemKind.Episode,
    };

    private static readonly DtoOptions MovieSeriesDtoOptions = new()
    {
        Fields =
        [
            ItemFields.Overview,
            ItemFields.Genres,
            ItemFields.DateCreated,
            ItemFields.Studios,
            ItemFields.OriginalTitle,
            ItemFields.RemoteTrailers,
            ItemFields.ProviderIds,
        ],
        EnableUserData = true,
        EnableImages = true,
        ImageTypes = [ImageType.Primary, ImageType.Backdrop, ImageType.Thumb, ImageType.Logo],
    };

    private static readonly DtoOptions SeasonDtoOptions = new()
    {
        Fields = [ItemFields.DateCreated, ItemFields.OriginalTitle, ItemFields.RemoteTrailers],
        EnableUserData = true,
        EnableImages = true,
        ImageTypes = [ImageType.Primary, ImageType.Thumb],
    };

    private static readonly DtoOptions EpisodeDtoOptions = new()
    {
        Fields = [ItemFields.DateCreated, ItemFields.OriginalTitle],
        EnableUserData = true,
        EnableImages = true,
        ImageTypes = [ImageType.Primary],
    };

    public static string FormatId(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    public static int KindOrder(BaseItemKind kind) => kind switch
    {
        BaseItemKind.Movie => 0,
        BaseItemKind.Series => 1,
        BaseItemKind.Season => 2,
        BaseItemKind.Episode => 3,
        _ => int.MaxValue,
    };

    public static string? KindName(BaseItemKind kind) => kind switch
    {
        BaseItemKind.Movie => "Movie",
        BaseItemKind.Series => "Series",
        BaseItemKind.Season => "Season",
        BaseItemKind.Episode => "Episode",
        _ => null,
    };

    public static bool TryParseKind(string? raw, out BaseItemKind kind)
    {
        if (raw is not null && KindByName.TryGetValue(raw, out kind))
        {
            return true;
        }
        kind = default;
        return false;
    }

    /// Maps an item to one of 64 deterministic buckets: `{Kind}:{hexNibble}` (`0`..`f`).
    public static string BucketKey(BaseItemKind kind, Guid id) => BucketKey(kind, FormatId(id));

    public static string BucketKey(BaseItemKind kind, string normalizedId)
    {
        var kindName = KindName(kind) ?? kind.ToString();
        var clean = normalizedId.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var nibble = '0';
        if (clean.Length > 0)
        {
            var c = clean[0];
            if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))
            {
                nibble = c;
            }
            else
            {
                var hex = (byte)c & 0x0f;
                nibble = (char)(hex < 10 ? '0' + hex : 'a' + (hex - 10));
            }
        }
        return $"{kindName}:{nibble}";
    }

    public static bool TryParseBucketKeys(string? raw, out (BaseItemKind Kind, char Prefix, string Key)[] parsed, out string? error)
    {
        parsed = [];
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "buckets must not be empty.";
            return false;
        }

        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > MaxBucketsPerRequest)
        {
            error = $"buckets must contain between 1 and {MaxBucketsPerRequest} keys.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(BaseItemKind, char, string)>(parts.Length);
        foreach (var part in parts)
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || colon != part.Length - 2)
            {
                error = $"Invalid bucket key '{part}'.";
                return false;
            }
            var kindText = part[..colon];
            var prefix = char.ToLowerInvariant(part[colon + 1]);
            var validHex = (prefix >= '0' && prefix <= '9') || (prefix >= 'a' && prefix <= 'f');
            if (!TryParseKind(kindText, out var kind) || !validHex)
            {
                error = $"Invalid bucket key '{part}'.";
                return false;
            }
            var canonical = $"{KindName(kind)}:{prefix}";
            if (seen.Add(canonical))
            {
                result.Add((kind, prefix, canonical));
            }
        }
        parsed = result.ToArray();
        return true;
    }

    public static long DateLastSavedTicks(BaseItem item)
    {
        var saved = item.DateLastSaved;
        if (saved == default)
        {
            saved = item.DateModified;
        }
        return saved == default ? 0 : saved.ToUniversalTime().Ticks;
    }

    public static string UserDataFingerprint(
        bool played,
        bool isFavorite,
        long playbackPositionTicks,
        int? unplayedItemCount,
        DateTime? lastPlayedDate)
    {
        long lastPlayedSec = lastPlayedDate is { } dt && dt != default
            ? new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()).ToUnixTimeSeconds()
            : -1;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{(played ? 1 : 0)}:{(isFavorite ? 1 : 0)}:{playbackPositionTicks}:{unplayedItemCount ?? -1}:{lastPlayedSec}");
    }

    public static string UserDataFingerprint(UserItemDataDto? dto) =>
        dto is null
            ? "0:0:0:-1:-1"
            : UserDataFingerprint(
                dto.Played,
                dto.IsFavorite,
                dto.PlaybackPositionTicks,
                dto.UnplayedItemCount,
                dto.LastPlayedDate);

    public static string UserDataFingerprint(UserItemData? data) =>
        data is null
            ? "0:0:0:-1:-1"
            : UserDataFingerprint(
                data.Played,
                data.IsFavorite,
                data.PlaybackPositionTicks,
                null,
                data.LastPlayedDate);

    /// Deterministic 128-bit SHA-256 hex digest over sorted `(Id, DateLastSavedTicks, UserDataHash)` rows.
    public static string ComputeBucketHash(IEnumerable<ReconcileItemDigest> entries)
    {
        var sorted = entries.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in sorted)
        {
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.Id}|{entry.DateLastSavedTicks}|{entry.UserDataHash}\n");
            hasher.AppendData(Encoding.UTF8.GetBytes(line));
        }
        var digest = hasher.GetHashAndReset();
        return Convert.ToHexString(digest, 0, 16).ToLowerInvariant();
    }

    public static ReconcileBucketDto[] ComputeBuckets(
        IReadOnlyList<BaseItem> items,
        User user,
        IUserDataManager userData)
    {
        var moviesAndEpisodes = new List<BaseItem>();
        var containers = new List<BaseItem>();
        foreach (var item in items)
        {
            if (item is Movie or Episode)
            {
                moviesAndEpisodes.Add(item);
            }
            else if (item is Series or Season)
            {
                containers.Add(item);
            }
        }

        var batchUserData = moviesAndEpisodes.Count > 0
            ? userData.GetUserDataBatch(moviesAndEpisodes, user)
            : null;

        var grouped = new Dictionary<string, List<ReconcileItemDigest>>(StringComparer.Ordinal);
        void AddEntry(BaseItem item, BaseItemKind kind, string userHash)
        {
            var id = FormatId(item.Id);
            var key = BucketKey(kind, id);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = [];
                grouped[key] = list;
            }
            list.Add(new ReconcileItemDigest(id, DateLastSavedTicks(item), userHash));
        }

        foreach (var item in moviesAndEpisodes)
        {
            var kind = item is Movie ? BaseItemKind.Movie : BaseItemKind.Episode;
            UserItemData? data = null;
            if (batchUserData is not null && batchUserData.TryGetValue(item.Id, out var fromBatch))
            {
                data = fromBatch;
            }
            else
            {
                data = userData.GetUserData(user, item);
            }
            AddEntry(item, kind, UserDataFingerprint(data));
        }

        foreach (var item in containers)
        {
            var kind = item is Series ? BaseItemKind.Series : BaseItemKind.Season;
            var dto = userData.GetUserDataDto(item, user);
            AddEntry(item, kind, UserDataFingerprint(dto));
        }

        return grouped
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new ReconcileBucketDto(kv.Key, kv.Value.Count, ComputeBucketHash(kv.Value)))
            .ToArray();
    }

    public static BaseItemKind? ItemKindOf(BaseItem item) => item switch
    {
        Movie => BaseItemKind.Movie,
        Series => BaseItemKind.Series,
        Season => BaseItemKind.Season,
        Episode => BaseItemKind.Episode,
        _ => null,
    };

    /// Keyset-orders items by `(KindOrder, canonical lowercase Id)` and slices strictly after `(afterKind, afterId)`.
    public static KeysetSlice SliceByKeyset(
        IEnumerable<BaseItem> items,
        BaseItemKind? afterKind,
        string? afterId,
        int limit)
    {
        var normalizedAfterId = afterId?.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var ordered = items
            .Select(item => (Item: item, Kind: ItemKindOf(item), Id: FormatId(item.Id)))
            .Where(entry => entry.Kind is not null)
            .Select(entry => (entry.Item, Kind: entry.Kind!.Value, Order: KindOrder(entry.Kind.Value), entry.Id))
            .OrderBy(entry => entry.Order)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .DistinctBy(entry => entry.Id, StringComparer.Ordinal)
            .ToArray();

        var totalTitles = ordered.Count(entry => entry.Kind is BaseItemKind.Movie or BaseItemKind.Series);
        var totalEpisodes = ordered.Count(entry => entry.Kind == BaseItemKind.Episode);

        IEnumerable<(BaseItem Item, BaseItemKind Kind, int Order, string Id)> filtered = ordered;
        if (afterKind is { } ak && !string.IsNullOrEmpty(normalizedAfterId))
        {
            var afterOrder = KindOrder(ak);
            filtered = ordered.Where(entry =>
                entry.Order > afterOrder
                || (entry.Order == afterOrder && string.CompareOrdinal(entry.Id, normalizedAfterId) > 0));
        }

        var taken = filtered.Take(limit + 1).ToArray();
        var hasMore = taken.Length > limit;
        var pageEntries = hasMore ? taken[..limit] : taken;
        string? nextKind = null;
        string? nextId = null;
        if (hasMore && pageEntries.Length > 0)
        {
            var last = pageEntries[^1];
            nextKind = KindName(last.Kind);
            nextId = last.Id;
        }

        return new KeysetSlice(
            pageEntries.Select(e => e.Item).ToArray(),
            hasMore,
            nextKind,
            nextId,
            totalTitles,
            totalEpisodes);
    }

    /// Converts Jellyfin items into Opal's compact inventory shape, stripping unused fields (especially for episodes).
    public static CompactInventoryItemDto[] ToCompactDtos(
        IReadOnlyList<BaseItem> items,
        IDtoService dtoService,
        User user)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var titles = new List<BaseItem>();
        var seasons = new List<BaseItem>();
        var episodes = new List<BaseItem>();
        foreach (var item in items)
        {
            switch (item)
            {
                case Movie or Series:
                    titles.Add(item);
                    break;
                case Season:
                    seasons.Add(item);
                    break;
                case Episode:
                    episodes.Add(item);
                    break;
            }
        }

        var dtoById = new Dictionary<Guid, BaseItemDto>(items.Count);
        void Populate(List<BaseItem> group, DtoOptions options)
        {
            if (group.Count == 0) return;
            var dtos = dtoService.GetBaseItemDtos(group, options, user);
            for (var i = 0; i < dtos.Count && i < group.Count; i++)
            {
                dtoById[group[i].Id] = dtos[i];
            }
        }

        Populate(titles, MovieSeriesDtoOptions);
        Populate(seasons, SeasonDtoOptions);
        Populate(episodes, EpisodeDtoOptions);

        var result = new List<CompactInventoryItemDto>(items.Count);
        foreach (var item in items)
        {
            if (!dtoById.TryGetValue(item.Id, out var full)) continue;
            result.Add(ProjectCompact(item, full));
        }
        return result.ToArray();
    }

    internal static CompactInventoryItemDto ProjectCompact(BaseItem item, BaseItemDto full)
    {
        var kind = ItemKindOf(item) ?? full.Type;
        var kindName = KindName(kind) ?? full.Type.ToString();
        var savedTicks = DateLastSavedTicks(item);
        var userData = full.UserData is null
            ? null
            : new CompactUserDataDto(
                full.UserData.PlaybackPositionTicks,
                full.UserData.PlayedPercentage,
                full.UserData.Played,
                full.UserData.IsFavorite,
                full.UserData.UnplayedItemCount,
                full.UserData.LastPlayedDate);

        if (kind == BaseItemKind.Episode)
        {
            Dictionary<string, string>? epTags = null;
            if (full.ImageTags is not null && full.ImageTags.TryGetValue(ImageType.Primary, out var epPrimary) && !string.IsNullOrEmpty(epPrimary))
            {
                epTags = new Dictionary<string, string>(1) { ["Primary"] = epPrimary };
            }
            return new CompactInventoryItemDto
            {
                Id = FormatId(item.Id),
                Name = full.Name,
                Type = kindName,
                OriginalTitle = full.OriginalTitle,
                PremiereDate = full.PremiereDate,
                DateCreated = full.DateCreated,
                CommunityRating = full.CommunityRating,
                RunTimeTicks = full.RunTimeTicks,
                SeriesId = full.SeriesId is { } sid && sid != Guid.Empty ? FormatId(sid) : null,
                SeriesName = full.SeriesName,
                SeasonId = full.SeasonId is { } snid && snid != Guid.Empty ? FormatId(snid) : null,
                ParentIndexNumber = full.ParentIndexNumber,
                IndexNumber = full.IndexNumber,
                LocationType = full.LocationType?.ToString(),
                ImageTags = epTags,
                UserData = userData,
                DateLastSavedTicks = savedTicks,
            };
        }

        if (kind == BaseItemKind.Season)
        {
            var seasonTags = FilterImageTags(full.ImageTags, ImageType.Primary, ImageType.Thumb);
            return new CompactInventoryItemDto
            {
                Id = FormatId(item.Id),
                Name = full.Name,
                Type = kindName,
                OriginalTitle = full.OriginalTitle,
                DateCreated = full.DateCreated,
                SeriesId = full.SeriesId is { } sid && sid != Guid.Empty ? FormatId(sid) : null,
                SeriesName = full.SeriesName,
                IndexNumber = full.IndexNumber,
                ImageTags = seasonTags,
                RemoteTrailers = full.RemoteTrailers is { Count: > 0 } ? full.RemoteTrailers : null,
                UserData = userData,
                DateLastSavedTicks = savedTicks,
            };
        }

        // Movie or Series: keep all fields needed for browse, search, genres, discovery, cards, trailers, and IMDb.
        var titleTags = FilterImageTags(full.ImageTags, ImageType.Primary, ImageType.Thumb, ImageType.Logo);
        string[]? backdropTags = full.BackdropImageTags is { Length: > 0 } ? [full.BackdropImageTags[0]] : null;
        return new CompactInventoryItemDto
        {
            Id = FormatId(item.Id),
            Name = full.Name,
            Type = kindName,
            OriginalTitle = full.OriginalTitle,
            Overview = full.Overview,
            ProductionYear = full.ProductionYear,
            PremiereDate = full.PremiereDate,
            DateCreated = full.DateCreated,
            OfficialRating = full.OfficialRating,
            CommunityRating = full.CommunityRating,
            CriticRating = full.CriticRating,
            Genres = full.Genres is { Length: > 0 } ? full.Genres : null,
            Studios = full.Studios is { Length: > 0 } ? full.Studios : null,
            RunTimeTicks = full.RunTimeTicks,
            ChildCount = full.ChildCount,
            Status = full.Status,
            ImageTags = titleTags,
            BackdropImageTags = backdropTags,
            ProviderIds = full.ProviderIds is { Count: > 0 } ? full.ProviderIds : null,
            RemoteTrailers = full.RemoteTrailers is { Count: > 0 } ? full.RemoteTrailers : null,
            UserData = userData,
            DateLastSavedTicks = savedTicks,
        };
    }

    private static Dictionary<string, string>? FilterImageTags(
        Dictionary<ImageType, string>? source,
        params ImageType[] allowed)
    {
        if (source is null || source.Count == 0) return null;
        Dictionary<string, string>? result = null;
        foreach (var type in allowed)
        {
            if (source.TryGetValue(type, out var tag) && !string.IsNullOrEmpty(tag))
            {
                result ??= new Dictionary<string, string>(allowed.Length);
                result[type.ToString()] = tag;
            }
        }
        return result;
    }
}

public sealed record ReconcileItemDigest(string Id, long DateLastSavedTicks, string UserDataHash);

public sealed record ReconcileBucketDto(string Key, int Count, string Hash);

public sealed record KeysetSlice(
    BaseItem[] Items,
    bool HasMore,
    string? NextAfterKind,
    string? NextAfterId,
    int TotalTitles,
    int TotalEpisodes);

public sealed record CompactUserDataDto(
    long PlaybackPositionTicks,
    double? PlayedPercentage,
    bool Played,
    bool IsFavorite,
    int? UnplayedItemCount,
    DateTime? LastPlayedDate);

public sealed class CompactInventoryItemDto
{
    public required string Id { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; init; }
    public required string Type { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OriginalTitle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Overview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ProductionYear { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? PremiereDate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTime? DateCreated { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OfficialRating { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CommunityRating { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? CriticRating { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? Genres { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public NameGuidPair[]? Studios { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? RunTimeTicks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ChildCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Status { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SeriesId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SeriesName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SeasonId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ParentIndexNumber { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? IndexNumber { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LocationType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? ImageTags { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? BackdropImageTags { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? ProviderIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyCollection<MediaUrl>? RemoteTrailers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CompactUserDataDto? UserData { get; init; }
    public long DateLastSavedTicks { get; init; }
}
