using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop.Presentation;

internal sealed class GameOverlayController : IDisposable
{
    private const int MaxActivationRetries = 3;

    private readonly Window _launcherWindow;
    private readonly Action? _updateFriendsActivity;
    private readonly MainViewModel _viewModel;
    private readonly GameLaunchService _launcher;
    private readonly IGameOverlayAudioMixer _audioMixer;
    private readonly bool _ownsGamepad;
    private IGamepadBackend? _gamepad;
    private bool _gamepadDisabled;
    private readonly Dictionary<string, GameOverlayLayout> _layouts = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _timer;
    private readonly GameOverlayChord _chord = new();
    private readonly GameOverlayVisibility _visibility = new();
    private readonly SteamOverlaySuppressor _steamSuppressor = new();
    private GameOverlayShortcut _shortcut = GameOverlayShortcut.Default;
    private GameOverlayWindow? _overlay;
    private nint _foreground;
    private nint _lastGameForeground;
    private long _lastGameForegroundAt;
    private nint _cachedExternalHwnd;
    private GameLaunchSnapshot? _cachedExternalTarget;
    private long _cachedExternalAt;
    private long? _retryActivationAt;
    private int _activationRetriesRemaining;
    private bool _guideWasDown;
    private readonly OverlayGamepadInputRouter _gamepadRouter = new();
    private bool _configured;
    private bool _enabled;
    private bool _disposed;

    internal bool ShowsFriends => _overlay?.ShowsFriends == true;
    internal bool IsOverlayOpen => _overlay is not null;
    internal GameOverlayWindow? CurrentOverlay => _overlay;
    internal SteamOverlaySuppressor SteamSuppressor => _steamSuppressor;

    internal Func<nint> ReadForegroundWindow { get; set; } = GetForegroundWindow;
    internal Func<int, bool> ReadKeyDown { get; set; } = IsSystemKeyDown;
    internal Func<long> ReadTickCount { get; set; } = () => Environment.TickCount64;
    internal Func<GameOverlayWindow, nint, GameOverlayForeground>? ResolveOverlayForegroundForTesting { get; set; }
    internal Func<nint, GameLaunchSnapshot?>? ResolveExternalOverlayTargetForTesting { get; set; }
    internal bool SkipNativeFocusForTesting { get; set; }

    internal GameOverlayController(MainWindow launcherWindow, MainViewModel viewModel,
        IGamepadBackend? gamepadBackend = null, IGameOverlayAudioMixer? audioMixer = null)
        : this(launcherWindow, viewModel, launcherWindow.UpdateFriendsActivity, gamepadBackend, audioMixer)
    {
    }

    internal GameOverlayController(Window launcherWindow, MainViewModel viewModel, Action? updateFriendsActivity,
        IGamepadBackend? gamepadBackend = null, IGameOverlayAudioMixer? audioMixer = null)
    {
        _launcherWindow = launcherWindow;
        _updateFriendsActivity = updateFriendsActivity;
        _viewModel = viewModel;
        _launcher = viewModel.GameLauncher;
        _gamepad = gamepadBackend;
        _ownsGamepad = gamepadBackend is null;
        _audioMixer = audioMixer ?? new WindowsGameOverlayAudioMixer();
        _timer = new DispatcherTimer(DispatcherPriority.Input, launcherWindow.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _timer.Tick += Poll;
        _launcher.LaunchChanged += LaunchChanged;
    }

    internal void Configure(bool enabled, GameOverlayShortcut shortcut)
    {
        if (_disposed) return;
        if (_configured && _enabled == enabled && _shortcut == shortcut)
        {
            UpdateTimer();
            return;
        }
        _configured = true;
        _enabled = enabled;
        _shortcut = shortcut;
        _chord.Reset();
        _steamSuppressor.Reset();
        _lastGameForeground = 0;
        _lastGameForegroundAt = 0;
        ClearExternalTargetCache();
        ResetGamepadInput();
        CloseOverlay(returnToGame: false);
        UpdateTimer();
    }

    internal void PollNowForTesting() => Poll(null, EventArgs.Empty);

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
        if (!_disposed && _enabled)
        {
            var now = ReadTickCount();
            var hasActiveTarget = _overlay is not null
                || _launcher.HasOverlayTarget
                || (_lastGameForeground != 0 && now - _lastGameForegroundAt <= 3000)
                || _steamSuppressor.IsActive(now)
                || IsOverlayTargetWindow(_foreground, now, forceRefresh: false);
            var desiredInterval = hasActiveTarget ? TimeSpan.FromMilliseconds(16) : TimeSpan.FromMilliseconds(500);
            if (_timer.Interval != desiredInterval) _timer.Interval = desiredInterval;
            _timer.Start();
            if (!hasActiveTarget)
                ReleaseOwnedGamepad();
            return;
        }
        _timer.Stop();
        _foreground = 0;
        _lastGameForeground = 0;
        _lastGameForegroundAt = 0;
        ClearExternalTargetCache();
        _chord.Reset();
        _steamSuppressor.Reset();
        ResetGamepadInput();
        ReleaseOwnedGamepad();
    }

