using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LauncherLess.Desktop.Services;

// What the Steam client is doing right now. ActiveProcess\ActiveUser is the 32-bit account id of the signed-in account and is
// 0 while the client is open on its sign-in or account chooser window.
internal readonly record struct SteamClientSnapshot(string? ExecutablePath, bool IsRunning, uint ActiveUserId)
{
    public bool IsSignedIn => IsRunning && ActiveUserId != 0;
}

internal static partial class SteamClientProbe
{
    public static SteamClientSnapshot Read()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (root is null) return default;
            var executable = NormalizeExecutable(root.GetValue("SteamExe") as string);
            using var active = root.OpenSubKey("ActiveProcess");
            var pid = active?.GetValue("pid") is int processId ? processId : 0;
            var user = active?.GetValue("ActiveUser") is int accountId ? unchecked((uint)accountId) : 0u;
            return new SteamClientSnapshot(executable, pid > 0 && IsSteamProcess(pid), user);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException)
        {
            return default;
        }
    }

    // True when Steam will not sign in on its own: no saved auto-login account, or the "ask which account" option is on.
    public static bool ExpectsAccountChooser()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (root is null) return false;
            if (string.IsNullOrWhiteSpace(root.GetValue("AutoLoginUser") as string)) return true;
            var steamPath = root.GetValue("SteamPath") as string;
            if (string.IsNullOrWhiteSpace(steamPath)) return false;
            var config = Path.Combine(steamPath.Replace('/', '\\'), "config", "config.vdf");
            return File.Exists(config) && AlwaysShowChooser().IsMatch(File.ReadAllText(config, Encoding.UTF8));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or ArgumentException)
        {
            return false;
        }
    }

    // "-silent" keeps the Steam main window from opening over the launcher. It only applies when Steam is not running yet; an open
    // client just receives the URL. Without a known client the URL goes through the registered protocol handler as before.
    public static ProcessStartInfo CreateLaunch(string launchTarget, string? steamExecutable)
    {
        if (steamExecutable is not null && File.Exists(steamExecutable)
            && Uri.TryCreate(launchTarget, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, "steam", StringComparison.OrdinalIgnoreCase))
        {
            var start = new ProcessStartInfo(steamExecutable) { UseShellExecute = false };
            start.ArgumentList.Add("-silent");
            start.ArgumentList.Add(launchTarget);
            return start;
        }
        return new ProcessStartInfo { FileName = launchTarget, UseShellExecute = true };
    }

    // Best effort: brings the client's sign-in window to the front. Windows may refuse the foreground change.
    public static bool TryFocusSignIn()
    {
        var owners = new HashSet<uint>();
        foreach (var name in new[] { "steamwebhelper", "steam" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process) owners.Add((uint)process.Id);
        if (owners.Count == 0) return false;
        nint found = 0;
        EnumWindows((window, parameter) =>
        {
            if (!IsWindowVisible(window) || GetWindowTextLength(window) == 0) return true;
            GetWindowThreadProcessId(window, out var owner);
            if (!owners.Contains(owner)) return true;
            found = window;
            return false;
        }, 0);
        if (found == 0) return false;
        if (IsIconic(found)) _ = ShowWindow(found, 9);
        return SetForegroundWindow(found);
    }

    private static string? NormalizeExecutable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { return Path.GetFullPath(value.Replace('/', '\\')); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool IsSteamProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && string.Equals(process.ProcessName, "steam", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception) { return false; }
    }

    [GeneratedRegex("\"AlwaysShowUserChooser\"\\s+\"1\"", RegexOptions.IgnoreCase)]
    private static partial Regex AlwaysShowChooser();

    private delegate bool EnumWindowsProc(nint window, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
}
