using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.TV;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Opal.Plugin;
using Xunit;

public sealed class TrailerResolverTests : IDisposable
{
    private readonly List<IDisposable> disposables = [];
    private readonly User user = new("viewer", "auth", "reset");
    private readonly Mock<IUserManager> users = new();
    private readonly Mock<ILibraryManager> library = new();
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));

    public TrailerResolverTests()
    {
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
    }

    public void Dispose() => disposables.ForEach(d => d.Dispose());

    private OpalController CreateController(TrailerResolverService? trailerService)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        var userData = new Mock<IUserDataManager>();
        var journal = new ChangeJournal(paths.Object, library.Object, userData.Object);
        var push = new PushNotificationService(
            paths.Object,
            library.Object,
            users.Object,
            userData.Object,
            new Mock<IServerApplicationHost>().Object,
            NullLogger<PushNotificationService>.Instance);
        disposables.Add(journal);
        disposables.Add(push);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())], "test")),
        };

        return new OpalController(
            users.Object,
            library.Object,
            new Mock<IDtoService>().Object,
            new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object,
            userData.Object,
            new Mock<ISimilarItemsManager>().Object,
            new Mock<IPlaylistManager>().Object,
            journal,
            push,
            trailers: trailerService)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private TrailerResolverService CreateService(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handlerFunc,
        TimeSpan? upstreamTimeout = null,
        TimeSpan? positiveCacheMaxTtl = null,
        TimeSpan? positiveCacheFallbackTtl = null,
        TimeSpan? expirySafetyMargin = null,
        TimeSpan? negativeCacheTtl = null,
        int maxCacheEntries = TrailerResolverService.DefaultMaxCacheEntries)
    {
        var handler = new StubHttpMessageHandler(handlerFunc);
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var service = new TrailerResolverService(
            NullLogger<TrailerResolverService>.Instance,
            client,
            timeProvider: clock,
            upstreamTimeout: upstreamTimeout,
            positiveCacheMaxTtl: positiveCacheMaxTtl,
            positiveCacheFallbackTtl: positiveCacheFallbackTtl,
            expirySafetyMargin: expirySafetyMargin,
            negativeCacheTtl: negativeCacheTtl,
            maxCacheEntries: maxCacheEntries,
            ownsHttpClient: true);
        disposables.Add(service);
        return service;
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private string BuildTrailerPayload(
        string imdbId,
        long expiresUnix,
        bool includeClip = true,
        bool include1080p = true,
        bool include4k = false)
    {
        var urls = new List<object>();
        if (include4k)
        {
            urls.Add(new
            {
                displayName = new { value = "2160p" },
                url = $"https://imdb-video.media-imdb.com/vi100/2160p.mp4?Expires={expiresUnix}&Signature=abc",
                videoDefinition = "DEF_2160p",
                videoMimeType = "MP4",
            });
        }
        urls.Add(new
        {
            displayName = new { value = "DASH" },
            url = $"https://imdb-video.media-imdb.com/vi100/manifest.mpd?Expires={expiresUnix}",
            videoDefinition = "DEF_1080p",
            videoMimeType = "DASH",
        });
        urls.Add(new
        {
            displayName = new { value = "720p" },
            url = $"https://imdb-video.media-imdb.com/vi100/720p.mp4?Expires={expiresUnix}&Signature=abc",
            videoDefinition = "DEF_720p",
            videoMimeType = "MP4",
        });
        if (include1080p)
        {
            urls.Add(new
            {
                displayName = new { value = "1080p" },
                url = $"https://imdb-video.media-imdb.com/vi100/1080p.mp4?Expires={expiresUnix}&Signature=abc",
                videoDefinition = "DEF_1080p",
                videoMimeType = "MP4",
            });
        }
        urls.Add(new
        {
            displayName = new { value = "AUTO" },
            url = $"https://imdb-video.media-imdb.com/vi100/master.m3u8?Expires={expiresUnix}&Signature=abc",
            videoDefinition = "DEF_AUTO",
            videoMimeType = "M3U8",
        });

        var latestTrailer = new
        {
            id = "vi100",
            name = new { value = "Official Trailer" },
            runtime = new { value = 148 },
            thumbnail = new { url = "https://m.media-amazon.com/images/thumb-100.jpg" },
            contentType = new { id = "amzn1.imdb.video.contenttype.trailer", displayName = new { value = "Trailer" } },
            playbackURLs = urls,
        };

        var edges = new List<object>
        {
            new { node = latestTrailer },
            new
            {
                node = new
                {
                    id = "vi200",
                    name = new { value = "Teaser Trailer" },
                    runtime = new { value = 65 },
                    thumbnail = new { url = "https://m.media-amazon.com/images/thumb-200.jpg" },
                    contentType = new { id = "amzn1.imdb.video.contenttype.trailer", displayName = new { value = "Trailer" } },
                    playbackURLs = new object[]
                    {
                        new
                        {
                            displayName = new { value = "SD" },
                            url = $"https://imdb-video.media-imdb.com/vi200/sd.mp4?Expires={expiresUnix}",
                            videoDefinition = "DEF_SD",
                            videoMimeType = "MP4",
                        },
                        new
                        {
                            displayName = new { value = "AUTO" },
                            url = $"https://imdb-video.media-imdb.com/vi200/master.m3u8?Expires={expiresUnix}",
                            videoDefinition = "DEF_AUTO",
                            videoMimeType = "M3U8",
                        },
                    },
                },
            },
        };

        if (includeClip)
        {
            edges.Add(new
            {
                node = new
                {
                    id = "vi300",
                    name = new { value = "Cast Interview Clip" },
                    runtime = new { value = 90 },
                    thumbnail = new { url = "https://m.media-amazon.com/images/thumb-300.jpg" },
                    contentType = new { id = "amzn1.imdb.video.contenttype.clip", displayName = new { value = "Clip" } },
                    playbackURLs = new object[]
                    {
                        new
                        {
                            displayName = new { value = "1080p" },
                            url = $"https://imdb-video.media-imdb.com/vi300/1080p.mp4?Expires={expiresUnix}",
                            videoDefinition = "DEF_1080p",
                            videoMimeType = "MP4",
                        },
                    },
                },
            });
        }

        return JsonSerializer.Serialize(new
        {
            data = new
            {
                title = new
                {
                    id = imdbId,
                    latestTrailer,
                    primaryVideos = new { edges },
                },
            },
        });
    }

    [Fact]
    public void CapabilitiesAdvertisesTrailers()
    {
        var controller = CreateController(null);
        var ok = Assert.IsType<OkObjectResult>(controller.Capabilities());
        var json = JsonSerializer.Serialize(ok.Value);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("Trailers").GetBoolean());
    }

    [Fact]
    public async Task MovieTrailersSelects1080pMp4DeduplicatesAndFiltersClips()
    {
        var expiresAt = clock.GetUtcNow().AddHours(12);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune: Part Two",
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt15239678" },
        };
        library.Setup(l => l.GetItemById<BaseItem>(movie.Id, user)).Returns(movie);

        string? capturedBody = null;
        string? capturedClientHeader = null;
        var service = CreateService(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            capturedClientHeader = req.Headers.TryGetValues("x-imdb-client-name", out var vals)
                ? vals.FirstOrDefault()
                : null;
            return JsonResponse(BuildTrailerPayload("tt15239678", expiresAt.ToUnixTimeSeconds(), includeClip: true, include1080p: true, include4k: true));
        });

        var controller = CreateController(service);
        var ok = Assert.IsType<OkObjectResult>(await controller.Trailers(movie.Id.ToString("N")));
        var response = Assert.IsType<CompanionTrailersResponse>(ok.Value);

        Assert.Equal("imdb-web-next", capturedClientHeader);
        Assert.Contains("tt15239678", capturedBody);
        Assert.Equal(2, response.Trailers.Length);

        var primary = response.Trailers[0];
        Assert.Equal("vi100", primary.Id);
        Assert.Equal("Official Trailer", primary.Title);
        Assert.Contains("1080p.mp4", primary.Url);
        Assert.Equal("video/mp4", primary.MimeType);
        Assert.Equal(1080, primary.Height);
        Assert.Equal("1080p", primary.Quality);
        Assert.Equal(148, primary.DurationSeconds);
        Assert.Equal("https://m.media-amazon.com/images/thumb-100.jpg", primary.ThumbnailUrl);
        Assert.Equal(expiresAt, primary.ExpiresAt);

        // Second trailer has only SD MP4 and AUTO M3U8 -> prefers AUTO HLS M3U8.
        var teaser = response.Trailers[1];
        Assert.Equal("vi200", teaser.Id);
        Assert.Equal("Teaser Trailer", teaser.Title);
        Assert.Contains("master.m3u8", teaser.Url);
        Assert.Equal("application/vnd.apple.mpegurl", teaser.MimeType);
        Assert.Null(teaser.Height);
        Assert.Equal("AUTO", teaser.Quality);
    }

    [Fact]
    public async Task SeriesAndSeasonFallbackResolveCorrectly()
    {
        var expiresAt = clock.GetUtcNow().AddHours(6);
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Breaking Bad",
            ProviderIds = new Dictionary<string, string> { ["imdb"] = " TT0903747 " },
        };
        var seasonWithoutImdb = new Season
        {
            Id = Guid.NewGuid(),
            Name = "Season 1",
            SeriesId = series.Id,
            ProviderIds = new Dictionary<string, string>(),
        };
        var seasonWithImdb = new Season
        {
            Id = Guid.NewGuid(),
            Name = "Season 2",
            SeriesId = series.Id,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" },
        };

        library.Setup(l => l.GetItemById<BaseItem>(series.Id, user)).Returns(series);
        library.Setup(l => l.GetItemById<BaseItem>(seasonWithoutImdb.Id, user)).Returns(seasonWithoutImdb);
        library.Setup(l => l.GetItemById<BaseItem>(seasonWithImdb.Id, user)).Returns(seasonWithImdb);
        library.Setup(l => l.GetItemById<Series>(series.Id, user)).Returns(series);

        var requestedImdbIds = new List<string>();
        var service = CreateService(async (req, ct) =>
        {
            using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            var id = doc.RootElement.GetProperty("variables").GetProperty("id").GetString()!;
            requestedImdbIds.Add(id);
            return JsonResponse(BuildTrailerPayload(id, expiresAt.ToUnixTimeSeconds()));
        });

        var controller = CreateController(service);

        var seriesOk = Assert.IsType<OkObjectResult>(await controller.Trailers(series.Id.ToString("N")));
        var seriesResponse = Assert.IsType<CompanionTrailersResponse>(seriesOk.Value);
        Assert.NotEmpty(seriesResponse.Trailers);

        // Season without IMDb ID falls back to parent Series and hits cache.
        var seasonOk = Assert.IsType<OkObjectResult>(await controller.Trailers(seasonWithoutImdb.Id.ToString("N")));
        var seasonResponse = Assert.IsType<CompanionTrailersResponse>(seasonOk.Value);
        Assert.Equal(seriesResponse.Trailers.Length, seasonResponse.Trailers.Length);

        // Season with its own IMDb ID resolves its own trailers instead of falling back.
        var ownOk = Assert.IsType<OkObjectResult>(await controller.Trailers(seasonWithImdb.Id.ToString("N")));
        Assert.NotEmpty(Assert.IsType<CompanionTrailersResponse>(ownOk.Value).Trailers);
        Assert.Equal(["tt0903747", "tt1234567"], requestedImdbIds);
    }

    [Fact]
    public async Task SeasonWithInaccessibleParentSeriesReturnsNotFound()
    {
        var seriesId = Guid.NewGuid();
        var season = new Season
        {
            Id = Guid.NewGuid(),
            Name = "Season 1",
            SeriesId = seriesId,
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1111111" },
        };
        library.Setup(l => l.GetItemById<BaseItem>(season.Id, user)).Returns(season);
        library.Setup(l => l.GetItemById<Series>(seriesId, user)).Returns((Series?)null);

        var upstreamCalls = 0;
        var service = CreateService((_, _) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(JsonResponse("{}"));
        });

        var controller = CreateController(service);
        Assert.IsType<NotFoundResult>(await controller.Trailers(season.Id.ToString("N")));
        Assert.Equal(0, upstreamCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nm0000123")]
    public async Task MissingOrInvalidImdbIdReturnsEmptyWithoutUpstreamCall(string? rawImdbId)
    {
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "No IMDb",
            ProviderIds = rawImdbId is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["Imdb"] = rawImdbId },
        };
        library.Setup(l => l.GetItemById<BaseItem>(movie.Id, user)).Returns(movie);

        var upstreamCalls = 0;
        var service = CreateService((_, _) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(JsonResponse("{}"));
        });

        var controller = CreateController(service);
        var ok = Assert.IsType<OkObjectResult>(await controller.Trailers(movie.Id.ToString("N")));
        var response = Assert.IsType<CompanionTrailersResponse>(ok.Value);
        Assert.Empty(response.Trailers);
        Assert.Equal(0, upstreamCalls);
    }

    [Fact]
    public async Task InvalidGuidOrInaccessibleItemReturnsNotFound()
    {
        var hiddenId = Guid.NewGuid();
        library.Setup(l => l.GetItemById<BaseItem>(hiddenId, user)).Returns((BaseItem?)null);

        var service = CreateService((_, _) => Task.FromResult(JsonResponse("{}")));
        var controller = CreateController(service);

        Assert.IsType<NotFoundResult>(await controller.Trailers("not-a-guid"));
        Assert.IsType<NotFoundResult>(await controller.Trailers(Guid.Empty.ToString("N")));
        Assert.IsType<NotFoundResult>(await controller.Trailers(hiddenId.ToString("N")));
    }

    [Fact]
    public async Task UnsupportedItemKindReturnsEmptyWithoutUpstreamCall()
    {
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Pilot",
            ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt0959621" },
        };
        library.Setup(l => l.GetItemById<BaseItem>(episode.Id, user)).Returns(episode);

        var upstreamCalls = 0;
        var service = CreateService((_, _) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(JsonResponse("{}"));
        });

        var controller = CreateController(service);
        var ok = Assert.IsType<OkObjectResult>(await controller.Trailers(episode.Id.ToString("N")));
        var response = Assert.IsType<CompanionTrailersResponse>(ok.Value);
        Assert.Empty(response.Trailers);
        Assert.Equal(0, upstreamCalls);
    }

    [Fact]
    public async Task CacheHitAndExpiryEvictionRespectSignedUrlSafetyMargin()
    {
        var upstreamCalls = 0;
        var service = CreateService(
            (_, _) =>
            {
                Interlocked.Increment(ref upstreamCalls);
                var expiresAt = clock.GetUtcNow().AddHours(2);
                return Task.FromResult(JsonResponse(BuildTrailerPayload("tt0133093", expiresAt.ToUnixTimeSeconds())));
            },
            positiveCacheMaxTtl: TimeSpan.FromHours(6),
            expirySafetyMargin: TimeSpan.FromMinutes(30));

        // 1st call populates cache (URL expires at +120m, safe cache expiry at +90m).
        var first = await service.ResolveByImdbIdAsync("tt0133093");
        Assert.NotEmpty(first);
        Assert.Equal(1, upstreamCalls);

        // At +89m, still a cache hit.
        clock.Advance(TimeSpan.FromMinutes(89));
        var second = await service.ResolveByImdbIdAsync("tt0133093");
        Assert.Equal(first[0].Url, second[0].Url);
        Assert.Equal(1, upstreamCalls);

        // At +91m (within the 30m safety margin), cache entry is evicted and refetched.
        clock.Advance(TimeSpan.FromMinutes(2));
        var third = await service.ResolveByImdbIdAsync("tt0133093");
        Assert.NotEmpty(third);
        Assert.Equal(2, upstreamCalls);
    }

    [Fact]
    public async Task NegativeCachingCachesEmptyResultsAndExpiresAfterTtl()
    {
        var upstreamCalls = 0;
        var service = CreateService(
            (_, _) =>
            {
                Interlocked.Increment(ref upstreamCalls);
                return Task.FromResult(JsonResponse("""{"data":{"title":{"id":"tt9999999","latestTrailer":null,"primaryVideos":{"edges":[]}}}}"""));
            },
            negativeCacheTtl: TimeSpan.FromMinutes(20));

        Assert.Empty(await service.ResolveByImdbIdAsync("tt9999999"));
        Assert.Equal(1, upstreamCalls);

        // Hit negative cache at +10m.
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(await service.ResolveByImdbIdAsync("tt9999999"));
        Assert.Equal(1, upstreamCalls);

        // Negative cache expired at +21m.
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Empty(await service.ResolveByImdbIdAsync("tt9999999"));
        Assert.Equal(2, upstreamCalls);
    }

    [Fact]
    public async Task BoundedCacheEvictsLeastRecentlyUsedEntry()
    {
        var callsByImdb = new Dictionary<string, int>(StringComparer.Ordinal);
        var service = CreateService(
            async (req, ct) =>
            {
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                var id = doc.RootElement.GetProperty("variables").GetProperty("id").GetString()!;
                callsByImdb[id] = callsByImdb.GetValueOrDefault(id) + 1;
                var expiresAt = clock.GetUtcNow().AddHours(6);
                return JsonResponse(BuildTrailerPayload(id, expiresAt.ToUnixTimeSeconds()));
            },
            maxCacheEntries: 2);

        await service.ResolveByImdbIdAsync("tt0000001");
        await service.ResolveByImdbIdAsync("tt0000002");
        // Touch tt0000001 so tt0000002 becomes LRU.
        await service.ResolveByImdbIdAsync("tt0000001");
        // Adding tt0000003 should evict tt0000002.
        await service.ResolveByImdbIdAsync("tt0000003");

        Assert.Equal(1, callsByImdb["tt0000001"]);
        Assert.Equal(1, callsByImdb["tt0000002"]);
        Assert.Equal(1, callsByImdb["tt0000003"]);

        // tt0000001 is still cached; tt0000002 must be refetched.
        await service.ResolveByImdbIdAsync("tt0000001");
        await service.ResolveByImdbIdAsync("tt0000002");

        Assert.Equal(1, callsByImdb["tt0000001"]);
        Assert.Equal(2, callsByImdb["tt0000002"]);
    }

    [Fact]
    public async Task ConcurrentRequestsForSameImdbIdAreCoalesced()
    {
        var upstreamCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiresAt = clock.GetUtcNow().AddHours(6);

        var service = CreateService(async (_, ct) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return JsonResponse(BuildTrailerPayload("tt15239678", expiresAt.ToUnixTimeSeconds()));
        });

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => service.ResolveByImdbIdAsync("tt15239678"))
            .ToArray();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        release.TrySetResult();

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, upstreamCalls);
        Assert.All(results, r => Assert.Equal("vi100", r[0].Id));
    }

    [Fact]
    public async Task CancellingOneCoalescedCallerDoesNotAbortOtherWaiter()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiresAt = clock.GetUtcNow().AddHours(6);

        var service = CreateService(async (_, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return JsonResponse(BuildTrailerPayload("tt0133093", expiresAt.ToUnixTimeSeconds()));
        });

        using var cts1 = new CancellationTokenSource();
        var task1 = service.ResolveByImdbIdAsync("tt0133093", cts1.Token);
        var task2 = service.ResolveByImdbIdAsync("tt0133093", CancellationToken.None);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts1.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);

        release.TrySetResult();
        var result2 = await task2;
        Assert.NotEmpty(result2);
    }

    [Fact]
    public async Task NewCallerAfterAbandonedRequestDoesNotAttachToCancelledFetch()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var expiresAt = clock.GetUtcNow().AddHours(6);

        var service = CreateService(async (_, ct) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                firstStarted.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    firstCancelled.TrySetResult();
                    // Hold the first upstream task open briefly before its finally block runs.
                    await allowFirstExit.Task;
                    throw;
                }
            }

            return JsonResponse(BuildTrailerPayload("tt0133093", expiresAt.ToUnixTimeSeconds()));
        });

        using var cts1 = new CancellationTokenSource();
        var firstTask = service.ResolveByImdbIdAsync("tt0133093", cts1.Token);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cts1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTask);
        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Second caller arrives before the abandoned first fetch finishes tearing down.
        var secondResult = await service.ResolveByImdbIdAsync("tt0133093");
        allowFirstExit.TrySetResult();

        Assert.NotEmpty(secondResult);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task UpstreamHttpErrorJsonErrorGraphQlErrorAndTimeoutDegradeGracefullyWithoutNegativeCaching()
    {
        var step = 0;
        var expiresAt = clock.GetUtcNow().AddHours(6);

        var service = CreateService(
            async (_, ct) =>
            {
                var current = Interlocked.Increment(ref step);
                return current switch
                {
                    1 => new HttpResponseMessage(HttpStatusCode.Forbidden),
                    2 => JsonResponse("not-valid-json"),
                    3 => JsonResponse("""{"errors":[{"message":"Rate limited"}]}"""),
                    4 => throw new HttpRequestException("Network unreachable"),
                    5 => await DelayedResponseAsync(ct),
                    _ => JsonResponse(BuildTrailerPayload("tt0133093", expiresAt.ToUnixTimeSeconds())),
                };
            },
            upstreamTimeout: TimeSpan.FromMilliseconds(50));

        static async Task<HttpResponseMessage> DelayedResponseAsync(CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return JsonResponse("{}");
        }

        // All 5 transient failures degrade gracefully to empty array and are NOT cached.
        Assert.Empty(await service.ResolveByImdbIdAsync("tt0133093")); // HTTP 403
        Assert.Empty(await service.ResolveByImdbIdAsync("tt0133093")); // Invalid JSON
        Assert.Empty(await service.ResolveByImdbIdAsync("tt0133093")); // GraphQL error
        Assert.Empty(await service.ResolveByImdbIdAsync("tt0133093")); // Network error
        Assert.Empty(await service.ResolveByImdbIdAsync("tt0133093")); // Timeout

        // 6th call succeeds immediately because transient errors were not negative-cached.
        var recovered = await service.ResolveByImdbIdAsync("tt0133093");
        Assert.NotEmpty(recovered);
        Assert.Equal(6, step);
    }

    [Fact]
    public async Task OutOfRangeExpiresQueryParameterIsIgnoredWithoutDroppingTrailers()
    {
        var validExpiry = clock.GetUtcNow().AddHours(6).ToUnixTimeSeconds();
        var payload = $$"""
            {"data":{"title":{"id":"tt15239678",
              "latestTrailer":{"id":"vi100","name":{"value":"Official Trailer"},"playbackURLs":[
                {"url":"https://imdb-video.media-imdb.com/vi100/1080p.mp4?Expires=1780315200000&Signature=abc","videoDefinition":"DEF_1080p","videoMimeType":"MP4"}]},
              "primaryVideos":{"edges":[{"node":{"id":"vi200","name":{"value":"Teaser Trailer"},
                "contentType":{"id":"amzn1.imdb.video.contenttype.trailer"},
                "playbackURLs":[{"url":"https://imdb-video.media-imdb.com/vi200/720p.mp4?Expires={{validExpiry}}&Signature=def","videoDefinition":"DEF_720p","videoMimeType":"MP4"}]} } ] } } } }
            """;

        var trailers = await CreateService((_, _) => Task.FromResult(JsonResponse(payload))).ResolveByImdbIdAsync("tt15239678");

        Assert.Equal(2, trailers.Length);
        Assert.Equal("vi100", trailers[0].Id);
        Assert.Null(trailers[0].ExpiresAt);
        Assert.Equal("vi200", trailers[1].Id);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(validExpiry), trailers[1].ExpiresAt);
    }

    [Fact]
    public async Task MixedKnownAndUnknownExpiresAtHonoursFallbackTtl()
    {
        var upstreamCalls = 0;
        var service = CreateService(
            (_, _) =>
            {
                Interlocked.Increment(ref upstreamCalls);
                var farExpiry = clock.GetUtcNow().AddHours(12).ToUnixTimeSeconds();
                var payload = $$"""
                    {"data":{"title":{"id":"tt0133093",
                      "latestTrailer":{"id":"vi100","name":{"value":"Official Trailer"},"playbackURLs":[
                        {"url":"https://imdb-video.media-imdb.com/vi100/1080p.mp4?Expires={{farExpiry}}&Signature=abc","videoDefinition":"DEF_1080p","videoMimeType":"MP4"}]},
                      "primaryVideos":{"edges":[{"node":{"id":"vi200","name":{"value":"Signed Policy Trailer"},
                        "contentType":{"id":"amzn1.imdb.video.contenttype.trailer"},
                        "playbackURLs":[{"url":"https://imdb-video.media-imdb.com/vi200/1080p.mp4?Policy=xyz","videoDefinition":"DEF_1080p","videoMimeType":"MP4"}]} } ] } } } }
                    """;
                return Task.FromResult(JsonResponse(payload));
            },
            positiveCacheMaxTtl: TimeSpan.FromHours(6),
            positiveCacheFallbackTtl: TimeSpan.FromMinutes(30),
            expirySafetyMargin: TimeSpan.FromMinutes(30));

        Assert.Equal(2, (await service.ResolveByImdbIdAsync("tt0133093")).Length);
        Assert.Equal(1, upstreamCalls);

        // At +29m, still cached under positiveCacheFallbackTtl (30m).
        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(2, (await service.ResolveByImdbIdAsync("tt0133093")).Length);
        Assert.Equal(1, upstreamCalls);

        // At +31m, fallback TTL has expired even though vi100's signed URL is hours away.
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(2, (await service.ResolveByImdbIdAsync("tt0133093")).Length);
        Assert.Equal(2, upstreamCalls);
    }

    [Fact]
    public async Task DisposeCancelsInFlightFetchAndCompletesWaiter()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateService(async (_, ct) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
            return JsonResponse("{}");
        });

        var resolveTask = service.ResolveByImdbIdAsync("tt0133093");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        service.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(await resolveTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task ExpiredUpstreamUrlsAreFilteredAndNotNegativeCached()
    {
        var call = 0;
        var expiredUnix = clock.GetUtcNow().AddMinutes(-1).ToUnixTimeSeconds();
        var validUnix = clock.GetUtcNow().AddHours(6).ToUnixTimeSeconds();
        var service = CreateService((_, _) =>
        {
            var urls = Interlocked.Increment(ref call) == 1
                ? $$"""{"url":"https://imdb-video.media-imdb.com/vi100/1080p.mp4?Expires={{expiredUnix}}","videoDefinition":"DEF_1080p","videoMimeType":"MP4"}"""
                : $$"""
                    {"url":"https://imdb-video.media-imdb.com/vi100/1080p.mp4?Expires={{expiredUnix}}","videoDefinition":"DEF_1080p","videoMimeType":"MP4"},
                    {"url":"https://imdb-video.media-imdb.com/vi100/720p.mp4?Expires={{validUnix}}","videoDefinition":"DEF_720p","videoMimeType":"MP4"}
                    """;
            return Task.FromResult(JsonResponse(
                $$"""{"data":{"title":{"id":"tt0133093","latestTrailer":{"id":"vi100","name":{"value":"Official Trailer"},"playbackURLs":[{{urls}}]} } } }"""));
        });

        // Expired-only response returns empty and is NOT negative-cached.
        Assert.Empty(await service.ResolveByImdbIdAsync("tt0133093"));
        Assert.Equal(1, call);

        // Next call immediately refetches, skips expired 1080p, and selects valid 720p.
        var recovered = await service.ResolveByImdbIdAsync("tt0133093");
        Assert.Single(recovered);
        Assert.Equal(720, recovered[0].Height);
        Assert.Contains("720p.mp4", recovered[0].Url);
        Assert.Equal(2, call);
    }

    [Fact]
    public async Task NonHttpsUrlsAreRejectedAndTrailersAreCappedAtSix()
    {
        var validUnix = clock.GetUtcNow().AddHours(6).ToUnixTimeSeconds();
        var edges = new List<string>
        {
            $$"""{"node":{"id":"vi-http-only","name":{"value":"Insecure"},"thumbnail":{"url":"https://m.media-amazon.com/images/t.jpg"},"contentType":{"id":"amzn1.imdb.video.contenttype.trailer"},"playbackURLs":[{"url":"http://imdb-video.media-imdb.com/vi-http/1080p.mp4?Expires={{validUnix}}","videoDefinition":"DEF_1080p","videoMimeType":"MP4"}] } }""",
        };
        for (var i = 1; i <= 8; i++)
        {
            var thumb = i == 1 ? "http://m.media-amazon.com/images/insecure.jpg" : $"https://m.media-amazon.com/images/t-{i}.jpg";
            edges.Add($$"""{"node":{"id":"vi{{i}}","name":{"value":"Trailer {{i}}"},"thumbnail":{"url":"{{thumb}}"},"contentType":{"id":"amzn1.imdb.video.contenttype.trailer"},"playbackURLs":[{"url":"https://imdb-video.media-imdb.com/vi{{i}}/1080p.mp4?Expires={{validUnix}}","videoDefinition":"DEF_1080p","videoMimeType":"MP4"}] } }""");
        }

        var payload = $$"""{"data":{"title":{"id":"tt15239678","latestTrailer":null,"primaryVideos":{"edges":[{{string.Join(",", edges)}}]} } } }""";
        var trailers = await CreateService((_, _) => Task.FromResult(JsonResponse(payload))).ResolveByImdbIdAsync("tt15239678");

        Assert.Equal(6, trailers.Length);
        Assert.DoesNotContain(trailers, t => t.Id == "vi-http-only");
        Assert.Equal("vi1", trailers[0].Id);
        Assert.Null(trailers[0].ThumbnailUrl);
        Assert.Equal("vi6", trailers[5].Id);
        Assert.Equal("https://m.media-amazon.com/images/t-6.jpg", trailers[5].ThumbnailUrl);
    }

    [Fact]
    public async Task HttpClientFactoryConstructorRequestsDefaultNamedClient()
    {
        var validUnix = DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds();
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(f => f.CreateClient(NamedClient.Default))
            .Returns(() => new HttpClient(new StubHttpMessageHandler(
                (_, _) => Task.FromResult(JsonResponse(BuildTrailerPayload("tt15239678", validUnix))))));

        using var service = new TrailerResolverService(NullLogger<TrailerResolverService>.Instance, factory.Object);
        Assert.NotEmpty(await service.ResolveByImdbIdAsync("tt15239678"));
        factory.Verify(f => f.CreateClient(NamedClient.Default), Times.Once);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset nowUtc = startUtc;

        public override DateTimeOffset GetUtcNow() => nowUtc;

        public void Advance(TimeSpan delta) => nowUtc += delta;
    }
}
