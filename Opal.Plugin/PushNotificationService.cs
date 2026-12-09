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
using MediaBrowser.Model.Entities;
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
    private const int MaxTransientRetries = 2;
    private const int MaxOverviewLength = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly BaseItemKind[] PushKinds = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode];
    private static readonly BaseItemKind[] VirtualSeedKinds = [BaseItemKind.Episode, BaseItemKind.Movie];

    private readonly record struct PendingItemState(
        DateTimeOffset FirstSeenUtc,
        int RetryCount = 0,
        DateTimeOffset? NextEligibleUtc = null);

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
    private readonly TimeSpan metadataWaitTimeout;
    private readonly TimeSpan retryBaseDelay;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly Func<BaseItem, User, bool> standaloneVisibilityCheck;

    private readonly List<PushSubscription> subscriptions = [];
    private readonly Dictionary<Guid, PendingItemState> pendingItems = [];
    private readonly BoundedSet<Guid> knownVirtualItemIds = new(MaxTrackedItemIds);
    private readonly BoundedSet<Guid> pendingUnlinkedEpisodeIds = new(MaxTrackedItemIds);
    private readonly BoundedSet<(Guid UserId, Guid ItemId)> notifiedUserItems = new(MaxTrackedItemIds);
    private readonly SemaphoreSlim flushLock = new(1, 1);
    private readonly CancellationTokenSource shutdownCts = new();
    private CancellationTokenSource? debounceCts;
    private CancellationTokenSource? shutdownDebounceCts;
    private DateTimeOffset? firstImmediateUtc;
    private DateTimeOffset? scheduledDeadlineUtc;
    private Task virtualSeedTask = Task.CompletedTask;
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
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(45),
            CreateDefaultHttpClient(),
            ownsHttpClient: true,
            standaloneVisibilityCheck: null,
            metadataWaitTimeout: TimeSpan.FromSeconds(60),
            retryBaseDelay: TimeSpan.FromSeconds(15))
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
        Func<BaseItem, User, bool>? standaloneVisibilityCheck = null,
        TimeSpan? metadataWaitTimeout = null,
        TimeSpan? retryBaseDelay = null)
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
        var defaultMetadataWait = this.debounceDelay < TimeSpan.FromSeconds(1)
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(60);
        var resolvedWait = metadataWaitTimeout ?? defaultMetadataWait;
        this.metadataWaitTimeout = resolvedWait < TimeSpan.Zero ? TimeSpan.Zero : resolvedWait;
        var defaultRetryBase = this.debounceDelay < TimeSpan.FromSeconds(1)
            ? TimeSpan.FromMilliseconds(25)
            : TimeSpan.FromSeconds(15);
        var resolvedRetryBase = retryBaseDelay ?? defaultRetryBase;
        this.retryBaseDelay = resolvedRetryBase < TimeSpan.Zero ? TimeSpan.Zero : resolvedRetryBase;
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
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OpalCompanion/1.2.1");
        return client;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        CancellationToken shutdownToken;
        lock (gate)
        {
            if (disposed || started) return Task.CompletedTask;
            started = true;
            library.ItemAdded += OnItemAdded;
            library.ItemUpdated += OnItemUpdated;
            shutdownToken = shutdownCts.Token;
            activeWorkerCount++;
            if (workersDrainedTcs is null || workersDrainedTcs.Task.IsCompleted)
            {
                workersDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        virtualSeedTask = Task.Run(() => SeedVirtualItems(shutdownToken), CancellationToken.None);
        return Task.CompletedTask;
    }

    internal Task WaitForVirtualSeedAsync() => virtualSeedTask;

    private void SeedVirtualItems(CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested || disposed) return;
            var result = library.GetItemsResult(new InternalItemsQuery
            {
                Recursive = true,
                IncludeItemTypes = VirtualSeedKinds,
                IsVirtualItem = true,
                Limit = MaxTrackedItemIds,
                EnableTotalRecordCount = false,
            });
            var items = result?.Items;
            if (items is null || items.Count == 0) return;
            lock (gate)
            {
                if (disposed || cancellationToken.IsCancellationRequested) return;
                foreach (var item in items)
                {
                    if (item.IsVirtualItem)
                    {
                        knownVirtualItemIds.Add(item.Id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not seed pre-existing virtual items for Opal push tracking");
        }
        finally
        {
            ReleaseActiveWorker();
        }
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
                pendingItems.Clear();
                knownVirtualItemIds.Clear();
                pendingUnlinkedEpisodeIds.Clear();
                notifiedUserItems.Clear();
                firstImmediateUtc = null;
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
        bool isPendingMetadata;
        lock (gate)
        {
            if (disposed) return;
            wasVirtual = knownVirtualItemIds.Remove(item.Id);
            isPendingUnlinked = !wasVirtual && item is Episode && pendingUnlinkedEpisodeIds.Contains(item.Id);
            isPendingMetadata = !wasVirtual && !isPendingUnlinked
                && pendingItems.TryGetValue(item.Id, out var pendingState)
                && pendingState.RetryCount == 0;
            if (!wasVirtual && !isPendingUnlinked && !isPendingMetadata) return;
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

        EnqueueItem(item, preserveFirstSeen: isPendingMetadata);
    }

    private void EnqueueItem(BaseItem item, bool preserveFirstSeen = false)
    {
        lock (gate)
        {
            if (disposed || subscriptions.Count == 0) return;

            var nowUtc = DateTimeOffset.UtcNow;
            if (pendingItems.TryGetValue(item.Id, out var existing))
            {
                if (existing.RetryCount > 0 && existing.NextEligibleUtc is { } retryAt && retryAt > nowUtc)
                {
                    return;
                }
                pendingItems[item.Id] = existing with
                {
                    FirstSeenUtc = preserveFirstSeen ? existing.FirstSeenUtc : nowUtc,
                    NextEligibleUtc = null,
                };
            }
            else
            {
                pendingItems[item.Id] = new PendingItemState(nowUtc);
            }

            ScheduleDebounceLocked(nowUtc, allowPostpone: true);
        }
    }

    private void ScheduleDebounceLocked(DateTimeOffset nowUtc, bool allowPostpone)
    {
        if (disposed || subscriptions.Count == 0 || pendingItems.Count == 0)
        {
            firstImmediateUtc = null;
            scheduledDeadlineUtc = null;
            return;
        }

        var hasImmediate = false;
        DateTimeOffset? earliestFuture = null;
        foreach (var state in pendingItems.Values)
        {
            if (state.NextEligibleUtc is null || state.NextEligibleUtc <= nowUtc)
            {
                hasImmediate = true;
                break;
            }
            if (earliestFuture is null || state.NextEligibleUtc.Value < earliestFuture.Value)
            {
                earliestFuture = state.NextEligibleUtc.Value;
            }
        }

        DateTimeOffset desiredFireAt;
        if (hasImmediate)
        {
            if (debounceCts is not null && scheduledDeadlineUtc is { } activeDeadline)
            {
                if (activeDeadline <= nowUtc || !allowPostpone)
                {
                    return;
                }
            }
            firstImmediateUtc ??= nowUtc;
            var maxDeadline = firstImmediateUtc.Value + maxFlushDelay;
            desiredFireAt = nowUtc + debounceDelay <= maxDeadline ? nowUtc + debounceDelay : maxDeadline;
            if (debounceCts is not null && scheduledDeadlineUtc is { } existingDeadline && existingDeadline == desiredFireAt)
            {
                return;
            }
        }
        else if (earliestFuture is { } nextFuture)
        {
            firstImmediateUtc = null;
            desiredFireAt = nextFuture;
            if (debounceCts is not null && scheduledDeadlineUtc is { } existingDeadline && existingDeadline <= desiredFireAt)
            {
                return;
            }
        }
        else
        {
            return;
        }

        var effectiveDelay = desiredFireAt > nowUtc ? desiredFireAt - nowUtc : TimeSpan.Zero;
        scheduledDeadlineUtc = desiredFireAt;

        debounceCts?.Cancel();
        debounceCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        debounceCts = currentCts;
        var delayToken = currentCts.Token;
        var shutdownToken = shutdownCts.Token;

        activeWorkerCount++;
        if (workersDrainedTcs is null || workersDrainedTcs.Task.IsCompleted)
        {
            workersDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
                lock (gate)
                {
                    if (ReferenceEquals(debounceCts, currentCts))
                    {
                        debounceCts = null;
                        scheduledDeadlineUtc = null;
                    }
                }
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
            Dictionary<Guid, PendingItemState> dueStates;
            List<PushSubscription> snapshot;
            lock (gate)
            {
                if (disposed || pendingItems.Count == 0 || subscriptions.Count == 0)
                {
                    if (disposed || subscriptions.Count == 0)
                    {
                        pendingItems.Clear();
                        firstImmediateUtc = null;
                        scheduledDeadlineUtc = null;
                    }
                    return;
                }

                var nowUtc = DateTimeOffset.UtcNow;
                dueStates = [];
                foreach (var kvp in pendingItems)
                {
                    if (kvp.Value.NextEligibleUtc is null || kvp.Value.NextEligibleUtc <= nowUtc)
                    {
                        dueStates[kvp.Key] = kvp.Value;
                    }
                }

                if (dueStates.Count == 0)
                {
                    firstImmediateUtc = null;
                    ScheduleDebounceLocked(nowUtc, allowPostpone: false);
                    return;
                }

                foreach (var id in dueStates.Keys)
                {
                    pendingItems.Remove(id);
                }
                firstImmediateUtc = null;
                snapshot = [.. subscriptions];
            }

            await FlushBatchAsync(dueStates, snapshot, cancellationToken).ConfigureAwait(false);

            lock (gate)
            {
                if (!disposed && subscriptions.Count > 0 && pendingItems.Count > 0)
                {
                    ScheduleDebounceLocked(DateTimeOffset.UtcNow, allowPostpone: false);
                }
            }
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
        Dictionary<Guid, PendingItemState> dueStates,
        List<PushSubscription> snapshot,
        CancellationToken cancellationToken)
    {
        var staleChannels = new HashSet<string>(StringComparer.Ordinal);
        var deferredItems = new Dictionary<Guid, PendingItemState>();
        var retryItems = new Dictionary<Guid, PendingItemState>();
        var totalSent = 0;
        var totalFailed = 0;
        var nowUtc = DateTimeOffset.UtcNow;

        var readyCandidateList = new List<Guid>(dueStates.Count);
        var rawItemsById = new Dictionary<Guid, BaseItem>(dueStates.Count);
        var newlyUnlinked = new List<Guid>();

        foreach (var (candidateId, state) in dueStates)
        {
            var rawItem = library.GetItemById(candidateId);
            if (rawItem is null || rawItem.IsVirtualItem)
            {
                continue;
            }

            var canDefer = state.RetryCount == 0
                && metadataWaitTimeout > TimeSpan.Zero
                && nowUtc - state.FirstSeenUtc < metadataWaitTimeout;

            if (canDefer && NeedsMetadataWait(rawItem))
            {
                deferredItems[candidateId] = state with { NextEligibleUtc = state.FirstSeenUtc + metadataWaitTimeout };
                logger.LogDebug(
                    "Deferring Opal push for {ItemKind} {ItemId} while waiting for metadata",
                    rawItem.GetType().Name,
                    candidateId);
                continue;
            }

            if (rawItem is Episode rawEp && ResolveSeriesId(rawEp) == Guid.Empty)
            {
                newlyUnlinked.Add(rawEp.Id);
                if (canDefer)
                {
                    deferredItems[candidateId] = state with { NextEligibleUtc = state.FirstSeenUtc + metadataWaitTimeout };
                    logger.LogDebug("Deferring Opal push for unlinked episode {ItemId}", candidateId);
                    continue;
                }
            }

            readyCandidateList.Add(candidateId);
            rawItemsById[candidateId] = rawItem;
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

        if (readyCandidateList.Count == 0)
        {
            RequeueDeferredAndRetries(deferredItems, retryItems);
            return;
        }

        var readyCandidateIds = readyCandidateList.ToArray();

        foreach (var userGroup in snapshot.GroupBy(s => s.UserId))
        {
            if (cancellationToken.IsCancellationRequested || disposed) break;
            if (!TryGetEligibleUser(userGroup.Key, out var user) || user is null) continue;

            var wantsMovies = userGroup.Any(s => s.NewMovies);
            var wantsShows = userGroup.Any(s => s.NewShows);
            var wantsEpisodes = userGroup.Any(s => s.NewEpisodes);

            var visibleItems = GetVisibleItems(user, readyCandidateIds);
            var visibleSet = new HashSet<Guid>(visibleItems.Count);
            foreach (var visible in visibleItems)
            {
                visibleSet.Add(visible.Id);
            }

            if (metadataWaitTimeout > TimeSpan.Zero)
            {
                foreach (var candidateId in readyCandidateIds)
                {
                    if (visibleSet.Contains(candidateId)) continue;
                    if (!dueStates.TryGetValue(candidateId, out var state)) continue;
                    if (state.RetryCount > 0 || nowUtc - state.FirstSeenUtc >= metadataWaitTimeout) continue;

                    bool alreadyNotified;
                    lock (gate)
                    {
                        alreadyNotified = notifiedUserItems.Contains((userGroup.Key, candidateId));
                    }
                    if (alreadyNotified) continue;

                    if (!rawItemsById.TryGetValue(candidateId, out var rawItem)) continue;
                    var wantsItem = rawItem switch
                    {
                        Movie movie => wantsMovies && userData.GetUserData(user, movie)?.Played != true,
                        Series => wantsShows,
                        Episode episode => wantsEpisodes && userData.GetUserData(user, episode)?.Played != true,
                        _ => false,
                    };
                    if (!wantsItem) continue;

                    deferredItems[candidateId] = state with { NextEligibleUtc = state.FirstSeenUtc + metadataWaitTimeout };
                    logger.LogDebug(
                        "Deferring Opal push for {ItemKind} {ItemId} while waiting for visibility for user {UserId}",
                        rawItem.GetType().Name,
                        candidateId,
                        userGroup.Key);
                }
            }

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
                        overview = TruncateOverview(e.Overview),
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
                    else if (rFailed > 0 && !stale)
                    {
                        foreach (var ep in liveEpisodes)
                        {
                            ScheduleTransientRetry(ep.Id, dueStates, retryItems);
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
                        overview = TruncateOverview(movie.Overview),
                        runtimeMinutes = ToRuntimeMinutes(movie.RunTimeTicks),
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
                    else if (rFailed > 0 && !stale)
                    {
                        ScheduleTransientRetry(movie.Id, dueStates, retryItems);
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
                        overview = TruncateOverview(series.Overview),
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
                    else if (rFailed > 0 && !stale)
                    {
                        ScheduleTransientRetry(series.Id, dueStates, retryItems);
                    }
                    if (stale) staleChannels.Add(rep.ChannelId);
                }
            }
        }

        if (totalSent > 0 || totalFailed > 0)
        {
            logger.LogInformation(
                "Flushed Opal push batch: {CandidateCount} candidate(s), {Sent} sent, {Failed} failed",
                readyCandidateIds.Length,
                totalSent,
                totalFailed);
        }

        PruneStaleChannels(staleChannels);
        RequeueDeferredAndRetries(deferredItems, retryItems);
    }

    private void ScheduleTransientRetry(
        Guid itemId,
        Dictionary<Guid, PendingItemState> dueStates,
        Dictionary<Guid, PendingItemState> retryItems)
    {
        if (retryBaseDelay <= TimeSpan.Zero || retryItems.ContainsKey(itemId)) return;
        if (!dueStates.TryGetValue(itemId, out var current)) return;
        if (current.RetryCount >= MaxTransientRetries) return;
        var delay = TimeSpan.FromTicks(retryBaseDelay.Ticks * (1L << current.RetryCount));
        retryItems[itemId] = current with
        {
            RetryCount = current.RetryCount + 1,
            NextEligibleUtc = DateTimeOffset.UtcNow + delay,
        };
    }

    private void RequeueDeferredAndRetries(
        Dictionary<Guid, PendingItemState> deferredItems,
        Dictionary<Guid, PendingItemState> retryItems)
    {
        if (deferredItems.Count == 0 && retryItems.Count == 0) return;
        lock (gate)
        {
            if (disposed) return;
            foreach (var (id, state) in deferredItems)
            {
                pendingItems.TryAdd(id, state);
            }
            foreach (var (id, state) in retryItems)
            {
                // Retry state supersedes deferred wait if both happened in the same pass, unless a fresh update arrived.
                if (!pendingItems.TryGetValue(id, out var existing) || existing.RetryCount > 0)
                {
                    pendingItems[id] = state;
                }
            }
        }
    }

    private IReadOnlyList<BaseItem> GetVisibleItems(User user, Guid[] candidateIds)
    {
        if (candidateIds.Length == 0) return [];

        var userRoot = library.GetUserRootFolder();
        if (userRoot is null) return [];

        // Enforce library containment via IsInAllowedLibraries below rather than AncestorIds in SQL,
        // because newly added items can arrive before BaseItemAncestorIds finishes populating.
        var allowedLibraries = userRoot.GetChildren(user, true)
            .OfType<Folder>()
            .Select(f => f.Id)
            .ToArray();
        if (allowedLibraries.Length == 0) return [];
        var allowedSet = allowedLibraries.ToHashSet();

        var queryResult = library.GetItemsResult(new InternalItemsQuery(user)
        {
            Recursive = true,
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

        if (item.ParentId != Guid.Empty && allowedLibraries.Contains(item.ParentId))
        {
            return true;
        }

        var currentParentId = item.ParentId;
        var visited = new HashSet<Guid> { item.Id };
        for (var depth = 0; depth < 6 && currentParentId != Guid.Empty; depth++)
        {
            if (!visited.Add(currentParentId))
            {
                break;
            }
            if (allowedLibraries.Contains(currentParentId))
            {
                return true;
            }
            var parent = library.GetItemById(currentParentId);
            if (parent is null)
            {
                break;
            }
            if (ContainsAnyFolder(library.GetCollectionFolders(parent), allowedLibraries))
            {
                return true;
            }
            var parentTop = SafeGetTopParent(parent);
            if (parentTop is not null && allowedLibraries.Contains(parentTop.Id))
            {
                return true;
            }
            currentParentId = parent.ParentId;
        }

        return false;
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

    private static bool NeedsMetadataWait(BaseItem item) =>
        item switch
        {
            Episode ep => ep.ParentIndexNumber is null
                || ep.IndexNumber is null
                || LooksLikeRawFilename(ep.Name, ep.Path)
                || (!string.IsNullOrWhiteSpace(ep.Path) && !HasPopulatedMetadata(ep)),
            Movie movie => LooksLikeRawFilename(movie.Name, movie.Path)
                || (!string.IsNullOrWhiteSpace(movie.Path) && (!HasPopulatedMetadata(movie) || !HasPrimaryImage(movie))),
            Series series => LooksLikeRawFilename(series.Name, series.Path)
                || (!string.IsNullOrWhiteSpace(series.Path) && !HasPopulatedMetadata(series)),
            _ => false,
        };

    private static bool HasPrimaryImage(BaseItem item) =>
        item.ImageInfos?.Any(i => i.Type == ImageType.Primary) == true;

    private static bool HasPopulatedMetadata(BaseItem item) =>
        item.DateLastRefreshed > DateTime.MinValue
        || item.ProviderIds is { Count: > 0 }
        || !string.IsNullOrWhiteSpace(item.Overview);

    private static bool HasVideoExtension(string name) =>
        name.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".mov", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".wmv", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeRawFilename(string? name, string? path)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }
        var trimmed = name.Trim();
        if (HasVideoExtension(trimmed) || ReleaseTagRegex().IsMatch(trimmed) || SeasonEpisodeTokenRegex().IsMatch(trimmed))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(path))
        {
            var stem = Path.GetFileNameWithoutExtension(path).Trim();
            if (!string.IsNullOrEmpty(stem) && string.Equals(trimmed, stem, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (!trimmed.Contains(' '))
        {
            var sepCount = 0;
            foreach (var ch in trimmed)
            {
                if (ch is '.' or '_') sepCount++;
            }
            if (sepCount >= 2)
            {
                var segments = trimmed.Split(['.', '_'], StringSplitOptions.RemoveEmptyEntries);
                var longSegments = 0;
                foreach (var seg in segments)
                {
                    if (seg.Length >= 2) longSegments++;
                }
                if (segments.Length >= 3 && longSegments >= 2)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string? TruncateOverview(string? overview)
    {
        if (string.IsNullOrWhiteSpace(overview))
        {
            return null;
        }
        var collapsed = WhitespaceRegex().Replace(overview.Trim(), " ").Trim();
        if (collapsed.Length == 0)
        {
            return null;
        }
        if (collapsed.Length <= MaxOverviewLength)
        {
            return collapsed;
        }
        var cutoff = collapsed.LastIndexOf(' ', MaxOverviewLength - 1);
        if (cutoff < MaxOverviewLength / 2)
        {
            cutoff = MaxOverviewLength - 1;
        }
        return collapsed[..cutoff].TrimEnd() + "…";
    }

    private static int? ToRuntimeMinutes(long? runTimeTicks)
    {
        if (runTimeTicks is not > 0)
        {
            return null;
        }
        var minutes = (int)Math.Round(runTimeTicks.Value / 600_000_000.0);
        return minutes >= 1 ? minutes : null;
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$")]
    private static partial Regex DeviceIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex ChannelIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{16,256}$")]
    private static partial Regex WebhookSecretRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\[\(])(1080p|2160p|720p|480p|4k|web-dl|webrip|bluray|bdrip|remux|hdtv|x264|x265|h264|h265|hevc|av1|aac|dts|atmos|ddp5|10bit|hdr|dv)(?:$|[\s._\-\]\)])", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseTagRegex();

    [GeneratedRegex(@"(?:^|[\s._-])S\d{1,2}[\s._-]*E\d{1,3}(?:$|[\s._-])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisodeTokenRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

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
