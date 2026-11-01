using Chroma.Plugin;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities.Movies;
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
        Assert.Equal(page, journal.Read(user, "policy", cursor, 2) with { Ids = page.Ids });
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
    [Fact] public void RetentionExpiresOldCursorAndBoundsDisk()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        for (var i = 0; i < 11002; i++) Add(Guid.NewGuid());
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "policy", cursor, 200));
        Assert.True(File.ReadLines(Path.Combine(directory, "chroma-journal.jsonl")).Count() <= 11000);
    }
    [Fact] public void FolderChangesExpireCursorForAccessReconciliation()
    {
        var cursor = journal.Read(user, "policy", null, 1).Cursor;
        library.Raise(l => l.ItemUpdated += null, library.Object,
            new ItemChangeEventArgs { Item = new MediaBrowser.Controller.Entities.Folder { Id = Guid.NewGuid() } });
        Assert.Throws<CursorExpiredException>(() => journal.Read(user, "policy", cursor, 1));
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
    [Fact] public void EventsOlderThanThirtyDaysExpireCursorAndLeaveDisk()
    {
        var clock = new ManualClock();
        var paths = new Mock<IApplicationPaths>(); paths.SetupGet(p => p.DataPath).Returns(directory);
        using var aged = new ChangeJournal(paths.Object, library.Object, data.Object, clock);
        aged.StartAsync(default).GetAwaiter().GetResult();
        var stale = aged.Read(user, "policy", null, 1).Cursor;
        Add(Guid.NewGuid());
        clock.Now += TimeSpan.FromDays(20);
        var recent = aged.Read(user, "policy", null, 1).Cursor;
        var fresh = Guid.NewGuid(); Add(fresh);
        clock.Now += TimeSpan.FromDays(12);
        Assert.Throws<CursorExpiredException>(() => aged.Read(user, "policy", stale, 200));
        Assert.Equal(new[] { fresh }, aged.Read(user, "policy", recent, 200).Ids);
        Assert.Single(File.ReadLines(Path.Combine(directory, "chroma-journal.jsonl")));
    }
    [Fact] public void ExpiryWaitsForADayOfExpiredEventsBeforeRewriting()
    {
        var clock = new ManualClock();
        var paths = new Mock<IApplicationPaths>(); paths.SetupGet(p => p.DataPath).Returns(directory);
        using var aged = new ChangeJournal(paths.Object, library.Object, data.Object, clock);
        aged.StartAsync(default).GetAwaiter().GetResult();
        var cursor = aged.Read(user, "policy", null, 1).Cursor;
        Add(Guid.NewGuid());
        clock.Now += TimeSpan.FromDays(30.5);
        Assert.Single(aged.Read(user, "policy", cursor, 200).Ids);
    }
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public void Dispose() { journal.Dispose(); Directory.Delete(directory, true); }
}
