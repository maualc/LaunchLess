using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Connectivity;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private Forms.ToolStripMenuItem? _syncStatusMenuItem;
    private Forms.ToolStripMenuItem? _cancelPendingSyncMenuItem;
    private string? _lastSyncPresentationKey;
    private SyncCoordinatorStatus? _lastSyncCoordinatorStatus;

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
        if (_syncPauseMenuItem is { } pauseMenu)
        {
            pauseMenu.Checked = status.IsManuallyPaused;
            pauseMenu.Text = LocalizationService.Translate(status.IsManuallyPaused ? "Reanudar sincronización automática" : "Pausar sincronización automática");
        }
        if (_cancelPendingSyncMenuItem is { } cancelMenu)
            cancelMenu.Enabled = status.HasPendingManualRequest;

        var trayText = LocalizationService.Translate(status.Connectivity == ConnectivityState.Unavailable
            ? "Sin conexión; sincronización pendiente"
            : status.IsWaitingForNetwork
                ? "Conexión recuperada; esperando estabilidad"
                : status.IsInMaintenance
                    ? "Biblioteca en mantenimiento"
                    : status.IsManuallyPaused
                        ? "Sincronización automática pausada"
                        : status.HasPendingManualRequest
                            ? "Sincronización manual pendiente"
                            : status.IsRunning
                                ? "Sincronizando bibliotecas y logros"
                                : "Sincronización lista");
        if (status.IsRunning) trayText += $" ({status.Percentage}%)";
        _trayIcon.Text = $"LauncherLess · {trayText}";
        if (_controllerWindow is not null) _controllerWindow.SyncStatus = trayText;
        if (_syncStatusMenuItem is { } statusMenu) statusMenu.Text = trayText;

        var presentationKey = status.Connectivity == ConnectivityState.Unavailable ? "offline"
            : status.IsWaitingForNetwork ? "reconnecting"
            : status.IsInMaintenance ? "maintenance"
            : status.IsManuallyPaused ? "paused"
            : status.IsRunning ? "running"
            : null;
        if (presentationKey != _lastSyncPresentationKey)
        {
            var message = presentationKey switch
            {
                "offline" => "Sin conexión. Las sincronizaciones pendientes se reanudarán cuando vuelva la red.",
                "reconnecting" => "Conexión recuperada. Esperando a que se estabilice antes de sincronizar.",
                "maintenance" => "Protegiendo la biblioteca durante una operación de mantenimiento…",
                "paused" => "La sincronización automática está pausada.",
                "running" => "Sincronizando bibliotecas y logros…",
                _ when _lastSyncCoordinatorStatus?.IsWaitingForNetwork == true => "Conexión estable. Se revisarán las tareas pendientes.",
                _ when _lastSyncPresentationKey == "paused" => "La sincronización automática se ha reanudado.",
                _ when _lastSyncPresentationKey == "running" => "",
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
