using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private const int GameReturnHotKeyId = 0x4C4C;
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint VkL = 0x4C;
    private HwndSource? _gameReturnHotKeySource;
    private bool _gameReturnHotKeyRegistered;
    private GameLaunchCoverWindow? _gameLaunchStatusWindow;
    private GameLaunchLifetimeWatch? _launchLifetime;
    private string? _currentLaunchId;
    private string? _finishedLaunchId;
    private string? _handedOffLaunchId;
    private bool _keepGameLaunchStatusVisible;
    private bool _minimizedForGameLaunch;

    private void InitializeGameLaunchPresentation()
    {
        _viewModel.GameLauncher.LaunchChanged += MainGameLaunchChanged;
        _viewModel.ActionWarningRequested += ViewModel_ActionWarningRequested;
        InitializeGameReturnShortcut();
        Closed += (_, _) =>
        {
            _viewModel.GameLauncher.LaunchChanged -= MainGameLaunchChanged;
            _viewModel.ActionWarningRequested -= ViewModel_ActionWarningRequested;
            _launchLifetime?.Dispose();
            CloseGameLaunchStatusWindow();
            if (_gameReturnHotKeyRegistered && _gameReturnHotKeySource is { } source)
                UnregisterHotKey(source.Handle, GameReturnHotKeyId);
            _gameReturnHotKeyRegistered = false;
            _gameReturnHotKeySource?.RemoveHook(GameReturnHotKeyWindowProc);
            _gameReturnHotKeySource = null;
        };
    }

    private void ViewModel_ActionWarningRequested(object? sender, ViewModels.ActionWarningEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ViewModel_ActionWarningRequested(sender, e)));
            return;
        }
        ShowClientOrActionWarning(e.Title, e.Message, e.MissingClientStore);
    }

    internal void ShowClientOrActionWarning(string title, string message, string? missingClientStore = null)
    {
        if (_controllerWindow is { IsVisible: true }) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        if (ExternalClientAvailability.TryGetClientInfo(missingClientStore) is { } client)
        {
            var dialogTitle = LocalizationService.FormatKey("ExternalClientMissingTitle", client.DisplayName);
            var prompt = LocalizationService.FormatKey("ExternalClientMissingDownloadPrompt", message, client.DisplayName);
            var downloadAction = LocalizationService.FormatKey("ExternalClientDownloadAction", client.DisplayName);
            if (DialogService.Confirm(this, prompt, dialogTitle, downloadAction, AppDialogKind.Warning)
                && !ExternalClientAvailability.TryOpenDownloadPage(client.Store, out var openError)
                && !string.IsNullOrWhiteSpace(openError))
            {
                DialogService.Show(this, openError, dialogTitle, AppDialogButtons.OK, AppDialogKind.Warning);
            }
            return;
        }

        DialogService.Show(this, message, title, AppDialogButtons.OK, AppDialogKind.Warning);
    }

    private void InitializeGameReturnShortcut()
    {
        if (_gameReturnHotKeySource is not null) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        _gameReturnHotKeySource = HwndSource.FromHwnd(handle);
        _gameReturnHotKeySource?.AddHook(GameReturnHotKeyWindowProc);
        _gameReturnHotKeyRegistered = RegisterHotKey(handle, GameReturnHotKeyId,
            ModControl | ModAlt | ModShift, VkL);
    }

    private void MainGameLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => MainGameLaunchChanged(snapshot)));
            return;
        }
        if (_controllerWindow is not null) return;

        if (_currentLaunchId != snapshot.LaunchId)
        {
            if (_currentLaunchId is not null && snapshot.State != GameLaunchState.Requested) return;
            CloseGameLaunchStatusWindow();
            _launchLifetime?.Dispose();
            _currentLaunchId = snapshot.LaunchId;
            _finishedLaunchId = _handedOffLaunchId = null;
            _launchLifetime = new GameLaunchLifetimeWatch(ReturnHomeAfterGameLaunch);
        }
        if (_finishedLaunchId == snapshot.LaunchId) return;
        _launchLifetime?.Observe(snapshot);
        if (snapshot.IsTerminal)
        {
            ReturnHomeAfterGameLaunch();
            if (snapshot.State == GameLaunchState.Failed
                && !string.IsNullOrWhiteSpace(snapshot.Detail)
                && !string.Equals(snapshot.Detail, LocalizationService.TranslateKey("GameLaunchRequestFailed"), StringComparison.Ordinal))
            {
                ShowAppNotice(snapshot.GameTitle, snapshot.Detail, System.Windows.Forms.ToolTipIcon.Warning, 5000);
            }
            return;
        }
        if (_handedOffLaunchId == snapshot.LaunchId && !_keepGameLaunchStatusVisible) return;
        if ((snapshot.State is GameLaunchState.WindowAvailable or GameLaunchState.Running)
            && snapshot.Process is { WindowHandle: not 0 } && !_keepGameLaunchStatusVisible)
        {
            // Closing the cover must not depend on Windows granting foreground permission.
            // Keep the launcher alive behind the game even if that best-effort request fails.
            _handedOffLaunchId = snapshot.LaunchId;
            CloseGameLaunchStatusWindow();
            _minimizedForGameLaunch = true;
            WindowState = WindowState.Minimized;
            _ = _viewModel.GameLauncher.HandOverToGameAsync(snapshot.LaunchId, new WindowInteropHelper(this).Handle);
            return;
        }
        ShowGameLaunchStatus(snapshot);
    }

    private void CancelDesktopGameLaunchWatch()
    {
        _launchLifetime?.Dispose();
        _launchLifetime = null;
        _minimizedForGameLaunch = false;
        CloseGameLaunchStatusWindow();
    }

    private void ReturnHomeAfterGameLaunch()
    {
        _finishedLaunchId = _currentLaunchId;
        var restoreFromMinimize = _minimizedForGameLaunch;
        CancelDesktopGameLaunchWatch();
        if (_controllerWindow is not null) return;
        _viewModel.ShowLibraryHomeCommand.Execute(null);
        Show();
        if (restoreFromMinimize || WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ShowActiveGameStatus(GameLaunchSnapshot snapshot)
    {
        if (_controllerWindow is not null) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _currentLaunchId = snapshot.LaunchId;
        _finishedLaunchId = null;
        _launchLifetime?.Dispose();
        _launchLifetime = new GameLaunchLifetimeWatch(ReturnHomeAfterGameLaunch);
        _launchLifetime.Observe(snapshot);
        ShowGameLaunchStatus(snapshot);
        _keepGameLaunchStatusVisible = true;
        _gameLaunchStatusWindow?.Scene.Update(snapshot, snapshot.Process is { WindowHandle: not 0 }, showStatus: true);
    }

    private void ShowGameLaunchStatus(GameLaunchSnapshot snapshot)
    {
        if (_gameLaunchStatusWindow is null)
        {
            var game = _viewModel.Games.FirstOrDefault(item => item.Id == snapshot.GameId);
            var scene = new GameLaunchScene(game, snapshot.GameTitle,
                ConsoleReducedMotionToggle.IsChecked != true, ReturnHomeAfterGameLaunch, () =>
                {
                    _gameLaunchStatusWindow?.ReleaseForGame();
                    if (_viewModel.GameLauncher.TryFocusActiveGame(out var message))
                    {
                        _handedOffLaunchId = snapshot.LaunchId;
                        CloseGameLaunchStatusWindow();
                        _minimizedForGameLaunch = true;
                        WindowState = WindowState.Minimized;
                    }
                    else
                    {
                        _gameLaunchStatusWindow?.KeepCover();
                        _gameLaunchStatusWindow?.Scene.Update(snapshot, true, message);
                    }
                });
            _gameLaunchStatusWindow = new GameLaunchCoverWindow(this, scene, ReturnHomeAfterGameLaunch);
            _gameLaunchStatusWindow.Show();
        }
        _gameLaunchStatusWindow.Scene.Update(snapshot, snapshot.Process is { WindowHandle: not 0 }, showStatus: _keepGameLaunchStatusVisible);
        _gameLaunchStatusWindow.SetAccountPrompt(snapshot.State == GameLaunchState.WaitingForAccount);
    }

    private void CloseGameLaunchStatusWindow()
    {
        _keepGameLaunchStatusVisible = false;
        var window = _gameLaunchStatusWindow;
        _gameLaunchStatusWindow = null;
        window?.Close();
    }

    private IntPtr GameReturnHotKeyWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotKey || wParam.ToInt32() != GameReturnHotKeyId) return IntPtr.Zero;
        handled = true;
        ActivatePresentation();
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

}
