using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.ConsoleMode;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private ConsoleShellWindow? _activeConsoleShell;
    private bool _pendingUnifiedConsoleLaunch;

    private static bool IsDesktopApplicationLifetime =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime;

    /// <summary>
    /// Returns the currently visible top-level window to own modal dialogs.
    /// Prevents Avalonia crashes when LibraryWindow is hidden behind fullscreen ConsoleShellWindow.
    /// </summary>
    internal Window ActiveDialogOwner =>
        _activeConsoleShell is { IsVisible: true } shell ? shell : this;

    internal async Task ShowOwnedDialogAsync(Window dialog)
    {
        var owner = ActiveDialogOwner;
        if (owner.IsVisible)
            await dialog.ShowDialog(owner);
        else
            dialog.Show();
    }

    internal async Task<TResult?> ShowOwnedDialogAsync<TResult>(Window dialog)
    {
        var owner = ActiveDialogOwner;
        if (owner.IsVisible)
            return await dialog.ShowDialog<TResult>(owner);
        var tcs = new TaskCompletionSource<TResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => tcs.TrySetResult(default);
        dialog.Show();
        return await tcs.Task;
    }

    private void RequestToggleConsoleMode()
    {
        if (_activeConsoleShell is { } active)
        {
            active.Close();
            return;
        }
        _ = EnterUnifiedConsoleModeAsync();
    }

    private void RequestConsoleModeState(bool enabled)
    {
        if (enabled)
        {
            _ = EnterUnifiedConsoleModeAsync();
        }
        else if (_activeConsoleShell is { } active)
        {
            active.Close();
        }
        else
        {
            SetConsoleMode(false);
        }
    }

    internal async Task EnterUnifiedConsoleModeAsync()
    {
        if (_closed) return;

        if (_activeConsoleShell is { } existing)
        {
            if (!existing.IsConsoleLoading) existing.WindowState = WindowState.FullScreen;
            existing.Show();
            existing.Activate();
            return;
        }

        if (_session is not { } session || _paths is not { } paths)
        {
            _pendingUnifiedConsoleLaunch = true;
            return;
        }

        _pendingUnifiedConsoleLaunch = false;
        _tray?.SetMinimizedToTray(false);

        var shell = new ConsoleShellWindow(
            session.Store,
            paths,
            _coreServices,
            _downloads,
            _quickControls,
            session,
            _compatibility,
            _notifications,
            () => _notificationSoundEnabled);
        _activeConsoleShell = shell;

        shell.PlayGameRequested += game =>
        {
            var entry = _entries.FirstOrDefault(x => x.GameId == game.Id);
            if (entry is null) return;
            shell.ShowGameLaunchScene(game.Title, "Preparing Linux / Proton runtime…", game.CoverPath);
            _gamesView.SelectedItem = entry;
            UpdateSelection();
            PlayGame();
            DispatcherTimer.RunOnce(() => shell.HideGameLaunchScene(), TimeSpan.FromSeconds(2));
        };
        shell.InstallGameRequested += game =>
        {
            var entry = _entries.FirstOrDefault(x => x.GameId == game.Id);
            if (entry is null) return;
            _gamesView.SelectedItem = entry;
            UpdateSelection();
            InstallClicked(null, new RoutedEventArgs());
        };
        shell.CloudSavesRequested += game =>
        {
            var entry = _entries.FirstOrDefault(x => x.GameId == game.Id);
            if (entry is null) return;
            _gamesView.SelectedItem = entry;
            UpdateSelection();
            CloudSavesClicked(null, new RoutedEventArgs());
        };
        shell.GameOptionsRequested += game =>
        {
            var entry = _entries.FirstOrDefault(x => x.GameId == game.Id);
            if (entry is null) return;
            _gamesView.SelectedItem = entry;
            UpdateSelection();
            CompatibilityClicked(null, new RoutedEventArgs());
        };
        shell.QuickMenuRequested += () => ShowGameOverlayOrQuickMenu();
        shell.OpenOffersRequested += () => OffersClicked(null, new RoutedEventArgs());
        shell.OpenDownloadsRequested += () => DownloadsClicked(null, new RoutedEventArgs());
        shell.OpenConnectionsRequested += () => ConnectionsClicked(null, new RoutedEventArgs());
        shell.OpenCapturesRequested += () => CapturesClicked(null, new RoutedEventArgs());
        shell.OpenSettingsRequested += () => SettingsClicked(null, new RoutedEventArgs());
        shell.SwitchProfileRequested += async profileId =>
        {
            try
            {
                if (_closed) return;
                await RefreshLibraryAsync();
                if (!_closed && ReferenceEquals(_activeConsoleShell, shell))
                    await shell.ReloadLibraryAsync();
            }
            catch { }
        };

        var wasGamepadRunning = _gamepadTimer.IsEnabled;
        if (wasGamepadRunning) _gamepadTimer.Stop();
        _desktopLocalMusicPlayer?.Stop();
        CloseDesktopPopovers();
        _ambientMusic.Apply(_musicSettings, inConsole: false, paused: true);

        shell.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeConsoleShell, shell))
                _activeConsoleShell = null;

            if (_closed) return;

            if (Environment.GetEnvironmentVariable("LAUNCHLESS_GAMESCOPE_SESSION") == "1")
            {
                Close();
                return;
            }

            SetConsoleMode(false);
            Show();
            WindowState = WindowState.Normal;
            Activate();
            if (wasGamepadRunning && _gamepad is not null)
                _gamepadTimer.Start();
            _gamepadBaseline = true;
            _ = RefreshLibraryAsync();
            _ = LoadConsoleMusicAsync();
        };

        if (IsDesktopApplicationLifetime)
            Hide();

        shell.Show();
        shell.Activate();
        await Task.CompletedTask;
    }

    private async Task CompletePendingConsoleStartupAsync()
    {
        if (_closed) return;
        if ((_pendingUnifiedConsoleLaunch || _startupRequest.ConsoleMode == true) && IsDesktopApplicationLifetime)
        {
            await EnterUnifiedConsoleModeAsync();
        }
    }
}
