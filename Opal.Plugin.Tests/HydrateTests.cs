using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Opal.Plugin;
using Xunit;

public sealed class HydrateTests : IDisposable
{
    private readonly List<IDisposable> services = [];
    private readonly User user = new("viewer", "auth", "reset");
    private readonly Mock<IUserManager> users = new();
    private readonly Mock<ILibraryManager> library = new();
    private readonly Mock<IDtoService> dto = new();
    private readonly Mock<IUserDataManager> userData = new();
    private readonly FakeCompanionEntityAccess entityAccess = new();
    private readonly Dictionary<Guid, UserItemData> userDataMap = [];
    private readonly List<(IReadOnlyList<Guid> Ids, DtoOptions Options)> dtoCalls = [];

    public HydrateTests()
    {
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        userData.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns((IReadOnlyList<BaseItem> items, User _) =>
                items.Where(i => userDataMap.ContainsKey(i.Id)).ToDictionary(i => i.Id, i => userDataMap[i.Id]));
        dto.Setup(d => d.GetBaseItemDtos(
                It.IsAny<IReadOnlyList<BaseItem>>(),
                It.IsAny<DtoOptions>(),
                user,
                It.IsAny<BaseItem?>(),
                It.IsAny<bool>()))
            .Returns((IReadOnlyList<BaseItem> items, DtoOptions options, User _, BaseItem? _, bool _) =>
            {
                dtoCalls.Add((items.Select(i => i.Id).ToArray(), options));
                return items.Select(i => new BaseItemDto
                {
                    Id = i.Id,
                    Name = i.Name,
                    Type = i switch
                    {
                        Movie => BaseItemKind.Movie,
                        Series => BaseItemKind.Series,
                        Season => BaseItemKind.Season,
                        Episode => BaseItemKind.Episode,
                        _ => BaseItemKind.Video,
                    },
                    SeriesId = i is Episode ep ? ep.SeriesId : i is Season s ? s.SeriesId : null,
                }).ToArray();
            });
    }

    public void Dispose() => services.ForEach(s => s.Dispose());

