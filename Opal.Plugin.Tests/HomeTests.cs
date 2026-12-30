using Opal.Plugin;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Security.Claims;
using Xunit;

public sealed class HomeTests
{
    [Fact] public void HomeRowsCarryTheFieldsOpalStoresForListItems()
    {
        var options = OpalController.HomeOptions;
        Assert.True(options.EnableUserData);
        foreach (var field in new[] { ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
            ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds })
        {
            Assert.Contains(field, options.Fields);
        }
    }

    [Fact] public void LatestRowShowsTheShowOnlyWhenItGroupsSeveralAdditions()
    {
        var show = new Series { Id = Guid.NewGuid() };
        var first = Episode(1);
        var second = Episode(2);

        Assert.Same(first, OpalController.Representative(Group(show, first)));
        Assert.Same(show, OpalController.Representative(Group(show, first, second)));
    }

    [Fact] public void LatestShowsFromSeveralLibrariesAreMergedNewestFirst()
    {
        var older = new Series { Id = Guid.NewGuid() };
        var newer = new Series { Id = Guid.NewGuid() };
        var single = Episode(5);
        var libraryA = new[] { Group(older, Episode(1), Episode(2)), Group(null, single) };
        var libraryB = new[] { Group(newer, Episode(3), Episode(9)) };

        var merged = OpalController.NewestFirst(libraryA.Concat(libraryB), limit: 10);

        Assert.Equal(new BaseItem[] { newer, single, older }, merged);
    }

    [Fact] public void MergedLatestShowsDropDuplicatesKeepTiesInOrderAndApplyTheLimit()
    {
        var a = new Series { Id = Guid.NewGuid() };
        var b = new Series { Id = Guid.NewGuid() };
        var c = new Series { Id = Guid.NewGuid() };
        var groups = new[]
        {
            Group(a, Episode(4), Episode(1)),
            Group(b, Episode(4), Episode(2)),
            Group(a, Episode(1), Episode(2)),
            Group(c, Episode(1), Episode(3)),
        };

        Assert.Equal(new BaseItem[] { a, b }, OpalController.NewestFirst(groups, limit: 2));
    }

    [Fact] public void MergedLatestShowsKeepTheNewestDateForDuplicateShowsAndSkipEmptyGroups()
    {
        var duplicate = new Series { Id = Guid.NewGuid() };
        var middle = new Series { Id = Guid.NewGuid() };
        var groups = new[]
        {
            Group(duplicate, Episode(1), Episode(2)),
            Group(middle, Episode(3), Episode(4)),
            Group(duplicate, Episode(5), Episode(6)),
            Group(null),
        };

        Assert.Equal(new BaseItem[] { duplicate, middle }, OpalController.NewestFirst(groups, limit: 10));
    }

    private static Episode Episode(int day) =>
        new() { Id = Guid.NewGuid(), DateCreated = new DateTime(2026, 1, day, 0, 0, 0, DateTimeKind.Utc) };

    private static Tuple<BaseItem, List<BaseItem>> Group(BaseItem? parent, params BaseItem[] additions) =>
        Tuple.Create(parent!, additions.ToList());
}

public sealed class HomeEndpointTests : IDisposable
{
    private readonly List<IDisposable> services = [];

    public void Dispose() => services.ForEach(service => service.Dispose());

    [Fact] public void LatestShowsAreRequestedPerTvLibraryAndLatestMoviesAcrossLibraries()
    {
        var user = new User("viewer", "auth", "reset");
        var tv = new CollectionFolder { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        var mixed = new CollectionFolder { Id = Guid.NewGuid(), CollectionType = null };
        var unknown = new CollectionFolder { Id = Guid.NewGuid(), CollectionType = CollectionType.unknown };
        var excludedTv = new CollectionFolder { Id = Guid.NewGuid(), CollectionType = CollectionType.tvshows };
        var movies = new CollectionFolder { Id = Guid.NewGuid(), CollectionType = CollectionType.movies };
        user.SetPreference(PreferenceKind.LatestItemExcludes, [excludedTv.Id]);
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        var library = new Mock<ILibraryManager>();
        InternalItemsQuery? resumeQuery = null;
        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(query => resumeQuery = query)
            .Returns(new QueryResult<BaseItem>());
        var series = new Mock<ITVSeriesManager>();
        series.Setup(s => s.GetNextUp(It.IsAny<NextUpQuery>(), It.IsAny<DtoOptions>())).Returns(new QueryResult<BaseItem>());
        var views = new Mock<IUserViewManager>();
        views.Setup(v => v.GetUserViews(It.Is<UserViewQuery>(q => q.User == user)))
            .Returns([tv, mixed, unknown, excludedTv, movies]);
        var requests = new List<LatestItemsQuery>();
        views.Setup(v => v.GetLatestItems(It.IsAny<LatestItemsQuery>(), It.IsAny<DtoOptions>()))
            .Callback<LatestItemsQuery, DtoOptions>((query, _) => requests.Add(query))
            .Returns([]);

        var result = Controller(user, users.Object, library.Object, series.Object, views.Object).Home(limit: 12);

        Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(resumeQuery);
        Assert.Empty(resumeQuery.AncestorIds);
        Assert.Equal(4, requests.Count);
        Assert.All(requests, query => Assert.Equal(12, query.Limit));
        var movieRequest = Assert.Single(requests, q => q.IncludeItemTypes.SequenceEqual([BaseItemKind.Movie]));
        Assert.Equal(Guid.Empty, movieRequest.ParentId);
        Assert.Equal(new[] { tv.Id, mixed.Id, unknown.Id },
            requests.Where(q => q.IncludeItemTypes.Contains(BaseItemKind.Series)).Select(q => q.ParentId));
    }

    private OpalController Controller(
        User user, IUserManager users, ILibraryManager library, ITVSeriesManager series, IUserViewManager views)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        var journal = new ChangeJournal(paths.Object, library, new Mock<IUserDataManager>().Object);
        var push = new PushNotificationService(paths.Object, library, users, new Mock<IUserDataManager>().Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        services.Add(journal);
        services.Add(push);
        return new OpalController(users, library, new Mock<IDtoService>().Object, series, views, new Mock<IPlaylistManager>().Object, journal, push)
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
}
