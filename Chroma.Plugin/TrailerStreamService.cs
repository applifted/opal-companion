using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Chroma.Plugin;

public sealed record ResolvedMediaInput(string Url, IReadOnlyDictionary<string, string> Headers);

public sealed record ResolvedTrailerStreams(IReadOnlyList<ResolvedMediaInput> Inputs, double? DurationSeconds = null);

public interface ITrailerProcessRunner
{
    Task<ResolvedTrailerStreams> ResolveWithYtDlpAsync(
        string ytDlpPath,
        string trailerUrl,
        JsRuntimeInfo? jsRuntime,
        CancellationToken cancellationToken);

    Task RemuxToStreamAsync(
        string ffmpegPath,
        ResolvedTrailerStreams streams,
        Stream destination,
        CancellationToken cancellationToken);

    Task<bool> FinalizeFaststartAsync(
        string ffmpegPath,
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken) => Task.FromResult(false);
}

public sealed class ProcessTrailerRunner : ITrailerProcessRunner
{
    // Prefer H.264 (avc1) + AAC (mp4a) up to 1080p so ffmpeg can copy streams cleanly into MP4 without re-encoding.
    public const string FormatSelector =
        "bestvideo[vcodec^=avc1][height<=1080]+bestaudio[acodec^=mp4a]/" +
        "best[vcodec^=avc1][height<=1080]/" +
        "best[height<=1080]/best";

    public static IReadOnlyList<string> BuildYtDlpArguments(string trailerUrl, JsRuntimeInfo? jsRuntime = null)
    {
        var args = new List<string>
        {
            "--dump-single-json",
            "--no-playlist",
            "--no-warnings",
            "--socket-timeout", "15",
            "-f", FormatSelector,
        };

        if (jsRuntime is not null)
        {
            args.Add("--js-runtimes");
            args.Add($"{jsRuntime.Kind}:{jsRuntime.Path}");
            args.Add("--remote-components");
            args.Add("ejs:github");
        }

        args.Add("--");
        args.Add(trailerUrl);
        return args;
    }

    public static IReadOnlyList<string> BuildFfmpegArguments(ResolvedTrailerStreams streams)
    {
        var args = new List<string>
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
        };

        foreach (var input in streams.Inputs)
        {
            if (input.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                input.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("-reconnect");
                args.Add("1");
                args.Add("-reconnect_streamed");
                args.Add("1");
                args.Add("-reconnect_delay_max");
                args.Add("2");
            }
            var headerBlock = FormatHeaders(input.Headers);
            if (!string.IsNullOrEmpty(headerBlock))
            {
                args.Add("-headers");
                args.Add(headerBlock);
            }
            args.Add("-i");
            args.Add(input.Url);
        }

        if (streams.Inputs.Count >= 2)
        {
            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-map");
            args.Add("1:a:0");
        }

