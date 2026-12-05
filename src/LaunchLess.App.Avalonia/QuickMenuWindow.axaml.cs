using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class QuickMenuWindow : Window
{
    private readonly LinuxQuickControls _controls;
    private readonly LinuxGameSession? _game;
    private readonly Control[] _gamepadStops;
    private readonly CancellationTokenSource _closing = new();
    private LinuxQuickControlState? _state;
    private bool _busy;
    private bool _closed;

    public QuickMenuWindow(LinuxQuickControls controls, LinuxGameSession? game = null)
    {
        _controls = controls;
        _game = game;
        AvaloniaXamlLoader.Load(this);
        if (game is not null)
        {
            Title = "Game overlay";
            Find<TextBlock>("MenuTitle").Text = Title;
            Topmost = true;
        }
        _gamepadStops = [Find<Button>("PauseGameButton"), Find<Button>("VolumeDown"), Find<Button>("VolumeUp"), Find<Button>("MuteButton"),
            Find<ComboBox>("PowerProfileBox"), Find<Button>("ApplyProfileButton"), Find<Button>("WifiButton"), Find<Button>("CloseButton")];
        Opened += async (_, _) =>
        {
            await RefreshAsync(null);
            if (!_closed) _gamepadStops.First(control => control.IsEnabled && control.IsVisible).Focus();
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action is GamepadNavigationAction.Back or GamepadNavigationAction.QuickMenu or GamepadNavigationAction.Overlay)
        {
            Close();
            return;
        }

        var stops = _gamepadStops.Where(control => control.IsEnabled && control.IsVisible).ToArray();
        var index = Array.FindIndex(stops, stop => stop.IsKeyboardFocusWithin);
        if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down || index < 0)
        {
            var step = action == GamepadNavigationAction.Up ? -1 : 1;
            stops[Math.Clamp(index + step, 0, stops.Length - 1)].Focus();
            return;
        }

        switch (stops[index])
        {
            case ComboBox profiles when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                profiles.SelectedIndex = Math.Clamp(profiles.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, profiles.ItemCount - 1);
                break;
            case ComboBox when action == GamepadNavigationAction.Play:
                ApplyProfileClicked(null, new RoutedEventArgs());
                break;
            case Button button when action == GamepadNavigationAction.Play:
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private async Task RefreshAsync(Func<CancellationToken, Task>? apply)
    {
        if (_closed || _busy) return;
        _busy = true;
        var lastFocused = _gamepadStops.FirstOrDefault(control => control.IsKeyboardFocusWithin);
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
        UpdateDisplay();
        if (lastFocused?.IsEnabled == true) lastFocused.Focus();
    }

    private void UpdateDisplay()
    {
        var pause = Find<Button>("PauseGameButton");
        pause.IsVisible = _game is { CanPause: true } or { IsPaused: true };
        pause.Content = _game?.IsPaused == true ? "Resume game" : "Pause game";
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

        var profiles = Find<ComboBox>("PowerProfileBox");
        profiles.ItemsSource = _state?.PowerProfile?.Available ?? [];
        profiles.SelectedItem = _state?.PowerProfile?.Current;
        Find<Button>("ApplyProfileButton").IsEnabled = profiles.IsEnabled = profiles.ItemCount > 0;
        var wifi = Find<Button>("WifiButton");
        wifi.IsEnabled = _state?.WifiEnabled is not null;
        wifi.Content = _state?.WifiEnabled switch { true => "Turn Wi-Fi off", false => "Turn Wi-Fi on", null => "Wi-Fi unavailable" };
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

    private async void PauseGameClicked(object? sender, RoutedEventArgs e)
    {
        if (_game is { } game) await RefreshAsync(ct => game.SetPausedAsync(!game.IsPaused, ct));
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
