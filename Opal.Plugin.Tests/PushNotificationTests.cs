using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Opal.Plugin;
using Xunit;

public sealed class PushNotificationTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "opal-push-tests-" + Guid.NewGuid());
    private readonly Mock<IApplicationPaths> paths = new();
    private readonly Mock<ILibraryManager> library = new();
    private readonly Mock<IUserManager> users = new();
    private readonly Mock<IUserDataManager> userData = new();
    private readonly Mock<IServerApplicationHost> host = new();
    private readonly Mock<Folder> userRootFolder = new();
    private readonly RecordingHandler handler = new();
    private readonly HttpClient httpClient;

    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid allowedLibraryId = Guid.NewGuid();
    private readonly Guid blockedLibraryId = Guid.NewGuid();
    private readonly Folder allowedLibrary;
    private readonly Folder blockedLibrary;
    private readonly User testUser;
    private readonly UserPolicy userPolicy = new();
    private readonly Dictionary<Guid, BaseItem> catalog = new();
    private readonly Dictionary<Guid, Folder> itemLibraryMap = new();
    private readonly HashSet<Guid> userVisibleIds = [];
    private readonly Dictionary<Guid, UserItemData> userDataMap = new();
    private readonly HashSet<Guid> watchedSeriesIds = [];

    public PushNotificationTests()
    {
        Directory.CreateDirectory(directory);
        paths.SetupGet(p => p.DataPath).Returns(directory);
        host.SetupGet(h => h.FriendlyName).Returns("Home Cinema");

        allowedLibrary = new CollectionFolder { Id = allowedLibraryId, Name = "Allowed Movies & TV" };
        blockedLibrary = new CollectionFolder { Id = blockedLibraryId, Name = "Restricted Library" };

        testUser = new User("alice", "default", "default") { Id = userId };
        users.Setup(u => u.GetUserById(userId)).Returns(testUser);
        users.Setup(u => u.GetUserDto(testUser)).Returns(() => new UserDto { Id = userId, Name = "alice", Policy = userPolicy });

        library.Setup(l => l.GetUserRootFolder()).Returns(userRootFolder.Object);
        userRootFolder
            .Setup(r => r.GetChildren(
                It.IsAny<User>(),
                It.IsAny<bool>(),
                It.IsAny<InternalItemsQuery?>()))
            .Returns((User u, bool _, InternalItemsQuery? _) =>
                u.Id == userId ? [allowedLibrary] : []);

        library.Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => catalog.TryGetValue(id, out var item) ? item : null);

        library.Setup(l => l.GetCollectionFolders(It.IsAny<BaseItem>()))
            .Returns((BaseItem item) =>
                itemLibraryMap.TryGetValue(item.Id, out var folder) ? [folder] : []);

        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) =>
            {
                if (query.ItemIds is { Length: > 0 })
                {
                    // Intentionally return even items from blocked libraries so tests verify
                    // GetVisibleItems enforces library containment instead of trusting ItemIds alone.
                    var matched = query.ItemIds
                        .Select(id => catalog.TryGetValue(id, out var item) ? item : null)
                        .Where(item => item is not null)
                        .Cast<BaseItem>()
                        .ToList();
                    return new QueryResult<BaseItem>(matched);
                }

                if (query.AncestorIds is { Length: > 0 } && watchedSeriesIds.Contains(query.AncestorIds[0]))
                {
                    return new QueryResult<BaseItem>([new Episode { Id = Guid.NewGuid(), SeriesId = query.AncestorIds[0] }]);
                }
                return new QueryResult<BaseItem>([]);
            });

        userData.Setup(d => d.GetUserData(testUser, It.IsAny<BaseItem>()))
            .Returns((User _, BaseItem item) => userDataMap.TryGetValue(item.Id, out var ud) ? ud : null!);

        httpClient = new HttpClient(handler);
    }

    private PushNotificationService CreateService(
        TimeSpan? debounce = null,
        TimeSpan? maxFlushDelay = null,
        IApplicationPaths? customPaths = null,
        TimeSpan? metadataWaitTimeout = null,
        TimeSpan? retryBaseDelay = null) =>
        new(
            customPaths ?? paths.Object,
            library.Object,
            users.Object,
            userData.Object,
            host.Object,
            NullLogger<PushNotificationService>.Instance,
            "https://push.test",
            debounce ?? TimeSpan.FromMilliseconds(15),
            maxFlushDelay,
            httpClient,
            ownsHttpClient: false,
            standaloneVisibilityCheck: (item, u) => u.Id == userId && userVisibleIds.Contains(item.Id),
            metadataWaitTimeout: metadataWaitTimeout,
            retryBaseDelay: retryBaseDelay);

    private void AddCatalogItem(BaseItem item, Folder folder, bool standaloneVisible = true)
    {
        catalog[item.Id] = item;
        itemLibraryMap[item.Id] = folder;
        if (standaloneVisible)
        {
            userVisibleIds.Add(item.Id);
        }
    }

    [Fact]
    public async Task ValidatesRegistrationInputsAndPersistsAcrossRestarts()
    {
        using var service = CreateService();

        Assert.False(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "bad",
            WebhookSecret = "secretsecretsecret1234",
        }, out _));

        Assert.False(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "channel_1234",
            WebhookSecret = "short",
        }, out _));

        Assert.False(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "channel_1234",
            WebhookSecret = "secretsecretsecret1234",
            EpisodesScope = "invalid",
        }, out _));

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "channel_1234",
            WebhookSecret = "secretsecretsecret1234",
            NewEpisodes = true,
            NewMovies = true,
            NewShows = false,
            EpisodesScope = "ALL",
        }, out var err), err);

        // Reloading from disk keeps the subscription.
        using var reloaded = CreateService();
        var (sent, failed) = await reloaded.SendTestAsync(userId);
        Assert.Equal(1, sent);
        Assert.Equal(0, failed);
        Assert.Single(handler.Requests);
        Assert.Equal("https://push.test/v1/hook/companion/channel_1234/secretsecretsecret1234", handler.Requests[0].Url);

        Assert.True(reloaded.Unregister(userId, "iphone-1"));
        Assert.False(reloaded.Unregister(userId, "iphone-1"));
    }

    [Fact]
    public async Task EnforcesLibraryScopingStandaloneVisibilityAndParentalSchedule()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "scoped_channel_1",
            WebhookSecret = "secret_scoped_channel_1",
            NewEpisodes = true,
            NewMovies = true,
            NewShows = true,
            EpisodesScope = "all",
        }, out _));

        var allowedMovie = new Movie { Id = Guid.NewGuid(), Name = "Allowed Film", ProductionYear = 2025 };
        var blockedLibMovie = new Movie { Id = Guid.NewGuid(), Name = "Other Library Film", ProductionYear = 2025 };
        var ratingBlockedMovie = new Movie { Id = Guid.NewGuid(), Name = "Parental Blocked Film", ProductionYear = 2025 };
        var blockedSeriesId = Guid.NewGuid();
        var blockedSeries = new Series { Id = blockedSeriesId, Name = "Secret Show" };
        var blockedSeriesEp = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = blockedSeriesId,
            SeriesName = "Secret Show",
            Name = "Hidden",
            ParentIndexNumber = 1,
            IndexNumber = 1,
        };

        AddCatalogItem(allowedMovie, allowedLibrary, standaloneVisible: true);
        // Marked standaloneVisible=true to prove library folder check alone blocks another library's items.
        AddCatalogItem(blockedLibMovie, blockedLibrary, standaloneVisible: true);
        // In allowed library, but fails standalone visibility (e.g. parental rating / tag block).
        AddCatalogItem(ratingBlockedMovie, allowedLibrary, standaloneVisible: false);
        AddCatalogItem(blockedSeries, blockedLibrary, standaloneVisible: true);
        AddCatalogItem(blockedSeriesEp, blockedLibrary, standaloneVisible: true);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = allowedMovie });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = blockedLibMovie });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ratingBlockedMovie });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = blockedSeriesEp });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        await Task.Delay(40);

        Assert.Single(handler.Requests);
        Assert.Equal("Allowed Film", handler.Requests[0].Body.RootElement.GetProperty("title").GetString());

        // Restricting access outside allowed schedule suppresses all deliveries.
        handler.Requests.Clear();
        var nowHour = DateTime.UtcNow.Hour;
        var blockedDay = DateTime.UtcNow.DayOfWeek switch
        {
            DayOfWeek.Sunday => DynamicDayOfWeek.Sunday,
            DayOfWeek.Monday => DynamicDayOfWeek.Monday,
            DayOfWeek.Tuesday => DynamicDayOfWeek.Tuesday,
            DayOfWeek.Wednesday => DynamicDayOfWeek.Wednesday,
            DayOfWeek.Thursday => DynamicDayOfWeek.Thursday,
            DayOfWeek.Friday => DynamicDayOfWeek.Friday,
            _ => DynamicDayOfWeek.Saturday,
        };
        // Grant a single 0.5-hour window guaranteed not to cover the current UTC hour.
        var differentHour = (nowHour + 12) % 24;
        testUser.AccessSchedules.Add(new AccessSchedule(blockedDay, differentHour, differentHour + 0.5, userId));

        var scheduleMovie = new Movie { Id = Guid.NewGuid(), Name = "Curfew Film", ProductionYear = 2025 };
        AddCatalogItem(scheduleMovie, allowedLibrary, standaloneVisible: true);
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = scheduleMovie });
        await Task.Delay(60);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task BatchesSeasonDropEpisodesAndFiltersByPermissionsAndWatchingState()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        // Two devices for the same user sharing one channel -> deduplicated to 1 outbound POST.
        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "shared_channel_1",
            WebhookSecret = "secret_shared_channel_1",
            NewEpisodes = true,
            NewMovies = true,
            NewShows = false,
            EpisodesScope = "watching",
        }, out _));
        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "ipad-1",
            ChannelId = "shared_channel_1",
            WebhookSecret = "secret_shared_channel_1",
            NewEpisodes = true,
            NewMovies = true,
            NewShows = false,
            EpisodesScope = "watching",
        }, out _));

        var watchedSeriesId = Guid.NewGuid();
        var unwatchedSeriesId = Guid.NewGuid();
        watchedSeriesIds.Add(watchedSeriesId);

        var watchedSeries = new Series { Id = watchedSeriesId, Name = "Slow Horses" };
        var ep1 = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = watchedSeriesId,
            SeriesName = "Slow Horses",
            Name = "Identity Theft",
            ParentIndexNumber = 4,
            IndexNumber = 1,
        };
        var ep2 = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = watchedSeriesId,
            SeriesName = "Slow Horses",
            Name = "A Stranger Comes to Town",
            ParentIndexNumber = 4,
            IndexNumber = 2,
        };
        var unwatchedEp = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = unwatchedSeriesId,
            SeriesName = "Andor",
            Name = "Kassa",
            ParentIndexNumber = 1,
            IndexNumber = 1,
        };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Dune: Part Two", ProductionYear = 2024 };
        var hiddenMovie = new Movie { Id = Guid.NewGuid(), Name = "Restricted Film", ProductionYear = 2025 };

        AddCatalogItem(watchedSeries, allowedLibrary, standaloneVisible: true);
        AddCatalogItem(ep1, allowedLibrary, standaloneVisible: true);
        AddCatalogItem(ep2, allowedLibrary, standaloneVisible: true);
        AddCatalogItem(unwatchedEp, allowedLibrary, standaloneVisible: true);
        AddCatalogItem(movie, allowedLibrary, standaloneVisible: true);
        AddCatalogItem(hiddenMovie, allowedLibrary, standaloneVisible: false);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep2 });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep1 });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = unwatchedEp });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = hiddenMovie });

        await WaitForAsync(() => handler.Requests.Count >= 2);
        await Task.Delay(30);

        Assert.Equal(2, handler.Requests.Count);
        var episodePost = handler.Requests.Single(r => r.Body.RootElement.GetProperty("kind").GetString() == "episodes");
        Assert.Equal("Slow Horses", episodePost.Body.RootElement.GetProperty("title").GetString());
        Assert.True(episodePost.Body.RootElement.GetProperty("watchedSeries").GetBoolean());
        var eps = episodePost.Body.RootElement.GetProperty("episodes");
        Assert.Equal(2, eps.GetArrayLength());
        Assert.Equal(1, eps[0].GetProperty("episodeNumber").GetInt32());
        Assert.Equal(2, eps[1].GetProperty("episodeNumber").GetInt32());

        var moviePost = handler.Requests.Single(r => r.Body.RootElement.GetProperty("kind").GetString() == "movie");
        Assert.Equal("Dune: Part Two", moviePost.Body.RootElement.GetProperty("title").GetString());
        Assert.Equal(2024, moviePost.Body.RootElement.GetProperty("year").GetInt32());
    }

    [Fact]
    public async Task NotifiesNewShowAndFavouritedOrCompletedSeries()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "fav_channel_1",
            WebhookSecret = "secret_fav_channel_1",
            NewEpisodes = true,
            NewMovies = false,
            NewShows = true,
            EpisodesScope = "watching",
        }, out _));

        var favSeriesId = Guid.NewGuid();
        var favSeries = new Series { Id = favSeriesId, Name = "The Pitt", ProductionYear = 2025 };
        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = favSeriesId,
            SeriesName = "The Pitt",
            Name = "7:00 A.M.",
            ParentIndexNumber = 1,
            IndexNumber = 1,
        };
        AddCatalogItem(favSeries, allowedLibrary);
        AddCatalogItem(ep, allowedLibrary);
        userDataMap[favSeriesId] = new UserItemData { Key = favSeriesId.ToString("N"), IsFavorite = true };

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = favSeries });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });

        await WaitForAsync(() => handler.Requests.Count >= 2);
        Assert.Contains(handler.Requests, r => r.Body.RootElement.GetProperty("kind").GetString() == "series");
        Assert.Contains(handler.Requests, r => r.Body.RootElement.GetProperty("kind").GetString() == "episodes");
    }

    [Fact]
    public async Task TestPushReportsRelayApnsCountsEvenOnHttp200()
    {
        handler.ResponseJson = """{"ok":true,"sent":0,"failed":1,"pruned":1}""";
        using var service = CreateService();
        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "test_channel_1",
            WebhookSecret = "secret_test_channel_1",
        }, out _));

        var (sent, failed) = await service.SendTestAsync(userId);
        Assert.Equal(0, sent);
        Assert.Equal(1, failed);
    }

    [Fact]
    public async Task FlushesWithinMaxDelayDuringContinuousScanAndStopsCleanly()
    {
        using var service = CreateService(
            debounce: TimeSpan.FromMilliseconds(40),
            maxFlushDelay: TimeSpan.FromMilliseconds(90));
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "scan_channel_1",
            WebhookSecret = "secret_scan_channel_1",
            NewMovies = true,
        }, out _));

        // Emit events faster than the debounce window so without maxFlushDelay it would starve.
        for (var i = 0; i < 6; i++)
        {
            var movie = new Movie { Id = Guid.NewGuid(), Name = $"Scan Movie {i}" };
            AddCatalogItem(movie, allowedLibrary);
            library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie });
            await Task.Delay(25);
        }

        await WaitForAsync(() => handler.Requests.Count >= 1);
        Assert.True(handler.Requests.Count >= 1);

        // Stopping during an active flush must complete cleanly without throwing.
        handler.DelayPerRequest = TimeSpan.FromMilliseconds(80);
        var lateMovie = new Movie { Id = Guid.NewGuid(), Name = "Shutdown Movie" };
        AddCatalogItem(lateMovie, allowedLibrary);
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = lateMovie });
        await Task.Delay(45);
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void PersistenceFailureDoesNotMutateInMemorySubscriptions()
    {
        var blockedPathDir = Path.Combine(directory, "blocked");
        Directory.CreateDirectory(blockedPathDir);
        // Make the target file path an existing directory so File.Move cannot overwrite it.
        Directory.CreateDirectory(Path.Combine(blockedPathDir, "opal-push-subscriptions.json"));

        var brokenPaths = new Mock<IApplicationPaths>();
        brokenPaths.SetupGet(p => p.DataPath).Returns(blockedPathDir);

        using var service = CreateService(customPaths: brokenPaths.Object);
        var status = service.Register(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "channel_fail_1",
            WebhookSecret = "secret_channel_fail_1",
        }, out var error);

        Assert.Equal(PushMutationStatus.StorageError, status);
        Assert.False(string.IsNullOrEmpty(error));
        Assert.False(service.Unregister(userId, "iphone-1"));

        var journalPaths = new Mock<IApplicationPaths>();
        journalPaths.SetupGet(p => p.DataPath).Returns(directory);
        using var journal = new ChangeJournal(journalPaths.Object, library.Object, userData.Object);
        var controller = new OpalController(
            users.Object,
            library.Object,
            new Mock<IDtoService>().Object,
            new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object,
            userData.Object,
            new Mock<ISimilarItemsManager>().Object,
            new Mock<IPlaylistManager>().Object,
            journal,
            service);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", userId.ToString())], "test")),
            },
        };

        var badReq = Assert.IsType<BadRequestObjectResult>(controller.RegisterPush(new PushRegistrationRequest { DeviceId = "" }));
        Assert.Equal(400, badReq.StatusCode);

        var errResult = Assert.IsType<ObjectResult>(controller.RegisterPush(new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "channel_fail_1",
            WebhookSecret = "secret_channel_fail_1",
        }));
        Assert.Equal(500, errResult.StatusCode);
    }

    [Fact]
    public async Task PrunesStaleChannelOn410Gone()
    {
        handler.StatusToReturn = HttpStatusCode.Gone;
        using var service = CreateService();
        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "stale_channel_1",
            WebhookSecret = "secret_stale_channel_1",
        }, out _));

        var (sent, failed) = await service.SendTestAsync(userId);
        Assert.Equal(0, sent);
        Assert.Equal(1, failed);

        handler.Requests.Clear();
        var (sent2, failed2) = await service.SendTestAsync(userId);
        Assert.Equal(0, sent2);
        Assert.Equal(0, failed2);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task StopsRemainingBatchSendsWhenUnregisteredMidFlush()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "mid_unreg_ch",
            WebhookSecret = "secret_mid_unreg_ch",
            NewMovies = true,
        }, out _));

        var m1 = new Movie { Id = Guid.NewGuid(), Name = "First Film" };
        var m2 = new Movie { Id = Guid.NewGuid(), Name = "Second Film" };
        AddCatalogItem(m1, allowedLibrary);
        AddCatalogItem(m2, allowedLibrary);

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.OnBeforeRequest = async attempt =>
        {
            if (attempt == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            }
        };

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = m1 });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = m2 });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.Unregister(userId, "iphone-1"));
        releaseFirst.TrySetResult();

        await Task.Delay(80);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task StopsRemainingBatchSendsWhenScheduleClosesMidFlush()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "mid_sched_ch",
            WebhookSecret = "secret_mid_sched_ch",
            NewMovies = true,
        }, out _));

        var m1 = new Movie { Id = Guid.NewGuid(), Name = "Allowed Before Curfew" };
        var m2 = new Movie { Id = Guid.NewGuid(), Name = "Blocked After Curfew" };
        AddCatalogItem(m1, allowedLibrary);
        AddCatalogItem(m2, allowedLibrary);

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.OnBeforeRequest = async attempt =>
        {
            if (attempt == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            }
        };

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = m1 });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = m2 });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var nowHour = DateTime.UtcNow.Hour;
        var blockedDay = DateTime.UtcNow.DayOfWeek switch
        {
            DayOfWeek.Sunday => DynamicDayOfWeek.Sunday,
            DayOfWeek.Monday => DynamicDayOfWeek.Monday,
            DayOfWeek.Tuesday => DynamicDayOfWeek.Tuesday,
            DayOfWeek.Wednesday => DynamicDayOfWeek.Wednesday,
            DayOfWeek.Thursday => DynamicDayOfWeek.Thursday,
            DayOfWeek.Friday => DynamicDayOfWeek.Friday,
            _ => DynamicDayOfWeek.Saturday,
        };
        var differentHour = (nowHour + 12) % 24;
        testUser.AccessSchedules.Add(new AccessSchedule(blockedDay, differentHour, differentHour + 0.5, userId));

        releaseFirst.TrySetResult();
        await Task.Delay(80);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CancelledStopAsyncDefersDisposalUntilActiveWorkerDrains()
    {
        var ownedClient = new HttpClient(handler);
        using var service = new PushNotificationService(
            paths.Object,
            library.Object,
            users.Object,
            userData.Object,
            host.Object,
            NullLogger<PushNotificationService>.Instance,
            "https://push.test",
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(50),
            ownedClient,
            ownsHttpClient: true,
            standaloneVisibilityCheck: (item, u) => u.Id == userId && userVisibleIds.Contains(item.Id));
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "drain_channel_1",
            WebhookSecret = "secret_drain_channel_1",
            NewMovies = true,
        }, out _));

        var m1 = new Movie { Id = Guid.NewGuid(), Name = "Late Shutdown Film" };
        AddCatalogItem(m1, allowedLibrary);

        var workerInHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.OnBeforeRequest = async _ =>
        {
            workerInHttp.TrySetResult();
            await releaseHttp.Task.ConfigureAwait(false);
        };

        var flushTask = Task.Run(() =>
        {
            library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = m1 });
        });
        await flushTask;
        await workerInHttp.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var expiredStop = new CancellationTokenSource();
        expiredStop.Cancel();
        await service.StopAsync(expiredStop.Token);

        // Resources must still be alive until the active worker finishes HTTP and releases flushLock.
        releaseHttp.TrySetResult();
        await Task.Delay(60);

        // Concurrent/subsequent Dispose remains idempotent and safe.
        service.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = ownedClient.Timeout = TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancelledStopAsyncDefersDisposalDuringActiveSendTestAsync()
    {
        var ownedClient = new TrackingHttpClient(handler);
        using var service = new PushNotificationService(
            paths.Object,
            library.Object,
            users.Object,
            userData.Object,
            host.Object,
            NullLogger<PushNotificationService>.Instance,
            "https://push.test",
            TimeSpan.FromMilliseconds(10),
            TimeSpan.FromMilliseconds(50),
            ownedClient,
            ownsHttpClient: true,
            standaloneVisibilityCheck: (item, u) => u.Id == userId && userVisibleIds.Contains(item.Id));

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "test_drain_ch",
            WebhookSecret = "secret_test_drain_ch",
        }, out _));

        var enteredHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHttp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.OnBeforeRequest = async _ =>
        {
            enteredHttp.TrySetResult();
            await releaseHttp.Task.ConfigureAwait(false);
        };

        var sendTask = service.SendTestAsync(userId);
        await enteredHttp.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var expiredStop = new CancellationTokenSource();
        expiredStop.Cancel();
        await service.StopAsync(expiredStop.Token);

        // HTTP client must remain alive while SendTestAsync is still running.
        Assert.False(ownedClient.IsDisposed);

        releaseHttp.TrySetResult();
        await sendTask;

        // Shared resources are now disposed once SendTestAsync finishes.
        Assert.True(ownedClient.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => _ = ownedClient.Timeout = TimeSpan.FromSeconds(5));
        var (lateSent, lateFailed) = await service.SendTestAsync(userId);
        Assert.Equal((0, 0), (lateSent, lateFailed));
    }

    [Fact]
    public async Task ResolvesEpisodeSeriesIdThroughSeasonOrParentWhenSeriesIdIsEmpty()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "season_fallback_ch",
            WebhookSecret = "secret_season_fallback_ch",
            NewEpisodes = true,
            EpisodesScope = "all",
        }, out _));

        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Slow Horses" };
        var season = new Season { Id = seasonId, SeriesId = seriesId, Name = "Season 5", IndexNumber = 5 };
        var epViaSeason = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = Guid.Empty,
            SeasonId = seasonId,
            SeriesName = null,
            Name = "Tall Tales",
            ParentIndexNumber = 5,
            IndexNumber = 3,
        };
        var epViaParent = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = Guid.Empty,
            SeasonId = Guid.Empty,
            ParentId = seasonId,
            SeriesName = null,
            Name = "In the Cards",
            ParentIndexNumber = 5,
            IndexNumber = 4,
        };

        AddCatalogItem(series, allowedLibrary);
        AddCatalogItem(season, allowedLibrary);
        // Intentionally only give season/series folder membership to prove IsInAllowedLibraries resolves via parent chain too.
        catalog[epViaSeason.Id] = epViaSeason;
        userVisibleIds.Add(epViaSeason.Id);
        catalog[epViaParent.Id] = epViaParent;
        userVisibleIds.Add(epViaParent.Id);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = epViaSeason });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = epViaParent });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        await Task.Delay(40);

        Assert.Single(handler.Requests);
        var root = handler.Requests[0].Body.RootElement;
        Assert.Equal("episodes", root.GetProperty("kind").GetString());
        Assert.Equal(seriesId.ToString("N"), root.GetProperty("seriesId").GetString());
        Assert.Equal("Slow Horses", root.GetProperty("title").GetString());
        Assert.Equal(2, root.GetProperty("episodes").GetArrayLength());
    }

    [Fact]
    public async Task NotifiesOnceWhenVirtualItemBecomesRealAndIgnoresRoutineUpdates()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "virtual_upgrade_ch",
            WebhookSecret = "secret_virtual_upgrade_ch",
            NewEpisodes = true,
            NewMovies = true,
            EpisodesScope = "all",
        }, out _));

        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Severance" };
        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            SeriesName = "Severance",
            Name = "Hello, Ms. Cobel",
            ParentIndexNumber = 2,
            IndexNumber = 1,
            IsVirtualItem = true,
        };
        AddCatalogItem(series, allowedLibrary);
        AddCatalogItem(ep, allowedLibrary);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(50);
        Assert.Empty(handler.Requests);

        // Routine update while still virtual does nothing.
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(50);
        Assert.Empty(handler.Requests);

        // File arrives -> IsVirtualItem flips to false and ItemUpdated fires.
        ep.IsVirtualItem = false;
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        await Task.Delay(40);
        Assert.Single(handler.Requests);

        // Subsequent routine metadata updates on an already-notified or already-real item must not notify.
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });
        var existingMovie = new Movie { Id = Guid.NewGuid(), Name = "Existing Film" };
        AddCatalogItem(existingMovie, allowedLibrary);
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = existingMovie });
        await Task.Delay(50);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task NotifiesOnceWhenUnlinkedEpisodeIsLinkedOnItemUpdated()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "unlinked_ep_ch",
            WebhookSecret = "secret_unlinked_ep_ch",
            NewEpisodes = true,
            EpisodesScope = "all",
        }, out _));

        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "The Pitt" };
        var season = new Season { Id = seasonId, SeriesId = seriesId, Name = "Season 1", IndexNumber = 1 };
        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = Guid.Empty,
            SeasonId = Guid.Empty,
            ParentId = Guid.Empty,
            SeriesName = null,
            Name = "7:00 A.M.",
            ParentIndexNumber = 1,
            IndexNumber = 1,
        };
        AddCatalogItem(series, allowedLibrary);
        AddCatalogItem(season, allowedLibrary);
        catalog[ep.Id] = ep;
        userVisibleIds.Add(ep.Id);

        // Added before series/season metadata links exist -> deferred into pendingUnlinkedEpisodeIds.
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(50);
        Assert.Empty(handler.Requests);

        // Update while still unlinked -> still waits.
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(50);
        Assert.Empty(handler.Requests);

        // Season link is attached on ItemUpdated -> resolves SeriesId and sends once.
        ep.SeasonId = seasonId;
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await WaitForAsync(() => handler.Requests.Count >= 1);
        await Task.Delay(40);
        Assert.Single(handler.Requests);
        Assert.Equal(seriesId.ToString("N"), handler.Requests[0].Body.RootElement.GetProperty("seriesId").GetString());

        // Duplicate ItemUpdated / ItemAdded does not re-notify.
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(50);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RawFilenameEpisodeWaitsForPopulatedMetadataBeforeSending()
    {
        using var service = CreateService(
            debounce: TimeSpan.FromMilliseconds(15),
            maxFlushDelay: TimeSpan.FromMilliseconds(50),
            metadataWaitTimeout: TimeSpan.FromSeconds(2));
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "raw_metadata_ch",
            WebhookSecret = "secret_raw_metadata_ch",
            NewEpisodes = true,
            EpisodesScope = "all",
        }, out _));

        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Only Murders in the Building" };
        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            SeriesName = "Only Murders in the Building",
            Name = "Only.Murders.in.the.Building.S06E01",
            Path = "/tv/Only Murders in the Building/Season 6/Only.Murders.in.the.Building.S06E01.mkv",
            ParentIndexNumber = null,
            IndexNumber = null,
        };
        AddCatalogItem(series, allowedLibrary);
        AddCatalogItem(ep, allowedLibrary);

        // Added before metadata refresh finishes -> deferred instead of pushing raw filename.
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(80);
        Assert.Empty(handler.Requests);

        // Metadata refresh completes and fires ItemUpdated -> immediately sends clean metadata + overview.
        ep.Name = "Boxed In";
        ep.ParentIndexNumber = 6;
        ep.IndexNumber = 1;
        ep.Overview = "The trio investigates a suspicious death in the Arconia.";
        ep.DateLastRefreshed = DateTime.UtcNow;
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = ep });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        Assert.Single(handler.Requests);
        var root = handler.Requests[0].Body.RootElement;
        var epJson = root.GetProperty("episodes")[0];
        Assert.Equal("Boxed In", epJson.GetProperty("name").GetString());
        Assert.Equal(6, epJson.GetProperty("seasonNumber").GetInt32());
        Assert.Equal(1, epJson.GetProperty("episodeNumber").GetInt32());
        Assert.Equal(
            "The trio investigates a suspicious death in the Arconia.",
            epJson.GetProperty("overview").GetString());
    }

    [Fact]
    public async Task UnmatchedRawFilenameFlushesOnceMetadataWaitTimeoutElapses()
    {
        using var service = CreateService(
            debounce: TimeSpan.FromMilliseconds(15),
            maxFlushDelay: TimeSpan.FromMilliseconds(40),
            metadataWaitTimeout: TimeSpan.FromMilliseconds(120));
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "raw_timeout_ch",
            WebhookSecret = "secret_raw_timeout_ch",
            NewEpisodes = true,
            EpisodesScope = "all",
        }, out _));

        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Only Murders in the Building" };
        var ep = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            SeriesName = "Only Murders in the Building",
            Name = "Only.Murders.in.the.Building.S06E01",
            Path = "/tv/Only Murders in the Building/Season 6/Only.Murders.in.the.Building.S06E01.mkv",
            ParentIndexNumber = null,
            IndexNumber = null,
        };
        AddCatalogItem(series, allowedLibrary);
        AddCatalogItem(ep, allowedLibrary);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });
        await Task.Delay(50);
        Assert.Empty(handler.Requests);

        // Even with no ItemUpdated, the bounded metadata wait expires and flushes to the relay.
        await WaitForAsync(() => handler.Requests.Count >= 1);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task PreExistingVirtualItemSeededOnStartNotifiesWhenFileArrives()
    {
        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Only Murders in the Building" };
        var preExistingVirtualEp = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            SeriesName = "Only Murders in the Building",
            Name = "Episode 2",
            ParentIndexNumber = 6,
            IndexNumber = 2,
            IsVirtualItem = true,
        };
        AddCatalogItem(series, allowedLibrary);
        AddCatalogItem(preExistingVirtualEp, allowedLibrary);

        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) =>
            {
                if (query.IsVirtualItem == true && query.ItemIds is not { Length: > 0 })
                {
                    return new QueryResult<BaseItem>([preExistingVirtualEp]);
                }
                if (query.ItemIds is { Length: > 0 })
                {
                    var matched = query.ItemIds
                        .Select(id => catalog.TryGetValue(id, out var item) ? item : null)
                        .Where(item => item is not null)
                        .Cast<BaseItem>()
                        .ToList();
                    return new QueryResult<BaseItem>(matched);
                }
                return new QueryResult<BaseItem>([]);
            });

        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);
        await service.WaitForVirtualSeedAsync();

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "virtual_seed_ch",
            WebhookSecret = "secret_virtual_seed_ch",
            NewEpisodes = true,
            EpisodesScope = "all",
        }, out _));

        // File lands and Jellyfin only fires ItemUpdated (no ItemAdded because virtual placeholder existed).
        preExistingVirtualEp.IsVirtualItem = false;
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = preExistingVirtualEp });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        Assert.Single(handler.Requests);
        Assert.Equal(2, handler.Requests[0].Body.RootElement.GetProperty("episodes")[0].GetProperty("episodeNumber").GetInt32());
    }

    [Fact]
    public async Task TemporarilyNonVisibleItemIsDeferredAndNotifiesOnceVisibleOnUpdate()
    {
        using var service = CreateService(
            debounce: TimeSpan.FromMilliseconds(15),
            maxFlushDelay: TimeSpan.FromMilliseconds(40),
            metadataWaitTimeout: TimeSpan.FromSeconds(2));
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "deferred_vis_ch",
            WebhookSecret = "secret_deferred_vis_ch",
            NewMovies = true,
        }, out _));

        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune",
            ProductionYear = 2021,
            Overview = "Paul Atreides arrives on Arrakis.",
            ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "438631" },
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/images/dune.jpg" }],
        };
        AddCatalogItem(movie, allowedLibrary, standaloneVisible: false);

        // Initially invisible (e.g. unrated under BlockUnratedItems before TMDB sets OfficialRating).
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie });
        await Task.Delay(80);
        Assert.Empty(handler.Requests);

        // Metadata refresh supplies rating -> becomes visible and emits ItemUpdated.
        userVisibleIds.Add(movie.Id);
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = movie });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        Assert.Single(handler.Requests);
        Assert.Equal("Dune", handler.Requests[0].Body.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task TransientRelayFailureRetriesWhileGonePrunesWithoutRetry()
    {
        using var service = CreateService(
            debounce: TimeSpan.FromMilliseconds(15),
            maxFlushDelay: TimeSpan.FromMilliseconds(30),
            metadataWaitTimeout: TimeSpan.Zero,
            retryBaseDelay: TimeSpan.FromMilliseconds(30));
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "retry_ch_1",
            WebhookSecret = "secret_retry_ch_1",
            NewMovies = true,
        }, out _));

        handler.StatusForAttempt = attempt => attempt == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK;

        var movie1 = new Movie { Id = Guid.NewGuid(), Name = "Dune", ProductionYear = 2021 };
        AddCatalogItem(movie1, allowedLibrary);
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie1 });

        await WaitForAsync(() => handler.Requests.Count >= 2);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("Dune", r.Body.RootElement.GetProperty("title").GetString()));

        // 410 Gone prunes immediately and never schedules a retry.
        handler.Requests.Clear();
        handler.StatusForAttempt = _ => HttpStatusCode.Gone;
        var movie2 = new Movie { Id = Guid.NewGuid(), Name = "Arrival", ProductionYear = 2016 };
        AddCatalogItem(movie2, allowedLibrary);
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie2 });

        await WaitForAsync(() => handler.Requests.Count >= 1);
        await Task.Delay(120);
        Assert.Single(handler.Requests);
        var (testSent, testFailed) = await service.SendTestAsync(userId);
        Assert.Equal((0, 0), (testSent, testFailed));
    }

    [Fact]
    public async Task MoviePayloadIncludesYearRuntimeMinutesAndTruncatedOverview()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "rich_movie_ch",
            WebhookSecret = "secret_rich_movie_ch",
            NewMovies = true,
        }, out _));

        var longOverview = string.Join(' ', Enumerable.Repeat("Arrakis desert spice", 20));
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune",
            ProductionYear = 2021,
            RunTimeTicks = TimeSpan.FromMinutes(155).Ticks,
            Overview = "  " + longOverview + "\n\n",
        };
        AddCatalogItem(movie, allowedLibrary);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie });
        await WaitForAsync(() => handler.Requests.Count >= 1);

        var root = handler.Requests[0].Body.RootElement;
        Assert.Equal("movie", root.GetProperty("kind").GetString());
        Assert.Equal("Dune", root.GetProperty("title").GetString());
        Assert.Equal(2021, root.GetProperty("year").GetInt32());
        Assert.Equal(155, root.GetProperty("runtimeMinutes").GetInt32());
        var overview = root.GetProperty("overview").GetString();
        Assert.NotNull(overview);
        Assert.True(overview!.Length <= 201);
        Assert.EndsWith("…", overview);
    }

    [Fact]
    public async Task NestedMovieWithoutCollectionFoldersPassesLibraryCheckViaParentChain()
    {
        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.True(service.TryRegister(userId, new PushRegistrationRequest
        {
            DeviceId = "iphone-1",
            ChannelId = "nested_movie_ch",
            WebhookSecret = "secret_nested_movie_ch",
            NewMovies = true,
        }, out _));

        var outerFolder = new Folder { Id = Guid.NewGuid(), Name = "Movies", ParentId = allowedLibraryId };
        var movieSubfolder = new Folder { Id = Guid.NewGuid(), Name = "Dune (2021)", ParentId = outerFolder.Id };
        var nestedMovie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Dune",
            ProductionYear = 2021,
            ParentId = movieSubfolder.Id,
        };
        catalog[outerFolder.Id] = outerFolder;
        catalog[movieSubfolder.Id] = movieSubfolder;
        // Do NOT add nestedMovie to itemLibraryMap so GetCollectionFolders returns empty!
        catalog[nestedMovie.Id] = nestedMovie;
        userVisibleIds.Add(nestedMovie.Id);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = nestedMovie });
        await WaitForAsync(() => handler.Requests.Count >= 1);

        Assert.Single(handler.Requests);
        Assert.Equal("Dune", handler.Requests[0].Body.RootElement.GetProperty("title").GetString());
    }

    private sealed class TrackingHttpClient(HttpMessageHandler handler) : HttpClient(handler)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                IsDisposed = true;
            }
            base.Dispose(disposing);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 80 && !condition(); i++)
        {
            await Task.Delay(20);
        }
        Assert.True(condition(), "Timed out waiting for async push flush.");
    }

    public void Dispose()
    {
        httpClient.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private int requestAttempt;
        public HttpStatusCode StatusToReturn { get; set; } = HttpStatusCode.OK;
        public Func<int, HttpStatusCode>? StatusForAttempt { get; set; }
        public string ResponseJson { get; set; } = """{"ok":true,"sent":1,"failed":0,"pruned":0}""";
        public TimeSpan DelayPerRequest { get; set; } = TimeSpan.Zero;
        public Func<int, Task>? OnBeforeRequest { get; set; }
        public List<(string Url, JsonDocument Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref requestAttempt);
            if (OnBeforeRequest is not null)
            {
                await OnBeforeRequest(attempt).ConfigureAwait(false);
            }
            if (DelayPerRequest > TimeSpan.Zero)
            {
                await Task.Delay(DelayPerRequest, cancellationToken).ConfigureAwait(false);
            }
            var raw = request.Content is null
                ? "{}"
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (Requests)
            {
                Requests.Add((request.RequestUri?.ToString() ?? string.Empty, JsonDocument.Parse(raw)));
            }
            var status = StatusForAttempt?.Invoke(attempt) ?? StatusToReturn;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(ResponseJson, Encoding.UTF8, "application/json"),
            };
        }
    }
}
