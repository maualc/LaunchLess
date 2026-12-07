using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.Core.Platform;

namespace LaunchLess.App.Avalonia;

internal sealed partial class QuickMenuWindow
{
    private IReadOnlyList<WifiNetworkInfo> _wifiNetworks = [];
    private IReadOnlyList<BluetoothDeviceInfo> _btDevices = [];

    private async Task LoadExtendedControlsAsync()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION")))
        {
            var fpsBox = Find<ComboBox>("GamescopeFpsBox");
            fpsBox.ItemsSource = new[] { "Unlimited", "30 FPS", "40 FPS", "60 FPS", "90 FPS", "120 FPS" };
            fpsBox.SelectedIndex = 0;
            Find<StackPanel>("GamescopePanel").IsVisible = true;
        }

        try
        {
            _wifiNetworks = await _controls.ListWifiNetworksAsync(_closing.Token);
            if (_wifiNetworks.Count > 0 && !_closed)
            {
                var box = Find<ComboBox>("WifiNetworkBox");
                box.ItemsSource = _wifiNetworks.Select(n => $"{(n.IsConnected ? "● " : "")}{n.Ssid} ({n.SignalStrength}%)").ToArray();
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

    private async void WifiConnectClicked(object? sender, RoutedEventArgs e)
    {
        var idx = Find<ComboBox>("WifiNetworkBox").SelectedIndex;
        if (idx < 0 || idx >= _wifiNetworks.Count) return;
        var net = _wifiNetworks[idx];
        var ok = await _controls.ConnectWifiAsync(net.Ssid, ct: _closing.Token);
        Find<TextBlock>("StatusText").Text = ok ? $"Connected to {net.Ssid}." : $"Could not connect to {net.Ssid} (may require a saved NetworkManager profile or password).";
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
