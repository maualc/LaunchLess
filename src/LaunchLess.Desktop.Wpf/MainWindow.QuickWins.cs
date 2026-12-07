using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer _desktopNotesSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private TextBox? _desktopNotesInput;
    private TextBlock? _desktopNotesStatus;
    private long? _desktopNotesGameId;
    private bool _syncingDesktopNotes;
    private bool _desktopNotesDirty;
    private bool _savingQuickWinSettings;
    private bool _checkingForUpdates;
    private (string CurrentVersion, AppReleaseInfo Release)? _pendingUpdate;

    private void InitializeQuickWinHandlers()
    {
        _desktopNotesSaveTimer.Tick += async (_, _) =>
        {
            _desktopNotesSaveTimer.Stop();
            await FlushDesktopNotesAsync();
        };
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewModels.MainViewModel.SelectedGameNote) or nameof(ViewModels.MainViewModel.SelectedGame))
                SyncDesktopNotesEditor();
        };
        Closed += (_, _) =>
        {
            _desktopNotesSaveTimer.Stop();
            if (_desktopNotesDirty && _desktopNotesGameId is { } id && _desktopNotesInput is not null)
            {
                try { _store.SaveGameNoteAsync(id, _desktopNotesInput.Text).GetAwaiter().GetResult(); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.QuickWins", "MainWindow.QuickWins suppressed exception", diagnosticError); }
            }
        };
    }

    private void DesktopGameNotesInput_Loaded(object sender, RoutedEventArgs e)
    {
        _desktopNotesInput = sender as TextBox;
        SyncDesktopNotesEditor();
    }

    private void DesktopGameNotesInput_Unloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_desktopNotesInput, sender))
        {
            _desktopNotesSaveTimer.Stop();
            _ = FlushDesktopNotesAsync();
            _desktopNotesInput = null;
        }
    }

    private void DesktopGameNotesStatus_Loaded(object sender, RoutedEventArgs e) => _desktopNotesStatus = sender as TextBlock;

    private void DesktopGameNotesStatus_Unloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_desktopNotesStatus, sender)) _desktopNotesStatus = null;
    }

    private void SyncDesktopNotesEditor()
    {
        if (_desktopNotesInput is null) return;
        var selected = _viewModel.SelectedGame;
        if (_desktopNotesDirty && _desktopNotesGameId is { } previousId && previousId != selected?.Id)
        {
            _desktopNotesSaveTimer.Stop();
            _ = FlushDesktopNotesAsync();
        }

        _desktopNotesGameId = selected?.Id;
        var text = _viewModel.SelectedGameNote?.GameId == selected?.Id
            ? _viewModel.SelectedGameNote?.Content ?? string.Empty
            : string.Empty;
        _syncingDesktopNotes = true;
        try
        {
            _desktopNotesInput.Text = text;
            _desktopNotesDirty = false;
            if (_desktopNotesStatus is not null)
                _desktopNotesStatus.Text = string.Empty;
        }
        finally { _syncingDesktopNotes = false; }
    }

    private void DesktopGameNotesInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingDesktopNotes || _desktopNotesGameId is null) return;
        _desktopNotesDirty = true;
        if (_desktopNotesStatus is not null)
            _desktopNotesStatus.Text = LocalizationService.TranslateKey("GameNotesSaving");
        _desktopNotesSaveTimer.Stop();
        _desktopNotesSaveTimer.Start();
    }

    private async void DesktopGameNotesInput_LostFocus(object sender, RoutedEventArgs e)
    {
        _desktopNotesSaveTimer.Stop();
        await AppDiagnosticsLog.RunSafelyAsync(FlushDesktopNotesAsync, "GameNotes");
    }

    private void DesktopGameNotesAddCheckbox_Click(object sender, RoutedEventArgs e)
    {
        if (_desktopNotesInput is null) return;
        var prefix = _desktopNotesInput.Text.Length > 0 && !_desktopNotesInput.Text.EndsWith('\n') ? "\n[ ] " : "[ ] ";
        var caret = _desktopNotesInput.CaretIndex;
        _desktopNotesInput.Text = _desktopNotesInput.Text.Insert(caret, prefix);
        _desktopNotesInput.CaretIndex = caret + prefix.Length;
        _desktopNotesInput.Focus();
    }

    private async Task FlushDesktopNotesAsync()
    {
        if (!_desktopNotesDirty || _desktopNotesGameId is not { } gameId || _desktopNotesInput is null) return;
        var content = _desktopNotesInput.Text;
        _desktopNotesDirty = false;
        try
        {
            await _viewModel.SaveSelectedGameNoteAsync(gameId, content);
            if (_desktopNotesGameId == gameId && _desktopNotesStatus is not null)
                _desktopNotesStatus.Text = LocalizationService.TranslateKey("GameNotesSaved");
        }
        catch (Exception error)
        {
            if (_desktopNotesStatus is not null)
                _desktopNotesStatus.Text = LocalizationService.Translate(error.Message);
        }
    }

    private async void RefreshHltb_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => _viewModel.RefreshSelectedHltbAsync(forceRefresh: true), "Hltb");

    // ---- Auto-close third-party storefront clients settings ----

    private async Task LoadQuickWinSettingsAsync()
    {
        _savingQuickWinSettings = true;
        try
        {
            var autoClose = await _viewModel.ClientAutoClose.LoadSettingsAsync(_exitCancellation.Token);
            var modeTag = !autoClose.Enabled
                ? "disabled"
                : autoClose.OnlyIfStartedByLaunchLess ? "onlyStarted" : "always";
            if (AutoCloseClientsModeCombo is not null) SelectComboItemByTag(AutoCloseClientsModeCombo, modeTag);
            UpdateAutoCloseClientsOptionsState(autoClose.Enabled);
            if (AutoCloseClientsDelayCombo is not null) SelectComboItemByTag(AutoCloseClientsDelayCombo, autoClose.DelaySeconds.ToString(CultureInfo.InvariantCulture));
            SetAutoCloseStoreCheck(AutoCloseSteamToggle, autoClose, "Steam");
            SetAutoCloseStoreCheck(AutoCloseEpicToggle, autoClose, "Epic");
            SetAutoCloseStoreCheck(AutoCloseGogToggle, autoClose, "GOG");
            SetAutoCloseStoreCheck(AutoCloseEaToggle, autoClose, "EA");
            SetAutoCloseStoreCheck(AutoCloseUbisoftToggle, autoClose, "Ubisoft");
            SetAutoCloseStoreCheck(AutoCloseBattleNetToggle, autoClose, "BattleNet");
            SetAutoCloseStoreCheck(AutoCloseRockstarToggle, autoClose, "Rockstar");
            SetAutoCloseStoreCheck(AutoCloseXboxToggle, autoClose, "Xbox");
            SetAutoCloseStoreCheck(AutoCloseItchToggle, autoClose, "Itch");

            if (UpdateCheckOnStartupToggle is not null)
            {
                var checkPref = await _store.GetPreferenceAsync(AppUpdateService.CheckOnStartupPreference, _exitCancellation.Token);
                UpdateCheckOnStartupToggle.IsChecked = !string.Equals(checkPref, "false", StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { _savingQuickWinSettings = false; }
    }

    private static void SetAutoCloseStoreCheck(CheckBox? box, ExternalClientAutoCloseSettings settings, string store)
    {
        if (box is not null) box.IsChecked = settings.EnabledStores.Contains(store);
    }

    private void UpdateAutoCloseClientsOptionsState(bool enabled)
    {
        if (AutoCloseClientsOptionsPanel is null) return;
        AutoCloseClientsOptionsPanel.IsEnabled = enabled;
        AutoCloseClientsOptionsPanel.Opacity = enabled ? 1.0 : 0.45;
    }

    internal async void AutoCloseClientsMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var modeTag = (AutoCloseClientsModeCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "disabled";
        UpdateAutoCloseClientsOptionsState(!string.Equals(modeTag, "disabled", StringComparison.OrdinalIgnoreCase));
        if (!IsLoaded || _loadingSettings || _savingQuickWinSettings) return;
        await AppDiagnosticsLog.RunSafelyAsync(SaveAutoCloseClientsSettingsAsync, "AutoClose");
    }

    internal async void AutoCloseClientsSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || _savingQuickWinSettings) return;
        await AppDiagnosticsLog.RunSafelyAsync(SaveAutoCloseClientsSettingsAsync, "AutoClose");
    }

    internal async void AutoCloseClientsDelay_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || _savingQuickWinSettings) return;
        await AppDiagnosticsLog.RunSafelyAsync(SaveAutoCloseClientsSettingsAsync, "AutoClose");
    }

    private async Task SaveAutoCloseClientsSettingsAsync()
    {
        var modeTag = (AutoCloseClientsModeCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "disabled";
        var enabled = !string.Equals(modeTag, "disabled", StringComparison.OrdinalIgnoreCase);
        var onlyIfStarted = !string.Equals(modeTag, "always", StringComparison.OrdinalIgnoreCase);
        UpdateAutoCloseClientsOptionsState(enabled);
        var delay = int.TryParse((AutoCloseClientsDelayCombo?.SelectedItem as ComboBoxItem)?.Tag as string, out var parsed)
            ? parsed
            : ExternalClientAutoCloseSettings.DefaultDelaySeconds;

        var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (AutoCloseSteamToggle?.IsChecked == true) stores.Add("Steam");
        if (AutoCloseEpicToggle?.IsChecked == true) stores.Add("Epic");
        if (AutoCloseGogToggle?.IsChecked == true) stores.Add("GOG");
        if (AutoCloseEaToggle?.IsChecked == true) stores.Add("EA");
        if (AutoCloseUbisoftToggle?.IsChecked == true) stores.Add("Ubisoft");
        if (AutoCloseBattleNetToggle?.IsChecked == true) stores.Add("BattleNet");
        if (AutoCloseRockstarToggle?.IsChecked == true) stores.Add("Rockstar");
        if (AutoCloseXboxToggle?.IsChecked == true) stores.Add("Xbox");
        if (AutoCloseItchToggle?.IsChecked == true) stores.Add("Itch");

        try
        {
            await _viewModel.ClientAutoClose.SaveSettingsAsync(
                new ExternalClientAutoCloseSettings(enabled, delay, onlyIfStarted, stores),
                _exitCancellation.Token);
        }
        catch (Exception error) { AppDiagnosticsLog.Warning("AutoClose", "Failed to save auto-close settings", error); }
    }

    // ---- In-app auto-updater ----

    internal async void UpdateCheckOnStartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || _savingQuickWinSettings) return;
        try
        {
            await _store.SetPreferenceAsync(
                AppUpdateService.CheckOnStartupPreference,
                UpdateCheckOnStartupToggle.IsChecked == true ? "true" : "false",
                _exitCancellation.Token);
        }
        catch (Exception error) { AppDiagnosticsLog.Warning("Updater", "Failed to save startup update preference", error); }
    }

    internal async void CheckUpdatesNow_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => RunUpdateCheckAsync(silent: false), "Updater");

    internal void InstallPendingUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is { } pending)
            ShowAppUpdateDialog(pending.CurrentVersion, pending.Release);
    }

    internal void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationService.TranslateKey("DiagnosticsExportTitle"),
            Filter = "Diagnostic report (*.log)|*.log|Text files (*.txt)|*.txt",
            DefaultExt = ".log",
            AddExtension = true,
            FileName = $"LaunchLess-diagnostics-{DateTime.Now:yyyy-MM-dd-HHmm}.log"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var report = AppDiagnosticsLog.ExportReport(_viewModel.ApplicationVersion, _store.AppDataRoot);
            System.IO.File.WriteAllText(dialog.FileName, report, System.Text.Encoding.UTF8);
            var message = LocalizationService.TranslateKey("DiagnosticsExportSuccess");
            _viewModel.SetStatusMessage(message);
            ShowAppNotice(LocalizationService.TranslateKey("DiagnosticsExportTitle"), message, System.Windows.Forms.ToolTipIcon.Info, 4000);
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("Diagnostics", "Failed to export diagnostic report", error);
            DialogService.Show(this, LocalizationService.Translate(error.Message),
                LocalizationService.TranslateKey("DiagnosticsExportFailed"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async Task CheckUpdatesOnStartupIfEnabledAsync()
    {
        try
        {
            var checkPref = await _store.GetPreferenceAsync(AppUpdateService.CheckOnStartupPreference, _exitCancellation.Token);
            var enabled = !string.Equals(checkPref, "false", StringComparison.OrdinalIgnoreCase);
            if (!enabled || _exitCancellation.IsCancellationRequested) return;
            await Task.Delay(TimeSpan.FromSeconds(4), _exitCancellation.Token);
            await RunUpdateCheckAsync(silent: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppDiagnosticsLog.Warning("Updater", "Startup update check failed", error); }
    }

    private async Task RunUpdateCheckAsync(bool silent)
    {
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        if (!silent && AppUpdateStatusText is not null)
        {
            AppUpdateStatusText.Text = LocalizationService.TranslateKey("AppUpdateChecking");
            AppUpdateStatusText.Visibility = Visibility.Visible;
        }
        if (CheckUpdatesNowButton is not null) CheckUpdatesNowButton.IsEnabled = false;
        try
        {
            var result = await _viewModel.AppUpdater.CheckForUpdatesAsync(ct: _exitCancellation.Token);
            if (result.UpdateAvailable && result.LatestRelease is { } release)
            {
                _pendingUpdate = (result.CurrentVersion, release);
                if (InstallPendingUpdateButton is not null)
                {
                    InstallPendingUpdateButton.Content = LocalizationService.FormatKey("AppUpdateInstallAvailable", release.Version);
                    InstallPendingUpdateButton.Visibility = Visibility.Visible;
                }
                if (AppUpdateStatusText is not null)
                {
                    AppUpdateStatusText.Text = LocalizationService.FormatKey("AppUpdateAvailableHeading", release.Version);
                    AppUpdateStatusText.Visibility = Visibility.Visible;
                }
                if (silent)
                {
                    var currentVersion = result.CurrentVersion;
                    _viewModel.Notifications.Enqueue(new InAppNotification(
                        "app-update-" + release.Version,
                        InAppNotificationKind.Notice,
                        LocalizationService.TranslateKey("AppUpdateNoticeTitle"),
                        LocalizationService.FormatKey("AppUpdateNoticeBody", release.Version))
                    {
                        Hold = TimeSpan.FromSeconds(10),
                        ActionHint = LocalizationService.TranslateKey("AppUpdateNoticeActionHint"),
                        OnClick = () => Dispatcher.BeginInvoke(new Action(() => ShowAppUpdateDialog(currentVersion, release)))
                    }, DateTimeOffset.UtcNow);
                }
                else
                {
                    ShowAppUpdateDialog(result.CurrentVersion, release);
                }
            }
            else if (!silent && AppUpdateStatusText is not null)
            {
                _pendingUpdate = null;
                if (InstallPendingUpdateButton is not null) InstallPendingUpdateButton.Visibility = Visibility.Collapsed;
                AppUpdateStatusText.Text = LocalizationService.FormatKey("AppUpdateUpToDate", result.CurrentVersion);
                AppUpdateStatusText.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Updater", "Update check failed", error);
            if (!silent && AppUpdateStatusText is not null)
            {
                AppUpdateStatusText.Text = LocalizationService.FormatKey("AppUpdateCheckFailed", LocalizationService.Translate(error.Message));
                AppUpdateStatusText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _checkingForUpdates = false;
            if (CheckUpdatesNowButton is not null) CheckUpdatesNowButton.IsEnabled = true;
        }
    }

    private void ShowAppUpdateDialog(string currentVersion, AppReleaseInfo release)
    {
        var dialog = new AppUpdateWindow(_viewModel.AppUpdater, currentVersion, release) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.InstallerLaunched)
        {
            _allowExit = true;
            Close();
        }
    }
}
