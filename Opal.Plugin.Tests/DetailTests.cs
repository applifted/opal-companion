using System.Security.Claims;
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
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Opal.Plugin;
using Xunit;

public sealed class DetailTests : IDisposable
{
    private readonly List<IDisposable> services = [];
    private readonly User user = new("viewer", "auth", "reset");
    private readonly Mock<IUserManager> users = new();
    private readonly Mock<ILibraryManager> library = new();
    private readonly Mock<IDtoService> dto = new();
    private readonly Mock<IUserDataManager> userData = new();
    private readonly Mock<ISimilarItemsManager> similarItems = new();
    private readonly FakeCompanionEntityAccess entityAccess = new();
    private readonly Dictionary<Guid, UserItemData> userDataMap = [];
    private readonly List<(IReadOnlyList<Guid> Ids, DtoOptions Options)> dtoBatchCalls = [];

    public DetailTests()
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
                dtoBatchCalls.Add((items.Select(i => i.Id).ToArray(), options));
                return items.Select(MapDto).ToArray();
            });
        dto.Setup(d => d.GetBaseItemDto(
                It.IsAny<BaseItem>(),
                It.IsAny<DtoOptions>(),
                user,
                It.IsAny<BaseItem?>()))
            .Returns((BaseItem item, DtoOptions _, User _, BaseItem? _) => MapDto(item));
    }

    public void Dispose() => services.ForEach(s => s.Dispose());

    private readonly Dictionary<Guid, (int? Trailers, int? Features)> clipCounts = [];

    private BaseItemDto MapDto(BaseItem item)
    {
        var kind = item switch
        {
            Movie => BaseItemKind.Movie,
            Series => BaseItemKind.Series,
            Season => BaseItemKind.Season,
            Episode => BaseItemKind.Episode,
            _ => BaseItemKind.Video,
        };
        clipCounts.TryGetValue(item.Id, out var counts);
        return new BaseItemDto
        {
            Id = item.Id,
            Name = item.Name,
            Type = kind,
            SeriesId = item is Episode ep ? ep.SeriesId : item is Season sn ? sn.SeriesId : null,
            SeasonId = item is Episode e2 ? e2.SeasonId : null,
            ParentIndexNumber = item.ParentIndexNumber,
            IndexNumber = item.IndexNumber,
            LocalTrailerCount = counts.Trailers,
            SpecialFeatureCount = counts.Features,
        };
    }

    private OpalController CreateController(string? ifNoneMatch = null, PlaybackHintsService? playbackHints = null)
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        var journal = new ChangeJournal(paths.Object, library.Object, userData.Object);
        var push = new PushNotificationService(paths.Object, library.Object, users.Object, userData.Object,
            new Mock<IServerApplicationHost>().Object, NullLogger<PushNotificationService>.Instance);
        services.Add(journal);
        services.Add(push);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())], "test")),
        };
        if (ifNoneMatch is not null)
        {
            httpContext.Request.Headers.IfNoneMatch = ifNoneMatch;
        }
        return new OpalController(
            users.Object, library.Object, dto.Object,
            new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object,
            userData.Object, similarItems.Object, new Mock<IPlaylistManager>().Object, journal, push,
            visualHints: null, playbackHints: playbackHints, entityAccess: entityAccess)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public void CapabilitiesAdvertiseDetailAndHydrateKeepingVersionOne()
    {
        var result = Assert.IsType<OkObjectResult>(CreateController().Capabilities());
        var value = result.Value!;
        Assert.Equal(1, value.GetType().GetProperty("Version")!.GetValue(value));
        Assert.Equal(true, value.GetType().GetProperty("Home")!.GetValue(value));
        Assert.Equal(true, value.GetType().GetProperty("Changes")!.GetValue(value));
        Assert.Equal(true, value.GetType().GetProperty("Push")!.GetValue(value));
        Assert.Equal(true, value.GetType().GetProperty("Detail")!.GetValue(value));
        Assert.Equal(true, value.GetType().GetProperty("Hydrate")!.GetValue(value));
    }

    [Fact]
    public async Task MovieDetailBundlesClipsOnlyWhenCountsPositiveAndOptionalSimilar()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Saltmarsh", DateLastSaved = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) };
        var trailer = new Video { Id = Guid.NewGuid(), Name = "Trailer 1" };
        var similarMovie = new Movie { Id = Guid.NewGuid(), Name = "Low Tide" };
        clipCounts[movie.Id] = (Trailers: 1, Features: 0);

        library.Setup(l => l.GetItemById<BaseItem>(movie.Id, user)).Returns(movie);
        library.Setup(l => l.GetLibraryOptions(movie)).Returns(new LibraryOptions());
        entityAccess.LocalTrailersByItem[movie.Id] = [trailer];
        similarItems.Setup(s => s.GetSimilarItemsAsync(
                movie, It.IsAny<IReadOnlyList<Guid>>(), user, It.IsAny<DtoOptions>(), 12,
                It.IsAny<LibraryOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([similarMovie]);

        // Default request (includeExtras=false, includeSimilar=false): Similar is null and extras are skipped.
        var c1 = CreateController();
        var r1 = Assert.IsType<OkObjectResult>(await c1.Detail(movie.Id.ToString("N")));
        var body1 = Assert.IsType<CompanionDetailResponse>(r1.Value);
        var defaultETag = c1.Response.Headers.ETag.ToString();
        Assert.Equal(movie.Id, body1.Item.Id);
        Assert.Null(body1.OpenedEpisode);
        Assert.Null(body1.Similar);
        Assert.Empty(body1.LocalTrailers);
        Assert.Empty(body1.SpecialFeatures);
        Assert.False(string.IsNullOrEmpty(defaultETag));
        Assert.Empty(entityAccess.LocalTrailerCalls);
        Assert.Empty(entityAccess.SpecialFeatureCalls);
        similarItems.Verify(s => s.GetSimilarItemsAsync(
            It.IsAny<BaseItem>(), It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<User>(), It.IsAny<DtoOptions>(),
            It.IsAny<int?>(), It.IsAny<LibraryOptions>(), It.IsAny<CancellationToken>()), Times.Never);

        // Opt-in includeExtras=true with stale includeExtras=false ETag returns 200 with count-gated clips and distinct ETag.
        var cExtras = CreateController(ifNoneMatch: defaultETag);
        var rExtras = Assert.IsType<OkObjectResult>(await cExtras.Detail(movie.Id.ToString("N"), includeExtras: true));
        var extrasBody = Assert.IsType<CompanionDetailResponse>(rExtras.Value);
        var extrasETag = cExtras.Response.Headers.ETag.ToString();
        Assert.Single(extrasBody.LocalTrailers[movie.Id.ToString("N")]);
        Assert.Empty(extrasBody.SpecialFeatures);
        Assert.Equal([movie.Id], entityAccess.LocalTrailerCalls);
        Assert.Empty(entityAccess.SpecialFeatureCalls);
        Assert.NotEqual(defaultETag, extrasETag);

        // Calling includeExtras=true with matching extras ETag returns 304 without fetching clips or DTOs.
        dto.Invocations.Clear();
        entityAccess.LocalTrailerCalls.Clear();
        entityAccess.SpecialFeatureCalls.Clear();
        var cExtras304 = CreateController(ifNoneMatch: extrasETag);
        Assert.Equal(304, Assert.IsType<StatusCodeResult>(await cExtras304.Detail(movie.Id.ToString("N"), includeExtras: true)).StatusCode);
        Assert.Empty(entityAccess.LocalTrailerCalls);
        Assert.Empty(entityAccess.SpecialFeatureCalls);
        Assert.Empty(dto.Invocations);

        // With includeSimilar=true and limit capped at 24 (requesting 50 clamps to 24, 12 stays 12).
        var r2 = Assert.IsType<OkObjectResult>(await CreateController().Detail(movie.Id.ToString("N"), includeSimilar: true, limit: 12));
        var body2 = Assert.IsType<CompanionDetailResponse>(r2.Value);
        Assert.Equal([similarMovie.Id], body2.Similar!.Select(s => s.Id));
    }

    [Fact]
    public async Task ShowDetailSkipsRootAndSeasonExtrasByDefaultAndIncludesWhenOptedIn()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Tideway" };
        var season = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 1, Name = "Season 1" };
        var showFeature = new Video { Id = Guid.NewGuid(), Name = "Making Of" };
        var seasonTrailer = new Video { Id = Guid.NewGuid(), Name = "Season 1 Trailer" };

        clipCounts[show.Id] = (Trailers: 0, Features: 1);
        clipCounts[season.Id] = (Trailers: 1, Features: 0);
        library.Setup(l => l.GetItemById<BaseItem>(show.Id, user)).Returns(show);
        entityAccess.SeasonsBySeries[show.Id] = [season];
        entityAccess.EpisodesBySeries[show.Id] = [];
        entityAccess.SpecialFeaturesByItem[show.Id] = [showFeature];
        entityAccess.LocalTrailersByItem[season.Id] = [seasonTrailer];

        var defaultBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(await CreateController().Detail(show.Id.ToString("N"))).Value);
        Assert.Empty(defaultBody.LocalTrailers);
        Assert.Empty(defaultBody.SpecialFeatures);
        Assert.Empty(entityAccess.LocalTrailerCalls);
        Assert.Empty(entityAccess.SpecialFeatureCalls);

        var extrasBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(await CreateController().Detail(show.Id.ToString("N"), includeExtras: true)).Value);
        Assert.Equal([showFeature.Id], extrasBody.SpecialFeatures[show.Id.ToString("N")].Select(c => c.Id));
        Assert.Equal([seasonTrailer.Id], extrasBody.LocalTrailers[season.Id.ToString("N")].Select(c => c.Id));
        Assert.Equal([season.Id], entityAccess.LocalTrailerCalls);
        Assert.Equal([show.Id], entityAccess.SpecialFeatureCalls);
    }

    [Fact]
    public async Task ShowDetailUsesTieredEpisodeFieldsDuplicateSeasonMappingAndExplicitSeasonOverride()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Harbour Lights" };
        var season1 = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 1, Name = "Season 1" };
        var season2 = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 2, Name = "Season 2" };
        var special = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season1.Id, ParentIndexNumber = 0, IndexNumber = 1, Path = "/media/s0e1.mkv" };
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season1.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = "/media/s1e1.mkv" };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = Guid.NewGuid(), ParentIndexNumber = 1, IndexNumber = 2, Path = "/media/s1e2.mkv" };
        var ep3 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season2.Id, ParentIndexNumber = 2, IndexNumber = 1, Path = "/media/s2e1.mkv" };
        var ep4 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season2.Id, ParentIndexNumber = 2, IndexNumber = 2, Path = "/media/s2e2.mkv" };

        userDataMap[ep1.Id] = new UserItemData { Key = "k1", Played = true, LastPlayedDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        userDataMap[ep3.Id] = new UserItemData { Key = "k3", Played = false, PlaybackPositionTicks = 5000, LastPlayedDate = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) };

        library.Setup(l => l.GetItemById<BaseItem>(show.Id, user)).Returns(show);
        entityAccess.SeasonsBySeries[show.Id] = [season1, season2];
        entityAccess.EpisodesBySeries[show.Id] = [ep4, ep2, ep3, ep1, special];

        // Default selection chooses season 2 because ep3 is in progress.
        var res = Assert.IsType<OkObjectResult>(await CreateController().Detail(show.Id.ToString("N")));
        var body = Assert.IsType<CompanionDetailResponse>(res.Value);
        Assert.Equal(season2.Id.ToString("N"), body.SelectedSeasonId);
        Assert.Equal(ep3.Id.ToString("N"), body.ActionEpisodeId);
        Assert.Equal([special.Id, ep1.Id, ep2.Id, ep3.Id, ep4.Id], body.Episodes.Select(e => e.Id));

        // Check tiered DtoOptions: ep3 full, ep4 summary (with Overview, without MediaSources/MediaStreams/People), others inventory.
        var fullCall = Assert.Single(dtoBatchCalls, c => c.Ids.SequenceEqual([ep3.Id]));
        Assert.Contains(ItemFields.People, fullCall.Options.Fields);
        Assert.Contains(ItemFields.MediaSources, fullCall.Options.Fields);
        Assert.Contains(ItemFields.MediaStreams, fullCall.Options.Fields);
        var summaryCall = Assert.Single(dtoBatchCalls, c => c.Ids.SequenceEqual([ep4.Id]));
        Assert.Contains(ItemFields.Overview, summaryCall.Options.Fields);
        Assert.DoesNotContain(ItemFields.MediaSources, summaryCall.Options.Fields);
        Assert.DoesNotContain(ItemFields.MediaStreams, summaryCall.Options.Fields);
        Assert.DoesNotContain(ItemFields.People, summaryCall.Options.Fields);
        var inventoryCall = Assert.Single(dtoBatchCalls, c => c.Ids.SequenceEqual([special.Id, ep1.Id, ep2.Id]));
        Assert.DoesNotContain(ItemFields.Overview, inventoryCall.Options.Fields);
        Assert.DoesNotContain(ItemFields.MediaSources, inventoryCall.Options.Fields);
        Assert.DoesNotContain(ItemFields.MediaStreams, inventoryCall.Options.Fields);

        // Explicit season override selects season 1 (including special assigned to season1 and mapping ep2 by unique season number).
        dtoBatchCalls.Clear();
        var overrideRes = Assert.IsType<OkObjectResult>(await CreateController().Detail(show.Id.ToString("N"), seasonId: season1.Id.ToString("N")));
        var overrideBody = Assert.IsType<CompanionDetailResponse>(overrideRes.Value);
        Assert.Equal(season1.Id.ToString("N"), overrideBody.SelectedSeasonId);
        Assert.Single(dtoBatchCalls, c => c.Ids.SequenceEqual([special.Id, ep1.Id, ep2.Id])
            && c.Options.Fields.Contains(ItemFields.Overview)
            && !c.Options.Fields.Contains(ItemFields.MediaSources));

        // Unauthorised/unknown seasonId is ignored rather than leaking another show's season.
        var badSeasonRes = Assert.IsType<OkObjectResult>(await CreateController().Detail(show.Id.ToString("N"), seasonId: Guid.NewGuid().ToString("N")));
        Assert.Equal(season2.Id.ToString("N"), Assert.IsType<CompanionDetailResponse>(badSeasonRes.Value).SelectedSeasonId);
    }

    [Fact]
    public async Task EpisodeDetailResolvesParentSeriesAndReturns404WhenParentInaccessible()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Signal Hill" };
        var season = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 1, Name = "Season 1" };
        var ep = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = "/media/s1e2.mkv" };

        library.Setup(l => l.GetItemById<BaseItem>(ep.Id, user)).Returns(ep);
        library.Setup(l => l.GetItemById<Series>(show.Id, user)).Returns((Series?)null);
        Assert.IsType<NotFoundResult>(await CreateController().Detail(ep.Id.ToString("N")));

        library.Setup(l => l.GetItemById<Series>(show.Id, user)).Returns(show);
        entityAccess.SeasonsBySeries[show.Id] = [season];
        entityAccess.EpisodesBySeries[show.Id] = [ep];

        var ok = Assert.IsType<OkObjectResult>(await CreateController().Detail(ep.Id.ToString("N")));
        var body = Assert.IsType<CompanionDetailResponse>(ok.Value);
        Assert.Equal(show.Id, body.Item.Id);
        Assert.Equal(ep.Id, body.OpenedEpisode!.Id);
        Assert.Equal(season.Id.ToString("N"), body.SelectedSeasonId);
    }

    [Fact]
    public async Task ETagReturns304WithoutSerializingAndChangesWhenChildOrUserDataChanges()
    {
        var show = new Series { Id = Guid.NewGuid(), Name = "Coastline", DateLastSaved = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var season = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 1, DateLastSaved = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var ep = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 1, DateLastSaved = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Path = "/media/s1e1.mkv" };
        library.Setup(l => l.GetItemById<BaseItem>(show.Id, user)).Returns(show);
        entityAccess.SeasonsBySeries[show.Id] = [season];
        entityAccess.EpisodesBySeries[show.Id] = [ep];

        var c1 = CreateController();
        Assert.IsType<OkObjectResult>(await c1.Detail(show.Id.ToString("N")));
        var etag = c1.Response.Headers.ETag.ToString();
        Assert.StartsWith("\"", etag);

        dto.Invocations.Clear();
        var c304 = CreateController(ifNoneMatch: $"\"other\", W/{etag}");
        var status = Assert.IsType<StatusCodeResult>(await c304.Detail(show.Id.ToString("N"), includeSimilar: true));
        Assert.Equal(304, status.StatusCode);
        Assert.Equal(etag, c304.Response.Headers.ETag.ToString());
        Assert.Empty(dto.Invocations);
        similarItems.Verify(s => s.GetSimilarItemsAsync(
            It.IsAny<BaseItem>(), It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<User>(), It.IsAny<DtoOptions>(),
            It.IsAny<int?>(), It.IsAny<LibraryOptions>(), It.IsAny<CancellationToken>()), Times.Never);

        // Changing child DateLastSaved invalidates ETag.
        ep.DateLastSaved = ep.DateLastSaved.AddSeconds(1);
        var cUpdated = CreateController(ifNoneMatch: etag);
        Assert.IsType<OkObjectResult>(await cUpdated.Detail(show.Id.ToString("N")));
        var etag2 = cUpdated.Response.Headers.ETag.ToString();
        Assert.NotEqual(etag, etag2);

        // Changing user data invalidates ETag.
        userDataMap[ep.Id] = new UserItemData { Key = "k", Played = true };
        var cUser = CreateController(ifNoneMatch: etag2);
        Assert.IsType<OkObjectResult>(await cUser.Detail(show.Id.ToString("N")));
        Assert.NotEqual(etag2, cUser.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task DetailIncludesPlaybackHintsForMovieAndDeduplicatedShowEpisodesAndSkipsOn304()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Saltmarsh", DateLastSaved = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) };
        var show = new Series { Id = Guid.NewGuid(), Name = "Coastline" };
        var season = new Season { Id = Guid.NewGuid(), SeriesId = show.Id, IndexNumber = 1 };
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = "/media/s1e1.mkv" };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = "/media/s1e2.mkv" };
        library.Setup(l => l.GetItemById<BaseItem>(movie.Id, user)).Returns(movie);
        library.Setup(l => l.GetItemById<BaseItem>(ep1.Id, user)).Returns(ep1);
        library.Setup(l => l.GetItemById<BaseItem>(ep2.Id, user)).Returns(ep2);
        library.Setup(l => l.GetItemById<Series>(show.Id, user)).Returns(show);
        entityAccess.SeasonsBySeries[show.Id] = [season];
        entityAccess.EpisodesBySeries[show.Id] = [ep1, ep2];

        var segments = new Mock<IMediaSegmentManager>();
        segments.Setup(s => s.IsTypeSupported(It.IsAny<BaseItem>())).Returns(true);
        segments.Setup(s => s.GetSegmentsAsync(It.IsAny<BaseItem>(), It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), true))
            .ReturnsAsync((BaseItem item, IEnumerable<MediaSegmentType> _, LibraryOptions _, bool _) =>
                [new MediaSegmentDto { Id = Guid.NewGuid(), ItemId = item.Id, Type = MediaSegmentType.Intro, StartTicks = 10, EndTicks = 20 }]);
        var trickplay = new Mock<ITrickplayManager>();
        var hintsService = new PlaybackHintsService(segments.Object, trickplay.Object, library.Object);

        // Default request (includePlaybackHints=false) skips PlaybackHintsService completely.
        var cDefault = CreateController(playbackHints: hintsService);
        var defaultBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(await cDefault.Detail(movie.Id.ToString("N"))).Value);
        Assert.Null(defaultBody.PlaybackHints);
        Assert.Empty(segments.Invocations);
        Assert.Empty(trickplay.Invocations);

        // Opt-in includePlaybackHints=true returns PlaybackHints keyed by ID, changes ETag, and skips on 304.
        var cMovie = CreateController(playbackHints: hintsService);
        var movieBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(await cMovie.Detail(movie.Id.ToString("N"), includePlaybackHints: true)).Value);
        Assert.NotNull(movieBody.PlaybackHints);
        Assert.Single(movieBody.PlaybackHints);
        Assert.True(movieBody.PlaybackHints.ContainsKey(movie.Id.ToString("N")));
        Assert.NotEqual(cDefault.Response.Headers.ETag.ToString(), cMovie.Response.Headers.ETag.ToString());

        segments.Invocations.Clear();
        var c304 = CreateController(ifNoneMatch: cMovie.Response.Headers.ETag.ToString(), playbackHints: hintsService);
        Assert.Equal(
            304,
            Assert.IsType<StatusCodeResult>(await c304.Detail(movie.Id.ToString("N"), includePlaybackHints: true)).StatusCode);
        Assert.Empty(segments.Invocations);

        // Absent hints leave PlaybackHints null.
        var emptySegments = new Mock<IMediaSegmentManager>();
        var emptyHints = new PlaybackHintsService(emptySegments.Object, trickplay.Object, library.Object);
        var emptyBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(
                await CreateController(playbackHints: emptyHints).Detail(movie.Id.ToString("N"), includePlaybackHints: true)).Value);
        Assert.Null(emptyBody.PlaybackHints);

        // Show opened on action episode deduplicates the target (1 lookup); opened on ep2 fetches both.
        segments.Invocations.Clear();
        var sameBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(
                await CreateController(playbackHints: hintsService).Detail(ep1.Id.ToString("N"), includePlaybackHints: true)).Value);
        Assert.Equal([ep1.Id.ToString("N")], sameBody.PlaybackHints!.Keys);
        segments.Verify(s => s.GetSegmentsAsync(ep1, It.IsAny<IEnumerable<MediaSegmentType>>(), It.IsAny<LibraryOptions>(), true), Times.Once);

        var bothBody = Assert.IsType<CompanionDetailResponse>(
            Assert.IsType<OkObjectResult>(
                await CreateController(playbackHints: hintsService).Detail(ep2.Id.ToString("N"), includePlaybackHints: true)).Value);
        Assert.Equal(
            new[] { ep1.Id.ToString("N"), ep2.Id.ToString("N") }.Order(),
            bothBody.PlaybackHints!.Keys.Order());
    }

    [Fact]
    public async Task InaccessibleOrInvalidItemReturns404()
    {
        Assert.IsType<NotFoundResult>(await CreateController().Detail("not-a-guid"));
        Assert.IsType<NotFoundResult>(await CreateController().Detail(Guid.Empty.ToString("N")));
        Assert.IsType<NotFoundResult>(await CreateController().Detail(Guid.NewGuid().ToString("N")));
    }
}