    private void PruneEndedExternalLayouts(string keepLaunchId)
    {
        if (_layouts.Count == 0) return;
        List<string>? stale = null;
        foreach (var id in _layouts.Keys)
        {
            if (id == keepLaunchId || !ExternalGameOverlayDetector.IsExternalLaunchId(id)) continue;
            if (!ExternalGameOverlayDetector.IsExternalLaunchAlive(id))
                (stale ??= []).Add(id);
        }
        if (stale is null) return;
        foreach (var id in stale) _layouts.Remove(id);
    }

    private void ClearExternalTargetCache()
    {
        _cachedExternalHwnd = 0;
        _cachedExternalTarget = null;
        _cachedExternalAt = 0;
    }

    private bool IsOverlayTargetWindow(nint window, long now, bool forceRefresh) =>
        window != 0 && (_launcher.IsOverlayWindow(window) || ResolveExternalTarget(window, now, forceRefresh) is not null);

    private GameLaunchSnapshot? FindAnyOverlayTarget(nint window, long now) =>
        _launcher.FindOverlayTarget(window) ?? ResolveExternalTarget(window, now, forceRefresh: true);

    private GameLaunchSnapshot? ResolveExternalTarget(nint window, long now, bool forceRefresh)
    {
        if (window == 0) return null;
        if (!forceRefresh && _cachedExternalHwnd == window && now - _cachedExternalAt <= 3000)
            return _cachedExternalTarget;

        var detected = ResolveExternalOverlayTargetForTesting is not null
            ? ResolveExternalOverlayTargetForTesting(window)
            : ExternalGameOverlayDetector.TryDetect(window, _viewModel.AllLibraryGames);
        _cachedExternalHwnd = window;
        _cachedExternalTarget = detected;
        _cachedExternalAt = now;
        return detected;
    }

    private void ReleaseOwnedGamepad()
    {
        if (!_ownsGamepad || _gamepad is null) return;
        var gamepad = _gamepad;
        _gamepad = null;
        _guideWasDown = false;
        gamepad.Dispose();
    }

