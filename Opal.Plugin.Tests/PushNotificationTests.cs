using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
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
    private readonly RecordingHandler handler = new();
    private readonly HttpClient httpClient;

    private readonly Guid userId = Guid.NewGuid();
    private readonly User testUser;
    private readonly Dictionary<Guid, BaseItem> catalog = new();
    private readonly HashSet<Guid> userVisibleIds = [];
    private readonly Dictionary<Guid, UserItemData> userDataMap = new();
    private readonly HashSet<Guid> watchedSeriesIds = [];

    public PushNotificationTests()
    {
        Directory.CreateDirectory(directory);
        paths.SetupGet(p => p.DataPath).Returns(directory);
        host.SetupGet(h => h.FriendlyName).Returns("Home Cinema");

        testUser = new User("alice", "default", "default") { Id = userId };
        users.Setup(u => u.GetUserById(userId)).Returns(testUser);
        users.Setup(u => u.GetUserDto(testUser)).Returns(new UserDto { Id = userId, Name = "alice", Policy = new UserPolicy() });

        library.Setup(l => l.GetItemById(It.IsAny<Guid>()))
            .Returns((Guid id) => catalog.TryGetValue(id, out var item) ? item : null);

        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) =>
            {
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

    private PushNotificationService CreateService(TimeSpan? debounce = null) =>
        new(
            paths.Object,
            library.Object,
            users.Object,
            userData.Object,
            host.Object,
            NullLogger<PushNotificationService>.Instance,
            "https://push.test",
            debounce ?? TimeSpan.FromMilliseconds(15),
            httpClient,
            ownsHttpClient: false,
            visibleItemsOverride: (u, ids) =>
                u.Id == userId
                    ? ids.Where(userVisibleIds.Contains)
                        .Select(id => catalog.TryGetValue(id, out var item) ? item : null)
                        .Where(item => item is not null)
                        .Cast<BaseItem>()
                        .ToList()
                    : []);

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

        foreach (var item in new BaseItem[] { watchedSeries, ep1, ep2, unwatchedEp, movie, hiddenMovie })
        {
            catalog[item.Id] = item;
        }
        // Only grant user visibility to watched episodes, unwatchedEp, and movie (not hiddenMovie).
        userVisibleIds.Add(ep1.Id);
        userVisibleIds.Add(ep2.Id);
        userVisibleIds.Add(unwatchedEp.Id);
        userVisibleIds.Add(movie.Id);

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep2 });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep1 });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = unwatchedEp });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = movie });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = hiddenMovie });

        await WaitForAsync(() => handler.Requests.Count >= 2);
        // Let any stray delayed work settle before verifying exact request count.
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
    public async Task NotifiesNewShowAndFavouritedSeries()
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
        catalog[favSeries.Id] = favSeries;
        catalog[ep.Id] = ep;
        userVisibleIds.Add(favSeries.Id);
        userVisibleIds.Add(ep.Id);
        userDataMap[favSeriesId] = new UserItemData { Key = favSeriesId.ToString("N"), IsFavorite = true };

        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = favSeries });
        library.Raise(l => l.ItemAdded += null, library.Object, new ItemChangeEventArgs { Item = ep });

        await WaitForAsync(() => handler.Requests.Count >= 2);
        Assert.Contains(handler.Requests, r => r.Body.RootElement.GetProperty("kind").GetString() == "series");
        Assert.Contains(handler.Requests, r => r.Body.RootElement.GetProperty("kind").GetString() == "episodes");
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

        // Second call finds no channels left to send to.
        handler.Requests.Clear();
        var (sent2, failed2) = await service.SendTestAsync(userId);
        Assert.Equal(0, sent2);
        Assert.Equal(0, failed2);
        Assert.Empty(handler.Requests);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 60 && !condition(); i++)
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
        public HttpStatusCode StatusToReturn { get; set; } = HttpStatusCode.OK;
        public List<(string Url, JsonDocument Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var raw = request.Content is null
                ? "{}"
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (Requests)
            {
                Requests.Add((request.RequestUri?.ToString() ?? string.Empty, JsonDocument.Parse(raw)));
            }
            return new HttpResponseMessage(StatusToReturn)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