        // Copy-only remux into fragmented MP4 so playback begins as soon as the first fragments arrive.
        args.Add("-c");
        args.Add("copy");
        args.Add("-movflags");
        args.Add("frag_keyframe+empty_moov+default_base_moof");
        args.Add("-f");
        args.Add("mp4");
        args.Add("pipe:1");
        return args;
    }

    public static ResolvedTrailerStreams ParseYtDlpJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var rootHeaders = ReadHeaders(root);
        var inputs = new List<ResolvedMediaInput>();

        if (root.TryGetProperty("requested_formats", out var requested) && requested.ValueKind == JsonValueKind.Array)
        {
            foreach (var fmt in requested.EnumerateArray())
            {
                if (fmt.TryGetProperty("url", out var urlProp) && urlProp.GetString() is { Length: > 0 } fmtUrl)
                {
                    var headers = ReadHeaders(fmt);
                    inputs.Add(new ResolvedMediaInput(fmtUrl, headers.Count > 0 ? headers : rootHeaders));
                }
            }
        }
        else if (root.TryGetProperty("url", out var urlProp) && urlProp.GetString() is { Length: > 0 } directUrl)
        {
            inputs.Add(new ResolvedMediaInput(directUrl, rootHeaders));
        }

        if (inputs.Count == 0)
        {
            throw new TrailerResolutionException("No playable trailer streams were resolved.");
        }
        double? durationSeconds = null;
        if (root.TryGetProperty("duration", out var durProp) && durProp.ValueKind == JsonValueKind.Number
            && durProp.TryGetDouble(out var parsedDur) && double.IsFinite(parsedDur) && parsedDur > 0)
        {
            durationSeconds = parsedDur;
        }
        durationSeconds ??= YoutubeExplodeResolver.ExtractDurationSeconds(inputs.Select(i => i.Url).ToArray());
        return new ResolvedTrailerStreams(inputs, durationSeconds);
    }

    public async Task<ResolvedTrailerStreams> ResolveWithYtDlpAsync(
        string ytDlpPath,
        string trailerUrl,
        JsRuntimeInfo? jsRuntime,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        var psi = new ProcessStartInfo(ytDlpPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildYtDlpArguments(trailerUrl, jsRuntime)) psi.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new TrailerResolutionException("Failed to start yt-dlp.");
        }
        catch (Win32Exception ex)
        {
            throw new ManagedBinaryBlockedException("Could not execute yt-dlp binary.", ex);
        }

        using (process)
        {
            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    throw new TrailerResolutionException($"yt-dlp exited with code {process.ExitCode}: {stderr.Trim()}");
                }
                return ParseYtDlpJson(stdout);
            }
            catch (Exception ex) when (ex is not TrailerResolutionException and not OperationCanceledException)
            {
                TryKill(process);
                throw new TrailerResolutionException("Failed to resolve trailer stream.", ex);
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }
        }
    }

    public async Task RemuxToStreamAsync(
        string ffmpegPath,
        ResolvedTrailerStreams streams,
        Stream destination,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(180));

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildFfmpegArguments(streams)) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new TrailerResolutionException("Failed to start ffmpeg.");
        try
        {
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            var copyTask = process.StandardOutput.BaseStream.CopyToAsync(destination, 32768, timeoutCts.Token);
            await copyTask.ConfigureAwait(false);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new TrailerResolutionException($"ffmpeg exited with code {process.ExitCode}: {stderr.Trim()}");
            }
        }
        catch (Exception ex) when (ex is not TrailerResolutionException and not OperationCanceledException)
        {
            TryKill(process);
            throw new TrailerResolutionException("Failed to remux trailer stream.", ex);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    public async Task<bool> FinalizeFaststartAsync(
        string ffmpegPath,
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
            "-i", sourcePath, "-c", "copy", "-movflags", "+faststart",
            "-f", "mp4", destinationPath,
        })
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return false;
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return process.ExitCode == 0 && File.Exists(destinationPath) && new FileInfo(destinationPath).Length > 0;
        }
        catch
        {
            TrailerCacheStore.TryDelete(destinationPath);
            return false;
        }
    }

    private static Dictionary<string, string> ReadHeaders(JsonElement element)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!element.TryGetProperty("http_headers", out var prop) || prop.ValueKind != JsonValueKind.Object)
        {
            return headers;
        }
        foreach (var item in prop.EnumerateObject())
        {
            if (item.Value.ValueKind == JsonValueKind.String && item.Value.GetString() is { Length: > 0 } val)
            {
                // Strip CR/LF to prevent header injection into ffmpeg -headers.
                var cleanName = item.Name.Replace("\r", "").Replace("\n", "");
                var cleanValue = val.Replace("\r", "").Replace("\n", "");
                headers[cleanName] = cleanValue;
            }
        }
        return headers;
    }

    private static string FormatHeaders(IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        foreach (var kvp in headers)
        {
            sb.Append(kvp.Key).Append(": ").Append(kvp.Value).Append("\r\n");
        }
        return sb.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
    }
}