    private void Poll(object? sender, EventArgs e)
    {
        AdvanceTimers();

        var now = ReadTickCount();
        var foreground = ReadForegroundWindow();
        var foregroundChanged = _foreground != foreground;
        if (foregroundChanged)
        {
            _foreground = foreground;
            _chord.Reset();
        }

        var steamIntercepted = false;
        if (_steamSuppressor.IsActive(now))
        {
            steamIntercepted = _steamSuppressor.Tick(now, foreground, _overlay?.Handle ?? 0, target =>
            {
                if (SkipNativeFocusForTesting) return;
                if (_overlay is { } activeOverlay && target == activeOverlay.Handle)
                    ActivateOverlayWindow(activeOverlay, foreground, allowSyntheticAltFallback: true);
                else
                    _ = TryForceForeground(target, foreground);
            });
            if (steamIntercepted)
                foreground = ReadForegroundWindow();
        }

        if (_overlay is { } overlay)
        {
            if (!steamIntercepted && !KeepOverlayOpen(overlay, foreground, foregroundChanged, now)) return;
        }
        else if (IsOverlayTargetWindow(foreground, now, foregroundChanged))
        {
            _lastGameForeground = foreground;
            _lastGameForegroundAt = now;
            if (_timer.Interval != TimeSpan.FromMilliseconds(16))
                _timer.Interval = TimeSpan.FromMilliseconds(16);
        }
        else
        {
            var recentGame = _lastGameForeground != 0
                && now - _lastGameForegroundAt <= 1000
                && IsOverlayTargetWindow(_lastGameForeground, now, forceRefresh: false);
            if (recentGame && _steamSuppressor.IsSteamClientWindow(foreground))
            {
                if (TryPollGamepad(_lastGameForeground, now, foreground)) return;
            }
            else if (_steamSuppressor.IsActive(now))
            {
                TryTrackGuideReleaseOnly(now);
            }
            _chord.Reset();
            if (!_steamSuppressor.IsActive(now))
            {
                _guideWasDown = false;
                if (!_launcher.HasOverlayTarget)
                {
                    ReleaseOwnedGamepad();
                    if ((_lastGameForeground == 0 || now - _lastGameForegroundAt > 3000)
                        && _timer.Interval != TimeSpan.FromMilliseconds(500))
                        _timer.Interval = TimeSpan.FromMilliseconds(500);
                }
            }
            ResetGamepadInput();
            return;
        }

        if (TryPollGamepad(foreground, now, foreground)) return;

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
        else if (FindAnyOverlayTarget(foreground, now) is { } launch)
            OpenOverlay(launch, GameOverlayPresentationMode.Desktop, playStation: false);
    }

    private void TryTrackGuideReleaseOnly(long now)
    {
        if (_gamepadDisabled || _gamepad is null) return;
        try
        {
            var guideDown = _gamepad.ReadSample().Actions.Contains(ControllerAction.Guide);
            var guideReleased = !guideDown && _guideWasDown;
            _guideWasDown = guideDown;
            if (guideDown) _steamSuppressor.NotifyGuideHeld(now);
            else if (guideReleased) _steamSuppressor.NotifyGuideReleased(now);
        }
        catch (Exception error)
        {
            HandleGamepadFailure(error);
        }
    }

    private bool TryPollGamepad(nint targetWindow, long now, nint actualForeground)
    {
        if (_gamepadDisabled) return false;
        try
        {
            return PollGamepad(targetWindow, now, actualForeground);
        }
        catch (Exception error)
        {
            HandleGamepadFailure(error);
            return false;
        }
    }

    private void HandleGamepadFailure(Exception error)
    {
        ResetGamepadInput();
        _guideWasDown = false;
        if (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or SEHException)
            _gamepadDisabled = true;
    }

    private bool PollGamepad(nint targetWindow, long now, nint actualForeground)
    {
        _gamepad ??= SdlGamepadBackend.AcquireShared();
        if (_overlay is null && _gamepad.HasGamepad && IsOverlayTargetWindow(targetWindow, now, forceRefresh: false))
            _steamSuppressor.NotifyGamepadActiveOnGame(now, targetWindow);

        var sample = _gamepad.ReadSample();
        var guideDown = sample.Actions.Contains(ControllerAction.Guide);
        var guidePressed = guideDown && !_guideWasDown;
        var guideReleased = !guideDown && _guideWasDown;
        _guideWasDown = guideDown;

        if (guidePressed)
        {
            var gameHandle = _overlay?.GameHandle ?? (IsOverlayTargetWindow(targetWindow, now, forceRefresh: false) ? targetWindow : 0);
            _steamSuppressor.NotifyGuidePressed(now, gameHandle);
            if (actualForeground != 0 && _steamSuppressor.IsSteamClientWindow(actualForeground))
                _steamSuppressor.MinimizeWindow(actualForeground);
            ResetGamepadInput();
            if (_overlay is not null)
                CloseOverlay(returnToGame: true);
            else if (FindAnyOverlayTarget(targetWindow, now) is { } launch)
                OpenOverlay(launch, GameOverlayPresentationMode.Controller, _gamepad.PlayStation);
            return true;
        }

        if (guideDown) _steamSuppressor.NotifyGuideHeld(now);
        else if (guideReleased) _steamSuppressor.NotifyGuideReleased(now);

        if (_overlay is not { PresentationMode: GameOverlayPresentationMode.Controller } controllerOverlay)
        {
            ResetGamepadInput();
            return false;
        }

        controllerOverlay.SetControllerFamily(_gamepad.PlayStation);
        DispatchGamepadSample(controllerOverlay, sample, now);
        return false;
    }

