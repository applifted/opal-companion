using MediaBrowser.Controller.MediaEncoding;

namespace Chroma.Plugin;

public sealed record JsRuntimeInfo(string Kind, string Path);

public sealed record ResolvedTools(string? FfmpegPath, string? YtDlpPath, JsRuntimeInfo? JsRuntime);

public interface ITrailerToolResolver
{
    ResolvedTools Resolve(PluginConfiguration config);
}

public sealed class TrailerToolResolver : ITrailerToolResolver
{
    private static readonly string[] CommonYtDlpPaths =
    [
        "/usr/local/bin/yt-dlp",
        "/usr/bin/yt-dlp",
        "/opt/homebrew/bin/yt-dlp",
        "/config/yt-dlp",
    ];

    private static readonly string[] CommonFfmpegPaths =
    [
        "/usr/lib/jellyfin-ffmpeg/ffmpeg",
        "/usr/local/bin/ffmpeg",
        "/usr/bin/ffmpeg",
        "/opt/homebrew/bin/ffmpeg",
    ];

    private static readonly string[] CommonDenoPaths =
    [
        "/usr/local/bin/deno",
        "/usr/bin/deno",
        "/opt/homebrew/bin/deno",
    ];

    private static readonly string[] CommonNodePaths =
    [
        "/usr/local/bin/node",
        "/usr/bin/node",
        "/opt/homebrew/bin/node",
    ];

    private readonly IMediaEncoder? mediaEncoder;
    private readonly IManagedToolManager? managedTools;
    private readonly Func<string, bool> fileExists;
    private readonly Func<string?> getPathEnv;
    private readonly TimeProvider clock;
    private readonly object gate = new();

    private DateTimeOffset cachedAt = DateTimeOffset.MinValue;
    private (string? YtDlpConfig, string? FfmpegConfig) cachedConfigKey;
    private ResolvedTools? cachedResult;

    public TrailerToolResolver(
        IMediaEncoder? mediaEncoder = null,
        IManagedToolManager? managedTools = null,
        Func<string, bool>? fileExists = null,
        Func<string?>? getPathEnv = null,
        TimeProvider? clock = null)
    {
        this.mediaEncoder = mediaEncoder;
        this.managedTools = managedTools;
        this.fileExists = fileExists ?? File.Exists;
        this.getPathEnv = getPathEnv ?? (() => Environment.GetEnvironmentVariable("PATH"));
        this.clock = clock ?? TimeProvider.System;
    }

    public ResolvedTools Resolve(PluginConfiguration config)
    {
        var key = (config.YtDlpPath?.Trim(), config.FfmpegPath?.Trim());
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (cachedResult is not null && key == cachedConfigKey && now - cachedAt < TimeSpan.FromSeconds(30))
            {
                return cachedResult;
            }
        }

        var ffmpeg = ResolveBinary(key.Item2, "ffmpeg", CommonFfmpegPaths, fallback: mediaEncoder?.EncoderPath);
        var ytDlp = ResolveBinary(key.Item1, "yt-dlp", CommonYtDlpPaths, fallback: null)
            ?? managedTools?.GetInstalledYtDlpPath();
        var jsRuntime = ResolveJsRuntime();
        var result = new ResolvedTools(ffmpeg, ytDlp, jsRuntime);

        lock (gate)
        {
            cachedConfigKey = key;
            cachedAt = now;
            cachedResult = result;
        }
        return result;
    }

    private JsRuntimeInfo? ResolveJsRuntime()
    {
        if (ResolveBinary(null, "deno", CommonDenoPaths, fallback: null) is { } deno)
        {
            return new JsRuntimeInfo("deno", deno);
        }
        if (managedTools?.GetInstalledDenoPath() is { } managedDeno)
        {
            return new JsRuntimeInfo("deno", managedDeno);
        }
        if (ResolveBinary(null, "node", CommonNodePaths, fallback: null) is { } node)
        {
            return new JsRuntimeInfo("node", node);
        }
        return null;
    }

    private string? ResolveBinary(string? explicitPath, string binaryName, string[] commonPaths, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return fileExists(explicitPath) ? explicitPath : null;
        }
        if (!string.IsNullOrWhiteSpace(fallback) && fileExists(fallback))
        {
            return fallback;
        }
        var pathEnv = getPathEnv();
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            var isWindows = OperatingSystem.IsWindows();
            var candidates = isWindows ? new[] { binaryName + ".exe", binaryName } : new[] { binaryName };
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var name in candidates)
                {
                    var full = Path.Combine(dir, name);
                    if (fileExists(full)) return full;
                }
            }
        }
        foreach (var path in commonPaths)
        {
            if (fileExists(path)) return path;
        }
        return null;
    }
}
