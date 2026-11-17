using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Downloads;

public sealed class DownloadQueueManager : IAsyncDisposable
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

    public static string DefaultInstallRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "LauncherLess");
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

    private async Task<DownloadSizeEstimate> EstimateDownloadSizeAsync(string store, string externalId, string language, CancellationToken ct)
    {
        if (store == "Amazon")
        {
            if (!LauncherLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(externalId)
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
    }

    public async Task DisconnectEpicAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _epicDisconnecting, 1, 0) != 0)
            throw new InvalidOperationException("La desconexión de Epic ya está en curso.");
        try
        {
            await DisconnectStoreJobsAsync("Epic", ct);
            await _profiles.RemoveProfileAsync("Legendary", ct);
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
        DownloadPriority priority = DownloadPriority.Normal, DateTimeOffset? scheduledForUtc = null)
    {
        ThrowIfDisposed();
        if (scheduledForUtc is { } requestedSchedule && requestedSchedule.ToUniversalTime() <= DateTimeOffset.UtcNow)
            throw new ArgumentOutOfRangeException(nameof(scheduledForUtc), "Selecciona una hora futura.");
        if (copy.IsRetired) throw new InvalidOperationException("Restaura esta copia desde Organizar juegos antes de instalarla.");
        if (copy.Store is not ("Epic" or "GOG" or "Amazon")) throw new InvalidOperationException("Este origen no admite descargas integradas.");
        if (copy.Store == "Amazon" && !LauncherLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(copy.ExternalId))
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
            throw new InvalidOperationException("Esta instalación no la gestiona LauncherLess; usa el cliente que la instaló.");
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
        if (!DestinationVolumeService.TryGetAvailableBytes(path, out var freeSpace, out var volumeLabel))
            throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
        var storage = DownloadStoragePolicy.Evaluate(operation, estimate, freeSpace, volumeLabel);
        if (storage.State == DownloadStorageState.Insufficient)
            throw new InvalidOperationException(LocalizationService.Format("Not enough space: missing {0} on {1}.", FormatBytes(storage.MissingBytes ?? 0), storage.VolumeLabel ?? "destination"));
        if (!DestinationVolumeService.TryValidateWritableDirectory(root, out var writeError))
            throw new InvalidOperationException(writeError ?? DownloadFailureClassifier.UserMessage("AccessDenied"));

        var job = new DownloadJob(Guid.NewGuid().ToString("N"), copy.GameId, copy.Id, copy.Store, copy.ExternalId, title,
            root, path, copy.Store == "GOG" ? DownloadContentLanguage.RequireSupported(language) : "engine-default",
            operation, totalBytes: estimate?.IsExact == true ? estimate.DownloadBytes ?? 0 : 0,
            providerNamespace: copy.ProviderNamespace, catalogItemId: copy.CatalogItemId, artifactId: copy.ArtifactId,
            priority: (int)priority, estimatedDownloadBytes: estimate?.DownloadBytes, estimatedInstalledBytes: estimate?.InstalledBytes,
            requiredFreeBytes: estimate?.RequiredFreeBytes, estimateSource: estimate is null ? null : copy.Store switch { "Epic" => "Legendary manifest", "GOG" => "gogdl manifest", _ => "Nile" },
            estimateUpdatedAtUtc: estimate is null ? null : DateTimeOffset.UtcNow, scheduledForUtc: scheduledForUtc);
        await _jobsGate.WaitAsync(ct);
        try
        {
            if (copy.Store == "Amazon" && Volatile.Read(ref _amazonDisconnecting) != 0)
                throw new InvalidOperationException("Espera a que termine la desconexión de Amazon antes de añadir descargas.");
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
            throw new InvalidOperationException("LauncherLess no gestiona esta instalación.");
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
            if (!LauncherLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(copy.ExternalId))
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
            throw new InvalidOperationException("LauncherLess no gestiona esta instalación.");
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
                if (!LauncherLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(copy.ExternalId)
                    || !string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), receipt.AccountExternalId, StringComparison.Ordinal)
                    || !NileInstallationMatches(directory, copy.ExternalId, copy.WorkingDirectory))
                    throw new DownloadJobValidationException("NeedsReview", "La instalación o la cuenta de Amazon ya no coincide. Vuelve a sincronizar.");
                arguments = ["launch", copy.ExternalId];
            }
            var exit = 0;
            try
            {
                exit = await _runner.RunAsync(engine, arguments, directory, ct: ct,
                    processStarted: _launcher is null ? null : process =>
                        _launcher.ObserveManagedLaunch(game, copy, process, receipt.AccountExternalId, receipt.LibraryIdentity,
                            launchReservationId ?? string.Empty));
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

    private async Task WorkerAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            try
            {
                if (HasStorageIssue)
                    await _storageRecovery.WaitAsync(_shutdown.Token);
                await WaitForQueueOrScheduleAsync();
                while (!_shutdown.IsCancellationRequested)
                {
                    if (HasStorageIssue) break;
                    DownloadJob? candidate = null;
                    DownloadJob? job = null;
                    await _jobsGate.WaitAsync(_shutdown.Token);
                    try
                    {
                        if (_queuePaused) break;
                        var now = DateTimeOffset.UtcNow;
                        candidate = _jobs.Values.Where(item => IsEligibleForQueue(item, _queuePaused, now))
                            .OrderByDescending(item => item.Priority).ThenBy(item => item.QueueOrder)
                            .ThenBy(item => item.CreatedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).FirstOrDefault();
                        if (candidate is null) break;
                        var validation = await ValidateDownloadJobAsync(candidate, _shutdown.Token);
                        if (!validation.IsReady)
                        {
                            candidate.State = validation.Readiness.ToString();
                            var readinessFailure = DownloadFailureClassifier.Classify(validation.Message, state: candidate.State);
                            candidate.FailureCode = readinessFailure.Code; candidate.FailureDiagnostic = readinessFailure.Diagnostic;
                            candidate.ErrorMessage = readinessFailure.UserMessage;
                            candidate.SpeedBytesPerSecond = 0; candidate.UpdatedAtUtc = DateTimeOffset.UtcNow;
                            await PersistAsync(candidate, CancellationToken.None); Publish(candidate);
                            continue;
                        }
                        job = candidate;
                        job.ScheduledForUtc = null;
                        job.State = "Downloading"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null;
                        job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0; job.ProgressPhase = "Preparing";
                        job.PhaseProgressPercent = 0; await PersistAsync(job, CancellationToken.None); Publish(job);
                        _activeJobId = job.Id;
                        _activeCancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                        BeginActiveExecution();
                    }
                    catch (DownloadQueueStorageException error)
                    {
                        if (candidate is not null)
                        {
                            if (candidate.State == "Downloading") RestoreQueuedAfterStartFailure(candidate);
                            _pendingStorageWrites[candidate.Id] = candidate;
                            Publish(candidate);
                        }
                        RegisterStorageIssue(error);
                        break;
                    }
                    finally { _jobsGate.Release(); }
                    if (job is null) break;
                    try
                    {
                        if (_executeDownloadJob is { } execute) await execute(job, _activeCancellation!.Token);
                        else await ExecuteJobAsync(job, _activeCancellation!.Token);
                    }
                    catch (DownloadQueueStorageException error) { HandleExecutionStorageFailure(job, error); }
                    catch (Exception error)
                    {
                        job!.State = "Failed"; job.SpeedBytesPerSecond = 0;
                        ApplyFailure(job, error.Message, error);
                        try { await SaveAndPublishAsync(job); }
                        catch (DownloadQueueStorageException storageError) { HandleExecutionStorageFailure(job, storageError); }
                        catch (Exception saveError) { RegisterWorkerFailure(saveError, job); }
                    }
                    finally
                    {
                        _activeCancellation?.Dispose(); _activeCancellation = null; _activeJobId = null;
                        EndActiveExecution();
                    }
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { break; }
            catch (DownloadQueueStorageException error) { RegisterStorageIssue(error); }
            catch (Exception error) { RegisterWorkerFailure(error, _activeJobId is { } id && _jobs.TryGetValue(id, out var active) ? active : null); }
        }
    }

    private static void RestoreQueuedAfterStartFailure(DownloadJob job)
    {
        job.State = "Queued"; job.PauseReason = null; job.ErrorMessage = null; job.FailureCode = null;
        job.FailureDiagnostic = null; job.SpeedBytesPerSecond = 0; job.ProgressPhase = "Preparing";
        job.PhaseProgressPercent = 0;
    }

    private static bool IsEligibleForQueue(DownloadJob job, bool queuePaused, DateTimeOffset now) =>
        !queuePaused && job.State == "Queued" && (job.ScheduledForUtc is null || job.ScheduledForUtc <= now);

    private async Task WaitForQueueOrScheduleAsync()
    {
        if (_shutdown.IsCancellationRequested) return;
        if (_queuePaused)
        {
            await _signal.WaitAsync(_shutdown.Token);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var next = _jobs.Values
            .Where(job => job.State == "Queued" && job.ScheduledForUtc is DateTimeOffset scheduled && scheduled > now)
            .Select(job => job.ScheduledForUtc!.Value)
            .DefaultIfEmpty()
            .Min();
        if (next == default)
        {
            await _signal.WaitAsync(_shutdown.Token);
            return;
        }

        // The one-minute cap also notices system clock changes and lets suspended devices
        // reevaluate deadlines promptly after the process resumes.
        var delay = next - now;
        if (delay > TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
        if (delay <= TimeSpan.Zero) return;
        await _signal.WaitAsync(delay, _shutdown.Token);
    }

    private async Task ExecuteJobAsync(DownloadJob job, CancellationToken ct)
    {
        try
        {
            var readiness = await ValidateDownloadJobAsync(job, ct);
            if (!readiness.IsReady)
            {
                job.State = readiness.Readiness.ToString();
                ApplyFailure(job, readiness.Message, state: job.State);
                job.SpeedBytesPerSecond = 0; job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await SaveAndPublishAsync(job);
                return;
            }
            var engine = BackendFor(job.Store);
            if (engine == "Gogdl" && !await HasGogCredentialsAsync(ct))
                throw new InvalidOperationException("Conecta de nuevo tu cuenta GOG antes de descargar.");
            if (engine == "Gogdl")
            {
                var languageEstimate = await EstimateDownloadSizeAsync(job.Store, job.ExternalId, job.Language, ct);
                if (languageEstimate.IsContentLanguageSupported != true)
                    throw new DownloadJobValidationException("NeedsReview", languageEstimate.Note
                        ?? "Could not verify that the saved content language is offered. Review the job and retry.");
            }
            var lastSaved = DateTimeOffset.MinValue;
            var bytesBeforeRun = job.BytesDownloaded;
            var engineOutput = new StringBuilder();
            var engineError = new StringBuilder();
            using var progressGate = new SemaphoreSlim(1, 1);
            var exitCode = await _profiles.WithProfileAsync(engine, async directory =>
            {
                var currentIdentity = await ValidateDownloadJobAsync(job, ct);
                if (!currentIdentity.IsReady)
                    throw new DownloadJobValidationException(currentIdentity.Readiness.ToString(), currentIdentity.Message ?? "The game copy or library changed. Review this job before continuing.");
                IReadOnlyList<string> arguments;
                if (engine == "Legendary")
                {
                    await SeedLegendarySessionAsync(directory, ct, job.AccountExternalId);
                    var command = "install";
                    arguments = ["-y", command, job.ExternalId, "--base-path", job.InstallRoot, "--game-folder", Path.GetFileName(job.InstallPath), "--platform", "Windows", "--skip-dlcs", "--skip-sdl"];
                    if (job.Operation == "Update") arguments = [.. arguments, "--update-only"];
                    if (job.Operation == "Repair") arguments = [.. arguments, "--repair"];
                }
                else if (engine == "Gogdl")
                {
                    var profileAccount = GogAuthorization.ReadAccountId(Path.Combine(directory, "auth.json"));
                    if (!string.Equals(profileAccount, job.AccountExternalId, StringComparison.Ordinal))
                        throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
                    var command = job.Operation switch
                    {
                        "Install" => "download",
                        "Update" => "update",
                        "Repair" => "repair",
                        _ => throw new InvalidOperationException("gogdl no admite esta operación de descarga.")
                    };
                    arguments = [command, job.ExternalId, "--platform", "windows", "--path", job.InstallPath,
                        "--support", Path.Combine(job.InstallPath, "__support"), "--skip-dlcs", "--lang", job.Language];
                }
                else
                {
                    if (!LauncherLess.Desktop.Services.AccountLibraries.NileLibraryParser.IsValidProductId(job.ExternalId))
                        throw new DownloadJobValidationException("NeedsReview", "El identificador de Amazon no es válido.");
                    if (!string.Equals(DownloadEngineProfileHost.ReadNileAccountId(directory), job.AccountExternalId, StringComparison.Ordinal))
                        throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
                    var command = job.Operation switch { "Install" => "install", "Update" => "update", "Repair" => "verify", _ => throw new InvalidOperationException("Operación de Amazon no compatible.") };
                    arguments = [command, job.ExternalId, "--path", job.InstallPath];
                }
                EnsureTargetVolumeAvailable(job);
                var code = 0;
                try { code = await _runner.RunAsync(engine, arguments, directory, async report =>
                {
                    await progressGate.WaitAsync(ct);
                    try
                    {
                        job.ProgressPhase = report.Phase;
                        job.PhaseProgressPercent = report.PhaseProgressPercent;
                        if (report.Phase != "Verifying") job.ProgressPercent = report.Percent;
                        if (report.TotalBytes > 0) job.TotalBytes = report.TotalBytes;
                        if (report.BytesDownloaded > 0) job.BytesDownloaded = report.BytesDownloaded > long.MaxValue - bytesBeforeRun
                            ? long.MaxValue : bytesBeforeRun + report.BytesDownloaded;
                        job.SpeedBytesPerSecond = report.SpeedBytesPerSecond;
                        job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        Publish(job);
                        if (job.UpdatedAtUtc - lastSaved >= TimeSpan.FromSeconds(2))
                        {
                            lastSaved = job.UpdatedAtUtc;
                            await PersistAsync(job, CancellationToken.None);
                        }
                    }
                    finally { progressGate.Release(); }
                }, ct, standardOutput: engineOutput, standardError: engineError, useDownloadProxy: true); }
                finally { if (engine == "Legendary") await SyncLegendarySessionAsync(directory, CancellationToken.None); }
                if (engine == "Nile" && engineError.ToString().Split('\n').Any(line => line.TrimStart().StartsWith("ERROR [", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Nile informó de un error durante la operación de descarga.");
                if (code == 0 && engine == "Nile" && !NileInstallationMatches(directory, job.ExternalId, job.InstallPath))
                    throw new InvalidOperationException("Nile no confirmó la instalación en la carpeta elegida.");
                return code;
            }, ct);

            if (exitCode != 0)
            {
                var engineName = engine;
                var rawDiagnostic = SummarizeEngineDiagnostic(engineError.ToString(), engineOutput.ToString());
                var failure = DownloadFailureClassifier.Classify(rawDiagnostic);
                var diagnostic = string.Join(" | ", new[] { $"{engineName} exited with code {exitCode}.", rawDiagnostic }.Where(value => !string.IsNullOrWhiteSpace(value)));
                throw new DownloadEngineExecutionException(failure.Code, failure.UserMessage, diagnostic);
            }
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(job.InstallPath)) throw new InvalidOperationException("El motor terminó sin crear la carpeta de instalación.");
            await RunStorageOperationAsync("save the managed installation", token =>
                _store.SetManagedInstallationAsync(job, "", token), CancellationToken.None);
            if (engine == "Gogdl")
                await _profiles.WithProfileAsync(engine, directory => CompleteGogSetupAsync(job, directory, ct), ct);
            ct.ThrowIfCancellationRequested();
            job.State = "Completed"; job.ProgressPercent = 100; job.SpeedBytesPerSecond = 0; job.ErrorMessage = null;
            job.FailureCode = null; job.FailureDiagnostic = null; job.PauseReason = null;
            await SaveAndPublishAsync(job);
        }
        catch (GogSetupPendingException error)
        {
            job.State = "SetupPending"; job.SpeedBytesPerSecond = 0;
            job.FailureCode = "SetupPending"; job.ErrorMessage = DownloadFailureClassifier.UserMessage("SetupPending");
            job.FailureDiagnostic = DownloadFailureClassifier.SanitizeDiagnostic(error.Message);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
        catch (DownloadJobValidationException error)
        {
            job.State = error.State; job.SpeedBytesPerSecond = 0; ApplyFailure(job, error.Message, error, error.State);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
        catch (DownloadQueueStorageException) { throw; }
        catch (OperationCanceledException)
        {
            if (_shutdown.IsCancellationRequested)
            {
                job.State = "Paused"; job.PauseReason = "Interrupted"; job.SpeedBytesPerSecond = 0;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                try { await PersistAsync(job, CancellationToken.None); }
                catch { /* Best effort when shutting down or entering maintenance */ }
                Publish(job);
                return;
            }
            if (HasStorageIssue)
            {
                _stopReasons.TryRemove(job.Id, out _);
                job.State = "Paused"; job.PauseReason = "StorageUnavailable"; job.SpeedBytesPerSecond = 0;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow; _pendingStorageWrites[job.Id] = job; Publish(job);
                return;
            }
            var reason = _stopReasons.TryRemove(job.Id, out var requested) ? requested : "Paused";
            await _jobsGate.WaitAsync(CancellationToken.None);
            try
            {
                var resumedDuringStop = reason == "Paused" && job.PauseReason == "Queue" && !_queuePaused;
                job.State = resumedDuringStop ? "Queued" : reason;
                job.SpeedBytesPerSecond = 0; job.ErrorMessage = null; job.FailureCode = null; job.FailureDiagnostic = null;
                job.PauseReason = resumedDuringStop ? null : reason == "Paused" ? job.PauseReason ?? "User" : null;
                job.UpdatedAtUtc = DateTimeOffset.UtcNow;
                await PersistAsync(job, CancellationToken.None); Publish(job);
            }
            finally { _jobsGate.Release(); }
            if (job.State == "Queued") SignalWorker();
        }
        catch (Exception error)
        {
            job.State = "Failed"; job.SpeedBytesPerSecond = 0;
            ApplyFailure(job, error.Message, error);
            job.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await SaveAndPublishAsync(job);
        }
    }

    private async Task<bool> CompleteGogSetupAsync(DownloadJob job, string profileDirectory, CancellationToken ct)
    {
        var gogConfig = Path.Combine(profileDirectory, "heroic_gogdl");
        var manifestPath = Path.Combine(gogConfig, "manifests", job.ExternalId);
        if (!File.Exists(manifestPath))
            throw new GogSetupPendingException("No se encontró el manifiesto de instalación de GOG.");

        var dependencyIds = ReadGogDependencyIds(manifestPath);
        if (dependencyIds.Count == 0) return true;

        var redistRoot = Path.GetFullPath(Path.Combine(job.InstallPath, "__support", "redist"));
        Directory.CreateDirectory(redistRoot);
        var code = await _runner.RunAsync("Gogdl", ["redist", "--ids", string.Join(',', dependencyIds), "--path", redistRoot],
            profileDirectory, ct: ct, useDownloadProxy: true);
        if (code != 0) throw new GogSetupPendingException($"gogdl terminó con el código {code} al descargar los prerrequisitos.");

        var redistManifest = Path.Combine(redistRoot, ".gogdl-redist-manifest");
        if (!File.Exists(redistManifest)) throw new GogSetupPendingException("gogdl no creó el manifiesto de prerrequisitos.");
        await InstallGogRedistributablesAsync(redistRoot, redistManifest, dependencyIds, ct);
        return true;
    }

    private static IReadOnlyList<string> ReadGogDependencyIds(string manifestPath)
    {
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Read(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        if (property.Name.Equals("redist", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.String)
                            Add(property.Value.GetString());
                        else if (property.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase)
                            && property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var dependency in property.Value.EnumerateArray())
                                if (dependency.ValueKind == JsonValueKind.String) Add(dependency.GetString()); else Read(dependency);
                        }
                        else Read(property.Value);
                    }
                }
                else if (element.ValueKind == JsonValueKind.Array)
                    foreach (var child in element.EnumerateArray()) Read(child);
            }
            void Add(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value) && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
                    ids.Add(value);
            }
            Read(manifest.RootElement);
            return ids.ToArray();
        }
        catch (JsonException error) { throw new GogSetupPendingException("El manifiesto de GOG no es válido.", error); }
        catch (IOException error) { throw new GogSetupPendingException("No se pudo leer el manifiesto de GOG.", error); }
    }

    private static async Task InstallGogRedistributablesAsync(string redistRoot, string manifestPath,
        IReadOnlyCollection<string> dependencyIds, CancellationToken ct)
    {
        using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(manifestPath, ct));
        if (!manifest.RootElement.TryGetProperty("depots", out var depots) || depots.ValueKind != JsonValueKind.Array)
            throw new GogSetupPendingException("El manifiesto de prerrequisitos de GOG no contiene la lista de instaladores.");
        var requestedDependencies = dependencyIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(redistRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = root + Path.DirectorySeparatorChar;
        foreach (var depot in depots.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!depot.TryGetProperty("dependencyId", out var dependencyId) || dependencyId.ValueKind != JsonValueKind.String
                || !requestedDependencies.Contains(dependencyId.GetString() ?? "")) continue;
            if (!depot.TryGetProperty("executable", out var executable) || executable.ValueKind != JsonValueKind.Object
                || !executable.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String) continue;
            var relativePath = pathValue.GetString();
            if (string.IsNullOrWhiteSpace(relativePath)) continue;
            var executablePath = Path.GetFullPath(Path.Combine(root, relativePath));
            if (!executablePath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new GogSetupPendingException("Un instalador de GOG apunta fuera de la carpeta de prerrequisitos.");
            if (!File.Exists(executablePath)) throw new GogSetupPendingException("No se encuentra un instalador de prerrequisitos de GOG.");
            if ((File.GetAttributes(executablePath) & FileAttributes.ReparsePoint) != 0)
                throw new GogSetupPendingException("No se ejecutará un instalador de prerrequisitos que sea un vínculo externo.");
            var extension = Path.GetExtension(executablePath);
            var arguments = executable.TryGetProperty("arguments", out var argumentValue) && argumentValue.ValueKind == JsonValueKind.String
                ? argumentValue.GetString() ?? "" : "";
            var start = new ProcessStartInfo
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = root
            };
            if (string.Equals(extension, ".msi", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
                start.Arguments = "/i " + QuoteWindowsArgument(executablePath) + (arguments.Length == 0 ? "" : " " + arguments);
            }
            else if (string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase))
            {
                start.FileName = executablePath;
                start.Arguments = arguments;
            }
            else continue;
            try
            {
                using var process = Process.Start(start) ?? throw new GogSetupPendingException("Windows no pudo iniciar un instalador de GOG.");
                await process.WaitForExitAsync(CancellationToken.None);
                if (process.ExitCode is not (0 or 3010 or 1641))
                    throw new GogSetupPendingException($"Un instalador de GOG terminó con el código {process.ExitCode}.");
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                throw new GogSetupPendingException("Windows canceló o bloqueó el instalador de prerrequisitos de GOG.", error);
            }
        }
    }

    // Filesystem paths cannot contain quotes; preserve their directory separators.
    private static string QuoteWindowsArgument(string value) => "\"" + value + "\"";

    private sealed class GogSetupPendingException(string message, Exception? inner = null) : Exception(message, inner);

    private static string? SummarizeEngineDiagnostic(string standardError, string standardOutput)
    {
        var text = string.Join(Environment.NewLine, new[] { standardError, standardOutput }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DownloadFailureClassifier.SanitizeDiagnostic(text);
    }

    private async Task SeedLegendarySessionAsync(string profileDirectory, CancellationToken ct, string? expectedAccountId = null)
    {
        var session = await _epicSessions.GetValidAsync(ct: ct);
        if (!string.IsNullOrWhiteSpace(expectedAccountId)
            && !string.Equals(session.AccountId, expectedAccountId, StringComparison.Ordinal))
            throw new DownloadJobValidationException("NeedsAccount", "The job belongs to a different store account. Reconnect the original account to resume it.");
        var directory = DownloadEngineProfilePaths.LegendaryDirectory(profileDirectory); Directory.CreateDirectory(directory);
        var path = DownloadEngineProfilePaths.LegendarySession(profileDirectory);
        var hasMatchingSession = false;
        if (File.Exists(path))
        {
            try
            {
                using var current = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
                hasMatchingSession = current.RootElement.TryGetProperty("account_id", out var account)
                    && string.Equals(account.GetString(), session.AccountId, StringComparison.Ordinal)
                    && current.RootElement.TryGetProperty("refresh_token", out var token)
                    && string.Equals(token.GetString(), session.RefreshToken, StringComparison.Ordinal);
            }
            catch (JsonException) { }
        }
        if (!hasMatchingSession)
        {
            var seed = JsonSerializer.SerializeToUtf8Bytes(new { account_id = session.AccountId, refresh_token = session.RefreshToken, expires_at = (string?)null });
            await File.WriteAllBytesAsync(path, seed, ct); CryptographicOperations.ZeroMemory(seed);
        }
    }

    private async Task SyncLegendarySessionAsync(string profileDirectory, CancellationToken ct)
    {
        var path = DownloadEngineProfilePaths.LegendarySession(profileDirectory);
        if (!File.Exists(path)) return;
        try
        {
            using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
            var root = json.RootElement;
            string Read(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            var id = Read("account_id"); var access = Read("access_token"); var refresh = Read("refresh_token");
            if (id.Length == 0 || access.Length == 0 || refresh.Length == 0) return;
            if (!DateTimeOffset.TryParse(Read("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)) return;
            var current = await _epicSessions.GetCurrentWithoutRenewalAsync(ct);
            if (current is not null && current.AccountId != id) throw new CryptographicException("La sesión del motor corresponde a otra cuenta.");
            DateTimeOffset? refreshExpires = DateTimeOffset.TryParse(Read("refresh_expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var refreshExpiry) ? refreshExpiry : current?.RefreshExpiresAtUtc;
            await _epicSessions.SaveAsync(new EpicSession
            {
                AccountId = id, DisplayName = string.IsNullOrWhiteSpace(Read("displayName")) ? (current?.DisplayName ?? "") : Read("displayName"),
                AccessToken = access, RefreshToken = refresh, ExpiresAtUtc = expires, RefreshExpiresAtUtc = refreshExpires
            }, CancellationToken.None);
        }
        catch (JsonException) { }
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
    private static string BackendFor(string store) => store switch { "Epic" => "Legendary", "GOG" => "Gogdl", "Amazon" => "Nile", _ => throw new InvalidOperationException("Tienda no compatible con descargas.") };

    private static bool NileInstallationMatches(string directory, string productId, string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "nile", "installed.json")));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            var matching = document.RootElement.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == productId).ToArray();
            return matching.Length == 1 && matching[0].TryGetProperty("path", out var installedPath)
                && installedPath.ValueKind == JsonValueKind.String && SamePath(installedPath.GetString() ?? "", path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return false; }
    }
    internal static DownloadSizeEstimate ParseLegendaryEstimate(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("manifest", out var manifest)
                || manifest.ValueKind != JsonValueKind.Object
                || !TryReadNonNegativeInt64(manifest, "download_size", out var transfer)
                || !TryReadNonNegativeInt64(manifest, "disk_size", out var installed))
                return DownloadSizeEstimate.Unknown();
            return new(transfer, installed, null, null, null, false, null,
                "Manifest sizes include the full base game. Updates and temporary space are checked by Legendary before installation.");
        }
        catch (JsonException) { return DownloadSizeEstimate.Unknown(); }
    }

    internal static DownloadSizeEstimate ParseNileEstimate(string output)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !TryReadNonNegativeInt64(json.RootElement, "download_size", out var transfer))
                return DownloadSizeEstimate.Unknown("Nile did not return a valid download size.");
            return new(transfer, null, null, null, null, false, null,
                "Nile's manifest reports download bytes. Installed size and update space are not provided.");
        }
        catch (JsonException) { return DownloadSizeEstimate.Unknown("Nile did not return a valid download size."); }
    }
    private static DownloadSizeEstimate ParseGogEstimate(string output, string externalId, string language)
    {
        try
        {
            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            if (!root.TryGetProperty("size", out var size))
                return DownloadSizeEstimate.Unknown("gogdl did not return the expected size schema.");

            var supportedLanguages = root.TryGetProperty("languages", out var languages)
                && languages.ValueKind == JsonValueKind.Array
                ? languages.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (supportedLanguages.Count == 0 || !supportedLanguages.Contains(language))
                return new(null, null, null, null, null, false, false,
                    "This game does not offer the selected content language according to the GOG manifest.");

            var productSizes = size;
            if (size.ValueKind == JsonValueKind.Object
                && size.TryGetProperty(externalId, out var selectedProductSizes))
                productSizes = selectedProductSizes;
            if (productSizes.ValueKind != JsonValueKind.Object)
                return DownloadSizeEstimate.Unknown("gogdl returned an unrecognized size format.");

            if (TryReadSizePair(productSizes, out var directDownload, out var directInstalled))
                return new(directDownload, directInstalled, null, null, null, false, true,
                    "gogdl reports manifest sizes; exact temporary space depends on files already present.");

            long downloadBytes = 0;
            long installedBytes = 0;
            var found = false;
            foreach (var component in new[] { "*", language }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!productSizes.TryGetProperty(component, out var componentSize)
                    || !TryReadSizePair(componentSize, out var componentDownload, out var componentInstalled))
                    continue;
                downloadBytes = checked(downloadBytes + componentDownload);
                installedBytes = checked(installedBytes + componentInstalled);
                found = true;
            }

            return found
                ? new(downloadBytes, installedBytes, null, null, null, false, true,
                    "This includes neutral content and the selected language; exact temporary space depends on files already present.")
                : DownloadSizeEstimate.Unknown("gogdl did not find sizes for the selected language.");
        }
        catch (JsonException)
        {
            return DownloadSizeEstimate.Unknown("gogdl returned an unreadable estimate response.");
        }
        catch (OverflowException)
        {
            return DownloadSizeEstimate.Unknown("The size reported by gogdl exceeds the supported limit.");
        }
    }

    private static bool TryReadSizePair(JsonElement element, out long downloadBytes, out long installedBytes)
    {
        downloadBytes = 0;
        installedBytes = 0;
        return element.ValueKind == JsonValueKind.Object
            && TryReadNonNegativeInt64(element, "download_size", out downloadBytes)
            && TryReadNonNegativeInt64(element, "disk_size", out installedBytes);
    }

    private static bool TryReadNonNegativeInt64(JsonElement element, string propertyName, out long value)
    {
        value = 0;
        return element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out value)
            && value >= 0;
    }
    private static void EnsureTargetVolumeAvailable(DownloadJob job)
    {
        if (!DestinationVolumeService.TryGetAvailableBytes(job.InstallPath, out var available, out var volume))
            throw new InvalidOperationException(DownloadFailureClassifier.UserMessage("DestinationUnavailable"));
        var freshInstall = job.Operation == "Install" && (!Directory.Exists(job.InstallPath) || !Directory.EnumerateFileSystemEntries(job.InstallPath).Any());
        var effectiveOperation = freshInstall ? job.Operation : job.Operation == "Install" ? "Resume" : job.Operation;
        var estimate = new DownloadSizeEstimate(job.EstimatedDownloadBytes, job.EstimatedInstalledBytes, null,
            job.RequiredFreeBytes, volume, false);
        var assessment = DownloadStoragePolicy.Evaluate(effectiveOperation, estimate, available, volume);
        if (assessment.State == DownloadStorageState.Insufficient)
            throw new InvalidOperationException(LocalizationService.Format("Not enough space: missing {0} on {1}.",
                FormatBytes(assessment.MissingBytes ?? 0), assessment.VolumeLabel ?? "destination"));
        if (!DestinationVolumeService.TryValidateWritableDirectory(job.InstallRoot, out var writeError))
            throw new UnauthorizedAccessException(writeError ?? DownloadFailureClassifier.UserMessage("AccessDenied"));
    }

    private static void ApplyFailure(DownloadJob job, string? message, Exception? exception = null, string? state = null)
    {
        if (exception is DownloadEngineExecutionException engineFailure)
        {
            job.FailureCode = engineFailure.Code;
            job.FailureDiagnostic = DownloadFailureClassifier.SanitizeDiagnostic(engineFailure.Diagnostic);
            job.ErrorMessage = engineFailure.UserMessage;
            job.NotifyAll();
            return;
        }
        var failure = DownloadFailureClassifier.Classify(message, exception, state);
        job.FailureCode = failure.Code;
        job.FailureDiagnostic = failure.Diagnostic;
        job.ErrorMessage = failure.UserMessage;
        job.NotifyAll();
    }

    private sealed class DownloadEngineExecutionException(string code, string userMessage, string diagnostic)
        : Exception(userMessage)
    {
        public string Code { get; } = code;
        public string UserMessage { get; } = userMessage;
        public string Diagnostic { get; } = diagnostic;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)Math.Max(0, bytes); var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
    private static bool SamePath(string left, string right)
    {
        try { return string.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
    internal static void DeleteGameFolderSafely(string installRoot, string installPath)
    {
        var root = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(installPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = root + Path.DirectorySeparatorChar;
        if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase) || !target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La ruta seleccionada no está dentro de la carpeta de esta instalación.");
        for (var current = target; current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current) ?? root)
        {
            if (!Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("No se eliminará una carpeta que contiene un vínculo externo.");
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) break;
        }
        if (Directory.Exists(target))
        {
            var pending = new Stack<string>(); pending.Push(target);
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("No se eliminará una instalación que contiene un vínculo externo.");
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            Directory.Delete(target, recursive: true);
        }
        else if (File.Exists(target)) throw new InvalidOperationException("La ruta de instalación es un archivo, no una carpeta.");
    }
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
