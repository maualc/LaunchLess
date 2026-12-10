using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private static readonly TimeSpan ActivatedReloadSuppressionWindow = TimeSpan.FromMilliseconds(1500);

    private GameLaunchScene? _launchOverlay;
    private GameLaunchCoverWindow? _launchCoverWindow;
    private GameLaunchLifetimeWatch? _launchLifetime;
    private string? _launchOverlayId;
    private string? _currentLaunchId;
    private string? _finishedLaunchId;
    private string? _handedOffLaunchId;
    private bool _minimizedForGameLaunch;
    private ConsoleLaunchReturnContext? _launchReturnContext;
    private CancellationTokenSource? _launchReturnRestoreCts;
    private GameLaunchState? _lastTerminalLaunchState;
    private DateTimeOffset _suppressActivatedReloadUntilUtc;
    private bool _returningFromGameLaunch;

    internal IForegroundRestorePlatform? ForegroundRestorePlatformForTesting { get; set; }
    internal TimeSpan[]? ForegroundRestoreRetryDelaysForTesting { get; set; }
    internal int ActivatedReloadCountForTesting { get; private set; }
    internal ConsoleLaunchReturnContext? CurrentLaunchReturnContextForTesting => _launchReturnContext;
    internal LaunchReturnOutcome? LastLaunchReturnOutcomeForTesting { get; private set; }

    private bool ShouldSuppressActivatedReload() =>
        _returningFromGameLaunch || DateTimeOffset.UtcNow < _suppressActivatedReloadUntilUtc;

    private void CaptureLaunchReturnContext(Game game, GameCopy copy)
    {
        var monitorBounds = _presentationMonitor?.Bounds ?? System.Drawing.Rectangle.Empty;
        _launchReturnContext = new ConsoleLaunchReturnContext(
            LaunchId: string.Empty,
            GameId: game.Id,
            CopyId: copy.Id,
            Screen: string.IsNullOrWhiteSpace(_screen) ? "Inicio" : _screen,
            DetailGameId: _detail?.Id,
            FocusedGameId: _focusedGame ?? _detail?.Id ?? game.Id,
            LibraryPage: _page,
            ScrollOffset: _bodyScroll.VerticalOffset,
            ActiveFilterPresetId: _filter.Id,
            MonitorBounds: monitorBounds,
            LaunchedAtUtc: DateTimeOffset.UtcNow,
            LaunchMethod: GameLaunchReturnDiagnostics.ClassifyLaunchMethod(copy));
    }

    private ConsoleLaunchReturnContext CreateFallbackLaunchReturnContext(GameLaunchSnapshot snapshot)
    {
        var game = _games.FirstOrDefault(item => item.Id == snapshot.GameId)
            ?? _vm.AllLibraryGames.FirstOrDefault(item => item.Id == snapshot.GameId);
        var copy = game?.Copies.FirstOrDefault(item => item.Id == snapshot.GameCopyId) ?? game?.Copies.FirstOrDefault();
        var monitorBounds = _presentationMonitor?.Bounds ?? System.Drawing.Rectangle.Empty;
        return new ConsoleLaunchReturnContext(
            LaunchId: snapshot.LaunchId,
            GameId: snapshot.GameId,
            CopyId: snapshot.GameCopyId,
            Screen: string.IsNullOrWhiteSpace(_screen) ? "Inicio" : _screen,
            DetailGameId: _detail?.Id,
            FocusedGameId: _focusedGame ?? _detail?.Id ?? snapshot.GameId,
            LibraryPage: _page,
            ScrollOffset: _bodyScroll.VerticalOffset,
            ActiveFilterPresetId: _filter.Id,
            MonitorBounds: monitorBounds,
            LaunchedAtUtc: DateTimeOffset.UtcNow,
            LaunchMethod: GameLaunchReturnDiagnostics.ClassifyLaunchMethod(copy));
    }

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
            _lastTerminalLaunchState = null;
            _launchReturnContext = _launchReturnContext is { } existing && existing.GameId == snapshot.GameId
                ? existing with { LaunchId = snapshot.LaunchId, CopyId = snapshot.GameCopyId }
                : CreateFallbackLaunchReturnContext(snapshot);
            _launchLifetime = new GameLaunchLifetimeWatch(ReturnHomeAfterGameLaunch);
        }
        if (_finishedLaunchId == snapshot.LaunchId) return;
        _launchLifetime?.Observe(snapshot);
        if (snapshot.IsTerminal)
        {
            _lastTerminalLaunchState = snapshot.State;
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

        var context = _launchReturnContext;
        _launchReturnContext = null;
        var terminalState = _lastTerminalLaunchState;
        _lastTerminalLaunchState = null;

        _returningFromGameLaunch = true;
        _suppressActivatedReloadUntilUtc = DateTimeOffset.UtcNow.Add(ActivatedReloadSuppressionWindow);

        DismissAllModals();
        Show();
        if (_minimizedForGameLaunch || WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _minimizedForGameLaunch = false;

        RestoreConsoleViewFromContext(context);
        ReacquireConsoleInputAndFocus();

        _launchReturnRestoreCts?.Cancel();
        _launchReturnRestoreCts?.Dispose();
        _launchReturnRestoreCts = new CancellationTokenSource();
        var ct = _launchReturnRestoreCts.Token;
        _ = CompleteLaunchReturnAsync(context, terminalState, ct);
    }

    private void RestoreConsoleViewFromContext(ConsoleLaunchReturnContext? context)
    {
        if (context is null)
        {
            Go(_screen is "Inicio" or "Biblioteca" or SurpriseScreen ? _screen : "Inicio");
            return;
        }

        var targetScreen = string.IsNullOrWhiteSpace(context.Screen) ? "Inicio" : context.Screen;
        _achievementPage = false;
        _achievementFromHome = false;
        _achievementFromTrophyLibrary = false;

        if (context.DetailGameId is { } detailId)
        {
            var detailGame = _games.FirstOrDefault(g => g.Id == detailId)
                ?? _vm.AllLibraryGames.FirstOrDefault(g => g.Id == detailId);
            if (detailGame is not null)
            {
                _screen = targetScreen;
                _detail = detailGame;
                _focusedGame = context.FocusedGameId ?? detailGame.Id;
                _page = Math.Max(0, context.LibraryPage);
                _viewScrollOffsets[CurrentScrollKey] = Math.Max(0, context.ScrollOffset);
                Render();
                RestoreBodyScrollPosition(Math.Max(0, context.ScrollOffset));
                return;
            }
        }

        _detail = null;
        _screen = targetScreen;
        _focusedGame = context.FocusedGameId;
        _page = Math.Max(0, context.LibraryPage);

        if (targetScreen is "Inicio" or "Biblioteca")
        {
            var visibleGames = GetVisibleGames(targetScreen);
            var index = context.FocusedGameId is { } focusedId
                ? visibleGames.FindIndex(g => g.Id == focusedId)
                : -1;
            _pendingViewPosition = new ControllerViewPosition(
                index >= 0 ? visibleGames[index].StableId : null,
                index,
                _page,
                Math.Max(0, context.ScrollOffset),
                _filter);
            Render();
            RestoreBodyScrollPosition(Math.Max(0, context.ScrollOffset));
        }
        else
        {
            Go(targetScreen);
        }
    }

    private void ReacquireConsoleInputAndFocus()
    {
        _input.RequireRelease();
        _input.RequestImmediateDeviceScan();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed) UpdateConsoleFocus(animateTransition: false);
        }));
    }

    private async Task CompleteLaunchReturnAsync(
        ConsoleLaunchReturnContext? context,
        GameLaunchState? terminalState,
        CancellationToken cancellationToken)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var expectedBounds = context is { MonitorBounds.IsEmpty: false }
                ? context.MonitorBounds
                : (System.Drawing.Rectangle?)null;

            var restore = await ForegroundWindowRestorer.RestoreAsync(
                hwnd,
                expectedMonitorBounds: expectedBounds,
                onDisplayChanged: _ =>
                {
                    if (_closed) return;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_closed) return;
                        var screen = Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
                        SetMonitor(screen);
                        UpdateConsoleFocus(animateTransition: false);
                    }));
                },
                shouldAbort: () => _closed,
                platform: ForegroundRestorePlatformForTesting,
                retryDelays: ForegroundRestoreRetryDelaysForTesting,
                cancellationToken: cancellationToken);

            if (_closed || cancellationToken.IsCancellationRequested) return;

            if (!restore.Succeeded)
            {
                _notice.Text = !string.IsNullOrEmpty(restore.BlockingProcessName)
                    ? LocalizationService.FormatKey("GameLaunchLauncherFocusBlockedBy", restore.BlockingProcessName)
                    : LocalizationService.TranslateKey("GameLaunchLauncherFocusRejected");
            }
            else
            {
                Activate();
            }

            _input.RequestImmediateDeviceScan();
            var outcome = new LaunchReturnOutcome(
                LaunchId: context?.LaunchId ?? _finishedLaunchId ?? string.Empty,
                GameId: context?.GameId ?? 0,
                LaunchMethod: context?.LaunchMethod ?? LaunchReturnMethod.Direct,
                ExitReason: GameLaunchReturnDiagnostics.ClassifyExitReason(terminalState, restore.ClientDialogDetected),
                DisplayChanged: restore.DisplayChanged,
                ForegroundAttempts: restore.Attempts,
                RestoreLatencyMs: restore.ElapsedMs,
                BlockingProcessName: restore.BlockingProcessName,
                GamepadReacquired: _input.HasGamepad || restore.Succeeded,
                FocusRestored: restore.Succeeded,
                RecordedAtUtc: DateTimeOffset.UtcNow);
            LastLaunchReturnOutcomeForTesting = GameLaunchReturnDiagnostics.Record(outcome);

            if (context is { GameId: > 0 })
                await RefreshPlayedGameIncrementalAsync(context.GameId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _returningFromGameLaunch = false;
        }
    }

    private async Task RefreshPlayedGameIncrementalAsync(long gameId, CancellationToken cancellationToken)
    {
        try
        {
            var latestGames = await _library.LoadForConsoleAsync(_partial, _filter, _libraryCompatibleOnly);
            if (_closed || cancellationToken.IsCancellationRequested) return;
            var updated = latestGames.FirstOrDefault(g => g.Id == gameId);
            if (updated is null) return;

            _lastLoadedStoreChangeRevision = _store.ChangeRevision;
            var index = _games.FindIndex(g => g.Id == gameId);
            if (index >= 0) _games[index] = updated;
            if (_detail is { Id: var detailId } && detailId == gameId)
            {
                _detail = updated;
                if (_modal is null && !_achievementPage) Details(updated);
            }
            else if (ShowingHome && _focusedGame == gameId)
            {
                Preview(updated);
            }
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("LaunchReturn", "Incremental post-launch game refresh failed", error);
        }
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
        _suppressActivatedReloadUntilUtc = DateTimeOffset.UtcNow.Add(ActivatedReloadSuppressionWindow);
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _ = BringLauncherToFrontAsync();
    }

    private async Task BringLauncherToFrontAsync()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var restore = await ForegroundWindowRestorer.RestoreAsync(
            hwnd,
            expectedMonitorBounds: _presentationMonitor?.Bounds,
            onDisplayChanged: _ =>
            {
                if (_closed) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closed) SetMonitor(Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle));
                }));
            },
            shouldAbort: () => _closed,
            platform: ForegroundRestorePlatformForTesting,
            retryDelays: ForegroundRestoreRetryDelaysForTesting);

        if (_closed) return;
        if (!restore.Succeeded)
        {
            _notice.Text = !string.IsNullOrEmpty(restore.BlockingProcessName)
                ? LocalizationService.FormatKey("GameLaunchLauncherFocusBlockedBy", restore.BlockingProcessName)
                : LocalizationService.TranslateKey("GameLaunchLauncherFocusRejected");
        }
        else
        {
            Activate();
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

    private Task<bool> ShowConsoleConfirmModalAsync(string messageKey, string titleKey, string confirmKey)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = new StackPanel { Margin = new Thickness(0) };
        panel.Children.Add(Text(titleKey, 26));
        panel.Children.Add(Text(messageKey, 20));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 18, 0, 0) };
        var confirmButton = Button(confirmKey, () =>
        {
            completion.TrySetResult(true);
            Dismiss();
        });
        var cancelButton = Button("GameLaunchCloseCancel", () =>
        {
            completion.TrySetResult(false);
            Dismiss();
        });
        cancelButton.Margin = new Thickness(12, 0, 0, 0);
        actions.Children.Add(confirmButton);
        actions.Children.Add(cancelButton);
        panel.Children.Add(actions);
        panel.Unloaded += (_, _) => completion.TrySetResult(false);
        ShowModal(panel, backRow: false, width: 680);
        if (_modal is not null) _modal.Tag = new Action(() => completion.TrySetResult(false));
        return completion.Task;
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
        if (!await ShowConsoleConfirmModalAsync("GameLaunchCloseConfirm", "GameLaunchCloseGame", "GameLaunchCloseGame"))
            return;

        ShowClosingGame(active.GameTitle);
        var result = await _vm.GameLauncher.RequestNormalCloseActiveGameAsync();
        var forceClosed = false;
        if (result == GameCloseResult.StillRunning)
        {
            if (!await ShowConsoleConfirmModalAsync("GameLaunchForceConfirm", "GameLaunchCloseGame", "GameLaunchForceClose"))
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
}
