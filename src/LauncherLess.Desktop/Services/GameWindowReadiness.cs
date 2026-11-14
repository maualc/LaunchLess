using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop.Services;

// A splash/anti-cheat popup is not the game. Only a stable full-monitor window or a
// normal captioned game window can release the cover. Silent/windowed games still work.
internal sealed class GameWindowReadiness(string? gameTitle = null)
{
    private nint _candidate;
    private long _candidateSince;
    private bool _ready;

    public bool IsReady(GameProcessEvidence evidence)
    {
        var handle = evidence.WindowHandle;
        if (handle == 0 || !IsMainGameWindow(handle, gameTitle))
        {
            _candidate = 0;
            _ready = false;
            return false;
        }
        if (_candidate != handle)
        {
            _candidate = handle;
            _candidateSince = Stopwatch.GetTimestamp();
            _ready = false;
        }
        // Do not reveal an unresponsive startup window or its first transient black frame.
        var stronglyIdentified = MatchesGameTitle(handle, gameTitle) || HasGameRenderClass(handle) || IsFullMonitor(handle);
        if (!_ready && Stopwatch.GetElapsedTime(_candidateSince) >= TimeSpan.FromSeconds(stronglyIdentified ? 2 : 12)
            && SendMessageTimeout(handle, 0, 0, 0, 2, 100, out _) != 0)
            _ready = true;
        return _ready;
    }

    public static nint FindWindow(uint processId, bool mainOnly = false)
    {
        nint best = 0;
        long bestArea = 0;
        EnumWindows((window, parameter) =>
        {
            _ = GetWindowThreadProcessId(window, out var owner);
            if (owner != processId || !IsWindowVisible(window) || IsIconic(window) || GetWindow(window, 4) != 0
                || !GetWindowRect(window, out var rect) || (mainOnly && !IsMainGameWindow(window))) return true;
            var area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
            if (area > bestArea) { best = window; bestArea = area; }
            return true;
        }, 0);
        return best;
    }

    internal static bool IsMainGameWindow(nint window, string? gameTitle = null)
    {
        if (!IsWindowVisible(window) || IsIconic(window) || !GetWindowRect(window, out var rect)) return false;
        var style = GetWindowLong(window, -16);
        var extended = GetWindowLong(window, -20);
        if ((extended & 0x80) != 0 || (style & 0x40000000) != 0) return false; // TOOLWINDOW / CHILD
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width < 320 || height < 180) return false;
        if (IsStartupWindow(window)) return false;
        return IsFullMonitor(window) || HasGameRenderClass(window) || MatchesGameTitle(window, gameTitle)
            || (style & 0x00C00000) == 0x00C00000;
    }

    private static bool IsFullMonitor(nint window)
    {
        if (!GetWindowRect(window, out var rect)) return false;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var screen = Forms.Screen.FromHandle(window).Bounds;
        return width >= screen.Width * .9 && height >= screen.Height * .9
            && rect.Left <= screen.Left + screen.Width * .1 && rect.Top <= screen.Top + screen.Height * .1;
    }

    private static bool MatchesGameTitle(nint window, string? gameTitle)
    {
        if (string.IsNullOrWhiteSpace(gameTitle)) return false;
        static string Normalize(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var expected = Normalize(gameTitle);
        var actual = Normalize(WindowText(window));
        return expected.Length >= 4 && actual.Length >= 4
            && (actual.StartsWith(expected, StringComparison.Ordinal) || expected.StartsWith(actual, StringComparison.Ordinal));
    }

    private static bool HasGameRenderClass(nint window)
    {
        var name = new StringBuilder(256);
        GetClassName(window, name, name.Capacity);
        return name.ToString() is "UnrealWindow" or "UnityWndClass" or "SDL_app" or "GLFW30" or "LWJGL" or "grcWindow";
    }

    private static string WindowText(nint window)
    {
        var text = new StringBuilder(1024);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    private static bool IsStartupWindow(nint window)
    {
        var text = WindowText(window).ToLowerInvariant();
        if (new[] { "easy anti-cheat", "easyanticheat", "battleye", "anti-cheat", "anticheat", "configuration", "configurator", "updater" }
            .Any(text.Contains) || text.EndsWith(" launcher", StringComparison.Ordinal)) return true;
        _ = GetWindowThreadProcessId(window, out var id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            var name = process.ProcessName.ToLowerInvariant();
            return name.EndsWith("launcher", StringComparison.Ordinal)
                || new[] { "easyanticheat", "battleye", "beservice", "crashreport", "crashpad", "updater", "configurator" }.Any(name.Contains);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumCallback(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int count);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nuint result);
}
