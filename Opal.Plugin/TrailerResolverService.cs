using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Opal.Plugin;

public sealed class CompanionTrailersResponse
{
    public CompanionTrailerDto[] Trailers { get; set; } = [];
}

public sealed class CompanionTrailerDto
{
    public required string Id { get; set; }
    public required string Title { get; set; }
    public required string Url { get; set; }
    public required string MimeType { get; set; }
    public int? Height { get; set; }
    public string? Quality { get; set; }
    public int? DurationSeconds { get; set; }
    public string? ThumbnailUrl { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public sealed partial class TrailerResolverService : IDisposable
{
    internal const string DefaultEndpoint = "https://caching.graphql.imdb.com/";
    internal const int DefaultMaxCacheEntries = 512;
    private const int MaxTrailersPerTitle = 6;
    private const string TrailerContentTypeId = "amzn1.imdb.video.contenttype.trailer";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    internal static readonly TimeSpan DefaultUpstreamTimeout = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan DefaultPositiveCacheMaxTtl = TimeSpan.FromHours(6);
    internal static readonly TimeSpan DefaultPositiveCacheFallbackTtl = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DefaultExpirySafetyMargin = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan DefaultNegativeCacheTtl = TimeSpan.FromMinutes(20);

    private const string GraphQlQuery =
        """
        query($id: ID!) {
          title(id: $id) {
            id
            latestTrailer {
              id
              name { value }
              runtime { value }
              thumbnail { url }
              contentType { id displayName { value } }
              playbackURLs { displayName { value } url videoDefinition videoMimeType }
            }
            primaryVideos(first: 10) {
              edges {
                node {
                  id
                  name { value }
                  runtime { value }
                  thumbnail { url }
                  contentType { id displayName { value } }
                  playbackURLs { displayName { value } url videoDefinition videoMimeType }
                }
              }
            }
          }
        }
        """;

    private readonly ILogger<TrailerResolverService> logger;
    private readonly IHttpClientFactory? httpClientFactory;
    private readonly HttpClient? fallbackHttpClient;
    private readonly bool ownsHttpClient;
    private readonly Uri endpointUri;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan upstreamTimeout;
    private readonly TimeSpan positiveCacheMaxTtl;
    private readonly TimeSpan positiveCacheFallbackTtl;
    private readonly TimeSpan expirySafetyMargin;
    private readonly TimeSpan negativeCacheTtl;
    private readonly int maxCacheEntries;

    private readonly object gate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> cacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> cacheOrder = new();
    private readonly Dictionary<string, InFlightRequest> inFlight = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource disposeCts = new();
    private bool disposed;

    [ActivatorUtilitiesConstructor]
    public TrailerResolverService(
        ILogger<TrailerResolverService> logger,
        IHttpClientFactory? httpClientFactory = null)
        : this(
            logger,
            httpClient: httpClientFactory is null ? CreateDefaultHttpClient() : null,
            httpClientFactory: httpClientFactory,
            ownsHttpClient: httpClientFactory is null)
    {
    }

    internal TrailerResolverService(
        ILogger<TrailerResolverService> logger,
        HttpClient? httpClient,
        IHttpClientFactory? httpClientFactory = null,
        TimeProvider? timeProvider = null,
        TimeSpan? upstreamTimeout = null,
        TimeSpan? positiveCacheMaxTtl = null,
        TimeSpan? positiveCacheFallbackTtl = null,
        TimeSpan? expirySafetyMargin = null,
        TimeSpan? negativeCacheTtl = null,
        int maxCacheEntries = DefaultMaxCacheEntries,
        string endpoint = DefaultEndpoint,
        bool ownsHttpClient = false)
    {
        this.logger = logger;
        this.httpClientFactory = httpClientFactory;
        this.fallbackHttpClient = httpClient;
        this.ownsHttpClient = ownsHttpClient;
        this.endpointUri = new Uri(endpoint, UriKind.Absolute);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.upstreamTimeout = upstreamTimeout ?? DefaultUpstreamTimeout;
        this.positiveCacheMaxTtl = positiveCacheMaxTtl ?? DefaultPositiveCacheMaxTtl;
        this.positiveCacheFallbackTtl = positiveCacheFallbackTtl ?? DefaultPositiveCacheFallbackTtl;
        this.expirySafetyMargin = expirySafetyMargin ?? DefaultExpirySafetyMargin;
        this.negativeCacheTtl = negativeCacheTtl ?? DefaultNegativeCacheTtl;
        this.maxCacheEntries = Math.Max(1, maxCacheEntries);
    }

    private static HttpClient CreateDefaultHttpClient() =>
        new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All,
        }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    public void Dispose()
    {
        List<InFlightRequest>? active = null;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            cacheMap.Clear();
            cacheOrder.Clear();
            if (inFlight.Count > 0)
            {
                active = [.. inFlight.Values];
                inFlight.Clear();
            }
        }

        disposeCts.Cancel();
        if (active is not null)
        {
            foreach (var request in active)
            {
                request.CancelUpstream();
            }
        }

        disposeCts.Dispose();
        if (ownsHttpClient)
        {
            fallbackHttpClient?.Dispose();
        }
    }

