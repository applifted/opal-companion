using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Microsoft.Extensions.Hosting;

namespace Opal.Plugin;

public enum ChangeEntryKind
{
    Library = 0,
    Collection = 1,
    Playlist = 2,
}

// One bounded journal for the server, not one catalogue per device or user. No media scanning.
// Restart rotates the epoch because changes while the plugin was stopped cannot be observed.
public sealed class ChangeJournal : IHostedService, IDisposable
{
    private readonly object gate = new();
    private readonly ILibraryManager library;
    private readonly IUserDataManager userData;
    private readonly string path;
    public const string FileName = "opal-journal.jsonl";
    private readonly List<Entry> entries = [];
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private string epoch = Guid.NewGuid().ToString("N");
    private long sequence;
    private bool healthy = true;
    private const int Retention = 10000;
    public record Entry(long Sequence, Guid Item, Guid? User, ChangeEntryKind Kind = ChangeEntryKind.Library);
    public record Position(string Epoch, Guid User, string Policy, long Sequence, long? Upper = null);
    /// `MetadataIds` lists the IDs in `Ids` that had a library event, not only a watch-state change.
    public record Batch(string Cursor, Guid[] Ids, bool HasMore, Guid[] MetadataIds,
        bool CollectionsChanged = false, bool PlaylistsChanged = false);

    public ChangeJournal(IApplicationPaths paths, ILibraryManager library, IUserDataManager userData)
    {
        this.library = library; this.userData = userData;
        path = Path.Combine(paths.DataPath, FileName);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A durable epoch marker also makes missing/corrupt journal recovery explicit.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new { Epoch = epoch }) + "\n");
        }
        catch (IOException) { healthy = false; }
        catch (UnauthorizedAccessException) { healthy = false; }
        library.ItemAdded += Changed; library.ItemUpdated += Changed; library.ItemRemoved += Changed;
        userData.UserDataSaved += UserChanged;
        return Task.CompletedTask;
    }

    private static bool IsLibraryItem(BaseItem item) => item is Movie or Series or Season or Episode;

    // Library/directory folders can alter access to an entire subtree; TV shows, seasons,
    // playlists, collections and music/photo folders must not expire every client's cursor.
    private static bool ExpiresEpoch(BaseItem item) =>
        item is CollectionFolder or AggregateFolder or UserRootFolder or UserView
        || item.GetType() == typeof(Folder);

    private void Changed(object? sender, ItemChangeEventArgs args)
    {
        if (args.Item is null) return;
        if (args.Item is BoxSet)
        {
            Append(args.Item.Id, null, ChangeEntryKind.Collection);
            return;
        }
        if (args.Item is Playlist playlist)
        {
            if (OpalController.IsVideoPlaylist(playlist))
            {
                Append(playlist.Id, null, ChangeEntryKind.Playlist);
            }
            return;
        }
        if (ExpiresEpoch(args.Item))
        {
            lock (gate) { epoch = Guid.NewGuid().ToString("N"); }
            return;
        }
        if (IsLibraryItem(args.Item)) Append(args.Item.Id, null, ChangeEntryKind.Library);
    }
    private void UserChanged(object? sender, UserDataSaveEventArgs args)
    {
        if (args.Item is null || !IsLibraryItem(args.Item)) return;
        Append(args.Item.Id, args.UserId, ChangeEntryKind.Library);
        if (args.Item is Episode episode)
        {
            if (episode.SeasonId != Guid.Empty) Append(episode.SeasonId, args.UserId, ChangeEntryKind.Library);
            if (episode.SeriesId != Guid.Empty) Append(episode.SeriesId, args.UserId, ChangeEntryKind.Library);
        }
    }
    private void Append(Guid item, Guid? user, ChangeEntryKind kind = ChangeEntryKind.Library)
    {
        lock (gate)
        {
            try
            {
                var entry = new Entry(++sequence, item, user, kind);
                File.AppendAllText(path, JsonSerializer.Serialize(entry) + "\n");
                entries.Add(entry);
                if (entries.Count > Retention + 1000)
                {
                    entries.RemoveRange(0, entries.Count - Retention);
                    var temp = path + ".tmp";
                    File.WriteAllLines(temp, entries.Select(e => JsonSerializer.Serialize(e)));
                    File.Move(temp, path, true);
                }
            }
            catch (IOException) { healthy = false; } // Never break Jellyfin's library event dispatch.
            catch (UnauthorizedAccessException) { healthy = false; }
        }
    }

    public Batch Read(Guid user, string policy, string? cursor, int limit)
    {
        lock (gate)
        {
            if (!healthy) throw new IOException("Journal unavailable");
            var position = cursor is null ? new Position(epoch, user, policy, sequence) : Decode(cursor);
            if (position.Epoch != epoch || position.User != user || position.Policy != policy
                || position.Sequence > sequence || position.Sequence < (entries.FirstOrDefault()?.Sequence ?? sequence) - 1)
                throw new CursorExpiredException();
            var upper = position.Upper ?? sequence;
            var page = entries.Where(e => e.Sequence > position.Sequence && e.Sequence <= upper).Take(Math.Clamp(limit, 1, 200)).ToArray();
            var end = page.LastOrDefault()?.Sequence ?? upper;
            var visible = page.Where(e => e.User is null || e.User == user).ToArray();
            var libraryEntries = visible.Where(e => e.Kind == ChangeEntryKind.Library).ToArray();
            return new Batch(Encode(new(epoch, user, policy, end, end < upper ? upper : null)),
                libraryEntries.Select(e => e.Item).Distinct().ToArray(), end < upper,
                libraryEntries.Where(e => e.User is null).Select(e => e.Item).Distinct().ToArray(),
                visible.Any(e => e.Kind == ChangeEntryKind.Collection),
                visible.Any(e => e.Kind == ChangeEntryKind.Playlist));
        }
    }
    private string Encode(Position position)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(position);
        return Convert.ToBase64String(bytes) + "." + Convert.ToBase64String(HMACSHA256.HashData(key, bytes));
    }
    private Position Decode(string cursor)
    {
        try
        {
            if (cursor.Length > 4096) throw new CursorExpiredException();
            var parts = cursor.Split('.');
            if (parts.Length != 2) throw new CursorExpiredException();
            var bytes = Convert.FromBase64String(parts[0]);
            if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, bytes), Convert.FromBase64String(parts[1])))
                throw new CursorExpiredException();
            return JsonSerializer.Deserialize<Position>(bytes) ?? throw new CursorExpiredException();
        }
        catch (Exception e) when (e is FormatException or JsonException) { throw new CursorExpiredException(); }
    }
    public Task StopAsync(CancellationToken cancellationToken) { Dispose(); return Task.CompletedTask; }
    public void Dispose()
    {
        library.ItemAdded -= Changed; library.ItemUpdated -= Changed; library.ItemRemoved -= Changed;
        userData.UserDataSaved -= UserChanged;
    }
}
public sealed class CursorExpiredException : Exception;
