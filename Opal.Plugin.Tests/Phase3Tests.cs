using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Opal.Plugin;
using Xunit;

public sealed class Phase3ReconcileAndInventoryTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "opal-phase3-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> disposables = [];

    public Phase3ReconcileAndInventoryTests()
    {
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        foreach (var d in disposables) d.Dispose();
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void CapabilitiesAdvertisePhase3Flags()
    {
        var harness = CreateHarness([]);
        var ok = Assert.IsType<OkObjectResult>(harness.Controller.Capabilities());
        using var doc = ToJson(ok.Value!);
        Assert.Equal(1, doc.RootElement.GetProperty("Version").GetInt32());
        Assert.True(doc.RootElement.GetProperty("Reconcile").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("Inventory").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("VisualHints").GetBoolean());
    }

    [Fact]
    public void ReconcileBucketsCatchMetadataEditsWatchChangesDeletionsAndPolicyChanges()
    {
        var movieA = new Movie
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Name = "Low Tide",
            DateLastSaved = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
        };
        var movieB = new Movie
        {
            Id = Guid.Parse("a0000000-0000-0000-0000-000000000002"),
            Name = "Paper Moons",
            DateLastSaved = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
        };
        var show = new Series
        {
            Id = Guid.Parse("10000000-0000-0000-0000-000000000003"),
            Name = "Kestrel",
            DateLastSaved = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
        };

        var visibleItems = new List<BaseItem> { movieA, movieB, show };
        var harness = CreateHarness(visibleItems);
        var baseline = ReadBuckets(harness.Controller.Reconcile());

        Assert.Equal(ReconcileService.BucketScheme, baseline.Scheme);
        Assert.False(string.IsNullOrEmpty(baseline.Cursor));
        Assert.Equal(["Movie:0", "Movie:a", "Series:1"], baseline.Buckets.Keys.Order().ToArray());

        // 1. Metadata edit on movieA changes only Movie:0.
        movieA.DateLastSaved = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var afterEdit = ReadBuckets(harness.Controller.Reconcile());
        Assert.NotEqual(baseline.Buckets["Movie:0"].Hash, afterEdit.Buckets["Movie:0"].Hash);
        Assert.Equal(baseline.Buckets["Movie:a"].Hash, afterEdit.Buckets["Movie:a"].Hash);
        Assert.Equal(baseline.Buckets["Series:1"].Hash, afterEdit.Buckets["Series:1"].Hash);

        // 2. Watch-state change on movieB changes only Movie:a.
        harness.SetUserData(movieB.Id, new UserItemData
        {
            Key = movieB.Id.ToString("N"),
            Played = true,
            IsFavorite = true,
            PlaybackPositionTicks = 123_000_000,
            LastPlayedDate = new DateTime(2026, 6, 3, 18, 0, 0, DateTimeKind.Utc),
        });
        var afterWatch = ReadBuckets(harness.Controller.Reconcile());
        Assert.Equal(afterEdit.Buckets["Movie:0"].Hash, afterWatch.Buckets["Movie:0"].Hash);
        Assert.NotEqual(afterEdit.Buckets["Movie:a"].Hash, afterWatch.Buckets["Movie:a"].Hash);
        Assert.Equal(afterEdit.Buckets["Series:1"].Hash, afterWatch.Buckets["Series:1"].Hash);

        // 3. Deletion removes movieB's bucket cleanly.
        visibleItems.Remove(movieB);
        var afterDelete = ReadBuckets(harness.Controller.Reconcile());
        Assert.False(afterDelete.Buckets.ContainsKey("Movie:a"));
        Assert.Equal(afterWatch.Buckets["Movie:0"].Hash, afterDelete.Buckets["Movie:0"].Hash);

        // 4. Policy change hiding show removes Series:1 and rotates cursor policy binding.
        visibleItems.Remove(show);
        harness.Policy.EnableAllFolders = false;
        var afterPolicy = ReadBuckets(harness.Controller.Reconcile());
        Assert.False(afterPolicy.Buckets.ContainsKey("Series:1"));
        Assert.NotEqual(baseline.Cursor, afterPolicy.Cursor);

        // Old cursor from before policy change is rejected with 410.
        var expired = Assert.IsType<StatusCodeResult>(harness.Controller.Changes(cursor: baseline.Cursor));
        Assert.Equal(410, expired.StatusCode);
    }

    [Fact]
    public void ReconcileBucketFetchReturnsOnlyRequestedBucketItemsAndRejectsBadInput()
    {
        var movie0 = new Movie { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), Name = "Zero" };
        var movieA = new Movie { Id = Guid.Parse("a0000000-0000-0000-0000-000000000002"), Name = "Alpha" };
        var episodeF = new Episode { Id = Guid.Parse("f0000000-0000-0000-0000-000000000003"), Name = "Finale" };
        var harness = CreateHarness([movie0, movieA, episodeF]);

        var ok = Assert.IsType<OkObjectResult>(harness.Controller.Reconcile(buckets: "Movie:a,Episode:f"));
        using var doc = ToJson(ok.Value!);
        var items = doc.RootElement.GetProperty("Items");
        Assert.Equal(2, items.GetArrayLength());
        var ids = items.EnumerateArray().Select(e => e.GetProperty("Id").GetString()).ToHashSet();
        Assert.Contains(ReconcileService.FormatId(movieA.Id), ids);
        Assert.Contains(ReconcileService.FormatId(episodeF.Id), ids);
        Assert.DoesNotContain(ReconcileService.FormatId(movie0.Id), ids);

        Assert.IsType<BadRequestObjectResult>(harness.Controller.Reconcile(buckets: "InvalidKind:0"));
        Assert.IsType<BadRequestObjectResult>(harness.Controller.Reconcile(buckets: "Movie:zz"));
        var tooMany = string.Join(',', Enumerable.Range(0, 17).Select(i => $"Movie:{i % 16:x}"));
        Assert.IsType<BadRequestObjectResult>(harness.Controller.Reconcile(buckets: tooMany));
    }

    [Fact]
    public void KeysetInventoryPaginatesByKindAndIdCapturesCursorOnPage1AndStripsEpisodeBloat()
    {
        var seriesId = Guid.Parse("20000000-0000-0000-0000-000000000001");
        var seasonId = Guid.Parse("30000000-0000-0000-0000-000000000001");
        var movie2 = new Movie
        {
            Id = Guid.Parse("b0000000-0000-0000-0000-000000000002"),
            Name = "Second Movie",
            DateLastSaved = new DateTime(2026, 5, 10, 0, 0, 0, DateTimeKind.Utc),
        };
        var movie1 = new Movie
        {
            Id = Guid.Parse("10000000-0000-0000-0000-000000000001"),
            Name = "First Movie",
            DateLastSaved = new DateTime(2026, 5, 11, 0, 0, 0, DateTimeKind.Utc),
        };
        var series = new Series { Id = seriesId, Name = "Show" };
        var season = new Season { Id = seasonId, Name = "Season 1", SeriesId = seriesId };
        var episode = new Episode
        {
            Id = Guid.Parse("40000000-0000-0000-0000-000000000001"),
            Name = "Pilot",
            SeriesId = seriesId,
            SeasonId = seasonId,
            DateLastSaved = new DateTime(2026, 5, 12, 0, 0, 0, DateTimeKind.Utc),
        };

        var harness = CreateHarness([episode, movie2, season, series, movie1]);
        var collected = new List<(string Id, string Type, JsonElement Element)>();
        string? page1Cursor = null;
        string? afterKind = null;
        string? afterId = null;
        var pages = 0;

        while (true)
        {
            pages++;
            var ok = Assert.IsType<OkObjectResult>(harness.Controller.Inventory(afterKind, afterId, limit: 2));
            using var doc = ToJson(ok.Value!);
            var root = doc.RootElement;
            if (pages == 1)
            {
                page1Cursor = root.GetProperty("Cursor").GetString();
                Assert.False(string.IsNullOrEmpty(page1Cursor));
                Assert.Equal(3, root.GetProperty("TotalTitles").GetInt32());
                Assert.Equal(1, root.GetProperty("TotalEpisodes").GetInt32());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, root.GetProperty("Cursor").ValueKind);
            }

            foreach (var item in root.GetProperty("Items").EnumerateArray())
            {
                collected.Add((item.GetProperty("Id").GetString()!, item.GetProperty("Type").GetString()!, item.Clone()));
            }

            if (!root.GetProperty("HasMore").GetBoolean())
            {
                break;
            }
            afterKind = root.GetProperty("NextAfterKind").GetString();
            afterId = root.GetProperty("NextAfterId").GetString();
            Assert.NotNull(afterKind);
            Assert.NotNull(afterId);
        }

        Assert.Equal(3, pages);
        Assert.Equal(
            [
                (ReconcileService.FormatId(movie1.Id), "Movie"),
                (ReconcileService.FormatId(movie2.Id), "Movie"),
                (ReconcileService.FormatId(series.Id), "Series"),
                (ReconcileService.FormatId(season.Id), "Season"),
                (ReconcileService.FormatId(episode.Id), "Episode"),
            ],
            collected.Select(c => (c.Id, c.Type)).ToArray());

        // Movies keep Overview/Genres/Studios/ProviderIds; Episodes strip them.
        var movieJson = collected[0].Element;
        Assert.Equal("Rich overview", movieJson.GetProperty("Overview").GetString());
        Assert.True(movieJson.TryGetProperty("Genres", out _));
        Assert.True(movieJson.TryGetProperty("ProviderIds", out _));
        Assert.Equal(movie1.DateLastSaved.Ticks, movieJson.GetProperty("DateLastSavedTicks").GetInt64());

        var epJson = collected[^1].Element;
        Assert.False(epJson.TryGetProperty("Overview", out _));
        Assert.False(epJson.TryGetProperty("Genres", out _));
        Assert.False(epJson.TryGetProperty("Studios", out _));
        Assert.False(epJson.TryGetProperty("ProviderIds", out _));
        Assert.False(epJson.TryGetProperty("BackdropImageTags", out _));
        Assert.Equal(episode.DateLastSaved.Ticks, epJson.GetProperty("DateLastSavedTicks").GetInt64());

        // Cursor captured on page 1 works directly on /Opal/Changes.
        var replay = Assert.IsType<OkObjectResult>(harness.Controller.Changes(cursor: page1Cursor));
        using var replayDoc = ToJson(replay.Value!);
        Assert.False(replayDoc.RootElement.GetProperty("ResetRequired").GetBoolean());

        // Validation errors.
        Assert.IsType<BadRequestObjectResult>(harness.Controller.Inventory(afterKind: "Movie", afterId: null));
        Assert.IsType<BadRequestObjectResult>(harness.Controller.Inventory(afterKind: "Bogus", afterId: "0000"));
    }

    [Fact]
    public void CrossPlatformBucketHashVectorIsDeterministic()
    {
        // Shared vector verified identically in Swift JellyfinKitTests.
        var digest = new ReconcileItemDigest(
            "0123456789abcdef0123456789abcdef",
            639000000000000000L,
            ReconcileService.UserDataFingerprint(
                played: true,
                isFavorite: true,
                playbackPositionTicks: 420_000_000L,
                unplayedItemCount: null,
                lastPlayedDate: new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc)));

        Assert.Equal("1:1:420000000:-1:1780315200", digest.UserDataHash);
        Assert.Equal("Movie:0", ReconcileService.BucketKey(BaseItemKind.Movie, digest.Id));
        var hash = ReconcileService.ComputeBucketHash([digest]);
        Assert.Equal(32, hash.Length);
        // Verified exact SHA-256("0123456789abcdef0123456789abcdef|639000000000000000|1:1:420000000:-1:1780315200\n")[0..16]
        Assert.Equal("34a313e461655cfe7bd626273cdafa81", hash);
    }

    private sealed class TestHarness
    {
        public required OpalController Controller { get; init; }
        public required UserPolicy Policy { get; init; }
        public required Action<Guid, UserItemData> SetUserData { get; init; }
    }

    private TestHarness CreateHarness(List<BaseItem> visibleItems)
    {
        var user = new User("viewer", "auth", "reset");
        var policy = new UserPolicy { EnableAllFolders = true };
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        users.Setup(u => u.GetUserDto(user, It.IsAny<string?>())).Returns(() => new UserDto { Id = user.Id, Policy = policy });

        var userDataMap = new Dictionary<Guid, UserItemData>();
        var userData = new Mock<IUserDataManager>();
        userData.Setup(u => u.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns((User _, BaseItem item) => userDataMap.TryGetValue(item.Id, out var d) ? d : new UserItemData { Key = item.Id.ToString("N") });
        userData.Setup(u => u.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns((IReadOnlyList<BaseItem> batch, User _) =>
                batch.ToDictionary(i => i.Id, i => userDataMap.TryGetValue(i.Id, out var d) ? d : new UserItemData { Key = i.Id.ToString("N") }));
        userData.Setup(u => u.GetUserDataDto(It.IsAny<BaseItem>(), user))
            .Returns((BaseItem item, User _) =>
            {
                userDataMap.TryGetValue(item.Id, out var d);
                return new UserItemDataDto
                {
                    Key = item.Id.ToString("N"),
                    Played = d?.Played ?? false,
                    IsFavorite = d?.IsFavorite ?? false,
                    PlaybackPositionTicks = d?.PlaybackPositionTicks ?? 0,
                    UnplayedItemCount = item is Series or Season ? 3 : null,
                    LastPlayedDate = d?.LastPlayedDate,
                };
            });

        var library = new Mock<ILibraryManager>();

        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDtos(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<DtoOptions>(), user, It.IsAny<BaseItem?>()))
            .Returns((IInvocation inv) =>
            {
                var items = (IReadOnlyList<BaseItem>)inv.Arguments[0];
                return items.Select(i =>
                {
                    userDataMap.TryGetValue(i.Id, out var d);
                    return new BaseItemDto
                    {
                        Id = i.Id,
                        Name = i.Name,
                        Type = ReconcileService.ItemKindOf(i) ?? BaseItemKind.Movie,
                        Overview = "Rich overview",
                        Genres = ["Drama"],
                        Studios = [new NameGuidPair { Name = "A24", Id = Guid.NewGuid() }],
                        ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt1234567" },
                        BackdropImageTags = ["bd-1", "bd-2"],
                        ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "p-1", [ImageType.Logo] = "l-1" },
                        SeriesId = i is Episode ep ? ep.SeriesId : (i is Season s ? s.SeriesId : null),
                        SeasonId = i is Episode ep2 ? ep2.SeasonId : null,
                        UserData = new UserItemDataDto
                        {
                            Key = i.Id.ToString("N"),
                            Played = d?.Played ?? false,
                            IsFavorite = d?.IsFavorite ?? false,
                            PlaybackPositionTicks = d?.PlaybackPositionTicks ?? 0,
                            LastPlayedDate = d?.LastPlayedDate,
                        },
                    };
                }).ToArray();
            });

        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(tempDir);
        paths.SetupGet(p => p.CachePath).Returns(tempDir);

        var journal = new ChangeJournal(paths.Object, library.Object, userData.Object);
        journal.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        var push = new PushNotificationService(paths.Object, library.Object, users.Object, userData.Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        disposables.Add(journal);
        disposables.Add(push);

        var controller = new OpalController(
            users.Object,
            library.Object,
            dto.Object,
            new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object,
            userData.Object,
            new Mock<ISimilarItemsManager>().Object,
            new Mock<IPlaylistManager>().Object,
            journal,
            push)
        {
            QueryItemsOverride = query =>
            {
                Assert.Same(user, query.User);
                Assert.True(query.Recursive);
                IEnumerable<BaseItem> items = visibleItems;
                if (query.IncludeItemTypes is { Length: > 0 } kinds)
                {
                    var set = kinds.ToHashSet();
                    items = items.Where(i => ReconcileService.ItemKindOf(i) is { } k && set.Contains(k));
                }
                if (query.ItemIds is { Length: > 0 } ids)
                {
                    var set = ids.ToHashSet();
                    items = items.Where(i => set.Contains(i.Id));
                }
                return items.ToArray();
            },
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())], "test")),
                },
            },
        };

        return new TestHarness
        {
            Controller = controller,
            Policy = policy,
            SetUserData = (id, data) => userDataMap[id] = data,
        };
    }

    private static (string Cursor, string Scheme, Dictionary<string, (int Count, string Hash)> Buckets) ReadBuckets(IActionResult actionResult)
    {
        var ok = Assert.IsType<OkObjectResult>(actionResult);
        using var doc = ToJson(ok.Value!);
        var root = doc.RootElement;
        var buckets = new Dictionary<string, (int, string)>(StringComparer.Ordinal);
        foreach (var b in root.GetProperty("Buckets").EnumerateArray())
        {
            buckets[b.GetProperty("Key").GetString()!] = (b.GetProperty("Count").GetInt32(), b.GetProperty("Hash").GetString()!);
        }
        return (root.GetProperty("Cursor").GetString()!, root.GetProperty("BucketScheme").GetString()!, buckets);
    }

    private static JsonDocument ToJson(object value) =>
        JsonDocument.Parse(JsonSerializer.Serialize(value));
}

