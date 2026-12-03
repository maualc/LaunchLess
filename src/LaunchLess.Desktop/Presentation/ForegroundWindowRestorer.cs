using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

public sealed record ForegroundRestoreResult(
    bool Succeeded,
    int Attempts,
    bool DisplayChanged,
    int ElapsedMs,
    string? BlockingProcessName,
    bool ClientDialogDetected);

internal interface IForegroundRestorePlatform
{
    bool IsIconic(nint hwnd);
    void RestoreWindow(nint hwnd);
    nint GetForegroundWindow();
    Rectangle GetMonitorBounds(nint hwnd);
    bool TryFocusWithThreadAttach(nint targetWindow, nint fallbackForeground, bool makeTopmost);
    bool IsForegroundWindowElevated(nint foregroundWindow);
    bool TryForceForegroundWithSyntheticAlt(nint targetWindow, nint fallbackForeground, bool makeTopmost);
    void PulseTransientTopmost(nint targetWindow);
    string? GetProcessExecutableName(nint hwnd);
    void FlashTaskbar(nint hwnd);
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>
/// Shared Win32 foreground window restorer used by both the in-game overlay and Console return-from-game.
/// Applies a bounded, non-invasive staged retry strategy (0 / 120 / 300 / 600 ms) that respects UAC
/// prompts, detects display/resolution changes, and reports executable-only blocking process names.
/// </summary>
public static class ForegroundWindowRestorer
{
    private static readonly TimeSpan[] DefaultRetryDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromMilliseconds(120),
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(600)
    ];

