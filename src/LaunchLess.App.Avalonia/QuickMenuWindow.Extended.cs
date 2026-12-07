using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.App.Avalonia.Overlay;
using LaunchLess.Core.Platform;

namespace LaunchLess.App.Avalonia;

internal sealed partial class QuickMenuWindow
{
    private IReadOnlyList<WifiNetworkInfo> _wifiNetworks = [];
    private IReadOnlyList<BluetoothDeviceInfo> _btDevices = [];
    private OverlayQuickResumePanel? _quickResumePanel;
    private OverlayHotkeyPicker? _overlayHotkeyPicker;
    private bool _syncingGamescope;
    private bool _usingExternalBrightness;

    private void DisposeExtendedControls()
    {
        _quickResumePanel?.Detach();
    }

    private async Task LoadExtendedControlsAsync()
    {
        // Multi-Game Quick Resume with Anti-Cheat Filter
        if (_game is not null || (_sessionRegistry?.ActiveSessions.Count ?? 0) > 0)
        {
            _quickResumePanel = new OverlayQuickResumePanel(this, _store, _game, _sessionRegistry);
            _quickResumePanel.StatusChanged += msg =>
            {
                if (!_closed) Find<TextBlock>("StatusText").Text = msg;
            };
            _quickResumePanel.SessionStateChanged += () =>
            {
                if (!_closed) UpdateDisplay();
            };
            Find<ContentControl>("QuickResumeHost").Content = _quickResumePanel;
            Find<StackPanel>("QuickResumePanel").IsVisible = true;
            await _quickResumePanel.RefreshAsync();
        }

        // Configurable Overlay Hotkey (overlay.hotkey)
        if (_store is not null)
        {
            _overlayHotkeyPicker = new OverlayHotkeyPicker(_store, compact: true);
            _overlayHotkeyPicker.StatusChanged += msg =>
            {
                if (!_closed) Find<TextBlock>("StatusText").Text = msg;
            };
            Find<ContentControl>("OverlayHotkeyHost").Content = _overlayHotkeyPicker;
            Find<StackPanel>("OverlayHotkeyPanel").IsVisible = true;
            try { await _overlayHotkeyPicker.LoadAsync(_closing.Token); }
            catch (OperationCanceledException) { }
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION")))
        {
            _syncingGamescope = true;
            try
            {
                var fpsBox = Find<ComboBox>("GamescopeFpsBox");
                var fpsOptions = new[] { "Unlimited", "30 FPS", "40 FPS", "60 FPS", "90 FPS", "120 FPS" };
                fpsBox.ItemsSource = fpsOptions;
                var savedFps = _store is not null ? await _store.GetPreferenceAsync("linux.gamescope.fpsLimit", _closing.Token) : null;
                var savedIdx = Array.FindIndex(fpsOptions, o => string.Equals(o, savedFps, StringComparison.OrdinalIgnoreCase));
                fpsBox.SelectedIndex = savedIdx >= 0 ? savedIdx : 0;
                var savedFsr = _store is not null && string.Equals(await _store.GetPreferenceAsync("linux.gamescope.fsr", _closing.Token), "true", StringComparison.OrdinalIgnoreCase);
                Find<CheckBox>("GamescopeFsrBox").IsChecked = savedFsr;
                Find<StackPanel>("GamescopePanel").IsVisible = true;
            }
            finally { _syncingGamescope = false; }
        }

        // UPower controller battery fallback when SDL3 did not report battery
        try
        {
            var ctrlLabel = Find<TextBlock>("ControllerBatteryText");
            if (!ctrlLabel.IsVisible && await _controls.ReadControllerBatteryFallbackAsync(_closing.Token) is { } ctrlPct && !_closed)
            {
                ctrlLabel.Text = $"Controller {ctrlPct}% (UPower)";
                ctrlLabel.IsVisible = true;
            }
        }
        catch { }

        // ddcutil external monitor brightness fallback when sysfs backlight is unavailable
        try
        {
            var brightnessPanel = Find<StackPanel>("BrightnessPanel");
            if (!brightnessPanel.IsVisible && await _controls.GetBrightnessPercentAsync(_closing.Token) is { } extPct && !_closed)
            {
                _usingExternalBrightness = true;
                Find<Slider>("BrightnessSlider").Value = Math.Clamp(extPct, 1, 100);
                brightnessPanel.IsVisible = true;
            }
        }
        catch { }

        try
        {
            _wifiNetworks = await _controls.ListWifiNetworksAsync(_closing.Token);
            if (_wifiNetworks.Count > 0 && !_closed)
            {
                var box = Find<ComboBox>("WifiNetworkBox");
                box.ItemsSource = _wifiNetworks.Select(n => $"{(n.IsConnected ? "● " : "")}{n.Ssid} ({n.SignalStrength}%){(n.IsSecured ? " 🔒" : "")}").ToArray();
                box.SelectedIndex = 0;
                Find<StackPanel>("WifiNetworksPanel").IsVisible = true;
            }
        }
        catch { }

        try
        {
            _btDevices = await _controls.ListBluetoothDevicesAsync(_closing.Token);
            if (_btDevices.Count > 0 && !_closed)
            {
                var box = Find<ComboBox>("BluetoothDeviceBox");
                box.ItemsSource = _btDevices.Select(d => $"{(d.IsConnected ? "● " : "")}{d.Name}{(d.IsPaired ? "" : " (unpaired)")}").ToArray();
                box.SelectedIndex = 0;
                Find<WrapPanel>("BluetoothDevicesPanel").IsVisible = true;
            }
        }
        catch { }
    }

    private async void GamescopeSettingChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncingGamescope || _closed) return;
        var fpsLabel = Find<ComboBox>("GamescopeFpsBox").SelectedItem as string ?? "Unlimited";
        var fsr = Find<CheckBox>("GamescopeFsrBox").IsChecked == true;
        var args = new List<string>();
        if (fpsLabel.EndsWith(" FPS", StringComparison.Ordinal)
            && int.TryParse(fpsLabel.Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var fps))
        {
            args.Add($"-r {fps}");
        }
        if (fsr) args.Add("-F fsr");
        var combinedArgs = string.Join(' ', args);

