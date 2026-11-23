using System.Runtime.InteropServices;
using System.Windows;

namespace LauncherLess.Desktop.Services.Media;

/// <summary>
/// Determines whether LauncherLess currently owns an active, visible, non-minimized foreground window.
/// Combines WPF window state with Win32 foreground checks so minimized windows or stale WPF activation
/// state cannot cause background music to resume while another application is in front.
/// </summary>
public static class ApplicationAudioFocus
{
    public const int WmActivateApp = 0x001C;

    public static bool Evaluate(
        bool hasVisibleActiveNonMinimizedWindow,
        nint foregroundWindow,
        int foregroundProcessId,
        int currentProcessId,
        bool foregroundVisible,
        bool foregroundMinimized) =>
        hasVisibleActiveNonMinimizedWindow
        && foregroundWindow != 0
        && foregroundProcessId == currentProcessId
        && foregroundVisible
        && !foregroundMinimized;

    public static bool IsApplicationFocused()
    {
        var hasWindow = Application.Current?.Windows
            .OfType<Window>()
            .Any(IsWindowFocused) == true;
        if (!hasWindow) return false;

        var foreground = GetForegroundWindow();
        if (foreground == 0) return false;

        _ = GetWindowThreadProcessId(foreground, out var processId);
        return Evaluate(
            hasVisibleActiveNonMinimizedWindow: true,
            foregroundWindow: foreground,
            foregroundProcessId: unchecked((int)processId),
            currentProcessId: Environment.ProcessId,
            foregroundVisible: IsWindowVisible(foreground),
            foregroundMinimized: IsIconic(foreground));
    }

    public static bool IsProcessForeground()
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0) return false;
        _ = GetWindowThreadProcessId(foreground, out var processId);
        return unchecked((int)processId) == Environment.ProcessId
            && IsWindowVisible(foreground)
            && !IsIconic(foreground);
    }

    public static bool IsWindowFocused(Window? window) =>
        window is { IsVisible: true, IsActive: true } && window.WindowState != WindowState.Minimized;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);
}
