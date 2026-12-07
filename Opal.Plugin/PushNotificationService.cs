using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Opal.Plugin;

public sealed class PushRegistrationRequest
{
    public string? DeviceId { get; set; }
    public string? ChannelId { get; set; }
    public string? WebhookSecret { get; set; }
    public bool NewEpisodes { get; set; } = true;
    public bool NewMovies { get; set; } = true;
    public bool NewShows { get; set; }
    public string? EpisodesScope { get; set; }
}

public sealed class PushSubscription
{
    public Guid UserId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public bool NewEpisodes { get; set; } = true;
    public bool NewMovies { get; set; } = true;
    public bool NewShows { get; set; }
    public string EpisodesScope { get; set; } = "watching";
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public enum PushMutationStatus
{
    Ok,
    InvalidInput,
    Stopped,
    StorageError,
}

public sealed partial class PushNotificationService : IHostedService, IDisposable
{
    public const string DefaultRelayBaseUrl = "https://opal-push-relay.sajadxabedi.workers.dev";
    private const int MaxDevicesPerUser = 20;
    private const int MaxTrackedItemIds = 5000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly BaseItemKind[] PushKinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode];

    private readonly object gate = new();
    private readonly ILibraryManager library;
    private readonly IUserManager users;
    private readonly IUserDataManager userData;
    private readonly IServerApplicationHost host;
    private readonly ILogger<PushNotificationService> logger;
    private readonly string storagePath;
    private readonly string relayBaseUrl;
    private readonly TimeSpan debounceDelay;
    private readonly TimeSpan maxFlushDelay;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly Func<BaseItem, User, bool> standaloneVisibilityCheck;

    private readonly List<PushSubscription> subscriptions = [];
    private readonly HashSet<Guid> pendingItemIds = [];
    private readonly BoundedSet<Guid> knownVirtualItemIds = new(MaxTrackedItemIds);
    private readonly BoundedSet<Guid> pendingUnlinkedEpisodeIds = new(MaxTrackedItemIds);
    private readonly BoundedSet<(Guid UserId, Guid ItemId)> notifiedUserItems = new(MaxTrackedItemIds);
    private readonly SemaphoreSlim flushLock = new(1, 1);
    private readonly CancellationTokenSource shutdownCts = new();
    private CancellationTokenSource? debounceCts;
    private CancellationTokenSource? shutdownDebounceCts;
    private DateTimeOffset? firstPendingUtc;
    private DateTimeOffset? scheduledDeadlineUtc;
    private int activeWorkerCount;
    private TaskCompletionSource? workersDrainedTcs;
    private bool started;
    private bool disposed;
    private bool shutdownCancelFinished;
    private bool resourcesDisposed;

    public PushNotificationService(
        IApplicationPaths paths,
        ILibraryManager library,
        IUserManager users,
        IUserDataManager userData,
        IServerApplicationHost host,
        ILogger<PushNotificationService> logger)
        : this(
            paths,
            library,
            users,
            userData,
            host,
            logger,
            DefaultRelayBaseUrl,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            CreateDefaultHttpClient(),
            ownsHttpClient: true,
            standaloneVisibilityCheck: null)
    {
    }

    internal PushNotificationService(
        IApplicationPaths paths,
        ILibraryManager library,
        IUserManager users,
        IUserDataManager userData,
        IServerApplicationHost host,
        ILogger<PushNotificationService> logger,
        string relayBaseUrl,
        TimeSpan debounceDelay,
        TimeSpan? maxFlushDelay,
        HttpClient httpClient,
        bool ownsHttpClient = false,
        Func<BaseItem, User, bool>? standaloneVisibilityCheck = null)
    {
        this.library = library;
        this.users = users;
        this.userData = userData;
        this.host = host;
        this.logger = logger;
        storagePath = Path.Combine(paths.DataPath, "opal-push-subscriptions.json");
        this.relayBaseUrl = relayBaseUrl.TrimEnd('/');
        this.debounceDelay = debounceDelay < TimeSpan.Zero ? TimeSpan.Zero : debounceDelay;
        var defaultMax = this.debounceDelay > TimeSpan.Zero
            ? TimeSpan.FromTicks(this.debounceDelay.Ticks * 4)
            : TimeSpan.FromSeconds(120);
        this.maxFlushDelay = maxFlushDelay is { } cap && cap >= this.debounceDelay ? cap : defaultMax;
        this.httpClient = httpClient;
        this.ownsHttpClient = ownsHttpClient;
        this.standaloneVisibilityCheck = standaloneVisibilityCheck ?? (static (item, user) => item.IsVisibleStandalone(user));
        LoadFromDisk();
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OpalCompanion/1.1.1");
        return client;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (disposed || started) return Task.CompletedTask;
            started = true;
            library.ItemAdded += OnItemAdded;
            library.ItemUpdated += OnItemUpdated;
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var waitTask = BeginShutdown();
        try
        {
            await waitTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException)
        {
        }
        TryDisposeSharedResourcesIfDrained();
    }