    private void DispatchGamepadSample(GameOverlayWindow overlay, ControllerSample sample, long now) =>
        _gamepadRouter.Dispatch(overlay, sample, now, () => ReferenceEquals(_overlay, overlay));

    private void ResetGamepadInput() => _gamepadRouter.Reset();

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

    private bool KeepOverlayOpen(GameOverlayWindow overlay, nint foreground, bool foregroundChanged, long now)
    {
        var focus = ResolveOverlayForeground(foreground, overlay);
        var hasBounds = focus != GameOverlayForeground.Other && overlay.FitToGame();
        if (_visibility.ShouldClose(focus, hasBounds, now))
        {
            CloseOverlay(returnToGame: false);
            return false;
        }
        if (!hasBounds || focus == GameOverlayForeground.None) return false;
        if (focus == GameOverlayForeground.Game)
        {
            var retryActivation = _retryActivationAt is { } retryAt && now >= retryAt;
            if (foregroundChanged || retryActivation)
            {
                if (!SkipNativeFocusForTesting)
                {
                    if (_activationRetriesRemaining > 0)
                    {
                        _activationRetriesRemaining--;
                        ActivateOverlayWindow(overlay, foreground, allowSyntheticAltFallback: false);
                        _retryActivationAt = _activationRetriesRemaining > 0 ? now + 120 : null;
                    }
                    else
                    {
                        overlay.RaiseWithoutActivation();
                        _retryActivationAt = null;
                    }
                }
                else
                {
                    _retryActivationAt = null;
                }
            }
        }
        else
        {
            _retryActivationAt = null;
            _activationRetriesRemaining = 0;
        }
        return true;
    }

    private void OpenOverlay(GameLaunchSnapshot launch, GameOverlayPresentationMode mode, bool playStation)
    {
        PruneEndedExternalLayouts(launch.LaunchId);
        if (!_layouts.TryGetValue(launch.LaunchId, out var layout))
            _layouts[launch.LaunchId] = layout = new GameOverlayLayout();
        var game = launch.GameId > 0 ? _viewModel.AllLibraryGames.FirstOrDefault(game => game.Id == launch.GameId) : null;
        var isExternal = ExternalGameOverlayDetector.IsExternalLaunchId(launch.LaunchId);
        var canPause = !isExternal && _launcher.CanOfferQuickResume(launch);
        var overlay = new GameOverlayWindow(launch, game, _shortcut, layout,
            _viewModel.Friends, _viewModel.ReadOverlayAchievementsAsync,
            () => new DesktopBrowserView(_viewModel.DatabaseLocation, inGameOverlay: true),
            () => new GameOverlaySteamChatView(_viewModel.GetSteamChatSessionAsync, _viewModel.GetSteamFriendChatProfileIdsAsync),
            () => CloseOverlay(returnToGame: true),
            OnTimerCompleted,
            mode,
            playStation,
            _audioMixer,
            isExternal
                ? ct => ExternalGameOverlayDetector.RequestNormalCloseAsync(launch.Process, ct)
                : ct => _launcher.RequestNormalCloseGameAsync(launch.LaunchId, ct),
            isExternal
                ? () => ExternalGameOverlayDetector.ForceClose(launch.Process)
                : () => _launcher.ForceCloseGame(launch.LaunchId),
            launch.GameId > 0 ? _viewModel.LoadGameNoteAsync : null,
            launch.GameId > 0 ? _viewModel.SaveGameNoteDirectAsync : null,
            canPause ? confirmed => ChangeQuickResumeAsync(launch, confirmed) : null,
            isExternal ? null : now => _launcher.SeenGameElapsed(launch, now),
            !isExternal && _launcher.IsQuickResumePaused(launch.LaunchId));
        _overlay = overlay;
        _visibility.Reset();
        _chord.Reset();
        ResetGamepadInput();
        if (_updateFriendsActivity is not null)
            overlay.FriendsVisibilityChanged += _updateFriendsActivity;
        overlay.Closed += (_, _) =>
        {
            if (ReferenceEquals(_overlay, overlay)) _overlay = null;
            if (_updateFriendsActivity is not null)
            {
                overlay.FriendsVisibilityChanged -= _updateFriendsActivity;
                _updateFriendsActivity();
            }
            UpdateTimer();
        };
        DesktopAccessibilityService.ApplyToSecondaryWindow(overlay, _launcherWindow);
        var now = ReadTickCount();
        var previousForeground = ReadForegroundWindow();
        var suppressedSteam = _steamSuppressor.IsActive(now)
            && _steamSuppressor.IsSteamClientWindow(previousForeground);
        if (!overlay.FitToGame()
            || (!suppressedSteam && ResolveOverlayForeground(previousForeground, overlay) == GameOverlayForeground.Other))
        {
            CloseOverlay(returnToGame: false);
            return;
        }
        if (suppressedSteam)
            _steamSuppressor.MinimizeWindow(previousForeground);
        overlay.Show();
        _ = overlay.FitToGame(force: true);
        if (!SkipNativeFocusForTesting)
        {
            ActivateOverlayWindow(overlay, suppressedSteam ? overlay.GameHandle : previousForeground,
                allowSyntheticAltFallback: true);
            _activationRetriesRemaining = MaxActivationRetries;
            _retryActivationAt = now + 120;
        }
        else
        {
            _activationRetriesRemaining = 0;
            _retryActivationAt = null;
        }
    }

