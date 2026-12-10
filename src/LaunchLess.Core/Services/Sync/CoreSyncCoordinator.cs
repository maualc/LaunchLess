using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Core.Services.Sync;

public enum CoreConnectivityState
{
    Unknown,
    Available,
    Unavailable
}

public enum CoreSyncDomain
{
    All,
    Library,
    Achievements,
    Metadata,
    Offers,
    PriceWatch,
    Friends
}

public enum CoreSyncFailureCategory
{
    Authentication,
    Permission,
    RateLimited,
    Offline,
    Timeout,
    Protocol,
    Storage,
    Service,
    Cancelled
}

public static class CoreSyncFailureClassifier
{
    public static CoreSyncFailureCategory Classify(Exception error) => error switch
    {
        CoreSteamConnectionRequiredException => CoreSyncFailureCategory.Authentication,
        CoreAchievementProviderException { Kind: AchievementSyncFailureKind.Authentication } => CoreSyncFailureCategory.Authentication,
        CoreAchievementProviderException { Kind: AchievementSyncFailureKind.Permission } => CoreSyncFailureCategory.Permission,
        CoreAchievementProviderException { Kind: AchievementSyncFailureKind.RateLimited } => CoreSyncFailureCategory.RateLimited,
        CoreAchievementProviderException { Kind: AchievementSyncFailureKind.Network or AchievementSyncFailureKind.ServiceUnavailable } => CoreSyncFailureCategory.Service,
        CoreAchievementProviderException { Kind: AchievementSyncFailureKind.Storage } => CoreSyncFailureCategory.Storage,
        EpicApiException { Failure: EpicFailure.Authentication } => CoreSyncFailureCategory.Authentication,
        EpicApiException { Failure: EpicFailure.Permission } => CoreSyncFailureCategory.Permission,
        EpicApiException { Failure: EpicFailure.RateLimited } => CoreSyncFailureCategory.RateLimited,
        EpicApiException { Failure: EpicFailure.Protocol } => CoreSyncFailureCategory.Protocol,
        EpicApiException { Failure: EpicFailure.Storage } => CoreSyncFailureCategory.Storage,
        EpicApiException { Failure: EpicFailure.Service } => CoreSyncFailureCategory.Service,
        OfferApiException { Failure: OfferApiFailure.Authentication } => CoreSyncFailureCategory.Authentication,
        OfferApiException { Failure: OfferApiFailure.Permission } => CoreSyncFailureCategory.Permission,
        OfferApiException { Failure: OfferApiFailure.RateLimited } => CoreSyncFailureCategory.RateLimited,
        OfferApiException { Failure: OfferApiFailure.Protocol } => CoreSyncFailureCategory.Protocol,
        OfferApiException => CoreSyncFailureCategory.Service,
        MetadataProviderException { Failure: MetadataProviderFailure.RateLimited } => CoreSyncFailureCategory.RateLimited,
        MetadataProviderException { Failure: MetadataProviderFailure.Authentication } => CoreSyncFailureCategory.Authentication,
        MetadataProviderException { Failure: MetadataProviderFailure.Network or MetadataProviderFailure.ServiceUnavailable } => CoreSyncFailureCategory.Service,
        MetadataProviderException => CoreSyncFailureCategory.Protocol,
        OperationCanceledException => CoreSyncFailureCategory.Timeout,
        TimeoutException => CoreSyncFailureCategory.Timeout,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => CoreSyncFailureCategory.RateLimited,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => CoreSyncFailureCategory.Authentication,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => CoreSyncFailureCategory.Permission,
        HttpRequestException => CoreSyncFailureCategory.Service,
        UnauthorizedAccessException => CoreSyncFailureCategory.Permission,
        SqliteException => CoreSyncFailureCategory.Storage,
        IOException => CoreSyncFailureCategory.Storage,
        InvalidDataException or JsonException or FormatException => CoreSyncFailureCategory.Protocol,
        _ => CoreSyncFailureCategory.Protocol
    };
}

public sealed record CoreSyncCoordinatorStatus(
    CoreConnectivityState Connectivity,
    bool IsManuallyPaused,
    bool IsPausedForGame,
    bool IsWaitingForNetwork,
    bool IsRunning,
    bool HasPendingManualRequest,
    bool IsInMaintenance,
    string? ActiveProvider,
    string? ActiveDomain = null,
    int Percentage = 0,
    int FailedJobs = 0,
    DateTimeOffset? LastCompletedUtc = null)
{
    public bool IsPaused => IsManuallyPaused || IsPausedForGame;
}

public sealed record CoreSyncStartedEventArgs(
    CoreSyncDomain Domain,
    string? Provider,
    bool IsForced,
    DateTimeOffset StartedAtUtc);

public sealed record CoreSyncCompletedEventArgs(
    CoreSyncDomain Domain,
    string Provider,
    string Kind,
    int ItemsProcessed,
    bool Succeeded,
    CoreSyncFailureCategory? FailureCategory,
    DateTimeOffset CompletedAtUtc,
    string Summary);

/// <summary>
/// Platform-specific store synchronization hook (e.g., Epic, GOG, Xbox, Amazon, Itch, CEF web stores, or plugins).
/// </summary>
public sealed record CoreSyncStoreHook(
    string Provider,
    Func<bool> CanSync,
    Func<CancellationToken, Task<int>> SyncLibraryAsync,
    Func<bool>? CanSyncAchievements = null,
    Func<bool, CancellationToken, Task<int>>? SyncAchievementsAsync = null);

public sealed class CoreSyncCoordinatorOptions
{
    public CoreSteamIntegrationService? SteamIntegration { get; init; }
    public CoreAchievementSyncService? AchievementSync { get; init; }
    public CoreFriendsService? Friends { get; init; }
    public CoreOfferPriceWatchService? OfferPriceWatch { get; init; }
    public IConnectivityMonitor? ConnectivityMonitor { get; init; }
    public TimeProvider? TimeProvider { get; init; }

