using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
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

public sealed class Phase2Tests : IDisposable
{
    private readonly List<IDisposable> services = [];

    public void Dispose() => services.ForEach(s => s.Dispose());

    [Fact] public void CapabilitiesAdvertisePhase2FlagsAlongsideV1()
    {
        var user = new User("viewer", "auth", "reset");
        var controller = BuildController(user);
        var ok = Assert.IsType<OkObjectResult>(controller.Capabilities());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("Version").GetInt32());
        Assert.True(root.GetProperty("Home").GetBoolean());
        Assert.True(root.GetProperty("Changes").GetBoolean());
        Assert.True(root.GetProperty("Push").GetBoolean());
        Assert.True(root.GetProperty("Collections").GetBoolean());
        Assert.True(root.GetProperty("Playlists").GetBoolean());
        Assert.True(root.GetProperty("Person").GetBoolean());
    }

    [Fact] public void CollectionsBundleFiltersChildrenThroughUserPermissionsAndSeparatesSeriesIds()
    {
        var user = new User("viewer", "auth", "reset");
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Film" };
        var show = new Series { Id = Guid.NewGuid(), Name = "Show" };
        var hiddenEpisode = new Episode { Id = Guid.NewGuid(), Name = "Ep" };
        var box = new StubBoxSet([movie, show, movie, hiddenEpisode]) { Id = Guid.NewGuid(), Name = "Trilogy" };
        var unnamedBox = new StubBoxSet([movie]) { Id = Guid.NewGuid(), Name = "" };

        var root = new StubUserRootFolder(_ => [box, unnamedBox]);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetUserRootFolder()).Returns(root);

        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDto(box, It.IsAny<DtoOptions>(), user))
            .Returns(new BaseItemDto { Id = box.Id, ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "tag-1" } });

        var controller = BuildController(user, library: library.Object, dto: dto.Object);
        var ok = Assert.IsType<OkObjectResult>(controller.Collections());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var collections = json.RootElement.GetProperty("Collections");
        Assert.Equal(1, collections.GetArrayLength());

        var entry = collections[0];
        Assert.Equal(OpalController.FormatId(box.Id), entry.GetProperty("Id").GetString());
        Assert.Equal("Trilogy", entry.GetProperty("Name").GetString());
        Assert.Equal("tag-1", entry.GetProperty("PrimaryImageTag").GetString());
        Assert.Equal(
            new[] { OpalController.FormatId(movie.Id), OpalController.FormatId(show.Id) },
            entry.GetProperty("MemberIds").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(
            new[] { OpalController.FormatId(show.Id) },
            entry.GetProperty("SeriesIds").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(user, box.LastQueriedUser);
    }

    [Fact] public void NormalizePlaylistEntriesCollapsesTvShowEpisodesInFirstSeenOrder()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Movie" };
        var seriesId = Guid.NewGuid();
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var audio = new Audio { Id = Guid.NewGuid(), Name = "Track" };

        var movieEntry = Guid.NewGuid();
        var ep1Entry = Guid.NewGuid();
        var ep2Entry = Guid.NewGuid();

        var normalized = OpalController.NormalizePlaylistEntries([
            (ep1Entry, ep1),
            (movieEntry, movie),
            (ep2Entry, ep2),
            (Guid.NewGuid(), audio),
        ]);

        var formattedSeries = OpalController.FormatId(seriesId);
        var formattedMovie = OpalController.FormatId(movie.Id);
        Assert.Equal(new[] { formattedSeries, formattedMovie }, normalized.ItemIds);
        Assert.Equal(new[] { OpalController.FormatId(ep1Entry), OpalController.FormatId(ep2Entry) },
            normalized.EntryIdsByItem[formattedSeries]);
        Assert.Equal(new[] { OpalController.FormatId(movieEntry) },
            normalized.EntryIdsByItem[formattedMovie]);
        Assert.Equal(new BaseItem[] { movie }, normalized.CacheableItems);
        Assert.Equal(new[] { seriesId }, normalized.ReferencedSeriesIds);
    }

    [Fact] public void MatchingPlaylistEntryIdsFindsAllEpisodesForAShowAndDirectMovieEntries()
    {
        var seriesId = Guid.NewGuid();
        var otherSeriesId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var e1 = Guid.NewGuid();
        var e2 = Guid.NewGuid();
        var e3 = Guid.NewGuid();
        var m1 = Guid.NewGuid();

        (Guid?, BaseItem)[] entries =
        [
            (e1, new Episode { Id = Guid.NewGuid(), SeriesId = seriesId }),
            (e2, new Episode { Id = Guid.NewGuid(), SeriesId = seriesId }),
            (e3, new Episode { Id = Guid.NewGuid(), SeriesId = otherSeriesId }),
            (m1, new Movie { Id = movieId }),
        ];

        Assert.Equal(
            new[] { OpalController.FormatId(e1), OpalController.FormatId(e2) },
            OpalController.MatchingPlaylistEntryIds(entries, seriesId));
        Assert.Equal(
            new[] { OpalController.FormatId(m1) },
            OpalController.MatchingPlaylistEntryIds(entries, movieId));
    }

    [Fact] public void PlaylistEditPermissionsRequireOwnerOrCanEditShareNotOpenAccess()
    {
        var owner = new User("owner", "auth", "reset");
        var editor = new User("editor", "auth", "reset");
        var viewer = new User("viewer", "auth", "reset");

        var restricted = new Playlist
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner.Id,
            OpenAccess = false,
            Shares =
            [
                new PlaylistUserPermissions(editor.Id, canEdit: true),
                new PlaylistUserPermissions(viewer.Id, canEdit: false),
            ],
        };
        var open = new Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, OpenAccess = true };

        Assert.True(OpalController.CanEditPlaylist(restricted, owner));
        Assert.True(OpalController.CanEditPlaylist(restricted, editor));
        Assert.False(OpalController.CanEditPlaylist(restricted, viewer));
        Assert.False(OpalController.CanEditPlaylist(open, viewer));

        var visiblePrivate = new VisiblePlaylist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, OpenAccess = false };
        var visiblePublic = new VisiblePlaylist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, OpenAccess = true };
        var visibleShared = new VisiblePlaylist
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner.Id,
            OpenAccess = false,
            Shares = [new PlaylistUserPermissions(viewer.Id, canEdit: false)],
        };
        var hiddenOwned = new HiddenStandalonePlaylist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, OpenAccess = true };

        Assert.True(OpalController.CanReadPlaylist(visiblePrivate, owner));
        Assert.False(OpalController.CanReadPlaylist(visiblePrivate, viewer));
        Assert.True(OpalController.CanReadPlaylist(visiblePublic, viewer));
        Assert.True(OpalController.CanReadPlaylist(visibleShared, viewer));
        Assert.False(OpalController.CanReadPlaylist(hiddenOwned, owner));
    }

    [Fact] public void IsVideoPlaylistExcludesAudioPlaylists()
    {
        var video = new Playlist { Id = Guid.NewGuid() };
        video.SetMediaType(MediaType.Video);
        var unknown = new Playlist { Id = Guid.NewGuid() };
        var audio = new Playlist { Id = Guid.NewGuid() };
        audio.SetMediaType(MediaType.Audio);

        Assert.True(OpalController.IsVideoPlaylist(video));
        Assert.True(OpalController.IsVideoPlaylist(unknown));
        Assert.False(OpalController.IsVideoPlaylist(audio));
    }

    [Fact] public async Task RemovePlaylistItemEnforcesAccessAndNotFound()
    {
        var owner = new User("owner", "auth", "reset");
        var viewer = new User("viewer", "auth", "reset");
        var playlistId = Guid.NewGuid();
        var openPlaylistId = Guid.NewGuid();
        var restricted = new Playlist { Id = playlistId, OwnerUserId = owner.Id, OpenAccess = false };
        var openPublic = new Playlist { Id = openPlaylistId, OwnerUserId = owner.Id, OpenAccess = true };

        var playlists = new Mock<IPlaylistManager>();
        playlists.Setup(p => p.GetPlaylistForUser(playlistId, viewer.Id)).Returns(restricted);
        playlists.Setup(p => p.GetPlaylistForUser(openPlaylistId, viewer.Id)).Returns(openPublic);
        playlists.Setup(p => p.GetPlaylistForUser(It.Is<Guid>(id => id != playlistId && id != openPlaylistId), viewer.Id)).Returns((Playlist)null!);

        var controller = BuildController(viewer, playlists: playlists.Object);

        var forbidden = Assert.IsType<StatusCodeResult>(await controller.RemovePlaylistItem(playlistId, Guid.NewGuid()));
        Assert.Equal(403, forbidden.StatusCode);

        var publicForbidden = Assert.IsType<StatusCodeResult>(await controller.RemovePlaylistItem(openPlaylistId, Guid.NewGuid()));
        Assert.Equal(403, publicForbidden.StatusCode);

        Assert.IsType<NotFoundResult>(await controller.RemovePlaylistItem(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact] public void PersonProfileReturnsBioCreditsAndPreAggregatedEpisodeCountsInOneRequest()
    {
        var user = new User("viewer", "auth", "reset");
        var person = new VisiblePerson { Id = Guid.NewGuid(), Name = "Ada" };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Film" };
        var mainShow = new VisibleSeries { Id = Guid.NewGuid(), Name = "Main Show" };
        var guestShow = new VisibleSeries { Id = Guid.NewGuid(), Name = "Guest Show" };
        var forbiddenGuestShow = new HiddenStandaloneSeries { Id = Guid.NewGuid(), Name = "Inaccessible Library Show" };
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = mainShow.Id };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = mainShow.Id };
        var guestEp = new Episode { Id = Guid.NewGuid(), SeriesId = guestShow.Id };
        var forbiddenGuestEp = new Episode { Id = Guid.NewGuid(), SeriesId = forbiddenGuestShow.Id };

        var root = new StubUserRootFolder(query =>
        {
            if (query.IncludeItemTypes.SequenceEqual([BaseItemKind.Movie, BaseItemKind.Series]))
            {
                Assert.Contains(person.Id, query.PersonIds);
                Assert.False(query.CollapseBoxSetItems);
                Assert.Contains(ItemFields.People, query.DtoOptions.Fields);
                return [movie, mainShow];
            }
            if (query.IncludeItemTypes.SequenceEqual([BaseItemKind.Episode]))
            {
                Assert.Contains(person.Id, query.PersonIds);
                return [ep1, ep2, guestEp, forbiddenGuestEp];
            }
            if (query.IncludeItemTypes.SequenceEqual([BaseItemKind.Series]))
            {
                Assert.Equal([guestShow.Id], query.ItemIds);
                return [guestShow];
            }
            return [];
        });

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(person.Id)).Returns(person);
        library.Setup(l => l.GetUserRootFolder()).Returns(root);
        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) =>
            {
                Assert.Contains(guestShow.Id, query.ItemIds);
                Assert.Contains(forbiddenGuestShow.Id, query.ItemIds);
                Assert.Equal(user, query.User);
                return new QueryResult<BaseItem>([guestShow, forbiddenGuestShow]);
            });

        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDto(person, It.IsAny<DtoOptions>(), user))
            .Returns(new BaseItemDto { Id = person.Id, Name = person.Name, Type = BaseItemKind.Person });
        dto.Setup(d => d.GetBaseItemDtos(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<DtoOptions>(), user, null))
            .Returns(new InvocationFunc(inv =>
                ((IReadOnlyList<BaseItem>)inv.Arguments[0])
                    .Select(i => new BaseItemDto
                    {
                        Id = i.Id,
                        Name = i.Name,
                        Type = i is Series ? BaseItemKind.Series : i.GetBaseItemKind(),
                    })
                    .ToList()));

        var controller = BuildController(user, library: library.Object, dto: dto.Object);
        var ok = Assert.IsType<OkObjectResult>(controller.Person(person.Id));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var body = json.RootElement;

        Assert.Equal(person.Id, body.GetProperty("Person").GetProperty("Id").GetGuid());
        Assert.Equal(2, body.GetProperty("Credits").GetArrayLength());
        Assert.Equal(1, body.GetProperty("GuestSeries").GetArrayLength());

        var counts = body.GetProperty("EpisodeCountsBySeries");
        Assert.Equal(2, counts.GetProperty(OpalController.FormatId(mainShow.Id)).GetInt32());
        Assert.Equal(1, counts.GetProperty(OpalController.FormatId(guestShow.Id)).GetInt32());
        Assert.False(counts.TryGetProperty(OpalController.FormatId(forbiddenGuestShow.Id), out _));
    }

    [Fact] public void PersonProfileReturnsNotFoundWhenMissingOrHiddenFromUser()
    {
        var user = new User("viewer", "auth", "reset");
        var hidden = new HiddenPerson { Id = Guid.NewGuid(), Name = "Hidden" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(hidden.Id)).Returns(hidden);

        var controller = BuildController(user, library: library.Object);
        Assert.IsType<NotFoundResult>(controller.Person(hidden.Id));
        Assert.IsType<NotFoundResult>(controller.Person(Guid.NewGuid()));
    }

    private OpalController BuildController(
        User user,
        ILibraryManager? library = null,
        IDtoService? dto = null,
        IPlaylistManager? playlists = null)
    {
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        library ??= new Mock<ILibraryManager>().Object;
        dto ??= new Mock<IDtoService>().Object;
        playlists ??= new Mock<IPlaylistManager>().Object;
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        var journal = new ChangeJournal(paths.Object, library, new Mock<IUserDataManager>().Object);
        var push = new PushNotificationService(paths.Object, library, users.Object, new Mock<IUserDataManager>().Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        services.Add(journal);
        services.Add(push);
        return new OpalController(users.Object, library, dto, new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object, new Mock<IUserDataManager>().Object,
            new Mock<ISimilarItemsManager>().Object, playlists, journal, push)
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

    private sealed class StubBoxSet(IReadOnlyList<BaseItem> children) : BoxSet
    {
        public User? LastQueriedUser { get; private set; }
        public override IReadOnlyList<BaseItem> GetChildren(User user, bool includeLinkedChildren, InternalItemsQuery query)
        {
            LastQueriedUser = user;
            return children;
        }
    }

    private sealed class StubUserRootFolder(Func<InternalItemsQuery, IReadOnlyList<BaseItem>> resolver) : UserRootFolder
    {
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            var items = resolver(query);
            return new QueryResult<BaseItem>(items);
        }
    }

    private sealed class VisiblePerson : Person
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
    }

    private sealed class HiddenPerson : Person
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => false;
    }

    private sealed class VisibleSeries : Series
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class HiddenStandaloneSeries : Series
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false) => true;
        public override bool IsVisibleStandalone(User user) => false;
    }

    private sealed class VisiblePlaylist : Playlist
    {
        public override bool IsVisibleStandalone(User user) => true;
    }

    private sealed class HiddenStandalonePlaylist : Playlist
    {
        public override bool IsVisibleStandalone(User user) => false;
    }
}
