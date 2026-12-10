using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.SaveGames;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxDownloadStorageEvaluation(
    string VolumeRoot,
    long? AvailableFreeBytes,
    long ReservedByQueueBytes,
    long? EffectiveFreeBytes,
    long RequiredBytes,
    bool HasSufficientSpace,
    string? WarningMessage = null);

[SupportedOSPlatform("linux")]
public sealed partial class LinuxDownloadQueue : IAsyncDisposable
{
    private readonly LibraryStore _store;
    private readonly EpicApiClient _api;
    private readonly EpicSessionManager _epic;
    private readonly LinuxLegendarySession _legendary;
    private readonly LinuxEngineProfiles _profiles;
    private readonly DownloadEngineProcessRunner _runner;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, DownloadJob> _cachedJobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAtUtc, DownloadContentInspection Inspection)> _contentInspectionCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _cachedLegendaryListJson;
    private DateTimeOffset _cachedLegendaryListAtUtc;
    private ActiveDownload? _active;
    private Task? _worker;
    private Task? _launch;
    private volatile bool _queuePaused;
    private int _disposed;

    private sealed class ActiveDownload(DownloadJob job, CancellationTokenSource cancellation)
    {
        public DownloadJob Job { get; } = job;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public string StopState { get; set; } = "Paused";
        public string StopPauseReason { get; set; } = "User";
    }

    public LinuxDownloadQueue(LibraryStore store, ISecretProtector protector, string runtimeDirectory)
        : this(store, new ProtectedEpicSessionStore(store, protector), protector, runtimeDirectory, new DownloadEngineProcessRunner()) { }

    internal LinuxDownloadQueue(LibraryStore store, IEpicSessionStore epicStore, ISecretProtector protector,
        string runtimeDirectory, DownloadEngineProcessRunner runner)
    {
        _store = store;
        _runner = runner;
        _api = new EpicApiClient();
        _epic = new EpicSessionManager(_api, epicStore);
        _legendary = new LinuxLegendarySession(_epic);
        _profiles = new LinuxEngineProfiles(store, protector, runtimeDirectory);
    }

    public const string SpeedLimitPreferenceKey = "downloads.speedLimitBytesPerSecond";
    public const string MaxDownloadSpeedPreferenceKey = "downloads.maxSpeedBytesPerSecond";
    public const string QueuePausedPreferenceKey = "downloads.queuePaused";

    public EpicLibraryConnection EpicConnection => new(_api, _epic, _store);
    public EpicSessionManager EpicSessions => _epic;
    public long MaxDownloadBytesPerSecond => _runner.MaxDownloadBytesPerSecond;
    public bool IsQueuePaused => _queuePaused;
    public event Action? Changed;
    public event Action? InstallationChanged;

    public async Task SetMaxDownloadBytesPerSecondAsync(long bytesPerSecond, CancellationToken ct = default)
    {
        if (bytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        _runner.SetMaxDownloadBytesPerSecond(bytesPerSecond);
        var formatted = bytesPerSecond.ToString(CultureInfo.InvariantCulture);
        await _store.SetPreferenceAsync(SpeedLimitPreferenceKey, formatted, ct).ConfigureAwait(false);
        await _store.SetPreferenceAsync(MaxDownloadSpeedPreferenceKey, formatted, ct).ConfigureAwait(false);
        Notify();
    }

    public async Task SetQueuePausedAsync(bool paused, CancellationToken ct = default)
    {
        var shouldSignal = false;
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_queuePaused == paused) return;
            await _store.SetPreferenceAsync(QueuePausedPreferenceKey, paused ? "true" : "false", ct).ConfigureAwait(false);
            _queuePaused = paused;
            if (paused)
            {
                if (_active is { } running && running.Job.State == "Downloading")
                {
                    running.StopState = "Paused";
                    running.StopPauseReason = "Queue";
                    running.Job.PauseReason = "Queue";
                    running.Cancellation.Cancel();
                }
            }
            else
            {
                var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
                foreach (var job in jobs.Where(item => item.State == "Paused" && item.PauseReason == "Queue"))
                {
                    job.State = "Queued";
                    job.PauseReason = null;
                    job.ErrorMessage = job.FailureCode = job.FailureDiagnostic = null;
                    await SaveAsync(job, ct).ConfigureAwait(false);
                }
                shouldSignal = true;
            }
        }
        finally { _changes.Release(); }
        Notify();
        if (shouldSignal) Signal();
    }

    public async Task SetPriorityAsync(string jobId, DownloadPriority priority, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
            var job = jobs.FirstOrDefault(candidate => candidate.Id == jobId);
            if (job is null || job.State is not ("Queued" or "Paused")) return;
            job.Priority = priority;
            job.QueueOrder = NextQueueOrder(jobs);
            await NormalizeQueueOrderAsync(jobs, ct).ConfigureAwait(false);
        }
        finally { _changes.Release(); }
        Signal();
    }

    public async Task MoveQueuedAsync(string jobId, int delta, CancellationToken ct = default)
    {
        if (delta == 0) return;
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
            var job = jobs.FirstOrDefault(candidate => candidate.Id == jobId);
            if (job is null || job.State is not ("Queued" or "Paused")) return;
            var siblings = jobs.Where(item => item.State is "Queued" or "Paused" && item.Priority == job.Priority)
                .OrderBy(item => item.QueueOrder)
                .ThenBy(item => item.CreatedAtUtc)
                .ThenBy(item => item.Id, StringComparer.Ordinal)
                .ToList();
            var index = siblings.FindIndex(item => item.Id == jobId);
            if (index < 0) return;
            var target = Math.Clamp(index + delta, 0, siblings.Count - 1);
            if (target == index) return;
            siblings.RemoveAt(index);
            siblings.Insert(target, job);
            for (var i = 0; i < siblings.Count; i++)
                siblings[i].QueueOrder = checked((long)i * 1024);
            await NormalizeQueueOrderAsync(jobs, ct).ConfigureAwait(false);
        }
        finally { _changes.Release(); }
        Signal();
    }

    public async Task DownloadNextAsync(string jobId, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
            var job = jobs.FirstOrDefault(candidate => candidate.Id == jobId);
            if (job is null || job.State is not ("Queued" or "Paused")) return;
            job.ScheduledForUtc = null;
            job.Priority = DownloadPriority.High;
            job.QueueOrder = long.MinValue;
            if (job.State == "Paused")
            {
                job.State = "Queued";
                job.PauseReason = null;
                job.ErrorMessage = job.FailureCode = job.FailureDiagnostic = null;
            }
            await NormalizeQueueOrderAsync(jobs, ct).ConfigureAwait(false);
        }
        finally { _changes.Release(); }
        Signal();
    }

    public async Task RetryAsync(string jobId, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
            var job = jobs.FirstOrDefault(candidate => candidate.Id == jobId);
            if (job is null) return;
            if (job.State is not ("Failed" or "Canceled" or "NeedsAccount" or "NeedsReview" or "SetupPending" or "Paused"))
                return;
            if (!DownloadJobStateCodec.IsTransitionAllowed(job.State, "Queued")) return;
            job.State = "Queued";
            job.PauseReason = null;
            job.ErrorMessage = job.FailureCode = job.FailureDiagnostic = null;
            job.SpeedBytesPerSecond = 0;
            job.ProgressPhase = "Preparing";
            job.PhaseProgressPercent = 0;
            await SaveAsync(job, ct).ConfigureAwait(false);
        }
        finally { _changes.Release(); }
        Signal();
    }

    public async Task RemoveFromHistoryAsync(string jobId, bool deleteFiles = false, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active is { } running && running.Job.Id == jobId)
                throw new InvalidOperationException("Pause or cancel the active download before removing it.");
            var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
            var job = jobs.FirstOrDefault(candidate => candidate.Id == jobId);
            if (job is null) return;
            if (job.State is "Queued" or "Downloading")
                throw new InvalidOperationException("Pause or cancel the download before removing it.");
            if (deleteFiles && job.Operation == "Install" && job.State is ("Paused" or "Failed" or "Canceled")
                && Directory.Exists(job.InstallPath))
            {
                SavePathSafety.EnsureNoReparsePoints(job.InstallRoot);
                SavePathSafety.EnsureNoReparsePoints(job.InstallPath);
                if (SavePathSafety.IsWithin(job.InstallPath, job.InstallRoot)
                    && !string.Equals(Path.GetFullPath(job.InstallPath), Path.GetFullPath(job.InstallRoot), StringComparison.Ordinal))
                {
                    Directory.Delete(job.InstallPath, recursive: true);
                }
            }
            await _store.RemoveDownloadJobAsync(jobId, ct).ConfigureAwait(false);
            _cachedJobs.TryRemove(jobId, out _);
            Notify();
        }
        finally { _changes.Release(); }
    }

    public LinuxDownloadStorageEvaluation EvaluateStorageForDestination(string destinationFolder, long requiredBytes, string? excludeJobId = null)
    {
        if (string.IsNullOrWhiteSpace(destinationFolder))
            return new LinuxDownloadStorageEvaluation("", null, 0, null, Math.Max(0, requiredBytes), true);

        var required = Math.Max(0, requiredBytes);
        var volume = TryResolveVolume(destinationFolder);
        if (volume is null)
            return new LinuxDownloadStorageEvaluation("", null, 0, null, required, true,
                "Could not determine available disk space for the selected destination.");

        var reserved = GetReservedBytesForVolume(volume.Value.Root, excludeJobId);
        var effectiveFree = Math.Max(0, volume.Value.AvailableBytes - reserved);
        var sufficient = required == 0 || effectiveFree >= required;
        var warning = sufficient
            ? null
            : $"Not enough free space on {volume.Value.Root}: {FormatBytes(effectiveFree)} available after queued downloads, {FormatBytes(required)} required.";
        return new LinuxDownloadStorageEvaluation(
            volume.Value.Root,
            volume.Value.AvailableBytes,
            reserved,
            effectiveFree,
            required,
            sufficient,
            warning);
    }

    public long GetReservedBytesForVolume(string path, string? excludeJobId = null)
    {
        var target = TryResolveVolume(path);
        if (target is null) return 0;
        long total = 0;
        foreach (var job in _cachedJobs.Values)
        {
            if (excludeJobId is not null && string.Equals(job.Id, excludeJobId, StringComparison.Ordinal))
                continue;
            if (job.State is not ("Queued" or "Downloading" or "Paused"))
                continue;
            var jobVolume = TryResolveVolume(job.InstallPath) ?? TryResolveVolume(job.InstallRoot);
            if (jobVolume is null || !string.Equals(jobVolume.Value.Root, target.Value.Root, StringComparison.Ordinal))
                continue;
            var required = job.RequiredFreeBytes
                ?? (string.Equals(job.Operation, "Install", StringComparison.Ordinal) ? job.EstimatedInstalledBytes : null);
            if (required is not > 0) continue;
            var remaining = Math.Max(0, required.Value - Math.Max(0, job.BytesDownloaded));
            total = total > long.MaxValue - remaining ? long.MaxValue : total + remaining;
        }
        return total;
    }

    public Task<DownloadContentInspection> InspectContentAsync(GameCopy copy, CancellationToken ct = default) =>
        InspectContentAsync(copy, null, DownloadTargetPlatform.LinuxProton, ct);

    public async Task<DownloadContentInspection> InspectContentAsync(
        GameCopy copy,
        string? language,
        DownloadTargetPlatform platform = DownloadTargetPlatform.LinuxProton,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        var normalizedLang = copy.Store == "GOG"
            ? DownloadContentLanguage.RequireSupported(string.IsNullOrWhiteSpace(language) ? DownloadContentLanguage.DefaultCode : language)
            : "engine-default";
        var nativeLinux = copy.Store == "GOG" && platform == DownloadTargetPlatform.LinuxNative;
        var cacheKey = $"{copy.Store}|{copy.ExternalId}|{normalizedLang}|{(nativeLinux ? "linux" : "windows")}";
        var installedDlcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_contentInspectionCache.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.CachedAtUtc < TimeSpan.FromMinutes(5))
        {
            return cached.Inspection;
        }

        DownloadContentInspection inspection;
        var cacheable = false;
        if (copy.Store == "Epic")
        {
            if (!IsEpicAppName(copy.ExternalId))
                return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("Invalid Epic app identifier."));
            var account = await _store.GetActiveProviderAccountExternalIdAsync("Epic", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(account))
                return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("Connect your Epic account to inspect DLCs and download size."));

            var epicOk = false;
            inspection = await _profiles.UseAsync("Legendary", account, directory =>
                _legendary.UseAsync(directory, account, async () =>
                {
                    var infoOut = new StringBuilder();
                    var infoCode = await _runner.RunAsync("Legendary", ["info", copy.ExternalId, "--platform", "Windows", "--json"],
                        directory, ct: ct, standardOutput: infoOut).ConfigureAwait(false);
                    string? listJson = null;
                    if (_cachedLegendaryListJson is not null && DateTimeOffset.UtcNow - _cachedLegendaryListAtUtc < TimeSpan.FromMinutes(5))
                    {
                        listJson = _cachedLegendaryListJson;
                    }
                    else
                    {
                        var listOut = new StringBuilder();
                        var listCode = await _runner.RunAsync("Legendary", ["list", "--platform", "Windows", "--json"],
                            directory, ct: ct, standardOutput: listOut).ConfigureAwait(false);
                        if (listCode == 0 && listOut.Length > 0)
                        {
                            listJson = listOut.ToString();
                            _cachedLegendaryListJson = listJson;
                            _cachedLegendaryListAtUtc = DateTimeOffset.UtcNow;
                        }
                    }
                    epicOk = infoCode == 0 && listJson is not null;
                    return DownloadContentInspector.ParseLegendaryContentInspection(
                        infoCode == 0 ? infoOut.ToString() : null, listJson, copy.ExternalId, installedDlcs);
                }, ct), ct).ConfigureAwait(false);
            cacheable = epicOk;
        }
        else if (copy.Store == "GOG")
        {
            if (!IsGogProductId(copy.ExternalId))
                return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("Invalid GOG product identifier."));
            var account = await _store.GetActiveProviderAccountExternalIdAsync("GOG", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(account))
                return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("Connect your GOG account to inspect DLCs and download size."));

            var gogOk = false;
            inspection = await _profiles.UseAsync("Gogdl", account, async directory =>
            {
                var output = new StringBuilder();
                var code = await _runner.RunAsync("Gogdl",
                    ["info", copy.ExternalId, "--platform", nativeLinux ? "linux" : "windows", "--lang", normalizedLang, "--with-dlcs"],
                    directory, ct: ct, standardOutput: output).ConfigureAwait(false);
                if (code != 0 || output.Length == 0)
                    return DownloadContentInspection.FromBaseOnly(DownloadSizeEstimate.Unknown("gogdl could not estimate this game's content."));
                var parsed = DownloadContentInspector.ParseGogContentInspection(output.ToString(), copy.ExternalId, normalizedLang, installedDlcs);
                gogOk = parsed.BaseEstimate.DownloadBytes is not null || parsed.BaseEstimate.InstalledBytes is not null || parsed.Dlcs.Count > 0;
                return parsed;
            }, ct).ConfigureAwait(false);
            cacheable = gogOk;
        }
        else
        {
            inspection = DownloadContentInspection.FromBaseOnly(
                DownloadSizeEstimate.Unknown("Download size estimation is checked by the engine before starting."));
        }

        if (cacheable)
            _contentInspectionCache[cacheKey] = (DateTimeOffset.UtcNow, inspection);
        return inspection;
    }

    public async Task<bool> UninstallManagedGameAsync(GameCopy copy, XdgPlatformPaths? paths = null, bool moveToTrash = false, CancellationToken ct = default)
    {
        var installations = await _store.GetLinuxInstallationsAsync(ct).ConfigureAwait(false);
        if (!installations.TryGetValue(copy.Id, out var installed)) return false;
        var target = Path.GetFullPath(installed.InstallPath);
        if (Directory.Exists(target))
        {
            SavePathSafety.EnsureNoReparsePoints(target);
            if (moveToTrash && paths is not null)
                _ = LinuxShellIntegration.MoveToTrash(target, paths);
            else
                Directory.Delete(target, recursive: true);
        }
        await _store.DeleteLinuxInstallationAsync(copy.Id, ct).ConfigureAwait(false);
        InstallationChanged?.Invoke();
        return true;
    }

    public async Task<IReadOnlyList<DownloadJob>> GetJobsAsync(CancellationToken ct = default)
    {
        var jobs = await _store.GetDownloadJobsForPlatformAsync(linux: true, ct).ConfigureAwait(false);
        SyncCache(jobs);
        return jobs;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_worker is not null) return;
            var savedLimit = await _store.GetPreferenceAsync(SpeedLimitPreferenceKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(savedLimit))
                savedLimit = await _store.GetPreferenceAsync(MaxDownloadSpeedPreferenceKey, ct).ConfigureAwait(false);
            if (long.TryParse(savedLimit, NumberStyles.None, CultureInfo.InvariantCulture, out var bps) && bps >= 0)
                _runner.SetMaxDownloadBytesPerSecond(bps);

            _queuePaused = string.Equals(
                await _store.GetPreferenceAsync(QueuePausedPreferenceKey, ct).ConfigureAwait(false),
                "true",
                StringComparison.OrdinalIgnoreCase);

            foreach (var job in await LoadAndCacheJobsAsync(ct).ConfigureAwait(false))
            {
                if (job.State == "Downloading")
                {
                    job.State = "Paused";
                    job.PauseReason = "Interrupted";
                    await SaveAsync(job, ct).ConfigureAwait(false);
                }
                else if (!_queuePaused && job.State == "Paused" && job.PauseReason == "Queue")
                {
                    job.State = "Queued";
                    job.PauseReason = null;
                    await SaveAsync(job, ct).ConfigureAwait(false);
                }
            }
            _worker = Task.Run(WorkAsync);
        }
        finally { _changes.Release(); }
    }

    public async Task EnqueueAsync(GameCopy copy, string title, string root, DownloadTargetPlatform platform,
        DateTimeOffset? scheduledForUtc = null, CancellationToken ct = default,
        string operation = "Install", string? language = null,
        DownloadDlcSelectionMode dlcSelectionMode = DownloadDlcSelectionMode.SkipAll,
        IReadOnlyList<string>? selectedDlcIds = null,
        DownloadPriority priority = DownloadPriority.Normal)
    {
        if (!CanDownload(copy) || platform != DownloadTargetPlatform.LinuxProton
            && (platform != DownloadTargetPlatform.LinuxNative || copy.Store != "GOG"))
            throw new InvalidOperationException("This library copy cannot be downloaded on Linux.");
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Choose an absolute installation directory.", nameof(root));
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (root == Path.GetPathRoot(root)) throw new ArgumentException("Choose a folder below the filesystem root.", nameof(root));

        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
            if (jobs.Any(job => job.GameCopyId == copy.Id && job.State is not ("Canceled" or "Failed" or "Completed")))
                throw new InvalidOperationException("This game already has a download. Open Downloads to manage it.");

            SavePathSafety.EnsureNoReparsePoints(root);
            string destination;
            if (operation == "Install")
            {
                Directory.CreateDirectory(root);
                var name = new string(title.Where(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '-').Take(48).ToArray()).Trim();
                var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(copy.StableId!)))[..12].ToLowerInvariant();
                destination = Path.Combine(root, (name.Length > 0 ? name : "Game") + "-" + identity);
                SavePathSafety.EnsureNoReparsePoints(destination);
                if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
                    throw new IOException("The destination already contains files. Resume the original download or choose another folder.");
            }
            else if (operation is "Update" or "Repair")
            {
                var installed = await _store.GetLinuxInstallationsAsync(ct).ConfigureAwait(false);
                if (!installed.TryGetValue(copy.Id, out var saved) || saved.InstallRoot != root || saved.TargetPlatform != platform)
                    throw new InvalidOperationException("The selected installation changed. Refresh the library.");
                destination = saved.InstallPath;
                SavePathSafety.EnsureNoReparsePoints(destination);
                if (!Directory.Exists(destination)) throw new DirectoryNotFoundException("The game directory is unavailable.");
                language ??= jobs.LastOrDefault(job => job.GameCopyId == copy.Id && job.State == "Completed" && job.InstallPath == destination)?.Language;
            }
            else throw new ArgumentOutOfRangeException(nameof(operation));

            var nextOrder = NextQueueOrder(jobs);
            var job = new DownloadJob(Guid.NewGuid().ToString("N"), copy.GameId, copy.Id, copy.Store, copy.ExternalId,
                title, root, destination, copy.Store == "GOG" ? DownloadContentLanguage.RequireSupported(language ?? DownloadContentLanguage.DefaultCode) : "engine-default",
                operation, providerNamespace: copy.ProviderNamespace, catalogItemId: copy.CatalogItemId,
                artifactId: copy.ArtifactId, priority: (int)priority, queueOrder: nextOrder, scheduledForUtc: scheduledForUtc,
                dlcSelectionMode: dlcSelectionMode, selectedDlcIds: selectedDlcIds)
            {
                TargetPlatform = platform
            };
            await _store.CreateDownloadJobAsync(job, ct).ConfigureAwait(false);
            _cachedJobs[job.Id] = job;
            Notify();
        }
        finally { _changes.Release(); }
        Signal();
    }

    public static bool CanDownload(GameCopy copy) => !copy.IsRetired && copy.OwnershipStatus == "CurrentAccount"
        && !string.IsNullOrWhiteSpace(copy.StableId) && string.IsNullOrWhiteSpace(copy.ManagedBy)
        && copy.Store is "Epic" or "GOG" or "Amazon";

    public Task PauseAsync(string id, CancellationToken ct = default) => ChangeStateAsync(id, "Paused", ct);
    public Task CancelAsync(string id, CancellationToken ct = default) => ChangeStateAsync(id, "Canceled", ct);
    public Task ResumeAsync(string id, CancellationToken ct = default) => ChangeStateAsync(id, "Queued", ct);

    public async Task ScheduleAsync(string id, DateTimeOffset? when, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var job = (await LoadAndCacheJobsAsync(ct).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == id);
            if (job?.State is not ("Queued" or "Paused")) return;
            job.ScheduledForUtc = when;
            await SaveAsync(job, ct).ConfigureAwait(false);
        }
        finally { _changes.Release(); }
        Signal();
    }

    private async Task ChangeStateAsync(string id, string state, CancellationToken ct)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active is { } running && running.Job.Id == id)
            {
                if (state is "Paused" or "Canceled")
                {
                    running.StopState = state;
                    running.StopPauseReason = "User";
                    running.Cancellation.Cancel();
                }
                return;
            }
            var job = (await LoadAndCacheJobsAsync(ct).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == id);
            if (job is null || !DownloadJobStateCodec.IsTransitionAllowed(job.State, state)) return;
            job.State = state;
            job.PauseReason = state == "Paused" ? "User" : null;
            job.ErrorMessage = job.FailureCode = job.FailureDiagnostic = null;
            await SaveAsync(job, ct).ConfigureAwait(false);
        }
        finally { _changes.Release(); }
        Signal();
    }

    private async Task WorkAsync()
    {
        var ct = _shutdown.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                ActiveDownload? next = null;
                var untilNext = TimeSpan.FromSeconds(30);
                await _changes.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    var jobs = await LoadAndCacheJobsAsync(ct).ConfigureAwait(false);
                    foreach (var interrupted in jobs.Where(job => job.State == "Downloading"))
                    {
                        interrupted.State = "Paused";
                        interrupted.PauseReason = "Interrupted";
                        await SaveAsync(interrupted, ct).ConfigureAwait(false);
                    }
                    if (!_queuePaused)
                    {
                        var queued = jobs
                            .Where(job => job.State == "Queued")
                            .OrderByDescending(job => job.Priority)
                            .ThenBy(job => job.QueueOrder)
                            .ThenBy(job => job.CreatedAtUtc)
                            .ThenBy(job => job.Id, StringComparer.Ordinal)
                            .ToArray();
                        DownloadJob? job = null;
                        foreach (var candidate in queued.Where(item => item.ScheduledForUtc is null || item.ScheduledForUtc <= now))
                        {
                            if (candidate.Operation != "Install"
                                && await _store.HasRunningPlaySessionAsync(candidate.GameCopyId, ct).ConfigureAwait(false))
                            {
                                untilNext = TimeSpan.FromSeconds(1);
                                continue;
                            }
                            job = candidate;
                            break;
                        }
                        if (job is not null)
                        {
                            job.State = "Downloading";
                            job.PauseReason = null;
                            await SaveAsync(job, ct).ConfigureAwait(false);
                            _active = next = new(job, CancellationTokenSource.CreateLinkedTokenSource(ct));
                        }
                        else if (queued.Where(item => item.ScheduledForUtc > now).Select(item => item.ScheduledForUtc).Min() is { } scheduled && scheduled - now < untilNext)
                            untilNext = scheduled - now;
                    }
                }
                finally { _changes.Release(); }

                if (next is not null) await DownloadAsync(next).ConfigureAwait(false);
                else await _wake.WaitAsync(untilNext, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                AppDiagnosticsLog.Warning("Linux downloads", $"Queue storage error ({error.GetType().Name}).");
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
        }
    }

    private async Task DownloadAsync(ActiveDownload active)
    {
        var job = active.Job;
        var ct = active.Cancellation.Token;
        var completed = false;
        string? failureState = null;
        DownloadFailure? failure = null;
        try
        {
            var readiness = await _store.ValidateDownloadJobAsync(job, ct).ConfigureAwait(false);
            if (!readiness.IsReady) throw new DownloadJobValidationException(readiness.Readiness.ToString(), readiness.Message!);

            SavePathSafety.EnsureNoReparsePoints(job.InstallRoot);
            if (!Directory.Exists(job.InstallRoot)) throw new IOException("The download destination is unavailable.");
            SavePathSafety.EnsureNoReparsePoints(job.InstallPath);
            var executable = await (job.Store == "Epic" ? DownloadEpicAsync(job, ct) : DownloadStoreAsync(job, ct)).ConfigureAwait(false);

            await _changes.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                await _store.CompleteLinuxDownloadAsync(job, executable, CancellationToken.None).ConfigureAwait(false);
                job.State = "Completed";
                job.ProgressPercent = 100;
                job.PhaseProgressPercent = 100;
                job.SpeedBytesPerSecond = 0;
                _cachedJobs[job.Id] = job;
                completed = true;
                Notify();
                InstallationChanged?.Invoke();
            }
            finally { _changes.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (DownloadJobValidationException error)
        {
            failureState = error.State;
            failure = DownloadFailureClassifier.Classify(error.Message, state: error.State);
        }
        catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
        {
            failureState = "NeedsAccount";
            failure = DownloadFailureClassifier.Classify(null, state: failureState);
        }
        catch (Exception error)
        {
            failureState = "Failed";
            failure = error is EngineFailure engine ? engine.Failure : DownloadFailureClassifier.Classify(null, error);
        }
        finally
        {
            await _changes.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _active = null;
                if (!completed)
                {
                    var resumedDuringStop = ct.IsCancellationRequested
                        && active.StopState == "Paused"
                        && active.StopPauseReason == "Queue"
                        && !_queuePaused;
                    job.State = resumedDuringStop
                        ? "Queued"
                        : ct.IsCancellationRequested ? active.StopState : failureState ?? "Failed";
                    job.PauseReason = job.State == "Paused" ? active.StopPauseReason : null;
                    if (!ct.IsCancellationRequested)
                    {
                        job.ErrorMessage = failure?.UserMessage;
                        job.FailureCode = failure?.Code;
                    }
                    await SaveAsync(job, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                active.Cancellation.Dispose();
                _changes.Release();
            }
        }
    }

    private Task<string> DownloadEpicAsync(DownloadJob job, CancellationToken ct) => _profiles.UseAsync("Legendary", job.AccountExternalId!, directory =>
        _legendary.UseAsync(directory, job.AccountExternalId!, async () =>
        {
            if (!IsEpicAppName(job.ExternalId))
                throw new InvalidDataException("The Epic app identifier is invalid.");

            await RunDownloadAsync("Legendary", DownloadContentInspector.BuildLegendaryArguments(job), directory, job, ct).ConfigureAwait(false);

            if (DownloadContentInspector.ShouldInstallLegendaryDlcsSeparately(job) && job.SelectedDlcIds.Count > 0)
            {
                var totalDlcs = job.SelectedDlcIds.Count;
                for (var i = 0; i < totalDlcs; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var dlcId = job.SelectedDlcIds[i];
                    if (!IsEpicAppName(dlcId))
                        throw new InvalidDataException("The Epic DLC identifier is invalid.");
                    var bytesBeforeDlc = job.BytesDownloaded;
                    job.ProgressPhase = "Installing";
                    job.PhaseProgressPercent = Math.Round((double)i / totalDlcs * 100.0, 1);
                    await SaveAsync(job, ct).ConfigureAwait(false);

                    var dlcArgs = DownloadContentInspector.BuildLegendarySelectedDlcArguments(job, dlcId);
                    var dlcStderr = new StringBuilder();
                    var previousUpdate = DateTimeOffset.MinValue;
                    var dlcIndex = i;
                    var dlcCode = await _runner.RunAsync("Legendary", dlcArgs, directory,
                        async report =>
                        {
                            job.ProgressPhase = "Installing";
                            job.PhaseProgressPercent = Math.Round(((dlcIndex + report.Percent / 100.0) / totalDlcs) * 100.0, 1);
                            if (report.BytesDownloaded > 0)
                            {
                                job.BytesDownloaded = report.BytesDownloaded > long.MaxValue - bytesBeforeDlc
                                    ? long.MaxValue
                                    : bytesBeforeDlc + report.BytesDownloaded;
                            }
                            job.SpeedBytesPerSecond = report.SpeedBytesPerSecond;
                            var now = DateTimeOffset.UtcNow;
                            if (now - previousUpdate < TimeSpan.FromSeconds(1)) return;
                            await SaveAsync(job, ct).ConfigureAwait(false);
                            previousUpdate = now;
                        }, ct, standardError: dlcStderr, useDownloadProxy: true).ConfigureAwait(false);
                    if (dlcCode != 0)
                        throw new EngineFailure(DownloadFailureClassifier.Classify(dlcStderr.ToString()));
                }
            }

            return await FindEpicExecutableAsync(directory, job, ct).ConfigureAwait(false);
        }, ct), ct);

    private async Task<string> RunDownloadAsync(string engine, IReadOnlyList<string> arguments, string directory, DownloadJob job, CancellationToken ct)
    {
        var stderr = new StringBuilder();
        var previousUpdate = DateTimeOffset.MinValue;
        var exitCode = await _runner.RunAsync(engine, arguments, directory,
            async progress =>
            {
                job.ProgressPercent = progress.Percent;
                job.PhaseProgressPercent = progress.PhaseProgressPercent;
                job.ProgressPhase = progress.Phase;
                job.SpeedBytesPerSecond = progress.SpeedBytesPerSecond;
                if (progress.BytesDownloaded > 0) job.BytesDownloaded = progress.BytesDownloaded;
                if (progress.TotalBytes > 0) job.TotalBytes = progress.TotalBytes;
                var now = DateTimeOffset.UtcNow;
                if (now - previousUpdate < TimeSpan.FromSeconds(1)) return;
                await SaveAsync(job, ct).ConfigureAwait(false);
                previousUpdate = now;
            }, ct, standardError: stderr, useDownloadProxy: true).ConfigureAwait(false);
        var errors = stderr.ToString();
        if (exitCode != 0) throw new EngineFailure(DownloadFailureClassifier.Classify(errors));
        return errors;
    }

    private static async Task<string> FindEpicExecutableAsync(string profile, DownloadJob job, CancellationToken ct)
    {
        var path = Path.Combine(DownloadEngineProfilePaths.LegendaryDirectory(profile), "installed.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Legendary did not confirm the installed game.");
        await using var input = File.OpenRead(path);
        using var manifest = await JsonDocument.ParseAsync(input, cancellationToken: ct).ConfigureAwait(false);
        if (manifest.RootElement.ValueKind != JsonValueKind.Object || !manifest.RootElement.TryGetProperty(job.ExternalId, out var game)
            || game.ValueKind != JsonValueKind.Object || !game.TryGetProperty("install_path", out var location)
            || location.ValueKind != JsonValueKind.String || location.GetString() != job.InstallPath
            || !game.TryGetProperty("executable", out var launch) || launch.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Legendary did not confirm the selected installation directory.");
        var executable = SavePathSafety.GetSafeChildPath(job.InstallPath, launch.GetString()!);
        SavePathSafety.EnsureNoReparsePoints(executable);
        if (!File.Exists(executable)) throw new InvalidDataException("The installed Epic executable is missing.");
        return executable;
    }

    private async Task<IReadOnlyList<DownloadJob>> LoadAndCacheJobsAsync(CancellationToken ct)
    {
        var jobs = await _store.GetDownloadJobsForPlatformAsync(linux: true, ct).ConfigureAwait(false);
        SyncCache(jobs);
        return jobs;
    }

    private void SyncCache(IReadOnlyList<DownloadJob> jobs)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            present.Add(job.Id);
            _cachedJobs[job.Id] = job;
        }
        foreach (var key in _cachedJobs.Keys)
        {
            if (!present.Contains(key))
                _cachedJobs.TryRemove(key, out _);
        }
    }

    private static long NextQueueOrder(IEnumerable<DownloadJob> jobs)
    {
        var max = jobs.Select(job => job.QueueOrder).DefaultIfEmpty(0).Max();
        return max <= long.MaxValue - 1024 ? max + 1024 : DateTimeOffset.UtcNow.UtcTicks;
    }

    private async Task NormalizeQueueOrderAsync(IEnumerable<DownloadJob> jobs, CancellationToken ct)
    {
        var ordered = jobs.Where(item => item.State is "Queued" or "Paused")
            .OrderByDescending(item => item.Priority)
            .ThenBy(item => item.QueueOrder)
            .ThenBy(item => item.CreatedAtUtc)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            ordered[i].QueueOrder = checked((long)i * 1024);
            await SaveAsync(ordered[i], ct).ConfigureAwait(false);
        }
    }

    private static (string Root, long AvailableBytes)? TryResolveVolume(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var probe = Path.GetFullPath(path);
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
            {
                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal)) break;
                probe = parent;
            }
            if (string.IsNullOrEmpty(probe) || !Directory.Exists(probe)) return null;
            var drive = new DriveInfo(probe);
            if (!drive.IsReady) return null;
            return (drive.RootDirectory.FullName, drive.AvailableFreeSpace);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }

    private async Task SaveAsync(DownloadJob job, CancellationToken ct)
    {
        if (job.State != "Downloading") job.SpeedBytesPerSecond = 0;
        job.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _store.SaveDownloadJobAsync(job, ct).ConfigureAwait(false);
        _cachedJobs[job.Id] = job;
        Notify();
    }

    private void Notify()
    {
        try { Changed?.Invoke(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("Linux downloads", $"Queue update error ({error.GetType().Name})."); }
    }

    private void Signal()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        try
        {
            if (_worker is not null) await _worker.ConfigureAwait(false);
            if (_launch is not null) await _launch.ConfigureAwait(false);
        }
        finally
        {
            _changes.Dispose();
            _wake.Dispose();
            _shutdown.Dispose();
            _epic.Dispose();
            _api.Dispose();
            _storeHttp.Dispose();
        }
    }

    private sealed class EngineFailure(DownloadFailure failure) : Exception(failure.UserMessage)
    {
        public DownloadFailure Failure { get; } = failure;
    }
}
