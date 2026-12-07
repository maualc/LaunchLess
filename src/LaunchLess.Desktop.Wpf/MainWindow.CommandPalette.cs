using System.Windows;
using System.Windows.Controls;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private CommandPaletteWindow? _commandPalette;
    private string _consoleDisplayMonitor = DisplayProfileService.AutoMonitorValue;
    private PerformanceHudSettings _performanceHudSettings = PerformanceHudSettings.Default;

    internal void OpenCommandPalette()
    {
        if (!IsVisible || _controllerWindow is { IsVisible: true }) return;
        if (_commandPalette is { IsVisible: true })
        {
            _commandPalette.Activate();
            return;
        }

        var games = _viewModel.Games.ToArray();
        var actions = BuildCommandPaletteActions();
        var palette = new CommandPaletteWindow(games, actions, HandleCommandPaletteGameSelection)
        {
            Owner = this
        };
        _commandPalette = palette;
        palette.Closed += (_, _) =>
        {
            if (ReferenceEquals(_commandPalette, palette)) _commandPalette = null;
        };
        palette.Show();
        palette.Activate();
    }

    private void HandleCommandPaletteGameSelection(Game game, bool openDetailsOnly)
    {
        _viewModel.NavigateCommand.Execute(0);
        _viewModel.SelectedGame = game;
        _viewModel.IsLibraryHome = false;
        if (!openDetailsOnly && game.IsInstalled && _viewModel.LaunchGameCommand.CanExecute(null))
            _viewModel.LaunchGameCommand.Execute(null);
    }

    private IReadOnlyList<CommandPaletteAction> BuildCommandPaletteActions()
    {
        var navCat = LocalizationService.TranslateKey("CommandPaletteCategoryNav");
        var actCat = LocalizationService.TranslateKey("CommandPaletteCategoryAction");
        return
        [
            new("open-console", LocalizationService.TranslateKey("CommandPaletteActionConsole"),
                LocalizationService.TranslateKey("CommandPaletteActionConsoleSub"), "console big picture fullscreen f11 mando", actCat,
                () => OpenControllerMode()),
            new("go-library", LocalizationService.TranslateKey("CommandPaletteActionLibrary"),
                LocalizationService.TranslateKey("CommandPaletteActionLibrarySub"), "library biblioteca home juegos games", navCat,
                () => { _viewModel.NavigateCommand.Execute(0); _viewModel.ShowLibraryHomeCommand.Execute(null); }),
            new("go-offers", LocalizationService.TranslateKey("CommandPaletteActionOffers"),
                LocalizationService.TranslateKey("CommandPaletteActionOffersSub"), "offers ofertas deals descuentos gratis free wishlist", navCat,
                () => _viewModel.NavigateCommand.Execute(4)),
            new("go-connections", LocalizationService.TranslateKey("CommandPaletteActionConnections"),
                LocalizationService.TranslateKey("CommandPaletteActionConnectionsSub"), "connections conexiones steam epic gog xbox cuentas accounts", navCat,
                () => _viewModel.NavigateCommand.Execute(3)),
            new("go-downloads", LocalizationService.TranslateKey("CommandPaletteActionDownloads"),
                LocalizationService.TranslateKey("CommandPaletteActionDownloadsSub"), "downloads descargas queue cola instalar", navCat,
                () => _viewModel.NavigateCommand.Execute(6)),
            new("go-profile", LocalizationService.TranslateKey("CommandPaletteActionProfile"),
                LocalizationService.TranslateKey("CommandPaletteActionProfileSub"), "profile perfil stats actividad rachas heatmap year review", navCat,
                () => _viewModel.NavigateCommand.Execute(1)),
            new("go-settings", LocalizationService.TranslateKey("CommandPaletteActionSettings"),
                LocalizationService.TranslateKey("CommandPaletteActionSettingsSub"), "settings ajustes configuracion preferencias", navCat,
                () => _viewModel.NavigateCommand.Execute(2)),
            new("sync-now", LocalizationService.TranslateKey("CommandPaletteActionSync"),
                LocalizationService.TranslateKey("CommandPaletteActionSyncSub"), "sync sincronizar actualizar refresh", actCat,
                () => _ = AppDiagnosticsLog.RunSafelyAsync(() => _syncCoordinator.SyncNowAsync(_exitCancellation.Token), "CommandPaletteSync")),
            new("surprise-me", LocalizationService.TranslateKey("CommandPaletteActionSurprise"),
                LocalizationService.TranslateKey("CommandPaletteActionSurpriseSub"), "surprise sorprende ruleta random aleatorio", actCat,
                () => SurpriseInstalled_Click(this, new RoutedEventArgs())),
            new("toggle-hud", LocalizationService.TranslateKey("CommandPaletteActionToggleHud"),
                _performanceHudSettings.Enabled
                    ? LocalizationService.TranslateKey("CommandPaletteActionHudOn")
                    : LocalizationService.TranslateKey("CommandPaletteActionHudOff"),
                "hud fps performance rendimiento overlay monitor cpu ram", actCat,
                () => _ = AppDiagnosticsLog.RunSafelyAsync(() => SetPerformanceHudSettingsAsync(_performanceHudSettings with { Enabled = !_performanceHudSettings.Enabled }), "ToggleHud"))
        ];
    }

    internal async void LaunchWindowBehavior_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        var tag = (LaunchWindowBehaviorCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        _launchWindowBehavior = LaunchWindowBehaviorPolicy.Parse(tag);
        await AppDiagnosticsLog.RunSafelyAsync(
            () => _store.SetPreferenceAsync(LaunchWindowBehaviorPolicy.PreferenceKey, LaunchWindowBehaviorPolicy.ToPreferenceValue(_launchWindowBehavior), _exitCancellation.Token),
            "LaunchWindowBehavior");
    }

    internal async void AutoHdrMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        var tag = (AutoHdrModeCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        _autoHdrMode = DisplayProfileService.ParseAutoHdrMode(tag);
        await AppDiagnosticsLog.RunSafelyAsync(
            () => _store.SetPreferenceAsync(DisplayProfileService.AutoHdrPreferenceKey, DisplayProfileService.ToPreferenceValue(_autoHdrMode), _exitCancellation.Token),
            "AutoHdrMode");
    }

    internal async void ConsoleDisplayMonitor_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        var tag = (ConsoleDisplayMonitorCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? DisplayProfileService.AutoMonitorValue;
        _consoleDisplayMonitor = tag;
        await AppDiagnosticsLog.RunSafelyAsync(
            () => _store.SetPreferenceAsync(DisplayProfileService.ConsoleMonitorPreferenceKey, _consoleDisplayMonitor, _exitCancellation.Token),
            "ConsoleDisplayMonitor");
    }

    internal async void PerformanceHudSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        var enabled = PerformanceHudEnabledToggle?.IsChecked == true;
        var pos = PerformanceHudSettings.ParsePosition((PerformanceHudPositionCombo?.SelectedItem as ComboBoxItem)?.Tag as string);
        var detail = PerformanceHudSettings.ParseDetail((PerformanceHudDetailCombo?.SelectedItem as ComboBoxItem)?.Tag as string);
        await AppDiagnosticsLog.RunSafelyAsync(() => SetPerformanceHudSettingsAsync(new PerformanceHudSettings(enabled, pos, detail)), "PerformanceHud");
    }

    internal async Task SetPerformanceHudSettingsAsync(PerformanceHudSettings settings)
    {
        _performanceHudSettings = settings;
        await _store.SetPreferencesAsync(new Dictionary<string, string>
        {
            [PerformanceHudSettings.EnabledPreferenceKey] = settings.Enabled ? "true" : "false",
            [PerformanceHudSettings.PositionPreferenceKey] = PerformanceHudSettings.ToPreferenceValue(settings.Position),
            [PerformanceHudSettings.DetailPreferenceKey] = PerformanceHudSettings.ToPreferenceValue(settings.Detail)
        }, _exitCancellation.Token);
        ApplyPerformanceHudSettingsToUiAndOverlay(settings);
    }

    private void ApplyPerformanceHudSettingsToUiAndOverlay(PerformanceHudSettings settings)
    {
        _performanceHudSettings = settings;
        var prev = _loadingSettings;
        _loadingSettings = true;
        try
        {
            if (PerformanceHudEnabledToggle is not null) PerformanceHudEnabledToggle.IsChecked = settings.Enabled;
            if (PerformanceHudPositionCombo is not null) SelectComboItemByTag(PerformanceHudPositionCombo, PerformanceHudSettings.ToPreferenceValue(settings.Position));
            if (PerformanceHudDetailCombo is not null) SelectComboItemByTag(PerformanceHudDetailCombo, PerformanceHudSettings.ToPreferenceValue(settings.Detail));
        }
        finally { _loadingSettings = prev; }
        _gameOverlay?.ConfigureHud(settings);
    }

    private void PopulateConsoleDisplayMonitors(string selectedMonitor)
    {
        if (ConsoleDisplayMonitorCombo is null) return;
        ConsoleDisplayMonitorCombo.Items.Clear();
        ConsoleDisplayMonitorCombo.Items.Add(new ComboBoxItem
        {
            Content = LocalizationService.TranslateKey("ConsoleDisplayMonitorAuto"),
            Tag = DisplayProfileService.AutoMonitorValue
        });
        foreach (var monitor in DisplayProfileService.GetMonitors())
        {
            ConsoleDisplayMonitorCombo.Items.Add(new ComboBoxItem
            {
                Content = monitor.DisplayLabel,
                Tag = monitor.DeviceName
            });
        }
        SelectComboItemByTag(ConsoleDisplayMonitorCombo, selectedMonitor);
        if (ConsoleDisplayMonitorCombo.SelectedIndex < 0 && ConsoleDisplayMonitorCombo.Items.Count > 0)
            ConsoleDisplayMonitorCombo.SelectedIndex = 0;
    }

    private async Task LoadDisplayAndHudSettingsAsync(Func<string, Task<string?>> readPref)
    {
        _launchWindowBehavior = LaunchWindowBehaviorPolicy.Parse(await readPref(LaunchWindowBehaviorPolicy.PreferenceKey));
        if (LaunchWindowBehaviorCombo is not null)
            SelectComboItemByTag(LaunchWindowBehaviorCombo, LaunchWindowBehaviorPolicy.ToPreferenceValue(_launchWindowBehavior));

        _autoHdrMode = DisplayProfileService.ParseAutoHdrMode(await readPref(DisplayProfileService.AutoHdrPreferenceKey));
        if (AutoHdrModeCombo is not null)
            SelectComboItemByTag(AutoHdrModeCombo, DisplayProfileService.ToPreferenceValue(_autoHdrMode));

        _consoleDisplayMonitor = await readPref(DisplayProfileService.ConsoleMonitorPreferenceKey) ?? DisplayProfileService.AutoMonitorValue;
        PopulateConsoleDisplayMonitors(_consoleDisplayMonitor);

        var hudEnabled = string.Equals(await readPref(PerformanceHudSettings.EnabledPreferenceKey), "true", StringComparison.OrdinalIgnoreCase);
        var hudPos = PerformanceHudSettings.ParsePosition(await readPref(PerformanceHudSettings.PositionPreferenceKey));
        var hudDetail = PerformanceHudSettings.ParseDetail(await readPref(PerformanceHudSettings.DetailPreferenceKey));
        ApplyPerformanceHudSettingsToUiAndOverlay(new PerformanceHudSettings(hudEnabled, hudPos, hudDetail));
    }
}