/// <summary>
/// Hybrid stream-while-caching trailer service:
/// 1. Built-in C# YoutubeExplode resolver for fast, zero-setup YouTube resolution out of the box.
/// 2. Automatic fallback to yt-dlp (+ Deno/Node JS runtime), auto-downloading standalone binaries into
///    Jellyfin's data directory when needed so users never install anything separately.
/// 3. Copy-only ffmpeg remux into fragmented MP4 streamed live while writing to a bounded LRU disk cache.
/// </summary>
public sealed class TrailerStreamService : IHostedService, IDisposable
{
    private static readonly HashSet<string> DirectMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".m3u8", ".webm", ".mkv",
    };

    private readonly TrailerCacheStore cache;
    private readonly ITrailerToolResolver tools;
    private readonly ITrailerProcessRunner runner;
    private readonly IYouTubeStreamResolver builtInYouTube;
    private readonly IManagedToolManager? managedTools;
    private readonly Func<PluginConfiguration> getConfig;
    private readonly ILogger<TrailerStreamService>? logger;
    private readonly ConcurrentDictionary<string, ActiveDownload> active = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim prewarmSlots = new(2, 2);
    private readonly SemaphoreSlim downloadSlots = new(4, 4);
    private readonly CancellationTokenSource shutdownCts = new();
    private int disposed;

    public TrailerStreamService(
        TrailerCacheStore cache,
        ITrailerToolResolver tools,
        ITrailerProcessRunner runner,
        IYouTubeStreamResolver builtInYouTube,
        IManagedToolManager? managedTools = null,
        Func<PluginConfiguration>? getConfig = null,
        ILogger<TrailerStreamService>? logger = null)
    {
        this.cache = cache;
        this.tools = tools;
        this.runner = runner;
        this.builtInYouTube = builtInYouTube;
        this.managedTools = managedTools;
        this.getConfig = getConfig ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
        this.logger = logger;
    }

    /// <summary>
    /// Available immediately out of the box as long as trailers are enabled and ffmpeg is present
    /// (Jellyfin always provides its built-in ffmpeg encoder).
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            var config = getConfig();
            if (!config.EnableTrailers) return false;
            var resolved = tools.Resolve(config);
            return !string.IsNullOrWhiteSpace(resolved.FfmpegPath);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cache.CleanupStaleParts();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            try { shutdownCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { shutdownCts.Cancel(); }
        catch (ObjectDisposedException) { }
        shutdownCts.Dispose();
        prewarmSlots.Dispose();
        downloadSlots.Dispose();
    }

    public bool TryGetCachedFile(string rawUrl, out string filePath)
    {
        filePath = string.Empty;
        if (!TrailerCacheStore.TryCanonicalizeUrl(rawUrl, out var canonical)) return false;
        var key = TrailerCacheStore.ComputeKey(canonical);
        return cache.TryGetCachedPath(key, out filePath);
    }

    /// <summary>
    /// Starts a bounded background cache fill if the trailer is not already cached.
    /// Returns true if already cached, false if warming was queued/started.
    /// </summary>
    public bool TryStartPrewarm(string rawUrl)
    {
        var config = getConfig();
        if (!config.EnableTrailers) return false;
        if (!TrailerCacheStore.TryCanonicalizeUrl(rawUrl, out var canonical)) return false;
        var key = TrailerCacheStore.ComputeKey(canonical);
        if (cache.TryGetCachedPath(key, out _)) return true;

        var resolvedTools = tools.Resolve(config);
        if (string.IsNullOrWhiteSpace(resolvedTools.FfmpegPath)) return false;

        if (active.ContainsKey(key)) return false;
        if (!prewarmSlots.Wait(0)) return false;

        var download = GetOrStartDownload(key, canonical, config, resolvedTools, isPrewarm: true);
        _ = download.Completion.ContinueWith(_ => prewarmSlots.Release(), TaskScheduler.Default);
        return false;
    }

    /// <summary>
    /// Checks cache state and, on a cache miss, starts (or coalesces onto) the trailer download,
    /// waiting only for upstream metadata resolution so callers know the real duration upfront.
    /// </summary>
    public async Task<(bool Cached, double? DurationSeconds)> PrepareAsync(string rawUrl, CancellationToken cancellationToken)
    {
        var config = getConfig();
        if (!config.EnableTrailers) throw new TrailerUnavailableException("Trailer streaming is disabled.");
        if (!TrailerCacheStore.TryCanonicalizeUrl(rawUrl, out var canonical))
        {
            throw new TrailerNotFoundException("Invalid trailer URL.");
        }

        var key = TrailerCacheStore.ComputeKey(canonical);
        if (cache.TryGetCachedPath(key, out _))
        {
            return (true, null);
        }

        var resolvedTools = tools.Resolve(config);
        if (string.IsNullOrWhiteSpace(resolvedTools.FfmpegPath))
        {
            throw new TrailerUnavailableException("ffmpeg is not available on this server.");
        }

        var download = GetOrStartDownload(key, canonical, config, resolvedTools, isPrewarm: false);
        download.ScheduleIdleCancel(TimeSpan.FromSeconds(15));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var duration = await download.ResolvedDuration.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (cache.TryGetCachedPath(key, out _), duration);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (cache.TryGetCachedPath(key, out _), null);
        }
    }

    /// <summary>
    /// Streams a trailer to <paramref name="destination"/>, serving from cache if available or
    /// streaming live chunks as ffmpeg writes them to disk.
    /// </summary>
    public async Task StreamAsync(string rawUrl, Stream destination, CancellationToken cancellationToken)
    {
        var config = getConfig();
        if (!config.EnableTrailers) throw new TrailerUnavailableException("Trailer streaming is disabled.");
        if (!TrailerCacheStore.TryCanonicalizeUrl(rawUrl, out var canonical))
        {
            throw new TrailerNotFoundException("Invalid trailer URL.");
        }

        var key = TrailerCacheStore.ComputeKey(canonical);
        if (cache.TryGetCachedPath(key, out var cachedPath))
        {
            await using var file = new FileStream(cachedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true);
            await file.CopyToAsync(destination, 32768, cancellationToken).ConfigureAwait(false);
            return;
        }

        var resolvedTools = tools.Resolve(config);
        if (string.IsNullOrWhiteSpace(resolvedTools.FfmpegPath))
        {
            throw new TrailerUnavailableException("ffmpeg is not available on this server.");
        }

        var download = GetOrStartDownload(key, canonical, config, resolvedTools, isPrewarm: false);
        await download.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    private ActiveDownload GetOrStartDownload(
        string key,
        string canonicalUrl,
        PluginConfiguration config,
        ResolvedTools resolvedTools,
        bool isPrewarm)
    {
        return active.GetOrAdd(key, _ =>
        {
            var partPath = cache.CreatePartPath(key);
            var download = new ActiveDownload(key, partPath, isPrewarm, shutdownCts.Token);
            download.Start(() => RunDownloadAsync(download, canonicalUrl, config, resolvedTools));
            return download;
        });
    }

    private async Task RunDownloadAsync(
        ActiveDownload download,
        string canonicalUrl,
        PluginConfiguration config,
        ResolvedTools resolvedTools)
    {
        var acquiredSlot = false;
        try
        {
            await downloadSlots.WaitAsync(download.Token).ConfigureAwait(false);
            acquiredSlot = true;

            var (streams, usedBuiltIn) = await ResolveStreamsHybridAsync(canonicalUrl, config, resolvedTools, download.Token).ConfigureAwait(false);
            download.SetResolvedDuration(streams.DurationSeconds);

            try
            {
                await RemuxToPartFileAsync(download, resolvedTools.FfmpegPath!, streams).ConfigureAwait(false);
            }
            catch (Exception ex) when (usedBuiltIn && download.BytesWritten == 0 && ex is not OperationCanceledException)
            {
                // Built-in YoutubeExplode can return a manifest whose stream URL fails with HTTP 403 in ffmpeg
                // (e.g. YouTube PO-token or cipher changes). Fall back automatically to yt-dlp + Deno before failing.
                logger?.LogInformation(ex, "Built-in stream remux failed before first byte; falling back to yt-dlp.");
                TrailerCacheStore.TryDelete(download.PartPath);
                var fallbackStreams = await ResolveWithYtDlpFallbackAsync(canonicalUrl, config, resolvedTools, isYouTube: true, download.Token).ConfigureAwait(false);
                download.SetResolvedDuration(fallbackStreams.DurationSeconds);
                await RemuxToPartFileAsync(download, resolvedTools.FfmpegPath!, fallbackStreams).ConfigureAwait(false);
            }

            if (download.BytesWritten <= 0)
            {
                throw new TrailerResolutionException("Remux produced an empty trailer stream.");
            }

            // Re-mux local disk file into a standard +faststart MP4 so cached playback opens and seeks instantly.
            var faststartPath = download.PartPath + ".faststart.mp4";
            var finalized = await runner.FinalizeFaststartAsync(resolvedTools.FfmpegPath!, download.PartPath, faststartPath, download.Token).ConfigureAwait(false);
            if (finalized)
            {
                var committedPath = cache.CommitPart(download.Key, faststartPath, config.EffectiveTrailerCacheMaxBytes);
                download.MarkCompleted(committedPath, keepPartForActiveConsumers: true);
            }
            else
            {
                TrailerCacheStore.TryDelete(faststartPath);
                var committedPath = cache.CommitPart(download.Key, download.PartPath, config.EffectiveTrailerCacheMaxBytes);
                download.MarkCompleted(committedPath, keepPartForActiveConsumers: false);
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                logger?.LogWarning(ex, "Chroma trailer stream failed for key {Key}", download.Key);
            }
            TrailerCacheStore.TryDelete(download.PartPath);
            TrailerCacheStore.TryDelete(download.PartPath + ".faststart.mp4");
            download.MarkFailed(ex);
        }
        finally
        {
            if (acquiredSlot) downloadSlots.Release();
            active.TryRemove(new KeyValuePair<string, ActiveDownload>(download.Key, download));
            download.DisposeCts();
        }
    }

    private async Task RemuxToPartFileAsync(ActiveDownload download, string ffmpegPath, ResolvedTrailerStreams streams)
    {
        await using var writer = new FileStream(
            download.PartPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read | FileShare.Delete,
            32768,
            useAsync: true);
        await using var tee = new NotifyingWriteStream(writer, download.ReportBytesWritten);
        await runner.RemuxToStreamAsync(ffmpegPath, streams, tee, download.Token).ConfigureAwait(false);
        await tee.FlushAsync(download.Token).ConfigureAwait(false);
    }

    private async Task<(ResolvedTrailerStreams Streams, bool UsedBuiltIn)> ResolveStreamsHybridAsync(
        string canonicalUrl,
        PluginConfiguration config,
        ResolvedTools resolvedTools,
        CancellationToken cancellationToken)
    {
        // Direct media files need no extractor at all.
        if (Uri.TryCreate(canonicalUrl, UriKind.Absolute, out var uri) &&
            DirectMediaExtensions.Contains(Path.GetExtension(uri.AbsolutePath)))
        {
            return (new ResolvedTrailerStreams([new ResolvedMediaInput(canonicalUrl, new Dictionary<string, string>())]), false);
        }

        var isYouTube = canonicalUrl.StartsWith("https://www.youtube.com/watch?v=", StringComparison.Ordinal);
        var explicitYtDlp = !string.IsNullOrWhiteSpace(config.YtDlpPath);

        // Fast path: built-in C# YoutubeExplode (zero external processes, ~0.4s on Pi).
        Exception? builtInError = null;
        if (isYouTube && !explicitYtDlp)
        {
            try
            {
                var streams = await builtInYouTube.ResolveAsync(canonicalUrl, cancellationToken).ConfigureAwait(false);
                return (streams, true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                builtInError = ex;
                logger?.LogInformation(ex, "Built-in trailer resolver failed; attempting yt-dlp fallback.");
            }
        }

        try
        {
            var streams = await ResolveWithYtDlpFallbackAsync(canonicalUrl, config, resolvedTools, isYouTube, cancellationToken).ConfigureAwait(false);
            return (streams, false);
        }
        catch (TrailerResolutionException) when (isYouTube && explicitYtDlp)
        {
            // If admin explicitly set a bad YtDlpPath and URL is YouTube, rescue with built-in resolver.
            var streams = await builtInYouTube.ResolveAsync(canonicalUrl, cancellationToken).ConfigureAwait(false);
            return (streams, true);
        }
        catch (TrailerResolutionException ex) when (builtInError is not null)
        {
            throw new TrailerResolutionException(ex.Message, builtInError);
        }
    }

    private async Task<ResolvedTrailerStreams> ResolveWithYtDlpFallbackAsync(
        string canonicalUrl,
        PluginConfiguration config,
        ResolvedTools resolvedTools,
        bool isYouTube,
        CancellationToken cancellationToken)
    {
        var ytDlpPath = resolvedTools.YtDlpPath;
        if (string.IsNullOrWhiteSpace(ytDlpPath) && config.AutoManageTools && managedTools is not null)
        {
            ytDlpPath = await managedTools.EnsureYtDlpAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(ytDlpPath))
        {
            throw new TrailerResolutionException("No yt-dlp fallback binary is available.");
        }

        var jsRuntime = resolvedTools.JsRuntime;
        if (jsRuntime is null && isYouTube && config.AutoManageTools && managedTools is not null)
        {
            if (await managedTools.EnsureDenoAsync(cancellationToken).ConfigureAwait(false) is { } denoPath)
            {
                jsRuntime = new JsRuntimeInfo("deno", denoPath);
            }
        }

        try
        {
            return await runner.ResolveWithYtDlpAsync(ytDlpPath, canonicalUrl, jsRuntime, cancellationToken).ConfigureAwait(false);
        }
        catch (ManagedBinaryBlockedException ex)
        {
            if (managedTools?.IsManagedPath(ytDlpPath) == true)
            {
                managedTools.MarkExecutionBlocked();
            }
            throw new TrailerResolutionException("Managed yt-dlp binary cannot execute on this filesystem.", ex);
        }
        catch (TrailerResolutionException)
        {
            // If a managed yt-dlp binary is older than 24h, refresh once from GitHub Releases and retry.
            if (config.AutoManageTools && managedTools is not null &&
                managedTools.IsManagedPath(ytDlpPath) &&
                managedTools.IsStale(ytDlpPath, TimeSpan.FromHours(24)))
            {
                var updated = await managedTools.EnsureYtDlpAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(updated))
                {
                    return await runner.ResolveWithYtDlpAsync(updated, canonicalUrl, jsRuntime, cancellationToken).ConfigureAwait(false);
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Coordinates one producer writing to a temporary .part file with one or more concurrent
    /// HTTP consumers tailing that file as bytes arrive.
    /// </summary>
    private sealed class ActiveDownload
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cts;
        private readonly bool isPrewarm;
        private readonly TaskCompletionSource<double?> durationTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool> progressSignal = NewSignal();
        private long bytesWritten;
        private bool finished;
        private bool deletePartWhenIdle;
        private bool ctsDisposed;
        private Exception? error;
        private string? committedPath;
        private int consumerCount;

        public ActiveDownload(string key, string partPath, bool isPrewarm, CancellationToken shutdownToken)
        {
            Key = key;
            PartPath = partPath;
            this.isPrewarm = isPrewarm;
            cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        }

        public string Key { get; }
        public string PartPath { get; }
        public CancellationToken Token => cts.Token;
        public Task Completion { get; private set; } = Task.CompletedTask;
        public Task<double?> ResolvedDuration => durationTcs.Task;
        public long BytesWritten { get { lock (gate) return bytesWritten; } }

        public void SetResolvedDuration(double? seconds) => durationTcs.TrySetResult(seconds);

        public void ScheduleIdleCancel(TimeSpan grace)
        {
            if (isPrewarm) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(grace).ConfigureAwait(false);
                if (Volatile.Read(ref consumerCount) > 0) return;
                lock (gate)
                {
                    if (!finished && !ctsDisposed)
                    {
                        try { cts.Cancel(); }
                        catch (ObjectDisposedException) { }
                    }
                }
            });
        }

        public void Start(Func<Task> producer)
        {
            Completion = Task.Run(producer);
        }

        public void ReportBytesWritten(int count)
        {
            if (count <= 0) return;
            TaskCompletionSource<bool> current;
            lock (gate)
            {
                bytesWritten += count;
                current = progressSignal;
                progressSignal = NewSignal();
            }
            current.TrySetResult(true);
        }

        public void MarkCompleted(string finalPath, bool keepPartForActiveConsumers)
        {
            bool shouldDeletePartNow;
            lock (gate)
            {
                committedPath = finalPath;
                finished = true;
                deletePartWhenIdle = keepPartForActiveConsumers;
                shouldDeletePartNow = keepPartForActiveConsumers && Volatile.Read(ref consumerCount) == 0;
            }
            durationTcs.TrySetResult(null);
            PulseSignal();
            if (shouldDeletePartNow) TrailerCacheStore.TryDelete(PartPath);
        }

        public void MarkFailed(Exception ex)
        {
            lock (gate)
            {
                error = ex;
                finished = true;
            }
            durationTcs.TrySetResult(null);
            PulseSignal();
        }

        public void DisposeCts()
        {
            lock (gate)
            {
                if (ctsDisposed) return;
                ctsDisposed = true;
            }
            cts.Dispose();
        }

        public async Task CopyToAsync(Stream destination, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref consumerCount);
            FileStream? reader = null;
            var buffer = new byte[32768];
            long offset = 0;

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    long available;
                    bool isDone;
                    Exception? failure;
                    string? finalPath;
                    Task waitSignal;

                    lock (gate)
                    {
                        available = bytesWritten;
                        isDone = finished;
                        failure = error;
                        finalPath = committedPath;
                        waitSignal = progressSignal.Task;
                    }

                    if (failure is not null)
                    {
                        throw failure;
                    }

                    if (available > offset)
                    {
                        reader ??= OpenReader(offset == 0 ? finalPath : null);
                        if (reader is null)
                        {
                            if (isDone && offset == 0 && finalPath is not null)
                            {
                                reader = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true);
                            }
                            else
                            {
                                await waitSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                                continue;
                            }
                        }

                        if (reader.Position != offset) reader.Position = offset;
                        var toRead = (int)Math.Min(buffer.Length, available - offset);
                        var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                        if (read > 0)
                        {
                            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                            offset += read;
                            continue;
                        }
                    }

                    if (isDone)
                    {
                        if (finalPath is not null && reader is null && offset == 0)
                        {
                            reader = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true);
                        }
                        if (reader is not null)
                        {
                            while (true)
                            {
                                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                                if (read <= 0) break;
                                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                                offset += read;
                            }
                        }
                        break;
                    }

                    await waitSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (reader is not null) await reader.DisposeAsync().ConfigureAwait(false);
                if (Interlocked.Decrement(ref consumerCount) == 0)
                {
                    bool shouldDeletePart;
                    bool isDoneNow;
                    lock (gate)
                    {
                        isDoneNow = finished;
                        shouldDeletePart = finished && deletePartWhenIdle;
                    }
                    if (shouldDeletePart)
                    {
                        TrailerCacheStore.TryDelete(PartPath);
                    }
                    else if (!isDoneNow && !isPrewarm)
                    {
                        // Allow a short grace window for players (e.g. FFmpeg/AetherEngine) that close an
                        // initial probe connection and immediately open the playback connection.
                        ScheduleIdleCancel(TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        private FileStream? OpenReader(string? finalPath)
        {
            try
            {
                var path = finalPath is not null && File.Exists(finalPath) ? finalPath : PartPath;
                if (!File.Exists(path)) return null;
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768, useAsync: true);
            }
            catch (FileNotFoundException)
            {
                return finalPath is not null && File.Exists(finalPath)
                    ? new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, useAsync: true)
                    : null;
            }
        }

        private void PulseSignal()
        {
            TaskCompletionSource<bool> current;
            lock (gate)
            {
                current = progressSignal;
                progressSignal = NewSignal();
            }
            current.TrySetResult(true);
        }

        private static TaskCompletionSource<bool> NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class NotifyingWriteStream(Stream inner, Action<int> onWritten) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            inner.Flush();
            onWritten(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            onWritten(buffer.Length);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            onWritten(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

public sealed class TrailerUnavailableException(string message) : Exception(message);
public sealed class TrailerNotFoundException(string message) : Exception(message);
public sealed class ManagedBinaryBlockedException(string message, Exception inner) : Exception(message, inner);
public sealed class TrailerResolutionException : Exception
{
    public TrailerResolutionException(string message) : base(message) { }
    public TrailerResolutionException(string message, Exception inner) : base(message, inner) { }
}
