using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Chroma.Plugin;

public interface IManagedToolManager
{
    string ToolsDirectory { get; }
    string? GetInstalledYtDlpPath();
    string? GetInstalledDenoPath();
    bool IsManagedPath(string path);
    bool IsStale(string path, TimeSpan maxAge);
    void MarkExecutionBlocked();
    Task<string?> EnsureYtDlpAsync(bool forceRefresh, CancellationToken cancellationToken);
    Task<string?> EnsureDenoAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Downloads and verifies standalone yt-dlp and Deno binaries into Jellyfin's data directory on demand
/// so trailer fallback works out of the box without requiring users to install anything separately.
/// </summary>
public sealed class ManagedToolManager : IManagedToolManager, IDisposable
{
    private const string YtDlpReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string DenoReleaseBase = "https://github.com/denoland/deno/releases/latest/download/";
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(30);

    private readonly string directory;
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly TimeProvider clock;
    private readonly ILogger<ManagedToolManager>? logger;
    private readonly SemaphoreSlim ytDlpGate = new(1, 1);
    private readonly SemaphoreSlim denoGate = new(1, 1);

    private DateTimeOffset ytDlpBackoffUntil = DateTimeOffset.MinValue;
    private DateTimeOffset denoBackoffUntil = DateTimeOffset.MinValue;
    private volatile bool executionBlocked;
    private int disposed;

    public ManagedToolManager(IApplicationPaths paths, ILogger<ManagedToolManager>? logger = null)
        : this(Path.Combine(paths.DataPath, "chroma-tools"), httpClient: null, clock: null, logger: logger)
    {
    }

    public ManagedToolManager(
        string directory,
        HttpClient? httpClient = null,
        TimeProvider? clock = null,
        ILogger<ManagedToolManager>? logger = null)
    {
        this.directory = directory;
        this.clock = clock ?? TimeProvider.System;
        this.logger = logger;
        if (httpClient is not null)
        {
            http = httpClient;
            ownsHttp = false;
        }
        else
        {
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ChromaCompanion/1.1");
            ownsHttp = true;
        }
    }

    public string ToolsDirectory => directory;

    public string? GetInstalledYtDlpPath()
    {
        if (executionBlocked) return null;
        var path = Path.Combine(directory, OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
        return File.Exists(path) ? path : null;
    }

    public string? GetInstalledDenoPath()
    {
        if (executionBlocked) return null;
        var path = Path.Combine(directory, OperatingSystem.IsWindows() ? "deno.exe" : "deno");
        return File.Exists(path) ? path : null;
    }

    public bool IsManagedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var fullRoot = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public bool IsStale(string path, TimeSpan maxAge)
    {
        try
        {
            if (!File.Exists(path)) return true;
            return clock.GetUtcNow().UtcDateTime - File.GetLastWriteTimeUtc(path) >= maxAge;
        }
        catch (IOException) { return false; }
    }

    public void MarkExecutionBlocked() => executionBlocked = true;

    public static string? SelectYtDlpAsset(OSPlatform os, Architecture arch)
    {
        if (os == OSPlatform.Linux)
        {
            return arch switch
            {
                Architecture.X64 => "yt-dlp_linux",
                Architecture.Arm64 => "yt-dlp_linux_aarch64",
                Architecture.Arm => "yt-dlp_linux_armv7l",
                _ => null,
            };
        }
        if (os == OSPlatform.OSX) return "yt-dlp_macos";
        if (os == OSPlatform.Windows && arch is Architecture.X64 or Architecture.Arm64) return "yt-dlp.exe";
        return null;
    }

    public static string? SelectDenoAsset(OSPlatform os, Architecture arch)
    {
        if (os == OSPlatform.Linux)
        {
            return arch switch
            {
                Architecture.X64 => "deno-x86_64-unknown-linux-gnu.zip",
                Architecture.Arm64 => "deno-aarch64-unknown-linux-gnu.zip",
                _ => null,
            };
        }
        if (os == OSPlatform.OSX)
        {
            return arch switch
            {
                Architecture.Arm64 => "deno-aarch64-apple-darwin.zip",
                Architecture.X64 => "deno-x86_64-apple-darwin.zip",
                _ => null,
            };
        }
        if (os == OSPlatform.Windows && arch == Architecture.X64) return "deno-x86_64-pc-windows-msvc.zip";
        return null;
    }

    public static string? ParseSha256Sums(string sumsContent, string assetName)
    {
        foreach (var rawLine in sumsContent.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = rawLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var candidateName = parts[^1].TrimStart('*');
            if (string.Equals(candidateName, assetName, StringComparison.Ordinal) && parts[0].Length == 64)
            {
                return parts[0].ToLowerInvariant();
            }
        }
        return null;
    }

    public async Task<string?> EnsureYtDlpAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (executionBlocked) return null;
        if (!forceRefresh && GetInstalledYtDlpPath() is { } existing) return existing;

        await ytDlpGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (executionBlocked) return null;
            if (!forceRefresh && GetInstalledYtDlpPath() is { } cached) return cached;
            if (clock.GetUtcNow() < ytDlpBackoffUntil) return GetInstalledYtDlpPath();

            var asset = SelectYtDlpAsset(CurrentOs(), RuntimeInformation.ProcessArchitecture);
            if (asset is null) return null;

            Directory.CreateDirectory(directory);
            var sums = await http.GetStringAsync(YtDlpReleaseBase + "SHA2-256SUMS", cancellationToken).ConfigureAwait(false);
            var expectedHash = ParseSha256Sums(sums, asset);
            if (expectedHash is null)
            {
                logger?.LogWarning("Chroma Companion could not find SHA-256 checksum for {Asset}", asset);
                ytDlpBackoffUntil = clock.GetUtcNow() + FailureBackoff;
                return GetInstalledYtDlpPath();
            }

            var targetName = OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp";
            var targetPath = Path.Combine(directory, targetName);
            var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (var response = await http.GetAsync(YtDlpReleaseBase + asset, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    await remote.CopyToAsync(file, 65536, cancellationToken).ConfigureAwait(false);
                }

                var actualHash = await ComputeSha256Async(tempPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    logger?.LogWarning("Chroma Companion rejected yt-dlp download due to SHA-256 mismatch.");
                    TrailerCacheStore.TryDelete(tempPath);
                    ytDlpBackoffUntil = clock.GetUtcNow() + FailureBackoff;
                    return GetInstalledYtDlpPath();
                }

                MakeExecutable(tempPath);
                File.Move(tempPath, targetPath, overwrite: true);
                File.SetLastWriteTimeUtc(targetPath, clock.GetUtcNow().UtcDateTime);
                return targetPath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TrailerCacheStore.TryDelete(tempPath);
                ytDlpBackoffUntil = clock.GetUtcNow() + FailureBackoff;
                logger?.LogWarning(ex, "Chroma Companion failed to download managed yt-dlp binary.");
                return GetInstalledYtDlpPath();
            }
        }
        finally
        {
            ytDlpGate.Release();
        }
    }