    private async Task<QuickResumeAttempt> ChangeQuickResumeAsync(GameLaunchSnapshot launch, bool confirmed)
    {
        if (_launcher.IsQuickResumePaused(launch.LaunchId))
        {
            _launcher.ResumePausedGame(launch.LaunchId);
            CloseOverlay(returnToGame: true);
            return QuickResumeAttempt.Completed;
        }
        var overlay = _overlay;
        var approved = await _launcher.IsCopyApprovedForPauseAsync(launch);
        if (!approved && !confirmed) return QuickResumeAttempt.NeedsConfirmation;
        if (overlay is null || !ReferenceEquals(_overlay, overlay) || _disposed || !_launcher.TryPauseGame(launch.LaunchId))
            return QuickResumeAttempt.Unavailable;
        CloseOverlay(returnToGame: false);
        if (_launcherWindow is MainWindow main) main.ReturnFromQuickPause(launch);
        else _launcherWindow.Activate();
        if (!approved) await _launcher.ApproveCopyForPauseAsync(launch);
        return QuickResumeAttempt.Completed;
    }

    private void CloseOverlay(bool returnToGame)
    {
        if (_overlay is not { } overlay) return;
        _overlay = null;
        _retryActivationAt = null;
        _activationRetriesRemaining = 0;
        _chord.Reset();
        ResetGamepadInput();
        if (returnToGame && !SkipNativeFocusForTesting
            && ResolveOverlayForeground(ReadForegroundWindow(), overlay) == GameOverlayForeground.Overlay)
        {
            if (!_launcher.TryFocusGame(overlay.LaunchId, out _))
                _ = TryForceForeground(overlay.GameHandle, overlay.Handle, allowSyntheticAltFallback: true);
        }
        overlay.Close();
    }

    internal static int NativeInputStructSize => Marshal.SizeOf<NativeInput>();

    private static void ActivateOverlayWindow(GameOverlayWindow overlay, nint currentForeground, bool allowSyntheticAltFallback)
    {
        var target = overlay.Handle;
        if (target == 0) return;
        // Release any mouse confinement held by 3D/fullscreen games before transferring focus.
        _ = ClipCursor(0);
        if (!TryForceForeground(target, currentForeground != 0 ? currentForeground : overlay.GameHandle,
                makeTopmost: true, allowSyntheticAltFallback: allowSyntheticAltFallback))
            overlay.RaiseWithoutActivation();
        overlay.Activate();
        _ = ClipCursor(0);
    }

