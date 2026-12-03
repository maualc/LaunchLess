using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Connectivity;
using LaunchLess.Desktop.Services.Epic;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;

namespace LaunchLess.Desktop.Services;

public sealed record SyncCoordinatorStatus(
    ConnectivityState Connectivity,
    bool IsManuallyPaused,
    bool IsWaitingForNetwork,
    bool IsRunning,
    bool HasPendingManualRequest,
    bool IsInMaintenance,
    string? ActiveProvider, int Percentage = 0, int FailedJobs = 0);

public sealed class SyncCoordinator : IAsyncDisposable
{
    private readonly LibraryStore _store;
    private readonly Func<string, bool> _canSync;
    private readonly Func<string, bool> _canSyncAchievements;
    private readonly Func<string, CancellationToken, Task<int>> _syncLibrary;
    private readonly Func<string, bool, CancellationToken, Task<int>> _syncAchievements;
    private readonly Func<CancellationToken, Task<int>>? _syncOffers;
    private readonly Func<CancellationToken, Task<bool>>? _offersNeedContinuation;
    private readonly Func<CancellationToken, Task<int>>? _syncSteamMetadata;
    private readonly IConnectivityMonitor? _connectivityMonitor;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _reconnectDebounce;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _maintenanceSerial = new(1, 1);
    // ViewModels apply library snapshots and share loading state. Serialize providers;
    // each connector retains its own bounded concurrency for network enrichment.
    private readonly SemaphoreSlim _providerSlots = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _providerGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _networkCancellation = new();
    private Task _networkCancellationTask = Task.CompletedTask;
    private CancellationTokenSource? _debounceCancellation;
    private TaskCompletionSource? _activeTick;
    private ConnectivityState _connectivity;
    private bool _isManuallyPaused;
    private bool _forcePending;
    private bool _isInMaintenance;
    private bool _stopping;
    private bool _disposed;
    private long _connectivityGeneration;
    private string? _activeProvider;
    private int _syncWorkTotal, _syncWorkFinished;
    private int _failedJobs;
    private static readonly string[] BuiltInProviders = ["Steam", "Epic", "GOG", "Amazon", "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Itch", "RetroAchievements"];
    private volatile string[] _providers = BuiltInProviders;

    public void SetPluginProviders(IEnumerable<string> pluginProviderIds)
    {
        var extras = pluginProviderIds
            .Where(id => id.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _providers = extras.Length == 0 ? BuiltInProviders : [.. BuiltInProviders, .. extras];
    }

    public SyncCoordinator(LibraryStore store, Func<string, bool> canSync,
        Func<string, CancellationToken, Task<int>> syncLibrary,
        Func<string, bool, CancellationToken, Task<int>> syncAchievements,
        IConnectivityMonitor? connectivityMonitor = null,
        TimeProvider? timeProvider = null,
        TimeSpan? reconnectDebounce = null,
        Func<CancellationToken, Task<int>>? syncOffers = null,
        Func<CancellationToken, Task<bool>>? offersNeedContinuation = null,
        Func<string, bool>? canSyncAchievements = null,
        Func<CancellationToken, Task<int>>? syncSteamMetadata = null)
    {
        _store = store;
        _canSync = canSync;
        _canSyncAchievements = canSyncAchievements ?? canSync;
        _syncLibrary = syncLibrary;
        _syncAchievements = syncAchievements;
        _syncOffers = syncOffers;
        _offersNeedContinuation = offersNeedContinuation;
        _syncSteamMetadata = syncSteamMetadata;
        _connectivityMonitor = connectivityMonitor;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _reconnectDebounce = reconnectDebounce ?? TimeSpan.FromSeconds(3);
        _connectivity = connectivityMonitor?.Current ?? ConnectivityState.Available;
        if (connectivityMonitor is not null) connectivityMonitor.Changed += OnConnectivityChanged;
    }

    public event Action<string>? ReconnectRequired;
    public event Action<string>? SyncCompleted;
    public event Action<string, SyncFailureCategory>? SyncFailed;
    public event Action<SyncCoordinatorStatus>? StatusChanged;

    public bool CancelPendingManualSync()
    {
        SyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (!_forcePending) return false;
            _forcePending = false;
            status = SnapshotUnsafe();
        }
        RaiseStatus(status);
        return true;
    }