    public void Dispose()
    {
        var waitTask = BeginShutdown();
        try
        {
            waitTask.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
        TryDisposeSharedResourcesIfDrained();
    }

    private Task BeginShutdown()
    {
        CancellationTokenSource? cts = null;
        var firstToShutdown = false;
        Task waitTask;
        lock (gate)
        {
            if (!disposed)
            {
                disposed = true;
                firstToShutdown = true;
                if (started)
                {
                    library.ItemAdded -= OnItemAdded;
                    library.ItemUpdated -= OnItemUpdated;
                    started = false;
                }
                pendingItemIds.Clear();
                knownVirtualItemIds.Clear();
                pendingUnlinkedEpisodeIds.Clear();
                notifiedUserItems.Clear();
                firstPendingUtc = null;
                scheduledDeadlineUtc = null;
                cts = debounceCts;
                debounceCts = null;
                if (cts is not null)
                {
                    shutdownDebounceCts = cts;
                }
            }
            waitTask = activeWorkerCount == 0
                ? Task.CompletedTask
                : (workersDrainedTcs?.Task ?? Task.CompletedTask);
        }

        if (firstToShutdown)
        {
            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            try
            {
                shutdownCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            lock (gate)
            {
                shutdownCancelFinished = true;
            }
            TryDisposeSharedResourcesIfDrained();
        }
        return waitTask;
    }

    private void TryDisposeSharedResourcesIfDrained()
    {
        CancellationTokenSource? pendingDebounce;
        lock (gate)
        {
            if (!disposed || !shutdownCancelFinished || resourcesDisposed || activeWorkerCount > 0)
            {
                return;
            }
            resourcesDisposed = true;
            pendingDebounce = shutdownDebounceCts;
            shutdownDebounceCts = null;
        }
        pendingDebounce?.Dispose();
        shutdownCts.Dispose();
        flushLock.Dispose();
        if (ownsHttpClient)
        {
            httpClient.Dispose();
        }
    }

    public bool TryRegister(Guid userId, PushRegistrationRequest? request, out string error)
    {
        var status = Register(userId, request, out error);
        return status == PushMutationStatus.Ok;
    }

    public PushMutationStatus Register(Guid userId, PushRegistrationRequest? request, out string error)
    {
        error = string.Empty;
        if (userId == Guid.Empty)
        {
            error = "Invalid user.";
            return PushMutationStatus.InvalidInput;
        }
        if (request is null)
        {
            error = "Request body is required.";
            return PushMutationStatus.InvalidInput;
        }

        var deviceId = request.DeviceId?.Trim() ?? string.Empty;
        if (!DeviceIdRegex().IsMatch(deviceId))
        {
            error = "Invalid deviceId.";
            return PushMutationStatus.InvalidInput;
        }

        var channelId = request.ChannelId?.Trim() ?? string.Empty;
        if (!ChannelIdRegex().IsMatch(channelId))
        {
            error = "Invalid channelId.";
            return PushMutationStatus.InvalidInput;
        }

        var webhookSecret = request.WebhookSecret?.Trim() ?? string.Empty;
        if (!WebhookSecretRegex().IsMatch(webhookSecret))
        {
            error = "Invalid webhookSecret.";
            return PushMutationStatus.InvalidInput;
        }

        var rawScope = request.EpisodesScope?.Trim().ToLowerInvariant();
        var scope = string.IsNullOrEmpty(rawScope) ? "watching" : rawScope;
        if (scope is not ("watching" or "all"))
        {
            error = "Invalid episodesScope.";
            return PushMutationStatus.InvalidInput;
        }

        lock (gate)
        {
            if (disposed)
            {
                error = "Service stopped.";
                return PushMutationStatus.Stopped;
            }

            var updated = new List<PushSubscription>(subscriptions);
            var existingIndex = updated.FindIndex(s => s.UserId == userId && s.DeviceId == deviceId);
            var entry = new PushSubscription
            {
                UserId = userId,
                DeviceId = deviceId,
                ChannelId = channelId,
                WebhookSecret = webhookSecret,
                NewEpisodes = request.NewEpisodes,
                NewMovies = request.NewMovies,
                NewShows = request.NewShows,
                EpisodesScope = scope,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };

            if (existingIndex >= 0)
            {
                updated[existingIndex] = entry;
            }
            else
            {
                updated.Add(entry);
                var userDevices = updated
                    .Where(s => s.UserId == userId)
                    .OrderBy(s => s.UpdatedAtUtc)
                    .ToList();
                while (userDevices.Count > MaxDevicesPerUser)
                {
                    var oldest = userDevices[0];
                    userDevices.RemoveAt(0);
                    updated.Remove(oldest);
                }
            }

            if (!TrySaveToDisk(updated, out error))
            {
                return PushMutationStatus.StorageError;
            }

            subscriptions.Clear();
            subscriptions.AddRange(updated);
            logger.LogInformation(
                "Registered Opal push subscription for user {UserId}, device {DeviceId}, channel {ChannelId}",
                userId,
                deviceId,
                channelId);
            return PushMutationStatus.Ok;
        }
    }

    public bool Unregister(Guid userId, string? deviceId) =>
        TryUnregister(userId, deviceId, out var removed, out _) == PushMutationStatus.Ok && removed;

    public PushMutationStatus TryUnregister(Guid userId, string? deviceId, out bool removed, out string error)
    {
        removed = false;
        error = string.Empty;
        if (userId == Guid.Empty || string.IsNullOrWhiteSpace(deviceId))
        {
            error = "deviceId is required.";
            return PushMutationStatus.InvalidInput;
        }

        var trimmed = deviceId.Trim();
        lock (gate)
        {
            if (disposed)
            {
                error = "Service stopped.";
                return PushMutationStatus.Stopped;
            }

            var updated = new List<PushSubscription>(subscriptions);
            removed = updated.RemoveAll(s => s.UserId == userId && s.DeviceId == trimmed) > 0;
            if (!removed)
            {
                return PushMutationStatus.Ok;
            }

            if (!TrySaveToDisk(updated, out error))
            {
                removed = false;
                return PushMutationStatus.StorageError;
            }

            subscriptions.Clear();
            subscriptions.AddRange(updated);
            logger.LogInformation(
                "Unregistered Opal push subscription for user {UserId}, device {DeviceId}",
                userId,
                trimmed);
            return PushMutationStatus.Ok;
        }
    }

    public async Task<(int Sent, int Failed)> SendTestAsync(
        Guid userId,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        List<PushSubscription> targets;
        CancellationToken shutdownToken;
        lock (gate)
        {
            if (disposed) return (0, 0);
            var trimmedDevice = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
            targets = subscriptions
                .Where(s => s.UserId == userId && (trimmedDevice is null || s.DeviceId == trimmedDevice))
                .GroupBy(s => s.ChannelId, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            if (targets.Count == 0) return (0, 0);

            shutdownToken = shutdownCts.Token;
            activeWorkerCount++;
            if (workersDrainedTcs is null || workersDrainedTcs.Task.IsCompleted)
            {
                workersDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdownToken);
            var sent = 0;
            var failed = 0;
            var staleChannels = new HashSet<string>(StringComparer.Ordinal);
            var payload = new
            {
                kind = "test",
                serverName = string.IsNullOrWhiteSpace(host.FriendlyName) ? "Jellyfin" : host.FriendlyName,
            };

            foreach (var target in targets)
            {
                if (linkedCts.Token.IsCancellationRequested || disposed) break;
                var (rSent, rFailed, stale) = await PostToRelayAsync(
                    target.ChannelId,
                    target.WebhookSecret,
                    payload,
                    linkedCts.Token).ConfigureAwait(false);
                sent += rSent;
                if (rFailed > 0)
                {
                    failed += rFailed;
                }
                else if (rSent == 0)
                {
                    failed += 1;
                }
                if (stale) staleChannels.Add(target.ChannelId);
            }

            PruneStaleChannels(staleChannels);
            return (sent, failed);
        }
        finally
        {
            ReleaseActiveWorker();
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs args)
    {
        var item = args.Item;
        if (item is null) return;
        if (item is not (Episode or Movie or Series)) return;

        if (item.IsVirtualItem)
        {
            lock (gate)
            {
                if (!disposed)
                {
                    knownVirtualItemIds.Add(item.Id);
                }
            }
            return;
        }

        EnqueueItem(item);
    }

    private void OnItemUpdated(object? sender, ItemChangeEventArgs args)
    {
        var item = args.Item;
        if (item is null || item.IsVirtualItem) return;
        if (item is not (Episode or Movie or Series)) return;

        bool wasVirtual;
        bool isPendingUnlinked;
        lock (gate)
        {
            if (disposed) return;
            wasVirtual = knownVirtualItemIds.Remove(item.Id);
            isPendingUnlinked = !wasVirtual && item is Episode && pendingUnlinkedEpisodeIds.Contains(item.Id);
            if (!wasVirtual && !isPendingUnlinked) return;
        }

        if (isPendingUnlinked && item is Episode ep)
        {
            if (ResolveSeriesId(ep) == Guid.Empty)
            {
                return;
            }
            lock (gate)
            {
                if (disposed) return;
                pendingUnlinkedEpisodeIds.Remove(ep.Id);
            }
        }

        EnqueueItem(item);
    }

    private void EnqueueItem(BaseItem item)
    {
        CancellationToken delayToken;
        CancellationToken shutdownToken;
        TimeSpan effectiveDelay;
        lock (gate)
        {
            if (disposed || subscriptions.Count == 0) return;

            var nowUtc = DateTimeOffset.UtcNow;
            if (pendingItemIds.Add(item.Id) && firstPendingUtc is null)
            {
                firstPendingUtc = nowUtc;
            }

            // Do not keep postponing once an earlier timer has reached its maximum flush deadline.
            if (scheduledDeadlineUtc is { } activeDeadline && activeDeadline <= nowUtc)
            {
                return;
            }

            var maxDeadline = (firstPendingUtc ?? nowUtc) + maxFlushDelay;
            var desiredFireAt = nowUtc + debounceDelay <= maxDeadline ? nowUtc + debounceDelay : maxDeadline;
            effectiveDelay = desiredFireAt > nowUtc ? desiredFireAt - nowUtc : TimeSpan.Zero;
            scheduledDeadlineUtc = desiredFireAt;

            debounceCts?.Cancel();
            debounceCts?.Dispose();
            debounceCts = new CancellationTokenSource();
            delayToken = debounceCts.Token;
            shutdownToken = shutdownCts.Token;

            activeWorkerCount++;
            if (workersDrainedTcs is null || workersDrainedTcs.Task.IsCompleted)
            {
                workersDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (effectiveDelay > TimeSpan.Zero)
                {
                    await Task.Delay(effectiveDelay, delayToken).ConfigureAwait(false);
                }
                if (delayToken.IsCancellationRequested || shutdownToken.IsCancellationRequested) return;
                await FlushPendingAsync(shutdownToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to process Opal push batch");
            }
            finally
            {
                ReleaseActiveWorker();
            }
        }, CancellationToken.None);
    }

    private void ReleaseActiveWorker()
    {
        lock (gate)
        {
            activeWorkerCount--;
            if (activeWorkerCount == 0)
            {
                workersDrainedTcs?.TrySetResult();
            }
        }
        TryDisposeSharedResourcesIfDrained();
    }

    internal async Task FlushPendingAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (disposed) return;
            activeWorkerCount++;
            if (workersDrainedTcs is null || workersDrainedTcs.Task.IsCompleted)
            {
                workersDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        var lockEntered = false;
        try
        {
            await flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            lockEntered = true;
            Guid[] candidateIds;
            List<PushSubscription> snapshot;
            lock (gate)
            {
                if (disposed || pendingItemIds.Count == 0 || subscriptions.Count == 0)
                {
                    pendingItemIds.Clear();
                    firstPendingUtc = null;
                    scheduledDeadlineUtc = null;
                    return;
                }
                candidateIds = [.. pendingItemIds];
                pendingItemIds.Clear();
                firstPendingUtc = null;
                scheduledDeadlineUtc = null;
                snapshot = [.. subscriptions];
            }

            await FlushBatchAsync(candidateIds, snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (lockEntered)
            {
                flushLock.Release();
            }
            ReleaseActiveWorker();
        }
    }

    private bool TryGetEligibleUser(Guid userId, out User? user)
    {
        user = users.GetUserById(userId);
        if (user is null)
        {
            return false;
        }
        var userDto = users.GetUserDto(user);
        if (user.HasPermission(PermissionKind.IsDisabled)
            || userDto?.Policy?.IsDisabled == true
            || !user.IsParentalScheduleAllowed())
        {
            user = null;
            return false;
        }
        return true;
    }

    private bool TryGetLiveChannelRep(
        Guid userId,
        string channelId,
        Func<PushSubscription, bool> predicate,
        out PushSubscription? rep)
    {
        lock (gate)
        {
            if (disposed)
            {
                rep = null;
                return false;
            }
            rep = subscriptions.FirstOrDefault(s =>
                s.UserId == userId
                && string.Equals(s.ChannelId, channelId, StringComparison.Ordinal)
                && predicate(s));
            return rep is not null;
        }
    }

    private async Task FlushBatchAsync(
        Guid[] candidateIds,
        List<PushSubscription> snapshot,
        CancellationToken cancellationToken)
    {
        var staleChannels = new HashSet<string>(StringComparer.Ordinal);
        var totalSent = 0;
        var totalFailed = 0;

        var newlyUnlinked = new List<Guid>();
        foreach (var candidateId in candidateIds)
        {
            if (library.GetItemById(candidateId) is Episode rawEp && !rawEp.IsVirtualItem && ResolveSeriesId(rawEp) == Guid.Empty)
            {
                newlyUnlinked.Add(rawEp.Id);
            }
        }
        if (newlyUnlinked.Count > 0)
        {
            lock (gate)
            {
                if (!disposed)
                {
                    foreach (var id in newlyUnlinked)
                    {
                        pendingUnlinkedEpisodeIds.Add(id);
                    }
                }
            }
        }

        foreach (var userGroup in snapshot.GroupBy(s => s.UserId))
        {
            if (cancellationToken.IsCancellationRequested || disposed) break;
            if (!TryGetEligibleUser(userGroup.Key, out var user) || user is null) continue;

            var visibleItems = GetVisibleItems(user, candidateIds);
            if (visibleItems.Count == 0) continue;

            var unplayedMovies = new List<Movie>();
            var visibleSeries = new List<Series>();
            var episodesBySeries = new Dictionary<Guid, List<Episode>>();

            foreach (var item in visibleItems)
            {
                if (item.IsVirtualItem) continue;
                bool alreadyNotified;
                lock (gate)
                {
                    alreadyNotified = notifiedUserItems.Contains((userGroup.Key, item.Id));
                }
                if (alreadyNotified) continue;

                switch (item)
                {
                    case Movie movie when userData.GetUserData(user, movie)?.Played != true:
                        unplayedMovies.Add(movie);
                        break;
                    case Series series:
                        visibleSeries.Add(series);
                        break;
                    case Episode episode when userData.GetUserData(user, episode)?.Played != true:
                        var resolvedSeriesId = ResolveSeriesId(episode);
                        if (resolvedSeriesId == Guid.Empty)
                        {
                            lock (gate)
                            {
                                if (!disposed)
                                {
                                    pendingUnlinkedEpisodeIds.Add(episode.Id);
                                }
                            }
                            break;
                        }
                        lock (gate)
                        {
                            pendingUnlinkedEpisodeIds.Remove(episode.Id);
                        }
                        if (!episodesBySeries.TryGetValue(resolvedSeriesId, out var list))
                        {
                            list = [];
                            episodesBySeries[resolvedSeriesId] = list;
                        }
                        list.Add(episode);
                        break;
                }
            }

            var channelIds = userGroup
                .Select(s => s.ChannelId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (channelIds.Count == 0) continue;

            var userRevoked = false;

            foreach (var seriesGroup in episodesBySeries)
            {
                if (userRevoked || cancellationToken.IsCancellationRequested || disposed) break;

                var episodeIds = seriesGroup.Value.Select(e => e.Id).ToArray();
                foreach (var channelId in channelIds)
                {
                    if (cancellationToken.IsCancellationRequested || disposed) break;
                    if (!TryGetEligibleUser(userGroup.Key, out var liveUser) || liveUser is null)
                    {
                        userRevoked = true;
                        break;
                    }

                    var liveEpisodes = GetVisibleItems(liveUser, episodeIds)
                        .OfType<Episode>()
                        .Where(e => userData.GetUserData(liveUser, e)?.Played != true)
                        .OrderBy(e => e.ParentIndexNumber ?? 0)
                        .ThenBy(e => e.IndexNumber ?? 0)
                        .ToList();
                    if (liveEpisodes.Count == 0) break;

                    var isWatchingSeries = IsWatchingOrFavouriteSeries(liveUser, seriesGroup.Key);
                    if (!TryGetLiveChannelRep(
                            userGroup.Key,
                            channelId,
                            s => s.NewEpisodes && (s.EpisodesScope == "all" || isWatchingSeries),
                            out var rep) || rep is null)
                    {
                        continue;
                    }

                    var showName = ResolveSeriesName(seriesGroup.Key, liveEpisodes[0]);
                    var episodePayloads = liveEpisodes.Select(e => new
                    {
                        itemId = e.Id.ToString("N"),
                        name = e.Name,
                        seasonNumber = e.ParentIndexNumber,
                        episodeNumber = e.IndexNumber,
                    }).ToArray();

                    var payload = new
                    {
                        kind = "episodes",
                        seriesId = seriesGroup.Key.ToString("N"),
                        title = showName,
                        watchedSeries = isWatchingSeries,
                        episodes = episodePayloads,
                    };

                    var (rSent, rFailed, stale) = await PostToRelayAsync(rep.ChannelId, rep.WebhookSecret, payload, cancellationToken)
                        .ConfigureAwait(false);
                    totalSent += rSent;
                    totalFailed += rFailed;
                    if (rSent > 0)
                    {
                        lock (gate)
                        {
                            if (!disposed)
                            {
                                foreach (var ep in liveEpisodes)
                                {
                                    notifiedUserItems.Add((userGroup.Key, ep.Id));
                                    pendingUnlinkedEpisodeIds.Remove(ep.Id);
                                }
                            }
                        }
                    }
                    if (stale) staleChannels.Add(rep.ChannelId);
                }
            }

            foreach (var movie in unplayedMovies)
            {
                if (userRevoked || cancellationToken.IsCancellationRequested || disposed) break;

                foreach (var channelId in channelIds)
                {
                    if (cancellationToken.IsCancellationRequested || disposed) break;
                    if (!TryGetEligibleUser(userGroup.Key, out var liveUser) || liveUser is null)
                    {
                        userRevoked = true;
                        break;
                    }

                    var stillVisibleAndUnplayed = GetVisibleItems(liveUser, [movie.Id])
                        .OfType<Movie>()
                        .Any(m => userData.GetUserData(liveUser, m)?.Played != true);
                    if (!stillVisibleAndUnplayed) break;

                    if (!TryGetLiveChannelRep(userGroup.Key, channelId, s => s.NewMovies, out var rep) || rep is null)
                    {
                        continue;
                    }

                    var payload = new
                    {
                        kind = "movie",
                        itemId = movie.Id.ToString("N"),
                        title = movie.Name,
                        year = movie.ProductionYear,
                    };

                    var (rSent, rFailed, stale) = await PostToRelayAsync(rep.ChannelId, rep.WebhookSecret, payload, cancellationToken)
                        .ConfigureAwait(false);
                    totalSent += rSent;
                    totalFailed += rFailed;
                    if (rSent > 0)
                    {
                        lock (gate)
                        {
                            if (!disposed)
                            {
                                notifiedUserItems.Add((userGroup.Key, movie.Id));
                            }
                        }
                    }
                    if (stale) staleChannels.Add(rep.ChannelId);
                }
            }

            foreach (var series in visibleSeries)
            {
                if (userRevoked || cancellationToken.IsCancellationRequested || disposed) break;

                foreach (var channelId in channelIds)
                {
                    if (cancellationToken.IsCancellationRequested || disposed) break;
                    if (!TryGetEligibleUser(userGroup.Key, out var liveUser) || liveUser is null)
                    {
                        userRevoked = true;
                        break;
                    }

                    var stillVisible = GetVisibleItems(liveUser, [series.Id])
                        .OfType<Series>()
                        .Any();
                    if (!stillVisible) break;

                    if (!TryGetLiveChannelRep(userGroup.Key, channelId, s => s.NewShows, out var rep) || rep is null)
                    {
                        continue;
                    }

                    var payload = new
                    {
                        kind = "series",
                        itemId = series.Id.ToString("N"),
                        title = series.Name,
                        year = series.ProductionYear,
                    };

                    var (rSent, rFailed, stale) = await PostToRelayAsync(rep.ChannelId, rep.WebhookSecret, payload, cancellationToken)
                        .ConfigureAwait(false);
                    totalSent += rSent;
                    totalFailed += rFailed;
                    if (rSent > 0)
                    {
                        lock (gate)
                        {
                            if (!disposed)
                            {
                                notifiedUserItems.Add((userGroup.Key, series.Id));
                            }
                        }
                    }
                    if (stale) staleChannels.Add(rep.ChannelId);
                }
            }
        }

        if (totalSent > 0 || totalFailed > 0)
        {
            logger.LogInformation(
                "Flushed Opal push batch: {CandidateCount} candidate(s), {Sent} sent, {Failed} failed",
                candidateIds.Length,
                totalSent,
                totalFailed);
        }

        PruneStaleChannels(staleChannels);
    }

    private IReadOnlyList<BaseItem> GetVisibleItems(User user, Guid[] candidateIds)
    {
        if (candidateIds.Length == 0) return [];

        var userRoot = library.GetUserRootFolder();
        if (userRoot is null) return [];

        // Intersect with the user's authorised library folders because passing explicit ItemIds to
        // InternalItemsQuery can bypass top-level library scoping inside Jellyfin's item query.
        var allowedLibraries = userRoot.GetChildren(user, true)
            .OfType<Folder>()
            .Select(f => f.Id)
            .ToArray();
        if (allowedLibraries.Length == 0) return [];
        var allowedSet = allowedLibraries.ToHashSet();

        var queryResult = library.GetItemsResult(new InternalItemsQuery(user)
        {
            Recursive = true,
            AncestorIds = allowedLibraries,
            ItemIds = candidateIds,
            IncludeItemTypes = PushKinds,
            IsVirtualItem = false,
            EnableTotalRecordCount = false,
        }).Items;

        if (queryResult.Count == 0) return [];

        var result = new List<BaseItem>(queryResult.Count);
        foreach (var item in queryResult)
        {
            if (item.IsVirtualItem) continue;
            if (!IsInAllowedLibraries(item, allowedSet)) continue;
            if (!IsStandaloneItemVisible(item, user)) continue;
            result.Add(item);
        }
        return result;
    }

    private Guid ResolveSeriesId(Episode episode)
    {
        if (episode.SeriesId != Guid.Empty)
        {
            return episode.SeriesId;
        }
        if (episode.SeasonId != Guid.Empty && library.GetItemById(episode.SeasonId) is Season season)
        {
            if (season.SeriesId != Guid.Empty)
            {
                return season.SeriesId;
            }
            if (season.ParentId != Guid.Empty && library.GetItemById(season.ParentId) is Series seasonParentSeries)
            {
                return seasonParentSeries.Id;
            }
        }
        if (episode.ParentId != Guid.Empty)
        {
            var parent = library.GetItemById(episode.ParentId);
            if (parent is Season parentSeason)
            {
                if (parentSeason.SeriesId != Guid.Empty)
                {
                    return parentSeason.SeriesId;
                }
                if (parentSeason.ParentId != Guid.Empty && library.GetItemById(parentSeason.ParentId) is Series grandParentSeries)
                {
                    return grandParentSeries.Id;
                }
            }
            else if (parent is Series directSeries)
            {
                return directSeries.Id;
            }
        }
        try
        {
            return episode.FindParent<Series>()?.Id ?? Guid.Empty;
        }
        catch (NullReferenceException)
        {
            return Guid.Empty;
        }
    }

    private BaseItem? SafeGetTopParent(BaseItem item)
    {
        try
        {
            return item.GetTopParent();
        }
        catch (NullReferenceException)
        {
            return null;
        }
    }

    private bool IsItemInAllowedLibrariesDirect(BaseItem item, HashSet<Guid> allowedLibraries)
    {
        if (ContainsAnyFolder(library.GetCollectionFolders(item), allowedLibraries))
        {
            return true;
        }

        var topParent = SafeGetTopParent(item);
        if (topParent is not null && allowedLibraries.Contains(topParent.Id))
        {
            return true;
        }

        return item.ParentId != Guid.Empty && allowedLibraries.Contains(item.ParentId);
    }

    private bool IsInAllowedLibraries(BaseItem item, HashSet<Guid> allowedLibraries)
    {
        if (IsItemInAllowedLibrariesDirect(item, allowedLibraries))
        {
            return true;
        }

        if (item is Episode episode)
        {
            var resolvedSeriesId = ResolveSeriesId(episode);
            if (resolvedSeriesId != Guid.Empty
                && library.GetItemById(resolvedSeriesId) is { } series
                && IsItemInAllowedLibrariesDirect(series, allowedLibraries))
            {
                return true;
            }
            if (episode.SeasonId != Guid.Empty
                && library.GetItemById(episode.SeasonId) is { } season
                && IsItemInAllowedLibrariesDirect(season, allowedLibraries))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAnyFolder(List<Folder>? folders, HashSet<Guid> allowedLibraries)
    {
        if (folders is null || folders.Count == 0) return false;
        foreach (var folder in folders)
        {
            if (allowedLibraries.Contains(folder.Id)) return true;
        }
        return false;
    }

    private bool IsStandaloneItemVisible(BaseItem item, User user)
    {
        if (!standaloneVisibilityCheck(item, user))
        {
            return false;
        }
        if (item is Episode episode)
        {
            var resolvedSeriesId = ResolveSeriesId(episode);
            if (resolvedSeriesId != Guid.Empty && library.GetItemById(resolvedSeriesId) is { } series)
            {
                return standaloneVisibilityCheck(series, user);
            }
        }
        return true;
    }

    private bool IsWatchingOrFavouriteSeries(User user, Guid seriesId)
    {
        var series = library.GetItemById(seriesId);
        if (series is not null && userData.GetUserData(user, series) is { } seriesData
            && (seriesData.IsFavorite || seriesData.Played))
        {
            return true;
        }

        var played = library.GetItemsResult(new InternalItemsQuery(user)
        {
            Recursive = true,
            AncestorIds = [seriesId],
            IncludeItemTypes = [BaseItemKind.Episode],
            IsPlayed = true,
            Limit = 1,
            EnableTotalRecordCount = false,
        }).Items;
        if (played.Count > 0) return true;

        var resumable = library.GetItemsResult(new InternalItemsQuery(user)
        {
            Recursive = true,
            AncestorIds = [seriesId],
            IncludeItemTypes = [BaseItemKind.Episode],
            IsResumable = true,
            Limit = 1,
            EnableTotalRecordCount = false,
        }).Items;
        return resumable.Count > 0;
    }

    private string ResolveSeriesName(Guid seriesId, Episode sample)
    {
        if (!string.IsNullOrWhiteSpace(sample.SeriesName))
        {
            return sample.SeriesName.Trim();
        }
        var series = library.GetItemById(seriesId);
        if (series is not null && !string.IsNullOrWhiteSpace(series.Name))
        {
            return series.Name.Trim();
        }
        return "TV show";
    }

    private sealed class RelayResponseSummary
    {
        public int Sent { get; set; }
        public int Failed { get; set; }
    }

    private async Task<(int Sent, int Failed, bool Stale)> PostToRelayAsync(
        string channelId,
        string webhookSecret,
        object payload,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = $"{relayBaseUrl}/v1/hook/companion/{Uri.EscapeDataString(channelId)}/{Uri.EscapeDataString(webhookSecret)}";
            using var response = await httpClient.PostAsJsonAsync(uri, payload, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    var summary = await response.Content
                        .ReadFromJsonAsync<RelayResponseSummary>(JsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                    if (summary is not null)
                    {
                        return (Math.Max(0, summary.Sent), Math.Max(0, summary.Failed), false);
                    }
                }
                catch (JsonException)
                {
                }
                return (0, 0, false);
            }
            var stale = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
            logger.LogWarning(
                "Opal push relay returned HTTP {StatusCode} for channel {ChannelId}",
                (int)response.StatusCode,
                channelId);
            return (0, 1, stale);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (0, 1, false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Opal push relay delivery failed for channel {ChannelId}", channelId);
            return (0, 1, false);
        }
    }

    private void PruneStaleChannels(HashSet<string> staleChannels)
    {
        if (staleChannels.Count == 0) return;
        lock (gate)
        {
            if (disposed) return;
            var updated = new List<PushSubscription>(subscriptions);
            var removed = updated.RemoveAll(s => staleChannels.Contains(s.ChannelId)) > 0;
            if (!removed) return;
            if (TrySaveToDisk(updated, out _))
            {
                subscriptions.Clear();
                subscriptions.AddRange(updated);
            }
        }
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(storagePath)) return;
            var json = File.ReadAllText(storagePath);
            var loaded = JsonSerializer.Deserialize<List<PushSubscription>>(json, JsonOptions);
            if (loaded is not null)
            {
                subscriptions.AddRange(loaded);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(ex, "Could not load Opal push subscriptions");
        }
    }

    private bool TrySaveToDisk(IReadOnlyList<PushSubscription> snapshot, out string error)
    {
        error = string.Empty;
        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(storagePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            temp = $"{storagePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, JsonOptions));
            File.Move(temp, storagePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not persist Opal push subscriptions");
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch { }
            }
            error = "Could not persist push subscription.";
            return false;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex DeviceIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex ChannelIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{16,256}$")]
    private static partial Regex WebhookSecretRegex();

    private sealed class BoundedSet<T>(int capacity) where T : notnull
    {
        private readonly Dictionary<T, LinkedListNode<T>> nodes = new();
        private readonly LinkedList<T> order = new();

        public bool Contains(T value) => nodes.ContainsKey(value);

        public void Add(T value)
        {
            if (nodes.TryGetValue(value, out var existing))
            {
                order.Remove(existing);
                order.AddLast(existing);
                return;
            }
            var node = order.AddLast(value);
            nodes[value] = node;
            while (nodes.Count > capacity && order.First is { } first)
            {
                order.RemoveFirst();
                nodes.Remove(first.Value);
            }
        }

        public bool Remove(T value)
        {
            if (!nodes.Remove(value, out var node))
            {
                return false;
            }
            order.Remove(node);
            return true;
        }

        public void Clear()
        {
            nodes.Clear();
            order.Clear();
        }
    }
}