public sealed class Phase3VisualAndPlaybackHintsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "opal-hints-" + Guid.NewGuid().ToString("N"));

    public Phase3VisualAndPlaybackHintsTests()
    {
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void LogoTrimComputesExactNormalizedAlphaBoundingBox()
    {
        // 10x8 image with opaque content in x=[2..6], y=[1..4] (alpha=255), plus faint noise alpha=10 ignored.
        var rgba = new byte[10 * 8 * 4];
        rgba[(0 * 10 + 0) * 4 + 3] = 10; // below threshold 12
        for (var y = 1; y <= 4; y++)
        {
            for (var x = 2; x <= 6; x++)
            {
                var idx = (y * 10 + x) * 4;
                rgba[idx] = 255;
                rgba[idx + 1] = 255;
                rgba[idx + 2] = 255;
                rgba[idx + 3] = 255;
            }
        }

        var trim = VisualHintsService.ComputeLogoTrim(10, 8, rgba);
        Assert.NotNull(trim);
        Assert.Equal(0.2, trim.X);
        Assert.Equal(0.125, trim.Y);
        Assert.Equal(0.5, trim.W);
        Assert.Equal(0.5, trim.H);

        // Fully transparent returns null.
        Assert.Null(VisualHintsService.ComputeLogoTrim(10, 8, new byte[10 * 8 * 4]));
    }

    [Fact]
    public void HeroEdgeColourSamplesBottomBandAndPrefersChromaticOverDarkShadow()
    {
        // 64x36 (16:9) image: top 80% pure red, bottom 20% mostly dark black with 25% vibrant teal.
        var w = 64;
        var h = 36;
        var rgba = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var idx = (y * w + x) * 4;
                if (y < 28)
                {
                    rgba[idx] = 220; rgba[idx + 1] = 20; rgba[idx + 2] = 20; rgba[idx + 3] = 255;
                }
                else if (x < 16)
                {
                    rgba[idx] = 20; rgba[idx + 1] = 180; rgba[idx + 2] = 200; rgba[idx + 3] = 255;
                }
                else
                {
                    rgba[idx] = 8; rgba[idx + 1] = 8; rgba[idx + 2] = 8; rgba[idx + 3] = 255;
                }
            }
        }

        var colour = VisualHintsService.ComputeHeroEdgeColour(w, h, rgba);
        Assert.NotNull(colour);
        // Should pick the teal from the bottom band, not the red top band or black shadow.
        Assert.True(colour.B > 0.7 && colour.G > 0.6 && colour.R < 0.2);
    }

    [Fact]
    public async Task VisualHintsLazyCachePersistsByItemImageTagAndRespectsComputeBudget()
    {
        var logoPath = Path.Combine(tempDir, "logo.png");
        var backdropPath = Path.Combine(tempDir, "backdrop.png");
        File.WriteAllBytes(logoPath, EncodeRgbaPng(10, 10, (x, y) =>
            x is >= 2 and <= 7 && y is >= 3 and <= 6 ? ((byte)255, (byte)255, (byte)255, (byte)255) : ((byte)0, (byte)0, (byte)0, (byte)0)));
        File.WriteAllBytes(backdropPath, EncodeRgbaPng(32, 18, (_, _) => ((byte)40, (byte)120, (byte)210, (byte)255)));

        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Saltmarsh",
            ImageInfos =
            [
                new ItemImageInfo { Type = ImageType.Logo, Path = logoPath },
                new ItemImageInfo { Type = ImageType.Backdrop, Path = backdropPath },
            ],
        };

        var processorCalls = 0;
        var processor = new Mock<IImageProcessor>();
        processor.Setup(p => p.GetImageCacheTag(movie, It.Is<ItemImageInfo>(i => i.Type == ImageType.Logo))).Returns("logo-v1");
        processor.Setup(p => p.GetImageCacheTag(movie, It.Is<ItemImageInfo>(i => i.Type == ImageType.Backdrop))).Returns("bd-v1");
        processor.Setup(p => p.ProcessImage(It.IsAny<ImageProcessingOptions>()))
            .Callback(() => processorCalls++)
            .ReturnsAsync((ImageProcessingOptions opts) => (opts.Image.Path, "image/png", DateTime.UtcNow));

        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.CachePath).Returns(tempDir);

        var service = new VisualHintsService(paths.Object, processor.Object);
        var first = await service.GetHintsAsync([movie], maxComputeBudget: 4);
        var id = ReconcileService.FormatId(movie.Id);
        Assert.True(first.TryGetValue(id, out var hint));
        Assert.Equal("logo-v1", hint.LogoTag);
        Assert.NotNull(hint.LogoTrim);
        Assert.Equal(0.2, hint.LogoTrim.X);
        Assert.Equal(0.3, hint.LogoTrim.Y);
        Assert.Equal(0.6, hint.LogoTrim.W);
        Assert.Equal(0.4, hint.LogoTrim.H);
        Assert.Equal("bd-v1", hint.BackdropTag);
        Assert.NotNull(hint.HeroEdgeColour);
        Assert.True(hint.HeroEdgeColour.B > 0.75);
        Assert.Equal(2, processorCalls);

        // Second call hits in-memory cache with 0 processor calls.
        var second = await service.GetHintsAsync([movie], maxComputeBudget: 4);
        Assert.Equal(2, processorCalls);
        Assert.Equal(hint.LogoTrim, second[id].LogoTrim);

        // Fresh service instance reloads from disk cache with 0 processor calls.
        var reloaded = new VisualHintsService(paths.Object, processor.Object);
        var third = await reloaded.GetHintsAsync([movie], maxComputeBudget: 0);
        Assert.Equal(2, processorCalls);
        Assert.Equal(hint.HeroEdgeColour, third[id].HeroEdgeColour);
    }

    [Fact]
    public async Task HomeIncludesInlineVisualHintsForMoviesAndEpisodeParentSeries()
    {
        var backdropPath = Path.Combine(tempDir, "home-bd.png");
        File.WriteAllBytes(backdropPath, EncodeRgbaPng(32, 18, (_, _) => ((byte)200, (byte)90, (byte)30, (byte)255)));

        var user = new User("viewer", "auth", "reset");
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Kestrel",
            ImageInfos = [new ItemImageInfo { Type = ImageType.Backdrop, Path = backdropPath }],
        };
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Pilot", SeriesId = series.Id };

        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>())).Returns(new QueryResult<BaseItem>([episode]));
        library.Setup(l => l.GetItemById(series.Id)).Returns(series);
        var tv = new Mock<ITVSeriesManager>();
        tv.Setup(s => s.GetNextUp(It.IsAny<NextUpQuery>(), It.IsAny<DtoOptions>())).Returns(new QueryResult<BaseItem>());
        var views = new Mock<IUserViewManager>();
        views.Setup(v => v.GetUserViews(It.IsAny<UserViewQuery>())).Returns([]);
        views.Setup(v => v.GetLatestItems(It.IsAny<LatestItemsQuery>(), It.IsAny<DtoOptions>())).Returns([]);
        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDtos(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<DtoOptions>(), user, It.IsAny<BaseItem?>()))
            .Returns([]);
        var userData = new Mock<IUserDataManager>();
        var processor = new Mock<IImageProcessor>();
        processor.Setup(p => p.GetImageCacheTag(series, It.IsAny<ItemImageInfo>())).Returns("bd-home");
        processor.Setup(p => p.ProcessImage(It.IsAny<ImageProcessingOptions>()))
            .ReturnsAsync((ImageProcessingOptions opts) => (opts.Image.Path, "image/png", DateTime.UtcNow));

        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(tempDir);
        paths.SetupGet(p => p.CachePath).Returns(tempDir);
        using var journal = new ChangeJournal(paths.Object, library.Object, userData.Object);
        using var push = new PushNotificationService(paths.Object, library.Object, users.Object, userData.Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        var hintsService = new VisualHintsService(paths.Object, processor.Object);
        var controller = new OpalController(users.Object, library.Object, dto.Object, tv.Object, views.Object,
            userData.Object, new Mock<ISimilarItemsManager>().Object, new Mock<IPlaylistManager>().Object,
            journal, push, hintsService, playbackHints: null, entityAccess: new FakeCompanionEntityAccess())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())], "test")),
                },
            },
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.Home(limit: 12));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value!));
        var hints = doc.RootElement.GetProperty("VisualHints");
        var seriesHint = hints.GetProperty(ReconcileService.FormatId(series.Id));
        Assert.Equal("bd-home", seriesHint.GetProperty("BackdropTag").GetString());
        Assert.True(seriesHint.GetProperty("HeroEdgeColour").GetProperty("R").GetDouble() > 0.7);
    }

    [Fact]
    public async Task PlaybackHintsReturnSegmentsAndTrickplayAndDegradeGracefullyWhenProvidersFail()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Low Tide" };
        var segments = new Mock<IMediaSegmentManager>();
        segments.Setup(s => s.IsTypeSupported(movie)).Returns(true);
        segments.Setup(s => s.GetSegmentsAsync(movie, It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), true))
            .ReturnsAsync(
            [
                new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = movie.Id, Type = MediaSegmentType.Intro, StartTicks = 50_000_000, EndTicks = 300_000_000 },
            ]);

        var trickplay = new Mock<ITrickplayManager>();
        trickplay.Setup(t => t.GetTrickplayManifest(movie))
            .ReturnsAsync(new Dictionary<string, Dictionary<int, TrickplayInfo>>
            {
                ["src-1"] = new Dictionary<int, TrickplayInfo>
                {
                    [320] = new TrickplayInfo
                    {
                        ItemId = movie.Id,
                        Width = 320,
                        Height = 180,
                        TileWidth = 10,
                        TileHeight = 10,
                        ThumbnailCount = 50,
                        Interval = 10000,
                        Bandwidth = 1000,
                    },
                },
            });

        var service = new PlaybackHintsService(segments.Object, trickplay.Object);
        var hints = await service.GetHintsAsync(movie);
        Assert.NotNull(hints);
        Assert.Single(hints.MediaSegments!);
        Assert.Equal(MediaSegmentType.Intro, hints.MediaSegments![0].Type);
        Assert.True(hints.Trickplay!.ContainsKey("src-1"));
        Assert.Equal(320, hints.Trickplay["src-1"][320].Width);

        // Failing segment manager still allows trickplay; both failing returns null gracefully.
        var failingSegments = new Mock<IMediaSegmentManager>();
        failingSegments.Setup(s => s.IsTypeSupported(movie)).Throws(new InvalidOperationException("boom"));
        var partial = await new PlaybackHintsService(failingSegments.Object, trickplay.Object).GetHintsAsync(movie);
        Assert.NotNull(partial);
        Assert.Null(partial.MediaSegments);
        Assert.NotNull(partial.Trickplay);

        var failingTrickplay = new Mock<ITrickplayManager>();
        failingTrickplay.Setup(t => t.GetTrickplayManifest(movie)).ThrowsAsync(new InvalidOperationException("boom"));
        var absent = await new PlaybackHintsService(failingSegments.Object, failingTrickplay.Object).GetHintsAsync(movie);
        Assert.Null(absent);
    }

    private static byte[] EncodeRgbaPng(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR"u8, ihdr);

        using var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0); // None filter
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                raw.WriteByte(r);
                raw.WriteByte(g);
                raw.WriteByte(b);
                raw.WriteByte(a);
            }
        }
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw.ToArray());
        }
        WriteChunk(ms, "IDAT"u8, compressed.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, payload.Length);
        output.Write(len);
        output.Write(type);
        output.Write(payload);
        // CRC placeholder (decoder does not validate CRC, still write 4 bytes).
        output.Write([0, 0, 0, 0]);
    }
}
