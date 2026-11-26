using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LauncherLess.Desktop.ViewModels;

namespace LauncherLess.Desktop.Presentation;

internal sealed class GameOverlayController : IDisposable
{
    private readonly MainWindow _launcherWindow;
    private readonly MainViewModel _viewModel;
    private readonly GameLaunchService _launcher;
    private readonly Dictionary<string, GameOverlayLayout> _layouts = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _timer;
    private readonly GameOverlayChord _chord = new();
    private GameOverlayShortcut _shortcut = GameOverlayShortcut.Default;
    private GameOverlayWindow? _overlay;
    private nint _foreground;
    private bool _enabled;
    private bool _disposed;

    internal bool ShowsFriends => _overlay?.ShowsFriends == true;

    internal GameOverlayController(MainWindow launcherWindow, MainViewModel viewModel)
    {
        _launcherWindow = launcherWindow;
        _viewModel = viewModel;
        _launcher = viewModel.GameLauncher;
        _timer = new DispatcherTimer(DispatcherPriority.Input, launcherWindow.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _timer.Tick += Poll;
        _launcher.LaunchChanged += LaunchChanged;
    }

    internal void Configure(bool enabled, GameOverlayShortcut shortcut)
    {
        if (_disposed) return;
        _enabled = enabled;
        _shortcut = shortcut;
        _chord.Reset();
        CloseOverlay(returnToGame: false);
        UpdateTimer();
    }

    private void LaunchChanged(GameLaunchSnapshot launch)
    {
        _ = _launcherWindow.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (launch.IsTerminal) _layouts.Remove(launch.LaunchId);
            if (_overlay is { } overlay && overlay.LaunchId == launch.LaunchId
                && (launch.State is not (GameLaunchState.WindowAvailable or GameLaunchState.Running)
                    || launch.Process?.WindowHandle != overlay.GameHandle))
                CloseOverlay(returnToGame: false);
            UpdateTimer();
        });
    }

    private void UpdateTimer()
    {
        if (_enabled && _launcher.HasOverlayTarget)
        {
            _timer.Start();
            return;
        }
        _timer.Stop();
        _foreground = 0;
        _chord.Reset();
    }

    private void Poll(object? sender, EventArgs e)
    {
        var foreground = GetForegroundWindow();
        if (_foreground != foreground)
        {
            _foreground = foreground;
            _chord.Reset();
        }

        if (_overlay is { } overlay)
        {
            if ((foreground != overlay.Handle && (overlay.WasActivated || foreground != overlay.GameHandle))
                || !overlay.FitToGame())
            {
                CloseOverlay(returnToGame: false);
                return;
            }
        }
        else if (!_launcher.IsOverlayWindow(foreground))
        {
            _chord.Reset();
            return;
        }

        var modifiers = ModifierKeys.None;
        if (IsDown(0x11)) modifiers |= ModifierKeys.Control;
        if (IsDown(0x12)) modifiers |= ModifierKeys.Alt;
        if (IsDown(0x10)) modifiers |= ModifierKeys.Shift;
        var hasKey = _shortcut.Key != Key.None;
        var keyDown = hasKey && IsDown(KeyInterop.VirtualKeyFromKey(_shortcut.Key));
        var matches = modifiers == _shortcut.Modifiers && (!hasKey || keyDown);
        // Right Alt can synthesize Ctrl on layouts that use AltGr.
        var conflicting = IsDown(0x5B) || IsDown(0x5C) || IsDown(0xA5)
            || (modifiers & ~_shortcut.Modifiers) != 0
            || (!hasKey && (matches || _chord.HasMatch) && HasNonModifierDown());
        if (!_chord.Update(modifiers == ModifierKeys.None && !keyDown, matches, conflicting)) return;

        if (_overlay is not null) CloseOverlay(returnToGame: true);
        else if (_launcher.FindOverlayTarget(foreground) is { } launch) OpenOverlay(launch);
    }

    private void OpenOverlay(GameLaunchSnapshot launch)
    {
        if (!_layouts.TryGetValue(launch.LaunchId, out var layout))
            _layouts[launch.LaunchId] = layout = new GameOverlayLayout();
        var game = _viewModel.Games.FirstOrDefault(game => game.Id == launch.GameId);
        var overlay = new GameOverlayWindow(launch, game, _shortcut, layout,
            _viewModel.Friends, _viewModel.ReadOverlayAchievementsAsync,
            () => new DesktopBrowserView(_viewModel.DatabaseLocation, inGameOverlay: true),
            () => CloseOverlay(returnToGame: true));
        _overlay = overlay;
        overlay.FriendsVisibilityChanged += _launcherWindow.UpdateFriendsActivity;
        overlay.Closed += (_, _) =>
        {
            if (ReferenceEquals(_overlay, overlay)) _overlay = null;
            overlay.FriendsVisibilityChanged -= _launcherWindow.UpdateFriendsActivity;
            _launcherWindow.UpdateFriendsActivity();
        };
        DesktopAccessibilityService.ApplyToSecondaryWindow(overlay, _launcherWindow);
        if (!overlay.FitToGame() || GetForegroundWindow() != overlay.GameHandle)
        {
            CloseOverlay(returnToGame: false);
            return;
        }
        overlay.Show();
        if (overlay.FitToGame(force: true)) overlay.Activate();
        else CloseOverlay(returnToGame: false);
    }

    private void CloseOverlay(bool returnToGame)
    {
        if (_overlay is not { } overlay) return;
        _overlay = null;
        if (returnToGame && GetForegroundWindow() == overlay.Handle)
            _launcher.TryFocusGame(overlay.LaunchId, out _);
        overlay.Close();
    }

    public void Dispose()
    {
        _disposed = true;
        _launcher.LaunchChanged -= LaunchChanged;
        _timer.Stop();
        _timer.Tick -= Poll;
        CloseOverlay(returnToGame: false);
    }

    private static bool HasNonModifierDown()
    {
        for (var key = 0x08; key <= 0xFE; key++)
            if (key is not (0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5) && IsDown(key))
                return true;
        return false;
    }

    private static bool IsDown(int virtualKey) => GetAsyncKeyState(virtualKey) < 0;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
