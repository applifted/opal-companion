using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Opal.Plugin;
using Xunit;

public sealed class Phase2Tests : IDisposable
{
    private readonly List<IDisposable> services = [];
    private readonly List<string> tempDirectories = [];

    public void Dispose()
    {
        services.ForEach(s => s.Dispose());
        foreach (var dir in tempDirectories)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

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
        dto.Setup(d => d.GetBaseItemDtos(
                It.Is<IReadOnlyList<BaseItem>>(items => items.Count == 1 && items[0].Id == box.Id),
                It.Is<DtoOptions>(o =>
                    o.ImageTypes.SequenceEqual(new[] { ImageType.Primary }) && o.ImageTypeLimit == 1),
                user,
                null,
                false))
            .Returns([new BaseItemDto { Id = box.Id, ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "tag-1" } }]);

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

    [Fact] public void PlaylistPermissionsHandleNullShares()
    {
        var owner = new User("owner", "auth", "reset");
        var viewer = new User("viewer", "auth", "reset");
        var playlist = new VisiblePlaylist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, OpenAccess = false, Shares = null! };

        Assert.True(OpalController.CanReadPlaylist(playlist, owner));
        Assert.False(OpalController.CanReadPlaylist(playlist, viewer));
        Assert.True(OpalController.CanEditPlaylist(playlist, owner));
        Assert.False(OpalController.CanEditPlaylist(playlist, viewer));
    }

    [Fact] public void IsVideoPlaylistUsesVideoAndUnknownAllowlist()
    {
        var video = new Playlist { Id = Guid.NewGuid() };
        video.SetMediaType(MediaType.Video);
        var unknown = new Playlist { Id = Guid.NewGuid() };
        var audio = new Playlist { Id = Guid.NewGuid() };
        audio.SetMediaType(MediaType.Audio);
        var photo = new Playlist { Id = Guid.NewGuid() };
        photo.SetMediaType(MediaType.Photo);
        var book = new Playlist { Id = Guid.NewGuid() };
        book.SetMediaType(MediaType.Book);

        Assert.True(OpalController.IsVideoPlaylist(video));
        Assert.True(OpalController.IsVideoPlaylist(unknown));
        Assert.False(OpalController.IsVideoPlaylist(audio));
        Assert.False(OpalController.IsVideoPlaylist(photo));
        Assert.False(OpalController.IsVideoPlaylist(book));
    }

    [Fact] public void PlaylistsBundleSortsFiltersAndStripsHiddenOrMissingSeries()
    {
        var owner = new User("owner", "auth", "reset");
        var viewer = new User("viewer", "auth", "reset");

        var beta = new Playlist { Id = Guid.NewGuid(), Name = "Beta", SortName = "Beta", Overview = "Second", OwnerUserId = owner.Id, OpenAccess = true, DateCreated = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) };
        beta.SetMediaType(MediaType.Video);
        var alpha = new Playlist { Id = Guid.NewGuid(), Name = "Alpha", SortName = "Alpha", OwnerUserId = owner.Id, OpenAccess = true };
        alpha.SetMediaType(MediaType.Unknown);
        var audio = new Playlist { Id = Guid.NewGuid(), Name = "Music", OwnerUserId = owner.Id, OpenAccess = true };
        audio.SetMediaType(MediaType.Audio);
        var photo = new Playlist { Id = Guid.NewGuid(), Name = "Photos", OwnerUserId = owner.Id, OpenAccess = true };
        photo.SetMediaType(MediaType.Photo);
        var privatePlaylist = new Playlist { Id = Guid.NewGuid(), Name = "Private", OwnerUserId = owner.Id, OpenAccess = false };
        privatePlaylist.SetMediaType(MediaType.Video);
        var hiddenPlaylist = new Playlist { Id = Guid.NewGuid(), Name = "Hidden", OwnerUserId = owner.Id, OpenAccess = true };
        hiddenPlaylist.SetMediaType(MediaType.Video);

        var movie = new Movie { Id = Guid.NewGuid(), Name = "Film" };
        var hiddenMovie = new Movie { Id = Guid.NewGuid(), Name = "Hidden Film" };
        var visibleSeries = new Series { Id = Guid.NewGuid(), Name = "Visible Show" };
        var hiddenSeries = new Series { Id = Guid.NewGuid(), Name = "Hidden Show" };
        var missingSeriesId = Guid.NewGuid();

        var epVisibleSeries = new Episode { Id = Guid.NewGuid(), SeriesId = visibleSeries.Id };
        var epHiddenSeries = new Episode { Id = Guid.NewGuid(), SeriesId = hiddenSeries.Id };
        var epMissingSeries = new Episode { Id = Guid.NewGuid(), SeriesId = missingSeriesId };

        var movieEntry = Guid.NewGuid();
        var visibleEpEntry = Guid.NewGuid();
        var hiddenEpEntry = Guid.NewGuid();
        var missingEpEntry = Guid.NewGuid();
        var hiddenMovieEntry = Guid.NewGuid();

        var access = new FakeCompanionEntityAccess();
        access.HiddenItemIds.Add(hiddenPlaylist.Id);
        access.HiddenItemIds.Add(hiddenMovie.Id);
        access.HiddenItemIds.Add(hiddenSeries.Id);
        access.ManageableItemsByPlaylist[alpha.Id] =
        [
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = visibleEpEntry }, epVisibleSeries),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = hiddenEpEntry }, epHiddenSeries),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = missingEpEntry }, epMissingSeries),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = hiddenMovieEntry }, hiddenMovie),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = movieEntry }, movie),
        ];
        access.ManageableItemsByPlaylist[beta.Id] =
        [
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = movieEntry }, movie),
        ];

        var playlistManager = new Mock<IPlaylistManager>();
        playlistManager.Setup(p => p.GetPlaylists(viewer.Id))
            .Returns([beta, audio, photo, privatePlaylist, hiddenPlaylist, alpha]);

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) =>
            {
                Assert.Contains(visibleSeries.Id, q.ItemIds);
                Assert.Contains(hiddenSeries.Id, q.ItemIds);
                Assert.Contains(missingSeriesId, q.ItemIds);
                Assert.Equal(viewer, q.User);
                Assert.False(q.CollapseBoxSetItems);
                return new QueryResult<BaseItem>([visibleSeries, hiddenSeries]);
            });

        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDtos(
                It.Is<IReadOnlyList<BaseItem>>(items => items.Count == 2 && items[0].Id == alpha.Id && items[1].Id == beta.Id),
                It.Is<DtoOptions>(o => o.ImageTypes.SequenceEqual(new[] { ImageType.Primary }) && o.ImageTypeLimit == 1),
                viewer,
                null,
                false))
            .Returns([
                new BaseItemDto { Id = alpha.Id, ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "alpha-tag" } },
                new BaseItemDto { Id = beta.Id, ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "beta-tag" } },
            ]);
        dto.Setup(d => d.GetBaseItemDtos(
                It.Is<IReadOnlyList<BaseItem>>(items => items.All(i => i is Movie || i is Series)),
                It.IsAny<DtoOptions>(),
                viewer,
                null,
                false))
            .Returns(new InvocationFunc(inv =>
                ((IReadOnlyList<BaseItem>)inv.Arguments[0])
                    .Select(i => new BaseItemDto { Id = i.Id, Name = i.Name })
                    .ToList()));

        var controller = BuildController(viewer, library: library.Object, dto: dto.Object, playlists: playlistManager.Object, entityAccess: access);
        var ok = Assert.IsType<OkObjectResult>(controller.Playlists());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var root = json.RootElement;

        var returnedPlaylists = root.GetProperty("Playlists");
        Assert.Equal(2, returnedPlaylists.GetArrayLength());

        var first = returnedPlaylists[0];
        Assert.Equal(OpalController.FormatId(alpha.Id), first.GetProperty("Id").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("DateCreated").ValueKind);
        Assert.Equal("alpha-tag", first.GetProperty("PrimaryImageTag").GetString());
        Assert.Equal(
            new[] { OpalController.FormatId(visibleSeries.Id), OpalController.FormatId(movie.Id) },
            first.GetProperty("ItemIds").EnumerateArray().Select(e => e.GetString()).ToArray());
        var firstEntries = first.GetProperty("EntryIdsByItem");
        Assert.Equal(new[] { OpalController.FormatId(visibleEpEntry) },
            firstEntries.GetProperty(OpalController.FormatId(visibleSeries.Id)).EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(new[] { OpalController.FormatId(movieEntry) },
            firstEntries.GetProperty(OpalController.FormatId(movie.Id)).EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(firstEntries.TryGetProperty(OpalController.FormatId(hiddenSeries.Id), out _));
        Assert.False(firstEntries.TryGetProperty(OpalController.FormatId(missingSeriesId), out _));
        Assert.False(firstEntries.TryGetProperty(OpalController.FormatId(hiddenMovie.Id), out _));

        var second = returnedPlaylists[1];
        Assert.Equal(OpalController.FormatId(beta.Id), second.GetProperty("Id").GetString());
        Assert.Equal("Second", second.GetProperty("Overview").GetString());
        Assert.Equal("beta-tag", second.GetProperty("PrimaryImageTag").GetString());
        Assert.NotEqual(JsonValueKind.Null, second.GetProperty("DateCreated").ValueKind);

        var items = root.GetProperty("Items").EnumerateArray().Select(e => e.GetProperty("Id").GetGuid()).ToArray();
        Assert.Equal(2, items.Length);
        Assert.Contains(movie.Id, items);
        Assert.Contains(visibleSeries.Id, items);
    }

    [Fact] public async Task RemovePlaylistItemEnforcesAccessAndNotFound()
    {
        var owner = new User("owner", "auth", "reset");
        var viewer = new User("viewer", "auth", "reset");
        var playlistId = Guid.NewGuid();
        var openPlaylistId = Guid.NewGuid();
        var hiddenPlaylistId = Guid.NewGuid();
        var restricted = new Playlist { Id = playlistId, OwnerUserId = owner.Id, OpenAccess = false };
        var openPublic = new Playlist { Id = openPlaylistId, OwnerUserId = owner.Id, OpenAccess = true };
        var hidden = new Playlist { Id = hiddenPlaylistId, OwnerUserId = viewer.Id, OpenAccess = false };

        var access = new FakeCompanionEntityAccess();
        access.HiddenItemIds.Add(hiddenPlaylistId);

        var playlists = new Mock<IPlaylistManager>();
        playlists.Setup(p => p.GetPlaylistForUser(playlistId, viewer.Id)).Returns(restricted);
        playlists.Setup(p => p.GetPlaylistForUser(openPlaylistId, viewer.Id)).Returns(openPublic);
        playlists.Setup(p => p.GetPlaylistForUser(hiddenPlaylistId, viewer.Id)).Returns(hidden);
        playlists.Setup(p => p.GetPlaylistForUser(It.Is<Guid>(id => id != playlistId && id != openPlaylistId && id != hiddenPlaylistId), viewer.Id)).Returns((Playlist)null!);

        var controller = BuildController(viewer, playlists: playlists.Object, entityAccess: access);

        var forbidden = Assert.IsType<StatusCodeResult>(await controller.RemovePlaylistItem(playlistId, Guid.NewGuid()));
        Assert.Equal(403, forbidden.StatusCode);

        var publicForbidden = Assert.IsType<StatusCodeResult>(await controller.RemovePlaylistItem(openPlaylistId, Guid.NewGuid()));
        Assert.Equal(403, publicForbidden.StatusCode);

        Assert.IsType<NotFoundResult>(await controller.RemovePlaylistItem(hiddenPlaylistId, Guid.NewGuid()));
        Assert.IsType<NotFoundResult>(await controller.RemovePlaylistItem(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact] public async Task RemovePlaylistItemRemovesVisibleMatchingEntriesForOwnerAndEditorAndHandlesRaces()
    {
        var owner = new User("owner", "auth", "reset");
        var editor = new User("editor", "auth", "reset");
        var playlistId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var e1 = Guid.NewGuid();
        var e2 = Guid.NewGuid();
        var hiddenEpEntry = Guid.NewGuid();
        var m1 = Guid.NewGuid();

        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var hiddenEp = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var movie = new Movie { Id = movieId };

        var playlist = new Playlist
        {
            Id = playlistId,
            OwnerUserId = owner.Id,
            Shares = [new PlaylistUserPermissions(editor.Id, canEdit: true)],
        };

        var access = new FakeCompanionEntityAccess();
        access.HiddenItemIds.Add(hiddenEp.Id);
        access.ManageableItemsByPlaylist[playlistId] =
        [
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = e1 }, ep1),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = hiddenEpEntry }, hiddenEp),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = e2 }, ep2),
            Tuple.Create<LinkedChild, BaseItem>(new LinkedChild { ItemId = m1 }, movie),
        ];

        var playlistManager = new Mock<IPlaylistManager>();
        playlistManager.Setup(p => p.GetPlaylistForUser(playlistId, owner.Id)).Returns(playlist);
        playlistManager.Setup(p => p.GetPlaylistForUser(playlistId, editor.Id)).Returns(playlist);
        playlistManager.Setup(p => p.RemoveItemFromPlaylistAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>()))
            .Returns(Task.CompletedTask);

        var ownerController = BuildController(owner, playlists: playlistManager.Object, entityAccess: access);
        Assert.IsType<NoContentResult>(await ownerController.RemovePlaylistItem(playlistId, seriesId));
        playlistManager.Verify(p => p.RemoveItemFromPlaylistAsync(
            OpalController.FormatId(playlistId),
            It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { OpalController.FormatId(e1), OpalController.FormatId(e2) }))),
            Times.Once);

        var editorController = BuildController(editor, playlists: playlistManager.Object, entityAccess: access);
        Assert.IsType<NoContentResult>(await editorController.RemovePlaylistItem(playlistId, movieId));
        playlistManager.Verify(p => p.RemoveItemFromPlaylistAsync(
            OpalController.FormatId(playlistId),
            It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { OpalController.FormatId(m1) }))),
            Times.Once);

        playlistManager.Invocations.Clear();
        Assert.IsType<NoContentResult>(await ownerController.RemovePlaylistItem(playlistId, Guid.NewGuid()));
        playlistManager.Verify(p => p.RemoveItemFromPlaylistAsync(It.IsAny<string>(), It.IsAny<IEnumerable<string>>()), Times.Never);

        playlistManager.Setup(p => p.RemoveItemFromPlaylistAsync(OpalController.FormatId(playlistId), It.IsAny<IEnumerable<string>>()))
            .ThrowsAsync(new ArgumentException("Playlist deleted"));
        Assert.IsType<NotFoundResult>(await ownerController.RemovePlaylistItem(playlistId, movieId));
    }

    [Fact] public async Task PersonProfileReturnsBioCreditsAndPreAggregatedEpisodeCountsInOneRequest()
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

        var access = new FakeCompanionEntityAccess();
        access.HiddenItemIds.Add(forbiddenGuestShow.Id);

        var root = new StubUserRootFolder(query =>
        {
            if (query.IncludeItemTypes.SequenceEqual([BaseItemKind.Movie, BaseItemKind.Series]))
            {
                Assert.Contains(person.Id, query.PersonIds);
                Assert.False(query.CollapseBoxSetItems);
                Assert.Contains(ItemFields.People, query.DtoOptions.Fields);
                Assert.Contains(ItemFields.RemoteTrailers, query.DtoOptions.Fields);
                Assert.Equal(
                    [(ItemSortBy.ProductionYear, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)],
                    query.OrderBy);
                return [movie, mainShow];
            }
            if (query.IncludeItemTypes.SequenceEqual([BaseItemKind.Episode]))
            {
                Assert.Contains(person.Id, query.PersonIds);
                Assert.False(query.IsVirtualItem);
                return [ep1, ep2, guestEp, forbiddenGuestEp];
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

        var controller = BuildController(user, library: library.Object, dto: dto.Object, entityAccess: access);
        var ok = Assert.IsType<OkObjectResult>(await controller.Person(person.Id));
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

    [Fact] public async Task PersonProfileRefreshesMissingMetadataOnDemandAndQueuesOnTimeout()
    {
        var user = new User("viewer", "auth", "reset");
        var root = new StubUserRootFolder(_ => []);
        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDto(It.IsAny<BaseItem>(), It.IsAny<DtoOptions>(), user, null))
            .Returns((BaseItem item, DtoOptions _, User _, BaseItem? _) => new BaseItemDto { Id = item.Id, Name = item.Name, Type = BaseItemKind.Person });
        dto.Setup(d => d.GetBaseItemDtos(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<DtoOptions>(), user, null))
            .Returns([]);

        // Stale person missing Overview/Primary image triggers synchronous refresh.
        var stale = new VisiblePerson { Id = Guid.NewGuid(), Name = "Stale", DateLastRefreshed = DateTime.UtcNow.AddDays(-5) };
        var complete = new VisiblePerson
        {
            Id = Guid.NewGuid(),
            Name = "Complete",
            Overview = "Bio",
            DateLastRefreshed = DateTime.UtcNow.AddDays(-5),
            ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = "/tmp/person.jpg" }],
        };
        var recentlyRefreshed = new VisiblePerson { Id = Guid.NewGuid(), Name = "Recent", DateLastRefreshed = DateTime.UtcNow.AddDays(-1) };
        var slow = new VisiblePerson { Id = Guid.NewGuid(), Name = "Slow", DateLastRefreshed = DateTime.UtcNow.AddDays(-10) };

        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetUserRootFolder()).Returns(root);
        foreach (var p in new[] { stale, complete, recentlyRefreshed, slow })
        {
            library.Setup(l => l.GetItemById(p.Id)).Returns(p);
        }

        var access = new FakeCompanionEntityAccess();
        var providerManager = new Mock<IProviderManager>();
        var fileSystem = new Mock<IFileSystem>();

        var controller = BuildController(
            user,
            library: library.Object,
            dto: dto.Object,
            entityAccess: access,
            providerManager: providerManager.Object,
            fileSystem: fileSystem.Object,
            personRefreshTimeout: TimeSpan.FromMilliseconds(25));

        Assert.IsType<OkObjectResult>(await controller.Person(stale.Id));
        Assert.Equal([stale.Id], access.RefreshMetadataCalls);
        providerManager.Verify(p => p.QueueRefresh(It.IsAny<Guid>(), It.IsAny<MetadataRefreshOptions>(), It.IsAny<RefreshPriority>()), Times.Never);

        Assert.IsType<OkObjectResult>(await controller.Person(complete.Id));
        Assert.IsType<OkObjectResult>(await controller.Person(recentlyRefreshed.Id));
        Assert.Equal([stale.Id], access.RefreshMetadataCalls);

        access.OnRefreshMetadataAsync = async (_, _, ct) => await Task.Delay(TimeSpan.FromSeconds(5), ct);
        Assert.IsType<OkObjectResult>(await controller.Person(slow.Id));
        Assert.Equal([stale.Id, slow.Id], access.RefreshMetadataCalls);
        providerManager.Verify(p => p.QueueRefresh(
            slow.Id,
            It.Is<MetadataRefreshOptions>(o =>
                o.MetadataRefreshMode == MetadataRefreshMode.FullRefresh
                && o.ImageRefreshMode == MetadataRefreshMode.FullRefresh
                && o.ForceSave),
            RefreshPriority.High), Times.Once);
    }

    [Fact] public async Task PersonProfileReturnsNotFoundWhenMissingOrHiddenFromUser()
    {
        var user = new User("viewer", "auth", "reset");
        var hidden = new HiddenPerson { Id = Guid.NewGuid(), Name = "Hidden" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(hidden.Id)).Returns(hidden);

        var controller = BuildController(user, library: library.Object);
        Assert.IsType<NotFoundResult>(await controller.Person(hidden.Id));
        Assert.IsType<NotFoundResult>(await controller.Person(Guid.NewGuid()));
    }

    [Fact] public async Task ChangesSurfacesCollectionAndPlaylistFlagsWhenLibraryIdsAreEmpty()
    {
        var user = new User("viewer", "auth", "reset");
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        users.Setup(u => u.GetUserDto(user)).Returns(new UserDto { Policy = new UserPolicy() });

        var dir = Path.Combine(Path.GetTempPath(), "opal-phase2-changes-" + Guid.NewGuid().ToString("N"));
        tempDirectories.Add(dir);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(dir);

        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        var journal = new ChangeJournal(paths.Object, library.Object, new Mock<IUserDataManager>().Object);
        await journal.StartAsync(default);
        services.Add(journal);

        var cursor = journal.Read(user.Id, PolicyHashFor(users.Object, user), null, 200).Cursor;
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = new BoxSet { Id = Guid.NewGuid() } });
        var videoPlaylist = new Playlist { Id = Guid.NewGuid() };
        videoPlaylist.SetMediaType(MediaType.Video);
        library.Raise(l => l.ItemUpdated += null, library.Object, new ItemChangeEventArgs { Item = videoPlaylist });

        var dto = new Mock<IDtoService>();
        dto.Setup(d => d.GetBaseItemDtos(It.Is<IReadOnlyList<BaseItem>>(items => items.Count == 0), It.IsAny<DtoOptions>(), user, null, false))
            .Returns([]);

        var controller = BuildController(user, library: library.Object, dto: dto.Object, journal: journal, users: users.Object);
        var ok = Assert.IsType<OkObjectResult>(controller.Changes(cursor, 200));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var root = json.RootElement;
        Assert.True(root.GetProperty("CollectionsChanged").GetBoolean());
        Assert.True(root.GetProperty("PlaylistsChanged").GetBoolean());
        Assert.Equal(0, root.GetProperty("Items").GetArrayLength());
        Assert.Equal(0, root.GetProperty("RemovedIds").GetArrayLength());
        library.Verify(l => l.GetUserRootFolder(), Times.Never);
    }

    private static string PolicyHashFor(IUserManager users, User user) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(users.GetUserDto(user).Policy))));

    private OpalController BuildController(
        User user,
        ILibraryManager? library = null,
        IDtoService? dto = null,
        IPlaylistManager? playlists = null,
        ICompanionEntityAccess? entityAccess = null,
        IProviderManager? providerManager = null,
        IFileSystem? fileSystem = null,
        ChangeJournal? journal = null,
        TimeSpan? personRefreshTimeout = null,
        IUserManager? users = null)
    {
        if (users is null)
        {
            var usersMock = new Mock<IUserManager>();
            usersMock.Setup(u => u.GetUserById(user.Id)).Returns(user);
            users = usersMock.Object;
        }
        library ??= new Mock<ILibraryManager>().Object;
        dto ??= new Mock<IDtoService>().Object;
        playlists ??= new Mock<IPlaylistManager>().Object;
        var dir = Path.Combine(Path.GetTempPath(), "opal-phase2-" + Guid.NewGuid().ToString("N"));
        tempDirectories.Add(dir);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(dir);
        if (journal is null)
        {
            journal = new ChangeJournal(paths.Object, library, new Mock<IUserDataManager>().Object);
            services.Add(journal);
        }
        var push = new PushNotificationService(paths.Object, library, users, new Mock<IUserDataManager>().Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        services.Add(push);
        return new OpalController(users, library, dto, new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object, new Mock<IUserDataManager>().Object,
            new Mock<ISimilarItemsManager>().Object, playlists, journal, push,
            visualHints: null, playbackHints: null, entityAccess: entityAccess,
            providerManager: providerManager, fileSystem: fileSystem)
        {
            PersonRefreshOnDemandTimeout = personRefreshTimeout ?? TimeSpan.FromSeconds(3),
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