    public TimeSpan PeriodicInterval { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan ConnectivityPollInterval { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ReconnectDebounce { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan StartupDelay { get; init; } = TimeSpan.Zero;
    public TimeSpan FriendsCadence { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan PriceWatchCadence { get; init; } = TimeSpan.FromHours(4);
    public bool EnableBackgroundLoop { get; init; } = true;

    public IReadOnlyList<CoreSyncStoreHook>? StoreHooks { get; init; }
    public Func<string, bool>? CanSyncLibrary { get; init; }
    public Func<string, CancellationToken, Task<int>>? SyncLibraryAsync { get; init; }
    public Func<string, bool>? CanSyncAchievements { get; init; }
    public Func<string, bool, CancellationToken, Task<int>>? SyncAchievementsAsync { get; init; }
    public Func<CancellationToken, Task<int>>? SyncSteamMetadataAsync { get; init; }
    public Func<CancellationToken, Task<int>>? SyncOffersAsync { get; init; }
    public Func<CancellationToken, Task<bool>>? OffersNeedContinuationAsync { get; init; }
    public Func<CancellationToken, Task<int>>? SyncPriceWatchAsync { get; init; }
    public Func<CancellationToken, Task<int>>? SyncFriendsAsync { get; init; }
    public Func<string>? GetOfferCountryCode { get; init; }
    public Func<IReadOnlySet<string>>? GetOfferStoreIds { get; init; }
}

/// <summary>
/// Cross-platform background synchronization coordinator for libraries, achievements, Steam store metadata,
/// offers, price-watch alerts, and friends. Supports startup sync, periodic online background sync,
/// connectivity-restored debounced triggers, per-domain cancellation and coalescing, maintenance leases,
/// and automatic pause/resume while a game session is active.
/// </summary>
public sealed class CoreSyncCoordinator : IAsyncDisposable
{
    private static readonly string[] BuiltInProviders =
        ["Steam", "Epic", "GOG", "Amazon", "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Itch", "RetroAchievements"];

    private static readonly CoreSyncDomain[] ConcreteDomains =
    [
        CoreSyncDomain.Library,
        CoreSyncDomain.Achievements,
        CoreSyncDomain.Metadata,
        CoreSyncDomain.Offers,
        CoreSyncDomain.PriceWatch,
        CoreSyncDomain.Friends
    ];

    private readonly LibraryStore _store;
    private readonly CoreSteamIntegrationService? _steamIntegration;
    private readonly CoreAchievementSyncService? _achievementSync;
    private readonly CoreFriendsService? _friends;
    private readonly CoreOfferPriceWatchService? _offerPriceWatch;
    private readonly IConnectivityMonitor? _connectivityMonitor;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _periodicInterval;
    private readonly TimeSpan _connectivityPollInterval;
    private readonly TimeSpan _reconnectDebounce;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _friendsCadence;
    private readonly TimeSpan _priceWatchCadence;
    private readonly bool _enableBackgroundLoop;

    private readonly Func<string, bool>? _canSyncLibrary;
    private readonly Func<string, CancellationToken, Task<int>>? _syncLibrary;
    private readonly Func<string, bool>? _canSyncAchievements;
    private readonly Func<string, bool, CancellationToken, Task<int>>? _syncAchievements;
    private readonly Func<CancellationToken, Task<int>>? _syncSteamMetadata;
    private readonly Func<CancellationToken, Task<int>>? _syncOffers;
    private readonly Func<CancellationToken, Task<bool>>? _offersNeedContinuation;
    private readonly Func<CancellationToken, Task<int>>? _syncPriceWatch;
    private readonly Func<CancellationToken, Task<int>>? _syncFriends;
    private readonly Func<string> _getOfferCountryCode;
    private readonly Func<IReadOnlySet<string>> _getOfferStoreIds;

    private readonly ConcurrentDictionary<string, CoreSyncStoreHook> _storeHooks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _providerGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<CoreSyncDomain, DomainSlot> _domainSlots = new();

    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _maintenanceSerial = new(1, 1);
    private readonly SemaphoreSlim _providerSlots = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<string> _activeGameSessions = new(StringComparer.Ordinal);

    private CancellationTokenSource _networkCancellation = new();
    private Task _networkCancellationTask = Task.CompletedTask;
    private CancellationTokenSource _gamePauseCancellation = new();
    private CancellationTokenSource? _debounceCancellation;
    private TaskCompletionSource? _activeTick;
    private Task? _backgroundLoopTask;

    private CoreConnectivityState _connectivity = CoreConnectivityState.Available;
    private bool _started;
    private bool _isManuallyPaused;
    private bool _isPausedForGame;
    private int _anonymousGameSessionCount;
    private bool _forcePending;
    private bool _isInMaintenance;
    private bool _stopping;
    private bool _disposed;
    private long _connectivityGeneration;
    private string? _activeProvider;
    private string? _activeDomain;
    private int _syncWorkTotal;
    private int _syncWorkFinished;
    private int _failedJobs;
    private DateTimeOffset? _lastCompletedUtc;
    private volatile string[] _providers = BuiltInProviders;
    private string[] _pluginProviders = [];

    public CoreSyncCoordinator(LibraryStore store, CoreSyncCoordinatorOptions? options = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        options ??= new CoreSyncCoordinatorOptions();

        _steamIntegration = options.SteamIntegration;
        _achievementSync = options.AchievementSync;
        _friends = options.Friends;
        _offerPriceWatch = options.OfferPriceWatch;
        _connectivityMonitor = options.ConnectivityMonitor;
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
        _periodicInterval = options.PeriodicInterval > TimeSpan.Zero ? options.PeriodicInterval : TimeSpan.FromMinutes(1);
        _connectivityPollInterval = options.ConnectivityPollInterval > TimeSpan.Zero ? options.ConnectivityPollInterval : TimeSpan.FromSeconds(15);
        _reconnectDebounce = options.ReconnectDebounce >= TimeSpan.Zero ? options.ReconnectDebounce : TimeSpan.FromSeconds(3);
        _startupDelay = options.StartupDelay >= TimeSpan.Zero ? options.StartupDelay : TimeSpan.Zero;
        _friendsCadence = options.FriendsCadence > TimeSpan.Zero ? options.FriendsCadence : TimeSpan.FromMinutes(10);
        _priceWatchCadence = options.PriceWatchCadence > TimeSpan.Zero ? options.PriceWatchCadence : TimeSpan.FromHours(4);
        _enableBackgroundLoop = options.EnableBackgroundLoop;

        _canSyncLibrary = options.CanSyncLibrary;
        _syncLibrary = options.SyncLibraryAsync;
        _canSyncAchievements = options.CanSyncAchievements;
        _syncAchievements = options.SyncAchievementsAsync;
        _syncSteamMetadata = options.SyncSteamMetadataAsync;
        _syncOffers = options.SyncOffersAsync;
        _offersNeedContinuation = options.OffersNeedContinuationAsync;
        _syncPriceWatch = options.SyncPriceWatchAsync;
        _syncFriends = options.SyncFriendsAsync;
        _getOfferCountryCode = options.GetOfferCountryCode ?? (() => "US");
        _getOfferStoreIds = options.GetOfferStoreIds ?? (() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        foreach (var domain in ConcreteDomains)
            _domainSlots[domain] = new DomainSlot();

        if (options.StoreHooks is not null)
        {
            foreach (var hook in options.StoreHooks)
            {
                if (hook is not null && !string.IsNullOrWhiteSpace(hook.Provider))
                    _storeHooks[hook.Provider] = hook;
            }
            RebuildProviderList();
        }
    }

    public event Action<CoreSyncStartedEventArgs>? SyncStarted;
    public event Action<CoreSyncCompletedEventArgs>? SyncCompleted;
    public event Action<string, CoreSyncFailureCategory>? SyncFailed;
    public event Action<string>? ReconnectRequired;
    public event Action<CoreSyncCoordinatorStatus>? StatusChanged;

    public bool IsPaused
    {
        get { lock (_stateGate) return _isManuallyPaused; }
        set
        {
            CoreSyncCoordinatorStatus status;
            lock (_stateGate)
            {
                if (_isManuallyPaused == value) return;
                _isManuallyPaused = value;
                status = SnapshotUnsafe();
            }
            RaiseStatus(status);
            if (!value) TryScheduleWork();
        }
    }

    public bool IsPausedForGame
    {
        get { lock (_stateGate) return _isPausedForGame; }
    }

    public bool IsEffectivelyPaused
    {
        get { lock (_stateGate) return _isManuallyPaused || _isPausedForGame; }
    }

    public CoreSyncCoordinatorStatus Status
    {
        get { lock (_stateGate) return SnapshotUnsafe(); }
    }

    public IReadOnlyList<string> RegisteredProviders => _providers;

    public void RegisterStoreHook(CoreSyncStoreHook hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        if (string.IsNullOrWhiteSpace(hook.Provider))
            throw new ArgumentException("Store hook provider name is required.", nameof(hook));

        _storeHooks[hook.Provider] = hook;
        RebuildProviderList();
    }

    public bool UnregisterStoreHook(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return false;
        var removed = _storeHooks.TryRemove(provider, out _);
        if (removed) RebuildProviderList();
        return removed;
    }

    public void SetPluginProviders(IEnumerable<string> pluginProviderIds)
    {
        var extras = (pluginProviderIds ?? [])
            .Where(id => id.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        lock (_stateGate)
        {
            _pluginProviders = extras;
        }
        RebuildProviderList();
    }

    /// <summary>
    /// Starts connectivity monitoring, optional periodic background sync loop, and optional startup sync pass.
    /// </summary>
    public async Task StartAsync(
        bool runStartupSync = true,
        bool waitForStartupSync = false,
        CancellationToken ct = default)
    {
        lock (_stateGate)
        {
            if (_stopping || _disposed)
                throw new ObjectDisposedException(nameof(CoreSyncCoordinator));
            if (_started) return;
            _started = true;
        }

        if (_connectivityMonitor is not null)
            await RefreshConnectivityAsync(ct).ConfigureAwait(false);

        if (_enableBackgroundLoop)
            _backgroundLoopTask = RunBackgroundLoopAsync(_lifetime.Token);

        if (runStartupSync)
        {
            var startupTask = RunStartupSyncAsync(_lifetime.Token);
            if (waitForStartupSync)
                await startupTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Polls <see cref="IConnectivityMonitor"/> (when configured) and applies any state transition.</summary>
    public async Task<CoreConnectivityState> RefreshConnectivityAsync(CancellationToken ct = default)
    {
        if (_connectivityMonitor is null)
            return Status.Connectivity;

        CoreConnectivityState next;
        try
        {
            var stateText = await _connectivityMonitor.GetConnectivityStateAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(stateText) && !string.Equals(stateText, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                next = ParseConnectivityState(stateText);
            }
            else
            {
                var online = await _connectivityMonitor.IsOnlineAsync(ct).ConfigureAwait(false);
                next = online ? CoreConnectivityState.Available : CoreConnectivityState.Unavailable;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Connectivity probe failed; keeping current connectivity state.", error);
            return Status.Connectivity;
        }

        ApplyConnectivityState(next);
        return next;
    }

    /// <summary>Push notification hook for event-driven platform monitors (e.g., Linux NetworkManager D-Bus or Windows NLM).</summary>
    public void NotifyConnectivityChanged(bool isOnline) =>
        ApplyConnectivityState(isOnline ? CoreConnectivityState.Available : CoreConnectivityState.Unavailable);

    public void NotifyConnectivityChanged(CoreConnectivityState state) =>
        ApplyConnectivityState(state);

    public void NotifyConnectivityState(string state) =>
        ApplyConnectivityState(ParseConnectivityState(state));

    public static CoreConnectivityState ParseConnectivityState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return CoreConnectivityState.Unknown;
        return state.Trim().ToLowerInvariant() switch
        {
            "none" or "offline" or "unavailable" or "disconnected" or "limited" => CoreConnectivityState.Unavailable,
            "full" or "portal" or "available" or "online" or "connected" => CoreConnectivityState.Available,
            _ => CoreConnectivityState.Unknown
        };
    }

    /// <summary>Pauses automatic background sync while a game is running. Reference-counted by optional session key.</summary>
    public void NotifyGameStarted(string? sessionKey = null, bool cancelAutomaticSync = true)
    {
        CancellationTokenSource? toCancel = null;
        CoreSyncCoordinatorStatus? status = null;
        lock (_stateGate)
        {
            if (_stopping) return;
            if (string.IsNullOrWhiteSpace(sessionKey))
                _anonymousGameSessionCount++;
            else
                _activeGameSessions.Add(sessionKey);

            if (!_isPausedForGame)
            {
                _isPausedForGame = true;
                if (cancelAutomaticSync)
                    toCancel = _gamePauseCancellation;
                status = SnapshotUnsafe();
            }
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (status is not null)
            RaiseStatus(status);
    }

    /// <summary>Resumes automatic background sync once all active game sessions have ended.</summary>
    public void NotifyGameStopped(string? sessionKey = null)
    {
        CancellationTokenSource? oldGamePause = null;
        Task? activeTick = null;
        Task[] activeDomains = [];
        CoreSyncCoordinatorStatus? status = null;
        var resumed = false;
        lock (_stateGate)
        {
            if (string.IsNullOrWhiteSpace(sessionKey))
                _anonymousGameSessionCount = Math.Max(0, _anonymousGameSessionCount - 1);
            else
                _activeGameSessions.Remove(sessionKey);

            var stillPlaying = _anonymousGameSessionCount > 0 || _activeGameSessions.Count > 0;
            if (!stillPlaying && _isPausedForGame)
            {
                _isPausedForGame = false;
                oldGamePause = _gamePauseCancellation;
                activeTick = _activeTick?.Task;
                activeDomains = _domainSlots.Values.Select(s => s.ActiveTask).Where(t => t is not null).Cast<Task>().ToArray();
                _gamePauseCancellation = new CancellationTokenSource();
                status = SnapshotUnsafe();
                resumed = true;
            }
        }

        if (oldGamePause is not null)
            _ = DisposeSourceWhenTasksCompleteAsync(oldGamePause, cancelFirst: false, activeTick, activeDomains);
        if (status is not null)
            RaiseStatus(status);
        if (resumed)
            TryScheduleWork();
    }

    /// <summary>Convenience toggle for callers tracking a single boolean game-running state.</summary>
    public void SetGameRunning(bool isRunning, bool cancelAutomaticSync = true)
    {
        const string defaultKey = "__default_game_session__";
        if (isRunning) NotifyGameStarted(defaultKey, cancelAutomaticSync);
        else NotifyGameStopped(defaultKey);
    }

    public bool CancelPendingManualSync()
    {
        CoreSyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (!_forcePending) return false;
            _forcePending = false;
            status = SnapshotUnsafe();
        }
        RaiseStatus(status);
        return true;
    }

    public async Task PauseAndWaitAsync(CancellationToken ct = default)
    {
        IsPaused = true;
        await WaitForActiveTickAsync(ct).ConfigureAwait(false);
    }

    public void Resume() => IsPaused = false;

    /// <summary>
    /// Cancels any currently running work for <paramref name="domain"/> without interrupting other sync domains.
    /// Passing <see cref="CoreSyncDomain.All"/> cancels all concrete domains.
    /// </summary>
    public void CancelDomain(CoreSyncDomain domain)
    {
        if (domain == CoreSyncDomain.All)
        {
            foreach (var d in ConcreteDomains)
                CancelSingleDomain(d);
            return;
        }
        CancelSingleDomain(domain);
    }

    /// <summary>Blocks all automatic and forced sync passes until the returned lease is disposed.</summary>
    public async Task<IAsyncDisposable> EnterMaintenanceAsync(CancellationToken ct = default)
    {
        await _maintenanceSerial.WaitAsync(ct).ConfigureAwait(false);
        Task? active;
        Task[] activeDomains;
        CoreSyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (_stopping)
            {
                _maintenanceSerial.Release();
                throw new ObjectDisposedException(nameof(CoreSyncCoordinator));
            }
            _isInMaintenance = true;
            active = _activeTick?.Task;
            activeDomains = _domainSlots.Values.Select(s => s.ActiveTask).Where(t => t is not null).Cast<Task>().ToArray();
            status = SnapshotUnsafe();
        }

        RaiseStatus(status);
        try
        {
            if (active is not null) await active.WaitAsync(ct).ConfigureAwait(false);
            if (activeDomains.Length > 0) await Task.WhenAll(activeDomains).WaitAsync(ct).ConfigureAwait(false);
            return new MaintenanceLease(this);
        }
        catch
        {
            ReleaseMaintenance();
            throw;
        }
    }

    public async Task RecordManualLibrarySuccessAsync(string provider, int items, CancellationToken ct = default)
    {
        var intervalText = await _store.GetPreferenceAsync("sync.intervalHours", ct).ConfigureAwait(false) ?? "4";
        var interval = int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) && hours is 1 or 4 or 12 or 24 ? hours : 4;
        await RecordManualSyncSuccessAsync("library", provider, items, TimeSpan.FromHours(interval), ct).ConfigureAwait(false);
    }

    public async Task RecordManualSyncSuccessAsync(string kind, string provider, int items, TimeSpan cadence, CancellationToken ct = default)
    {
        var job = await _store.GetSyncJobAsync(kind, provider, ct: ct).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var runId = Guid.NewGuid().ToString("N");
        await _store.StartSyncRunAsync(runId, kind, provider, now, ct).ConfigureAwait(false);
        await _store.FinishSyncRunAsync(runId, "Succeeded", items, null, ct).ConfigureAwait(false);
        await _store.SaveSyncJobAsync(kind, provider, "", now, "Succeeded", (job?.Attempts ?? 0) + 1, cadence: cadence, ct: ct).ConfigureAwait(false);
    }

    public Task SyncNowAsync(CancellationToken ct = default) => TickAsync(force: true, ct);

    /// <summary>
    /// Runs a coalesced, independently cancellable sync for a specific domain (e.g., Friends, Offers, PriceWatch, Library, Achievements, Metadata).
    /// Passing <see cref="CoreSyncDomain.All"/> delegates to <see cref="TickAsync"/>.
    /// </summary>
    public async Task SyncDomainAsync(
        CoreSyncDomain domain,
        bool force = true,
        string? providerFilter = null,
        CancellationToken ct = default)
    {
        if (domain == CoreSyncDomain.All)
        {
            await TickAsync(force, ct).ConfigureAwait(false);
            return;
        }

        Task runningTask;
        lock (_stateGate)
        {
            if (_stopping || _isInMaintenance || _connectivity == CoreConnectivityState.Unavailable || _debounceCancellation is not null)
                return;
            if (!force && (_isManuallyPaused || _isPausedForGame))
                return;

            var slot = _domainSlots[domain];
            if (slot.ActiveTask is { IsCompleted: false } existing)
            {
                if (force)
                {
                    slot.PendingForce = true;
                    slot.PendingProviderFilter = providerFilter is null || slot.PendingProviderFilter is null
                        ? null
                        : string.Equals(slot.PendingProviderFilter, providerFilter, StringComparison.OrdinalIgnoreCase)
                            ? providerFilter
                            : null;
                }
                runningTask = existing;
            }
            else
            {
                slot.PendingForce = false;
                slot.PendingProviderFilter = null;
                runningTask = slot.ActiveTask = RunDomainLoopAsync(domain, slot, force, providerFilter, ct);
            }
        }

        if (ct.CanBeCanceled)
            await runningTask.WaitAsync(ct).ConfigureAwait(false);
        else
            await runningTask.ConfigureAwait(false);
    }

    public async Task TickAsync(bool force = false, CancellationToken ct = default)
    {
        TaskCompletionSource? completion;
        CancellationToken networkToken;
        CancellationToken gamePauseToken;
        bool runForced;
        CoreSyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (force) _forcePending = true;
            if (_stopping || _isInMaintenance || _connectivity == CoreConnectivityState.Unavailable
                || _debounceCancellation is not null || _activeTick is not null)
            {
                status = SnapshotUnsafe();
                completion = null;
                networkToken = default;
                gamePauseToken = default;
                runForced = false;
            }
            else
            {
                runForced = _forcePending;
                if (!runForced && (_isManuallyPaused || _isPausedForGame))
                {
                    status = SnapshotUnsafe();
                    completion = null;
                    networkToken = default;
                    gamePauseToken = default;
                }
                else
                {
                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _activeTick = completion;
                    networkToken = _networkCancellation.Token;
                    gamePauseToken = _gamePauseCancellation.Token;
                    _forcePending = false;
                    _failedJobs = 0;
                    status = SnapshotUnsafe();
                }
            }
        }

        RaiseStatus(status);
        if (completion is null) return;

        var currentForce = runForced;
        try
        {
            while (true)
            {
                using var linked = currentForce
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, networkToken, _lifetime.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, networkToken, gamePauseToken, _lifetime.Token);
                var token = linked.Token;

                RaiseSyncStarted(new CoreSyncStartedEventArgs(CoreSyncDomain.All, null, currentForce, _timeProvider.GetUtcNow()));
                await ExecutePassAsync(currentForce, token, networkToken, ct, currentForce ? CancellationToken.None : gamePauseToken).ConfigureAwait(false);

                lock (_stateGate)
                {
                    if (_forcePending && !_stopping && !_isInMaintenance && _connectivity != CoreConnectivityState.Unavailable)
                    {
                        _forcePending = false;
                        currentForce = true;
                        continue;
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
            && (networkToken.IsCancellationRequested || IsNetworkUnavailable() || _lifetime.IsCancellationRequested))
        {
            if (currentForce && !_lifetime.IsCancellationRequested)
            {
                lock (_stateGate) _forcePending = true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !currentForce && gamePauseToken.IsCancellationRequested)
        {
            // Automatic background pass paused because a game started.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            ReportFailure("Sync", CoreSyncFailureClassifier.Classify(error));
        }
        finally
        {
            lock (_stateGate)
            {
                _activeProvider = null;
                _activeDomain = null;
                if (ReferenceEquals(_activeTick, completion)) _activeTick = null;
                status = SnapshotUnsafe();
            }
            completion.TrySetResult();
            RaiseStatus(status);
            TrySchedulePendingForce();
        }
    }

    private async Task RunStartupSyncAsync(CancellationToken ct)
    {
        try
        {
            if (_startupDelay > TimeSpan.Zero)
                await Task.Delay(_startupDelay, _timeProvider, ct).ConfigureAwait(false);
            if (!ct.IsCancellationRequested)
                await TickAsync(force: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Startup sync failed unexpectedly.", error);
        }
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        var wakeInterval = _connectivityMonitor is not null && _connectivityPollInterval < _periodicInterval
            ? _connectivityPollInterval
            : _periodicInterval;
        var lastPeriodicTick = _timeProvider.GetUtcNow();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(wakeInterval, _timeProvider, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                if (_connectivityMonitor is not null)
                    await RefreshConnectivityAsync(ct).ConfigureAwait(false);

                var now = _timeProvider.GetUtcNow();
                if (now - lastPeriodicTick >= _periodicInterval)
                {
                    lastPeriodicTick = now;
                    await TickAsync(force: false, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Background sync loop stopped unexpectedly.", error);
        }
    }

    private async Task RunDomainLoopAsync(
        CoreSyncDomain domain,
        DomainSlot slot,
        bool force,
        string? providerFilter,
        CancellationToken callerToken)
    {
        var currentForce = force;
        var currentFilter = providerFilter;
        try
        {
            while (true)
            {
                CancellationToken networkToken;
                CancellationToken gamePauseToken;
                CancellationToken domainToken;
                lock (_stateGate)
                {
                    if (_stopping || _isInMaintenance || _connectivity == CoreConnectivityState.Unavailable)
                        break;
                    networkToken = _networkCancellation.Token;
                    gamePauseToken = _gamePauseCancellation.Token;
                    domainToken = slot.CurrentCts.Token;
                }

                using var linked = currentForce
                    ? CancellationTokenSource.CreateLinkedTokenSource(callerToken, networkToken, domainToken, _lifetime.Token)
                    : CancellationTokenSource.CreateLinkedTokenSource(callerToken, networkToken, gamePauseToken, domainToken, _lifetime.Token);

                RaiseSyncStarted(new CoreSyncStartedEventArgs(domain, currentFilter, currentForce, _timeProvider.GetUtcNow()));
                SetActiveWork(currentFilter ?? domain.ToString(), domain.ToString());
                try
                {
                    await ExecuteSingleDomainAsync(
                        domain,
                        currentForce,
                        currentFilter,
                        linked.Token,
                        networkToken,
                        callerToken,
                        domainToken,
                        currentForce ? CancellationToken.None : gamePauseToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (domainToken.IsCancellationRequested && !callerToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
                {
                    // Per-domain cancellation completed cleanly.
                }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested
                    && (networkToken.IsCancellationRequested || IsNetworkUnavailable() || _lifetime.IsCancellationRequested || (!currentForce && gamePauseToken.IsCancellationRequested)))
                {
                    // Network loss, game start, or shutdown interrupted this domain.
                    break;
                }
                finally
                {
                    SetActiveWork(null, null);
                }

                lock (_stateGate)
                {
                    if (slot.PendingForce && !_stopping && !_isInMaintenance && _connectivity != CoreConnectivityState.Unavailable)
                    {
                        slot.PendingForce = false;
                        currentForce = true;
                        currentFilter = slot.PendingProviderFilter;
                        slot.PendingProviderFilter = null;
                        continue;
                    }
                    break;
                }
            }
        }
        finally
        {
            lock (_stateGate)
            {
                slot.ActiveTask = null;
                slot.PendingForce = false;
                slot.PendingProviderFilter = null;
            }
            RaiseStatus(Status);
        }
    }

    private async Task ExecutePassAsync(
        bool force,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken gamePauseToken)
    {
        var syncSetting = await _store.GetPreferenceAsync("sync.enabled", ct).ConfigureAwait(false);
        var librarySyncEnabled = force || !bool.TryParse(syncSetting ?? "true", out var enabled) || enabled;
        var offersSetting = await _store.GetPreferenceAsync("offers.autoRefresh", ct).ConfigureAwait(false);
        var offersEnabled = force || !bool.TryParse(offersSetting ?? "true", out var autoRefresh) || autoRefresh;

        var steamDefaultAvailable = await IsDefaultSteamSyncAvailableAsync(ct).ConfigureAwait(false);
        var providersForPass = librarySyncEnabled
            ? _providers.Where(p => CanSyncProviderLibrary(p, steamDefaultAvailable) || CanSyncProviderAchievements(p)).ToArray()
            : [];
        var hasMetadata = librarySyncEnabled && HasSteamMetadataHandler();
        var standaloneSteamMetadata = hasMetadata && !CanSyncProviderLibrary("Steam", steamDefaultAvailable);
        var hasOffers = offersEnabled && _syncOffers is not null;
        var hasPriceWatch = offersEnabled && HasPriceWatchHandler();
        var hasFriends = HasFriendsHandler();

        lock (_stateGate)
        {
            _syncWorkFinished = 0;
            _syncWorkTotal = providersForPass.Sum(provider =>
                (CanSyncProviderLibrary(provider, steamDefaultAvailable) ? 1 : 0)
                + (CanSyncProviderAchievements(provider) ? (force ? 1 : 2) : 0)
                + (string.Equals(provider, "Steam", StringComparison.OrdinalIgnoreCase) && CanSyncProviderLibrary(provider, steamDefaultAvailable) && hasMetadata ? 1 : 0))
                + (standaloneSteamMetadata ? 1 : 0)
                + (hasOffers ? 1 : 0)
                + (hasPriceWatch ? 1 : 0)
                + (hasFriends ? 1 : 0);
        }

        var jobs = new List<Task>();
        if (librarySyncEnabled)
        {
            jobs.AddRange(providersForPass.Select(provider =>
                RunProviderAsync(provider, force, steamDefaultAvailable, includeMetadata: hasMetadata, ct, networkToken, callerToken, gamePauseToken)));
            if (standaloneSteamMetadata)
                jobs.Add(RunDomainScopedAsync(CoreSyncDomain.Metadata, ct, (domainCt, domainToken) =>
                    RunSteamMetadataIfDueAsync(force, domainCt, networkToken, callerToken, domainToken, gamePauseToken)));
        }

        if (hasOffers || hasPriceWatch)
        {
            jobs.Add(RunOffersAndPriceWatchAsync(hasOffers, hasPriceWatch, force, ct, networkToken, callerToken, gamePauseToken));
        }

        if (hasFriends)
        {
            jobs.Add(RunDomainScopedAsync(CoreSyncDomain.Friends, ct, (domainCt, domainToken) =>
                RunFriendsIfDueAsync(force, domainCt, networkToken, callerToken, domainToken, gamePauseToken)));
        }

        if (jobs.Count > 0)
            await Task.WhenAll(jobs).ConfigureAwait(false);

        lock (_stateGate)
        {
            _syncWorkFinished = _syncWorkTotal;
            _lastCompletedUtc = _timeProvider.GetUtcNow();
        }
        RaiseStatus(Status);
    }

    private async Task ExecuteSingleDomainAsync(
        CoreSyncDomain domain,
        bool force,
        string? providerFilter,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken)
    {
        switch (domain)
        {
            case CoreSyncDomain.Library:
            {
                var steamDefault = await IsDefaultSteamSyncAvailableAsync(ct).ConfigureAwait(false);
                var targets = _providers
                    .Where(p => providerFilter is null || string.Equals(p, providerFilter, StringComparison.OrdinalIgnoreCase))
                    .Where(p => CanSyncProviderLibrary(p, steamDefault))
                    .ToArray();
                foreach (var provider in targets)
                {
                    await RunWithProviderLockAsync(provider, CoreSyncDomain.Library, ct, async () =>
                    {
                        var interval = await ReadLibraryIntervalHoursAsync(ct).ConfigureAwait(false);
                        await RunTrackedJobAsync(CoreSyncDomain.Library, "library", provider, TimeSpan.FromHours(interval), force,
                            token => InvokeLibrarySyncAsync(provider, token),
                            ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }
                break;
            }
            case CoreSyncDomain.Achievements:
            {
                var targets = _providers
                    .Where(p => providerFilter is null || string.Equals(p, providerFilter, StringComparison.OrdinalIgnoreCase))
                    .Where(CanSyncProviderAchievements)
                    .ToArray();
                foreach (var provider in targets)
                {
                    await RunWithProviderLockAsync(provider, CoreSyncDomain.Achievements, ct, async () =>
                    {
                        if (force)
                        {
                            await RunTrackedJobAsync(CoreSyncDomain.Achievements, "achievements-weekly", provider, TimeSpan.FromDays(7), true,
                                token => InvokeAchievementSyncAsync(provider, full: true, token),
                                ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await RunTrackedJobAsync(CoreSyncDomain.Achievements, "achievements-daily", provider, TimeSpan.FromDays(1), false,
                                token => InvokeAchievementSyncAsync(provider, full: false, token),
                                ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                            await RunTrackedJobAsync(CoreSyncDomain.Achievements, "achievements-weekly", provider, TimeSpan.FromDays(7), false,
                                token => InvokeAchievementSyncAsync(provider, full: true, token),
                                ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                        }
                    }).ConfigureAwait(false);
                }
                break;
            }
            case CoreSyncDomain.Metadata:
                if (HasSteamMetadataHandler())
                    await RunSteamMetadataIfDueAsync(force, ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                break;
            case CoreSyncDomain.Offers:
                if (_syncOffers is not null)
                    await RunOffersIfDueAsync(force, ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                break;
            case CoreSyncDomain.PriceWatch:
                if (HasPriceWatchHandler())
                    await RunPriceWatchIfDueAsync(force, ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                break;
            case CoreSyncDomain.Friends:
                if (HasFriendsHandler())
                    await RunFriendsIfDueAsync(force, ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task RunDomainScopedAsync(
        CoreSyncDomain domain,
        CancellationToken passToken,
        Func<CancellationToken, CancellationToken, Task> work)
    {
        CancellationToken domainToken;
        lock (_stateGate) domainToken = _domainSlots[domain].CurrentCts.Token;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(passToken, domainToken);
        try
        {
            await work(linked.Token, domainToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (domainToken.IsCancellationRequested && !passToken.IsCancellationRequested)
        {
            // Domain was cancelled independently; let the rest of the pass continue.
        }
    }

    private async Task RunOffersAndPriceWatchAsync(
        bool runOffers,
        bool runPriceWatch,
        bool force,
        CancellationToken passToken,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken gamePauseToken)
    {
        if (runOffers)
        {
            await RunDomainScopedAsync(CoreSyncDomain.Offers, passToken, (domainCt, domainToken) =>
                RunOffersIfDueAsync(force, domainCt, networkToken, callerToken, domainToken, gamePauseToken)).ConfigureAwait(false);
        }

        if (runPriceWatch && !passToken.IsCancellationRequested)
        {
            await RunDomainScopedAsync(CoreSyncDomain.PriceWatch, passToken, (domainCt, domainToken) =>
                RunPriceWatchIfDueAsync(force, domainCt, networkToken, callerToken, domainToken, gamePauseToken)).ConfigureAwait(false);
        }
    }

    private async Task RunProviderAsync(
        string provider,
        bool force,
        bool steamDefaultAvailable,
        bool includeMetadata,
        CancellationToken passToken,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken gamePauseToken)
    {
        var canLib = CanSyncProviderLibrary(provider, steamDefaultAvailable);
        var canAch = CanSyncProviderAchievements(provider);
        var canMeta = includeMetadata && string.Equals(provider, "Steam", StringComparison.OrdinalIgnoreCase) && canLib;

        await RunWithProviderLockAsync(provider, CoreSyncDomain.Library, passToken, async () =>
        {
            var interval = await ReadLibraryIntervalHoursAsync(passToken).ConfigureAwait(false);
            if (canLib)
            {
                await RunDomainScopedAsync(CoreSyncDomain.Library, passToken, (domainCt, domainToken) =>
                    RunTrackedJobAsync(CoreSyncDomain.Library, "library", provider, TimeSpan.FromHours(interval), force,
                        token => InvokeLibrarySyncAsync(provider, token),
                        domainCt, networkToken, callerToken, domainToken, gamePauseToken)).ConfigureAwait(false);
            }

            if (canAch)
            {
                await RunDomainScopedAsync(CoreSyncDomain.Achievements, passToken, async (domainCt, domainToken) =>
                {
                    if (force)
                    {
                        await RunTrackedJobAsync(CoreSyncDomain.Achievements, "achievements-weekly", provider, TimeSpan.FromDays(7), true,
                            token => InvokeAchievementSyncAsync(provider, full: true, token),
                            domainCt, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await RunTrackedJobAsync(CoreSyncDomain.Achievements, "achievements-daily", provider, TimeSpan.FromDays(1), false,
                            token => InvokeAchievementSyncAsync(provider, full: false, token),
                            domainCt, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                        await RunTrackedJobAsync(CoreSyncDomain.Achievements, "achievements-weekly", provider, TimeSpan.FromDays(7), false,
                            token => InvokeAchievementSyncAsync(provider, full: true, token),
                            domainCt, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
            }

            if (canMeta)
            {
                await RunDomainScopedAsync(CoreSyncDomain.Metadata, passToken, (domainCt, domainToken) =>
                    RunTrackedJobAsync(CoreSyncDomain.Metadata, "metadata", "Steam", TimeSpan.FromMinutes(1), false,
                        InvokeSteamMetadataSyncAsync,
                        domainCt, networkToken, callerToken, domainToken, gamePauseToken)).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private Task RunSteamMetadataIfDueAsync(
        bool force,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken) =>
        RunWithProviderLockAsync("Steam", CoreSyncDomain.Metadata, ct, () =>
            RunTrackedJobAsync(CoreSyncDomain.Metadata, "metadata", "Steam", TimeSpan.FromMinutes(1), force,
                InvokeSteamMetadataSyncAsync,
                ct, networkToken, callerToken, domainToken, gamePauseToken));

    private Task RunOffersIfDueAsync(
        bool force,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken) =>
        RunWithProviderLockAsync("Offers", CoreSyncDomain.Offers, ct, async () =>
        {
            var cadence = TimeSpan.FromHours(4);
            if (_offersNeedContinuation is not null)
            {
                try
                {
                    if (await _offersNeedContinuation(ct).ConfigureAwait(false))
                        cadence = TimeSpan.FromMinutes(2);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Offers continuation check failed.", error); }
            }

            await RunTrackedJobAsync(CoreSyncDomain.Offers, "offers-refresh", "Offers", cadence, force,
                token => _syncOffers!(token),
                ct, networkToken, callerToken, domainToken, gamePauseToken).ConfigureAwait(false);
        });

    private Task RunPriceWatchIfDueAsync(
        bool force,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken) =>
        RunWithProviderLockAsync("PriceWatch", CoreSyncDomain.PriceWatch, ct, () =>
            RunTrackedJobAsync(CoreSyncDomain.PriceWatch, "offers-price-watch", "Offers", _priceWatchCadence, force,
                InvokePriceWatchSyncAsync,
                ct, networkToken, callerToken, domainToken, gamePauseToken));

    private Task RunFriendsIfDueAsync(
        bool force,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken) =>
        RunWithProviderLockAsync("Friends", CoreSyncDomain.Friends, ct, () =>
            RunTrackedJobAsync(CoreSyncDomain.Friends, "friends", "Friends", _friendsCadence, force,
                InvokeFriendsSyncAsync,
                ct, networkToken, callerToken, domainToken, gamePauseToken));

    private async Task RunWithProviderLockAsync(string provider, CoreSyncDomain domain, CancellationToken ct, Func<Task> action)
    {
        var serializeWithLibrarySlot = domain is CoreSyncDomain.Library or CoreSyncDomain.Achievements or CoreSyncDomain.Metadata;
        var acquiredSlot = false;
        var acquiredProvider = false;
        SemaphoreSlim? gate = null;
        try
        {
            if (serializeWithLibrarySlot)
            {
                await _providerSlots.WaitAsync(ct).ConfigureAwait(false);
                acquiredSlot = true;
            }
            gate = _providerGates.GetOrAdd(provider, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            acquiredProvider = true;
            SetActiveWork(provider, domain.ToString());
            await action().ConfigureAwait(false);
        }
        finally
        {
            if (acquiredProvider) gate!.Release();
            if (acquiredSlot) _providerSlots.Release();
            SetActiveWork(null, null);
        }
    }

    private async Task RunTrackedJobAsync(
        CoreSyncDomain domain,
        string kind,
        string provider,
        TimeSpan cadence,
        bool force,
        Func<CancellationToken, Task<int>> action,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken)
    {
        try
        {
            await RunJobIfDueAsync(domain, kind, provider, cadence, force, action, ct, networkToken, callerToken, domainToken, gamePauseToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CoreSyncCoordinatorStatus status;
            lock (_stateGate)
            {
                _syncWorkFinished++;
                status = SnapshotUnsafe();
            }
            RaiseStatus(status);
        }
    }

    private async Task RunJobIfDueAsync(
        CoreSyncDomain domain,
        string kind,
        string provider,
        TimeSpan cadence,
        bool force,
        Func<CancellationToken, Task<int>> action,
        CancellationToken ct,
        CancellationToken networkToken,
        CancellationToken callerToken,
        CancellationToken domainToken,
        CancellationToken gamePauseToken)
    {
        var job = await _store.GetSyncJobAsync(kind, provider, ct: ct).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var dueAt = job?.State == "Failed" ? job.DueAtUtc : job?.LastRunAtUtc?.Add(cadence) ?? job?.DueAtUtc;
        if (!force && job?.State != "Pending" && dueAt is { } due && due > now)
            return;

        var startedAt = _timeProvider.GetUtcNow();
        var runId = Guid.NewGuid().ToString("N");
        var attempts = job?.Attempts ?? 0;
        var runStarted = false;
        var callStarted = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            await _store.StartSyncRunAsync(runId, kind, provider, startedAt, CancellationToken.None).ConfigureAwait(false);
            runStarted = true;
            await _store.SaveSyncJobAsync(kind, provider, "", job?.LastRunAtUtc, "Running", attempts + 1, cadence: cadence, ct: CancellationToken.None).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            callStarted = true;
            var processed = await action(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var completedAt = _timeProvider.GetUtcNow();
            await _store.SaveSyncJobAsync(kind, provider, "", completedAt, "Succeeded", attempts + 1, cadence: cadence, ct: CancellationToken.None).ConfigureAwait(false);
            await _store.FinishSyncRunAsync(runId, "Succeeded", processed, null, CancellationToken.None).ConfigureAwait(false);
            lock (_stateGate) _lastCompletedUtc = completedAt;

            RaiseSyncCompleted(new CoreSyncCompletedEventArgs(
                domain,
                provider,
                kind,
                processed,
                Succeeded: true,
                FailureCategory: null,
                completedAt,
                $"{provider} · {kind} · {processed}"));
        }
        catch (OperationCanceledException) when (IsNetworkInterruption(networkToken, callerToken, domainToken))
        {
            if (runStarted)
                await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "offline").ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (gamePauseToken.IsCancellationRequested && !callerToken.IsCancellationRequested && !domainToken.IsCancellationRequested)
        {
            if (runStarted)
                await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "game-running").ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (runStarted)
                await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "cancelled").ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            var failureCategory = IsNetworkUnavailable() && error is (HttpRequestException or IOException)
                ? CoreSyncFailureCategory.Offline
                : CoreSyncFailureClassifier.Classify(error);
            var needsReconnect = failureCategory == CoreSyncFailureCategory.Authentication;
            var providerPolicyError = failureCategory is CoreSyncFailureCategory.Authentication
                or CoreSyncFailureCategory.Permission
                or CoreSyncFailureCategory.RateLimited
                or CoreSyncFailureCategory.Protocol
                or CoreSyncFailureCategory.Storage;

            if (ct.IsCancellationRequested && !providerPolicyError)
            {
                var interruption = IsNetworkInterruption(networkToken, callerToken, domainToken)
                    ? "offline"
                    : gamePauseToken.IsCancellationRequested ? "game-running" : "cancelled";
                if (runStarted)
                    await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, interruption).ConfigureAwait(false);
                throw new OperationCanceledException("Sync was interrupted before saving the result.", error, ct);
            }

            var transportFailure = failureCategory is CoreSyncFailureCategory.Service or CoreSyncFailureCategory.Timeout or CoreSyncFailureCategory.Offline;
            if (IsNetworkUnavailable() && transportFailure && !providerPolicyError)
            {
                if (runStarted)
                    await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "offline").ConfigureAwait(false);
                throw new OperationCanceledException("Network connectivity is unavailable.", error, networkToken);
            }

            var category = failureCategory.ToString();
            var retryCadence = failureCategory == CoreSyncFailureCategory.RateLimited
                ? TimeSpan.FromMinutes(5)
                : transportFailure ? TimeSpan.FromMinutes(2) : cadence;

            var completedAt = _timeProvider.GetUtcNow();
            await _store.SaveSyncJobAsync(kind, provider, "", startedAt, needsReconnect ? "NeedsReconnect" : "Failed", attempts + (callStarted ? 1 : 0), category, retryCadence, CancellationToken.None).ConfigureAwait(false);
            if (runStarted)
                await _store.FinishSyncRunAsync(runId, needsReconnect ? "NeedsReconnect" : "Failed", 0, category, CancellationToken.None).ConfigureAwait(false);
            if (needsReconnect && job?.State != "NeedsReconnect")
                RaiseReconnectRequired(provider);

            ReportFailure(provider, failureCategory);
            RaiseSyncCompleted(new CoreSyncCompletedEventArgs(
                domain,
                provider,
                kind,
                0,
                Succeeded: false,
                FailureCategory: failureCategory,
                completedAt,
                $"{provider} · {kind} · {category}"));
        }
    }

    private async Task<bool> IsDefaultSteamSyncAvailableAsync(CancellationToken ct)
    {
        if (_steamIntegration is null || _canSyncLibrary is not null || _storeHooks.ContainsKey("Steam"))
            return false;

        var steamId = await _store.GetPreferenceAsync(CoreSteamCredentialStore.SteamIdPreferenceKey, ct).ConfigureAwait(false);
        if (CoreSteamCredentialStore.IsValidSteamId64(steamId))
            return true;

        var webSession = await _store.GetPreferenceAsync(CoreSteamCredentialStore.WebSessionPreferenceKey, ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(webSession);
    }

    private bool CanSyncProviderLibrary(string provider, bool steamDefaultAvailable)
    {
        if (_storeHooks.TryGetValue(provider, out var hook))
            return hook.CanSync();
        if (_canSyncLibrary is not null)
            return _canSyncLibrary(provider);
        return string.Equals(provider, "Steam", StringComparison.OrdinalIgnoreCase) && steamDefaultAvailable;
    }

    private bool CanSyncProviderAchievements(string provider)
    {
        if (_storeHooks.TryGetValue(provider, out var hook) && hook.CanSyncAchievements is not null)
            return hook.CanSyncAchievements();
        if (_canSyncAchievements is not null)
            return _canSyncAchievements(provider);
        return _achievementSync is not null && _achievementSync.IsProviderAvailable(provider);
    }

    private bool HasSteamMetadataHandler() =>
        _syncSteamMetadata is not null || _steamIntegration is not null;

    private bool HasPriceWatchHandler() =>
        _syncPriceWatch is not null || _offerPriceWatch is not null;

    private bool HasFriendsHandler() =>
        _syncFriends is not null || _friends is not null;

    private async Task<int> InvokeLibrarySyncAsync(string provider, CancellationToken ct)
    {
        if (_storeHooks.TryGetValue(provider, out var hook))
            return await hook.SyncLibraryAsync(ct).ConfigureAwait(false);
        if (_syncLibrary is not null)
            return await _syncLibrary(provider, ct).ConfigureAwait(false);
        if (string.Equals(provider, "Steam", StringComparison.OrdinalIgnoreCase) && _steamIntegration is not null)
        {
            var report = await _steamIntegration.SyncConnectedLibraryAsync(ct).ConfigureAwait(false);
            return report.TotalGames;
        }
        return 0;
    }

    private async Task<int> InvokeAchievementSyncAsync(string provider, bool full, CancellationToken ct)
    {
        if (_storeHooks.TryGetValue(provider, out var hook) && hook.SyncAchievementsAsync is not null)
            return await hook.SyncAchievementsAsync(full, ct).ConfigureAwait(false);
        if (_syncAchievements is not null)
            return await _syncAchievements(provider, full, ct).ConfigureAwait(false);
        if (_achievementSync is null)
            return 0;

        if (string.Equals(provider, "RetroAchievements", StringComparison.OrdinalIgnoreCase))
        {
            var raBatch = await _achievementSync.SyncAllTitlesAsync("RetroAchievements", AchievementMode.Softcore, ct: ct, forceRefresh: full).ConfigureAwait(false);
            return raBatch.Updated;
        }

        var candidates = await _store.GetAchievementSyncCandidatesAsync(ct).ConfigureAwait(false);
        var copies = candidates
            .Where(c => string.Equals(c.Store, provider, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (copies.Length == 0)
        {
            var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
            copies = games
                .SelectMany(g => g.SourceCopies)
                .Where(c => !c.IsRetired && string.Equals(c.Store, provider, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
        if (copies.Length == 0) return 0;

        var batch = await _achievementSync.SyncAllAsync(copies, ct: ct, forceRefresh: full).ConfigureAwait(false);
        if (batch.Failed > 0)
            AppDiagnosticsLog.Warning("CoreSyncCoordinator", $"{provider} achievement sync finished with {batch.Failed} failure(s) out of {batch.Total} (updated={batch.Updated}, cached={batch.Cached}, failure={batch.FailureKind}).");
        return batch.Updated;
    }

    private Task<int> InvokeSteamMetadataSyncAsync(CancellationToken ct)
    {
        if (_syncSteamMetadata is not null)
            return _syncSteamMetadata(ct);
        if (_steamIntegration is not null)
            return _steamIntegration.EnrichPendingStoreMetadataAsync(ct);
        return Task.FromResult(0);
    }

    private async Task<int> InvokePriceWatchSyncAsync(CancellationToken ct)
    {
        if (_syncPriceWatch is not null)
            return await _syncPriceWatch(ct).ConfigureAwait(false);
        if (_offerPriceWatch is null)
            return 0;

        var result = await _offerPriceWatch.CheckAsync(_getOfferCountryCode(), _getOfferStoreIds(), ct).ConfigureAwait(false);
        return result.CheckedGames;
    }

    private async Task<int> InvokeFriendsSyncAsync(CancellationToken ct)
    {
        if (_syncFriends is not null)
            return await _syncFriends(ct).ConfigureAwait(false);
        if (_friends is null)
            return 0;

        if (!_friends.IsStarted)
            await _friends.StartAsync(ct, waitForInitialRefresh: true).ConfigureAwait(false);
        else
            await _friends.RefreshAsync(lists: true, ct).ConfigureAwait(false);
        return _friends.TotalCount;
    }

    private async Task<int> ReadLibraryIntervalHoursAsync(CancellationToken ct)
    {
        var intervalText = await _store.GetPreferenceAsync("sync.intervalHours", ct).ConfigureAwait(false) ?? "4";
        return int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            && hours is 1 or 4 or 12 or 24
            ? hours
            : 4;
    }

    private void RebuildProviderList()
    {
        lock (_stateGate)
        {
            _providers = BuiltInProviders
                .Concat(_storeHooks.Keys)
                .Concat(_pluginProviders)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    private void CancelSingleDomain(CoreSyncDomain domain)
    {
        CancellationTokenSource? oldCts = null;
        Task? activeTick = null;
        Task? activeDomain = null;
        lock (_stateGate)
        {
            if (_stopping || !_domainSlots.TryGetValue(domain, out var slot))
                return;
            oldCts = slot.CurrentCts;
            activeTick = _activeTick?.Task;
            activeDomain = slot.ActiveTask;
            slot.CurrentCts = new CancellationTokenSource();
            slot.PendingForce = false;
        }

        if (oldCts is not null)
            _ = DisposeSourceWhenTasksCompleteAsync(oldCts, cancelFirst: true, activeTick, activeDomain is not null ? [activeDomain] : []);
    }

    private static async Task DisposeSourceWhenTasksCompleteAsync(
        CancellationTokenSource source,
        bool cancelFirst,
        Task? activeTick,
        Task[] activeDomains)
    {
        if (cancelFirst)
        {
            try { await source.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Cancellation warning.", error); }
        }
        if (activeTick is not null)
        {
            try { await activeTick.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
        if (activeDomains.Length > 0)
        {
            try { await Task.WhenAll(activeDomains).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
        }
        source.Dispose();
    }

    private bool IsNetworkInterruption(CancellationToken networkToken, CancellationToken callerToken, CancellationToken domainToken) =>
        (networkToken.IsCancellationRequested || IsNetworkUnavailable())
        && !callerToken.IsCancellationRequested
        && !domainToken.IsCancellationRequested
        && !_lifetime.IsCancellationRequested;

    private async Task SaveInterruptedAsync(
        string runId,
        string kind,
        string provider,
        DateTimeOffset? lastSuccess,
        int attempts,
        TimeSpan cadence,
        string category)
    {
        await _store.SaveSyncJobAsync(kind, provider, "", lastSuccess, "Pending", attempts, category, cadence, CancellationToken.None).ConfigureAwait(false);
        await _store.FinishSyncRunAsync(runId, "Interrupted", 0, category, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task WaitForActiveTickAsync(CancellationToken ct)
    {
        Task? active;
        lock (_stateGate) active = _activeTick?.Task;
        if (active is not null) await active.WaitAsync(ct).ConfigureAwait(false);
    }

    private void ApplyConnectivityState(CoreConnectivityState state)
    {
        CancellationTokenSource? oldNetwork = null;
        Task? oldNetworkCancellation = null;
        CancellationTokenSource? oldDebounce = null;
        Task? oldNetworkTick = null;
        long generation;
        bool hasDebounce;
        CoreSyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (_stopping || state == _connectivity) return;
            var wasUnavailable = _connectivity == CoreConnectivityState.Unavailable;
            _connectivity = state;
            generation = ++_connectivityGeneration;
            if (state == CoreConnectivityState.Unavailable)
            {
                try { _networkCancellationTask = _networkCancellation.CancelAsync(); }
                catch (ObjectDisposedException) { _networkCancellationTask = Task.CompletedTask; }
                oldDebounce = _debounceCancellation;
                _debounceCancellation = null;
            }
            else if (wasUnavailable)
            {
                oldNetwork = _networkCancellation;
                oldNetworkCancellation = _networkCancellationTask;
                oldNetworkTick = _activeTick?.Task;
                _networkCancellation = new CancellationTokenSource();
                _networkCancellationTask = Task.CompletedTask;
                oldDebounce = _debounceCancellation;
                _debounceCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            }
            hasDebounce = _debounceCancellation is not null;
            status = SnapshotUnsafe();
        }

        if (oldDebounce is not null) _ = CancelAndDisposeAsync(oldDebounce);
        if (oldNetwork is not null) _ = DisposeNetworkSourceWhenIdleAsync(oldNetwork, oldNetworkCancellation, oldNetworkTick);
        RaiseStatus(status);

        if (state != CoreConnectivityState.Unavailable)
        {
            if (hasDebounce) _ = DebounceAndResumeAsync(generation);
            else TryScheduleWork();
        }
    }

    private static async Task DisposeNetworkSourceWhenIdleAsync(CancellationTokenSource source, Task? cancellation, Task? activeTick)
    {
        if (cancellation is not null)
        {
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Network cancellation cleanup failed.", error); }
        }
        if (activeTick is not null)
        {
            try { await activeTick.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        source.Dispose();
    }

    private static async Task CancelAndDisposeAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Cancellation source disposal warning.", error); }
        source.Dispose();
    }

    private async Task DebounceAndResumeAsync(long generation)
    {
        CancellationToken token;
        CancellationTokenSource source;
        lock (_stateGate)
        {
            if (_debounceCancellation is null || _stopping) return;
            source = _debounceCancellation;
            token = source.Token;
        }

        try
        {
            if (_reconnectDebounce > TimeSpan.Zero)
                await Task.Delay(_reconnectDebounce, _timeProvider, token).ConfigureAwait(false);

            CoreSyncCoordinatorStatus? status = null;
            lock (_stateGate)
            {
                if (_stopping || generation != _connectivityGeneration || _connectivity == CoreConnectivityState.Unavailable) return;
                if (ReferenceEquals(_debounceCancellation, source))
                {
                    _debounceCancellation = null;
                    status = SnapshotUnsafe();
                }
            }

            source.Dispose();
            if (status is not null) RaiseStatus(status);
            await TickAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_debounceCancellation, source))
                    _debounceCancellation = null;
            }
            source.Dispose();
        }
    }

    private void TrySchedulePendingForce()
    {
        bool shouldRun;
        lock (_stateGate)
        {
            shouldRun = _forcePending
                && !_stopping
                && !_isInMaintenance
                && _connectivity != CoreConnectivityState.Unavailable
                && _debounceCancellation is null
                && _activeTick is null;
        }
        if (shouldRun) _ = TickAsync();
    }

    private void TryScheduleWork()
    {
        bool shouldRun;
        lock (_stateGate)
        {
            shouldRun = !_stopping
                && !_isInMaintenance
                && _connectivity != CoreConnectivityState.Unavailable
                && _debounceCancellation is null
                && (_forcePending || (!_isManuallyPaused && !_isPausedForGame));
        }
        if (shouldRun) _ = TickAsync();
    }

    private bool IsNetworkUnavailable()
    {
        lock (_stateGate) return _connectivity == CoreConnectivityState.Unavailable;
    }

    private void SetActiveWork(string? provider, string? domain)
    {
        CoreSyncCoordinatorStatus status;
        lock (_stateGate)
        {
            _activeProvider = provider;
            _activeDomain = domain;
            status = SnapshotUnsafe();
        }
        RaiseStatus(status);
    }

    private void ReportFailure(string provider, CoreSyncFailureCategory category)
    {
        lock (_stateGate) _failedJobs++;
        if (SyncFailed is { } handlers)
        {
            foreach (Action<string, CoreSyncFailureCategory> handler in handlers.GetInvocationList())
            {
                try { handler(provider, category); }
                catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "SyncFailed handler failed.", error); }
            }
        }
    }

    private CoreSyncCoordinatorStatus SnapshotUnsafe()
    {
        var anyDomainRunning = _domainSlots.Values.Any(s => s.ActiveTask is { IsCompleted: false });
        return new CoreSyncCoordinatorStatus(
            _connectivity,
            _isManuallyPaused,
            _isPausedForGame,
            _connectivity == CoreConnectivityState.Unavailable || _debounceCancellation is not null,
            _activeTick is not null || anyDomainRunning,
            _forcePending,
            _isInMaintenance,
            _activeProvider,
            _activeDomain,
            _syncWorkTotal == 0 ? 0 : Math.Clamp(_syncWorkFinished * 100 / _syncWorkTotal, 0, 100),
            _failedJobs,
            _lastCompletedUtc);
    }

    private void RaiseStatus(CoreSyncCoordinatorStatus status)
    {
        var handlers = StatusChanged;
        if (handlers is null) return;
        foreach (Action<CoreSyncCoordinatorStatus> handler in handlers.GetInvocationList())
        {
            try { handler(status); }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "StatusChanged handler failed.", error); }
        }
    }

    private void RaiseSyncStarted(CoreSyncStartedEventArgs args)
    {
        var handlers = SyncStarted;
        if (handlers is null) return;
        foreach (Action<CoreSyncStartedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(args); }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "SyncStarted handler failed.", error); }
        }
    }

    private void RaiseSyncCompleted(CoreSyncCompletedEventArgs args)
    {
        var handlers = SyncCompleted;
        if (handlers is null) return;
        foreach (Action<CoreSyncCompletedEventArgs> handler in handlers.GetInvocationList())
        {
            try { handler(args); }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "SyncCompleted handler failed.", error); }
        }
    }

    private void RaiseReconnectRequired(string provider)
    {
        var handlers = ReconnectRequired;
        if (handlers is null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(provider); }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "ReconnectRequired handler failed.", error); }
        }
    }

    private void ReleaseMaintenance()
    {
        CoreSyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (!_isInMaintenance) return;
            _isInMaintenance = false;
            status = SnapshotUnsafe();
        }
        _maintenanceSerial.Release();
        RaiseStatus(status);
        TryScheduleWork();
    }

    public async Task StopAsync()
    {
        Task? active;
        Task? backgroundLoop;
        Task[] activeDomains;
        CancellationTokenSource? debounce;
        Task networkCancellation;
        CancellationTokenSource[] domainCtsList;
        CancellationTokenSource gamePause;

        lock (_stateGate)
        {
            _stopping = true;
            active = _activeTick?.Task;
            backgroundLoop = _backgroundLoopTask;
            activeDomains = _domainSlots.Values.Select(s => s.ActiveTask).Where(t => t is not null).Cast<Task>().ToArray();
            debounce = _debounceCancellation;
            _debounceCancellation = null;
            domainCtsList = _domainSlots.Values.Select(s => s.CurrentCts).ToArray();
            gamePause = _gamePauseCancellation;

            if (!_networkCancellation.IsCancellationRequested)
            {
                try { _networkCancellationTask = _networkCancellation.CancelAsync(); }
                catch (ObjectDisposedException) { _networkCancellationTask = Task.CompletedTask; }
            }
            networkCancellation = _networkCancellationTask;
        }

        if (debounce is not null)
        {
            try { await debounce.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Debounce cancel warning.", error); }
            debounce.Dispose();
        }

        foreach (var domainCts in domainCtsList)
        {
            try { await domainCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreSyncCoordinator", "Domain cancel warning.", error); }
        }

        try { await gamePause.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        try { await networkCancellation.ConfigureAwait(false); } catch (Exception) { }

        if (active is not null)
        {
            try { await active.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        if (activeDomains.Length > 0)
        {
            try { await Task.WhenAll(activeDomains).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        if (backgroundLoop is not null)
        {
            try { await backgroundLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        await _maintenanceSerial.WaitAsync().ConfigureAwait(false);
        _maintenanceSerial.Release();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);

        _networkCancellation.Dispose();
        _gamePauseCancellation.Dispose();
        _lifetime.Dispose();
        _maintenanceSerial.Dispose();
        _providerSlots.Dispose();
        foreach (var gate in _providerGates.Values) gate.Dispose();
        foreach (var slot in _domainSlots.Values) slot.CurrentCts.Dispose();
    }

    private sealed class DomainSlot
    {
        public CancellationTokenSource CurrentCts = new();
        public Task? ActiveTask;
        public bool PendingForce;
        public string? PendingProviderFilter;
    }

    private sealed class MaintenanceLease(CoreSyncCoordinator owner) : IAsyncDisposable
    {
        private CoreSyncCoordinator? _owner = owner;
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseMaintenance();
            return ValueTask.CompletedTask;
        }
    }
}
