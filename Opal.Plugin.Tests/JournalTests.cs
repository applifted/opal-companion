using Opal.Plugin;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Playlists;
using Moq;
using Xunit;

public sealed class JournalTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly Mock<ILibraryManager> library = new();
    private readonly Mock<IUserDataManager> data = new();
    private readonly ChangeJournal journal;
    private readonly Guid user = Guid.NewGuid();
    public JournalTests()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(directory);
        journal = new ChangeJournal(paths.Object, library.Object, data.Object);
        journal.StartAsync(default).GetAwaiter().GetResult();
    }
    private void Add(Guid id) => library.Raise(l => l.ItemAdded += null, library.Object,
        new ItemChangeEventArgs { Item = new Movie { Id = id } });

    [Fact] public void PagesReplayAndCoalesceWithoutSkippingChanges()
    {
        var cursor = journal.Read(user, "policy", null, 2).Cursor;
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        Add(first); Add(first); Add(second);
        var page = journal.Read(user, "policy", cursor, 2);
        Assert.Equal(new[] { first }, page.Ids); Assert.True(page.HasMore);
        Assert.Equal(page, journal.Read(user, "policy", cursor, 2) with { Ids = page.Ids, MetadataIds = page.MetadataIds });
        var last = journal.Read(user, "policy", page.Cursor, 2);
        Assert.Equal(new[] { second }, last.Ids); Assert.False(last.HasMore);
        Assert.Empty(journal.Read(user, "policy", last.Cursor, 2).Ids);
    }
    [Fact] public void CursorCannotCrossUsersPoliciesOrBeForged()
    {
        var cursor = journal.Read(user, "policy", null, 2).Cursor;
        Assert.Throws<CursorExpiredException>(() => journal.Read(Guid.NewGuid(), "policy", cursor, 2));
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "restricted", cursor, 2));
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "policy", cursor + "bad", 2));
    }
    [Fact] public void OtherUsersWatchEventsAdvanceCursorWithoutExposingItems()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs {
            UserId = Guid.NewGuid(), Item = new Movie { Id = Guid.NewGuid() } });
        var page = journal.Read(user, "policy", cursor, 1);
        Assert.Empty(page.Ids); Assert.NotEqual(cursor, page.Cursor);
    }
    [Fact] public void BatchSeparatesMetadataChangesFromWatchStateChanges()
    {
        var cursor = journal.Read(user, "policy", null, 10).Cursor;
        var edited = Guid.NewGuid(); var watched = Guid.NewGuid();
        Add(edited);
        data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { UserId = user, Item = new Movie { Id = watched } });
        data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { UserId = user, Item = new Movie { Id = edited } });
        var page = journal.Read(user, "policy", cursor, 10);
        Assert.Equal(new[] { edited, watched }, page.Ids);
        Assert.Equal(new[] { edited }, page.MetadataIds);
    }
    [Fact] public void RetentionExpiresOldCursorAndBoundsDisk()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        for (var i = 0; i < 11002; i++) Add(Guid.NewGuid());
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "policy", cursor, 200));
        Assert.True(File.ReadLines(Path.Combine(directory, "opal-journal.jsonl")).Count() <= 11000);
    }
    [Fact] public void FolderChangesExpireCursorForAccessReconciliation()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new Folder { Id = Guid.NewGuid() } });
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "policy", cursor, 1));

        var collectionCursor = journal.Read(user, "policy", null, 1).Cursor;
        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new CollectionFolder { Id = Guid.NewGuid() } });
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "policy", collectionCursor, 1));
    }
    [Fact] public void SeriesAndSeasonEventsRecordChangesWithoutExpiringCursor()
    {
        var cursor = journal.Read(user, "policy", null, 10).Cursor;
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new Series { Id = seriesId } });
        library.Raise(l => l.ItemAdded += null, library.Object,
            new ItemChangeEventArgs { Item = new Season { Id = seasonId } });

        var page = journal.Read(user, "policy", cursor, 10);
        Assert.Equal(new[] { seriesId, seasonId }, page.Ids);
        Assert.Equal(new[] { seriesId, seasonId }, page.MetadataIds);
    }
    [Fact] public void NonLibraryItemsAreIgnoredWithoutExpiringCursorOrPollutingBatches()
    {
        var cursor = journal.Read(user, "policy", null, 10).Cursor;
        library.Raise(l => l.ItemAdded += null, library.Object,
            new ItemChangeEventArgs { Item = new Person { Id = Guid.NewGuid() } });
        library.Raise(l => l.ItemAdded += null, library.Object,
            new ItemChangeEventArgs { Item = new Audio { Id = Guid.NewGuid() } });
        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new MusicAlbum { Id = Guid.NewGuid() } });
        data.Raise(d => d.UserDataSaved += null,
            new UserDataSaveEventArgs { UserId = user, Item = new Audio { Id = Guid.NewGuid() } });

        var movieId = Guid.NewGuid();
        Add(movieId);

        var page = journal.Read(user, "policy", cursor, 10);
        Assert.Equal(new[] { movieId }, page.Ids);
        Assert.Equal(new[] { movieId }, page.MetadataIds);
        Assert.False(page.CollectionsChanged);
        Assert.False(page.PlaylistsChanged);
    }
    [Fact] public void BoxSetAndPlaylistEventsSignalFlagsWithoutExpiringCursorOrPollutingItemIds()
    {
        var cursor = journal.Read(user, "policy", null, 10).Cursor;
        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new BoxSet { Id = Guid.NewGuid() } });
        var collectionsPage = journal.Read(user, "policy", cursor, 10);
        Assert.Empty(collectionsPage.Ids);
        Assert.Empty(collectionsPage.MetadataIds);
        Assert.True(collectionsPage.CollectionsChanged);
        Assert.False(collectionsPage.PlaylistsChanged);

        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new Playlist { Id = Guid.NewGuid() } });
        var playlistsPage = journal.Read(user, "policy", collectionsPage.Cursor, 10);
        Assert.Empty(playlistsPage.Ids);
        Assert.Empty(playlistsPage.MetadataIds);
        Assert.False(playlistsPage.CollectionsChanged);
        Assert.True(playlistsPage.PlaylistsChanged);

        var idlePage = journal.Read(user, "policy", playlistsPage.Cursor, 10);
        Assert.False(idlePage.CollectionsChanged);
        Assert.False(idlePage.PlaylistsChanged);
    }
    [Fact] public void NonVideoPlaylistEventsDoNotSignalPlaylistsChangedOrExpireCursor()
    {
        var cursor = journal.Read(user, "policy", null, 10).Cursor;
        foreach (var mediaType in new[] { MediaType.Audio, MediaType.Photo, MediaType.Book })
        {
            var nonVideo = new Playlist { Id = Guid.NewGuid() };
            nonVideo.SetMediaType(mediaType);
            library.Raise(l => l.ItemUpdated += null, library.Object,
                new ItemChangeEventArgs { Item = nonVideo });
        }

        var ignoredPage = journal.Read(user, "policy", cursor, 10);
        Assert.Empty(ignoredPage.Ids);
        Assert.Empty(ignoredPage.MetadataIds);
        Assert.False(ignoredPage.CollectionsChanged);
        Assert.False(ignoredPage.PlaylistsChanged);

        foreach (var mediaType in new[] { MediaType.Video, MediaType.Unknown })
        {
            var video = new Playlist { Id = Guid.NewGuid() };
            video.SetMediaType(mediaType);
            library.Raise(l => l.ItemUpdated += null, library.Object,
                new ItemChangeEventArgs { Item = video });
            var page = journal.Read(user, "policy", ignoredPage.Cursor, 10);
            Assert.Empty(page.Ids);
            Assert.True(page.PlaylistsChanged);
            ignoredPage = page;
        }
    }
    [Fact] public void BatchUpperBoundExcludesNewEventsUntilNextPoll()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        Add(Guid.NewGuid()); Add(Guid.NewGuid());
        var first = journal.Read(user, "policy", cursor, 1);
        var later = Guid.NewGuid(); Add(later);
        var last = journal.Read(user, "policy", first.Cursor, 1);
        Assert.False(last.HasMore);
        Assert.Equal(new[] { later }, journal.Read(user, "policy", last.Cursor, 1).Ids);
    }
    [Fact] public void RestartRequiresBaselineInsteadOfMissingOfflineChanges()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        var paths = new Mock<IApplicationPaths>(); paths.SetupGet(p => p.DataPath).Returns(directory);
        using var restarted = new ChangeJournal(paths.Object, library.Object, data.Object);
        Assert.Throws<CursorExpiredException>(() => restarted.Read(user, "policy", cursor, 1));
    }
    public void Dispose() { journal.Dispose(); Directory.Delete(directory, true); }
}
