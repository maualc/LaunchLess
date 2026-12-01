using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;
using LaunchLess.Desktop.Views;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private DesktopEmulationView _desktopEmulationView = null!;
    private TabItem? _desktopEmulationTab;
    private int _emulationRefreshGeneration;
    private bool _romScanInProgress;

    private void InitializeDesktopEmulation()
    {
        _desktopEmulationTab = new TabItem();
        MainPages.Items.Add(_desktopEmulationTab);
        _viewModel.PropertyChanged += DesktopEmulationLibraryChanged;
    }

    private void DesktopEmulationLibraryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.AllLibraryGames) && _desktopEmulationTab?.IsSelected == true)
            _ = RefreshDesktopEmulationOverviewAsync();
    }

    private Task RefreshDesktopEmulationOverviewAsync()
    {
        if (_desktopEmulationView is null)
        {
            _desktopEmulationView = new DesktopEmulationView();
            _desktopEmulationTab!.Content = _desktopEmulationView;
        }

        var generation = ++_emulationRefreshGeneration;
        var ct = _exitCancellation.Token;
        return AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var snapshot = await Task.Run(async () =>
            {
                var profiles = await _store.GetEmulatorProfilesAsync(ct);
                var folders = await _store.GetRomScanFoldersAsync(ct);
                var metadata = await _store.GetAllRomCopyMetadataAsync(ct);
                return (profiles, folders, metadata);
            }, ct);
            if (ct.IsCancellationRequested || generation != _emulationRefreshGeneration) return;
            _desktopEmulationView.UpdateOverview(_viewModel.AllLibraryGames, snapshot.profiles, snapshot.folders, snapshot.metadata);
            if (!_romScanInProgress) _desktopEmulationView.SetStatus(null);
        }, "EmulationOverview", message =>
        {
            if (generation == _emulationRefreshGeneration && !_romScanInProgress) SetDesktopEmulationStatus(message);
        }, ct);
    }

    internal Task OpenDesktopEmulationManagerAsync(bool showEmulators = false, long? profileId = null, long? folderId = null) =>
        AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (!_romScanInProgress) await ShowEmulationManagerAsync(showEmulators, profileId, folderId);
        }, "Emulation", SetDesktopEmulationStatus, _exitCancellation.Token);

    private async Task ShowEmulationManagerAsync(bool showEmulators = false, long? profileId = null, long? folderId = null)
    {
        var dialog = new EmulationManagerWindow(_store, _viewModel.EmulatorDetector, _viewModel.RomScanner,
            syncRetroAchievementsAsync: _viewModel.IsRetroAchievementsConnected
                ? ct => _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct)
                : null,
            showEmulators, profileId, folderId)
        { Owner = this };
        dialog.ShowDialog();
        if (dialog.LibraryChanged)
        {
            await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            await _viewModel.ReloadSelectedAchievementCacheAsync();
        }
        await RefreshDesktopEmulationOverviewAsync();
    }

    internal async Task ScanDesktopRomFoldersAsync()
    {
        if (_romScanInProgress) return;
        _romScanInProgress = true;
        _desktopEmulationView.SetScanning(true);
        try
        {
            await AppDiagnosticsLog.RunSafelyAsync(async () =>
            {
                var ct = _exitCancellation.Token;
                var folders = await _store.GetRomScanFoldersAsync(ct);
                if (!folders.Any(folder => folder.IsEnabled))
                {
                    await ShowEmulationManagerAsync();
                    return;
                }

                SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationScanning"));
                var progress = new Progress<string>(SetDesktopEmulationStatus);
                var report = await Task.Run(() => _viewModel.RomScanner.ScanAndImportAllEnabledFoldersAsync(
                    refreshRaIndex: false, progress, ct), ct);
                if (_viewModel.IsRetroAchievementsConnected && report.RaLinked > 0)
                    await _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct);
                await _viewModel.RefreshAsync(ct, preserveGallery: true);
                await _viewModel.ReloadSelectedAchievementCacheAsync();
                await RefreshDesktopEmulationOverviewAsync();
                SetDesktopEmulationStatus(LocalizationService.Format(
                    "Escaneo de ROMs completado: {0} añadidas · {1} actualizadas · {2} reubicadas · {3} enlazadas con RetroAchievements.",
                    report.Added, report.Updated, report.Relocated, report.RaLinked));
            }, "RomScan", SetDesktopEmulationStatus, _exitCancellation.Token);
        }
        finally
        {
            _romScanInProgress = false;
            _desktopEmulationView.SetScanning(false);
        }
    }

    internal void OpenDesktopRom(long gameId, long copyId)
    {
        if (_viewModel.FindLibraryGame(gameId) is not { IsHidden: false } game
            || game.Copies.FirstOrDefault(copy => copy.Id == copyId && !copy.IsRetired) is not { } rom)
            return;

        _viewModel.SelectLibraryGameCommand.Execute(game);
        _viewModel.SelectedGameCopy = rom;
    }

    private void SetDesktopEmulationStatus(string message)
    {
        _desktopEmulationView.SetStatus(message);
        _viewModel.SetStatusMessage(message);
    }

    internal async void ConnectRetroAchievements_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _viewModel.ConnectRetroAchievementsAsync(_desktopEmulationView.RetroAchievementsUserNameInput.Text,
                _desktopEmulationView.RetroAchievementsApiKeyInput.Password))
            {
                _desktopEmulationView.RetroAchievementsApiKeyInput.Clear();
                _desktopEmulationView.RetroAchievementsUserNameInput.SetCurrentValue(TextBox.TextProperty, _viewModel.RetroAchievementsUserName);
            }
        }
        catch (Exception error) { SetDesktopEmulationStatus(LocalizationService.Translate(error.Message)); }
    }

    internal void OpenRetroAchievementsKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch { SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationKeysError")); }
        e.Handled = true;
    }
}
