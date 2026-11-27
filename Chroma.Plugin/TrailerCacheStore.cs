using System.Net;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;

namespace Chroma.Plugin;

/// <summary>
/// Bounded LRU disk cache for remuxed trailer MP4 files.
/// Validates and canonicalizes trailer URLs so duplicate YouTube URL formats share one cache entry
/// and unsafe/local URLs are never passed to external tools.
/// </summary>
public sealed class TrailerCacheStore
{
    private static readonly HashSet<string> YouTubeHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com",
        "youtube-nocookie.com", "www.youtube-nocookie.com", "youtu.be", "www.youtu.be",
    };

    private readonly object gate = new();
    private readonly string directory;
    private readonly TimeProvider clock;

    public TrailerCacheStore(IApplicationPaths paths, TimeProvider? clock = null)
        : this(Path.Combine(paths.DataPath, "chroma-trailers"), clock)
    {
    }

    public TrailerCacheStore(string directory, TimeProvider? clock = null)
    {
        this.directory = directory;
        this.clock = clock ?? TimeProvider.System;
    }

    public string CacheDirectory => directory;

    /// <summary>
    /// Validates a remote trailer URL and canonicalizes YouTube URLs to
    /// <c>https://www.youtube.com/watch?v=&lt;id&gt;</c>. Returns false for unsafe or invalid URLs.
    /// </summary>
    public static bool TryCanonicalizeUrl(string? rawUrl, out string canonicalUrl)
    {
        canonicalUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        var trimmed = rawUrl.Trim();
        if (trimmed.Length > 2048 || trimmed.StartsWith('-') || trimmed.Any(char.IsControl)) return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(uri.Host)) return false;
        if (IsDisallowedHost(uri.Host)) return false;

        if (YouTubeHosts.Contains(uri.Host))
        {
            if (!TryExtractYouTubeId(uri, out var videoId)) return false;
            canonicalUrl = $"https://www.youtube.com/watch?v={videoId}";
            return true;
        }

        canonicalUrl = uri.AbsoluteUri;
        return true;
    }

    public static string ComputeKey(string canonicalUrl) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUrl))).ToLowerInvariant();

    public string GetFinalPath(string key) => Path.Combine(directory, $"{key}.mp4");

    public string CreatePartPath(string key)
    {
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{key}.{Guid.NewGuid():N}.mp4.part");
    }

    public bool TryGetCachedPath(string key, out string path)
    {
        path = GetFinalPath(key);
        lock (gate)
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length <= 0) return false;
            TouchIfStale(path, info.LastWriteTimeUtc);
            return true;
        }
    }

    /// <summary>
    /// Atomically commits a completed temporary trailer file into the cache and evicts
    /// least-recently-used entries until total disk usage fits within <paramref name="maxBytes"/>.
    /// </summary>
    public string CommitPart(string key, string partPath, long maxBytes)
    {
        var finalPath = GetFinalPath(key);
        lock (gate)
        {
            Directory.CreateDirectory(directory);
            File.Move(partPath, finalPath, overwrite: true);
            TrySetWriteTime(finalPath, clock.GetUtcNow().UtcDateTime);
            EvictLocked(maxBytes, protectedPath: finalPath);
        }
        return finalPath;
    }

    public void Evict(long maxBytes)
    {
        lock (gate)
        {
            EvictLocked(maxBytes, protectedPath: null);
        }
    }

    public void CleanupStaleParts()
    {
        lock (gate)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var part in Directory.EnumerateFiles(directory, "*.mp4.part"))
            {
                TryDelete(part);
            }
        }
    }

    private void EvictLocked(long maxBytes, string? protectedPath)
    {
        if (!Directory.Exists(directory)) return;
        var files = new DirectoryInfo(directory)
            .EnumerateFiles("*.mp4")
            .Select(f => new { f.FullName, f.Length, f.LastWriteTimeUtc })
            .OrderBy(f => f.LastWriteTimeUtc)
            .ToList();

        long total = files.Sum(f => f.Length);
        if (total <= maxBytes) return;

        foreach (var file in files)
        {
            if (total <= maxBytes) break;
            if (protectedPath is not null && string.Equals(file.FullName, protectedPath, StringComparison.Ordinal))
            {
                continue;
            }
            if (TryDelete(file.FullName))
            {
                total -= file.Length;
            }
        }
    }

    private void TouchIfStale(string path, DateTime lastWriteUtc)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        // Avoid excessive SD-card writes on Raspberry Pi; touch at most hourly.
        if (now - lastWriteUtc >= TimeSpan.FromHours(1))
        {
            TrySetWriteTime(path, now);
        }
    }

    private static void TrySetWriteTime(string path, DateTime utcNow)
    {
        try { File.SetLastWriteTimeUtc(path, utcNow); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsDisallowedHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            var bytes = ip.GetAddressBytes();
            if (bytes.Length == 4)
            {
                // Reject 0.0.0.0/8, 10.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.168.0.0/16.
                if (bytes[0] is 0 or 10 or 127) return true;
                if (bytes[0] == 169 && bytes[1] == 254) return true;
                if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;
                if (bytes[0] == 192 && bytes[1] == 168) return true;
            }
            else if (bytes.Length == 16)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (bytes[0] & 0xfe) == 0xfc) return true;
            }
        }
        return false;
    }

    private static bool TryExtractYouTubeId(Uri uri, out string videoId)
    {
        videoId = string.Empty;
        var host = uri.Host.ToLowerInvariant();
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? candidate = null;

        if (host is "youtu.be" or "www.youtu.be")
        {
            candidate = segments.FirstOrDefault();
        }
        else if (segments.FirstOrDefault() is "watch")
        {
            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0 && pair[..eq] == "v")
                {
                    candidate = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    break;
                }
            }
        }
        else if (segments.Length >= 2 && segments[0] is "embed" or "shorts" or "live" or "v")
        {
            candidate = segments[1];
        }

        if (candidate is null || candidate.Length != 11) return false;
        foreach (var ch in candidate)
        {
            var valid = (ch is >= 'A' and <= 'Z') || (ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || ch is '-' or '_';
            if (!valid) return false;
        }
        videoId = candidate;
        return true;
    }
}
