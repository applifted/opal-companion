using YoutubeExplode;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace Chroma.Plugin;

public interface IYouTubeStreamResolver
{
    Task<ResolvedTrailerStreams> ResolveAsync(string youtubeUrl, CancellationToken cancellationToken);
}

public sealed record StreamCandidate(string Url, string Container, string Codec, int Height, long Bitrate);

/// <summary>
/// Built-in, zero-dependency C# YouTube stream resolver backed by YoutubeExplode.
/// Selects H.264 (avc1) + AAC (mp4a) up to 1080p so ffmpeg can remux with -c copy without re-encoding.
/// </summary>
public sealed class YoutubeExplodeResolver : IYouTubeStreamResolver
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly YoutubeClient client = new();

    public async Task<ResolvedTrailerStreams> ResolveAsync(string youtubeUrl, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        var videoId = VideoId.TryParse(youtubeUrl)
            ?? throw new TrailerResolutionException("Not a valid YouTube URL.");

        var manifest = await client.Videos.Streams.GetManifestAsync(videoId, timeoutCts.Token).ConfigureAwait(false);
        var videoOnly = manifest.GetVideoOnlyStreams().Select(s => new StreamCandidate(
            s.Url, s.Container.Name, s.VideoCodec, s.VideoResolution.Height, s.Bitrate.BitsPerSecond));
        var audioOnly = manifest.GetAudioOnlyStreams().Select(s => new StreamCandidate(
            s.Url, s.Container.Name, s.AudioCodec, 0, s.Bitrate.BitsPerSecond));
        var muxed = manifest.GetMuxedStreams().Select(s => new StreamCandidate(
            s.Url, s.Container.Name, s.VideoCodec, s.VideoResolution.Height, s.Bitrate.BitsPerSecond));

        return SelectBestStreams(videoOnly, audioOnly, muxed);
    }

    public static ResolvedTrailerStreams SelectBestStreams(
        IEnumerable<StreamCandidate> videoOnly,
        IEnumerable<StreamCandidate> audioOnly,
        IEnumerable<StreamCandidate> muxed)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = DefaultUserAgent,
        };

        var videos = videoOnly.ToList();
        var audios = audioOnly.ToList();
        var combined = muxed.ToList();

        // 1. Prefer MP4 H.264 (avc1) <= 1080p + MP4 AAC (mp4a) audio for zero-reencode copy into MP4.
        var bestH264Video = videos
            .Where(v => IsMp4(v.Container) && IsAvc1(v.Codec) && v.Height <= 1080)
            .OrderByDescending(v => v.Height)
            .ThenByDescending(v => v.Bitrate)
            .FirstOrDefault();

        var bestAacAudio = audios
            .Where(a => IsMp4(a.Container))
            .OrderByDescending(a => a.Bitrate)
            .FirstOrDefault();

        if (bestH264Video is not null && bestAacAudio is not null)
        {
            return new ResolvedTrailerStreams(
            [
                new ResolvedMediaInput(bestH264Video.Url, headers),
                new ResolvedMediaInput(bestAacAudio.Url, headers),
            ],
            ExtractDurationSeconds(bestH264Video.Url, bestAacAudio.Url));
        }

        // 2. Fallback to best MP4 muxed stream <= 1080p.
        var bestMuxedMp4 = combined
            .Where(m => IsMp4(m.Container) && m.Height <= 1080)
            .OrderByDescending(m => m.Height)
            .ThenByDescending(m => m.Bitrate)
            .FirstOrDefault();

        if (bestMuxedMp4 is not null)
        {
            return new ResolvedTrailerStreams(
                [new ResolvedMediaInput(bestMuxedMp4.Url, headers)],
                ExtractDurationSeconds(bestMuxedMp4.Url));
        }

        // 3. Fallback to any MP4 video-only <= 1080p + best audio-only.
        var anyMp4Video = videos
            .Where(v => IsMp4(v.Container) && v.Height <= 1080)
            .OrderByDescending(v => v.Height)
            .ThenByDescending(v => v.Bitrate)
            .FirstOrDefault();

        if (anyMp4Video is not null && bestAacAudio is not null)
        {
            return new ResolvedTrailerStreams(
            [
                new ResolvedMediaInput(anyMp4Video.Url, headers),
                new ResolvedMediaInput(bestAacAudio.Url, headers),
            ],
            ExtractDurationSeconds(anyMp4Video.Url, bestAacAudio.Url));
        }

        // 4. Last resort: any muxed stream.
        var anyMuxed = combined.OrderByDescending(m => m.Height).ThenByDescending(m => m.Bitrate).FirstOrDefault();
        if (anyMuxed is not null)
        {
            return new ResolvedTrailerStreams(
                [new ResolvedMediaInput(anyMuxed.Url, headers)],
                ExtractDurationSeconds(anyMuxed.Url));
        }

        throw new TrailerResolutionException("No compatible MP4 streams found for trailer.");
    }

    public static double? ExtractDurationSeconds(params string[] urls)
    {
        foreach (var raw in urls)
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
            var query = uri.Query.TrimStart('?');
            if (string.IsNullOrEmpty(query)) continue;
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                if (!string.Equals(part[..eq], "dur", StringComparison.OrdinalIgnoreCase)) continue;
                var val = Uri.UnescapeDataString(part[(eq + 1)..]);
                if (double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                    && double.IsFinite(seconds) && seconds > 0)
                {
                    return seconds;
                }
            }
        }
        return null;
    }

    private static bool IsMp4(string container) =>
        string.Equals(container, "mp4", StringComparison.OrdinalIgnoreCase);

    private static bool IsAvc1(string codec) =>
        codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase) ||
        codec.StartsWith("h264", StringComparison.OrdinalIgnoreCase);
}