    private OpalController CreateController()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        var journal = new ChangeJournal(paths.Object, library.Object, userData.Object);
        var push = new PushNotificationService(paths.Object, library.Object, users.Object, userData.Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        services.Add(journal);
        services.Add(push);

        return new OpalController(
            users.Object, library.Object, dto.Object,
            new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object,
            userData.Object, new Mock<ISimilarItemsManager>().Object,
            new Mock<IPlaylistManager>().Object, journal, push, entityAccess)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())], "test")),
                },
            },
        };
    }

    [Fact]
    public void RejectsEmptyOverLimitAndInvalidIds()
    {
        var controller = CreateController();
        Assert.IsType<BadRequestObjectResult>(controller.Hydrate(null));
        Assert.IsType<BadRequestObjectResult>(controller.Hydrate(new HydrateRequest { ItemIds = [] }));
        Assert.IsType<BadRequestObjectResult>(controller.Hydrate(new HydrateRequest
        {
            ItemIds = Enumerable.Range(0, 33).Select(_ => Guid.NewGuid().ToString("N")).ToArray(),
        }));
        Assert.IsType<BadRequestObjectResult>(controller.Hydrate(new HydrateRequest { ItemIds = ["bad"] }));
        Assert.IsType<BadRequestObjectResult>(controller.Hydrate(new HydrateRequest { ItemIds = [Guid.Empty.ToString("N")] }));
    }

    [Fact]
    public void HydratesMoviesAndShowsWithCompactFieldsAndRespectsUserScope()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Driftwood" };
        var blockedMovie = new Movie { Id = Guid.NewGuid(), Name = "Secret" };
        var show = new Series { Id = Guid.NewGuid(), Name = "The Cartographers" };
        var season = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 1, Name = "Season 1" };
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = "/media/e1.mkv" };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = "/media/e2.mkv" };
        var virtualEp = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 3, IsVirtualItem = true };
        var ep4 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 4, Path = "/media/e4.mkv" };
        var ep5 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 5, Path = "/media/e5.mkv" };
        var ep6 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 6, Path = "/media/e6.mkv" };
        var ep7 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 7, Path = "/media/e7.mkv" };

        userDataMap[ep1.Id] = new UserItemData { Key = "k1", Played = true, LastPlayedDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

        InternalItemsQuery? capturedQuery = null;
        // Intentionally return blockedMovie to verify IsVisibleStandalone filters ItemIds results.
        entityAccess.HiddenItemIds.Add(blockedMovie.Id);
        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(q => capturedQuery = q)
            .Returns(new QueryResult<BaseItem>([movie, show, blockedMovie]));
        entityAccess.SeasonsBySeries[show.Id] = [season];
        entityAccess.EpisodesBySeries[show.Id] = [ep7, ep6, ep5, ep4, virtualEp, ep2, ep1];

        var response = Assert.IsType<OkObjectResult>(CreateController().Hydrate(new HydrateRequest
        {
            ItemIds = [movie.Id.ToString("N"), show.Id.ToString("N"), blockedMovie.Id.ToString("N"), movie.Id.ToString("N")],
        }));
        var body = Assert.IsType<CompanionHydrateResponse>(response.Value);

        Assert.NotNull(capturedQuery);
        Assert.Equal(false, capturedQuery.CollapseBoxSetItems);
        Assert.Equal(3, capturedQuery.ItemIds.Length);
        Assert.Equal([movie.Id], body.Movies.Select(m => m.Id));
        var showOut = Assert.Single(body.Shows);
        Assert.Equal(show.Id, showOut.Item.Id);
        Assert.Equal([season.Id], showOut.Seasons.Select(s => s.Id));
        // Action episode (ep2) + next 3 file-backed episodes (ep4, ep5, ep6), skipping virtualEp and stopping before ep7.
        Assert.Equal([ep2.Id, ep4.Id, ep5.Id, ep6.Id], showOut.Episodes.Select(e => e.Id));

        var movieCall = Assert.Single(dtoCalls, c => c.Ids.SequenceEqual([movie.Id]));
        Assert.False(movieCall.Options.EnableImages);
        Assert.False(movieCall.Options.EnableUserData);
        Assert.Contains(ItemFields.People, movieCall.Options.Fields);
        Assert.Contains(ItemFields.MediaSources, movieCall.Options.Fields);
        Assert.Contains(ItemFields.RemoteTrailers, movieCall.Options.Fields);
        Assert.Contains(ItemFields.ProviderIds, movieCall.Options.Fields);
        Assert.Contains(ItemFields.LocalTrailerCount, movieCall.Options.Fields);
        Assert.Contains(ItemFields.SpecialFeatureCount, movieCall.Options.Fields);

        var showCall = Assert.Single(dtoCalls, c => c.Ids.SequenceEqual([show.Id]));
        Assert.False(showCall.Options.EnableImages);
        Assert.False(showCall.Options.EnableUserData);
        Assert.DoesNotContain(ItemFields.MediaSources, showCall.Options.Fields);
    }

    [Fact]
    public void HydrateIncludesPartWatchedSpecialPlusThreeMainEpisodes()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Special Show" };
        var special = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, ParentIndexNumber = 0, IndexNumber = 1, Path = "/media/s0e1.mkv" };
        var main = Enumerable.Range(1, 5)
            .Select(n => new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, ParentIndexNumber = 1, IndexNumber = n, Path = $"/media/e{n}.mkv" })
            .ToArray();
        userDataMap[special.Id] = new UserItemData { Key = "sp", PlaybackPositionTicks = 1234 };

        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns(new QueryResult<BaseItem>([show]));
        entityAccess.SeasonsBySeries[show.Id] = [];
        entityAccess.EpisodesBySeries[show.Id] = [special, .. main];

        var response = Assert.IsType<OkObjectResult>(CreateController().Hydrate(new HydrateRequest { ItemIds = [show.Id.ToString("N")] }));
        var showOut = Assert.Single(Assert.IsType<CompanionHydrateResponse>(response.Value).Shows);
        Assert.Equal([special.Id, main[0].Id, main[1].Id, main[2].Id], showOut.Episodes.Select(e => e.Id));
    }
}
