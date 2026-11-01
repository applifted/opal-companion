using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;

namespace Chroma.Plugin;

// One bounded journal for the server, not one catalogue per device or user. No media scanning.
// Restart rotates the epoch because changes while the plugin was stopped cannot be observed.
public sealed class ChangeJournal : IHostedService, IDisposable
{
    private readonly object gate = new();
    private readonly ILibraryManager library;
    private readonly IUserDataManager userData;
    private readonly string path;
    private readonly List<Entry> entries = [];
    private readonly TimeProvider clock;
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private string epoch = Guid.NewGuid().ToString("N");
    private long sequence;
    private long floor; // Last discarded sequence; older cursors must reconcile.
    private bool healthy = true;
    private const int Retention = 10000;
    // Clients away longer than this reconcile once instead of replaying a month of events.
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    // Age compaction waits for a day of expired events, so the file is rewritten at most daily.
    private static readonly TimeSpan AgeSlack = TimeSpan.FromDays(1);
    public record Entry(long Sequence, Guid Item, Guid? User, DateTimeOffset At);
    public record Position(string Epoch, Guid User, string Policy, long Sequence, long? Upper = null);
    public record Batch(string Cursor, Guid[] Ids, bool HasMore);

    public ChangeJournal(IApplicationPaths paths, ILibraryManager library, IUserDataManager userData, TimeProvider? clock = null)
    {
        this.library = library; this.userData = userData; this.clock = clock ?? TimeProvider.System;
        path = Path.Combine(paths.DataPath, "chroma-journal.jsonl");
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

    private void Changed(object? sender, ItemChangeEventArgs args)
    {
        // Folder metadata can alter access to an entire subtree; do not enumerate that subtree.
        if (args.Item.IsFolder) { lock (gate) { epoch = Guid.NewGuid().ToString("N"); } }
        Append(args.Item.Id, null);
    }
    private void UserChanged(object? sender, UserDataSaveEventArgs args)
    {
        Append(args.Item.Id, args.UserId);
        if (args.Item is Episode episode)
        {
            if (episode.SeasonId != Guid.Empty) Append(episode.SeasonId, args.UserId);
            if (episode.SeriesId != Guid.Empty) Append(episode.SeriesId, args.UserId);
        }
    }
    private void Append(Guid item, Guid? user)
    {
        lock (gate)
        {
            try
            {
                var entry = new Entry(++sequence, item, user, clock.GetUtcNow());
                File.AppendAllText(path, JsonSerializer.Serialize(entry) + "\n");
                entries.Add(entry);
                Compact();
            }
            catch (IOException) { healthy = false; } // Never break Jellyfin's library event dispatch.
            catch (UnauthorizedAccessException) { healthy = false; }
        }
    }

    // Caller holds the gate. Bounds the journal by count and by age; no timers, so it runs on use.
    private void Compact()
    {
        var now = clock.GetUtcNow();
        if (entries.Count <= Retention + 1000 && (entries.Count == 0 || now - entries[0].At <= MaxAge + AgeSlack)) return;
        var drop = Math.Max(0, entries.Count - Retention);
        while (drop < entries.Count && now - entries[drop].At > MaxAge) drop++;
        if (drop == 0) return;
        floor = entries[drop - 1].Sequence;
        entries.RemoveRange(0, drop);
        var temp = path + ".tmp";
        File.WriteAllLines(temp, entries.Select(e => JsonSerializer.Serialize(e)));
        File.Move(temp, path, true);
    }

    public Batch Read(Guid user, string policy, string? cursor, int limit)
    {
        lock (gate)
        {
            if (!healthy) throw new IOException("Journal unavailable");
            try { Compact(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { healthy = false; throw new IOException("Journal unavailable"); }
            var position = cursor is null ? new Position(epoch, user, policy, sequence) : Decode(cursor);
            if (position.Epoch != epoch || position.User != user || position.Policy != policy
                || position.Sequence > sequence || position.Sequence < floor)
                throw new CursorExpiredException();
            var upper = position.Upper ?? sequence;
            var page = entries.Where(e => e.Sequence > position.Sequence && e.Sequence <= upper).Take(Math.Clamp(limit, 1, 200)).ToArray();
            var end = page.LastOrDefault()?.Sequence ?? upper;
            return new Batch(Encode(new(epoch, user, policy, end, end < upper ? upper : null)),
                page.Where(e => e.User is null || e.User == user).Select(e => e.Item).Distinct().ToArray(), end < upper);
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