    private static readonly HashSet<string> KnownClientProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam.exe",
        "steamwebhelper.exe",
        "epicgameslauncher.exe",
        "epicwebhelper.exe",
        "eadesktop.exe",
        "ealauncher.exe",
        "eabackgroundservice.exe",
        "upc.exe",
        "ubisoftconnect.exe",
        "ubisoftgamelauncher.exe",
        "battle.net.exe",
        "launcher.exe",
        "socialclubhelper.exe",
        "galaxyclient.exe",
        "xboxpcapp.exe",
        "amazongamesui.exe",
        "amazon games.exe"
    };

    internal static int NativeInputStructSize => Marshal.SizeOf<NativeInput>();

    public static bool IsKnownClientProcess(string? fileName)
    {
        var sanitized = GameLaunchReturnDiagnostics.SanitizeProcessFileName(fileName);
        return !string.IsNullOrEmpty(sanitized) && KnownClientProcesses.Contains(sanitized);
    }

    internal static async Task<ForegroundRestoreResult> RestoreAsync(
        nint targetWindow,
        Rectangle? expectedMonitorBounds = null,
        Action<Rectangle>? onDisplayChanged = null,
        Func<bool>? shouldAbort = null,
        IForegroundRestorePlatform? platform = null,
        TimeSpan[]? retryDelays = null,
        CancellationToken cancellationToken = default)
    {
        if (targetWindow == 0)
            return new ForegroundRestoreResult(false, 0, false, 0, null, false);

        var host = platform ?? Win32ForegroundRestorePlatform.Instance;
        var delays = retryDelays is { Length: > 0 } ? retryDelays : DefaultRetryDelays;
        var stopwatch = Stopwatch.StartNew();
        var displayChanged = false;
        var attempts = 0;

        for (var index = 0; index < delays.Length; index++)
        {
            if (cancellationToken.IsCancellationRequested || shouldAbort?.Invoke() == true)
                break;

            var delay = delays[index];
            if (delay > TimeSpan.Zero)
            {
                try { await host.DelayAsync(delay, cancellationToken); }
                catch (OperationCanceledException) { break; }
            }

            if (cancellationToken.IsCancellationRequested || shouldAbort?.Invoke() == true)
                break;

            attempts++;

            if (host.IsIconic(targetWindow))
                host.RestoreWindow(targetWindow);

            var currentBounds = host.GetMonitorBounds(targetWindow);
            if (!displayChanged
                && expectedMonitorBounds is { IsEmpty: false } expected
                && !currentBounds.IsEmpty
                && currentBounds != expected)
            {
                displayChanged = true;
                onDisplayChanged?.Invoke(currentBounds);
            }

            if (host.GetForegroundWindow() == targetWindow)
            {
                stopwatch.Stop();
                return new ForegroundRestoreResult(true, attempts, displayChanged,
                    (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds), null, false);
            }

            if (host.TryFocusWithThreadAttach(targetWindow, 0, makeTopmost: false)
                || host.GetForegroundWindow() == targetWindow)
            {
                stopwatch.Stop();
                return new ForegroundRestoreResult(true, attempts, displayChanged,
                    (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds), null, false);
            }

            if (attempts >= 2)
            {
                var currentForeground = host.GetForegroundWindow();
                if (!host.IsForegroundWindowElevated(currentForeground))
                {
                    host.PulseTransientTopmost(targetWindow);
                    if (host.TryForceForegroundWithSyntheticAlt(targetWindow, currentForeground, makeTopmost: false)
                        || host.GetForegroundWindow() == targetWindow)
                    {
                        stopwatch.Stop();
                        return new ForegroundRestoreResult(true, attempts, displayChanged,
                            (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds), null, false);
                    }
                }
            }
        }

        stopwatch.Stop();
        var foregroundAfter = host.GetForegroundWindow();
        var succeeded = foregroundAfter == targetWindow;
        string? blocker = null;
        var clientDialog = false;
        if (!succeeded)
        {
            blocker = GameLaunchReturnDiagnostics.SanitizeProcessFileName(host.GetProcessExecutableName(foregroundAfter));
            clientDialog = IsKnownClientProcess(blocker);
            host.FlashTaskbar(targetWindow);
        }

        return new ForegroundRestoreResult(
            succeeded,
            attempts,
            displayChanged,
            (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds),
            blocker,
            clientDialog);
    }

    internal static bool TryForceForeground(
        nint targetWindow,
        nint fallbackForeground = 0,
        bool makeTopmost = false,
        bool allowSyntheticAltFallback = true)
    {
        if (targetWindow == 0) return false;
        if (TryFocusWithThreadAttachCore(targetWindow, fallbackForeground, makeTopmost)) return true;
        if (!allowSyntheticAltFallback) return false;
        if (IsForegroundWindowElevatedCore(GetForegroundWindowNative())) return false;
        return TryForceForegroundWithSyntheticAltCore(targetWindow, fallbackForeground, makeTopmost);
    }

    internal static bool TryFocusWithThreadAttachCore(nint targetWindow, nint fallbackForeground, bool makeTopmost)
    {
        var currentForeground = GetForegroundWindowNative();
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
        return GetForegroundWindowNative() == targetWindow;
    }

    internal static bool TryForceForegroundWithSyntheticAltCore(nint targetWindow, nint fallbackForeground, bool makeTopmost)
    {
        // Briefly signal non-extended Left Alt (never extended AltGr / VK_RMENU) around SetForegroundWindow.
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
            Type = 1,
            Data = new NativeInputUnion
            {
                Keyboard = new NativeKeyboardInput
                {
                    VirtualKey = 0x12,
                    Flags = 0x0002 // KEYEVENTF_KEYUP
                }
            }
        };
        _ = SendInput(1, [altDown], Marshal.SizeOf<NativeInput>());
        try
        {
            return TryFocusWithThreadAttachCore(targetWindow, fallbackForeground, makeTopmost);
        }
        finally
        {
            _ = SendInput(1, [altUp], Marshal.SizeOf<NativeInput>());
        }
    }

    internal static bool IsForegroundWindowElevatedCore(nint foregroundWindow)
    {
        if (foregroundWindow == 0) return false;
        _ = GetWindowThreadProcessId(foregroundWindow, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        var processHandle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (processHandle == 0)
        {
            // Access denied on another process commonly indicates an elevated / PPL window (e.g., UAC / anti-cheat).
            return Marshal.GetLastWin32Error() == 5; // ERROR_ACCESS_DENIED
        }

        try
        {
            var exeName = QueryProcessFileName(processHandle);
            if (string.Equals(exeName, "consent.exe", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!OpenProcessToken(processHandle, 0x0008, out var tokenHandle)) // TOKEN_QUERY
                return Marshal.GetLastWin32Error() == 5;

            try
            {
                var elevation = 0;
                if (GetTokenInformation(tokenHandle, 20, out elevation, sizeof(int), out _)) // TokenElevation
                    return elevation != 0;
                return false;
            }
            finally
            {
                _ = CloseHandle(tokenHandle);
            }
        }
        finally
        {
            _ = CloseHandle(processHandle);
        }
    }

    internal static string? GetProcessExecutableNameCore(nint hwnd)
    {
        if (hwnd == 0) return null;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;

        var handle = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle != 0)
        {
            try
            {
                var name = QueryProcessFileName(handle);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            finally
            {
                _ = CloseHandle(handle);
            }
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            var processName = process.ProcessName;
            return string.IsNullOrWhiteSpace(processName) ? null : processName + ".exe";
        }
        catch
        {
            return null;
        }
    }

    private static string? QueryProcessFileName(nint processHandle)
    {
        var capacity = 512;
        var builder = new StringBuilder(capacity);
        return QueryFullProcessImageName(processHandle, 0, builder, ref capacity)
            ? GameLaunchReturnDiagnostics.SanitizeProcessFileName(builder.ToString())
            : null;
    }

    private sealed class Win32ForegroundRestorePlatform : IForegroundRestorePlatform
    {
        public static readonly Win32ForegroundRestorePlatform Instance = new();

        public bool IsIconic(nint hwnd) => IsIconicNative(hwnd);
        public void RestoreWindow(nint hwnd) => _ = ShowWindow(hwnd, 9); // SW_RESTORE
        public nint GetForegroundWindow() => GetForegroundWindowNative();

        public Rectangle GetMonitorBounds(nint hwnd)
        {
            var monitor = MonitorFromWindow(hwnd, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor == 0) return Rectangle.Empty;
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return Rectangle.Empty;
            return Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
        }

        public bool TryFocusWithThreadAttach(nint targetWindow, nint fallbackForeground, bool makeTopmost) =>
            TryFocusWithThreadAttachCore(targetWindow, fallbackForeground, makeTopmost);

        public bool IsForegroundWindowElevated(nint foregroundWindow) =>
            IsForegroundWindowElevatedCore(foregroundWindow);

        public bool TryForceForegroundWithSyntheticAlt(nint targetWindow, nint fallbackForeground, bool makeTopmost) =>
            TryForceForegroundWithSyntheticAltCore(targetWindow, fallbackForeground, makeTopmost);

        public void PulseTransientTopmost(nint targetWindow)
        {
            // HWND_TOPMOST (-1) then HWND_NOTOPMOST (-2) without moving, resizing, or activating.
            const uint flags = 0x0001 | 0x0002 | 0x0010 | 0x0040; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_SHOWWINDOW
            _ = SetWindowPos(targetWindow, new nint(-1), 0, 0, 0, 0, flags);
            _ = SetWindowPos(targetWindow, new nint(-2), 0, 0, 0, 0, flags);
        }

        public string? GetProcessExecutableName(nint hwnd) => GetProcessExecutableNameCore(hwnd);
        public void FlashTaskbar(nint hwnd) => _ = FlashWindowNative(hwnd, true);
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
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
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern nint GetForegroundWindowNative();

    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconicNative(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint attachThread, uint attachToThread, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, NativeInput[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "FlashWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowNative(nint window, [MarshalAs(UnmanagedType.Bool)] bool invert);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder exeName, ref int size);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(nint tokenHandle, int tokenInfoClass, out int tokenInfo, int length, out int returnLength);
}
