using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Connectivity;
using LaunchLess.Desktop.Services.Authentication;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private string? _lastSyncPresentationKey;
    private SyncCoordinatorStatus? _lastSyncCoordinatorStatus;

    private bool CanSyncAchievementProvider(string provider) => provider switch
    {
        "Steam" => _viewModel.IsSteamConnected && !_viewModel.SteamNeedsReconnect,
        "Epic" => _viewModel.IsEpicConnected && !_viewModel.EpicNeedsReconnect,
        "GOG" => _viewModel.IsGogConnected,
        "EA" => _viewModel.IsEaConnected,
        "Ubisoft" => _viewModel.IsUbisoftConnected,
        "RetroAchievements" => _viewModel.IsRetroAchievementsConnected,
        "GuildWars2" => _viewModel.IsGuildWars2Connected,
        _ => false
    };

    private Task<T> OnSyncDispatcherAsync<T>(Func<Task<T>> action) => Dispatcher.CheckAccess()
        ? action() : Dispatcher.InvokeAsync(action).Task.Unwrap();

    private async Task<int> SyncProviderLibraryAsync(string provider, CancellationToken ct)
    {
        var webProfilesRoot = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_store.DatabasePath))!, "WebProfiles");
        var reader = new SavedStoreSessionReader(() => new System.Windows.Interop.WindowInteropHelper(this).Handle, webProfilesRoot);
        try
        {
            int count;
            switch (provider)
            {
                case "Steam":
                    count = await _viewModel.SyncSteamInBackgroundAsync(ct);
                    break;
                case "Epic": count = await _viewModel.SyncEpicInBackgroundAsync(ct); break;
                case "Amazon": count = await _viewModel.SyncAmazonLibraryAsync(ct, restoreRemoved: false); break;
                case "GOG":
                    var account = await _store.GetStorefrontAccountAsync("GOG", ct)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar GOG para actualizar la biblioteca.");
                    var gogProfile = (await _storefrontSessions.GetAsync("GOG", ct)).ProfileId;
                    var snapshot = await reader.ReadGogAsync(account.AccountId, ct, gogProfile);
                    await _viewModel.ImportAccountLibraryAsync(snapshot, ct, throwOnFailure: true, restoreRemoved: false);
                    count = snapshot.Games.Count;
                    break;
                case "EA" or "Ubisoft" or "BattleNet":
                    var libraryAccount = await _store.GetStorefrontAccountAsync(provider, ct)
                        ?? throw new ProviderConnectionRequiredException($"Vuelve a conectar {provider} para actualizar la biblioteca.");
                    var library = await reader.ReadAccountLibraryAsync(provider, libraryAccount.AccountId, ct);
                    await _viewModel.ImportAccountLibraryAsync(library, ct, throwOnFailure: true, restoreRemoved: false);
                    count = library.Games.Count;
                    break;
                default: throw new InvalidOperationException("La tienda no tiene un conector de biblioteca.");
            }
            await _viewModel.RefreshConnectionCardsAsync(ct);
            var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
            card.HasOperationError = false;
            card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            return count;
        }
        catch (Exception error) when (provider is "GOG" or "EA" or "Ubisoft" or "BattleNet" && SyncFailureClassifier.Classify(error) == SyncFailureCategory.Authentication)
        {
            await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, CancellationToken.None);
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
            throw;
        }
    }

    private void SyncCoordinator_SyncFailed(string provider, SyncFailureCategory category)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var card = _viewModel.ConnectionCards.FirstOrDefault(item => item.Provider == provider);
            if (card is null) return;
            card.HasOperationError = true;
            card.OperationStatus = LocalizationService.Format("No se pudo completar la sincronización: {0}", $"{provider} · {category}");
        }));
    }

    private void SyncCoordinator_StatusChanged(SyncCoordinatorStatus status)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) UpdateSyncPresentation(status);
        else Dispatcher.BeginInvoke(new Action(() => UpdateSyncPresentation(status)));
    }

    private void UpdateSyncPresentation(SyncCoordinatorStatus status)
    {
        if (SyncPauseToggle is not null && SyncPauseToggle.IsChecked != status.IsManuallyPaused)
            SyncPauseToggle.IsChecked = status.IsManuallyPaused;
        var trayText = LocalizationService.Translate(status.Connectivity == ConnectivityState.Unavailable
            ? "Sin conexión; sincronización pendiente"
            : status.IsWaitingForNetwork
                ? "Conexión recuperada; esperando estabilidad"
                : status.IsInMaintenance
                    ? "Biblioteca en mantenimiento"
                    : status.HasPendingManualRequest
                            ? "Sincronización manual pendiente"
                            : status.IsRunning
                                ? "Sincronizando bibliotecas y logros"
                                : status.IsManuallyPaused ? "Sincronización automática pausada" : "Sincronización lista");
        if (status.IsRunning) trayText += $" ({status.Percentage}%)";
        _trayIcon.Text = $"LaunchLess · {trayText}";
        if (_controllerWindow is not null) _controllerWindow.SyncStatus = trayText;
        var presentationKey = status.Connectivity == ConnectivityState.Unavailable ? "offline"
            : status.IsWaitingForNetwork ? "reconnecting"
            : status.IsInMaintenance ? "maintenance"
            : status.IsRunning ? "running"
            : status.IsManuallyPaused ? "paused"
            : null;
        if (presentationKey != _lastSyncPresentationKey)
        {
            var message = presentationKey switch
            {
                "offline" => "Sin conexión. Las sincronizaciones pendientes se reanudarán cuando vuelva la red.",
                "reconnecting" => "Conexión recuperada. Esperando a que se estabilice antes de sincronizar.",
                "maintenance" => "Protegiendo la biblioteca durante una operación de mantenimiento…",
                "paused" when _lastSyncCoordinatorStatus?.IsRunning == true && status.FailedJobs > 0 =>
                    LocalizationService.Format("Sincronización terminada con {0} errores. Revisa Conexiones.", status.FailedJobs),
                "paused" => "La sincronización automática está pausada.",
                "running" => "Sincronizando bibliotecas y logros…",
                _ when _lastSyncCoordinatorStatus?.IsWaitingForNetwork == true => "Conexión estable. Se revisarán las tareas pendientes.",
                _ when _lastSyncPresentationKey == "paused" => "La sincronización automática se ha reanudado.",
                _ when _lastSyncPresentationKey == "running" => status.FailedJobs > 0
                    ? LocalizationService.Format("Sincronización terminada con {0} errores. Revisa Conexiones.", status.FailedJobs)
                    : "Sincronización completada.",
                _ => null
            };
            _lastSyncPresentationKey = presentationKey;
            if (message is not null) _viewModel.SetStatusMessage(message);
        }
        if (presentationKey == "running") _viewModel.SetStatusMessage(LocalizationService.Translate("Sincronizando bibliotecas y logros…") + $" ({status.Percentage}%)");
        _lastSyncCoordinatorStatus = status;
    }

    private async Task<IAsyncDisposable> EnterBackupMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        var maintenance = await _syncCoordinator.EnterMaintenanceAsync(cancellationToken);
        try
        {
            var library = await _libraryOperationGate.EnterAsync(cancellationToken);
            return new BackupMaintenanceLease(library, maintenance);
        }
        catch
        {
            await maintenance.DisposeAsync();
            throw;
        }
    }

    private sealed class BackupMaintenanceLease(IAsyncDisposable library, IAsyncDisposable maintenance) : IAsyncDisposable
    {
        private IAsyncDisposable? _library = library;
        private IAsyncDisposable? _maintenance = maintenance;

        public async ValueTask DisposeAsync()
        {
            var libraryLease = Interlocked.Exchange(ref _library, null);
            var maintenanceLease = Interlocked.Exchange(ref _maintenance, null);
            try
            {
                if (libraryLease is not null) await libraryLease.DisposeAsync();
            }
            finally
            {
                if (maintenanceLease is not null) await maintenanceLease.DisposeAsync();
            }
        }
    }
}
