using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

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
    private string? _windowBehaviorAppliedLaunchId;
    private bool _minimizedForGameLaunch;
    private bool _hiddenToTrayForGameLaunch;
    private WindowState _windowStateBeforeGameLaunch = WindowState.Normal;
    private LaunchWindowBehavior _launchWindowBehavior = LaunchWindowBehavior.Minimize;
    private AutoHdrMode _autoHdrMode = AutoHdrMode.Off;
    private IDisposable? _activeGameHdrScope;

    private void InitializeGameLaunchPresentation()
    {
        InitializeQuickResumePresentation();
        _viewModel.GameLauncher.LaunchChanged += MainGameLaunchChanged;
        _viewModel.ActionWarningRequested += ViewModel_ActionWarningRequested;
        InitializeGameReturnShortcut();
        Closed += (_, _) =>
        {
            _viewModel.GameLauncher.LaunchChanged -= MainGameLaunchChanged;
            _viewModel.ActionWarningRequested -= ViewModel_ActionWarningRequested;
            _launchLifetime?.Dispose();
            ReleaseActiveGameHdrScope();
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
            _finishedLaunchId = _handedOffLaunchId = _windowBehaviorAppliedLaunchId = null;
            _launchLifetime = new GameLaunchLifetimeWatch(ReturnHomeAfterGameLaunch);
        }
        if (_finishedLaunchId == snapshot.LaunchId) return;
        _launchLifetime?.Observe(snapshot);
        if (snapshot.IsTerminal)
        {
            if (snapshot.State == GameLaunchState.TimedOut && _handedOffLaunchId != snapshot.LaunchId)
            {
                // External/protocol launch was never observed as a tracked game window;
                // it may still be running, so clean up without stealing focus mid-game.
                _finishedLaunchId = snapshot.LaunchId;
                CancelDesktopGameLaunchWatch();
                return;
            }
            ReturnHomeAfterGameLaunch();
            if (snapshot.State == GameLaunchState.Failed
                && !string.IsNullOrWhiteSpace(snapshot.Detail)
                && !string.Equals(snapshot.Detail, LocalizationService.TranslateKey("GameLaunchRequestFailed"), StringComparison.Ordinal))
            {
                ShowAppNotice(snapshot.GameTitle, snapshot.Detail, System.Windows.Forms.ToolTipIcon.Warning, 5000);
            }
            return;
        }
        if (_windowBehaviorAppliedLaunchId != snapshot.LaunchId
            && snapshot.State is GameLaunchState.WaitingForClient or GameLaunchState.WaitingForGame
                or GameLaunchState.WaitingForAccount or GameLaunchState.GameObserved
                or GameLaunchState.WindowAvailable or GameLaunchState.Running)
        {
            _windowBehaviorAppliedLaunchId = snapshot.LaunchId;
            TryActivateGameAutoHdr();
            ApplyLaunchWindowBehavior();
        }
        if (_handedOffLaunchId == snapshot.LaunchId) return;
        if ((snapshot.State is GameLaunchState.WindowAvailable or GameLaunchState.Running)
            && snapshot.Process is { WindowHandle: not 0 })
        {
            // Keep the launcher alive behind the game even if Windows denies foreground handoff.
            _handedOffLaunchId = snapshot.LaunchId;
            CloseGameLaunchStatusWindow();
            TryActivateGameAutoHdr();
            _ = _viewModel.GameLauncher.HandOverToGameAsync(snapshot.LaunchId, new WindowInteropHelper(this).Handle);
            return;
        }
        // Fullscreen game launch cover scenes are exclusive to Console mode; Desktop launches silently in the background.
    }

    private void ApplyLaunchWindowBehavior()
    {
        if (_launchWindowBehavior == LaunchWindowBehavior.KeepOpen) return;
        if (WindowState != WindowState.Minimized)
            _windowStateBeforeGameLaunch = WindowState;
        if (_launchWindowBehavior == LaunchWindowBehavior.HideToTray)
        {
            _hiddenToTrayForGameLaunch = true;
            CloseGameHoverPreview();
            StopDesktopMediaStageTrailer();
            ClearDesktopDescription();
            Hide();
            UpdateOfferCarouselTimer();
            RefreshTrayMemory();
        }
        else if (_launchWindowBehavior == LaunchWindowBehavior.Minimize)
        {
            _minimizedForGameLaunch = true;
            WindowState = WindowState.Minimized;
        }
    }

    private void CancelDesktopGameLaunchWatch()
    {
        _launchLifetime?.Dispose();
        _launchLifetime = null;
        _windowBehaviorAppliedLaunchId = null;
        _minimizedForGameLaunch = false;
        _hiddenToTrayForGameLaunch = false;
        ReleaseActiveGameHdrScope();
        CloseGameLaunchStatusWindow();
    }

    private void TryActivateGameAutoHdr()
    {
        if (!DisplayProfileService.ShouldEnableForGames(_autoHdrMode) || _activeGameHdrScope is not null) return;
        var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        _activeGameHdrScope = DisplayProfileService.TryActivateTemporaryHdr(screen.DeviceName);
    }

    private void ReleaseActiveGameHdrScope()
    {
        var scope = _activeGameHdrScope;
        _activeGameHdrScope = null;
        scope?.Dispose();
    }

    private void ReturnHomeAfterGameLaunch()
    {
        _finishedLaunchId = _currentLaunchId;
        var restoreFromMinimize = _minimizedForGameLaunch;
        var restoreFromTray = _hiddenToTrayForGameLaunch;
        var targetState = _windowStateBeforeGameLaunch == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        CancelDesktopGameLaunchWatch();
        if (_controllerWindow is not null) return;
        if (_launchWindowBehavior == LaunchWindowBehavior.KeepOpen && !restoreFromMinimize && !restoreFromTray) return;
        _viewModel.ShowLibraryHomeCommand.Execute(null);
        Show();
        if (restoreFromMinimize || restoreFromTray || WindowState == WindowState.Minimized) WindowState = targetState;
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
    }

    private void CloseGameLaunchStatusWindow()
    {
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