    public async Task<string?> EnsureDenoAsync(CancellationToken cancellationToken)
    {
        if (executionBlocked) return null;
        if (GetInstalledDenoPath() is { } existing) return existing;

        await denoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (executionBlocked) return null;
            if (GetInstalledDenoPath() is { } cached) return cached;
            if (clock.GetUtcNow() < denoBackoffUntil) return null;

            var asset = SelectDenoAsset(CurrentOs(), RuntimeInformation.ProcessArchitecture);
            if (asset is null) return null;

            Directory.CreateDirectory(directory);
            var targetName = OperatingSystem.IsWindows() ? "deno.exe" : "deno";
            var targetPath = Path.Combine(directory, targetName);
            var zipPath = targetPath + $".{Guid.NewGuid():N}.zip";
            var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";

            try
            {
                using (var response = await http.GetAsync(DenoReleaseBase + asset, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    await using var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    await remote.CopyToAsync(file, 65536, cancellationToken).ConfigureAwait(false);
                }

                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(Path.GetFileName(e.FullName), targetName, StringComparison.OrdinalIgnoreCase));
                    if (entry is null)
                    {
                        denoBackoffUntil = clock.GetUtcNow() + FailureBackoff;
                        return null;
                    }
                    entry.ExtractToFile(tempPath, overwrite: true);
                }

                MakeExecutable(tempPath);
                File.Move(tempPath, targetPath, overwrite: true);
                File.SetLastWriteTimeUtc(targetPath, clock.GetUtcNow().UtcDateTime);
                return targetPath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                denoBackoffUntil = clock.GetUtcNow() + FailureBackoff;
                logger?.LogWarning(ex, "Chroma Companion failed to download managed Deno runtime.");
                return null;
            }
            finally
            {
                TrailerCacheStore.TryDelete(zipPath);
                TrailerCacheStore.TryDelete(tempPath);
            }
        }
        finally
        {
            denoGate.Release();
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void MakeExecutable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private static OSPlatform CurrentOs()
    {
        if (OperatingSystem.IsLinux()) return OSPlatform.Linux;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        return OSPlatform.Create("UNKNOWN");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        ytDlpGate.Dispose();
        denoGate.Dispose();
        if (ownsHttp) http.Dispose();
    }
}
