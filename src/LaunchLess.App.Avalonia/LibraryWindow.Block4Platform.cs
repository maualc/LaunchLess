using System.Globalization;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Overlay;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private readonly InAppNotificationCenter _notifications = new();
    private AvaloniaInAppNotificationHost? _notificationHost;
    private DispatcherTimer? _notificationPumpTimer;
    private DispatcherTimer? _externalGameTimer;
    private LinuxUiSoundPlayer? _notificationSounds;
    private PerformanceHudWindow? _performanceHud;
    private PerformanceHudSettings _hudSettings = PerformanceHudSettings.Default;
    private LinuxExternalGameMatch? _detectedExternalGame;
    private DateTimeOffset _detectedExternalGameUtc;
    private bool _externalScanBusy;
    private bool _notificationSoundEnabled = true;
    private bool _notificationSessionSummaryEnabled = true;
    private bool _notificationDownloadCompleteEnabled = true;
    private bool _notificationDownloadFailedEnabled = true;
    private int _notificationDurationSeconds = 6;
    private bool _reducedMotionEnabled;
    private bool _overlayEnabled = true;
    private bool _startupUpdateCheckStarted;

    private void InitializeBlock4NotificationHost()
    {
        if (_notificationHost is not null) return;
        if (this.FindControl<Grid>("NotificationHostLayer") is not { } layer) return;

        _notificationHost = new AvaloniaInAppNotificationHost(
            _notifications,
            topOffset: 18,
            canShow: CanDesktopPresentNotification,
            findGame: FindCachedGameById,
            motionEnabled: () => !_reducedMotionEnabled,
            soundEnabled: () => _notificationSoundEnabled,
            playSound: PlayNotificationSound);
        layer.Children.Add(_notificationHost);

        _notificationPumpTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _notificationPumpTimer.Tick -= OnNotificationPumpTick;
        _notificationPumpTimer.Tick += OnNotificationPumpTick;
        _notificationPumpTimer.Start();
    }

    private void StartBlock4PlatformServices()
    {
        if (_paths is { } paths && _notificationSounds is null)
            _notificationSounds = new LinuxUiSoundPlayer(paths.CacheDirectory);

        _externalGameTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _externalGameTimer.Tick -= OnExternalGamePollTick;
        _externalGameTimer.Tick += OnExternalGamePollTick;
        if (!_externalGameTimer.IsEnabled)
            _externalGameTimer.Start();

        if (!_startupUpdateCheckStarted)
        {
            _startupUpdateCheckStarted = true;
            _ = MaybeCheckUpdatesOnStartupAsync();
        }
    }

    private void ApplyBlock4Preferences(IReadOnlyDictionary<string, string> prefs)
    {
        _notificationSoundEnabled = NotificationPreferences.IsOn(prefs.GetValueOrDefault(NotificationPreferences.Sound));
        _notificationSessionSummaryEnabled = NotificationPreferences.IsOn(prefs.GetValueOrDefault(NotificationPreferences.SessionSummary));
        _notificationDownloadCompleteEnabled = NotificationPreferences.IsOn(prefs.GetValueOrDefault(NotificationPreferences.DownloadCompleted));
        _notificationDownloadFailedEnabled = NotificationPreferences.IsOn(prefs.GetValueOrDefault(NotificationPreferences.DownloadFailed));
        _notificationDurationSeconds = int.TryParse(prefs.GetValueOrDefault("notifications.durationSeconds"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs)
            ? Math.Clamp(secs, 2, 20)
            : 6;
        _reducedMotionEnabled = string.Equals(prefs.GetValueOrDefault("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
        _overlayEnabled = !string.Equals(prefs.GetValueOrDefault("gameOverlay.enabled"), "false", StringComparison.OrdinalIgnoreCase);

        if (_notificationSounds is not null)
        {
            _notificationSounds.Enabled = !string.Equals(prefs.GetValueOrDefault("audio.ui.enabled"), "false", StringComparison.OrdinalIgnoreCase);
            if (double.TryParse(prefs.GetValueOrDefault("audio.ui.volume"), NumberStyles.Float, CultureInfo.InvariantCulture, out var uiVol) && double.IsFinite(uiVol))
                _notificationSounds.Volume = Math.Clamp(uiVol > 1.5 ? uiVol / 100d : uiVol, 0.0, 1.0);
        }

        var hud = PerformanceHudSettings.FromPreferences(prefs);
        ApplyPerformanceHudLive(hud);
    }

    private bool CanDesktopPresentNotification() =>
        !_closed
        && IsVisible
        && WindowState != WindowState.Minimized
        && _activeConsoleShell is null
        && !_consoleSearch.IsVisible
        && _quickMenu is null
        && _gameOverlayDialog is null;

    private Game? FindCachedGameById(long gameId) =>
        _entries.FirstOrDefault(e => e.GameId == gameId)?.Game;

    private void PlayNotificationSound(InAppNotificationKind kind)
    {
        if (!_notificationSoundEnabled) return;
        _notificationSounds?.Play(kind == InAppNotificationKind.Warning ? UiSound.Back : UiSound.Confirm);
    }

    private void OnNotificationPumpTick(object? sender, EventArgs e)
    {
        if (_closed) return;

        var now = DateTimeOffset.UtcNow;
        var minimizedToTray = !IsVisible && _activeConsoleShell is null;
        if (minimizedToTray)
        {
            if (_notifications.Pending > 0)
            {
                var pending = _notifications.TakeQueued(_ => true, now);
                foreach (var item in pending)
                {
                    var body = item.Kind == InAppNotificationKind.Session && item.DurationSeconds is { } secs
                        ? $"{LocalizationService.TranslateKey("NotificationThisSession")}: {Game.FormatDuration(secs)}"
                        : item.Message ?? "";
                    _ = LinuxShellIntegration.TryNotifyAsync(item.Title, body, _closing.Token);
                }
            }
            return;
        }

        var canShow = _activeConsoleShell is { } shell
            ? shell.CanPresentInAppNotification
            : CanDesktopPresentNotification();

        _ = _notifications.Pump(now, canShow);
        if (_activeConsoleShell is { } activeShell)
            activeShell.RefreshNotificationHost();
        else
            _notificationHost?.RefreshNow();
    }

    internal void EnqueueNotice(string key, string title, string? message = null, Action? onClick = null, string? actionHint = null)
    {
        if (_closed || string.IsNullOrWhiteSpace(title)) return;
        _notifications.Enqueue(new InAppNotification(key, InAppNotificationKind.Notice, title, message)
        {
            Hold = TimeSpan.FromSeconds(_notificationDurationSeconds),
            OnClick = onClick,
            ActionHint = actionHint
        }, DateTimeOffset.UtcNow);
    }

    internal void EnqueueWarning(string key, string title, string? message = null, Action? onClick = null, string? actionHint = null)
    {
        if (_closed || string.IsNullOrWhiteSpace(title)) return;
        _notifications.Enqueue(new InAppNotification(key, InAppNotificationKind.Warning, title, message)
        {
            Hold = TimeSpan.FromSeconds(Math.Max(_notificationDurationSeconds, 6)),
            OnClick = onClick,
            ActionHint = actionHint
        }, DateTimeOffset.UtcNow);
    }

    internal void EnqueueSessionSummary(LibraryEntry entry, long durationSeconds)
    {
        if (_closed || !_notificationSessionSummaryEnabled || durationSeconds < 5) return;
        var totalSeconds = (entry.Game?.PlaytimeSeconds ?? 0) + durationSeconds;
        _notifications.Enqueue(new InAppNotification(
            Key: $"session:{entry.GameId ?? 0}:{entry.Title}",
            Kind: InAppNotificationKind.Session,
            Title: entry.Title,
            GameId: entry.GameId,
            DurationSeconds: durationSeconds,
            TotalSeconds: totalSeconds)
        {
            Hold = TimeSpan.FromSeconds(Math.Max(_notificationDurationSeconds, 7))
        }, DateTimeOffset.UtcNow);
    }

    // ==================== Live Native Performance HUD ====================

    internal void ApplyPerformanceHudLive(PerformanceHudSettings settings)
    {
        _hudSettings = settings ?? PerformanceHudSettings.Default;
        if (_closed) return;

        if (!_hudSettings.Enabled)
        {
            _performanceHud?.ApplySettings(_hudSettings);
            return;
        }

        var activeGameTitle = _gameSession is not null
            ? (_entries.FirstOrDefault(e => e.GameId == _gameSession.GameId)?.Title ?? (_gamesView.SelectedItem as LibraryEntry)?.Title)
            : _detectedExternalGame?.Title;

        if (activeGameTitle is not null)
        {
            _performanceHud ??= new PerformanceHudWindow(_hudSettings);
            _performanceHud.ApplySettings(_hudSettings);
            if (!_performanceHud.IsAttached)
            {
                var startedUtc = _gameSession is not null
                    ? DateTimeOffset.UtcNow - _gameSession.ElapsedPlayed
                    : _detectedExternalGameUtc;
                _performanceHud.Attach(activeGameTitle, startedUtc, () => _gamepad?.BatteryPercentage());
            }
        }
        else
        {
            _performanceHud?.ApplySettings(_hudSettings);
        }
    }

    private void AttachPerformanceHud(string? gameTitle, DateTimeOffset startedUtc)
    {
        if (_closed) return;
        if (!_hudSettings.Enabled) return;
        _performanceHud ??= new PerformanceHudWindow(_hudSettings);
        _performanceHud.ApplySettings(_hudSettings);
        _performanceHud.Attach(gameTitle, startedUtc, () => _gamepad?.BatteryPercentage());
    }

    private void DetachPerformanceHud()
    {
        _performanceHud?.Detach();
    }

    // ==================== External Game Detection ====================

    private async void OnExternalGamePollTick(object? sender, EventArgs e)
    {
        if (_closed || _finishingBeforeClose || _externalScanBusy || !_overlayEnabled || _gameSession is not null)
            return;

        _externalScanBusy = true;
        try
        {
            var current = _detectedExternalGame;
            if (current is not null)
            {
                var stillAlive = await Task.Run(() => LinuxExternalGameDetector.IsMatchAlive(current), _closing.Token);
                if (!stillAlive && !_closed)
                {
                    _detectedExternalGame = null;
                    _coreServices?.SyncCoordinator.NotifyGameStopped($"external:{current.Pid}");
                    DetachPerformanceHud();
                    _status.Text = Loc.F("UiExternalGameEnded", "External game finished: {0}.", current.Title);
                }
                return;
            }

            var games = _entries.Select(entry => entry.Game).Where(g => g is not null).Select(g => g!).ToArray();
            var detected = await Task.Run(() => LinuxExternalGameDetector.DetectRunningGames(games), _closing.Token);
            if (_closed || _gameSession is not null || detected.Count == 0) return;

            var match = detected[0];
            _detectedExternalGame = match;
            _detectedExternalGameUtc = DateTimeOffset.UtcNow;
            _coreServices?.SyncCoordinator.NotifyGameStarted($"external:{match.Pid}");
            AttachPerformanceHud(match.Title, _detectedExternalGameUtc);
            _status.Text = Loc.F("UiExternalGameDetected", "External game detected: {0} (overlay ready).", match.Title);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("ExternalGameDetector", "External game poll failed.", ex);
        }
        finally
        {
            _externalScanBusy = false;
        }
    }

    // ==================== Tray DBusMenu Recent Games ====================

    private void UpdateTrayRecentGames()
    {
        if (_tray is null || _closed) return;
        var recent = _entries
            .Where(e => e.GameId is > 0 && e.CanPlay && e.Game is not null)
            .OrderByDescending(e => e.Game!.LastPlayedAtUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(e => e.Game!.PlaytimeSeconds)
            .Take(5)
            .Select(e => new TrayRecentGame(e.GameId!.Value, e.Title))
            .ToArray();
        _tray.UpdateRecentGames(recent);
    }

    private void LaunchRecentGameFromTray(long gameId)
    {
        if (_closed || _busy || _gameSession is not null) return;
        var entry = _entries.FirstOrDefault(e => e.GameId == gameId && e.CanPlay);
        if (entry is null) return;
        _tray?.SetMinimizedToTray(false);
        WindowState = WindowState.Normal;
        Show();
        Activate();
        _gamesView.SelectedItem = entry;
        UpdateSelection();
        PlayGame();
    }

    // ==================== Updates with Notes & Startup Check ====================

    private async Task OpenUpdatesDialogAsync(AppReleaseInfo? preloadedRelease = null)
    {
        if (_session is not { } session || _gameSession is not null || _closed || _updateDialog is not null)
            return;
        await RunLibraryOperationAsync(async () =>
        {
            var dialog = new UpdateWindow(session.DataRoot, session.Store, preloadedRelease);
            _updateDialog = dialog;
            _gamepadBaseline = true;
            try { await dialog.ShowDialog(this); }
            finally
            {
                _updateDialog = null;
                if (!_closed) _gamesView.Focus();
            }
        });
    }

    private async Task MaybeCheckUpdatesOnStartupAsync()
    {
        if (_session is not { } session || _closed) return;
        try
        {
            var pref = await session.Store.GetPreferenceAsync(AppUpdateService.CheckOnStartupPreference, _closing.Token);
            if (string.Equals(pref, "false", StringComparison.OrdinalIgnoreCase)) return;

            await Task.Delay(TimeSpan.FromSeconds(5), _closing.Token);
            if (_closed || _gameSession is not null) return;

            var channel = LinuxAppImageUpdater.GetChannel(AppContext.BaseDirectory);
            using var service = new AppUpdateService(session.DataRoot, channel: channel);
            var result = await service.CheckForUpdatesAsync(ct: _closing.Token);
            if (_closed || !result.UpdateAvailable || result.LatestRelease is not { } release) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                EnqueueNotice(
                    key: $"app-update:{release.Version}",
                    title: LocalizationService.FormatKey("AppUpdateAvailableHeading", release.Version),
                    message: LocalizationService.FormatKey("AppUpdateVersionCompare", AppUpdateService.CurrentVersion, release.Version),
                    onClick: () => _ = OpenUpdatesDialogAsync(release),
                    actionHint: Loc.T("UiUpdateClickToViewNotes", "Click to view release notes & update"));
            });
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("Updater", "Silent startup update check skipped.", ex);
        }
    }

    private void DisposeBlock4Resources()
    {
        _notificationPumpTimer?.Stop();
        _externalGameTimer?.Stop();
        if (_performanceHud is { } hud)
        {
            _performanceHud = null;
            try { hud.Close(); } catch { }
        }
        _notificationSounds?.Dispose();
        _notificationSounds = null;
    }
}
