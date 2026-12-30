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
            ItemFields.LocalTrailerCount,
            ItemFields.SpecialFeatureCount,
        ],
        EnableUserData = true,
        EnableImages = true,
        ImageTypes = [ImageType.Primary, ImageType.Backdrop, ImageType.Thumb, ImageType.Logo],
    };

    private static readonly DtoOptions SeasonDtoOptions = new()
    {
        Fields =
        [
            ItemFields.DateCreated,
            ItemFields.OriginalTitle,
            ItemFields.RemoteTrailers,
            ItemFields.LocalTrailerCount,
            ItemFields.SpecialFeatureCount,
        ],
        EnableUserData = true,
        EnableImages = true,
    };

    private static readonly DtoOptions EpisodeDtoOptions = new()
    {
        Fields = [ItemFields.DateCreated, ItemFields.OriginalTitle],
        EnableUserData = true,
        EnableImages = true,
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
        var lastPlayed = full.UserData?.LastPlayedDate;
        if (lastPlayed is { } lp && lp != default)
        {
            var utc = lp.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(lp, DateTimeKind.Utc) : lp.ToUniversalTime();
            lastPlayed = new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
        }
        var userData = full.UserData is null
            ? null
            : new CompactUserDataDto(
                full.UserData.PlaybackPositionTicks,
                full.UserData.PlayedPercentage,
                full.UserData.Played,
                full.UserData.IsFavorite,
                full.UserData.UnplayedItemCount,
                lastPlayed);

        if (kind == BaseItemKind.Episode)
        {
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
                SeriesId = FormatOptionalId(full.SeriesId),
                SeriesName = full.SeriesName,
                SeasonId = FormatOptionalId(full.SeasonId),
                ParentIndexNumber = full.ParentIndexNumber,
                IndexNumber = full.IndexNumber,
                LocationType = full.LocationType?.ToString(),
                ImageTags = FilterImageTags(full.ImageTags, ImageType.Primary),
                ParentBackdropItemId = FormatOptionalId(full.ParentBackdropItemId),
                ParentBackdropImageTags = FirstTag(full.ParentBackdropImageTags),
                SeriesPrimaryImageTag = full.SeriesPrimaryImageTag,
                ParentThumbItemId = FormatOptionalId(full.ParentThumbItemId),
                ParentThumbImageTag = full.ParentThumbImageTag,
                SeriesThumbImageTag = full.SeriesThumbImageTag,
                ParentLogoItemId = FormatOptionalId(full.ParentLogoItemId),
                ParentLogoImageTag = full.ParentLogoImageTag,
                UserData = userData,
                DateLastSavedTicks = savedTicks,
            };
        }

        if (kind == BaseItemKind.Season)
        {
            return new CompactInventoryItemDto
            {
                Id = FormatId(item.Id),
                Name = full.Name,
                Type = kindName,
                OriginalTitle = full.OriginalTitle,
                DateCreated = full.DateCreated,
                SeriesId = FormatOptionalId(full.SeriesId),
                SeriesName = full.SeriesName,
                IndexNumber = full.IndexNumber,
                ImageTags = FilterImageTags(full.ImageTags, ImageType.Primary, ImageType.Thumb),
                ParentBackdropItemId = FormatOptionalId(full.ParentBackdropItemId),
                ParentBackdropImageTags = FirstTag(full.ParentBackdropImageTags),
                SeriesPrimaryImageTag = full.SeriesPrimaryImageTag,
                ParentThumbItemId = FormatOptionalId(full.ParentThumbItemId),
                ParentThumbImageTag = full.ParentThumbImageTag,
                SeriesThumbImageTag = full.SeriesThumbImageTag,
                ParentLogoItemId = FormatOptionalId(full.ParentLogoItemId),
                ParentLogoImageTag = full.ParentLogoImageTag,
                RemoteTrailers = full.RemoteTrailers ?? [],
                LocalTrailerCount = full.LocalTrailerCount,
                SpecialFeatureCount = full.SpecialFeatureCount,
                UserData = userData,
                DateLastSavedTicks = savedTicks,
            };
        }

        // Movie or Series: emit empty collections so thin sync clears removed fields on the client.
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
            Genres = full.Genres ?? [],
            Studios = full.Studios ?? [],
            RunTimeTicks = full.RunTimeTicks,
            ChildCount = full.ChildCount,
            Status = full.Status,
            ImageTags = FilterImageTags(full.ImageTags, ImageType.Primary, ImageType.Thumb, ImageType.Logo),
            BackdropImageTags = FirstTag(full.BackdropImageTags) ?? [],
            ProviderIds = full.ProviderIds ?? [],
            RemoteTrailers = full.RemoteTrailers ?? [],
            LocalTrailerCount = full.LocalTrailerCount,
            SpecialFeatureCount = full.SpecialFeatureCount,
            UserData = userData,
            DateLastSavedTicks = savedTicks,
        };
    }

    private static string? FormatOptionalId(Guid? id) =>
        id is { } g && g != Guid.Empty ? FormatId(g) : null;

    private static string[]? FirstTag(string[]? tags) =>
        tags is { Length: > 0 } ? [tags[0]] : null;

    private static Dictionary<string, string> FilterImageTags(
        Dictionary<ImageType, string>? source,
        params ImageType[] allowed)
    {
        var result = new Dictionary<string, string>(allowed.Length);
        if (source is null || source.Count == 0) return result;
        foreach (var type in allowed)
        {
            if (source.TryGetValue(type, out var tag) && !string.IsNullOrEmpty(tag))
            {
                result[type.ToString()] = tag;
            }
        }
        return result;
    }
}

