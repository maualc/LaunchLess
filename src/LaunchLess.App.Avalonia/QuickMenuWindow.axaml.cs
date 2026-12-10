using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class QuickMenuWindow : Window
{
    private sealed record PowerOption(LinuxPowerAction Action, string Title)
    {
        public override string ToString() => Title;
    }

    private static PowerOption[] GetLocalizedPowerOptions() =>
    [
        new(LinuxPowerAction.Suspend, Loc.T("UiQuickMenuSuspend", "Suspend")),
        new(LinuxPowerAction.Reboot, Loc.T("UiQuickMenuRestart", "Restart")),
        new(LinuxPowerAction.PowerOff, Loc.T("UiQuickMenuShutDown", "Shut down"))
    ];

    private readonly LinuxQuickControls _controls;
    private readonly LibraryStore? _store;
    private readonly LinuxGameSession? _game;
    private readonly LinuxGameSessionRegistry? _sessionRegistry;
    private readonly Action<ConsoleMusicSettings>? _applyMusic;
    private readonly Action<bool>? _applyDiscordPresence;
    private readonly Action<PerformanceHudSettings>? _applyHud;
    private readonly XdgPlatformPaths? _paths;
    private readonly LinuxPerformanceTelemetry _telemetry = new();
    private readonly DispatcherTimer _performanceTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Control[] _gamepadStops;
    private readonly CancellationTokenSource _closing = new();
    private LinuxQuickControlState? _state;
    private PowerOption? _pendingPowerAction;
    private bool _busy;
    private bool _closed;

    public QuickMenuWindow(LinuxQuickControls controls, LibraryStore? store, LinuxGameSession? game = null,
        ConsoleMusicSettings? music = null, Action<ConsoleMusicSettings>? applyMusic = null, bool consoleMode = false,
        int? controllerBattery = null, bool discordPresenceEnabled = false, Action<bool>? applyDiscordPresence = null,
        XdgPlatformPaths? paths = null, LinuxGameSessionRegistry? sessionRegistry = null,
        Action<PerformanceHudSettings>? applyHud = null)
    {
        _controls = controls;
        _store = store;
        _game = game;
        _sessionRegistry = sessionRegistry;
        _applyMusic = applyMusic;
        _applyDiscordPresence = applyDiscordPresence;
        _applyHud = applyHud;
        _paths = paths;
        AvaloniaXamlLoader.Load(this);
        AvaloniaAppearanceService.ApplyToWindow(this);
        Title = Loc.T("UiQuickMenu", "Quick menu");
        Find<TextBlock>("MenuTitle").Text = Title;
        Find<Button>("ChangeThemeButton").Content = LocalizationService.TranslateKey("ConsoleQuickChangeTheme");
        Find<Button>("ChangeThemeButton").IsVisible = _store is not null;
        Find<Button>("DesktopButton").IsVisible = consoleMode;
        if (controllerBattery is { } battery)
        {
            var label = Find<TextBlock>("ControllerBatteryText");
            label.Text = $"Controller {battery}%";
            label.IsVisible = true;
        }
        if (game is not null)
        {
            Title = Loc.T("UiQuickMenuGameOverlay", "Game overlay");
            Find<TextBlock>("MenuTitle").Text = Title;
            Topmost = true;
            _performanceTimer.Tick += (_, _) => UpdatePerformance();
            InitializeRetroArchOverlay(game);
        }
        _gamepadStops = [Find<Button>("PauseGameButton"),
            Find<Button>("RetroArchPauseButton"), Find<Button>("RetroArchMenuButton"),
            Find<Button>("RetroArchDiscEjectButton"), Find<Button>("RetroArchDiscNextButton"),
            Find<Button>("RetroArchShotButton"), Find<Button>("RetroArchResetButton"),
            Find<ComboBox>("RetroArchShaderBox"), Find<Button>("RetroArchApplyShaderButton"),
            Find<Button>("RetroArchSaveShaderButton"), Find<Button>("RetroArchRevertShaderButton"),
            Find<Button>("VolumeDown"), Find<Button>("VolumeUp"), Find<Button>("MuteButton"),
            Find<ComboBox>("AudioOutputBox"), Find<Button>("ApplyAudioOutputButton"),
            Find<CheckBox>("AmbientMusicEnabled"), Find<CheckBox>("AmbientMusicMuted"), Find<ComboBox>("AmbientMusicTrack"),
            Find<Slider>("AmbientMusicVolume"), Find<Button>("SaveMusicButton"),
            Find<ComboBox>("PowerProfileBox"), Find<Button>("ApplyProfileButton"), Find<Button>("WifiButton"),
            Find<ComboBox>("WifiNetworkBox"), Find<Button>("WifiConnectButton"),
            Find<Slider>("BrightnessSlider"), Find<Button>("ApplyBrightnessButton"), Find<ComboBox>("BluetoothAdapterBox"),
            Find<Button>("BluetoothButton"), Find<ComboBox>("BluetoothDeviceBox"), Find<Button>("BluetoothDevicePairButton"), Find<Button>("BluetoothDeviceConnectButton"),
            Find<ComboBox>("GamescopeFpsBox"), Find<CheckBox>("GamescopeFsrBox"),
            Find<CheckBox>("HudEnabledBox"), Find<ComboBox>("HudPositionBox"), Find<ComboBox>("HudDetailBox"),
            Find<Button>("SaveHudButton"), Find<CheckBox>("DiscordPresenceBox"), Find<CheckBox>("AutostartBox"),
            Find<ComboBox>("PowerActionBox"), Find<Button>("PowerActionButton"),
            Find<Button>("ChangeThemeButton"), Find<Button>("DesktopButton"), Find<Button>("ExitButton"), Find<Button>("CloseButton")];
        if (_store is not null && _applyDiscordPresence is not null)
        {
            var discord = Find<CheckBox>("DiscordPresenceBox");
            discord.IsChecked = discordPresenceEnabled;
            discord.IsVisible = true;
        }
        if (_paths is not null)
        {
            var autostart = Find<CheckBox>("AutostartBox");
            autostart.IsChecked = LinuxShellIntegration.IsAutostartEnabled(_paths);
            autostart.IsVisible = true;
        }
        Find<CheckBox>("HudEnabledBox").Content = Loc.T("UiHudMangoLabel", "Performance HUD / MangoHud");
        Find<ComboBox>("HudPositionBox").ItemsSource = new[]
        {
            Loc.T("UiHudPositionTopLeft", "Top-Left"),
            Loc.T("UiHudPositionTopRight", "Top-Right"),
            Loc.T("UiHudPositionBottomLeft", "Bottom-Left"),
            Loc.T("UiHudPositionBottomRight", "Bottom-Right")
        };
        Find<ComboBox>("HudDetailBox").ItemsSource = new[]
        {
            Loc.T("UiHudDetailCompact", "Compact"),
            Loc.T("UiHudDetailFull", "Full")
        };
        Find<Button>("SaveHudButton").Content = Loc.T("UiHudSaveButton", "Save HUD");
        Find<Button>("PowerActionButton").Content = Loc.T("UiQuickMenuContinue", "Continue");
        if (music is not null && _store is not null && _applyMusic is not null)
        {
            Find<CheckBox>("AmbientMusicEnabled").IsChecked = music.Enabled;
            Find<CheckBox>("AmbientMusicMuted").IsChecked = music.Muted;
            var tracks = Find<ComboBox>("AmbientMusicTrack");
            tracks.ItemsSource = AmbientMusicCatalog.Options;
            tracks.SelectedItem = music.Track;
            Find<Slider>("AmbientMusicVolume").Value = music.Volume;
            Find<StackPanel>("ConsoleMusicPanel").IsVisible = true;
        }
        Opened += async (_, _) =>
        {
            try
            {
                if (_game is not null)
                {
                    UpdatePerformance();
                    _performanceTimer.Start();
                }
                await RefreshAsync(LoadHudAsync);
                await LoadExtendedControlsAsync();
                if (!_closed)
                    _gamepadStops.FirstOrDefault(control => control.IsEnabled && control.IsEffectivelyVisible)?.Focus();
            }
            catch (Exception ex)
            {
                AppDiagnosticsLog.Warning("Linux quick menu", "Quick menu initialization failed", ex);
            }
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _performanceTimer.Stop();
        DisposeExtendedControls();
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action is GamepadNavigationAction.Back or GamepadNavigationAction.QuickMenu or GamepadNavigationAction.Overlay)
        {
            if (_pendingPowerAction is not null)
            {
                ClearPowerConfirmation();
                return;
            }
            Close();
            return;
        }

        var stops = _gamepadStops.Where(control => control.IsEnabled && control.IsEffectivelyVisible).ToArray();
        if (stops.Length == 0) return;
        var index = Array.FindIndex(stops, stop => stop.IsKeyboardFocusWithin);
        if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down || index < 0)
        {
            var step = action == GamepadNavigationAction.Up ? -1 : 1;
            stops[Math.Clamp(index + step, 0, stops.Length - 1)].Focus();
            return;
        }

        switch (stops[index])
        {
            case ComboBox { ItemCount: > 0 } choices when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                choices.SelectedIndex = Math.Clamp(choices.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, choices.ItemCount - 1);
                break;
            case ComboBox { Name: "PowerProfileBox" } when action == GamepadNavigationAction.Play:
                ApplyProfileClicked(null, new RoutedEventArgs());
                break;
            case CheckBox toggle when action == GamepadNavigationAction.Play:
                toggle.IsChecked = toggle.IsChecked != true;
                if (toggle.Name == "DiscordPresenceBox") DiscordPresenceClicked(toggle, new RoutedEventArgs());
                else if (toggle.Name == "AutostartBox") AutostartClicked(toggle, new RoutedEventArgs());
                break;
            case Slider slider when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                slider.Value = Math.Clamp(slider.Value + (action == GamepadNavigationAction.Left ? -5 : 5),
                    slider.Minimum, slider.Maximum);
                break;
            case Button button when action == GamepadNavigationAction.Play:
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private async Task LoadHudAsync(CancellationToken ct)
    {
        if (_store is null) return;
        var settings = PerformanceHudSettings.FromPreferences(await _store.GetAllPreferencesAsync(ct));
        if (_closed) return;
        Find<CheckBox>("HudEnabledBox").IsChecked = settings.Enabled;
        Find<ComboBox>("HudPositionBox").SelectedIndex = (int)settings.Position;
        Find<ComboBox>("HudDetailBox").SelectedIndex = (int)settings.Detail;
        Find<StackPanel>("HudSettingsPanel").IsVisible = true;
    }

    private async void SaveMusicClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null || _applyMusic is null
            || Find<ComboBox>("AmbientMusicTrack").SelectedItem is not AmbientMusicOption track) return;
        var settings = new ConsoleMusicSettings(Find<CheckBox>("AmbientMusicEnabled").IsChecked == true,
            track, Find<Slider>("AmbientMusicVolume").Value, Find<CheckBox>("AmbientMusicMuted").IsChecked == true);
        await RefreshAsync(async ct =>
        {
            await _store.SetPreferencesAsync(settings.ToPreferences(), ct);
            if (_closed) return;
            _applyMusic(settings);
            Find<TextBlock>("StatusText").Text = "Console music settings saved.";
        });
    }

    private async void SaveHudClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null || _closed || _busy) return;
        var enabled = Find<CheckBox>("HudEnabledBox").IsChecked == true;
        var position = (PerformanceHudPosition)Math.Clamp(Find<ComboBox>("HudPositionBox").SelectedIndex, 0, 3);
        var detail = (PerformanceHudDetail)Math.Clamp(Find<ComboBox>("HudDetailBox").SelectedIndex, 0, 1);
        var settings = new PerformanceHudSettings(enabled, position, detail);
        var preferences = new Dictionary<string, string>
        {
            [PerformanceHudSettings.EnabledPreferenceKey] = enabled ? "true" : "false",
            [PerformanceHudSettings.PositionPreferenceKey] = PerformanceHudSettings.ToPreferenceValue(position),
            [PerformanceHudSettings.DetailPreferenceKey] = PerformanceHudSettings.ToPreferenceValue(detail)
        };
        await RefreshAsync(async ct =>
        {
            await _store.SetPreferencesAsync(preferences, ct);
            if (_closed) return;
            _applyHud?.Invoke(settings);
            Find<TextBlock>("StatusText").Text = _applyHud is not null
                ? Loc.T("UiHudAppliedLive", "Performance HUD updated live.")
                : Loc.T("UiHudSavedNextLaunch", "HUD settings saved.");
        });
    }

    private async void DiscordPresenceClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null || _applyDiscordPresence is null || _closed || _busy) return;
        var enabled = Find<CheckBox>("DiscordPresenceBox").IsChecked == true;
        await RefreshAsync(async ct =>
        {
            await _store.SetPreferenceAsync(DiscordIpcProtocol.EnabledPreference, enabled ? "true" : "false", ct);
            if (_closed) return;
            _applyDiscordPresence(enabled);
            Find<TextBlock>("StatusText").Text = enabled
                ? "Discord Rich Presence enabled for local Linux game sessions."
                : "Discord Rich Presence disabled.";
        });
    }

    private void AutostartClicked(object? sender, RoutedEventArgs e)
    {
        if (_paths is null || _closed || _busy) return;
        var enabled = Find<CheckBox>("AutostartBox").IsChecked == true;
        try
        {
            LinuxShellIntegration.SetAutostartEnabled(_paths, enabled);
            Find<TextBlock>("StatusText").Text = enabled
                ? "LaunchLess will start automatically on login."
                : "Autostart on login removed.";
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Shell", "Could not update XDG autostart entry.", error);
            Find<CheckBox>("AutostartBox").IsChecked = LinuxShellIntegration.IsAutostartEnabled(_paths);
            Find<TextBlock>("StatusText").Text = "Could not update login autostart.";
        }
    }

    private void UpdatePerformance()
    {
        var sample = _telemetry.Read();
        var metrics = new List<string>(3);
        if (sample.CpuPercent is { } cpu) metrics.Add($"CPU {cpu:F0}%");
        if (sample.GpuPercent is { } gpu) metrics.Add($"GPU {gpu:F0}%");
        if (sample is { UsedMemoryGiB: { } used, TotalMemoryGiB: { } total }) metrics.Add($"RAM {used:F1}/{total:F1} GiB");
        var text = Find<TextBlock>("PerformanceText");
        text.Text = string.Join("  ·  ", metrics);
        text.IsVisible = metrics.Count > 0;
    }

    private async Task RefreshAsync(Func<CancellationToken, Task>? apply)
    {
        if (_closed || _busy) return;
        _busy = true;
        var lastFocused = _gamepadStops.FirstOrDefault(control => control.IsKeyboardFocusWithin);
        Find<Button>("SaveMusicButton").IsEnabled = false;
        var token = _closing.Token;
        var status = Find<TextBlock>("StatusText");
        status.Text = "";
        try
        {
            if (apply is not null) await apply(token);
            _state = await _controls.ReadStateAsync(token);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Linux quick menu", "System setting operation failed", error);
            if (!_closed) status.Text = "Could not read or change the system setting.";
        }
        finally { _busy = false; }
        if (_closed) return;
        Find<Button>("SaveMusicButton").IsEnabled = true;
        UpdateDisplay();
        if (lastFocused?.IsEnabled == true) lastFocused.Focus();
    }

    private void UpdateDisplay()
    {
        var pause = Find<Button>("PauseGameButton");
        var antiCheatText = Find<TextBlock>("AntiCheatWarningText");
        var acBlocked = false;
        string? acName = null;
        if (_game is { IsPaused: false })
        {
            try { acBlocked = _game.IsQuickResumeBlockedByAntiCheat(out acName); }
            catch { acBlocked = false; }
        }
        pause.IsVisible = _game is { CanPause: true } or { IsPaused: true } || acBlocked;
        pause.IsEnabled = _game is not null && (_game.IsPaused || (_game.CanPause && !acBlocked));
        pause.Content = acBlocked
            ? Loc.F("UiOverlayPauseBlocked", "Pause Blocked ({0})", acName ?? "")
            : _game?.IsPaused == true
                ? Loc.T("UiQuickMenuResumeGame", "Resume game")
                : Loc.T("UiPauseGame", "Pause game");
        antiCheatText.IsVisible = acBlocked;
        if (acBlocked)
            antiCheatText.Text = $"Anti-Cheat Protected ({acName}): suspension is disabled while anti-cheat is active to prevent account bans.";
        _quickResumePanel?.RenderSessions();
        var audio = _state?.Audio;
        var battery = _state?.BatteryPercentage;
        Find<TextBlock>("BatteryText").IsVisible = battery.HasValue;
        Find<TextBlock>("BatteryText").Text = $"Battery {battery:F0}%";
        Find<TextBlock>("VolumeText").Text = audio is null ? "System volume unavailable" : $"System volume {audio.Volume:P0}";
        Find<Button>("VolumeDown").IsEnabled = audio is { Volume: > 0 };
        Find<Button>("VolumeUp").IsEnabled = audio is { Volume: < 1 };
        var mute = Find<Button>("MuteButton");
        mute.Content = audio?.IsMuted == true ? "Unmute" : "Mute";
        mute.IsEnabled = audio is not null;

        var outputs = _state?.AudioOutputs ?? [];
        var audioOutputs = Find<ComboBox>("AudioOutputBox");
        audioOutputs.ItemsSource = outputs;
        audioOutputs.SelectedItem = outputs.FirstOrDefault(output => output.IsDefault) ?? outputs.FirstOrDefault();
        Find<StackPanel>("AudioOutputsPanel").IsVisible = outputs.Count > 1;

        var profiles = Find<ComboBox>("PowerProfileBox");
        profiles.ItemsSource = _state?.PowerProfile?.Available ?? [];
        profiles.SelectedItem = _state?.PowerProfile?.Current;
        Find<Button>("ApplyProfileButton").IsEnabled = profiles.IsEnabled = profiles.ItemCount > 0;
        var wifi = Find<Button>("WifiButton");
        wifi.IsEnabled = _state?.WifiEnabled is not null;
        wifi.Content = _state?.WifiEnabled switch { true => "Turn Wi-Fi off", false => "Turn Wi-Fi on", null => "Wi-Fi unavailable" };

        var brightness = _state?.Brightness;
        Find<StackPanel>("BrightnessPanel").IsVisible = brightness is not null;
        if (brightness is not null) Find<Slider>("BrightnessSlider").Value = Math.Clamp(brightness.Fraction * 100, 1, 100);
        var adapters = Find<ComboBox>("BluetoothAdapterBox");
        var adapterPath = (adapters.SelectedItem as LinuxBluetoothAdapter)?.Path;
        var adapterOptions = _state?.BluetoothAdapters ?? [];
        adapters.ItemsSource = adapterOptions;
        adapters.SelectedItem = adapterOptions.FirstOrDefault(adapter => adapter.Path == adapterPath) ?? adapterOptions.FirstOrDefault();
        Find<StackPanel>("BluetoothPanel").IsVisible = adapterOptions.Count > 0;
        var actions = Find<ComboBox>("PowerActionBox");
        var previousAction = actions.SelectedItem as PowerOption;
        var availableActions = GetLocalizedPowerOptions().Where(option => _state?.PowerActions.Contains(option.Action) == true).ToArray();
        actions.ItemsSource = availableActions;
        actions.SelectedItem = availableActions.FirstOrDefault(option => option.Action == previousAction?.Action) ?? availableActions.FirstOrDefault();
        Find<StackPanel>("PowerPanel").IsVisible = availableActions.Length > 0;
    }

    private async Task ChangeVolumeAsync(double change)
    {
        if (_state?.Audio is not { } audio) return;
        await RefreshAsync(async ct =>
        {
            if (!await _controls.SetVolumeAsync(Math.Clamp(audio.Volume + change, 0, 1), ct))
                throw new InvalidOperationException("The default audio output is unavailable.");
        });
    }

    private async void VolumeDownClicked(object? sender, RoutedEventArgs e) => await ChangeVolumeAsync(-0.05);
    private async void VolumeUpClicked(object? sender, RoutedEventArgs e) => await ChangeVolumeAsync(0.05);

    private async void ApplyAudioOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (Find<ComboBox>("AudioOutputBox").SelectedItem is LinuxAudioOutput output)
            await RefreshAsync(ct => _controls.SetDefaultAudioOutputAsync(output, ct));
    }

    private async void MuteClicked(object? sender, RoutedEventArgs e)
    {
        if (_state?.Audio is not { } audio) return;
        await RefreshAsync(async ct =>
        {
            if (!await _controls.SetMuteAsync(!audio.IsMuted, ct))
                throw new InvalidOperationException("The default audio output is unavailable.");
        });
    }

    private async void ApplyProfileClicked(object? sender, RoutedEventArgs e)
    {
        if (Find<ComboBox>("PowerProfileBox").SelectedItem is string profile)
            await RefreshAsync(ct => _controls.SetPowerProfileAsync(profile, ct));
    }

    private async void WifiClicked(object? sender, RoutedEventArgs e)
    {
        if (_state?.WifiEnabled is { } connected) await RefreshAsync(ct => _controls.SetWifiEnabledAsync(!connected, ct));
    }

    private async void ApplyBrightnessClicked(object? sender, RoutedEventArgs e)
    {
        var value = Find<Slider>("BrightnessSlider").Value;
        if (_state?.Brightness is { } brightness)
            await RefreshAsync(ct => _controls.SetBrightnessAsync(brightness, value / 100, ct));
        else if (_usingExternalBrightness)
        {
            var ok = await _controls.SetBrightnessPercentAsync((int)Math.Round(value), _closing.Token);
            Find<TextBlock>("StatusText").Text = ok ? $"External display brightness set to {Math.Round(value)}%." : "Could not adjust external display brightness (ddcutil).";
        }
    }

    private void BluetoothAdapterChanged(object? sender, SelectionChangedEventArgs e)
    {
        var button = Find<Button>("BluetoothButton");
        if (button is null) return;
        var adapter = Find<ComboBox>("BluetoothAdapterBox").SelectedItem as LinuxBluetoothAdapter;
        button.IsEnabled = adapter is not null;
        button.Content = adapter?.Powered == true ? "Turn Bluetooth off" : "Turn Bluetooth on";
    }

    private async void BluetoothClicked(object? sender, RoutedEventArgs e)
    {
        if (Find<ComboBox>("BluetoothAdapterBox").SelectedItem is LinuxBluetoothAdapter adapter)
            await RefreshAsync(ct => _controls.SetBluetoothPoweredAsync(adapter, !adapter.Powered, ct));
    }

    private void ClearPowerConfirmation()
    {
        _pendingPowerAction = null;
        if (Find<TextBlock>("PowerConfirmation") is { } prompt) prompt.IsVisible = false;
        if (Find<Button>("PowerActionButton") is { } button) button.Content = Loc.T("UiQuickMenuContinue", "Continue");
    }

    private void PowerActionChanged(object? sender, SelectionChangedEventArgs e) => ClearPowerConfirmation();

    private async void PowerActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || Find<ComboBox>("PowerActionBox").SelectedItem is not PowerOption option) return;
        if (_pendingPowerAction?.Action == option.Action)
        {
            ClearPowerConfirmation();
            await RefreshAsync(ct => _controls.PerformPowerActionAsync(option.Action, ct));
            return;
        }
        _pendingPowerAction = option;
        var prompt = Find<TextBlock>("PowerConfirmation");
        prompt.Text = option.Action == LinuxPowerAction.Suspend
            ? Loc.T("UiQuickMenuConfirmSuspend", "Suspend this device?")
            : Loc.F("UiQuickMenuConfirmPower", "{0} this device? Save work in any open applications first.", option.Title);
        prompt.IsVisible = true;
        Find<Button>("PowerActionButton").Content = option.Title;
    }

    private async void PauseGameClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is not { } game) return;
        if (!game.IsPaused)
        {
            try
            {
                if (game.IsQuickResumeBlockedByAntiCheat(out var acName))
                {
                    Find<TextBlock>("StatusText").Text = $"Quick Resume blocked while anti-cheat ({acName}) is running.";
                    UpdateDisplay();
                    return;
                }
            }
            catch { }
        }
        await RefreshAsync(ct => game.SetPausedAsync(!game.IsPaused, ct));
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private void ChangeThemeClicked(object? sender, RoutedEventArgs e) => Close(QuickMenuResult.ChangeTheme);
    private void DesktopClicked(object? sender, RoutedEventArgs e) => Close(QuickMenuResult.Desktop);
    private void ExitClicked(object? sender, RoutedEventArgs e) => Close(QuickMenuResult.Exit);
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}

internal enum QuickMenuResult { Close, Desktop, Exit, ChangeTheme }
