using MediaBrowser.Model.Plugins;

namespace Chroma.Plugin;

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public const int DefaultTrailerCacheMaxMegabytes = 2048;
    public const int MinTrailerCacheMaxMegabytes = 128;
    public const int MaxTrailerCacheMaxMegabytes = 65536;

    /// <summary>Enables authenticated trailer stream-and-cache endpoints when ffmpeg is available.</summary>
    public bool EnableTrailers { get; set; } = true;

    /// <summary>
    /// Automatically downloads and updates standalone yt-dlp and Deno binaries in Jellyfin's data directory
    /// as a fallback if the built-in resolver fails or a non-YouTube trailer is requested.
    /// </summary>
    public bool AutoManageTools { get; set; } = true;

    /// <summary>Maximum disk space in megabytes for cached trailers before least-recently-used eviction.</summary>
    public int TrailerCacheMaxMegabytes { get; set; } = DefaultTrailerCacheMaxMegabytes;

    /// <summary>Optional explicit path to yt-dlp. When set, yt-dlp is preferred over the built-in resolver.</summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>Optional explicit path to ffmpeg. Leave empty to use Jellyfin's encoder or PATH.</summary>
    public string FfmpegPath { get; set; } = string.Empty;

    public long EffectiveTrailerCacheMaxBytes =>
        (long)Math.Clamp(TrailerCacheMaxMegabytes, MinTrailerCacheMaxMegabytes, MaxTrailerCacheMaxMegabytes) * 1024L * 1024L;
}
