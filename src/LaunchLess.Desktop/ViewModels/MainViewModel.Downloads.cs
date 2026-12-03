using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private DownloadQueueManager _downloads = null!;
    private GameInstallService _gameActions = null!;
    private bool _isGogDownloadConnected;
    private string _downloadStatus = "The queue is ready to install Epic, GOG, and Amazon Games.";
    private bool _isDownloadQueuePaused;
    private string _downloadRateLimitInput = "0";
    private bool _isDownloadRateOptionsOpen;
    private DispatcherTimer? _downloadTelemetryTimer;
    private DownloadTelemetryService? _downloadTelemetry;
    private string? _telemetryJobId;
    private string _scheduledMembershipSignature = "";
    private bool _showDownloadSeries = true;
    private bool _showReadSeries = true;
    private bool _showWriteSeries = true;

    private void InitializeDownloadCommands()
    {
        DownloadJobs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ActiveDownloadJob));
            OnPropertyChanged(nameof(HasActiveDownload));
            OnPropertyChanged(nameof(DownloadQueueSummary));
        };
        _downloads = new DownloadQueueManager(_store, _epicSessions, _launcher);
        _downloads.JobChanged += Downloads_JobChanged;
        _downloads.JobRemoved += Downloads_JobRemoved;
        _downloads.QueueSettingsChanged += Downloads_QueueSettingsChanged;
        _gameActions = new GameInstallService(downloads: _downloads);
        QueueSelectedDownloadCommand = new RelayCommand(() => RequestDownloadSelected(), CanQueueSelectedDownload);
        RepairSelectedDownloadCommand = new RelayCommand(() => RequestDownloadSelected("Repair"), CanRepairSelectedDownload);
        DisconnectGogDownloadCommand = new RelayCommand(() => _ = RunDownloadActionAsync(DisconnectGogDownloadsAsync));
        PauseDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.PauseAsync(id)));
        ResumeDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.ResumeAsync(id)));
        CancelDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.CancelAsync(id)));
        RetryDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.RetryAsync(id)));
        RemoveDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.RemoveFromHistoryAsync(id, false)));
        RemoveDownloadFilesCommand = new RelayCommand<string>(ConfirmRemoveDownloadFiles);
        RetryDownloadStorageCommand = new RelayCommand(() => _ = RunDownloadActionAsync(() => _downloads.RetryStorageAsync()));
        ToggleDownloadQueuePauseCommand = new RelayCommand(() => _ = RunDownloadActionAsync(() => _downloads.SetQueuePausedAsync(!_downloads.IsQueuePaused)));
        ApplyDownloadRateLimitCommand = new RelayCommand(() => _ = RunDownloadActionAsync(ApplyDownloadRateLimitAsync));
        SetDownloadRateLimitPresetCommand = new RelayCommand<string>(value => _ = RunDownloadActionAsync(() => SetDownloadRateLimitPresetAsync(value)));
        SetDownloadPriorityCommand = new RelayCommand<DownloadPriorityRequest>(request =>
        {
            if (request is not null) _ = RunDownloadActionAsync(() => _downloads.SetPriorityAsync(request.Id, request.Priority));
        });
        DownloadNextCommand = new RelayCommand<string>(id => { if (!string.IsNullOrWhiteSpace(id)) _ = RunDownloadActionAsync(() => _downloads.DownloadNextAsync(id)); });
        MoveDownloadUpCommand = new RelayCommand<string>(id => { if (!string.IsNullOrWhiteSpace(id)) _ = RunDownloadActionAsync(() => _downloads.MoveQueuedAsync(id, -1)); });
        MoveDownloadDownCommand = new RelayCommand<string>(id => { if (!string.IsNullOrWhiteSpace(id)) _ = RunDownloadActionAsync(() => _downloads.MoveQueuedAsync(id, 1)); });
        ShowDownloadFailureDetailsCommand = new RelayCommand<DownloadJob>(job => ShowDownloadFailureDetails(job));
        ShowDownloadActivityDetailsCommand = new RelayCommand<DownloadJob>(job => ShowDownloadActivityDetails(job));
        ScheduleDownloadCommand = new RelayCommand<string>(id =>
        {
            if (!string.IsNullOrWhiteSpace(id)) DownloadScheduleRequested?.Invoke(this, new DownloadScheduleRequestedEventArgs(id));
        });
        RemoveDownloadScheduleCommand = new RelayCommand<string>(id =>
        {
            if (!string.IsNullOrWhiteSpace(id)) _ = RunDownloadActionAsync(() => _downloads.RemoveScheduleAsync(id));
        });
        ToggleDownloadRateOptionsCommand = new RelayCommand(() => IsDownloadRateOptionsOpen = !IsDownloadRateOptionsOpen);
    }

    public DownloadQueueManager Downloads => _downloads;
    public GameInstallCapability GetCopyActionCapability(GameCopy copy) => _gameActions.GetActionCapability(copy);
    public LibraryCoverAction GetLibraryCoverAction(GameCopy copy, string title) => _gameActions.GetLibraryCoverAction(copy, title);
    public Task OpenLibraryCoverTargetAsync(LibraryCoverAction action, CancellationToken cancellationToken = default) => _gameActions.OpenLibraryCoverTargetAsync(action, cancellationToken);
    internal void SetGameInstallEnvironmentForTests(IGameInstallEnvironment environment)
    {
        _gameActions = new GameInstallService(environment, downloads: _downloads);
        OnPropertyChanged(nameof(SelectedLaunchLabel));
        OnPropertyChanged(nameof(SelectedLaunchToolTip));
        OnPropertyChanged(nameof(IsEpicInstallAction));
        OnPropertyChanged(nameof(IsSteamInstallAction));
        OnPropertyChanged(nameof(IsLauncherOpenAction));
        (LaunchGameCommand as AsyncRelayCommand)?.NotifyCanExecuteChanged();
    }
    private bool CanLaunchSelectedAction()
    {
        if (SelectedGame is null || SelectedGameCopy is not { } copy) return false;
        var capability = _gameActions.GetActionCapability(copy);
        return capability.Available || !string.IsNullOrWhiteSpace(capability.Reason);
    }
    public ObservableCollection<DownloadJob> DownloadJobs { get; } = [];
    public ObservableCollection<DownloadJob> QueuedDownloadJobs { get; } = [];
    public ObservableCollection<DownloadJob> ScheduledDownloadJobs { get; } = [];
    public ObservableCollection<DownloadJob> AttentionDownloadJobs { get; } = [];
    public ObservableCollection<DownloadJob> HistoryDownloadJobs { get; } = [];
    public ObservableCollection<DownloadTelemetrySample> DownloadActivitySamples { get; } = [];
    public IReadOnlyList<DownloadPriorityOption> DownloadPriorityOptions => new[]
    {
        new DownloadPriorityOption(DownloadPriority.High, LocalizationService.Translate("High priority")),
        new DownloadPriorityOption(DownloadPriority.Normal, LocalizationService.Translate("Normal priority")),
        new DownloadPriorityOption(DownloadPriority.Low, LocalizationService.Translate("Low priority"))
    };
    public RelayCommand QueueSelectedDownloadCommand { get; private set; } = null!;
    public RelayCommand RepairSelectedDownloadCommand { get; private set; } = null!;
    public RelayCommand DisconnectGogDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> PauseDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> ResumeDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> CancelDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RetryDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RemoveDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RemoveDownloadFilesCommand { get; private set; } = null!;
    public RelayCommand RetryDownloadStorageCommand { get; private set; } = null!;
    public RelayCommand ToggleDownloadQueuePauseCommand { get; private set; } = null!;
    public RelayCommand ApplyDownloadRateLimitCommand { get; private set; } = null!;
    public RelayCommand<string> SetDownloadRateLimitPresetCommand { get; private set; } = null!;
    public RelayCommand<DownloadPriorityRequest> SetDownloadPriorityCommand { get; private set; } = null!;
    public RelayCommand<string> DownloadNextCommand { get; private set; } = null!;
    public RelayCommand<string> MoveDownloadUpCommand { get; private set; } = null!;
    public RelayCommand<string> MoveDownloadDownCommand { get; private set; } = null!;
    public RelayCommand<DownloadJob> ShowDownloadFailureDetailsCommand { get; private set; } = null!;
    public RelayCommand<DownloadJob> ShowDownloadActivityDetailsCommand { get; private set; } = null!;
    public RelayCommand<string> ScheduleDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RemoveDownloadScheduleCommand { get; private set; } = null!;
    public RelayCommand ToggleDownloadRateOptionsCommand { get; private set; } = null!;
    public bool IsGogDownloadConnected { get => _isGogDownloadConnected; private set { if (_isGogDownloadConnected == value) return; _isGogDownloadConnected = value; OnPropertyChanged(); } }
    public string GogDisconnectButtonLabel => LocalizationService.Translate("Disconnect download access");
    public string DownloadStatus { get => LocalizationService.Translate(_downloadStatus); private set { _downloadStatus = value; OnPropertyChanged(); } }
    public bool HasDownloadStorageIssue => _downloads.HasStorageIssue;
    public string DownloadStorageIssueMessage => _downloads.StorageState switch
    {
        DownloadQueueStorageState.TemporarilyUnavailable => LocalizationService.Translate(
            "Download storage is temporarily unavailable. The queue is paused to prevent duplicate installs. Restore access, then retry."),
        DownloadQueueStorageState.PersistentFailure => LocalizationService.Translate(
            "Download storage cannot be updated. The queue is paused to prevent duplicate installs. Repair the database, then retry."),
        DownloadQueueStorageState.WorkerFailure => LocalizationService.Translate(
            "The download queue stopped safely. Resolve the issue, then retry the queue."),
        _ => ""
    };
    public string RetryDownloadQueueLabel => LocalizationService.Translate("Retry queue");
    public bool IsDownloadQueuePaused { get => _isDownloadQueuePaused; private set { if (_isDownloadQueuePaused == value) return; _isDownloadQueuePaused = value; OnPropertyChanged(); OnPropertyChanged(nameof(DownloadQueuePauseLabel)); } }
    public string DownloadQueuePauseLabel => LocalizationService.Translate(IsDownloadQueuePaused ? "Resume queue" : "Pause queue");
    public bool IsDownloadRateOptionsOpen { get => _isDownloadRateOptionsOpen; set { if (_isDownloadRateOptionsOpen == value) return; _isDownloadRateOptionsOpen = value; OnPropertyChanged(); } }
    public bool ShowDownloadSeries { get => _showDownloadSeries; set { if (_showDownloadSeries == value) return; _showDownloadSeries = value; OnPropertyChanged(); } }
    public bool ShowReadSeries { get => _showReadSeries; set { if (_showReadSeries == value) return; _showReadSeries = value; OnPropertyChanged(); } }
    public bool ShowWriteSeries { get => _showWriteSeries; set { if (_showWriteSeries == value) return; _showWriteSeries = value; OnPropertyChanged(); } }
    public DownloadJob? ActiveDownloadJob => DownloadJobs.FirstOrDefault(job => job.State == "Downloading");
    public bool HasActiveDownload => ActiveDownloadJob is not null;
    public DownloadJob? NextScheduledJob => ScheduledDownloadJobs.OrderBy(job => job.ScheduledForUtc).FirstOrDefault();
    public string DownloadActivitySpeed => FormatTelemetryRate(DownloadActivitySamples.LastOrDefault()?.DownloadMiBPerSecond);
    public string DownloadActivityPeak
    {
        get
        {
            var speeds = DownloadActivitySamples.Where(sample => sample.DownloadMiBPerSecond is not null)
                .Select(sample => sample.DownloadMiBPerSecond!.Value).ToArray();
            return speeds.Length == 0 ? LocalizationService.Translate("No data") : FormatSpeed(speeds.Max() * 1048576d);
        }
    }
    public string DownloadActivityRead => FormatTelemetryRate(DownloadActivitySamples.LastOrDefault()?.ReadMiBPerSecond);
    public string DownloadActivityWrite => FormatTelemetryRate(DownloadActivitySamples.LastOrDefault()?.WriteMiBPerSecond);
    public string DownloadActivityDriveLabel => string.IsNullOrWhiteSpace(_downloadTelemetry?.VolumeLabel)
        ? LocalizationService.Translate("Disk read and write: unavailable")
        : LocalizationService.Format("Whole-drive activity for {0}; includes other apps", _downloadTelemetry.VolumeLabel);
    public string DownloadActivityEta
    {
        get
        {
            var job = ActiveDownloadJob;
            if (job is null || job.ProgressPhase != "Downloading") return "";
            var total = job.TotalBytes > 0 ? job.TotalBytes : job.EstimatedDownloadBytes ?? 0;
            if (total <= 0) return LocalizationService.Translate("Calculating…");
            if (total <= job.BytesDownloaded) return LocalizationService.Translate("Finishing soon");
            if (DownloadActivitySamples.LastOrDefault()?.DownloadMiBPerSecond is not > 0)
                return LocalizationService.Translate("Calculating…");
            var recent = DownloadActivitySamples.TakeLast(10).Where(sample => sample.DownloadMiBPerSecond is > 0).ToArray();
            if (recent.Length < 4 || recent[^1].TimestampUtc - recent[0].TimestampUtc < TimeSpan.FromSeconds(3))
                return LocalizationService.Translate("Calculating…");
            var averageBytes = recent.Average(sample => sample.DownloadMiBPerSecond!.Value) * 1048576d;
            return LocalizationService.Format("About {0} remaining", FormatDuration((long)((total - job.BytesDownloaded) / averageBytes)));
        }
    }
    public string DownloadRateLimitInput
    {
        get => _downloadRateLimitInput;
        set { if (_downloadRateLimitInput == value) return; _downloadRateLimitInput = value; OnPropertyChanged(); }
    }
    public string DownloadRateLimitLabel => _downloads.MaxDownloadBytesPerSecond == 0
        ? LocalizationService.Translate("No speed limit")
        : LocalizationService.Format("Speed limit: {0} MiB/s", _downloads.MaxDownloadBytesPerSecond / 1048576m);
    public string DownloadQueueSummary
    {
        get
        {
            var active = DownloadJobs.Count(job => job.State == "Downloading");
            var queued = QueuedDownloadJobs.Count;
            var scheduled = ScheduledDownloadJobs.Count;
            var attention = DownloadJobs.Count(job => job.State is "Failed" or "NeedsAccount" or "NeedsReview" or "SetupPending");
            return LocalizationService.Format("Active: {0} · queued: {1} · scheduled: {2} · attention: {3}", active, queued, scheduled, attention);
        }
    }
    public event EventHandler<DownloadSetupRequestedEventArgs>? DownloadSetupRequested;
    public event EventHandler<DownloadScheduleRequestedEventArgs>? DownloadScheduleRequested;
    public event Action<DownloadJob>? DownloadJobChanged;

    public async Task InitializeDownloadsAsync(CancellationToken ct = default)
    {
        await _downloads.InitializeAsync(ct);
        DownloadJobs.Clear();
        foreach (var job in _downloads.Jobs) DownloadJobs.Add(job);
        SortDownloadJobs();
        RefreshDownloadPresentation();
        StartDownloadTelemetry();
        IsGogDownloadConnected = await _downloads.HasGogCredentialsAsync(ct);
        Downloads_QueueSettingsChanged();
    }

    public async Task StopDownloadsForLibraryMaintenanceAsync()
    {
        _downloads.JobChanged -= Downloads_JobChanged;
        _downloads.JobRemoved -= Downloads_JobRemoved;
        _downloads.QueueSettingsChanged -= Downloads_QueueSettingsChanged;
        await _downloads.DisposeAsync();
        StopDownloadTelemetry();
    }

    private void StopDownloadTelemetry()
    {
        _downloadTelemetryTimer?.Stop();
        _downloadTelemetryTimer = null;
        _downloadTelemetry?.Dispose();
        _downloadTelemetry = null;
        _telemetryJobId = null;
        DownloadActivitySamples.Clear();
        OnPropertyChanged(nameof(DownloadActivitySpeed));
        OnPropertyChanged(nameof(DownloadActivityPeak));
        OnPropertyChanged(nameof(DownloadActivityRead));
        OnPropertyChanged(nameof(DownloadActivityWrite));
        OnPropertyChanged(nameof(DownloadActivityDriveLabel));
        OnPropertyChanged(nameof(DownloadActivityEta));
    }

    public async Task RestartDownloadsAfterLibraryMaintenanceAsync(CancellationToken ct = default)
    {
        _downloads = new DownloadQueueManager(_store, _epicSessions, _launcher);
        _downloads.JobChanged += Downloads_JobChanged;
        _downloads.JobRemoved += Downloads_JobRemoved;
        _downloads.QueueSettingsChanged += Downloads_QueueSettingsChanged;
        _gameActions = new GameInstallService(downloads: _downloads);
        await InitializeDownloadsAsync(ct);
    }

    public async Task ReloadDownloadQueueAsync(CancellationToken ct = default)
    {
        await _downloads.ReloadPersistedJobsAsync(ct);
        DownloadJobs.Clear();
        foreach (var job in _downloads.Jobs) DownloadJobs.Add(job);
        OnPropertyChanged(nameof(DownloadJobs));
        RefreshDownloadPresentation();
    }

    public Task InvalidateEpicSessionAfterLibraryReplaceAsync(CancellationToken ct = default) => _epicSessions.InvalidateAsync(ct);

    public async Task EnqueueDownloadAsync(GameCopy copy, string title, string root, string language, string operation,
        DownloadSizeEstimate? estimate = null, CancellationToken ct = default, DownloadPriority priority = DownloadPriority.Normal,
        DateTimeOffset? scheduledForUtc = null,
        DownloadDlcSelectionMode dlcSelectionMode = DownloadDlcSelectionMode.SkipAll,
        IReadOnlyList<string>? selectedDlcIds = null)
    {
        var job = await _downloads.EnqueueAsync(copy, title, root, language, operation, estimate, ct, priority, scheduledForUtc, dlcSelectionMode, selectedDlcIds);
        SelectedPageIndex = 6;
        DownloadStatus = LocalizationService.Format("Added {0} to the download queue.", title);
        if (!DownloadJobs.Any(existing => existing.Id == job.Id)) DownloadJobs.Add(job);
        AttachArtwork(job);
        SortDownloadJobs();
        RefreshDownloadPresentation();
    }

    public async Task ConnectGogDownloadsAsync(string code, CancellationToken ct = default)
    {
        await _downloads.ConnectGogAsync(code, ct);
        IsGogDownloadConnected = await _downloads.HasGogCredentialsAsync(ct);
        DownloadStatus = "La cuenta GOG está lista para descargar.";
    }

    private async Task DisconnectGogDownloadsAsync()
    {
        await _downloads.DisconnectGogAsync();
        IsGogDownloadConnected = false;
        DownloadStatus = "Se desconectó la autorización de descargas GOG; la biblioteca y las compras siguen conectadas.";
    }

    public async Task DisconnectGogForStorefrontDisconnectAsync(CancellationToken ct = default)
    {
        await _downloads.DisconnectGogAsync(ct);
        IsGogDownloadConnected = false;
    }

    public Task<DownloadSizeEstimate> EstimateDownloadSizeAsync(GameCopy copy, string language, CancellationToken ct = default) =>
        _downloads.EstimateDownloadSizeAsync(copy, language, ct);

    public Task<DownloadContentInspection> InspectDownloadContentAsync(GameCopy copy, string language, CancellationToken ct = default) =>
        _downloads.InspectContentAsync(copy, language, ct);

    public long GetQueuedVolumeReservedBytes(string path) => _downloads.GetReservedBytesForVolume(path);

    private async Task ApplyDownloadRateLimitAsync()
    {
        var text = DownloadRateLimitInput.Trim();
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var mebibytes)
            && !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out mebibytes))
            throw new InvalidOperationException("Enter a valid speed limit in MiB/s.");
        if (mebibytes < 0 || mebibytes > 1_000_000) throw new InvalidOperationException("The speed limit must be between 0 and 1,000,000 MiB/s.");
        var bytes = checked((long)decimal.Truncate(mebibytes * 1024m * 1024m));
        await _downloads.SetMaxDownloadBytesPerSecondAsync(bytes);
        OnPropertyChanged(nameof(DownloadRateLimitLabel));
        DownloadStatus = bytes == 0
            ? "No speed limit is active for game downloads."
            : LocalizationService.Format("Speed limit set to {0} MiB/s for game downloads.", mebibytes);
    }

    private Task SetDownloadRateLimitPresetAsync(string? value)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var mebibytes) || mebibytes < 0)
            throw new InvalidOperationException("The selected speed limit is invalid.");
        DownloadRateLimitInput = mebibytes.ToString(CultureInfo.InvariantCulture);
        return ApplyDownloadRateLimitAsync();
    }

    private void Downloads_QueueSettingsChanged()
    {
        void Apply()
        {
            IsDownloadQueuePaused = _downloads.IsQueuePaused;
            var rate = _downloads.MaxDownloadBytesPerSecond;
            DownloadRateLimitInput = rate == 0 ? "0" : (rate / 1048576m).ToString("0.##", CultureInfo.CurrentCulture);
            OnPropertyChanged(nameof(DownloadRateLimitLabel));
            OnPropertyChanged(nameof(DownloadQueueSummary));
            OnPropertyChanged(nameof(HasDownloadStorageIssue));
            OnPropertyChanged(nameof(DownloadStorageIssueMessage));
            OnPropertyChanged(nameof(RetryDownloadQueueLabel));
            RefreshDownloadPresentation();
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(new Action(Apply));
    }

    public Task SetDownloadPriorityAsync(string id, DownloadPriority priority) => _downloads.SetPriorityAsync(id, priority);

    private void ShowDownloadFailureDetails(DownloadJob? job)
    {
        if (job is null || !job.HasFailureDetails || Application.Current?.MainWindow is not { } owner) return;
        DialogService.Show(owner, job.SafeFailureDiagnostic, LocalizationService.Translate("Download details"), AppDialogButtons.OK, AppDialogKind.Information);
    }

    private void ShowDownloadActivityDetails(DownloadJob? job)
    {
        if (job is null || Application.Current?.MainWindow is not { } owner) return;
        var details = LocalizationService.Format("{0}\n{1}\n{2}\n{3}\n{4}", job.Title, job.ProgressPhaseLabel,
            job.ProgressLabel, LocalizationService.Format("Destination: {0}", job.InstallPath),
            LocalizationService.Format("Disk read and write: {0}; other applications are included.", _downloadTelemetry?.VolumeLabel ?? LocalizationService.Translate("unavailable")));
        DialogService.Show(owner, details, LocalizationService.Translate("Download activity details"), AppDialogButtons.OK, AppDialogKind.Information);
    }

    public void RequestDownload(Game game, GameCopy copy, string operation = "Install") =>
        DownloadSetupRequested?.Invoke(this, new DownloadSetupRequestedEventArgs(game, copy, operation));

    public async Task LaunchManagedCopyAsync(Game game, GameCopy copy, CancellationToken ct = default)
    {
        await _launcher.LaunchManagedAsync(game, copy, reservationId => _downloads.LaunchAsync(game, copy, ct, reservationId));
        await RefreshAsync(ct);
    }

    public Task UninstallManagedCopyAsync(GameCopy copy, CancellationToken ct = default) => _downloads.UninstallAsync(copy, ct);

    private bool CanQueueSelectedDownload() => SelectedGameCopy is { Store: "Epic" or "GOG" or "Amazon" } copy
        && (!copy.IsInstalled || copy.IsManagedInstallation);
    private bool CanRepairSelectedDownload() => SelectedGameCopy is { Store: "Epic" or "GOG" or "Amazon", IsInstalled: true } copy
        && copy.IsManagedInstallation;

    private void RequestDownloadSelected(string? operation = null)
    {
        if (SelectedGame is not { } game || SelectedGameCopy is not { } copy) return;
        if (copy.Store is not ("Epic" or "GOG" or "Amazon")) { DownloadStatus = "Select an Epic, GOG, or Amazon Games copy."; return; }
        operation ??= copy.IsInstalled ? "Update" : "Install";
        RequestDownload(game, copy, operation);
    }

    private async Task RunDownloadActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { DownloadStatus = LocalizationService.Format("No se pudo actualizar la cola: {0}", LocalizationService.Translate(error.Message)); }
    }

    private void ConfirmRemoveDownloadFiles(string id)
    {
        var job = DownloadJobs.FirstOrDefault(candidate => candidate.Id == id);
        if (job is null) return;
        if (Application.Current?.MainWindow is not { } owner) return;
        if (!DialogService.Confirm(owner,
            LocalizationService.Translate("Se eliminarán los archivos parciales de esta carpeta") + "\n\n" + job.InstallPath,
            "Eliminar archivos parciales", "Eliminar archivos parciales")) return;
        _ = RunDownloadActionAsync(() => _downloads.RemoveFromHistoryAsync(id, true));
    }

    private void Downloads_JobRemoved(string id)
    {
        void Apply()
        {
            var existing = DownloadJobs.FirstOrDefault(job => job.Id == id);
            if (existing is not null) DownloadJobs.Remove(existing);
            SortDownloadJobs();
            OnPropertyChanged(nameof(DownloadJobs));
            OnPropertyChanged(nameof(DownloadQueueSummary));
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(new Action(Apply));
    }

    private void Downloads_JobChanged(DownloadJob job)
    {
        DownloadJobChanged?.Invoke(job);
        void Apply()
        {
            var existing = DownloadJobs.FirstOrDefault(candidate => candidate.Id == job.Id);
            if (existing is null) DownloadJobs.Add(job);
            else if (!ReferenceEquals(existing, job)) DownloadJobs[DownloadJobs.IndexOf(existing)] = job;
            AttachArtwork(job);
            SortDownloadJobs();
            OnPropertyChanged(nameof(DownloadJobs));
            OnPropertyChanged(nameof(DownloadQueueSummary));
            RefreshDownloadPresentation();
            if (job.State is "Completed" or "SetupPending") _ = RefreshLibraryAfterDownloadAsync();
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(new Action(Apply));
    }

    private async Task RefreshLibraryAfterDownloadAsync()
    {
        try { await RefreshAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { DownloadStatus = LocalizationService.Format("No se pudo actualizar la biblioteca: {0}", LocalizationService.Translate(error.Message)); }
    }

    private void SortDownloadJobs()
    {
        var ordered = DownloadJobs.OrderBy(job => job.StateKind switch
            {
                DownloadJobState.Downloading => 0,
                DownloadJobState.Failed or DownloadJobState.NeedsAccount or DownloadJobState.NeedsReview or DownloadJobState.SetupPending => 1,
                DownloadJobState.Queued or DownloadJobState.Paused => 2,
                _ => 3
            })
            .ThenByDescending(job => job.State is "Queued" or "Paused" ? job.Priority : DownloadPriority.Low)
            .ThenBy(job => job.QueueOrder).ThenBy(job => job.CreatedAtUtc).ThenBy(job => job.Id, StringComparer.Ordinal).ToArray();
        for (var target = 0; target < ordered.Length; target++)
        {
            var current = DownloadJobs.IndexOf(ordered[target]);
            if (current >= 0 && current != target) DownloadJobs.Move(current, target);
        }
    }

    private void RefreshDownloadPresentation()
    {
        var active = ActiveDownloadJob;
        if (!string.Equals(_telemetryJobId, active?.Id, StringComparison.Ordinal))
        {
            _telemetryJobId = active?.Id;
            DownloadActivitySamples.Clear();
            OnPropertyChanged(nameof(DownloadActivitySpeed));
            OnPropertyChanged(nameof(DownloadActivityPeak));
            OnPropertyChanged(nameof(DownloadActivityRead));
            OnPropertyChanged(nameof(DownloadActivityWrite));
            OnPropertyChanged(nameof(DownloadActivityDriveLabel));
            OnPropertyChanged(nameof(DownloadActivityEta));
        }
        OnPropertyChanged(nameof(ActiveDownloadJob));
        OnPropertyChanged(nameof(HasActiveDownload));
        OnPropertyChanged(nameof(NextScheduledJob));
        SyncJobs(QueuedDownloadJobs, DownloadJobs.Where(job => (job.State is "Queued" or "Paused") && !job.IsScheduled)
            .OrderByDescending(job => job.Priority).ThenBy(job => job.QueueOrder));
        SyncJobs(ScheduledDownloadJobs, DownloadJobs.Where(job => (job.State is "Queued" or "Paused") && job.IsScheduled)
            .OrderBy(job => job.ScheduledForUtc).ThenByDescending(job => job.Priority).ThenBy(job => job.QueueOrder));
        SyncJobs(AttentionDownloadJobs, DownloadJobs.Where(job => job.State is "Failed" or "NeedsAccount" or "NeedsReview" or "SetupPending"));
        SyncJobs(HistoryDownloadJobs, DownloadJobs.Where(job => job.State is "Completed" or "Canceled")
            .OrderByDescending(job => job.UpdatedAtUtc));
        _scheduledMembershipSignature = GetScheduledMembershipSignature();
        OnPropertyChanged(nameof(DownloadQueueSummary));
    }

    private static void SyncJobs(ObservableCollection<DownloadJob> target, IEnumerable<DownloadJob> values)
    {
        var next = values.ToArray();
        if (target.Count == next.Length && target.SequenceEqual(next, ReferenceEqualityComparer.Instance)) return;
        target.Clear();
        foreach (var job in next) target.Add(job);
    }

    private void AttachArtwork(DownloadJob job) =>
        job.ArtworkSource = Games.FirstOrDefault(game => game.Id == job.GameId)?.ArtworkSource;

    private void StartDownloadTelemetry()
    {
        _downloadTelemetry ??= new DownloadTelemetryService();
        if (_downloadTelemetryTimer is not null) return;
        _downloadTelemetryTimer = new DispatcherTimer(DispatcherPriority.Background, Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher)
        { Interval = TimeSpan.FromSeconds(1) };
        _downloadTelemetryTimer.Tick += DownloadTelemetryTimer_Tick;
        _downloadTelemetryTimer.Start();
    }

    private void DownloadTelemetryTimer_Tick(object? sender, EventArgs e)
    {
        var scheduledSignature = GetScheduledMembershipSignature();
        if (!string.Equals(_scheduledMembershipSignature, scheduledSignature, StringComparison.Ordinal))
            RefreshDownloadPresentation();
        if (_downloadTelemetry is null) return;
        var sample = _downloadTelemetry.Sample(ActiveDownloadJob);
        var windowStart = sample.TimestampUtc - TimeSpan.FromMinutes(5);
        while (DownloadActivitySamples.Count > 0 && DownloadActivitySamples[0].TimestampUtc < windowStart)
            DownloadActivitySamples.RemoveAt(0);
        if (DownloadActivitySamples.Count == 300) DownloadActivitySamples.RemoveAt(0);
        DownloadActivitySamples.Add(sample);
        OnPropertyChanged(nameof(DownloadActivitySpeed));
        OnPropertyChanged(nameof(DownloadActivityPeak));
        OnPropertyChanged(nameof(DownloadActivityRead));
        OnPropertyChanged(nameof(DownloadActivityWrite));
        OnPropertyChanged(nameof(DownloadActivityDriveLabel));
        OnPropertyChanged(nameof(DownloadActivityEta));
    }

    private string GetScheduledMembershipSignature()
    {
        var now = DateTimeOffset.UtcNow;
        return string.Join('|', DownloadJobs
            .Where(job => (job.State is "Queued" or "Paused") && job.ScheduledForUtc is DateTimeOffset scheduled && scheduled > now)
            .OrderBy(job => job.ScheduledForUtc)
            .Select(job => job.Id));
    }

    private static string FormatTelemetryRate(double? value) => value is double rate
        ? $"{rate:0.##} MiB/s" : LocalizationService.Translate("No data");

    private static string FormatSpeed(double bytesPerSecond) =>
        $"{Math.Max(0, bytesPerSecond) / 1048576d:0.##} MiB/s";

    private static string FormatDuration(long seconds)
    {
        var duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : duration.TotalMinutes >= 1 ? $"{duration.Minutes} min {duration.Seconds} s" : $"{duration.Seconds} s";
    }
}

public sealed record DownloadPriorityRequest(string Id, DownloadPriority Priority);

public sealed class DownloadSetupRequestedEventArgs(Game game, GameCopy copy, string operation) : EventArgs
{
    public Game Game { get; } = game;
    public GameCopy Copy { get; } = copy;
    public string Operation { get; } = operation;
}

public sealed class DownloadScheduleRequestedEventArgs(string jobId) : EventArgs
{
    public string JobId { get; } = jobId;
}
