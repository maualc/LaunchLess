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
    private readonly GameOverlayVisibility _visibility = new();
    private GameOverlayShortcut _shortcut = GameOverlayShortcut.Default;
    private GameOverlayWindow? _overlay;
    private nint _foreground;
    private long? _retryActivationAt;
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
            if (launch.IsTerminal)
            {
                _layouts.Remove(launch.LaunchId);
                if (_overlay?.LaunchId == launch.LaunchId) CloseOverlay(returnToGame: false);
            }
            UpdateTimer();
        });
    }

    private void UpdateTimer()
    {
        if (!_disposed && _enabled && (_overlay is not null || _launcher.HasOverlayTarget))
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
        AdvanceTimers();

        var foreground = GetForegroundWindow();
        var foregroundChanged = _foreground != foreground;
        if (foregroundChanged)
        {
            _foreground = foreground;
            _chord.Reset();
        }

        if (_overlay is { } overlay)
        {
            if (!KeepOverlayOpen(overlay, foreground, foregroundChanged)) return;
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

    private void AdvanceTimers()
    {
        if (_layouts.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        var completed = false;
        foreach (var layout in _layouts.Values)
            if (layout.Timer.Advance(now)) completed = true;
        if (completed) OnTimerCompleted();
    }

    private void OnTimerCompleted()
    {
        _overlay?.RefreshTimerUi();
        if (!_viewModel.NotificationSoundEnabled) return;
        try { System.Media.SystemSounds.Exclamation.Play(); }
        catch (InvalidOperationException) { }
    }

    private bool KeepOverlayOpen(GameOverlayWindow overlay, nint foreground, bool foregroundChanged)
    {
        var focus = GetOverlayForeground(foreground, overlay);
        var hasBounds = focus != GameOverlayForeground.Other && overlay.FitToGame();
        var now = Environment.TickCount64;
        if (_visibility.ShouldClose(focus, hasBounds, now))
        {
            CloseOverlay(returnToGame: false);
            return false;
        }
        if (!hasBounds || focus == GameOverlayForeground.None) return false;
        var retryActivation = _retryActivationAt is { } retryAt && now >= retryAt;
        if (focus == GameOverlayForeground.Game && (foregroundChanged || retryActivation))
            overlay.RaiseWithoutActivation();
        if (retryActivation)
        {
            _retryActivationAt = null;
            if (focus == GameOverlayForeground.Game && GetForegroundWindow() == foreground)
                overlay.Activate();
        }
        return true;
    }

    private void OpenOverlay(GameLaunchSnapshot launch)
    {
        if (!_layouts.TryGetValue(launch.LaunchId, out var layout))
            _layouts[launch.LaunchId] = layout = new GameOverlayLayout();
        var game = _viewModel.Games.FirstOrDefault(game => game.Id == launch.GameId);
        var overlay = new GameOverlayWindow(launch, game, _shortcut, layout,
            _viewModel.Friends, _viewModel.ReadOverlayAchievementsAsync,
            () => new DesktopBrowserView(_viewModel.DatabaseLocation, inGameOverlay: true),
            () => new GameOverlaySteamChatView(_viewModel.GetSteamChatSessionAsync, _viewModel.GetSteamFriendChatProfileIdsAsync),
            () => CloseOverlay(returnToGame: true),
            OnTimerCompleted);
        _overlay = overlay;
        _visibility.Reset();
        overlay.FriendsVisibilityChanged += _launcherWindow.UpdateFriendsActivity;
        overlay.Closed += (_, _) =>
        {
            if (ReferenceEquals(_overlay, overlay)) _overlay = null;
            overlay.FriendsVisibilityChanged -= _launcherWindow.UpdateFriendsActivity;
            _launcherWindow.UpdateFriendsActivity();
            UpdateTimer();
        };
        DesktopAccessibilityService.ApplyToSecondaryWindow(overlay, _launcherWindow);
        if (!overlay.FitToGame() || GetOverlayForeground(GetForegroundWindow(), overlay) == GameOverlayForeground.Other)
        {
            CloseOverlay(returnToGame: false);
            return;
        }
        overlay.Show();
        _ = overlay.FitToGame(force: true);
        overlay.RaiseWithoutActivation();
        // Retry once after the focus transfer settles, while the tracked game is still in front.
        _retryActivationAt = Environment.TickCount64 + 150;
        if (GetOverlayForeground(GetForegroundWindow(), overlay) == GameOverlayForeground.Game)
            overlay.Activate();
    }

    private void CloseOverlay(bool returnToGame)
    {
        if (_overlay is not { } overlay) return;
        _overlay = null;
        _retryActivationAt = null;
        if (returnToGame && GetOverlayForeground(GetForegroundWindow(), overlay) == GameOverlayForeground.Overlay)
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

    private static GameOverlayForeground GetOverlayForeground(nint foreground, GameOverlayWindow overlay)
    {
        if (foreground == 0) return GameOverlayForeground.None;
        const uint getOwner = 4;
        for (var window = foreground; window != 0; window = GetWindow(window, getOwner))
        {
            if (window == overlay.Handle) return GameOverlayForeground.Overlay;
            if (window == overlay.GameHandle) return GameOverlayForeground.Game;
        }
        return GameOverlayForeground.Other;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
}

internal enum GameOverlayForeground { None, Game, Overlay, Other }

internal sealed class GameOverlayVisibility
{
    private const int TransitionGraceMilliseconds = 500;
    private long? _unstableSince;

    internal void Reset() => _unstableSince = null;

    internal bool ShouldClose(GameOverlayForeground foreground, bool hasGameBounds, long now)
    {
        if (foreground == GameOverlayForeground.Other) return true;
        if (foreground != GameOverlayForeground.None && hasGameBounds)
        {
            Reset();
            return false;
        }

        // Win32 can report no foreground window or unusable bounds during the same focus transfer.
        _unstableSince ??= now;
        return now - _unstableSince.Value >= TransitionGraceMilliseconds;
    }
}
