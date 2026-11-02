using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Downloads;
using System.Collections.ObjectModel;
using System.Windows;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private DownloadQueueManager _downloads = null!;
    private GameInstallService _gameActions = null!;
    private bool _isGogDownloadConnected;
    private string _downloadStatus = "La cola está lista para instalar juegos de Epic y GOG.";

    private void InitializeDownloadCommands()
    {
        _downloads = new DownloadQueueManager(_store, _epicSessions, _launcher);
        _downloads.JobChanged += Downloads_JobChanged;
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
    }

    public DownloadQueueManager Downloads => _downloads;
    public GameInstallCapability GetCopyActionCapability(GameCopy copy) => _gameActions.GetActionCapability(copy);
    private bool CanLaunchSelectedAction() => SelectedGame is not null && SelectedGameCopy is { } copy
        && _gameActions.GetActionCapability(copy).Available;
    public ObservableCollection<DownloadJob> DownloadJobs { get; } = [];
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
    public bool IsGogDownloadConnected { get => _isGogDownloadConnected; private set { if (_isGogDownloadConnected == value) return; _isGogDownloadConnected = value; OnPropertyChanged(); OnPropertyChanged(nameof(GogDownloadButtonLabel)); } }
    public string GogDownloadButtonLabel => LocalizationService.Translate(IsGogDownloadConnected ? "Cambiar cuenta GOG" : "Conectar cuenta GOG");
    public string GogDisconnectButtonLabel => LocalizationService.Translate("Disconnect download access");
    public string DownloadStatus { get => LocalizationService.Translate(_downloadStatus); private set { _downloadStatus = value; OnPropertyChanged(); } }
    public event EventHandler<DownloadSetupRequestedEventArgs>? DownloadSetupRequested;
    public event EventHandler? GogAuthenticationRequested;

    public async Task InitializeDownloadsAsync(CancellationToken ct = default)
    {
        await _downloads.InitializeAsync(ct);
        DownloadJobs.Clear();
        foreach (var job in _downloads.Jobs) DownloadJobs.Add(job);
        IsGogDownloadConnected = await _downloads.HasGogCredentialsAsync(ct);
    }

    public async Task StopDownloadsForLibraryMaintenanceAsync()
    {
        _downloads.JobChanged -= Downloads_JobChanged;
        await _downloads.DisposeAsync();
    }

    public async Task RestartDownloadsAfterLibraryMaintenanceAsync(CancellationToken ct = default)
    {
        _downloads = new DownloadQueueManager(_store, _epicSessions, _launcher);
        _downloads.JobChanged += Downloads_JobChanged;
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

    public async Task EnqueueDownloadAsync(GameCopy copy, string title, string root, string language, string operation, DownloadSizeEstimate? estimate = null, CancellationToken ct = default)
    {
        var job = await _downloads.EnqueueAsync(copy, title, root, language, operation, estimate, ct);
        SelectedPageIndex = 6;
        DownloadStatus = LocalizationService.Format("Se ha añadido {0} a la cola.", title);
        if (!DownloadJobs.Any(existing => existing.Id == job.Id)) DownloadJobs.Add(job);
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

    private void Downloads_JobChanged(DownloadJob job)
    {
        void Apply()
        {
            var existing = DownloadJobs.FirstOrDefault(candidate => candidate.Id == job.Id);
            if (job.State == "Removed") { if (existing is not null) DownloadJobs.Remove(existing); return; }
            if (existing is null) DownloadJobs.Add(job);
            else if (!ReferenceEquals(existing, job)) DownloadJobs[DownloadJobs.IndexOf(existing)] = job;
            OnPropertyChanged(nameof(DownloadJobs));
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
}

public sealed class DownloadSetupRequestedEventArgs(Game game, GameCopy copy, string operation) : EventArgs
{
    public Game Game { get; } = game;
    public GameCopy Copy { get; } = copy;
    public string Operation { get; } = operation;
}