    internal static bool TryForceForeground(nint targetWindow, nint fallbackForeground = 0,
        bool makeTopmost = false, bool allowSyntheticAltFallback = true)
    {
        if (targetWindow == 0) return false;
        if (TryFocusWithThreadAttach(targetWindow, fallbackForeground, makeTopmost)) return true;
        if (!allowSyntheticAltFallback) return false;

        // Fallback for strict Windows foreground locks when AttachThreadInput alone is not enough:
        // briefly signal non-extended Left Alt (never extended AltGr / VK_RMENU) around SetForegroundWindow.
        var altDown = new NativeInput
        {
            Type = 1, // INPUT_KEYBOARD
            Data = new NativeInputUnion
            {
                Keyboard = new NativeKeyboardInput
                {
                    VirtualKey = 0x12, // VK_MENU (non-extended -> Left Alt)
                    Flags = 0
                }
            }
        };
        var altUp = new NativeInput
        {
            Type = 1, // INPUT_KEYBOARD
            Data = new NativeInputUnion
            {
                Keyboard = new NativeKeyboardInput
                {
                    VirtualKey = 0x12, // VK_MENU (non-extended -> Left Alt)
                    Flags = 0x0002 // KEYEVENTF_KEYUP
                }
            }
        };
        _ = SendInput(1, [altDown], Marshal.SizeOf<NativeInput>());
        try
        {
            return TryFocusWithThreadAttach(targetWindow, fallbackForeground, makeTopmost);
        }
        finally
        {
            _ = SendInput(1, [altUp], Marshal.SizeOf<NativeInput>());
        }
    }

