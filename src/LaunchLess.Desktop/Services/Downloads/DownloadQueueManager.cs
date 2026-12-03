using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Epic;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services.Downloads;

public sealed partial class DownloadQueueManager : IAsyncDisposable
{
    private readonly LibraryStore _store;
    private readonly EpicSessionManager _epicSessions;
    private readonly GameLaunchService? _launcher;
    private readonly DownloadEngineProfileHost _profiles;
    private readonly IDownloadEngineProcessRunner _runner;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly SemaphoreSlim _jobsGate = new(1, 1);
    private readonly SemaphoreSlim _storageRecovery = new(0, 1);
    private readonly ConcurrentDictionary<string, string> _stopReasons = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DownloadJob> _pendingStorageWrites = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAtUtc, DownloadContentInspection Inspection)> _contentInspectionCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _cachedLegendaryListJson;
    private DateTimeOffset _cachedLegendaryListAtUtc;
    private readonly object _storageStateGate = new();
    private readonly object _activeExecutionGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Func<DownloadJob, CancellationToken, Task>? _persistDownloadJob;
    private readonly Func<DownloadJob, CancellationToken, Task<DownloadJobValidation>>? _validateDownloadJob;
    private readonly Func<DownloadJob, CancellationToken, Task>? _executeDownloadJob;
    private Task? _worker;
    private TaskCompletionSource? _activeExecutionFinished;
    private CancellationTokenSource? _activeCancellation;
    private string? _activeJobId;
    private bool _initialized;
    private bool _disposed;
    private bool _queuePaused;
    private int _storageState = (int)DownloadQueueStorageState.Ready;
    private int _amazonDisconnecting;
    private int _gogDisconnecting;
    private int _epicDisconnecting;
    public event Action<DownloadJob>? JobChanged;
    public event Action<string>? JobRemoved;
    public event Action? QueueSettingsChanged;

    public DownloadQueueManager(LibraryStore store, EpicSessionManager epicSessions, GameLaunchService? launcher = null)
        : this(store, epicSessions, launcher, new DownloadEngineProcessRunner()) { }

    internal DownloadQueueManager(LibraryStore store, EpicSessionManager epicSessions, GameLaunchService? launcher, IDownloadEngineProcessRunner runner)
        : this(store, epicSessions, launcher, runner, null, null) { }

    internal DownloadQueueManager(LibraryStore store, EpicSessionManager epicSessions, GameLaunchService? launcher,
        IDownloadEngineProcessRunner runner,
        Func<DownloadJob, CancellationToken, Task>? persistDownloadJob,
        Func<DownloadJob, CancellationToken, Task<DownloadJobValidation>>? validateDownloadJob,
        Func<DownloadJob, CancellationToken, Task>? executeDownloadJob = null)
    {
        _store = store;
        _epicSessions = epicSessions;
        _launcher = launcher;
        _runner = runner;
        _persistDownloadJob = persistDownloadJob;
        _validateDownloadJob = validateDownloadJob;
        _executeDownloadJob = executeDownloadJob;
        _profiles = new DownloadEngineProfileHost(store);
    }

    public static string DefaultInstallRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "LaunchLess");
    public IReadOnlyList<DownloadJob> Jobs => OrderForDisplay(_jobs.Values).ToArray();
    public bool IsQueuePaused => _queuePaused;
    public long MaxDownloadBytesPerSecond => _runner.MaxDownloadBytesPerSecond;
    public DownloadQueueStorageState StorageState => (DownloadQueueStorageState)Volatile.Read(ref _storageState);
    public bool HasStorageIssue => StorageState != DownloadQueueStorageState.Ready;

    public void NotifySystemTimeChanged()
    {
        if (_disposed) return;
        foreach (var job in _jobs.Values.Where(job => job.ScheduledForUtc is not null)) job.NotifyAll();
        SignalWorker();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;
        await DownloadEngineProfileHost.ClearStaleSessionsAsync(_store.DatabasePath, ct);
        var rateText = await _store.GetPreferenceAsync("downloads.speedLimitBytesPerSecond", ct);
        if (!long.TryParse(rateText, NumberStyles.None, CultureInfo.InvariantCulture, out var rate) || rate < 0) rate = 0;
        _runner.SetMaxDownloadBytesPerSecond(rate);
        _queuePaused = string.Equals(await _store.GetPreferenceAsync("downloads.queuePaused", ct), "true", StringComparison.OrdinalIgnoreCase);
        var jobs = await _store.GetDownloadJobsAsync(ct);
        await _jobsGate.WaitAsync(ct);
        try
        {
            foreach (var job in jobs)
            {
                if (job.State == "Downloading")
                {
                    job.State = "Paused"; job.PauseReason = "Interrupted"; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; await PersistAsync(job, ct);
                }
                // held only while the queue was paused without saving it (another profile's session opened): they continue now
                else if (!_queuePaused && job.State == "Paused" && job.PauseReason == "Queue")
                {
                    job.State = "Queued"; job.PauseReason = null; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; await PersistAsync(job, ct);
                }
                _jobs[job.Id] = job;
            }
            _initialized = true;
        }
        finally { _jobsGate.Release(); }
        _worker = Task.Run(WorkerAsync);
        if (_jobs.Values.Any(job => job.State == "Queued")) SignalWorker();
        foreach (var job in Jobs) Publish(job);
        NotifyQueueSettingsChanged();
    }

    /// <summary>Holds the queue while the session of another profile opens, without saving it as a choice: the downloads continue
    /// the next time this profile opens. Returns false when the queue was already paused.</summary>
    public async Task<bool> PauseForProfileSwitchAsync(CancellationToken ct = default)
    {
        if (_disposed) return false;
        return await SetQueuePausedCoreAsync(true, ct, persistPreference: false);
    }

    public async Task SetMaxDownloadBytesPerSecondAsync(long bytesPerSecond, CancellationToken ct = default, bool persistPreference = true)
    {
        ThrowIfDisposed();
        if (bytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        if (persistPreference)
            await _store.SetPreferenceAsync("downloads.speedLimitBytesPerSecond", bytesPerSecond.ToString(CultureInfo.InvariantCulture), ct);
        _runner.SetMaxDownloadBytesPerSecond(bytesPerSecond);
        NotifyQueueSettingsChanged();
    }

    public Task SetQueuePausedAsync(bool paused, CancellationToken ct = default, bool persistPreference = true) =>
        SetQueuePausedCoreAsync(paused, ct, persistPreference);

    private async Task<bool> SetQueuePausedCoreAsync(bool paused, CancellationToken ct, bool persistPreference)
    {
        ThrowIfDisposed();
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (_queuePaused == paused) return false;
            if (persistPreference)
                await _store.SetPreferenceAsync("downloads.queuePaused", paused ? "true" : "false", ct);
            _queuePaused = paused;
            if (paused)
            {
                if (_activeJobId is { } active && _jobs.TryGetValue(active, out var job) && job.State == "Downloading")
                {
                    job.PauseReason = "Queue";
                    _stopReasons[active] = "Paused";
                    _activeCancellation?.Cancel();
                }
            }
            else
            {
                foreach (var job in _jobs.Values.Where(item => item.State == "Paused" && item.PauseReason == "Queue").ToArray())
                {
                    job.State = "Queued"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null;
                    job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0;
                    await PersistAsync(job, ct); Publish(job);
                }
            }
        }
        finally { _jobsGate.Release(); }
        NotifyQueueSettingsChanged();
        if (!paused) SignalWorker();
        return true;
    }

    public async Task SetPriorityAsync(string id, DownloadPriority priority, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Queued" or "Paused")) return;
            job.Priority = priority;
            job.QueueOrder = NextQueueOrder();
            await NormalizeQueueOrderAsync(ct);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public Task DownloadNextAsync(string id, CancellationToken ct = default) => SetDownloadNextAsync(id, ct);

    public async Task ScheduleAsync(string id, DateTimeOffset scheduledForUtc, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        scheduledForUtc = scheduledForUtc.ToUniversalTime();
        if (scheduledForUtc <= DateTimeOffset.UtcNow) throw new ArgumentOutOfRangeException(nameof(scheduledForUtc), "Selecciona una hora futura.");
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Queued" or "Paused")) throw new InvalidOperationException("Solo se pueden programar descargas pendientes.");
            job.ScheduledForUtc = scheduledForUtc;
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistAsync(job, ct);
            Publish(job);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public async Task RemoveScheduleAsync(string id, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Queued" or "Paused") || job.ScheduledForUtc is null) return;
            job.ScheduledForUtc = null;
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await PersistAsync(job, ct);
            Publish(job);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    private async Task SetDownloadNextAsync(string id, CancellationToken ct)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Queued" or "Paused")) return;
            job.ScheduledForUtc = null;
            job.Priority = DownloadPriority.High;
            job.QueueOrder = long.MinValue;
            await NormalizeQueueOrderAsync(ct);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public async Task MoveQueuedAsync(string id, int direction, CancellationToken ct = default)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Queued" or "Paused")) return;
            var siblings = _jobs.Values.Where(item => item.State is "Queued" or "Paused")
                .Where(item => item.Priority == job.Priority)
                .OrderBy(item => item.QueueOrder).ThenBy(item => item.CreatedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            var index = Array.FindIndex(siblings, item => item.Id == id);
            var target = index + direction;
            if (index < 0 || target < 0 || target >= siblings.Length) return;
            (siblings[index].QueueOrder, siblings[target].QueueOrder) = (siblings[target].QueueOrder, siblings[index].QueueOrder);
            await NormalizeQueueOrderAsync(ct);
        }
        finally { _jobsGate.Release(); }
    }

    private long NextQueueOrder() => _jobs.Values.Select(job => job.QueueOrder).DefaultIfEmpty(0).Max() is var max && max <= long.MaxValue - 1024 ? max + 1024 : DateTimeOffset.UtcNow.UtcTicks;

    private async Task NormalizeQueueOrderAsync(CancellationToken ct)
    {
        var ordered = _jobs.Values.Where(item => item.State is "Queued" or "Paused")
            .OrderByDescending(item => item.Priority).ThenBy(item => item.QueueOrder)
            .ThenBy(item => item.CreatedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            ordered[index].QueueOrder = checked((long)index * 1024);
            await PersistAsync(ordered[index], ct);
            Publish(ordered[index]);
        }
    }

    private static IOrderedEnumerable<DownloadJob> OrderForDisplay(IEnumerable<DownloadJob> jobs) => jobs
        .OrderBy(job => job.StateKind switch
        {
            DownloadJobState.Downloading => 0,
            DownloadJobState.Failed or DownloadJobState.NeedsAccount or DownloadJobState.NeedsReview or DownloadJobState.SetupPending => 1,
            DownloadJobState.Queued or DownloadJobState.Paused => 2,
            _ => 3
        })
        .ThenByDescending(job => job.State is "Queued" or "Paused" ? job.Priority : DownloadPriority.Low)
        .ThenBy(job => job.QueueOrder).ThenBy(job => job.CreatedAtUtc).ThenBy(job => job.Id, StringComparer.Ordinal);

    public async Task ReloadPersistedJobsAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_jobs.Values.Any(job => job.State is "Queued" or "Downloading"))
            throw new InvalidOperationException("Pausa las descargas antes de recargar la cola.");
        var persisted = await _store.GetDownloadJobsAsync(ct);
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (_jobs.Values.Any(job => job.State is "Queued" or "Downloading"))
                throw new InvalidOperationException("La cola cambió mientras se recargaba.");
            _jobs.Clear();
            foreach (var job in persisted) _jobs[job.Id] = job;
        }
        finally { _jobsGate.Release(); }
        foreach (var job in Jobs) Publish(job);
    }

    public async Task<bool> HasGogCredentialsAsync(CancellationToken ct = default)
    {
        try
        {
            var expectedAccount = await _store.GetActiveProviderAccountExternalIdAsync("GOG", ct);
            if (string.IsNullOrWhiteSpace(expectedAccount)) return false;
            var storedAccount = await _store.GetDownloadEngineProfileAccountIdAsync("Gogdl", ct);
            var actualAccount = await _profiles.WithProfileAsync("Gogdl", directory =>
                Task.FromResult(GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json"))), ct);
            return string.Equals(actualAccount, expectedAccount, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(storedAccount) || string.Equals(storedAccount, actualAccount, StringComparison.Ordinal));
        }
        catch (CryptographicException)
        {
            await _profiles.RemoveProfileAsync("Gogdl", CancellationToken.None);
            return false;
        }
    }

    public async Task<bool> HasAmazonCredentialsAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _amazonDisconnecting) != 0) return false;
        var expected = await _store.GetActiveProviderAccountExternalIdAsync("Amazon", ct);
        var stored = await _store.GetDownloadEngineProfileAccountIdAsync("Nile", ct);
        if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, stored, StringComparison.Ordinal)) return false;
        try
        {
            return await _profiles.WithProfileAsync("Nile", directory =>
                Task.FromResult(string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), expected, StringComparison.Ordinal)), ct);
        }
        catch (CryptographicException) { return false; }
    }

    public async Task<DownloadSizeEstimate> EstimateDownloadSizeAsync(GameCopy copy, string language, CancellationToken ct = default)
    {
        return await EstimateDownloadSizeAsync(copy.Store, copy.ExternalId, language, ct);
    }

    public long GetReservedBytesForVolume(string path, string? excludeJobId = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !DestinationVolumeService.TryGetVolumeLabel(path, out var targetVolume))
            return 0;
        long total = 0;
        foreach (var job in _jobs.Values)
        {
            if (excludeJobId is not null && string.Equals(job.Id, excludeJobId, StringComparison.Ordinal))
                continue;
            if (job.State is not ("Queued" or "Downloading" or "Paused"))
                continue;
            if (!DestinationVolumeService.TryGetVolumeLabel(job.InstallPath, out var jobVolume)
                || !string.Equals(jobVolume, targetVolume, StringComparison.OrdinalIgnoreCase))
                continue;
            var required = job.RequiredFreeBytes
                ?? (string.Equals(job.Operation, "Install", StringComparison.Ordinal) ? job.EstimatedInstalledBytes : null);
            if (required is not > 0) continue;
            var remaining = Math.Max(0, required.Value - Math.Max(0, job.BytesDownloaded));
            total = total > long.MaxValue - remaining ? long.MaxValue : total + remaining;
        }
        return total;
    }

    public async Task<DownloadContentInspection> InspectContentAsync(GameCopy copy, string language, CancellationToken ct = default)
    {
        var normalizedLang = copy.Store == "GOG" ? DownloadContentLanguage.RequireSupported(language) : "engine-default";
        var cacheKey = $"{copy.Store}|{copy.ExternalId}|{normalizedLang}";
        var installedDlcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (copy.Id > 0)
        {
            var receipt = await _store.GetManagedInstallReceiptAsync(copy.Id, ct);
            if (receipt?.InstalledDlcIds is { Count: > 0 } existing)
                foreach (var id in existing) installedDlcs.Add(id);
        }

        if (_contentInspectionCache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.CachedAtUtc < TimeSpan.FromMinutes(5))
        {
            if (cached.Inspection.Dlcs.Count == 0) return cached.Inspection;
            var refreshed = cached.Inspection.Dlcs
                .Select(d => d with { IsInstalled = installedDlcs.Contains(d.Id) }).ToArray();
            return cached.Inspection with { Dlcs = refreshed };
        }

        DownloadContentInspection inspection;
        var cacheable = false;
        if (copy.Store == "Amazon")
        {
            var est = await EstimateDownloadSizeAsync(copy.Store, copy.ExternalId, normalizedLang, ct);
            inspection = DownloadContentInspection.FromBaseOnly(est);
            cacheable = est.DownloadBytes is not null || est.InstalledBytes is not null;
        }
        else if (copy.Store == "Epic")
        {
            var epicOk = false;
            inspection = await _profiles.WithProfileAsync("Legendary", async directory =>
            {
                var account = await _store.GetActiveProviderAccountExternalIdAsync("Epic", ct);
                await SeedLegendarySessionAsync(directory, ct, account);
                var infoOut = new StringBuilder();
                string? listJson = null;
                int infoCode;
                try
                {
                    infoCode = await _runner.RunAsync("Legendary", ["info", copy.ExternalId, "--platform", "Windows", "--json"],
                        directory, ct: ct, standardOutput: infoOut);
                    if (_cachedLegendaryListJson is not null && DateTimeOffset.UtcNow - _cachedLegendaryListAtUtc < TimeSpan.FromMinutes(5))
                    {
                        listJson = _cachedLegendaryListJson;
                    }
                    else
                    {
                        var listOut = new StringBuilder();
                        var listCode = await _runner.RunAsync("Legendary", ["list", "--platform", "Windows", "--json"], directory, ct: ct, standardOutput: listOut);
                        if (listCode == 0 && listOut.Length > 0)
                        {
                            listJson = listOut.ToString();
                            _cachedLegendaryListJson = listJson;
                            _cachedLegendaryListAtUtc = DateTimeOffset.UtcNow;
                        }
                    }
                }
                finally { await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                epicOk = infoCode == 0 && listJson is not null;
                return DownloadContentInspector.ParseLegendaryContentInspection(
                    infoCode == 0 ? infoOut.ToString() : null, listJson, copy.ExternalId, installedDlcs);
            }, ct);
            cacheable = epicOk;
        }
        else if (copy.Store == "GOG")
        {
            if (!await HasGogCredentialsAsync(ct))
                return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("Connect the owning GOG account to calculate an estimate."));
            var gogOk = false;
            inspection = await _profiles.WithProfileAsync("Gogdl", async directory =>
            {
                var output = new StringBuilder();
                var code = await _runner.RunAsync("Gogdl", ["info", copy.ExternalId, "--platform", "windows", "--lang", normalizedLang, "--with-dlcs"],
                    directory, ct: ct, standardOutput: output);
                if (code != 0)
                    return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("gogdl could not estimate this game's content."));
                gogOk = true;
                return DownloadContentInspector.ParseGogContentInspection(output.ToString(), copy.ExternalId, normalizedLang, installedDlcs);
            }, ct);
            cacheable = gogOk;
        }
        else
        {
            inspection = DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown());
        }

        if (cacheable)
            _contentInspectionCache[cacheKey] = (DateTimeOffset.UtcNow, inspection);
        return inspection;
    }

    private async Task<DownloadSizeEstimate> EstimateDownloadSizeAsync(string store, string externalId, string language, CancellationToken ct)
    {
        if (store == "Amazon")
        {
            if (!LaunchLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(externalId)
                || !await HasAmazonCredentialsAsync(ct))
                return DownloadSizeEstimate.Unknown("Connect the Amazon account that owns this game to calculate an estimate.");
            var expectedAccount = await _store.GetActiveProviderAccountExternalIdAsync("Amazon", ct);
            return await _profiles.WithProfileAsync("Nile", async directory =>
            {
                if (!string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), expectedAccount, StringComparison.Ordinal))
                    return DownloadSizeEstimate.Unknown("Reconnect the Amazon account that owns this game to calculate an estimate.");
                var output = new StringBuilder();
                var code = await _runner.RunAsync("Nile", ["install", externalId, "--info", "--json"], directory,
                    ct: ct, standardOutput: output);
                return code == 0 ? ParseNileEstimate(output.ToString()) : DownloadSizeEstimate.Unknown("Nile could not estimate this game's download.");
            }, ct);
        }
        if (store is not ("Epic" or "GOG")) return DownloadSizeEstimate.Unknown();
        var engine = store == "Epic" ? "Legendary" : "Gogdl";
        if (engine == "Legendary")
            return await _profiles.WithProfileAsync(engine, async directory =>
            {
                var account = await _store.GetActiveProviderAccountExternalIdAsync("Epic", ct);
                await SeedLegendarySessionAsync(directory, ct, account);
                var output = new StringBuilder();
                int code;
                try { code = await _runner.RunAsync(engine, ["info", externalId, "--platform", "Windows", "--json"], directory,
                    ct: ct, standardOutput: output); }
                finally { await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                return code == 0 ? ParseLegendaryEstimate(output.ToString()) : DownloadSizeEstimate.Unknown();
            }, ct);
        if (!await HasGogCredentialsAsync(ct)) return DownloadSizeEstimate.Unknown("Connect the owning GOG account to calculate an estimate.");
        var contentLanguage = DownloadContentLanguage.RequireSupported(language);
        return await _profiles.WithProfileAsync(engine, async directory =>
        {
            IReadOnlyList<string> arguments = ["info", externalId, "--platform", "windows", "--lang", contentLanguage, "--skip-dlcs"];
            var output = new StringBuilder();
            var exitCode = await _runner.RunAsync(engine, arguments, directory, ct: ct, standardOutput: output);
            return exitCode == 0
                ? ParseGogEstimate(output.ToString(), externalId, contentLanguage)
                : DownloadSizeEstimate.Unknown("gogdl could not estimate this game's content.");
        }, ct);
    }

    public async Task ConnectGogAsync(string authorizationCode, CancellationToken ct = default)
    {
        var accountId = await _store.GetActiveProviderAccountExternalIdAsync("GOG", ct);
        if (string.IsNullOrWhiteSpace(accountId))
            throw new InvalidOperationException("Sincroniza primero la biblioteca de GOG para comprobar a qué cuenta pertenece la autorización de descargas.");
        await _profiles.WithProfileAsync("Gogdl", async directory =>
        {
            await GogAuthorization.SaveCodeAsync(authorizationCode, Path.Combine(directory, "auth.json"), ct, accountId);
            return true;
        }, ct);
        _contentInspectionCache.Clear();
    }

    public async Task DisconnectEpicAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _epicDisconnecting, 1, 0) != 0)
            throw new InvalidOperationException("La desconexión de Epic ya está en curso.");
        try
        {
            await DisconnectStoreJobsAsync("Epic", ct);
            await _profiles.RemoveProfileAsync("Legendary", ct);
            _contentInspectionCache.Clear();
            _cachedLegendaryListJson = null;
        }
        finally { Interlocked.Exchange(ref _epicDisconnecting, 0); }
    }

    public async Task DisconnectGogAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _gogDisconnecting, 1, 0) != 0)
            throw new InvalidOperationException("La desconexión de GOG ya está en curso.");
        try
        {
            await DisconnectStoreJobsAsync("GOG", ct);
            await _profiles.RemoveProfileAsync("Gogdl", ct);
            _contentInspectionCache.Clear();
        }
        finally { Interlocked.Exchange(ref _gogDisconnecting, 0); }
    }

    public async Task DisconnectAmazonAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _amazonDisconnecting, 1, 0) != 0)
            throw new InvalidOperationException("La desconexión de Amazon ya está en curso.");
        try
        {
            await DisconnectStoreJobsAsync("Amazon", ct);
            await _profiles.DisconnectAmazonAccountAsync(ct);
            _contentInspectionCache.Clear();
        }
        finally { Interlocked.Exchange(ref _amazonDisconnecting, 0); }
    }

    private async Task DisconnectStoreJobsAsync(string storeName, CancellationToken ct)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            foreach (var job in _jobs.Values.Where(item => item.Store == storeName
                && item.State is "Queued" or "Downloading" or "Paused" or "SetupPending" or "Failed" or "Canceled").ToArray())
            {
                if (_activeJobId == job.Id && job.State == "Downloading")
                {
                    _stopReasons[job.Id] = "NeedsAccount";
                    _activeCancellation?.Cancel();
                    continue;
                }
                job.State = "NeedsAccount";
                job.ErrorMessage = "The job belongs to a different store account. Reconnect the original account to resume it.";
                job.SpeedBytesPerSecond = 0; job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistAsync(job, CancellationToken.None); Publish(job);
            }
        }
        finally { _jobsGate.Release(); }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await _jobsGate.WaitAsync(ct);
            try { if (_activeJobId is null || _jobs.GetValueOrDefault(_activeJobId)?.Store != storeName) break; }
            finally { _jobsGate.Release(); }
            await WaitForActiveExecutionAsync().WaitAsync(ct);
        }
    }

    public async Task<DownloadJob> EnqueueAsync(GameCopy copy, string title, string installRoot, string language,
        string operation = "Install", DownloadSizeEstimate? estimate = null, CancellationToken ct = default,
        DownloadPriority priority = DownloadPriority.Normal, DateTimeOffset? scheduledForUtc = null,
        DownloadDlcSelectionMode dlcSelectionMode = DownloadDlcSelectionMode.SkipAll,
        IReadOnlyList<string>? selectedDlcIds = null)
    {
        ThrowIfDisposed();
        if (scheduledForUtc is { } requestedSchedule && requestedSchedule.ToUniversalTime() <= DateTimeOffset.UtcNow)
            throw new ArgumentOutOfRangeException(nameof(scheduledForUtc), "Selecciona una hora futura.");
        if (copy.IsRetired) throw new InvalidOperationException("Restaura esta copia desde Organizar juegos antes de instalarla.");
        if (copy.Store is not ("Epic" or "GOG" or "Amazon")) throw new InvalidOperationException("Este origen no admite descargas integradas.");
        if (copy.Store == "Amazon" && !LaunchLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(copy.ExternalId))
            throw new InvalidOperationException("El identificador de Amazon no es válido. Vuelve a sincronizar la biblioteca.");
        if (string.IsNullOrWhiteSpace(copy.ExternalId) || string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException("Faltan identificadores para descargar esta copia.");
        if (copy.Store == "Epic")
        {
            if (copy.OwnershipStatus != "CurrentAccount") throw new InvalidOperationException("Conecta y sincroniza la cuenta propietaria de Epic antes de descargar.");
            if (!string.IsNullOrWhiteSpace(copy.ManagedBy)) throw new InvalidOperationException("Esta copia necesita el cliente oficial de " + copy.ManagedBy + ".");
            if (string.IsNullOrWhiteSpace(copy.ProviderNamespace) || string.IsNullOrWhiteSpace(copy.CatalogItemId))
                throw new InvalidOperationException("Epic no ha proporcionado los identificadores necesarios para instalar este juego.");
            _ = await _epicSessions.GetValidAsync(ct: ct);
        }
        else if (copy.Store == "GOG")
        {
            if (copy.OwnershipStatus != "CurrentAccount") throw new InvalidOperationException("Sincroniza la biblioteca de la cuenta GOG propietaria antes de descargar.");
            if (!await HasGogCredentialsAsync(ct)) throw new InvalidOperationException("Conecta tu cuenta de GOG desde Descargas antes de instalar.");
        }
        else if (copy.OwnershipStatus != "CurrentAccount" || !await HasAmazonCredentialsAsync(ct))
            throw new InvalidOperationException("Conecta y sincroniza la cuenta de Amazon propietaria antes de descargar.");

        operation = operation switch { "Update" => "Update", "Repair" => "Repair", _ => "Install" };
        if (copy.Store == "GOG" && estimate?.IsContentLanguageSupported == false)
            throw new InvalidOperationException(estimate.Note ?? "This game does not offer the selected content language according to the GOG manifest.");
        if (copy.Store == "GOG") language = DownloadContentLanguage.RequireSupported(language);
        else language = "engine-default";
        if (copy.IsInstalled && copy.InstallBackend != BackendFor(copy.Store))
            throw new InvalidOperationException("Esta instalación no la gestiona LaunchLess; usa el cliente que la instaló.");
        if (!copy.IsInstalled && operation is "Update" or "Repair") throw new InvalidOperationException("Instala el juego antes de actualizarlo o repararlo.");
        if (copy.IsInstalled && operation == "Install") operation = "Update";

        string root;
        string path;
        if (copy.IsInstalled)
        {
            path = Path.GetFullPath(copy.WorkingDirectory);
            root = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("La ruta de instalación no es válida.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(installRoot)) throw new InvalidOperationException("Selecciona una carpeta de instalación.");
            root = Path.GetFullPath(installRoot.Trim());
            Directory.CreateDirectory(root);
            path = DownloadInstallPaths.GetGameInstallPath(root, title);
            var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("La carpeta del juego debe estar dentro de la ubicación elegida.");
            if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new InvalidOperationException("La carpeta elegida ya contiene archivos. Selecciona otra ubicación o usa Reanudar para continuar la descarga existente.");
        }
        if (!DestinationVolumeService.TryValidateWritableDirectory(root, out var writeError))
            throw new InvalidOperationException(writeError ?? DownloadFailureClassifier.UserMessage("AccessDenied"));

        var effectiveDlcMode = copy.Store is "Epic" or "GOG" ? dlcSelectionMode : DownloadDlcSelectionMode.SkipAll;
        var effectiveDlcIds = effectiveDlcMode is DownloadDlcSelectionMode.SelectedOnly or DownloadDlcSelectionMode.AllOwned
            ? selectedDlcIds
            : null;
        if (effectiveDlcMode == DownloadDlcSelectionMode.SelectedOnly && (effectiveDlcIds is null || effectiveDlcIds.Count == 0))
            effectiveDlcMode = DownloadDlcSelectionMode.SkipAll;

        var job = new DownloadJob(Guid.NewGuid().ToString("N"), copy.GameId, copy.Id, copy.Store, copy.ExternalId, title,
            root, path, copy.Store == "GOG" ? DownloadContentLanguage.RequireSupported(language) : "engine-default",
            operation, totalBytes: estimate?.IsExact == true ? estimate.DownloadBytes ?? 0 : 0,
            providerNamespace: copy.ProviderNamespace, catalogItemId: copy.CatalogItemId, artifactId: copy.ArtifactId,
            priority: (int)priority, estimatedDownloadBytes: estimate?.DownloadBytes, estimatedInstalledBytes: estimate?.InstalledBytes,
            requiredFreeBytes: estimate?.RequiredFreeBytes, estimateSource: estimate is null ? null : copy.Store switch { "Epic" => "Legendary manifest", "GOG" => "gogdl manifest", _ => "Nile" },
            estimateUpdatedAtUtc: estimate is null ? null : DateTimeOffset.UtcNow, scheduledForUtc: scheduledForUtc,
            dlcSelectionMode: effectiveDlcMode, selectedDlcIds: effectiveDlcIds);
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (copy.Store == "Amazon" && Volatile.Read(ref _amazonDisconnecting) != 0)
                throw new InvalidOperationException("Espera a que termine la desconexión de Amazon antes de añadir descargas.");
            if (!DestinationVolumeService.TryGetAvailableBytes(path, out var freeSpace, out var volumeLabel))
                throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
            var reservedByQueue = GetReservedBytesForVolume(path);
            var storage = DownloadStoragePolicy.EvaluateWithQueueReserve(operation, estimate, freeSpace, reservedByQueue, volumeLabel);
            if (storage.State == DownloadStorageState.Insufficient)
                throw new InvalidOperationException(LocalizationService.Format("Not enough space: missing {0} on {1}.", FormatBytes(storage.MissingBytes ?? 0), storage.VolumeLabel ?? "destination"));
            if (_jobs.Values.Any(existing => SamePath(existing.InstallPath, job.InstallPath)
                && existing.State is "Queued" or "Downloading" or "Paused" or "NeedsAccount" or "NeedsReview" or "SetupPending"))
                throw new InvalidOperationException("Ya hay una descarga activa en esa carpeta.");
            job.QueueOrder = NextQueueOrder();
            await _store.CreateDownloadJobAsync(job, ct);
            if (!_jobs.TryAdd(job.Id, job)) throw new InvalidOperationException("No se pudo añadir la tarea a la cola.");
        }
        catch { _jobs.TryRemove(job.Id, out _); await _store.RemoveDownloadJobAsync(job.Id, CancellationToken.None); throw; }
        finally { _jobsGate.Release(); }
        Publish(job); SignalWorker(); return job;
    }

    public async Task PauseAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State == "Queued")
            {
                job.State = "Paused"; job.PauseReason = "User"; job.SpeedBytesPerSecond = 0;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistAsync(job, ct); Publish(job);
                return;
            }
            if (job.State != "Downloading") return;
            job.PauseReason = "User";
            _stopReasons[id] = "Paused";
            if (_activeJobId == id) _activeCancellation?.Cancel();
        }
        finally { _jobsGate.Release(); }
    }

    public async Task ResumeAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Paused" or "Queued" or "NeedsAccount")) return;
            job.State = "Queued"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null; job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0;
            await PersistAsync(job, ct); Publish(job);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public async Task CancelAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is "Completed" or "Canceled" or "Failed") return;
            if (_activeJobId == id && job.State == "Downloading")
            {
                job.PauseReason = null; _stopReasons[id] = "Canceled"; _activeCancellation?.Cancel(); return;
            }
            job.State = "Canceled"; job.PauseReason = null; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; job.FailureCode = null; job.FailureDiagnostic = null; await PersistAsync(job, ct); Publish(job);
        }
        finally { _jobsGate.Release(); }
    }

    public async Task RetryAsync(string id, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is not ("Failed" or "Canceled" or "SetupPending")) return;
            if (!Directory.Exists(job.InstallPath)) Directory.CreateDirectory(job.InstallPath);
            job.State = "Queued"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null; job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0; await PersistAsync(job, ct); Publish(job);
        }
        finally { _jobsGate.Release(); }
        SignalWorker();
    }

    public async Task RemoveFromHistoryAsync(string id, bool deleteFiles, CancellationToken ct = default)
    {
        await _jobsGate.WaitAsync(ct);
        try
        {
            var job = RequireJob(id);
            if (job.State is "Downloading" or "Queued") throw new InvalidOperationException("Pausa o cancela la descarga antes de quitarla.");
            if (job.State == "SetupPending") throw new InvalidOperationException(LocalizationService.Translate("Reintenta la preparación o desinstala el juego antes de quitar esta tarea."));
            if (deleteFiles)
            {
                if (job.State is "Completed" or "SetupPending") throw new InvalidOperationException("Una instalación completada se debe desinstalar desde la ficha del juego.");
                if (job.Operation != "Install") throw new InvalidOperationException("Los archivos de una instalación existente no se pueden quitar como archivos parciales.");
                DeleteGameFolderSafely(job.InstallRoot, job.InstallPath);
            }
            await _store.RemoveDownloadJobAsync(id, ct);
            _jobs.TryRemove(id, out _);
            _pendingStorageWrites.TryRemove(id, out _);
        }
        finally { _jobsGate.Release(); }
        PublishRemoved(id);
    }

    public async Task UninstallAsync(GameCopy copy, CancellationToken ct = default)
    {
        if (copy.IsRetired) throw new InvalidOperationException("Restaura la copia antes de desinstalarla.");
        if (copy.InstallBackend != BackendFor(copy.Store) || !copy.IsInstalled)
            throw new InvalidOperationException("LaunchLess no gestiona esta instalación.");
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (_jobs.Values.Any(item => item.GameCopyId == copy.Id && item.State is "Queued" or "Downloading"))
                throw new InvalidOperationException("Espera a que termine la descarga antes de desinstalar el juego.");
        }
        finally { _jobsGate.Release(); }
        var receipt = await _store.GetManagedInstallReceiptAsync(copy.Id, ct)
            ?? throw new InvalidOperationException("No hay un recibo verificable de esta instalación. Se conservarán los archivos.");
        if (!await _store.ValidateManagedInstallReceiptAsync(copy.Id, receipt.ReceiptId, ct)
            || receipt.Store != copy.Store || receipt.ExternalId != copy.ExternalId
            || receipt.Backend != copy.InstallBackend || !SamePath(receipt.InstallPath, copy.WorkingDirectory))
            throw new InvalidOperationException("El recibo ya no coincide con la instalación detectada. Se conservarán los archivos.");
        if (copy.Store == "Epic")
        {
            var activeAccount = await _store.GetActiveProviderAccountExternalIdAsync("Epic", ct);
            if (!string.Equals(activeAccount, receipt.AccountExternalId, StringComparison.Ordinal))
                throw new InvalidOperationException("Reconecta la cuenta Epic que instaló este juego antes de retirarlo del catálogo. Se conservarán los archivos.");
            await _profiles.WithProfileAsync("Legendary", async directory =>
            {
                await SeedLegendarySessionAsync(directory, ct, receipt.AccountExternalId);
                if (!await _store.ValidateManagedInstallReceiptAsync(copy.Id, receipt.ReceiptId, ct))
                    throw new InvalidOperationException("La instalación cambió durante la operación. Se conservarán los archivos.");
                DeleteGameFolderSafely(receipt.InstallRoot, receipt.InstallPath);
                var installedPath = Path.Combine(DownloadEngineProfilePaths.LegendaryDirectory(directory), "installed.json");
                var registeredInCatalog = true;
                if (File.Exists(installedPath))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(installedPath, ct));
                        registeredInCatalog = doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty(copy.ExternalId, out _);
                    }
                    catch (JsonException) { }
                }
                if (registeredInCatalog)
                {
                    var exit = 0;
                    try { exit = await _runner.RunAsync("Legendary", ["-y", "uninstall", copy.ExternalId, "--keep-files"], directory, ct: ct); }
                    finally { await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                    if (exit != 0 && Directory.Exists(receipt.InstallPath))
                        throw new InvalidOperationException("Legendary no pudo retirar la instalación de su catálogo. Los archivos se conservan.");
                }
                return true;
            }, ct);
        }
        else if (copy.Store == "Amazon")
        {
            var activeAccount = await _store.GetActiveProviderAccountExternalIdAsync("Amazon", ct);
            if (!string.Equals(activeAccount, receipt.AccountExternalId, StringComparison.Ordinal))
                throw new InvalidOperationException("Reconecta la cuenta Amazon propietaria antes de retirar esta instalación. Se conservarán los archivos.");
            if (!LaunchLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(copy.ExternalId))
                throw new InvalidOperationException("El identificador del juego no es válido. Se conservarán los archivos.");
            await _profiles.WithProfileAsync("Nile", async directory =>
            {
                if (!await _store.ValidateManagedInstallReceiptAsync(copy.Id, receipt.ReceiptId, ct)
                    || !string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), receipt.AccountExternalId, StringComparison.Ordinal)
                    || !NileInstallationMatches(directory, copy.ExternalId, receipt.InstallPath))
                    throw new InvalidOperationException("La instalación o la cuenta de Amazon ha cambiado. Se conservarán los archivos.");
                if (copy.ExternalId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || copy.ExternalId is "." or "..")
                    throw new InvalidOperationException("El identificador del juego no es válido. Se conservarán los archivos.");
                var installedFile = Path.Combine(directory, "nile", "installed.json");
                var entries = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(installedFile, ct)) as System.Text.Json.Nodes.JsonArray
                    ?? throw new InvalidOperationException("El catálogo de instalaciones de Amazon no es válido.");
                var entry = entries.Single(item => item?["id"]?.GetValue<string>() == copy.ExternalId);
                DeleteGameFolderSafely(receipt.InstallRoot, receipt.InstallPath);
                entries.Remove(entry);
                await File.WriteAllTextAsync(installedFile, entries.ToJsonString(), ct);
                var manifest = Path.Combine(directory, "nile", "manifests", copy.ExternalId + ".raw");
                if (File.Exists(manifest)) File.Delete(manifest);
                return true;
            }, ct);
        }
        else
        {
            if (!await _store.ValidateManagedInstallReceiptAsync(copy.Id, receipt.ReceiptId, ct))
                throw new InvalidOperationException("La instalación cambió durante la operación. Se conservarán los archivos.");
            DeleteGameFolderSafely(receipt.InstallRoot, receipt.InstallPath);
        }
        await _store.ClearManagedInstallationAsync(copy.Id, receipt.ReceiptId, ct);
        await _jobsGate.WaitAsync(CancellationToken.None);
        try
        {
            foreach (var pending in _jobs.Values.Where(item => item.GameCopyId == copy.Id && item.State == "SetupPending").ToArray())
            {
                await _store.RemoveDownloadJobAsync(pending.Id, CancellationToken.None);
                _jobs.TryRemove(pending.Id, out _);
                _pendingStorageWrites.TryRemove(pending.Id, out _);
                PublishRemoved(pending.Id);
            }
        }
        finally { _jobsGate.Release(); }
    }

    public async Task LaunchAsync(Game game, GameCopy copy, CancellationToken ct = default, string? launchReservationId = null)
    {
        if (copy.InstallBackend != BackendFor(copy.Store) || !copy.IsInstalled)
            throw new InvalidOperationException("LaunchLess no gestiona esta instalación.");
        var receipt = await _store.GetManagedInstallReceiptAsync(copy.Id, ct)
            ?? throw new InvalidOperationException("No hay un recibo verificable para iniciar esta instalación gestionada.");
        if (!await _store.ValidateManagedInstallReceiptAsync(copy.Id, receipt.ReceiptId, ct))
            throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
        var activeAccount = await _store.GetActiveProviderAccountExternalIdAsync(copy.Store, ct);
        if (!string.Equals(activeAccount, receipt.AccountExternalId, StringComparison.Ordinal))
            throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
        var engine = BackendFor(copy.Store);
        if (engine == "Gogdl" && !await HasGogCredentialsAsync(ct))
            throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
        await _profiles.WithProfileAsync(engine, async directory =>
        {
            if (!await _store.ValidateManagedInstallReceiptAsync(copy.Id, receipt.ReceiptId, ct))
                throw new DownloadJobValidationException("NeedsReview", "The game copy or library changed. Review this job before continuing.");
            var latestAccount = await _store.GetActiveProviderAccountExternalIdAsync(copy.Store, ct);
            if (!string.Equals(latestAccount, receipt.AccountExternalId, StringComparison.Ordinal))
                throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");

            IReadOnlyList<string> arguments;
            if (engine == "Legendary")
            {
                await SeedLegendarySessionAsync(directory, ct, receipt.AccountExternalId);
                arguments = ["launch", copy.ExternalId];
            }
            else if (engine == "Gogdl")
            {
                var profileAccount = GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json"));
                if (!string.Equals(profileAccount, receipt.AccountExternalId, StringComparison.Ordinal))
                    throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
                var pendingSetup = _jobs.Values.Where(item => item.GameCopyId == copy.Id && item.State == "SetupPending")
                    .OrderByDescending(item => item.CreatedAtUtc).FirstOrDefault();
                if (pendingSetup is not null)
                {
                    try
                    {
                        await CompleteGogSetupAsync(pendingSetup, directory, ct);
                        pendingSetup.State = "Completed"; pendingSetup.ErrorMessage = null; pendingSetup.ProgressPercent = 100;
                        await SaveAndPublishAsync(pendingSetup);
                    }
                    catch (GogSetupPendingException error)
                    {
                        pendingSetup.ErrorMessage = "No se pudieron instalar las dependencias de GOG. Reintenta la preparación.";
                        await SaveAndPublishAsync(pendingSetup);
                        throw new InvalidOperationException(pendingSetup.ErrorMessage, error);
                    }
                }
                arguments = ["launch", copy.WorkingDirectory, copy.ExternalId, "--platform", "windows"];
            }
            else
            {
                if (!LaunchLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(copy.ExternalId)
                    || !string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), receipt.AccountExternalId, StringComparison.Ordinal)
                    || !NileInstallationMatches(directory, copy.ExternalId, copy.WorkingDirectory))
                    throw new DownloadJobValidationException("NeedsReview", "La instalación o la cuenta de Amazon ya no coincide. Vuelve a sincronizar.");
                arguments = ["launch", copy.ExternalId];
            }
            var overrides = await _store.GetGameLaunchOverridesAsync(game.Id, ct);
            var extraArgs = GameLaunchToolRunner.TokenizeArguments(overrides?.ExtraArguments);
            if (extraArgs.Count > 0)
            {
                var combined = new List<string>(arguments.Count + extraArgs.Count);
                combined.AddRange(arguments);
                combined.AddRange(extraArgs);
                arguments = combined;
            }
            Dictionary<string, string>? extraEnv = null;
            if (overrides?.EnvironmentVariables is { Count: > 0 } envList)
            {
                extraEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in envList)
                {
                    if (GameLaunchToolRunner.IsEnvironmentVariableAllowed(entry.Key, out _))
                        extraEnv[entry.Key.Trim()] = entry.Value ?? "";
                }
            }
            var exit = 0;
            try
            {
                exit = await _runner.RunAsync(engine, arguments, directory, progress: null, ct: ct, standardOutput: null,
                    processStarted: _launcher is null ? null : process =>
                        _launcher.ObserveManagedLaunch(game, copy, process, receipt.AccountExternalId, receipt.LibraryIdentity,
                            launchReservationId ?? string.Empty),
                    standardError: null, useDownloadProxy: false, extraEnvironment: extraEnv);
            }
            finally { if (engine == "Legendary") await SyncLegendarySessionAsync(directory, CancellationToken.None); }
            if (exit != 0) throw new InvalidOperationException("El motor no pudo iniciar el juego.");
            // A managed launcher can hand the game to a process that is outside the tracked tree.
            // Persist the successful launch as recent even when that prevents session observation.
            await _store.RecordManagedLaunchAsync(game.Id, copy.Id, copy.Store, receipt.AccountExternalId,
                receipt.LibraryIdentity, ct);
            return true;
        }, ct);
    }


    private async Task SaveAndPublishAsync(DownloadJob job)
    {
        await _jobsGate.WaitAsync();
        try { job.UpdatedAtUtc = DateTimeOffset.UtcNow; await PersistAsync(job, CancellationToken.None); Publish(job); }
        finally { _jobsGate.Release(); }
    }

    public async Task RetryStorageAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!HasStorageIssue) return;
        _activeCancellation?.Cancel();
        await WaitForActiveExecutionAsync().WaitAsync(ct);
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (!HasStorageIssue) return;
            var pending = _pendingStorageWrites.Values.OrderBy(job => job.QueueOrder).ThenBy(job => job.Id, StringComparer.Ordinal).ToArray();
            foreach (var job in pending) await PersistAsync(job, ct);
            await _store.GetDownloadJobsAsync(ct);
            if (_pendingStorageWrites.Count != 0)
                throw new InvalidOperationException("The download queue changed while storage recovery was in progress.");
            ClearStorageIssue();
        }
        catch (Exception error) when (TryWrapStorageError(error, "restore the download queue", out _))
        {
            _ = TryWrapStorageError(error, "restore the download queue", out var storageError);
            RegisterStorageIssue(storageError!);
            throw new InvalidOperationException(LocalizationService.Translate(
                "Download queue storage is still unavailable. Check access and try again."), storageError);
        }
        finally { _jobsGate.Release(); }
        ReleaseStorageRecovery();
        SignalWorker();
    }

    private async Task PersistAsync(DownloadJob job, CancellationToken ct)
    {
        try
        {
            if (_persistDownloadJob is { } persist) await persist(job, ct);
            else await _store.SaveDownloadJobAsync(job, ct);
            _pendingStorageWrites.TryRemove(job.Id, out _);
        }
        catch (Exception error) when (TryWrapStorageError(error, "save a download job", out _))
        {
            _ = TryWrapStorageError(error, "save a download job", out var storageError);
            RegisterStorageIssue(storageError!, job);
            throw storageError!;
        }
    }

    private async Task<DownloadJobValidation> ValidateDownloadJobAsync(DownloadJob job, CancellationToken ct)
    {
        try
        {
            return _validateDownloadJob is { } validate
                ? await validate(job, ct)
                : await _store.ValidateDownloadJobAsync(job, ct);
        }
        catch (Exception error) when (TryWrapStorageError(error, "validate a download job", out _))
        {
            _ = TryWrapStorageError(error, "validate a download job", out var storageError);
            RegisterStorageIssue(storageError!, job);
            throw storageError!;
        }
    }

    private async Task RunStorageOperationAsync(string operation, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        try { await action(ct); }
        catch (Exception error) when (TryWrapStorageError(error, operation, out _))
        {
            _ = TryWrapStorageError(error, operation, out var storageError);
            RegisterStorageIssue(storageError!);
            throw storageError!;
        }
    }

    private static bool TryWrapStorageError(Exception error, string operation, out DownloadQueueStorageException? storageError)
    {
        if (error is DownloadQueueStorageException existing)
        {
            storageError = existing;
            return true;
        }
        if (FindStorageException(error) is { } storageException)
        {
            storageError = new(ClassifyStorageError(storageException), operation, storageException);
            return true;
        }
        storageError = null;
        return false;
    }

    private static Exception? FindStorageException(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is SqliteException or IOException or UnauthorizedAccessException) return current;
        return null;
    }

    internal static DownloadQueueStorageState ClassifyStorageError(Exception error)
    {
        if (error is DownloadQueueStorageException wrapped) return wrapped.State;
        var storageException = FindStorageException(error);
        if (storageException is SqliteException sqlite)
            return sqlite.SqliteErrorCode is 5 or 6 or 10 or 14 or 15
                ? DownloadQueueStorageState.TemporarilyUnavailable
                : DownloadQueueStorageState.PersistentFailure;
        return storageException is IOException
            ? DownloadQueueStorageState.TemporarilyUnavailable
            : DownloadQueueStorageState.PersistentFailure;
    }

    private void RegisterStorageIssue(DownloadQueueStorageException error, DownloadJob? job = null)
    {
        if (job is not null) _pendingStorageWrites[job.Id] = job;
        SetStorageState(error.State);
        _activeCancellation?.Cancel();
    }

    private void RegisterWorkerFailure(Exception error, DownloadJob? job)
    {
        Debug.WriteLine($"The download queue worker stopped safely: {error}");
        if (job is not null)
        {
            if (job.State == "Downloading")
            {
                job.State = "Paused"; job.PauseReason = "WorkerFailure"; job.SpeedBytesPerSecond = 0;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            }
            _pendingStorageWrites[job.Id] = job;
            Publish(job);
        }
        SetStorageState(DownloadQueueStorageState.WorkerFailure);
        _activeCancellation?.Cancel();
    }

    private void HandleExecutionStorageFailure(DownloadJob job, DownloadQueueStorageException error)
    {
        if (job.State == "Downloading")
        {
            if (error.Operation == "save the managed installation")
            {
                job.State = "NeedsReview"; job.PauseReason = null;
                ApplyFailure(job, "The installation finished, but its library record could not be saved. Review it before trying again.", state: job.State);
            }
            else { job.State = "Paused"; job.PauseReason = "StorageUnavailable"; }
            job.SpeedBytesPerSecond = 0;
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
        }
        RegisterStorageIssue(error, job);
        Publish(job);
    }

    private void SetStorageState(DownloadQueueStorageState state)
    {
        lock (_storageStateGate)
        {
            var current = (DownloadQueueStorageState)_storageState;
            if (current == state || current == DownloadQueueStorageState.PersistentFailure
                && state == DownloadQueueStorageState.TemporarilyUnavailable) return;
            Volatile.Write(ref _storageState, (int)state);
        }
        NotifyQueueSettingsChanged();
    }

    private void ClearStorageIssue()
    {
        lock (_storageStateGate) Volatile.Write(ref _storageState, (int)DownloadQueueStorageState.Ready);
        NotifyQueueSettingsChanged();
    }

    private void ReleaseStorageRecovery()
    {
        try { _storageRecovery.Release(); } catch (SemaphoreFullException) { }
    }

    private void BeginActiveExecution()
    {
        lock (_activeExecutionGate)
            _activeExecutionFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void EndActiveExecution()
    {
        TaskCompletionSource? finished;
        lock (_activeExecutionGate)
        {
            finished = _activeExecutionFinished;
            _activeExecutionFinished = null;
        }
        finished?.TrySetResult();
    }

    private Task WaitForActiveExecutionAsync()
    {
        lock (_activeExecutionGate) return _activeExecutionFinished?.Task ?? Task.CompletedTask;
    }

    private DownloadJob RequireJob(string id) => _jobs.TryGetValue(id, out var job) ? job : throw new InvalidOperationException("No se encuentra la tarea de descarga.");
    private void Publish(DownloadJob job)
    {
        if (JobChanged is not { } handlers) return;
        foreach (Action<DownloadJob> handler in handlers.GetInvocationList())
            try { handler(job); } catch (Exception error) { Debug.WriteLine($"A download job observer failed: {error}"); }
    }
    private void PublishRemoved(string id)
    {
        if (JobRemoved is not { } handlers) return;
        foreach (Action<string> handler in handlers.GetInvocationList())
            try { handler(id); } catch (Exception error) { Debug.WriteLine($"A download removal observer failed: {error}"); }
    }
    private void NotifyQueueSettingsChanged()
    {
        if (QueueSettingsChanged is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
            try { handler(); } catch (Exception error) { Debug.WriteLine($"A download queue observer failed: {error}"); }
    }
    private void SignalWorker() { if (!_disposed) try { _signal.Release(); } catch (SemaphoreFullException) { } }
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true; _shutdown.Cancel(); _activeCancellation?.Cancel();
        try { if (_worker is not null) await _worker; }
        catch (OperationCanceledException) { }
        catch (Exception error) { Debug.WriteLine($"The download queue worker failed while shutting down: {error}"); }
        finally
        {
            _activeCancellation?.Dispose(); _activeCancellation = null;
            _shutdown.Dispose(); _signal.Dispose(); _storageRecovery.Dispose(); _jobsGate.Dispose();
        }
    }
}
