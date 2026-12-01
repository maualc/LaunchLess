using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Connectivity;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using Microsoft.Win32;
using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;
using System.Globalization;
using System.Windows.Navigation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    internal async void SyncSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading || _viewModel.IsEpicBusy)
        {
            return;
        }

        var keyBox = FindDescendant<PasswordBox>(ConnectionsScroll);
        var card = _viewModel.ConnectionCards.First(item => item.Provider == "Steam");
        card.IsBusy = true;
        card.HasOperationError = false;
        card.OperationStatus = LocalizationService.Translate("Syncing the Steam library.");
        try
        {
            await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
            var imported = await _viewModel.SyncSteamLibraryAsync(keyBox?.Password ?? "", _viewModel.SteamProfileId.Trim(), _exitCancellation.Token,
                message => UpdateConnectionProgress(card, message));
            if (keyBox is not null) keyBox.Clear();
            if (_viewModel.IsSteamConnected) await _syncCoordinator.RecordManualLibrarySuccessAsync("Steam", imported);
            card.OperationStatus = LocalizationService.Translate("Syncing Steam achievements…");
            var achievements = await _viewModel.SyncAchievementsInBackgroundAsync("Steam", true, _exitCancellation.Token);
            await _syncCoordinator.RecordManualSyncSuccessAsync("achievements-weekly", "Steam", achievements,
                TimeSpan.FromDays(7), _exitCancellation.Token);
            card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games. Achievements updated for {1} games.", imported, achievements);
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            card.OperationStatus = LocalizationService.Translate(exception.Message);
            card.HasOperationError = true;
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    internal void RemoveImportedGames_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string provider })
        {
            var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
            if (card.CanRunAction) card.ConfirmRemoval = true;
        }
    }

    internal void CancelRemoveImportedGames_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string provider })
            _viewModel.ConnectionCards.First(item => item.Provider == provider).ConfirmRemoval = false;
    }

    internal async void ConfirmRemoveImportedGames_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (!card.CanRunAction) return;
        card.ConfirmRemoval = false;
        card.IsBusy = true;
        card.HasOperationError = false;
        try
        {
            await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
            card.OperationStatus = LocalizationService.Format("Removing imported games… {0}%", 0);
            var progress = new Progress<int>(value => card.OperationStatus = LocalizationService.Format("Removing imported games… {0}%", value));
            var count = await Task.Run(() => _store.RetireImportedProviderCopiesAsync(provider, _exitCancellation.Token, progress));
            await _viewModel.RefreshAsync(_exitCancellation.Token);
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
            card.OperationStatus = LocalizationService.Format("Removed {0} imported games from the library.", count);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { card.OperationStatus = LocalizationService.Translate(error.Message); card.HasOperationError = true; }
        finally { card.IsBusy = false; }
    }

    internal async void ConnectionPrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (!card.CanRunAction) return;
        card.IsBusy = true;
        card.HasOperationError = false;
        card.OperationStatus = LocalizationService.Translate(card.HasAccountLibraryCapability ? "Connecting…" : "Opening official client…");
        try
        {
            if (!card.HasAccountLibraryCapability && card.CanOpenClient)
            {
                await OpenOfficialStoreClientAsync(provider);
                card.OperationStatus = LocalizationService.Format("Opened the official {0} client.", card.Name);
            }
            else if (provider == "Steam" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                var count = await _viewModel.SyncSteamInBackgroundAsync(_exitCancellation.Token,
                    message => UpdateConnectionProgress(card, message), restoreRemoved: true);
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Steam", count, _exitCancellation.Token);
                card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            }
            else if (provider == "Epic" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                var epicCount = await _viewModel.SyncEpicAsync(_exitCancellation.Token, connectionProgress: message => UpdateConnectionProgress(card, message), restoreRemoved: true);
                if (epicCount is { } count)
                {
                    await _syncCoordinator.RecordManualLibrarySuccessAsync("Epic", count, _exitCancellation.Token);
                }
                if (epicCount is { } successfulCount && !_viewModel.EpicLastOperationFailed)
                    card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", successfulCount);
                else
                {
                    card.OperationStatus = _viewModel.EpicStatus;
                    card.HasOperationError = _viewModel.EpicLastOperationFailed;
                }
            }
            else if (provider == "BattleNet" && card.ActiveAccountId is not null)
            {
                try
                {
                    await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                    card.OperationStatus = LocalizationService.Format("Sincronizando la biblioteca de {0}…", card.Name);
                    var count = await SyncProviderLibraryAsync(provider, _exitCancellation.Token, restoreRemoved: true);
                    await _syncCoordinator.RecordManualLibrarySuccessAsync(provider, count, _exitCancellation.Token);
                }
                catch (ProviderConnectionRequiredException)
                {
                    var connected = await ConnectProviderAsync(provider, progress: message => UpdateConnectionProgress(card, message));
                    card.OperationStatus = connected ? LocalizationService.Translate("Connection completed.") : ReconnectMessage(card);
                    card.HasOperationError = !connected;
                }
            }
            else if (Services.AccountLibraries.StoreAccountLibraryReader.Supports(provider) && card.IsConnected)
            {
                await using var attempt = _storeAuthenticationCoordinator.TryBegin(provider, _exitCancellation.Token)
                    ?? throw new InvalidOperationException("Ya hay una conexión de esta tienda en curso.");
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(attempt.Token);
                var dialog = new StoreAccountWindow(provider, autoImport: true) { Owner = this };
                dialog.ProgressChanged += message => UpdateConnectionProgress(card, message);
                if (dialog.ShowDialog() == true && dialog.Result is { } snapshot)
                {
                    await _viewModel.ImportAccountLibraryAsync(snapshot, attempt.Token, throwOnFailure: true);
                    if (provider == "Ubisoft" && dialog.CapturedUbisoftSession is { } ubiSession)
                        await SaveUbisoftSessionAsync(ubiSession, attempt.Token);
                    await _syncCoordinator.RecordManualLibrarySuccessAsync(provider, snapshot.Games.Count, attempt.Token);
                    card.OperationStatus = LocalizationService.Translate("Library synchronized.");
                }
                else if (dialog.RequiresReauthentication)
                {
                    await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, _exitCancellation.Token);
                    card.OperationStatus = ReconnectMessage(card);
                    card.HasOperationError = true;
                }
                else card.OperationStatus = LocalizationService.Translate("Sync cancelled.");
            }
            else if (provider is "Xbox" or "Itch" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                card.OperationStatus = LocalizationService.Format("Sincronizando la biblioteca de {0}…", card.Name);
                var count = await SyncProviderLibraryAsync(provider, _exitCancellation.Token);
                await _syncCoordinator.RecordManualLibrarySuccessAsync(provider, count, _exitCancellation.Token);
                card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            }
            else if (provider == "Amazon" && card.IsConnected)
            {
                await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                card.OperationStatus = LocalizationService.Translate("Sincronizando la biblioteca de Amazon…");
                var count = await _viewModel.SyncAmazonLibraryAsync(_exitCancellation.Token);
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Amazon", count, _exitCancellation.Token);
                card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            }
            else
            {
                var connected = await ConnectProviderAsync(provider, progress: message => UpdateConnectionProgress(card, message));
                if (!connected && _viewModel.AccountLibraryNeedsReconnect(provider))
                {
                    card.OperationStatus = ReconnectMessage(card);
                    card.HasOperationError = true;
                }
                else if (!card.HasOperationError)
                    card.OperationStatus = LocalizationService.Translate(connected ? "Connection completed." : "Connection cancelled.");
            }
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            card.OperationStatus = LocalizationService.Translate(error.Message);
            card.HasOperationError = true;
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
        }
        finally { card.IsBusy = false; }
    }

    private static string ReconnectMessage(ConnectionCardViewModel card) => card.Provider == "GOG"
        ? LocalizationService.Translate("Reconnect to GOG to update this library.")
        : LocalizationService.Format("Reconnect to {0} to update this library.", card.Name);

    private void UpdateConnectionProgress(ConnectionCardViewModel card, string status)
    {
        if (!Services.AccountLibraries.StoreAccountLibraryReader.Supports(card.Provider))
        {
            card.OperationStatus = status;
            card.HasOperationError = false;
            return;
        }
        if (status.StartsWith("ImportProgress:", StringComparison.Ordinal)
            && int.TryParse(status.AsSpan("ImportProgress:".Length), out var progress))
            card.OperationStatus = card.Provider == "GOG"
                ? LocalizationService.Format("Importing the GOG library… {0}%", Math.Clamp(progress, 0, 100))
                : LocalizationService.Format("Importing the {0} library… {1}%", card.Name, Math.Clamp(progress, 0, 100));
        else if (status.StartsWith("ImportRejected:AuthenticationRequired|", StringComparison.Ordinal)
            || status == "ReauthenticationRequired")
        {
            if (card.Provider == "GOG") _viewModel.MarkGogReconnectRequired();
            card.OperationStatus = ReconnectMessage(card);
            card.HasOperationError = true;
        }
        else if (status.StartsWith("ImportRejected:", StringComparison.Ordinal) || status.StartsWith("ImportFailed|", StringComparison.Ordinal))
        {
            var separator = status.IndexOf('|');
            card.OperationStatus = separator >= 0 ? LocalizationService.Translate(status[(separator + 1)..]) : LocalizationService.Translate("La tienda no devolvió una biblioteca válida. Comprueba la sesión y vuelve a intentar; los juegos guardados se conservan.");
            card.HasOperationError = true;
        }
        else if (status is "ImportStarted" or "BrowserReady")
        {
        card.OperationStatus = LocalizationService.Translate("Connecting…");
            card.HasOperationError = false;
        }
        else if (status == "LibraryRead")
        {
            card.OperationStatus = LocalizationService.Translate("Library synchronized.");
            card.HasOperationError = false;
        }
        else if (status.StartsWith("ImportProgress:", StringComparison.Ordinal)) card.HasOperationError = false;
    }

    internal async void ConnectionDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (card.IsBusy) return;
        card.IsBusy = true;
        card.HasOperationError = false;
        try
        {
            await DisconnectStorefrontAccountAsync(provider);
            card.OperationStatus = LocalizationService.Format("Disconnected from {0}. Your imported games are kept.", provider);
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (Exception error) { card.OperationStatus = LocalizationService.Translate(error.Message); card.HasOperationError = true; }
        finally { card.IsBusy = false; }
    }

    internal async void ConnectGogDownloads_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(ConnectGogDownloadsInteractivelyAsync, "Connections", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async void ChangeConnectionAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
        if (card.IsBusy) return;
        card.IsBusy = true;
        card.HasOperationError = false;
        card.OperationStatus = LocalizationService.Translate("Connecting…");
        try
        {
            var changed = await ConnectProviderAsync(provider, changeAccount: true,
                progress: message => UpdateConnectionProgress(card, message));
            if (!changed && _viewModel.AccountLibraryNeedsReconnect(provider))
            {
                card.OperationStatus = ReconnectMessage(card);
                card.HasOperationError = true;
            }
            else if (!card.HasOperationError)
                card.OperationStatus = LocalizationService.Translate(changed ? "Connection completed." : "Connection cancelled.");
            await _viewModel.RefreshConnectionCardsAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            card.OperationStatus = LocalizationService.Translate(error.Message);
            card.HasOperationError = true;
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
        }
        finally { card.IsBusy = false; }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    internal void ConnectionsScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateConnectionCardLayout();
    }

    internal void ConnectionsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ConnectionsScroll) && e.ViewportWidthChange != 0)
            UpdateConnectionCardLayout();
    }

    private void UpdateConnectionCardLayout()
    {
        var viewportWidth = ConnectionsScroll.ViewportWidth > 0
            ? ConnectionsScroll.ViewportWidth
            : ConnectionsScroll.ActualWidth;
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0) return;

        var available = Math.Min(MaxConnectionContentWidth, viewportWidth);
        var columns = available >= TwoColumnConnectionBreakpoint ? 2 : 1;
        var cardMargin = (Thickness)FindResource("ConnectionCardMargin");
        var horizontalMargins = cardMargin.Left + cardMargin.Right;
        var cardWidth = (available - horizontalMargins * columns) / columns;
        _viewModel.ConnectionToolColumns = columns;
        _viewModel.ConnectionCardWidth = Math.Max(260, cardWidth);
    }

    internal void OpenSteamKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    internal void CancelAchievementQueue_Click(object sender, RoutedEventArgs e) => _viewModel.CancelAchievementQueue();

    internal async void ConnectRetroAchievements_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _viewModel.ConnectRetroAchievementsAsync(RetroAchievementsUserNameInput.Text, RetroAchievementsApiKeyInput.Password))
            {
                RetroAchievementsApiKeyInput.Clear();
                RetroAchievementsUserNameInput.Text = _viewModel.RetroAchievementsUserName;
            }
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }
    internal void OpenRetroAchievementsKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch { _viewModel.SetStatusMessage("No se pudo abrir el panel de claves de RetroAchievements. Abre retroachievements.org e inicia sesión."); }
        e.Handled = true;
    }

    private bool _romScanInProgress;

    internal async void OpenEmulationManager_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (!_romScanInProgress) await ShowEmulationManagerAsync();
        }, "Emulation", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private async Task ShowEmulationManagerAsync()
    {
        var dialog = new EmulationManagerWindow(_store, _viewModel.EmulatorDetector, _viewModel.RomScanner,
            syncRetroAchievementsAsync: _viewModel.IsRetroAchievementsConnected
                ? ct => _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct)
                : null)
        { Owner = this };
        dialog.ShowDialog();
        if (dialog.LibraryChanged)
        {
            await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            await _viewModel.ReloadSelectedAchievementCacheAsync();
        }
    }

    internal async void ScanRomFolders_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_romScanInProgress) return;
            _romScanInProgress = true;
            try
            {
                var ct = _exitCancellation.Token;
                var folders = await _store.GetRomScanFoldersAsync(ct);
                if (!folders.Any(folder => folder.IsEnabled))
                {
                    await ShowEmulationManagerAsync();
                    return;
                }
                var progress = new Progress<string>(_viewModel.SetStatusMessage);
                var report = await Task.Run(() => _viewModel.RomScanner.ScanAndImportAllEnabledFoldersAsync(
                    refreshRaIndex: false, progress, ct), ct);
                if (_viewModel.IsRetroAchievementsConnected && report.RaLinked > 0)
                    await _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct);
                await _viewModel.RefreshAsync(ct, preserveGallery: true);
                await _viewModel.ReloadSelectedAchievementCacheAsync();
                _viewModel.SetStatusMessage(LocalizationService.Format(
                    "Escaneo de ROMs completado: {0} añadidas · {1} actualizadas · {2} reubicadas · {3} enlazadas con RetroAchievements.",
                    report.Added, report.Updated, report.Relocated, report.RaLinked));
            }
            finally { _romScanInProgress = false; }
        }, "RomScan", _viewModel.SetStatusMessage, _exitCancellation.Token);
}