    public static bool TryExtractImdbId(BaseItem? item, out string imdbId)
    {
        imdbId = string.Empty;
        if (item?.ProviderIds is null) return false;

        foreach (var (key, value) in item.ProviderIds)
        {
            if (string.Equals(key, "Imdb", StringComparison.OrdinalIgnoreCase))
            {
                return TryNormalizeImdbId(value, out imdbId);
            }
        }

        return false;
    }

    public static bool TryNormalizeImdbId(string? raw, out string imdbId)
    {
        imdbId = string.Empty;
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !ImdbIdRegex().IsMatch(trimmed))
        {
            return false;
        }

        imdbId = trimmed.ToLowerInvariant();
        return true;
    }

    public async Task<CompanionTrailerDto[]> ResolveByImdbIdAsync(
        string? rawImdbId,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeImdbId(rawImdbId, out var imdbId))
        {
            return [];
        }

        cancellationToken.ThrowIfCancellationRequested();

        InFlightRequest request;
        var startedNew = false;

        lock (gate)
        {
            if (disposed) return [];

            if (TryGetCachedLocked(imdbId, timeProvider.GetUtcNow(), out var cached))
            {
                return cached;
            }

            if (inFlight.TryGetValue(imdbId, out var existing))
            {
                request = existing;
                request.WaiterCount++;
            }
            else
            {
                request = new InFlightRequest(disposeCts.Token, upstreamTimeout) { WaiterCount = 1 };
                inFlight[imdbId] = request;
                startedNew = true;
            }
        }

        if (startedNew)
        {
            _ = RunUpstreamFetchAsync(imdbId, request);
        }

        try
        {
            return await request.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            var shouldCancelUpstream = false;
            lock (gate)
            {
                request.WaiterCount--;
                if (request.WaiterCount <= 0 && !request.Completion.Task.IsCompleted)
                {
                    if (inFlight.TryGetValue(imdbId, out var current) && ReferenceEquals(current, request))
                    {
                        inFlight.Remove(imdbId);
                    }
                    shouldCancelUpstream = true;
                }
            }

            if (shouldCancelUpstream)
            {
                request.CancelUpstream();
            }
        }
    }

    private async Task RunUpstreamFetchAsync(string imdbId, InFlightRequest request)
    {
        CompanionTrailerDto[] result = [];
        var cacheable = false;

        try
        {
            (result, cacheable) = await FetchFromUpstreamAsync(imdbId, request.UpstreamToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Unexpected error resolving trailers for {ImdbId}", imdbId);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (gate)
            {
                if (inFlight.TryGetValue(imdbId, out var current) && ReferenceEquals(current, request))
                {
                    inFlight.Remove(imdbId);
                }

                if (!disposed && cacheable)
                {
                    StoreCacheLocked(imdbId, result, timeProvider.GetUtcNow());
                }
            }

            request.Completion.TrySetResult(result);
            request.Dispose();
        }
    }

    private bool TryGetCachedLocked(string imdbId, DateTimeOffset now, out CompanionTrailerDto[] trailers)
    {
        if (!cacheMap.TryGetValue(imdbId, out var node))
        {
            trailers = [];
            return false;
        }

        if (node.Value.ExpiresAtUtc <= now)
        {
            cacheOrder.Remove(node);
            cacheMap.Remove(imdbId);
            trailers = [];
            return false;
        }

        if (!ReferenceEquals(cacheOrder.First, node))
        {
            cacheOrder.Remove(node);
            cacheOrder.AddFirst(node);
        }

        trailers = node.Value.Trailers;
        return true;
    }

    private void StoreCacheLocked(string imdbId, CompanionTrailerDto[] trailers, DateTimeOffset now)
    {
        DateTimeOffset expiresAt;
        if (trailers.Length == 0)
        {
            expiresAt = now + negativeCacheTtl;
        }
        else
        {
            var earliestUrlExpiry = trailers.Min(t => t.ExpiresAt);
            if (earliestUrlExpiry is { } earliest)
            {
                var safeExpiry = earliest - expirySafetyMargin;
                if (safeExpiry <= now) return;

                var cappedExpiry = now + positiveCacheMaxTtl;
                expiresAt = safeExpiry < cappedExpiry ? safeExpiry : cappedExpiry;
            }
            else
            {
                expiresAt = now + positiveCacheFallbackTtl;
            }
        }

        if (cacheMap.TryGetValue(imdbId, out var existing))
        {
            cacheOrder.Remove(existing);
            cacheMap.Remove(imdbId);
        }

        var node = new LinkedListNode<CacheEntry>(new CacheEntry(imdbId, trailers, expiresAt));
        cacheOrder.AddFirst(node);
        cacheMap[imdbId] = node;

        while (cacheMap.Count > maxCacheEntries && cacheOrder.Last is { } oldest)
        {
            cacheOrder.RemoveLast();
            cacheMap.Remove(oldest.Value.ImdbId);
        }
    }

    private async Task<(CompanionTrailerDto[] Trailers, bool Cacheable)> FetchFromUpstreamAsync(
        string imdbId,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory?.CreateClient() ?? fallbackHttpClient!;
        var payload = JsonSerializer.Serialize(new { query = GraphQlQuery, variables = new { id = imdbId } });

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("x-imdb-client-name", "imdb-web-next");
        request.Headers.TryAddWithoutValidation("Origin", "https://www.imdb.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.imdb.com/");

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Trailer lookup returned HTTP {StatusCode} for {ImdbId}", (int)response.StatusCode, imdbId);
                return ([], false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var envelope = await JsonSerializer.DeserializeAsync<GraphQlEnvelope>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return ParseEnvelope(envelope, timeProvider.GetUtcNow());
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or JsonException or IOException)
        {
            logger.LogDebug(ex, "Trailer lookup failed for {ImdbId}", imdbId);
            return ([], false);
        }
    }

    private static (CompanionTrailerDto[] Trailers, bool Cacheable) ParseEnvelope(
        GraphQlEnvelope? envelope,
        DateTimeOffset now)
    {
        if (envelope?.Data is null || envelope.Errors is { Length: > 0 })
        {
            return ([], false);
        }

        if (envelope.Data.Title is null)
        {
            return ([], true);
        }

        var trailers = new List<CompanionTrailerDto>();
        var seenVideoIds = new HashSet<string>(StringComparer.Ordinal);

        if (envelope.Data.Title.LatestTrailer is { } latest)
        {
            TryAddVideoNode(latest, requireTrailerContentType: false, now, seenVideoIds, trailers);
        }

        if (envelope.Data.Title.PrimaryVideos?.Edges is { } edges)
        {
            foreach (var edge in edges)
            {
                if (trailers.Count >= MaxTrailersPerTitle) break;
                if (edge?.Node is { } node)
                {
                    TryAddVideoNode(node, requireTrailerContentType: true, now, seenVideoIds, trailers);
                }
            }
        }

        return (trailers.ToArray(), true);
    }

    private static void TryAddVideoNode(
        GraphQlVideoNode node,
        bool requireTrailerContentType,
        DateTimeOffset now,
        HashSet<string> seenVideoIds,
        List<CompanionTrailerDto> results)
    {
        if (requireTrailerContentType
            && !string.Equals(node.ContentType?.Id, TrailerContentTypeId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(node.ContentType?.DisplayName?.Value?.Trim(), "Trailer", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var videoId = node.Id?.Trim();
        if (string.IsNullOrEmpty(videoId) || !seenVideoIds.Add(videoId) || node.PlaybackURLs is null)
        {
            return;
        }

        var best = SelectBestStream(node.PlaybackURLs, now);
        if (best is null) return;

        var title = node.Name?.Value?.Trim();
        var thumb = node.Thumbnail?.Url?.Trim();
        var thumbnailUrl = Uri.TryCreate(thumb, UriKind.Absolute, out var thumbUri)
            && string.Equals(thumbUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? thumb
                : null;

        results.Add(new CompanionTrailerDto
        {
            Id = videoId,
            Title = string.IsNullOrEmpty(title) ? "Trailer" : title,
            Url = best.Value.Url,
            MimeType = best.Value.MimeType,
            Height = best.Value.Height,
            Quality = best.Value.Quality,
            DurationSeconds = node.Runtime?.Value is > 0 ? node.Runtime.Value : null,
            ThumbnailUrl = thumbnailUrl,
            ExpiresAt = best.Value.ExpiresAt,
        });
    }

    private static SelectedStream? SelectBestStream(GraphQlPlaybackUrl[] playbackUrls, DateTimeOffset now)
    {
        SelectedStream? best = null;
        var bestScore = int.MinValue;

        foreach (var entry in playbackUrls)
        {
            var url = entry?.Url?.Trim();
            if (string.IsNullOrEmpty(url)
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var kind = ClassifyStreamKind(entry!.VideoMimeType?.Trim(), uri);
            if (kind == StreamKind.Unsupported) continue;

            var expiresAt = TryParseExpiresAt(uri);
            if (expiresAt is { } exp && exp <= now) continue;

            var (height, quality, isAuto) = ParseQuality(entry.VideoDefinition?.Trim(), entry.DisplayName?.Value?.Trim());
            var score = ScoreStream(kind, height, isAuto);
            if (score > bestScore)
            {
                bestScore = score;
                best = new SelectedStream(
                    url,
                    kind == StreamKind.Mp4 ? "video/mp4" : "application/vnd.apple.mpegurl",
                    height,
                    quality,
                    expiresAt);
            }
        }

        return best;
    }

    private static StreamKind ClassifyStreamKind(string? rawMimeType, Uri uri) => rawMimeType switch
    {
        var m when string.Equals(m, "MP4", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "video/mp4", StringComparison.OrdinalIgnoreCase) => StreamKind.Mp4,
        var m when string.Equals(m, "M3U8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "application/x-mpegURL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "application/vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase) => StreamKind.M3u8,
        null or "" when uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) => StreamKind.Mp4,
        null or "" when uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) => StreamKind.M3u8,
        _ => StreamKind.Unsupported,
    };

    private static (int? Height, string? Quality, bool IsAuto) ParseQuality(string? definition, string? displayName)
    {
        foreach (var token in new[] { definition, displayName })
        {
            if (!string.IsNullOrWhiteSpace(token)
                && HeightTokenRegex().Match(token) is { Success: true } m
                && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                && h > 0)
            {
                return (h, $"{h}p", false);
            }
        }

        if (string.Equals(definition, "DEF_SD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(displayName, "SD", StringComparison.OrdinalIgnoreCase))
        {
            return (360, "SD", false);
        }

        if (string.Equals(definition, "DEF_AUTO", StringComparison.OrdinalIgnoreCase)
            || string.Equals(displayName, "AUTO", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "AUTO", true);
        }

        return (null, !string.IsNullOrEmpty(displayName) ? displayName : definition, false);
    }

    private static int ScoreStream(StreamKind kind, int? height, bool isAuto)
    {
        // Prefer direct playable streams up to 1080p:
        // 1080p MP4 > 1080p M3U8 > 720p MP4 > 720p M3U8 > AUTO M3U8 > <720p SD > >1080p fallback.
        var formatBonus = kind == StreamKind.Mp4 ? 10 : 0;
        if (height is int h)
        {
            return h <= 1080
                ? (h >= 720 ? 100_000 : 10_000) + (h * 20) + formatBonus
                : 1_000 + formatBonus - (h / 100);
        }

        return isAuto && kind == StreamKind.M3u8 ? 50_000 : 5_000 + formatBonus;
    }

    private static DateTimeOffset? TryParseExpiresAt(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Query)) return null;
        foreach (var (key, values) in QueryHelpers.ParseQuery(uri.Query))
        {
            if (string.Equals(key, "Expires", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
                && unix > 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds(unix);
            }
        }
        return null;
    }

    [GeneratedRegex(@"^tt\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImdbIdRegex();

    [GeneratedRegex(@"(?:^|_)(\d{3,4})p$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeightTokenRegex();

    private enum StreamKind { Unsupported, Mp4, M3u8 }

    private readonly record struct SelectedStream(
        string Url,
        string MimeType,
        int? Height,
        string? Quality,
        DateTimeOffset? ExpiresAt);

    private sealed record CacheEntry(
        string ImdbId,
        CompanionTrailerDto[] Trailers,
        DateTimeOffset ExpiresAtUtc);

    private sealed class InFlightRequest : IDisposable
    {
        private readonly CancellationTokenSource upstreamCts;

        public InFlightRequest(CancellationToken disposeToken, TimeSpan timeout)
        {
            upstreamCts = CancellationTokenSource.CreateLinkedTokenSource(disposeToken);
            upstreamCts.CancelAfter(timeout);
        }

        public TaskCompletionSource<CompanionTrailerDto[]> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int WaiterCount { get; set; }
        public CancellationToken UpstreamToken => upstreamCts.Token;

        public void CancelUpstream()
        {
            try { upstreamCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose() => upstreamCts.Dispose();
    }

    private sealed record GraphQlEnvelope(GraphQlData? Data, JsonElement[]? Errors);
    private sealed record GraphQlData(GraphQlTitle? Title);
    private sealed record GraphQlTitle(GraphQlVideoNode? LatestTrailer, GraphQlVideoConnection? PrimaryVideos);
    private sealed record GraphQlVideoConnection(GraphQlVideoEdge?[]? Edges);
    private sealed record GraphQlVideoEdge(GraphQlVideoNode? Node);
    private sealed record GraphQlVideoNode(
        string? Id,
        GraphQlTextValue? Name,
        GraphQlIntValue? Runtime,
        GraphQlUrlValue? Thumbnail,
        GraphQlContentType? ContentType,
        GraphQlPlaybackUrl[]? PlaybackURLs);
    private sealed record GraphQlTextValue(string? Value);
    private sealed record GraphQlIntValue(int? Value);
    private sealed record GraphQlUrlValue(string? Url);
    private sealed record GraphQlContentType(string? Id, GraphQlTextValue? DisplayName);
    private sealed record GraphQlPlaybackUrl(
        GraphQlTextValue? DisplayName,
        string? Url,
        string? VideoDefinition,
        string? VideoMimeType);
}
