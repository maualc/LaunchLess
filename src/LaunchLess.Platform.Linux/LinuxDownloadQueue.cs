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
    private ActiveDownload? _active;
    private Task? _worker;
    private Task? _launch;
    private int _disposed;

    private sealed class ActiveDownload(DownloadJob job, CancellationTokenSource cancellation)
    {
        public DownloadJob Job { get; } = job;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public string StopState { get; set; } = "Paused";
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

    public const string MaxDownloadSpeedPreferenceKey = "downloads.maxSpeedBytesPerSecond";

    public EpicLibraryConnection EpicConnection => new(_api, _epic, _store);
    public long MaxDownloadBytesPerSecond => _runner.MaxDownloadBytesPerSecond;
    public event Action? Changed;
    public event Action? InstallationChanged;

    public async Task SetMaxDownloadBytesPerSecondAsync(long bytesPerSecond, CancellationToken ct = default)
    {
        if (bytesPerSecond < 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        _runner.SetMaxDownloadBytesPerSecond(bytesPerSecond);
        await _store.SetPreferenceAsync(MaxDownloadSpeedPreferenceKey, bytesPerSecond.ToString(System.Globalization.CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        Notify();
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

    public Task<IReadOnlyList<DownloadJob>> GetJobsAsync(CancellationToken ct = default) =>
        _store.GetDownloadJobsForPlatformAsync(linux: true, ct);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_worker is not null) return;
            var savedLimit = await _store.GetPreferenceAsync(MaxDownloadSpeedPreferenceKey, ct).ConfigureAwait(false);
            if (long.TryParse(savedLimit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bps) && bps >= 0)
                _runner.SetMaxDownloadBytesPerSecond(bps);
            foreach (var job in await GetJobsAsync(ct).ConfigureAwait(false))
            {
                if (job.State != "Downloading") continue;
                job.State = "Paused";
                job.PauseReason = "Interrupted";
                await SaveAsync(job, ct).ConfigureAwait(false);
            }
            _worker = Task.Run(WorkAsync);
        }
        finally { _changes.Release(); }
    }

    public async Task EnqueueAsync(GameCopy copy, string title, string root, DownloadTargetPlatform platform,
        DateTimeOffset? scheduledForUtc = null, CancellationToken ct = default,
        string operation = "Install", string? language = null,
        DownloadDlcSelectionMode dlcSelectionMode = DownloadDlcSelectionMode.SkipAll,
        IReadOnlyList<string>? selectedDlcIds = null)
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
            var jobs = await GetJobsAsync(ct).ConfigureAwait(false);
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

            var job = new DownloadJob(Guid.NewGuid().ToString("N"), copy.GameId, copy.Id, copy.Store, copy.ExternalId,
                title, root, destination, copy.Store == "GOG" ? DownloadContentLanguage.RequireSupported(language ?? DownloadContentLanguage.DefaultCode) : "engine-default",
                operation, providerNamespace: copy.ProviderNamespace, catalogItemId: copy.CatalogItemId,
                artifactId: copy.ArtifactId, scheduledForUtc: scheduledForUtc,
                dlcSelectionMode: dlcSelectionMode, selectedDlcIds: selectedDlcIds)
            {
                TargetPlatform = platform
            };
            await _store.CreateDownloadJobAsync(job, ct).ConfigureAwait(false);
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
            var job = (await GetJobsAsync(ct).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == id);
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
                    running.Cancellation.Cancel();
                }
                return;
            }
            var job = (await GetJobsAsync(ct).ConfigureAwait(false)).FirstOrDefault(candidate => candidate.Id == id);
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
                    var jobs = await GetJobsAsync(ct).ConfigureAwait(false);
                    foreach (var interrupted in jobs.Where(job => job.State == "Downloading"))
                    {
                        interrupted.State = "Paused";
                        interrupted.PauseReason = "Interrupted";
                        await SaveAsync(interrupted, ct).ConfigureAwait(false);
                    }
                    var queued = jobs.Where(job => job.State == "Queued").ToArray();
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
                        await SaveAsync(job, ct).ConfigureAwait(false);
                        _active = next = new(job, CancellationTokenSource.CreateLinkedTokenSource(ct));
                    }
                    else if (queued.Where(item => item.ScheduledForUtc > now).Select(item => item.ScheduledForUtc).Min() is { } scheduled && scheduled - now < untilNext)
                        untilNext = scheduled - now;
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
                    job.State = ct.IsCancellationRequested ? active.StopState : failureState ?? "Failed";
                    job.PauseReason = job.State == "Paused" ? "User" : null;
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

    private async Task SaveAsync(DownloadJob job, CancellationToken ct)
    {
        if (job.State != "Downloading") job.SpeedBytesPerSecond = 0;
        job.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await _store.SaveDownloadJobAsync(job, ct).ConfigureAwait(false);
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
