using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Presentation;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private GameLaunchScene? _launchOverlay;
    private GameLaunchCoverWindow? _launchCoverWindow;
    private GameLaunchLifetimeWatch? _launchLifetime;
    private string? _launchOverlayId;
    private string? _currentLaunchId;
    private string? _finishedLaunchId;
    private string? _handedOffLaunchId;
    private bool _minimizedForGameLaunch;

    private void LauncherLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => LauncherLaunchChanged(snapshot)));
            return;
        }
        if (_closed) return;
        if (_currentLaunchId != snapshot.LaunchId)
        {
            if (_currentLaunchId is not null && snapshot.State != GameLaunchState.Requested) return;
            RemoveLaunchOverlay();
            _launchLifetime?.Dispose();
            _currentLaunchId = snapshot.LaunchId;
            _finishedLaunchId = _handedOffLaunchId = null;
            _launchLifetime = new GameLaunchLifetimeWatch(ReturnHomeAfterGameLaunch);
        }
        if (_finishedLaunchId == snapshot.LaunchId) return;
        _launchLifetime?.Observe(snapshot);
        if (snapshot.IsTerminal)
        {
            _notice.Text = snapshot.Detail ?? LocalizationService.TranslateKey("GameLaunchEnded");
            AnnounceLaunchNotStarted(snapshot);
            ReturnHomeAfterGameLaunch();
            return;
        }
        // Evidence can briefly regress when a game recreates its window. Never reopen the cover.
        if (_handedOffLaunchId == snapshot.LaunchId) return;
        if ((snapshot.State is GameLaunchState.WindowAvailable or GameLaunchState.Running)
            && snapshot.Process is { WindowHandle: not 0 })
        {
            // Closing the cover must not depend on Windows granting foreground permission.
            // Keep the launcher alive behind the game even if that best-effort request fails.
            _handedOffLaunchId = snapshot.LaunchId;
            RemoveLaunchOverlay();
            _minimizedForGameLaunch = true;
            WindowState = WindowState.Minimized;
            _ = _vm.GameLauncher.HandOverToGameAsync(snapshot.LaunchId, new WindowInteropHelper(this).Handle);
            return;
        }
        ShowLaunchOverlay(snapshot);
    }

    private void ShowLaunchOverlay(GameLaunchSnapshot snapshot)
    {
        if (_launchOverlay is null || _launchOverlayId != snapshot.LaunchId)
        {
            RemoveLaunchOverlay();
            _launchOverlayId = snapshot.LaunchId;
            var game = _vm.Games.FirstOrDefault(item => item.Id == snapshot.GameId);
            _launchOverlay = new GameLaunchScene(game, snapshot.GameTitle, MotionEnabled,
                DismissLaunchOverlayByUser, ReturnToGame) { Tag = "console-game-launch" };
            _launchCoverWindow = new GameLaunchCoverWindow(this, _launchOverlay, DismissLaunchOverlayByUser);
            _shell.IsEnabled = false;
            _launchCoverWindow.Show();
        }
        _launchOverlay.Update(snapshot, snapshot.Process is { WindowHandle: not 0 });
        _launchCoverWindow?.SetAccountPrompt(snapshot.State == GameLaunchState.WaitingForAccount);
    }

    private void RemoveLaunchOverlay()
    {
        var cover = _launchCoverWindow;
        _launchCoverWindow = null;
        cover?.Close();
        _launchOverlay = null;
        _launchOverlayId = null;
        _shell.IsEnabled = _modal is null;
    }

    private void ReturnHomeAfterGameLaunch()
    {
        _finishedLaunchId = _currentLaunchId;
        _launchLifetime?.Dispose();
        _launchLifetime = null;
        RemoveLaunchOverlay();
        if (_closed) return;
        Dismiss();
        Show();
        if (_minimizedForGameLaunch || WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _minimizedForGameLaunch = false;
        Go("Inicio");
        Activate();
    }

    private void DismissLaunchOverlayByUser() => ReturnHomeAfterGameLaunch();

    private void BringLauncherToFront()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(BringLauncherToFront));
            return;
        }
        if (_closed) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!Activate())
        {
            _notice.Text = LocalizationService.TranslateKey("GameLaunchLauncherFocusRejected");
            _ = FlashWindow(new WindowInteropHelper(this).Handle, true);
        }
    }

    private void ReturnToGame()
    {
        Dismiss();
        _launchCoverWindow?.ReleaseForGame();
        if (!_vm.GameLauncher.TryFocusActiveGame(out var message))
        {
            _launchCoverWindow?.KeepCover();
            _notice.Text = message;
            BringLauncherToFront();
            return;
        }
        _handedOffLaunchId = _currentLaunchId;
        _minimizedForGameLaunch = true;
        RemoveLaunchOverlay();
        WindowState = WindowState.Minimized;
    }

    private async Task CloseActiveGameAsync()
    {
        Dismiss();
        var active = _vm.GameLauncher.ActiveGameLaunch;
        if (active is not { Process.WindowHandle: not 0 })
        {
            _notice.Text = LocalizationService.TranslateKey("GameLaunchWindowNotIdentified");
            return;
        }
        if (!DialogService.Confirm(this, "GameLaunchCloseConfirm", "GameLaunchCloseGame", "GameLaunchCloseGame", AppDialogKind.Warning))
            return;

        ShowClosingGame(active.GameTitle);
        var result = await _vm.GameLauncher.RequestNormalCloseActiveGameAsync();
        var forceClosed = false;
        if (result == GameCloseResult.StillRunning)
        {
            if (!DialogService.Confirm(this, "GameLaunchForceConfirm", "GameLaunchCloseGame", "GameLaunchForceClose", AppDialogKind.Warning))
            {
                RemoveClosingGame();
                _notice.Text = LocalizationService.TranslateKey("GameLaunchStillRunning");
                return;
            }
            result = _vm.GameLauncher.ForceCloseActiveGame();
            forceClosed = result == GameCloseResult.Closed;
        }
        RemoveClosingGame();

        _notice.Text = LocalizationService.TranslateKey(forceClosed ? "GameLaunchForceClosed" : result switch
        {
            GameCloseResult.Closed => "GameLaunchCloseRequested",
            GameCloseResult.StillRunning => "GameLaunchStillRunning",
            GameCloseResult.ProcessNotIdentified => "GameLaunchWindowNotIdentified",
            GameCloseResult.WindowUnavailable => "GameLaunchWindowUnavailable",
            GameCloseResult.Elevated => "GameLaunchElevated",
            GameCloseResult.AccessDenied => "GameLaunchAccessDenied",
            _ => "GameLaunchCloseFailed"
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool FlashWindow(IntPtr window, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool invert);
}
