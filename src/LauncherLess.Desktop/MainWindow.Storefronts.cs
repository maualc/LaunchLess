using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Storefronts;
using System.Windows;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private StorefrontSessionManager _storefrontSessions = null!;
    private StorefrontBrowserView _storefrontView = null!;

    private void InitializeStorefronts()
    {
        _storefrontSessions = new(_store);
        _viewModel.ProviderSessionCanSynchronize = _storefrontSessions.CanSynchronize;
        _storefrontSessions.Changed += provider => _viewModel.NotifyStorefrontSessionChanged(provider);
        _storefrontView = new(_store, _storefrontSessions, new(_steamApi, _viewModel.EpicApi),
            ActivateStorefrontAccountAsync, DisconnectStorefrontAccountAsync, SyncStorefrontAccountAsync);
        _storefrontView.ReturnToOffers += () =>
        {
            if (_controllerWindow is { } controller) controller.ReturnToStorefrontOffers();
            else _viewModel.NavigateCommand.Execute(4);
        };
        DesktopStorefrontHost.Children.Add(_storefrontView);
    }

    private async Task OpenStorefrontAsync(string provider, Uri? destination = null, bool signIn = false)
    {
        if (_controllerWindow is { } controller) await controller.OpenStorefrontAsync(provider, destination, signIn);
        else
        {
            _viewModel.NavigateCommand.Execute(5);
            await _storefrontView.OpenAsync(provider, destination, signIn);
            _storefrontView.ActivatePresentation();
        }
    }

    private async void OpenStorefronts_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenStorefrontAsync(_storefrontView.SelectedProvider); }
        catch { _viewModel.SetStatusMessage("No se pudieron abrir las tiendas. Comprueba WebView2 y vuelve a intentarlo."); }
    }

    private async void ConnectEpicWithCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new EpicAuthenticationWindow(_viewModel.EpicApi, _exitCancellation.Token) { Owner = this };
            if (dialog.ShowDialog() != true || dialog.AuthenticationResult is not { } result) return;
            await ActivateStorefrontAccountAsync(new() { Provider = "Epic", AccountId = result.Session.AccountId, DisplayName = result.Session.DisplayName, Epic = result });
            await _storefrontSessions.RequireVerificationAsync("Epic", _exitCancellation.Token);
            await OpenStorefrontAsync("Epic");
            _viewModel.SetStatusMessage("La cuenta del código se guardó. Valida la sesión web de la misma cuenta en Tiendas para habilitar la sincronización.");
        }
        catch { _viewModel.SetStatusMessage("No se pudo completar el acceso de Epic con código. La conexión anterior se conserva."); }
    }

    private async Task ActivateStorefrontAccountAsync(StorefrontValidation validation)
    {
        await using var attempt = _storeAuthenticationCoordinator.TryBegin(validation.Provider, _exitCancellation.Token)
            ?? throw new InvalidOperationException("Ya hay una conexión de esta tienda en curso.");
        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(attempt.Token);
        var previous = await _store.CaptureStorefrontConnectionAsync(validation.Provider, attempt.Token);
        try
        {
            if (validation.Steam is { } steam)
            {
                var report = await _viewModel.ActivateSteamWebSessionAsync(steam, attempt.Token);
                var total = await _viewModel.CompleteSteamWebImportAsync(report, attempt.Token);
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Steam", total, attempt.Token);
            }
            else if (validation.Epic is { } epic)
            {
                await _viewModel.ActivateEpicSessionAsync(epic, attempt.Token);
                if (await _viewModel.SyncEpicAsync(attempt.Token, epic.Items) is not { } total)
                    throw new InvalidOperationException("La cuenta se guardó, pero la biblioteca Epic no se pudo actualizar. Reintenta la activación.");
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Epic", total, attempt.Token);
            }
            else if (validation.Gog is { } gog) await _viewModel.ImportAccountLibraryAsync(gog, attempt.Token, throwOnFailure: true);
        }
        catch
        {
            await _store.RestoreStorefrontConnectionAsync(previous, CancellationToken.None);
            await _viewModel.ReloadStorefrontConnectionAsync(validation.Provider);
            throw;
        }
        // Sync completion can navigate to the library; keep the reviewed account visible until binding succeeds.
        if (_controllerWindow is null) _viewModel.NavigateCommand.Execute(5);
    }

    private async Task DisconnectStorefrontAccountAsync(string provider)
    {
        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
        if (provider == "Steam") await _viewModel.DisconnectSteamAsync(_exitCancellation.Token);
        else if (provider == "Epic") await _viewModel.DisconnectEpicAsync();
        else { await _store.DisconnectGogAccountAsync(_exitCancellation.Token); await _viewModel.ReloadStorefrontConnectionAsync(provider); }
    }

    private async Task SyncStorefrontAccountAsync(string provider)
    {
        if (!_storefrontSessions.CanSynchronize(provider)) throw new InvalidOperationException("Valida la sesión web antes de sincronizar.");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token, _storefrontSessions.SynchronizationToken(provider));
        var ct = cancellation.Token;
        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
        if (provider == "Steam")
        {
            var total = await _viewModel.SyncSteamInBackgroundAsync(ct);
            await _syncCoordinator.RecordManualLibrarySuccessAsync(provider, total, ct);
        }
        else if (provider == "Epic")
        {
            var total = await _viewModel.SyncEpicInBackgroundAsync(ct);
            await _syncCoordinator.RecordManualLibrarySuccessAsync(provider, total, ct);
        }
        else await _viewModel.ImportAccountLibraryAsync(await _storefrontView.ReadGogSnapshotAsync(), ct, throwOnFailure: true);
    }

    private async Task<int> WithStorefrontSessionAsync(string provider, Func<CancellationToken, Task<int>> operation, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _storefrontSessions.SynchronizationToken(provider));
        return await operation(linked.Token);
    }
}
