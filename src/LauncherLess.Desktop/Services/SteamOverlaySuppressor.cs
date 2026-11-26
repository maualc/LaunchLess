using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LauncherLess.Desktop.Services;

/// <summary>
/// Prevents Steam's in-game overlay and Big Picture / Steam client focus grabs from popping up
/// when the player presses the controller Guide (PS / Xbox) button to open or close LauncherLess's overlay.
/// </summary>
internal sealed class SteamOverlaySuppressor
{
    private static readonly string[] SteamOverlayProcessNames = ["GameOverlayUI", "gameoverlayui64"];
    private static readonly HashSet<string> SteamClientProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam",
        "steamwebhelper",
        "GameOverlayUI",
        "gameoverlayui64"
    };

    private const long PressSuppressionMs = 1800;
    private const long HeldSuppressionMs = 1200;
    private const long ReleaseSuppressionMs = 1100;
    private const long SweepIntervalMs = 80;
    private const long ProactiveSweepIntervalMs = 2500;
    private const int SwShowMinNoActive = 7;

    private bool _guideHeld;
    private long _suppressUntil;
    private long _nextSweepAt;
    private long _nextProactiveSweepAt;
    private nint _gameHandle;
    private nint _lastProactiveGameHandle;
    private int _sweepRunning;

    internal Action TerminateOverlayProcesses { get; set; } = TerminateSystemSteamOverlayProcesses;
    internal Func<nint, string?> ReadWindowProcessName { get; set; } = ReadSystemWindowProcessName;
    internal Action<nint> MinimizeWindow { get; set; } = MinimizeSystemWindow;
    internal bool RunSynchronouslyForTesting { get; set; }

    internal bool IsActive(long now) => _guideHeld || now < _suppressUntil;

    internal nint SuppressedGameHandle => _gameHandle;

    internal void Reset()
    {
        _guideHeld = false;
        _suppressUntil = 0;
        _nextSweepAt = 0;
        _nextProactiveSweepAt = 0;
        _gameHandle = 0;
        _lastProactiveGameHandle = 0;
    }

    /// <summary>
    /// Proactively terminates Steam's in-game overlay UI process while a gamepad is connected on a
    /// tracked game so the very first Guide (PS / Xbox) press cannot flash Steam's overlay.
    /// Does not activate Steam client window minimization.
    /// </summary>
    internal void NotifyGamepadActiveOnGame(long now, nint gameHandle)
    {
        if (gameHandle == 0) return;
        var changedGame = _lastProactiveGameHandle != gameHandle;
        if (!changedGame && now < _nextProactiveSweepAt) return;
        _lastProactiveGameHandle = gameHandle;
        _nextProactiveSweepAt = now + ProactiveSweepIntervalMs;
        TriggerOverlaySweep(now, force: true);
    }

    internal void NotifyGuidePressed(long now, nint gameHandle)
    {
        _guideHeld = true;
        if (gameHandle != 0) _gameHandle = gameHandle;
        _suppressUntil = Math.Max(_suppressUntil, now + PressSuppressionMs);
        TriggerOverlaySweep(now, force: true);
    }

    internal void NotifyGuideHeld(long now)
    {
        if (!_guideHeld) return;
        _suppressUntil = Math.Max(_suppressUntil, now + HeldSuppressionMs);
    }

    internal void NotifyGuideReleased(long now)
    {
        _guideHeld = false;
        _suppressUntil = Math.Max(_suppressUntil, now + ReleaseSuppressionMs);
        TriggerOverlaySweep(now, force: true);
    }

    internal bool IsSteamClientWindow(nint window)
    {
        if (window == 0) return false;
        var name = ReadWindowProcessName(window);
        return !string.IsNullOrWhiteSpace(name) && SteamClientProcessNames.Contains(name);
    }

    /// <summary>
    /// Runs while the Guide suppression window is active. Terminates any Steam overlay UI process
    /// and suppresses transient Steam client / Big Picture foreground steals.
    /// Returns true when a Steam window foreground grab was intercepted.
    /// </summary>
    internal bool Tick(long now, nint foregroundWindow, nint overlayWindow, Action<nint> restoreFocus)
    {
        if (!IsActive(now)) return false;

        TriggerOverlaySweep(now, force: false);

        if (foregroundWindow == 0
            || foregroundWindow == overlayWindow
            || foregroundWindow == _gameHandle
            || !IsSteamClientWindow(foregroundWindow))
        {
            return false;
        }

        MinimizeWindow(foregroundWindow);
        var restoreTarget = overlayWindow != 0 ? overlayWindow : _gameHandle;
        if (restoreTarget != 0) restoreFocus(restoreTarget);
        return true;
    }

    private void TriggerOverlaySweep(long now, bool force)
    {
        if (!force && now < _nextSweepAt) return;
        _nextSweepAt = now + SweepIntervalMs;

        if (RunSynchronouslyForTesting)
        {
            TerminateOverlayProcesses();
            return;
        }

        if (Interlocked.CompareExchange(ref _sweepRunning, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try { TerminateOverlayProcesses(); }
            finally { Volatile.Write(ref _sweepRunning, 0); }
        });
    }

    private static void TerminateSystemSteamOverlayProcesses()
    {
        foreach (var name in SteamOverlayProcessNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
            {
                continue;
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: false);
                    }
                    catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
                    {
                    }
                }
            }
        }
    }

    private static string? ReadSystemWindowProcessName(nint window)
    {
        try
        {
            _ = GetWindowThreadProcessId(window, out var pid);
            if (pid == 0) return null;
            using var process = Process.GetProcessById(checked((int)pid));
            return process.HasExited ? null : process.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    private static void MinimizeSystemWindow(nint window)
    {
        if (window == 0) return;
        _ = ShowWindow(window, SwShowMinNoActive);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int cmdShow);
}