    private static bool TryFocusWithThreadAttach(nint targetWindow, nint fallbackForeground, bool makeTopmost)
    {
        var currentForeground = GetForegroundWindow();
        if (currentForeground == targetWindow)
        {
            if (makeTopmost)
                _ = SetWindowPos(targetWindow, new nint(-1), 0, 0, 0, 0, 0x0043);
            _ = SetActiveWindow(targetWindow);
            _ = SetFocus(targetWindow);
            return true;
        }
        var attachSource = currentForeground != 0 ? currentForeground : fallbackForeground;
        var currentThread = GetCurrentThreadId();
        var foregroundThread = attachSource != 0 ? GetWindowThreadProcessId(attachSource, out _) : 0;
        var attached = foregroundThread != 0 && foregroundThread != currentThread
            && AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            _ = AllowSetForegroundWindow(unchecked((uint)-1));
            _ = ShowWindow(targetWindow, 5); // SW_SHOW
            if (makeTopmost)
                _ = SetWindowPos(targetWindow, new nint(-1), 0, 0, 0, 0, 0x0043); // HWND_TOPMOST | SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW
            _ = BringWindowToTop(targetWindow);
            _ = SetForegroundWindow(targetWindow);
            _ = SetActiveWindow(targetWindow);
            _ = SetFocus(targetWindow);
        }
        finally
        {
            if (attached) _ = AttachThreadInput(currentThread, foregroundThread, false);
        }
        return GetForegroundWindow() == targetWindow;
    }

    public void Dispose()
    {
        _disposed = true;
        _launcher.LaunchChanged -= LaunchChanged;
        _timer.Stop();
        _timer.Tick -= Poll;
        CloseOverlay(returnToGame: false);
        if (_ownsGamepad) _gamepad?.Dispose();
        _gamepad = null;
    }

    internal static bool IsConflictingNonModifierVirtualKey(int key) =>
        key is 0x08 or 0x09 or 0x0C or 0x0D or 0x13 or 0x1B
            or (>= 0x20 and <= 0x2F)
            or (>= 0x30 and <= 0x39)
            or (>= 0x41 and <= 0x5A)
            or 0x5D
            or (>= 0x60 and <= 0x87)
            or (>= 0xBA and <= 0xC0)
            or (>= 0xDB and <= 0xDF)
            or 0xE2;

    private bool HasNonModifierDown()
    {
        for (var key = 0x08; key <= 0xE2; key++)
            if (IsConflictingNonModifierVirtualKey(key) && IsDown(key))
                return true;
        return false;
    }

    private bool IsDown(int virtualKey) => ReadKeyDown(virtualKey);

    private static bool IsSystemKeyDown(int virtualKey) => GetAsyncKeyState(virtualKey) < 0;

    private GameOverlayForeground ResolveOverlayForeground(nint foreground, GameOverlayWindow overlay) =>
        ResolveOverlayForegroundForTesting?.Invoke(overlay, foreground) ?? GetOverlayForeground(foreground, overlay);

    private static GameOverlayForeground GetOverlayForeground(nint foreground, GameOverlayWindow overlay)
    {
        if (foreground == 0) return GameOverlayForeground.None;
        const uint getOwner = 4;
        for (var window = foreground; window != 0; window = GetWindow(window, getOwner))
        {
            if (window == overlay.Handle) return GameOverlayForeground.Overlay;
            if (window == overlay.GameHandle) return GameOverlayForeground.Game;
        }
        if (overlay.GameProcessId != 0 && overlay.GameProcessId != Environment.ProcessId)
        {
            _ = GetWindowThreadProcessId(foreground, out var pid);
            if (pid == overlay.GameProcessId) return GameOverlayForeground.Game;
        }
        return GameOverlayForeground.Other;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse;
        [FieldOffset(0)] public NativeKeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint window, int cmdShow);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern nint SetActiveWindow(nint window);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClipCursor(nint rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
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

internal sealed class OverlayGamepadInputRouter
{
    private bool _armed;
    private HashSet<ControllerAction> _held = [];
    private HashSet<ControllerAction> _suppressUntilRelease = [];
    private long _repeatAt;

    internal void Reset()
    {
        _armed = false;
        _held = [];
        _suppressUntilRelease = [];
        _repeatAt = 0;
    }

    internal void Dispatch(GameOverlayWindow overlay, ControllerSample sample, long now, Func<bool>? isStillOpen = null)
    {
        var down = new HashSet<ControllerAction>(sample.Actions);
        down.Remove(ControllerAction.Guide);

        if (!_armed)
        {
            // Suppress only actions that were already held when the overlay opened,
            // so resting thumbstick drift never permanently locks out overlay navigation.
            _suppressUntilRelease = new HashSet<ControllerAction>(down);
            _held = new HashSet<ControllerAction>(down);
            _armed = true;
            return;
        }

        if (_suppressUntilRelease.Count > 0)
            _suppressUntilRelease.RemoveWhere(action => !down.Contains(action));

        var keyboardOpen = overlay.IsVirtualKeyboardVisible;
        var analogDrivingWebCursor = !keyboardOpen
            && overlay.FocusScope == OverlayFocusScope.PanelContent
            && (ReferenceEquals(overlay.SelectedPanel, overlay.BrowserPanel)
                || ReferenceEquals(overlay.SelectedPanel, overlay.SteamChatPanel))
            && (Math.Abs((int)sample.LeftX) > 6_000 || Math.Abs((int)sample.LeftY) > 6_000);

        var leftTriggerHeld = down.Contains(ControllerAction.LeftTrigger);
        var searchHeld = down.Contains(ControllerAction.Search);

        foreach (var action in down)
        {
            if (_suppressUntilRelease.Contains(action)) continue;
            var isDirection = action is ControllerAction.Up or ControllerAction.Down
                or ControllerAction.Left or ControllerAction.Right;
            if (analogDrivingWebCursor && isDirection) continue;

            var fresh = !_held.Contains(action);
            if (fresh || (isDirection && now >= _repeatAt))
            {
                if (isDirection) _repeatAt = now + (fresh ? 360 : 120);
                overlay.HandleControllerAction(action, leftTriggerHeld, searchHeld);
                if (isStillOpen is not null && !isStillOpen()) return;
            }
        }
        _held = down;
        overlay.HandleControllerSample(sample);
    }
}
