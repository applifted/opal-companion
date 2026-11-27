using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Chroma.Plugin;
using MediaBrowser.Controller.MediaEncoding;
using Moq;
using Xunit;

public sealed class TrailerTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "chroma-trailer-tests-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?si=abc", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://m.youtube.com/shorts/dQw4w9WgXcQ", "https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    public void CanonicalizesYouTubeVariantsToSameCacheKey(string input, string expected)
    {
        Assert.True(TrailerCacheStore.TryCanonicalizeUrl(input, out var canonical));
        Assert.Equal(expected, canonical);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("--exec=whoami")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://localhost:8096/secret")]
    [InlineData("http://127.0.0.1/internal")]
    [InlineData("http://192.168.1.50/nas")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("https://user:pass@example.com/trailer.mp4")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    public void RejectsUnsafeOrInvalidTrailerUrls(string? raw)
    {
        Assert.False(TrailerCacheStore.TryCanonicalizeUrl(raw, out _));
    }

    [Fact]
    public void ParsesDualAndSingleYtDlpFormatsAndBuildsCopyOnlyFfmpegArgs()
    {
        const string dualJson = """
        {
          "http_headers": { "User-Agent": "RootUA" },
          "requested_formats": [
            { "url": "https://cdn.example.com/video.mp4", "http_headers": { "User-Agent": "VideoUA", "Referer": "https://www.youtube.com/" } },
            { "url": "https://cdn.example.com/audio.m4a", "http_headers": { "User-Agent": "AudioUA" } }
          ]
        }
        """;
        var dual = ProcessTrailerRunner.ParseYtDlpJson(dualJson);
        Assert.Equal(2, dual.Inputs.Count);
        var ffmpegArgs = ProcessTrailerRunner.BuildFfmpegArguments(dual);
        Assert.Contains("-c", ffmpegArgs);
        Assert.Contains("copy", ffmpegArgs);
        Assert.Contains("frag_keyframe+empty_moov+default_base_moof", ffmpegArgs);
        Assert.Contains("0:v:0", ffmpegArgs);
        Assert.Contains("1:a:0", ffmpegArgs);
        Assert.Equal("pipe:1", ffmpegArgs[^1]);

        const string singleJson = """
        {
          "url": "https://cdn.example.com/muxed.mp4",
          "http_headers": { "User-Agent": "SingleUA" }
        }
        """;
        var single = ProcessTrailerRunner.ParseYtDlpJson(singleJson);
        Assert.Single(single.Inputs);
        var singleArgs = ProcessTrailerRunner.BuildFfmpegArguments(single);
        Assert.DoesNotContain("-map", singleArgs);

        var js = new JsRuntimeInfo("deno", "/data/chroma-tools/deno");
        var ytArgs = ProcessTrailerRunner.BuildYtDlpArguments("https://www.youtube.com/watch?v=dQw4w9WgXcQ", js);
        Assert.Contains("--js-runtimes", ytArgs);
        Assert.Contains("deno:/data/chroma-tools/deno", ytArgs);
        Assert.Contains("ejs:github", ytArgs);
        Assert.Equal("--", ytArgs[^2]);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", ytArgs[^1]);
    }

    [Fact]
    public void YoutubeExplodeSelectorPrefersMp4H264AtMost1080pAndAac()
    {
        var selected = YoutubeExplodeResolver.SelectBestStreams(
            videoOnly:
            [
                new StreamCandidate("https://cdn/2160-avc1.mp4", "mp4", "avc1.640033", 2160, 12_000_000),
                new StreamCandidate("https://cdn/1080-vp9.webm", "webm", "vp9", 1080, 4_000_000),
                new StreamCandidate("https://cdn/1080-avc1.mp4", "mp4", "avc1.640028", 1080, 3_500_000),
                new StreamCandidate("https://cdn/720-avc1.mp4", "mp4", "avc1.4d401f", 720, 1_500_000),
            ],
            audioOnly:
            [
                new StreamCandidate("https://cdn/opus.webm", "webm", "opus", 0, 160_000),
                new StreamCandidate("https://cdn/aac.m4a", "mp4", "mp4a.40.2", 0, 128_000),
            ],
            muxed:
            [
                new StreamCandidate("https://cdn/360-muxed.mp4", "mp4", "avc1.42001E", 360, 500_000),
            ]);

        Assert.Equal(2, selected.Inputs.Count);
        Assert.Equal("https://cdn/1080-avc1.mp4", selected.Inputs[0].Url);
        Assert.Equal("https://cdn/aac.m4a", selected.Inputs[1].Url);
    }

    [Fact]
    public void LruCacheEvictsOldestEntriesAndCleansStaleParts()
    {
        var clock = new ManualClock();
        var store = new TrailerCacheStore(directory, clock);

        void WriteCommitted(string url, int bytes)
        {
            var key = TrailerCacheStore.ComputeKey(url);
            var part = store.CreatePartPath(key);
            File.WriteAllBytes(part, new byte[bytes]);
            store.CommitPart(key, part, maxBytes: 2500);
        }

        WriteCommitted("https://www.youtube.com/watch?v=AAAAAAAAAAA", 1000);
        clock.Now += TimeSpan.FromHours(2);
        WriteCommitted("https://www.youtube.com/watch?v=BBBBBBBBBBB", 1000);
        clock.Now += TimeSpan.FromHours(2);

        // Touch A so B becomes the least-recently-used file.
        Assert.True(store.TryGetCachedPath(TrailerCacheStore.ComputeKey("https://www.youtube.com/watch?v=AAAAAAAAAAA"), out _));
        clock.Now += TimeSpan.FromHours(2);

        WriteCommitted("https://www.youtube.com/watch?v=CCCCCCCCCCC", 1000);

        Assert.True(store.TryGetCachedPath(TrailerCacheStore.ComputeKey("https://www.youtube.com/watch?v=AAAAAAAAAAA"), out _));
        Assert.False(store.TryGetCachedPath(TrailerCacheStore.ComputeKey("https://www.youtube.com/watch?v=BBBBBBBBBBB"), out _));
        Assert.True(store.TryGetCachedPath(TrailerCacheStore.ComputeKey("https://www.youtube.com/watch?v=CCCCCCCCCCC"), out _));

        var stale = store.CreatePartPath("stale");
        File.WriteAllBytes(stale, [1, 2, 3]);
        store.CleanupStaleParts();
        Assert.False(File.Exists(stale));
        Assert.True(store.TryGetCachedPath(TrailerCacheStore.ComputeKey("https://www.youtube.com/watch?v=CCCCCCCCCCC"), out _));
    }

    [Fact]
    public async Task HybridUsesBuiltInResolverOutOfTheBoxWithoutYtDlpAndCoalescesStreams()
    {
        var store = new TrailerCacheStore(directory);
        var tools = new Mock<ITrailerToolResolver>();
        // Only ffmpeg is available (standard Jellyfin install with NO yt-dlp installed!).
        tools.Setup(t => t.Resolve(It.IsAny<PluginConfiguration>())).Returns(new ResolvedTools("/bin/ffmpeg", null, null));

        var firstChunkWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondChunk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builtInResolveCount = 0;

        var builtIn = new Mock<IYouTubeStreamResolver>();
        builtIn.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref builtInResolveCount);
                return Task.FromResult(new ResolvedTrailerStreams([new ResolvedMediaInput("https://cdn.example.com/v.mp4", new Dictionary<string, string>())]));
            });

        var runner = new FakeRunner(
            onResolve: (_, _, _) => throw new InvalidOperationException("yt-dlp should not be called when built-in succeeds"),
            onRemux: async (_, destination, ct) =>
            {
                await destination.WriteAsync(Encoding.UTF8.GetBytes("CHUNK-ONE-"), ct);
                await destination.FlushAsync(ct);
                firstChunkWritten.TrySetResult(true);
                await allowSecondChunk.Task.WaitAsync(ct);
                await destination.WriteAsync(Encoding.UTF8.GetBytes("CHUNK-TWO"), ct);
                await destination.FlushAsync(ct);
            });

        using var service = new TrailerStreamService(store, tools.Object, runner, builtIn.Object, managedTools: null, getConfig: () => new PluginConfiguration());
        Assert.True(service.IsAvailable);

        const string url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
        using var out1 = new MemoryStream();
        using var out2 = new MemoryStream();

        var stream1 = service.StreamAsync(url, out1, CancellationToken.None);
        await firstChunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stream2 = service.StreamAsync(url, out2, CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (out1.Length == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(out1.Length > 0, "Expected first chunk to stream before remux finished.");

        allowSecondChunk.TrySetResult(true);
        await Task.WhenAll(stream1, stream2);

        Assert.Equal(1, builtInResolveCount);
        Assert.Equal("CHUNK-ONE-CHUNK-TWO", Encoding.UTF8.GetString(out1.ToArray()));
        Assert.Equal("CHUNK-ONE-CHUNK-TWO", Encoding.UTF8.GetString(out2.ToArray()));
        Assert.True(service.TryGetCachedFile("https://youtu.be/dQw4w9WgXcQ", out var cachedPath));
        Assert.Equal("CHUNK-ONE-CHUNK-TWO", File.ReadAllText(cachedPath));
    }

    [Fact]
    public async Task HybridFallsBackToAutoManagedYtDlpAndDenoWhenBuiltInFails()
    {
        var store = new TrailerCacheStore(directory);
        var tools = new Mock<ITrailerToolResolver>();
        tools.Setup(t => t.Resolve(It.IsAny<PluginConfiguration>())).Returns(new ResolvedTools("/bin/ffmpeg", null, null));

        var builtIn = new Mock<IYouTubeStreamResolver>();
        builtIn.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TrailerResolutionException("YouTube cipher changed"));

        var managed = new Mock<IManagedToolManager>();
        managed.Setup(m => m.EnsureYtDlpAsync(false, It.IsAny<CancellationToken>())).ReturnsAsync("/data/chroma-tools/yt-dlp");
        managed.Setup(m => m.EnsureDenoAsync(It.IsAny<CancellationToken>())).ReturnsAsync("/data/chroma-tools/deno");

        JsRuntimeInfo? capturedJs = null;
        string? capturedYtDlp = null;
        var runner = new FakeRunner(
            onResolve: (ytDlpPath, _, js) =>
            {
                capturedYtDlp = ytDlpPath;
                capturedJs = js;
                return Task.FromResult(new ResolvedTrailerStreams([new ResolvedMediaInput("https://cdn/fallback.mp4", new Dictionary<string, string>())]));
            },
            onRemux: async (_, destination, ct) =>
            {
                await destination.WriteAsync(Encoding.UTF8.GetBytes("FALLBACK-MP4"), ct);
            });

        using var service = new TrailerStreamService(store, tools.Object, runner, builtIn.Object, managed.Object, () => new PluginConfiguration());
        using var output = new MemoryStream();
        await service.StreamAsync("https://www.youtube.com/watch?v=YE7VzlLtp-4", output, CancellationToken.None);

        Assert.Equal("/data/chroma-tools/yt-dlp", capturedYtDlp);
        Assert.Equal(new JsRuntimeInfo("deno", "/data/chroma-tools/deno"), capturedJs);
        Assert.Equal("FALLBACK-MP4", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void ToolResolverUsesJellyfinEncoderAndIsAvailableWithoutYtDlp()
    {
        var encoder = new Mock<IMediaEncoder>();
        encoder.SetupGet(e => e.EncoderPath).Returns("/usr/lib/jellyfin-ffmpeg/ffmpeg");
        var existing = new HashSet<string> { "/usr/lib/jellyfin-ffmpeg/ffmpeg" };
        var resolver = new TrailerToolResolver(encoder.Object, managedTools: null, fileExists: existing.Contains, getPathEnv: () => "/usr/bin");

        var resolved = resolver.Resolve(new PluginConfiguration());
        Assert.Equal("/usr/lib/jellyfin-ffmpeg/ffmpeg", resolved.FfmpegPath);
        Assert.Null(resolved.YtDlpPath);

        var store = new TrailerCacheStore(directory);
        using var enabled = new TrailerStreamService(store, resolver, new Mock<ITrailerProcessRunner>().Object,
            new Mock<IYouTubeStreamResolver>().Object, managedTools: null, () => new PluginConfiguration { EnableTrailers = true });
        Assert.True(enabled.IsAvailable);

        using var disabled = new TrailerStreamService(store, resolver, new Mock<ITrailerProcessRunner>().Object,
            new Mock<IYouTubeStreamResolver>().Object, managedTools: null, () => new PluginConfiguration { EnableTrailers = false });
        Assert.False(disabled.IsAvailable);

        var missingResolver = new TrailerToolResolver(encoder.Object, managedTools: null, fileExists: _ => false, getPathEnv: () => "");
        using var missingFfmpeg = new TrailerStreamService(store, missingResolver, new Mock<ITrailerProcessRunner>().Object,
            new Mock<IYouTubeStreamResolver>().Object, managedTools: null, () => new PluginConfiguration { EnableTrailers = true });
        Assert.False(missingFfmpeg.IsAvailable);
    }

    [Fact]
    public async Task ManagedToolManagerVerifiesSha256AndExtractsDenoZip()
    {
        Assert.Equal("yt-dlp_linux_aarch64", ManagedToolManager.SelectYtDlpAsset(OSPlatform.Linux, Architecture.Arm64));
        Assert.Equal("yt-dlp_linux", ManagedToolManager.SelectYtDlpAsset(OSPlatform.Linux, Architecture.X64));
        Assert.Equal("yt-dlp_macos", ManagedToolManager.SelectYtDlpAsset(OSPlatform.OSX, Architecture.Arm64));
        Assert.Equal("deno-aarch64-unknown-linux-gnu.zip", ManagedToolManager.SelectDenoAsset(OSPlatform.Linux, Architecture.Arm64));
        Assert.Equal("deno-x86_64-unknown-linux-gnu.zip", ManagedToolManager.SelectDenoAsset(OSPlatform.Linux, Architecture.X64));

        var ytPayload = Encoding.UTF8.GetBytes("fake-yt-dlp-binary");
        var ytSha = Convert.ToHexString(SHA256.HashData(ytPayload)).ToLowerInvariant();
        var expectedYtAsset = ManagedToolManager.SelectYtDlpAsset(
            OperatingSystem.IsLinux() ? OSPlatform.Linux : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Windows,
            RuntimeInformation.ProcessArchitecture)!;
        var expectedDenoAsset = ManagedToolManager.SelectDenoAsset(
            OperatingSystem.IsLinux() ? OSPlatform.Linux : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Windows,
            RuntimeInformation.ProcessArchitecture)!;

        // Build a valid in-memory zip containing the deno binary.
        byte[] denoZipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry(OperatingSystem.IsWindows() ? "deno.exe" : "deno");
                await using var entryStream = entry.Open();
                await entryStream.WriteAsync(Encoding.UTF8.GetBytes("fake-deno-binary"));
            }
            denoZipBytes = ms.ToArray();
        }

        var handler = new FakeHttpHandler(url =>
        {
            if (url.EndsWith("/SHA2-256SUMS", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{ytSha}  {expectedYtAsset}\n") };
            if (url.EndsWith("/" + expectedYtAsset, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ytPayload) };
            if (url.EndsWith("/" + expectedDenoAsset, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(denoZipBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var manager = new ManagedToolManager(Path.Combine(directory, "tools"), http);

        var ytPath = await manager.EnsureYtDlpAsync(forceRefresh: false, CancellationToken.None);
        Assert.NotNull(ytPath);
        Assert.Equal("fake-yt-dlp-binary", File.ReadAllText(ytPath!));
        Assert.True(manager.IsManagedPath(ytPath!));

        var denoPath = await manager.EnsureDenoAsync(CancellationToken.None);
        Assert.NotNull(denoPath);
        Assert.Equal("fake-deno-binary", File.ReadAllText(denoPath!));
    }

    [Fact]
    public async Task ShutdownAndRepeatedDisposeAreIdempotent()
    {
        var store = new TrailerCacheStore(directory);
        var tools = new Mock<ITrailerToolResolver>();
        var service = new TrailerStreamService(
            store,
            tools.Object,
            new Mock<ITrailerProcessRunner>().Object,
            new Mock<IYouTubeStreamResolver>().Object);

        // DI registers TrailerStreamService both directly and as IHostedService, so Dispose can run twice on shutdown.
        await service.StopAsync(CancellationToken.None);
        service.Dispose();
        service.Dispose();
        await service.StopAsync(CancellationToken.None);

        var manager = new ManagedToolManager(Path.Combine(directory, "dispose-tools"));
        manager.Dispose();
        manager.Dispose();
    }

    [Fact]
    public async Task FallsBackToYtDlpWhenBuiltInStreamFailsAtRemuxBeforeFirstByte()
    {
        var store = new TrailerCacheStore(directory);
        var tools = new Mock<ITrailerToolResolver>();
        tools.Setup(t => t.Resolve(It.IsAny<PluginConfiguration>()))
            .Returns(new ResolvedTools("/bin/ffmpeg", "/usr/bin/yt-dlp", new JsRuntimeInfo("deno", "/usr/bin/deno")));

        var builtIn = new Mock<IYouTubeStreamResolver>();
        builtIn.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedTrailerStreams([new ResolvedMediaInput("https://cdn/403-stream.mp4", new Dictionary<string, string>())]));

        var remuxAttempt = 0;
        var ytDlpCalls = 0;
        var runner = new FakeRunner(
            onResolve: (_, _, _) =>
            {
                Interlocked.Increment(ref ytDlpCalls);
                return Task.FromResult(new ResolvedTrailerStreams([new ResolvedMediaInput("https://cdn/working-stream.mp4", new Dictionary<string, string>())]));
            },
            onRemux: async (streams, destination, ct) =>
            {
                if (Interlocked.Increment(ref remuxAttempt) == 1)
                {
                    throw new TrailerResolutionException("ffmpeg exited with code 1: HTTP 403 Forbidden");
                }
                Assert.Equal("https://cdn/working-stream.mp4", streams.Inputs[0].Url);
                await destination.WriteAsync(Encoding.UTF8.GetBytes("RECOVERED-MP4"), ct);
            });

        using var service = new TrailerStreamService(store, tools.Object, runner, builtIn.Object, managedTools: null, () => new PluginConfiguration());
        using var output = new MemoryStream();
        await service.StreamAsync("https://www.youtube.com/watch?v=aqz-KE-bpKQ", output, CancellationToken.None);

        Assert.Equal(1, ytDlpCalls);
        Assert.Equal(2, remuxAttempt);
        Assert.Equal("RECOVERED-MP4", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task PrepareAsyncReturnsResolvedDurationAndFaststartCommitsCleanly()
    {
        Assert.Equal(162.929, YoutubeExplodeResolver.ExtractDurationSeconds("https://rr3.googlevideo.com/videoplayback?itag=137&dur=162.929&clen=66490563"));
        var parsed = ProcessTrailerRunner.ParseYtDlpJson("""{"url":"https://cdn/t.mp4","duration":146.5}""");
        Assert.Equal(146.5, parsed.DurationSeconds);

        var store = new TrailerCacheStore(directory);
        var tools = new Mock<ITrailerToolResolver>();
        tools.Setup(t => t.Resolve(It.IsAny<PluginConfiguration>())).Returns(new ResolvedTools("/bin/ffmpeg", null, null));

        var builtIn = new Mock<IYouTubeStreamResolver>();
        builtIn.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedTrailerStreams(
                [new ResolvedMediaInput("https://rr3.googlevideo.com/videoplayback?dur=142.5", new Dictionary<string, string>())],
                DurationSeconds: 142.5));

        var runner = new FakeRunner(
            onResolve: (_, _, _) => throw new InvalidOperationException(),
            onRemux: async (_, destination, ct) =>
            {
                await destination.WriteAsync(Encoding.UTF8.GetBytes("FRAGMENTED-MP4"), ct);
            },
            onFinalize: (_, dest, _) =>
            {
                File.WriteAllText(dest, "FASTSTART-MP4");
                return Task.FromResult(true);
            });

        using var service = new TrailerStreamService(store, tools.Object, runner, builtIn.Object, managedTools: null, () => new PluginConfiguration());
        const string url = "https://www.youtube.com/watch?v=TEN-2uTi2c0";
        var (_, duration) = await service.PrepareAsync(url, CancellationToken.None);
        Assert.Equal(142.5, duration);

        using var output = new MemoryStream();
        await service.StreamAsync(url, output, CancellationToken.None);
        Assert.True(service.TryGetCachedFile(url, out var cachedPath));
        Assert.Equal("FASTSTART-MP4", File.ReadAllText(cachedPath));
    }

    private sealed class FakeHttpHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri?.AbsoluteUri ?? string.Empty));
    }

    private sealed class FakeRunner(
        Func<string, string, JsRuntimeInfo?, Task<ResolvedTrailerStreams>> onResolve,
        Func<ResolvedTrailerStreams, Stream, CancellationToken, Task> onRemux,
        Func<string, string, CancellationToken, Task<bool>>? onFinalize = null) : ITrailerProcessRunner
    {
        public Task<ResolvedTrailerStreams> ResolveWithYtDlpAsync(
            string ytDlpPath,
            string trailerUrl,
            JsRuntimeInfo? jsRuntime,
            CancellationToken cancellationToken) =>
            onResolve(ytDlpPath, trailerUrl, jsRuntime);

        public Task RemuxToStreamAsync(string ffmpegPath, ResolvedTrailerStreams streams, Stream destination, CancellationToken cancellationToken) =>
            onRemux(streams, destination, cancellationToken);

        public Task<bool> FinalizeFaststartAsync(string ffmpegPath, string sourcePath, string destinationPath, CancellationToken cancellationToken) =>
            onFinalize is not null ? onFinalize(sourcePath, destinationPath, cancellationToken) : Task.FromResult(false);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
