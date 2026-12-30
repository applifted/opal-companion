using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;

namespace Opal.Plugin;

public sealed record LogoTrimHintDto(double X, double Y, double W, double H);

public sealed record HeroEdgeColourHintDto(double R, double G, double B);

public sealed class VisualHintDto
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LogoTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public LogoTrimHintDto? LogoTrim { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? BackdropTag { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public HeroEdgeColourHintDto? HeroEdgeColour { get; init; }
}

/// Lazy, on-demand visual hints (`LogoTrim` and `HeroEdgeColour`) with a small bounded LRU + file cache.
/// Keyed strictly by `(ItemId, ImageType, ImageTag)` — non-user-specific, never scans the library.
public sealed class VisualHintsService
{
    public const string FileName = "opal-visual-hints.json";
    public const int DefaultMaxEntries = 2048;
    public const int DefaultComputeBudget = 8;
    private const byte LogoAlphaThreshold = 12;

    private readonly IImageProcessor imageProcessor;
    private readonly string cacheFilePath;
    private readonly int maxEntries;
    private readonly object gate = new();
    private readonly object persistGate = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> lru = new();
    private bool loaded;
    private int pendingWrites;

    private sealed record CacheEntry(string Key, LogoTrimHintDto? LogoTrim, HeroEdgeColourHintDto? HeroEdgeColour);

    public VisualHintsService(
        IApplicationPaths paths,
        IImageProcessor imageProcessor,
        int maxEntries = DefaultMaxEntries)
    {
        this.imageProcessor = imageProcessor;
        this.maxEntries = Math.Max(16, maxEntries);
        var root = string.IsNullOrWhiteSpace(paths.CachePath) ? paths.DataPath : paths.CachePath;
        cacheFilePath = Path.Combine(root, FileName);
    }

    public static string CacheKey(Guid itemId, ImageType imageType, string imageTag) =>
        $"{ReconcileService.FormatId(itemId)}|{imageType}|{imageTag}";

    /// Returns inline visual hints for a bounded set of items (e.g. Home, Hydrate, Detail).
    /// Cached hints always return immediately; uncached images are computed lazily up to `maxComputeBudget`.
    public async Task<Dictionary<string, VisualHintDto>> GetHintsAsync(
        IEnumerable<BaseItem> items,
        int maxComputeBudget = DefaultComputeBudget,
        CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var result = new Dictionary<string, VisualHintDto>(StringComparer.Ordinal);
        var remainingBudget = Math.Max(0, maxComputeBudget);
        var computedAny = false;

        foreach (var item in items)
        {
            if (item is null || item.Id == Guid.Empty) continue;
            var itemId = ReconcileService.FormatId(item.Id);
            if (result.ContainsKey(itemId)) continue;

            string? logoTag = null;
            LogoTrimHintDto? logoTrim = null;
            var logoInfo = item.GetImageInfo(ImageType.Logo, 0);
            if (logoInfo is not null && !string.IsNullOrEmpty(logoInfo.Path))
            {
                logoTag = SafeImageTag(item, logoInfo);
                if (!string.IsNullOrEmpty(logoTag))
                {
                    var key = CacheKey(item.Id, ImageType.Logo, logoTag);
                    if (TryGetCached(key, out var cached))
                    {
                        logoTrim = cached.LogoTrim;
                    }
                    else if (remainingBudget > 0 && !cancellationToken.IsCancellationRequested)
                    {
                        remainingBudget--;
                        try
                        {
                            var img = await DecodeViaProcessorAsync(item, logoInfo, maxWidth: 256, cancellationToken).ConfigureAwait(false);
                            if (img is { } decoded)
                            {
                                logoTrim = ComputeLogoTrim(decoded.Width, decoded.Height, decoded.Rgba);
                                PutCached(new CacheEntry(key, logoTrim, null));
                                computedAny = true;
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }
            }

            string? backdropTag = null;
            HeroEdgeColourHintDto? heroColour = null;
            var backdropInfo = item.GetImageInfo(ImageType.Backdrop, 0);
            if (backdropInfo is not null && !string.IsNullOrEmpty(backdropInfo.Path))
            {
                backdropTag = SafeImageTag(item, backdropInfo);
                if (!string.IsNullOrEmpty(backdropTag))
                {
                    var key = CacheKey(item.Id, ImageType.Backdrop, backdropTag);
                    if (TryGetCached(key, out var cached))
                    {
                        heroColour = cached.HeroEdgeColour;
                    }
                    else if (remainingBudget > 0 && !cancellationToken.IsCancellationRequested)
                    {
                        remainingBudget--;
                        try
                        {
                            var img = await DecodeViaProcessorAsync(item, backdropInfo, maxWidth: 128, cancellationToken).ConfigureAwait(false);
                            if (img is { } decoded)
                            {
                                heroColour = ComputeHeroEdgeColour(decoded.Width, decoded.Height, decoded.Rgba);
                                PutCached(new CacheEntry(key, null, heroColour));
                                computedAny = true;
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }
            }

            if (logoTrim is not null || heroColour is not null)
            {
                result[itemId] = new VisualHintDto
                {
                    LogoTag = logoTrim is not null ? logoTag : null,
                    LogoTrim = logoTrim,
                    BackdropTag = heroColour is not null ? backdropTag : null,
                    HeroEdgeColour = heroColour,
                };
            }
        }

        if (computedAny)
        {
            TryPersist();
        }
        return result;
    }

    private string? SafeImageTag(BaseItem item, ItemImageInfo info)
    {
        try
        {
            return imageProcessor.GetImageCacheTag(item, info);
        }
        catch
        {
            return null;
        }
    }

    private async Task<(int Width, int Height, byte[] Rgba)?> DecodeViaProcessorAsync(
        BaseItem item,
        ItemImageInfo info,
        int maxWidth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            string? path = null;
            try
            {
                var processed = await imageProcessor.ProcessImage(new ImageProcessingOptions
                {
                    Item = item,
                    Image = info,
                    ImageIndex = 0,
                    MaxWidth = maxWidth,
                    SupportedOutputFormats = [ImageFormat.Png],
                }).ConfigureAwait(false);
                path = processed.Item1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back to direct file read when the original image is already a local PNG.
            }

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                path = info.Path;
            }
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (!PngDecoder.TryDecode(bytes, out var width, out var height, out var rgba))
            {
                return null;
            }
            return (width, height, rgba);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// Normalised `0…1` alpha bounding box matching Opal's `LogoTrimming.contentBounds` (threshold > 12).
    public static LogoTrimHintDto? ComputeLogoTrim(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4)
        {
            return null;
        }

        var minX = width;
        var maxX = -1;
        var minY = height;
        var maxY = -1;

        for (var y = 0; y < height; y++)
        {
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                if (rgba[row + x * 4 + 3] > LogoAlphaThreshold)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return null;
        }

        return new LogoTrimHintDto(
            Math.Round((double)minX / width, 4),
            Math.Round((double)minY / height, 4),
            Math.Round((double)(maxX - minX + 1) / width, 4),
            Math.Round((double)(maxY - minY + 1) / height, 4));
    }

    /// Bottom-band dominant colour matching Opal's `ArtworkColourSampler.sample` + `dominant`.
    public static HeroEdgeColourHintDto? ComputeHeroEdgeColour(
        int width,
        int height,
        ReadOnlySpan<byte> rgba,
        double aspect = 16.0 / 9.0,
        double bottomFraction = 0.2)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4
            || !double.IsFinite(aspect) || aspect <= 0
            || !double.IsFinite(bottomFraction) || bottomFraction <= 0 || bottomFraction > 1)
        {
            return null;
        }

        double w = width;
        double h = height;
        var visibleWidth = Math.Min(w, h * aspect);
        var visibleHeight = Math.Min(h, w / aspect);
        var cropX = (w - visibleWidth) / 2.0;
        var cropY = visibleHeight * (1.0 - bottomFraction);
        var cropW = visibleWidth;
        var cropH = visibleHeight * bottomFraction;

        var sampled = new byte[32 * 32 * 4];
        for (var sy = 0; sy < 32; sy++)
        {
            var srcY = Math.Clamp((int)Math.Floor(cropY + ((sy + 0.5) / 32.0) * cropH), 0, height - 1);
            for (var sx = 0; sx < 32; sx++)
            {
                var srcX = Math.Clamp((int)Math.Floor(cropX + ((sx + 0.5) / 32.0) * cropW), 0, width - 1);
                var srcIdx = (srcY * width + srcX) * 4;
                var dstIdx = (sy * 32 + sx) * 4;
                sampled[dstIdx] = rgba[srcIdx];
                sampled[dstIdx + 1] = rgba[srcIdx + 1];
                sampled[dstIdx + 2] = rgba[srcIdx + 2];
                sampled[dstIdx + 3] = rgba[srcIdx + 3];
            }
        }

        return DominantColour(sampled);
    }

    internal static HeroEdgeColourHintDto? DominantColour(ReadOnlySpan<byte> rgba)
    {
        if (rgba.Length < 4) return null;
        var bins = new Dictionary<int, (int Count, double R, double G, double B)>();
        var opaqueCount = 0;

        for (var i = 0; i <= rgba.Length - 4; i += 4)
        {
            var alpha = rgba[i + 3];
            if (alpha < 128) continue;
            opaqueCount++;
            double r = rgba[i];
            double g = rgba[i + 1];
            double b = rgba[i + 2];
            var key = ((int)r / 32) * 64 + ((int)g / 32) * 8 + ((int)b / 32);
            if (bins.TryGetValue(key, out var existing))
            {
                bins[key] = (existing.Count + 1, existing.R + r, existing.G + g, existing.B + b);
            }
            else
            {
                bins[key] = (1, r, g, b);
            }
        }

        if (opaqueCount == 0) return null;

        var coloured = new Dictionary<int, (int Count, double R, double G, double B)>();
        var colouredCount = 0;
        foreach (var (key, bin) in bins)
        {
            var r = bin.R / bin.Count;
            var g = bin.G / bin.Count;
            var b = bin.B / bin.Count;
            var peak = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            if (peak >= 24.0 && (peak - min) / peak >= 0.2)
            {
                coloured[key] = bin;
                colouredCount += bin.Count;
            }
        }

        var candidates = colouredCount > 0 && colouredCount * 10 >= opaqueCount ? coloured : bins;
        int bestKey = int.MaxValue;
        (int Count, double R, double G, double B) winner = default;
        var found = false;
        foreach (var (key, bin) in candidates)
        {
            if (!found || bin.Count > winner.Count || (bin.Count == winner.Count && key < bestKey))
            {
                found = true;
                bestKey = key;
                winner = bin;
            }
        }

        if (!found || winner.Count <= 0) return null;
        var divisor = winner.Count * 255.0;
        return new HeroEdgeColourHintDto(
            Math.Round(winner.R / divisor, 4),
            Math.Round(winner.G / divisor, 4),
            Math.Round(winner.B / divisor, 4));
    }

    private void EnsureLoaded()
    {
        lock (gate)
        {
            if (loaded) return;
            loaded = true;
            try
            {
                if (!File.Exists(cacheFilePath)) return;
                var json = File.ReadAllText(cacheFilePath);
                var entries = JsonSerializer.Deserialize<CacheEntry[]>(json);
                if (entries is null) return;
                foreach (var entry in entries.Take(maxEntries))
                {
                    if (string.IsNullOrEmpty(entry.Key) || map.ContainsKey(entry.Key)) continue;
                    var node = lru.AddLast(entry);
                    map[entry.Key] = node;
                }
            }
            catch
            {
                // Corrupt or unreadable cache file is discarded lazily on next write.
            }
        }
    }

    private bool TryGetCached(string key, out CacheEntry entry)
    {
        lock (gate)
        {
            if (map.TryGetValue(key, out var node))
            {
                lru.Remove(node);
                lru.AddFirst(node);
                entry = node.Value;
                return true;
            }
        }
        entry = default!;
        return false;
    }

    private void PutCached(CacheEntry entry)
    {
        lock (gate)
        {
            if (map.TryGetValue(entry.Key, out var existing))
            {
                lru.Remove(existing);
                existing.Value = entry;
                lru.AddFirst(existing);
            }
            else
            {
                var node = lru.AddFirst(entry);
                map[entry.Key] = node;
                while (lru.Count > maxEntries && lru.Last is { } oldest)
                {
                    map.Remove(oldest.Value.Key);
                    lru.RemoveLast();
                }
            }
            pendingWrites++;
        }
    }

    private void TryPersist()
    {
        lock (persistGate)
        {
            CacheEntry[] snapshot;
            lock (gate)
            {
                if (pendingWrites == 0) return;
                snapshot = lru.ToArray();
                pendingWrites = 0;
            }
            string? temp = null;
            try
            {
                var dir = Path.GetDirectoryName(cacheFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                temp = $"{cacheFilePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(snapshot));
                File.Move(temp, cacheFilePath, overwrite: true);
                temp = null;
            }
            catch
            {
                // Cache persistence is best-effort and must never fail API requests.
            }
            finally
            {
                if (temp is not null)
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }
    }
}