    public bool IsPaused
    {
        get { lock (_stateGate) return _isManuallyPaused; }
        set
        {
            SyncCoordinatorStatus status;
            lock (_stateGate)
            {
                if (_isManuallyPaused == value) return;
                _isManuallyPaused = value;
                status = SnapshotUnsafe();
            }
            RaiseStatus(status);
            if (!value) _ = TickAsync();
        }
    }

    public SyncCoordinatorStatus Status
    {
        get { lock (_stateGate) return SnapshotUnsafe(); }
    }

    public void RefreshConnectivity() => _connectivityMonitor?.Refresh();

    public async Task PauseAndWaitAsync(CancellationToken ct = default)
    {
        IsPaused = true;
        await WaitForActiveTickAsync(ct).ConfigureAwait(false);
    }

    public void Resume() => IsPaused = false;

    /// <summary>Blocks all automatic and forced ticks until the returned lease is disposed.</summary>
    public async Task<IAsyncDisposable> EnterMaintenanceAsync(CancellationToken ct = default)
    {
        await _maintenanceSerial.WaitAsync(ct).ConfigureAwait(false);
        Task? active;
        SyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (_stopping)
            {
                _maintenanceSerial.Release();
                throw new ObjectDisposedException(nameof(SyncCoordinator));
            }
            _isInMaintenance = true;
            active = _activeTick?.Task;
            status = SnapshotUnsafe();
        }
        RaiseStatus(status);
        try
        {
            if (active is not null) await active.WaitAsync(ct).ConfigureAwait(false);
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
        var job = await _store.GetSyncJobAsync("library", provider, ct: ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow; var runId = Guid.NewGuid().ToString("N");
        await _store.StartSyncRunAsync(runId, "library", provider, now, ct).ConfigureAwait(false);
        await _store.FinishSyncRunAsync(runId, "Succeeded", items, null, ct).ConfigureAwait(false);
        await _store.SaveSyncJobAsync("library", provider, "", now, "Succeeded", (job?.Attempts ?? 0) + 1, cadence: TimeSpan.FromHours(interval), ct: ct).ConfigureAwait(false);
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

    public async Task TickAsync(bool force = false, CancellationToken ct = default)
    {
        TaskCompletionSource completion;
        CancellationToken networkToken;
        bool runForced;
        SyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (force) _forcePending = true;
            if (_stopping || _isInMaintenance || _connectivity == ConnectivityState.Unavailable
                || _debounceCancellation is not null || _activeTick is not null)
            {
                status = SnapshotUnsafe();
                completion = null!;
                networkToken = default;
                runForced = false;
            }
            else
            {
                runForced = _forcePending;
                if (!runForced && _isManuallyPaused)
                {
                    status = SnapshotUnsafe();
                    completion = null!;
                    networkToken = default;
                }
                else
                {
                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _activeTick = completion;
                    networkToken = _networkCancellation.Token;
                    _forcePending = false;
                    _failedJobs = 0;
                    status = SnapshotUnsafe();
                }
            }
        }

        RaiseStatus(status);
        if (completion is null) return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, networkToken, _lifetime.Token);
        var token = linked.Token;
        var currentForce = runForced;
        try
        {
            while (true)
            {
                await ExecutePassAsync(currentForce, token, networkToken, ct).ConfigureAwait(false);
                lock (_stateGate)
                {
                    if (_forcePending && !_stopping && !_isInMaintenance && _connectivity != ConnectivityState.Unavailable)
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
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            ReportFailure("Sync", SyncFailureClassifier.Classify(error));
        }
        finally
        {
            lock (_stateGate)
            {
                _activeProvider = null;
                if (ReferenceEquals(_activeTick, completion)) _activeTick = null;
                status = SnapshotUnsafe();
            }
            completion.TrySetResult();
            RaiseStatus(status);
            TrySchedulePendingForce();
        }
    }

    private async Task ExecutePassAsync(bool force, CancellationToken ct, CancellationToken networkToken, CancellationToken callerToken)
    {
        var syncSetting = await _store.GetPreferenceAsync("sync.enabled", ct).ConfigureAwait(false);
        var librarySyncEnabled = force || !bool.TryParse(syncSetting ?? "true", out var enabled) || enabled;
        var offersSetting = await _store.GetPreferenceAsync("offers.autoRefresh", ct).ConfigureAwait(false);
        var offersEnabled = !bool.TryParse(offersSetting ?? "true", out var autoRefresh) || autoRefresh;
        var providersForPass = librarySyncEnabled ? _providers.Where(provider => _canSync(provider) || _canSyncAchievements(provider)).ToArray() : [];
        var standaloneSteamMetadata = librarySyncEnabled && _syncSteamMetadata is not null && !_canSync("Steam");
        lock (_stateGate) { _syncWorkFinished = 0; _syncWorkTotal = providersForPass.Sum(provider => (_canSync(provider) ? 1 : 0) + (_canSyncAchievements(provider) ? force ? 1 : 2 : 0) + (provider == "Steam" && _canSync(provider) && _syncSteamMetadata is not null ? 1 : 0)) + (standaloneSteamMetadata ? 1 : 0) + (offersEnabled && _syncOffers is not null ? 1 : 0); }
        var jobs = new List<Task>();
        if (librarySyncEnabled)
        {
            var providers = providersForPass;
            jobs.AddRange(providers.Select(provider => RunProviderAsync(provider, force, ct, networkToken, callerToken)));
            if (standaloneSteamMetadata)
                jobs.Add(RunSteamMetadataIfDueAsync(ct, networkToken, callerToken));
        }

        if (offersEnabled && _syncOffers is not null)
            jobs.Add(RunOffersIfDueAsync(ct, networkToken, callerToken));
        if (jobs.Count > 0) await Task.WhenAll(jobs).ConfigureAwait(false);
        lock (_stateGate) { _syncWorkFinished = _syncWorkTotal; }
        RaiseStatus(Status);
    }

    private async Task RunSteamMetadataIfDueAsync(CancellationToken ct, CancellationToken networkToken, CancellationToken callerToken)
    {
        const string provider = "Steam";
        var acquiredSlot = false;
        var acquiredProvider = false;
        SemaphoreSlim? gate = null;
        try
        {
            await _providerSlots.WaitAsync(ct).ConfigureAwait(false);
            acquiredSlot = true;
            gate = _providerGates.GetOrAdd(provider, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            acquiredProvider = true;
            SetActiveProvider(provider);
            await RunTrackedJobAsync("metadata", provider, TimeSpan.FromMinutes(1), false,
                _syncSteamMetadata!, ct, networkToken, callerToken).ConfigureAwait(false);
        }
        finally
        {
            if (acquiredProvider) gate!.Release();
            if (acquiredSlot) _providerSlots.Release();
            SetActiveProvider(null);
        }
    }

    private async Task RunOffersIfDueAsync(CancellationToken ct, CancellationToken networkToken, CancellationToken callerToken)
    {
        const string provider = "Offers";
        var acquiredSlot = false;
        var acquiredProvider = false;
        SemaphoreSlim? gate = null;
        try
        {
            await _providerSlots.WaitAsync(ct).ConfigureAwait(false);
            acquiredSlot = true;
            gate = _providerGates.GetOrAdd(provider, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            acquiredProvider = true;
            SetActiveProvider("Ofertas");
            var cadence = TimeSpan.FromHours(4);
            if (_offersNeedContinuation is not null)
            {
                try
                {
                    if (await _offersNeedContinuation(ct).ConfigureAwait(false)) cadence = TimeSpan.FromMinutes(2);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
            }
            await RunTrackedJobAsync("offers-refresh", provider, cadence, false,
                token => _syncOffers!(token), ct, networkToken, callerToken).ConfigureAwait(false);
        }
        finally
        {
            if (acquiredProvider) gate!.Release();
            if (acquiredSlot) _providerSlots.Release();
            SetActiveProvider(null);
        }
    }

    private async Task RunProviderAsync(string provider, bool force, CancellationToken ct, CancellationToken networkToken, CancellationToken callerToken)
    {
        var acquiredSlot = false;
        var acquiredProvider = false;
        SemaphoreSlim? gate = null;
        try
        {
            await _providerSlots.WaitAsync(ct).ConfigureAwait(false);
            acquiredSlot = true;
            gate = _providerGates.GetOrAdd(provider, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            acquiredProvider = true;
            SetActiveProvider(provider);
            var intervalText = await _store.GetPreferenceAsync("sync.intervalHours", ct).ConfigureAwait(false) ?? "4";
            var interval = int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) && hours is 1 or 4 or 12 or 24 ? hours : 4;
            if (_canSync(provider))
                await RunTrackedJobAsync("library", provider, TimeSpan.FromHours(interval), force, token => _syncLibrary(provider, token), ct, networkToken, callerToken).ConfigureAwait(false);
            if (_canSyncAchievements(provider) && force)
                await RunTrackedJobAsync("achievements-weekly", provider, TimeSpan.FromDays(7), true,
                    token => _syncAchievements(provider, true, token), ct, networkToken, callerToken).ConfigureAwait(false);
            else if (_canSyncAchievements(provider))
            {
                await RunTrackedJobAsync("achievements-daily", provider, TimeSpan.FromDays(1), false,
                    token => _syncAchievements(provider, false, token), ct, networkToken, callerToken).ConfigureAwait(false);
                await RunTrackedJobAsync("achievements-weekly", provider, TimeSpan.FromDays(7), false,
                    token => _syncAchievements(provider, true, token), ct, networkToken, callerToken).ConfigureAwait(false);
            }
            if (provider == "Steam" && _canSync(provider) && _syncSteamMetadata is not null)
                await RunTrackedJobAsync("metadata", provider, TimeSpan.FromMinutes(1), false,
                    _syncSteamMetadata, ct, networkToken, callerToken).ConfigureAwait(false);
        }
        finally
        {
            if (acquiredProvider) gate!.Release();
            if (acquiredSlot) _providerSlots.Release();
            SetActiveProvider(null);
        }
    }

    private async Task RunTrackedJobAsync(string kind, string provider, TimeSpan cadence, bool force,
        Func<CancellationToken, Task<int>> action, CancellationToken ct, CancellationToken networkToken, CancellationToken callerToken)
    {
        try { await RunJobIfDueAsync(kind, provider, cadence, force, action, ct, networkToken, callerToken).ConfigureAwait(false); }
        finally
        {
            SyncCoordinatorStatus status;
            lock (_stateGate) { _syncWorkFinished++; status = SnapshotUnsafe(); }
            RaiseStatus(status);
        }
    }

    private async Task RunJobIfDueAsync(string kind, string provider, TimeSpan cadence, bool force,
        Func<CancellationToken, Task<int>> action, CancellationToken ct, CancellationToken networkToken, CancellationToken callerToken)
    {
        var job = await _store.GetSyncJobAsync(kind, provider, ct: ct).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var dueAt = job?.State == "Failed" ? job.DueAtUtc : job?.LastRunAtUtc?.Add(cadence) ?? job?.DueAtUtc;
        if (!force && job?.State != "Pending" && dueAt is { } due && due > now) return;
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
            await _store.SaveSyncJobAsync(kind, provider, "", _timeProvider.GetUtcNow(), "Succeeded", attempts + 1, cadence: cadence, ct: CancellationToken.None).ConfigureAwait(false);
            await _store.FinishSyncRunAsync(runId, "Succeeded", processed, null, CancellationToken.None).ConfigureAwait(false);
            RaiseSyncCompleted($"{provider} · {kind} · {processed}");
        }
        catch (OperationCanceledException) when (IsNetworkInterruption(networkToken, callerToken))
        {
            if (runStarted) await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "offline").ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (runStarted) await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "cancelled").ConfigureAwait(false);
            throw;
        }
        catch (Exception error)
        {
            var failureCategory = IsNetworkUnavailable() && error is (HttpRequestException or IOException)
                ? SyncFailureCategory.Offline : SyncFailureClassifier.Classify(error);
            var needsReconnect = failureCategory == SyncFailureCategory.Authentication;
            var providerPolicyError = failureCategory is SyncFailureCategory.Authentication or SyncFailureCategory.Permission
                or SyncFailureCategory.RateLimited or SyncFailureCategory.Protocol or SyncFailureCategory.Storage;
            if (ct.IsCancellationRequested && !providerPolicyError)
            {
                var interruption = IsNetworkInterruption(networkToken, callerToken) ? "offline" : "cancelled";
                if (runStarted) await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, interruption).ConfigureAwait(false);
                throw new OperationCanceledException("La sincronización se interrumpió antes de guardar el resultado.", error, ct);
            }
            var transportFailure = failureCategory is SyncFailureCategory.Service or SyncFailureCategory.Timeout or SyncFailureCategory.Offline;
            if (IsNetworkUnavailable() && transportFailure && !providerPolicyError)
            {
                if (runStarted) await SaveInterruptedAsync(runId, kind, provider, job?.LastRunAtUtc, attempts + (callStarted ? 1 : 0), cadence, "offline").ConfigureAwait(false);
                throw new OperationCanceledException("La conexión de red no está disponible.", error, networkToken);
            }

            var category = failureCategory.ToString();
            var retryCadence = failureCategory == SyncFailureCategory.RateLimited ? TimeSpan.FromMinutes(5)
                : transportFailure ? TimeSpan.FromMinutes(2) : cadence;
            await _store.SaveSyncJobAsync(kind, provider, "", startedAt, needsReconnect ? "NeedsReconnect" : "Failed", attempts + (callStarted ? 1 : 0), category, retryCadence, CancellationToken.None).ConfigureAwait(false);
            if (runStarted) await _store.FinishSyncRunAsync(runId, needsReconnect ? "NeedsReconnect" : "Failed", 0, category, CancellationToken.None).ConfigureAwait(false);
            if (needsReconnect && job?.State != "NeedsReconnect") RaiseReconnectRequired(provider);
            ReportFailure(provider, failureCategory);
        }
    }

    private bool IsNetworkInterruption(CancellationToken networkToken, CancellationToken callerToken) =>
        (networkToken.IsCancellationRequested || IsNetworkUnavailable())
        && !callerToken.IsCancellationRequested && !_lifetime.IsCancellationRequested;

    private async Task SaveInterruptedAsync(string runId, string kind, string provider, DateTimeOffset? lastSuccess,
        int attempts, TimeSpan cadence, string category)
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

    private void OnConnectivityChanged(ConnectivityState state)
    {
        CancellationTokenSource? oldNetwork = null;
        Task? oldNetworkCancellation = null;
        CancellationTokenSource? oldDebounce = null;
        Task? oldNetworkTick = null;
        long generation;
        bool hasDebounce;
        SyncCoordinatorStatus status;
        lock (_stateGate)
        {
            if (_stopping || state == _connectivity) return;
            var wasUnavailable = _connectivity == ConnectivityState.Unavailable;
            _connectivity = state;
            generation = ++_connectivityGeneration;
            if (state == ConnectivityState.Unavailable)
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
        if (state != ConnectivityState.Unavailable)
        {
            if (hasDebounce) _ = DebounceAndResumeAsync(generation);
            else _ = TickAsync();
        }
    }

    private static async Task DisposeNetworkSourceWhenIdleAsync(CancellationTokenSource source, Task? cancellation, Task? activeTick)
    {
        if (cancellation is not null)
        {
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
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
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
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
            await Task.Delay(_reconnectDebounce, _timeProvider, token).ConfigureAwait(false);
            SyncCoordinatorStatus? status = null;
            lock (_stateGate)
            {
                if (_stopping || generation != _connectivityGeneration || _connectivity == ConnectivityState.Unavailable) return;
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
                if (ReferenceEquals(_debounceCancellation, source)) _debounceCancellation = null;
            }
            source.Dispose();
        }
    }

    private void TrySchedulePendingForce()
    {
        bool shouldRun;
        lock (_stateGate)
            shouldRun = _forcePending && !_stopping && !_isInMaintenance && _connectivity != ConnectivityState.Unavailable
                && _debounceCancellation is null && _activeTick is null;
        if (shouldRun) _ = TickAsync();
    }

    private bool IsNetworkUnavailable()
    {
        lock (_stateGate) return _connectivity == ConnectivityState.Unavailable;
    }

    private void SetActiveProvider(string? provider)
    {
        SyncCoordinatorStatus status;
        lock (_stateGate) { _activeProvider = provider; status = SnapshotUnsafe(); }
        RaiseStatus(status);
    }

    private void ReportFailure(string provider, SyncFailureCategory category)
    {
        lock (_stateGate) _failedJobs++;
        if (SyncFailed is { } handlers)
            foreach (Action<string, SyncFailureCategory> handler in handlers.GetInvocationList())
                try { handler(provider, category); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
    }

    private SyncCoordinatorStatus SnapshotUnsafe() => new(
        _connectivity,
        _isManuallyPaused,
        _connectivity == ConnectivityState.Unavailable || _debounceCancellation is not null,
        _activeTick is not null,
        _forcePending,
        _isInMaintenance,
        _activeProvider, _syncWorkTotal == 0 ? 0 : Math.Clamp(_syncWorkFinished * 100 / _syncWorkTotal, 0, 100), _failedJobs);

    private void RaiseStatus(SyncCoordinatorStatus status)
    {
        var handlers = StatusChanged;
        if (handlers is null) return;
        foreach (Action<SyncCoordinatorStatus> handler in handlers.GetInvocationList())
            try { handler(status); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
    }

    private void RaiseReconnectRequired(string provider)
    {
        var handlers = ReconnectRequired;
        if (handlers is null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
            try { handler(provider); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
    }

    private void RaiseSyncCompleted(string summary)
    {
        var handlers = SyncCompleted;
        if (handlers is null) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
            try { handler(summary); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
    }

    private void ReleaseMaintenance()
    {
        SyncCoordinatorStatus status;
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

    private void TryScheduleWork()
    {
        bool shouldRun;
        lock (_stateGate)
            shouldRun = !_stopping && !_isInMaintenance && _connectivity != ConnectivityState.Unavailable
                && _debounceCancellation is null && (_forcePending || !_isManuallyPaused);
        if (shouldRun) _ = TickAsync();
    }

    public async Task SyncNowAsync(CancellationToken ct = default) => await TickAsync(true, ct).ConfigureAwait(false);

    public async Task StopAsync()
    {
        Task? active;
        CancellationTokenSource? debounce;
        Task networkCancellation;
        lock (_stateGate)
        {
            if (_stopping) { active = _activeTick?.Task; debounce = null; }
            else
            {
                _stopping = true;
                active = _activeTick?.Task;
                debounce = _debounceCancellation;
                _debounceCancellation = null;
            }
            if (!_networkCancellation.IsCancellationRequested)
            {
                try { _networkCancellationTask = _networkCancellation.CancelAsync(); }
                catch (ObjectDisposedException) { _networkCancellationTask = Task.CompletedTask; }
            }
            networkCancellation = _networkCancellationTask;
        }
        _connectivityMonitor?.Changed -= OnConnectivityChanged;
        if (debounce is not null)
        {
            try { await debounce.CancelAsync().ConfigureAwait(false); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
        }
        debounce?.Dispose();
        try { await _lifetime.CancelAsync().ConfigureAwait(false); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
        try { await networkCancellation.ConfigureAwait(false); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("SyncCoordinator", "SyncCoordinator suppressed exception", diagnosticError); }
        if (active is not null)
        {
            try { await active.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        await _maintenanceSerial.WaitAsync().ConfigureAwait(false);
        _maintenanceSerial.Release();
        _connectivityMonitor?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _networkCancellation.Dispose();
        _lifetime.Dispose();
        _maintenanceSerial.Dispose();
        _providerSlots.Dispose();
        foreach (var gate in _providerGates.Values) gate.Dispose();
    }

    private sealed class MaintenanceLease(SyncCoordinator owner) : IAsyncDisposable
    {
        private SyncCoordinator? _owner = owner;
        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseMaintenance();
            return ValueTask.CompletedTask;
        }
    }
}