        if (_store is not null)
        {
            await _store.SetPreferenceAsync("linux.gamescope.fpsLimit", fpsLabel, _closing.Token);
            await _store.SetPreferenceAsync("linux.gamescope.fsr", fsr ? "true" : "false", _closing.Token);
            await _store.SetPreferenceAsync("linux.wrappers.gamescopeArgs", combinedArgs, _closing.Token);
        }
        Environment.SetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_ARGS", combinedArgs);
        Find<TextBlock>("StatusText").Text = $"Gamescope updated: {fpsLabel}{(fsr ? " · FSR On" : " · FSR Off")}.";
    }

    private async void WifiConnectClicked(object? sender, RoutedEventArgs e)
    {
        var idx = Find<ComboBox>("WifiNetworkBox").SelectedIndex;
        if (idx < 0 || idx >= _wifiNetworks.Count) return;
        var net = _wifiNetworks[idx];
        var password = Find<TextBox>("WifiPasswordBox").Text;
        Find<TextBox>("WifiPasswordBox").Text = "";
        var ok = await _controls.ConnectWifiAsync(net.Ssid, string.IsNullOrWhiteSpace(password) ? null : password, _closing.Token);
        Find<TextBlock>("StatusText").Text = ok
            ? $"Connected to {net.Ssid}."
            : $"Could not connect to {net.Ssid} (enter password if secured or verify NetworkManager profile).";
    }

    private async void BluetoothDevicePairClicked(object? sender, RoutedEventArgs e)
    {
        var idx = Find<ComboBox>("BluetoothDeviceBox").SelectedIndex;
        if (idx < 0 || idx >= _btDevices.Count) return;
        var dev = _btDevices[idx];
        if (string.IsNullOrWhiteSpace(dev.ObjectPath)) return;
        var ok = await _controls.PairBluetoothDeviceAsync(dev.ObjectPath, _closing.Token);
        Find<TextBlock>("StatusText").Text = ok ? $"Paired with {dev.Name}." : $"Could not pair with {dev.Name}.";
    }

    private async void BluetoothDeviceConnectClicked(object? sender, RoutedEventArgs e)
    {
        var idx = Find<ComboBox>("BluetoothDeviceBox").SelectedIndex;
        if (idx < 0 || idx >= _btDevices.Count) return;
        var dev = _btDevices[idx];
        if (string.IsNullOrWhiteSpace(dev.ObjectPath)) return;
        var ok = await _controls.SetBluetoothDeviceConnectedAsync(dev.ObjectPath, !dev.IsConnected, _closing.Token);
        Find<TextBlock>("StatusText").Text = ok
            ? (dev.IsConnected ? $"Disconnected {dev.Name}." : $"Connected {dev.Name}.")
            : $"Could not change Bluetooth state for {dev.Name}.";
    }
}
