using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Downloads;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private DownloadQueueManager _downloads = null!;
    private GameInstallService _gameActions = null!;
    private bool _isGogDownloadConnected;
    private string _downloadStatus = "La cola está lista para instalar juegos de Epic y GOG.";
    private bool _isDownloadQueuePaused;
    private string _downloadRateLimitInput = "0";

    private void InitializeDownloadCommands()
    {
        _downloads = new DownloadQueueManager(_store, _epicSessions, _launcher);
        _downloads.JobChanged += Downloads_JobChanged;
        _downloads.JobRemoved += Downloads_JobRemoved;
        _downloads.QueueSettingsChanged += Downloads_QueueSettingsChanged;
        _gameActions = new GameInstallService(downloads: _downloads);
        QueueSelectedDownloadCommand = new RelayCommand(() => RequestDownloadSelected(), CanQueueSelectedDownload);
        RepairSelectedDownloadCommand = new RelayCommand(() => RequestDownloadSelected("Repair"), CanRepairSelectedDownload);
        ConnectGogDownloadCommand = new RelayCommand(() => GogAuthenticationRequested?.Invoke(this, EventArgs.Empty));
        DisconnectGogDownloadCommand = new RelayCommand(() => _ = RunDownloadActionAsync(DisconnectGogDownloadsAsync));
        PauseDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.PauseAsync(id)));
        ResumeDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.ResumeAsync(id)));
        CancelDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.CancelAsync(id)));
        RetryDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.RetryAsync(id)));
        RemoveDownloadCommand = new RelayCommand<string>(id => _ = RunDownloadActionAsync(() => _downloads.RemoveFromHistoryAsync(id, false)));
        RemoveDownloadFilesCommand = new RelayCommand<string>(ConfirmRemoveDownloadFiles);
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
    }

    public DownloadQueueManager Downloads => _downloads;
    public GameInstallCapability GetCopyActionCapability(GameCopy copy) => _gameActions.GetActionCapability(copy);
    private bool CanLaunchSelectedAction() => SelectedGame is not null && SelectedGameCopy is { } copy
        && _gameActions.GetActionCapability(copy).Available;
    public ObservableCollection<DownloadJob> DownloadJobs { get; } = [];
    public IReadOnlyList<DownloadPriorityOption> DownloadPriorityOptions => new[]
    {
        new DownloadPriorityOption(DownloadPriority.High, LocalizationService.Translate("High priority")),
        new DownloadPriorityOption(DownloadPriority.Normal, LocalizationService.Translate("Normal priority")),
        new DownloadPriorityOption(DownloadPriority.Low, LocalizationService.Translate("Low priority"))
    };
    public RelayCommand QueueSelectedDownloadCommand { get; private set; } = null!;
    public RelayCommand RepairSelectedDownloadCommand { get; private set; } = null!;
    public RelayCommand ConnectGogDownloadCommand { get; private set; } = null!;
    public RelayCommand DisconnectGogDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> PauseDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> ResumeDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> CancelDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RetryDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RemoveDownloadCommand { get; private set; } = null!;
    public RelayCommand<string> RemoveDownloadFilesCommand { get; private set; } = null!;
    public RelayCommand ToggleDownloadQueuePauseCommand { get; private set; } = null!;
    public RelayCommand ApplyDownloadRateLimitCommand { get; private set; } = null!;
    public RelayCommand<string> SetDownloadRateLimitPresetCommand { get; private set; } = null!;
    public RelayCommand<DownloadPriorityRequest> SetDownloadPriorityCommand { get; private set; } = null!;
    public RelayCommand<string> DownloadNextCommand { get; private set; } = null!;
    public RelayCommand<string> MoveDownloadUpCommand { get; private set; } = null!;
    public RelayCommand<string> MoveDownloadDownCommand { get; private set; } = null!;
    public RelayCommand<DownloadJob> ShowDownloadFailureDetailsCommand { get; private set; } = null!;
    public bool IsGogDownloadConnected { get => _isGogDownloadConnected; private set { if (_isGogDownloadConnected == value) return; _isGogDownloadConnected = value; OnPropertyChanged(); OnPropertyChanged(nameof(GogDownloadButtonLabel)); } }
    public string GogDownloadButtonLabel => LocalizationService.Translate(IsGogDownloadConnected ? "Cambiar cuenta GOG" : "Conectar cuenta GOG");
    public string GogDisconnectButtonLabel => LocalizationService.Translate("Disconnect download access");
    public string DownloadStatus { get => LocalizationService.Translate(_downloadStatus); private set { _downloadStatus = value; OnPropertyChanged(); } }
    public bool IsDownloadQueuePaused { get => _isDownloadQueuePaused; private set { if (_isDownloadQueuePaused == value) return; _isDownloadQueuePaused = value; OnPropertyChanged(); OnPropertyChanged(nameof(DownloadQueuePauseLabel)); } }
    public string DownloadQueuePauseLabel => LocalizationService.Translate(IsDownloadQueuePaused ? "Resume queue" : "Pause queue");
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
            var queued = DownloadJobs.Count(job => job.State is "Queued" or "Paused");
            var attention = DownloadJobs.Count(job => job.State is "Failed" or "NeedsAccount" or "NeedsReview" or "SetupPending");
            return LocalizationService.Format("{0} active · {1} queued · {2} need attention", active, queued, attention);
        }
    }
    public event EventHandler<DownloadSetupRequestedEventArgs>? DownloadSetupRequested;
    public event EventHandler? GogAuthenticationRequested;

    public async Task InitializeDownloadsAsync(CancellationToken ct = default)
    {
        await _downloads.InitializeAsync(ct);
        DownloadJobs.Clear();
        foreach (var job in _downloads.Jobs) DownloadJobs.Add(job);
        SortDownloadJobs();
        IsGogDownloadConnected = await _downloads.HasGogCredentialsAsync(ct);
        Downloads_QueueSettingsChanged();
    }

    public async Task StopDownloadsForLibraryMaintenanceAsync()
    {
        _downloads.JobChanged -= Downloads_JobChanged;
        _downloads.JobRemoved -= Downloads_JobRemoved;
        _downloads.QueueSettingsChanged -= Downloads_QueueSettingsChanged;
        await _downloads.DisposeAsync();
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
    }

    public Task InvalidateEpicSessionAfterLibraryReplaceAsync(CancellationToken ct = default) => _epicSessions.InvalidateAsync(ct);

    public async Task EnqueueDownloadAsync(GameCopy copy, string title, string root, string language, string operation,
        DownloadSizeEstimate? estimate = null, CancellationToken ct = default, DownloadPriority priority = DownloadPriority.Normal)
    {
        var job = await _downloads.EnqueueAsync(copy, title, root, language, operation, estimate, ct, priority);
        SelectedPageIndex = 6;
        DownloadStatus = LocalizationService.Format("Added {0} to the download queue.", title);
        if (!DownloadJobs.Any(existing => existing.Id == job.Id)) DownloadJobs.Add(job);
        SortDownloadJobs();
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

    public Task<DownloadSizeEstimate> EstimateDownloadSizeAsync(GameCopy copy, string language, CancellationToken ct = default) =>
        _downloads.EstimateDownloadSizeAsync(copy, language, ct);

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
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(new Action(Apply));
    }

    public Task SetDownloadPriorityAsync(string id, DownloadPriority priority) => _downloads.SetPriorityAsync(id, priority);

    private void ShowDownloadFailureDetails(DownloadJob? job)
    {
        if (job is null || !job.HasFailureDetails || Application.Current?.MainWindow is not { } owner) return;
        MessageBox.Show(owner, job.SafeFailureDiagnostic, LocalizationService.Translate("Download details"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public void RequestDownload(Game game, GameCopy copy, string operation = "Install") =>
        DownloadSetupRequested?.Invoke(this, new DownloadSetupRequestedEventArgs(game, copy, operation));

    public async Task LaunchManagedCopyAsync(Game game, GameCopy copy, CancellationToken ct = default)
    {
        await _launcher.LaunchManagedAsync(copy, reservationId => _downloads.LaunchAsync(game, copy, ct, reservationId));
        await RefreshAsync(ct);
    }

    public Task UninstallManagedCopyAsync(GameCopy copy, CancellationToken ct = default) => _downloads.UninstallAsync(copy, ct);

    private bool CanQueueSelectedDownload() => SelectedGameCopy is { Store: "Epic" or "GOG" } copy
        && (!copy.IsInstalled || copy.InstallBackend == (copy.Store == "Epic" ? "Legendary" : "Gogdl"));
    private bool CanRepairSelectedDownload() => SelectedGameCopy is { Store: "Epic" or "GOG", IsInstalled: true } copy
        && copy.InstallBackend == (copy.Store == "Epic" ? "Legendary" : "Gogdl");

    private void RequestDownloadSelected(string? operation = null)
    {
        if (SelectedGame is not { } game || SelectedGameCopy is not { } copy) return;
        if (copy.Store is not ("Epic" or "GOG")) { DownloadStatus = "Selecciona una copia de Epic o GOG."; return; }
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
        if (MessageBox.Show(owner,
            LocalizationService.Translate("Se eliminarán los archivos parciales de esta carpeta") + "\n\n" + job.InstallPath,
            LocalizationService.Translate("Eliminar archivos parciales"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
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
        void Apply()
        {
            var existing = DownloadJobs.FirstOrDefault(candidate => candidate.Id == job.Id);
            if (existing is null) DownloadJobs.Add(job);
            else if (!ReferenceEquals(existing, job)) DownloadJobs[DownloadJobs.IndexOf(existing)] = job;
            SortDownloadJobs();
            OnPropertyChanged(nameof(DownloadJobs));
            OnPropertyChanged(nameof(DownloadQueueSummary));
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
}

public sealed record DownloadPriorityRequest(string Id, DownloadPriority Priority);

public sealed class DownloadSetupRequestedEventArgs(Game game, GameCopy copy, string operation) : EventArgs
{
    public Game Game { get; } = game;
    public GameCopy Copy { get; } = copy;
    public string Operation { get; } = operation;
}