/// Bounded, policy-scoped, short-TTL LRU cache storing only lightweight sorted `(Id, Guid)` slices per kind.
public sealed class InventoryIndexCache(int maxEntries = InventoryIndexCache.DefaultMaxEntries, TimeSpan? ttl = null)
{
    public const int DefaultMaxEntries = 16;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(2);

    private readonly int maxEntries = Math.Max(1, maxEntries);
    private readonly TimeSpan ttl = ttl ?? DefaultTtl;
    private readonly object gate = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> map = [];
    private readonly LinkedList<CacheEntry> lru = new();

    private readonly record struct CacheKey(Guid UserId, string PolicyHash, BaseItemKind Kind);
    private sealed record CacheEntry(CacheKey Key, (string Id, Guid Guid)[] Items, DateTime ExpiresAtUtc);

    public bool TryGet(Guid userId, string policyHash, BaseItemKind kind, out (string Id, Guid Guid)[] items)
    {
        var key = new CacheKey(userId, policyHash, kind);
        lock (gate)
        {
            if (map.TryGetValue(key, out var node))
            {
                if (DateTime.UtcNow <= node.Value.ExpiresAtUtc)
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                    items = node.Value.Items;
                    return true;
                }
                map.Remove(key);
                lru.Remove(node);
            }
        }
        items = [];
        return false;
    }

    public void Set(Guid userId, string policyHash, BaseItemKind kind, (string Id, Guid Guid)[] items)
    {
        var key = new CacheKey(userId, policyHash, kind);
        var entry = new CacheEntry(key, items, DateTime.UtcNow + ttl);
        lock (gate)
        {
            if (map.TryGetValue(key, out var existing))
            {
                lru.Remove(existing);
                existing.Value = entry;
                lru.AddFirst(existing);
                return;
            }
            var node = lru.AddFirst(entry);
            map[key] = node;
            while (lru.Count > maxEntries && lru.Last is { } oldest)
            {
                map.Remove(oldest.Value.Key);
                lru.RemoveLast();
            }
        }
    }

    public void Remove(Guid userId, string policyHash, BaseItemKind kind)
    {
        var key = new CacheKey(userId, policyHash, kind);
        lock (gate)
        {
            if (map.Remove(key, out var node))
            {
                lru.Remove(node);
            }
        }
    }

    public void InvalidateUser(Guid userId)
    {
        lock (gate)
        {
            var node = lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.UserId == userId)
                {
                    map.Remove(node.Value.Key);
                    lru.Remove(node);
                }
                node = next;
            }
        }
    }

    public static int FindFirstAfter<T>(T[] sorted, Func<T, string> idSelector, string? normalizedAfterId)
    {
        if (string.IsNullOrEmpty(normalizedAfterId)) return 0;
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (string.CompareOrdinal(idSelector(sorted[mid]), normalizedAfterId) <= 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        return lo;
    }
}

public sealed record ReconcileItemDigest(string Id, long DateLastSavedTicks, string UserDataHash);

public sealed record ReconcileBucketDto(string Key, int Count, string Hash);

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentBackdropItemId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string[]? ParentBackdropImageTags { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SeriesPrimaryImageTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentThumbItemId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentThumbImageTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SeriesThumbImageTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentLogoItemId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ParentLogoImageTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, string>? ProviderIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyCollection<MediaUrl>? RemoteTrailers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LocalTrailerCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? SpecialFeatureCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CompactUserDataDto? UserData { get; init; }
    public long DateLastSavedTicks { get; init; }
}
