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
        _storefrontView = new(_storefrontSessions);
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

    private bool _connectingAccount;

    private async Task ConnectProviderAsync(string provider, bool manualCode = false)
    {
        if (_connectingAccount) return;
        _connectingAccount = true;
        try
        {
            StorefrontValidation? validation = null;
            if (provider == "Steam")
            {
                var dialog = new SteamAuthenticationWindow(_steamApi, _exitCancellation.Token) { Owner = this };
                if (dialog.ShowDialog() == true && dialog.VerifiedSession is { } steam)
                    validation = new() { Provider = provider, AccountId = steam.Candidate.AccountId, DisplayName = steam.Candidate.DisplayName, Steam = steam };
            }
            else if (provider == "Epic")
            {
                var dialog = new EpicAuthenticationWindow(_viewModel.EpicApi, _exitCancellation.Token, manualCode: manualCode) { Owner = this };
                if (dialog.ShowDialog() == true && dialog.AuthenticationResult is { } epic)
                    validation = new() { Provider = provider, AccountId = epic.Session.AccountId, DisplayName = epic.Session.DisplayName, Epic = epic };
            }
            else if (provider == "GOG")
            {
                var dialog = new StoreAccountWindow(provider) { Owner = this };
                if (dialog.ShowDialog() == true && dialog.Result is { } gog)
                    validation = new() { Provider = provider, AccountId = gog.AccountId, DisplayName = gog.DisplayName, Gog = gog };
            }
            if (validation is not null) await ActivateStorefrontAccountAsync(validation);
        }
        finally { _connectingAccount = false; }
    }

    private async void ConnectEpicWithCode_Click(object sender, RoutedEventArgs e)
    {
        try { await ConnectProviderAsync("Epic", manualCode: true); }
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
        _viewModel.NavigateCommand.Execute(3);
    }

    private async Task DisconnectStorefrontAccountAsync(string provider)
    {
        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
        if (provider == "Steam") await _viewModel.DisconnectSteamAsync(_exitCancellation.Token);
        else if (provider == "Epic") await _viewModel.DisconnectEpicAsync();
        else { await _store.DisconnectGogAccountAsync(_exitCancellation.Token); await _viewModel.ReloadStorefrontConnectionAsync(provider); }
    }

}
