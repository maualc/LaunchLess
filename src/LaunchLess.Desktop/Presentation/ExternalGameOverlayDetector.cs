using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Detects running games that were not launched through LaunchLess so the in-game overlay
/// works for any open game while LaunchLess is running.
/// </summary>
internal static class ExternalGameOverlayDetector
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int GwlStyle = -16;
    private const uint WsCaption = 0x00C00000;
    private const uint WsThickFrame = 0x00040000;
    private const uint WmClose = 0x0010;

    private static readonly HashSet<string> IgnoredWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
        "MultitaskingViewFrame",
        "ForegroundStaging",
        "Windows.UI.Core.CoreWindow",
        "Shell_InputSwitchTopLevelWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "XamlExplorerHostIslandWindow"
    };

    private static readonly HashSet<string> IgnoredExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows shell & system
        "explorer.exe", "dwm.exe", "shellexperiencehost.exe", "searchhost.exe", "searchapp.exe",
        "startmenuexperiencehost.exe", "lockapp.exe", "textinputhost.exe", "applicationframehost.exe",
        "systemsettings.exe", "taskmgr.exe", "mmc.exe", "regedit.exe", "msiexec.exe", "mspaint.exe",
        "notepad.exe", "calc.exe", "snippingtool.exe", "screenclippinghost.exe",
        // Terminals, editors & dev tools
        "cmd.exe", "powershell.exe", "pwsh.exe", "windowsterminal.exe", "conhost.exe",
        "code.exe", "devenv.exe", "rider64.exe", "idea64.exe", "cursor.exe", "windsurf.exe",
        "antigravity.exe", "notepad++.exe", "sublime_text.exe",
        // Browsers
        "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "opera_gx.exe",
        "vivaldi.exe", "arc.exe", "waterfox.exe", "zen.exe", "iexplore.exe",
        // Communication, productivity & media
        "discord.exe", "discordptb.exe", "discordcanary.exe", "spotify.exe", "slack.exe",
        "teams.exe", "ms-teams.exe", "telegram.exe", "whatsapp.exe", "vlc.exe", "mpv.exe",
        "obs64.exe", "obs32.exe", "winword.exe", "excel.exe", "powerpnt.exe", "outlook.exe",
        "acrobat.exe", "acrord32.exe",
        // Storefront & launcher clients
        "launchless.exe", "launcherless.exe", "steam.exe", "steamwebhelper.exe",
        "epicgameslauncher.exe", "epicwebhelper.exe", "galaxyclient.exe",
        "eadesktop.exe", "eabackgroundservice.exe", "ealauncher.exe", "link2ea.exe",
        "upc.exe", "ubisoftconnect.exe", "ubisoftgamelauncher.exe",
        "battle.net.exe", "socialclubhelper.exe", "xboxpcapp.exe",
        "playnite.desktopapp.exe", "playnite.fullscreenapp.exe", "heroic.exe"
    };

    private static readonly string[] IgnoredExecutableSubstrings =
    [
        "crashhandler", "crashreporter", "crashpad", "ue4prereq", "ueprereq",
        "vcredist", "dxsetup", "unins0", "easyanticheat_eos_setup", "battleye_install"
    ];

    private static readonly string[] KnownGamePathSegments =
    [
        @"\steamapps\common\",
        @"\epic games\",
        @"\gog galaxy\games\",
        @"\gog games\",
        @"\xboxgames\",
        @"\ea games\",
        @"\origin games\",
        @"\ubisoft game launcher\games\",
        @"\riot games\",
        @"\rockstar games\",
        @"\amazon games\library\",
        @"\itch\apps\"
    ];

    private static readonly string[] ExcludedLauncherPathSegments =
    [
        @"\epic games\launcher\",
        @"\riot games\riot client\",
        @"\rockstar games\launcher\",
        @"\rockstar games\social club\"
    ];

    internal static bool IsExternalLaunchId(string? launchId) =>
        !string.IsNullOrEmpty(launchId) && launchId.StartsWith("external:", StringComparison.Ordinal);

    internal static GameLaunchSnapshot? TryDetect(nint hwnd, IReadOnlyList<Game> libraryGames)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return null;
        _ = GetWindowThreadProcessId(hwnd, out var rawPid);
        if (rawPid == 0 || rawPid == (uint)Environment.ProcessId) return null;

        var className = ReadWindowClass(hwnd);
        if (IgnoredWindowClasses.Contains(className)) return null;

        var exePath = LocalProcessTree.ReadExecutablePath(rawPid);
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        var fileName = Path.GetFileName(exePath);
        if (IsIgnoredExecutable(fileName, exePath)) return null;

        var matched = MatchLibraryGameWithCopy(exePath, libraryGames);
        var matchedGame = matched?.Game;
        var isGame = matchedGame is not null
            || IsKnownGameInstallPath(exePath)
            || IsFullscreenGameWindow(hwnd);
        if (!isGame) return null;

        var title = matchedGame?.Title;
        if (string.IsNullOrWhiteSpace(title))
            title = ReadWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title))
            title = Path.GetFileNameWithoutExtension(exePath);

        long creationTicks = 0;
        var isElevated = false;
        try
        {
            using var proc = Process.GetProcessById(checked((int)rawPid));
            creationTicks = proc.StartTime.ToUniversalTime().Ticks;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            isElevated = true;
        }
        catch
        {
            // Keep creationTicks = 0 if process metadata is restricted.
        }

        var evidence = new GameProcessEvidence(checked((int)rawPid), creationTicks, exePath, hwnd, isElevated);
        var observedAtUtc = creationTicks > 0 ? new DateTimeOffset(creationTicks, TimeSpan.Zero) : (DateTimeOffset?)null;
        return new GameLaunchSnapshot(
            LaunchId: $"external:{rawPid}",
            GameId: matchedGame?.Id ?? 0,
            GameCopyId: matched?.Copy?.Id ?? 0,
            ProfileId: string.Empty,
            GameTitle: title,
            State: GameLaunchState.Running,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            Detail: "ExternalGame",
            Process: evidence)
        {
            ObservedAtUtc = observedAtUtc
        };
    }

    internal static bool IsIgnoredExecutable(string fileName, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        if (IgnoredExecutables.Contains(fileName)) return true;
        foreach (var fragment in IgnoredExecutableSubstrings)
            if (fileName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        foreach (var excludedSegment in ExcludedLauncherPathSegments)
            if (fullPath.Contains(excludedSegment, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static bool IsKnownGameInstallPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        foreach (var excludedSegment in ExcludedLauncherPathSegments)
            if (fullPath.Contains(excludedSegment, StringComparison.OrdinalIgnoreCase))
                return false;
        foreach (var segment in KnownGamePathSegments)
            if (fullPath.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static Game? MatchLibraryGame(string exePath, IReadOnlyList<Game> libraryGames) =>
        MatchLibraryGameWithCopy(exePath, libraryGames)?.Game;

    internal static (Game Game, GameCopy? Copy)? MatchLibraryGameWithCopy(string exePath, IReadOnlyList<Game> libraryGames)
    {
        if (string.IsNullOrWhiteSpace(exePath) || libraryGames.Count == 0) return null;
        string normalizedExe;
        try { normalizedExe = Path.GetFullPath(exePath); }
        catch { return null; }

        (Game Game, GameCopy? Copy)? directoryMatch = null;
        int bestDirLength = 0;
        foreach (var game in libraryGames)
        {
            var sourceCopies = game.SourceCopies.Count > 0 ? game.SourceCopies : game.Copies;
            foreach (var copy in sourceCopies)
            {
                if (IsExactPathMatch(normalizedExe, copy.LaunchTarget))
                    return (game, copy);
                if (TryGetContainingDirectory(copy.LaunchTarget, out var copyTargetDir)
                    && IsPathInsideDirectory(normalizedExe, copyTargetDir)
                    && copyTargetDir.Length > bestDirLength)
                {
                    bestDirLength = copyTargetDir.Length;
                    directoryMatch = (game, copy);
                }
                if (!string.IsNullOrWhiteSpace(copy.WorkingDirectory)
                    && IsPathInsideDirectory(normalizedExe, copy.WorkingDirectory)
                    && copy.WorkingDirectory.Length > bestDirLength)
                {
                    bestDirLength = copy.WorkingDirectory.Length;
                    directoryMatch = (game, copy);
                }
            }

            if (IsExactPathMatch(normalizedExe, game.ExecutablePath))
                return (game, sourceCopies.FirstOrDefault(copy => copy.IsInstalled) ?? sourceCopies.FirstOrDefault());

            if (TryGetContainingDirectory(game.ExecutablePath, out var gameDir)
                && IsPathInsideDirectory(normalizedExe, gameDir)
                && gameDir.Length > bestDirLength)
            {
                bestDirLength = gameDir.Length;
                directoryMatch = (game, sourceCopies.FirstOrDefault(copy => copy.IsInstalled) ?? sourceCopies.FirstOrDefault());
            }

            if (!string.IsNullOrWhiteSpace(game.WorkingDirectory)
                && IsPathInsideDirectory(normalizedExe, game.WorkingDirectory)
                && game.WorkingDirectory.Length > bestDirLength)
            {
                bestDirLength = game.WorkingDirectory.Length;
                directoryMatch = (game, sourceCopies.FirstOrDefault(copy => copy.IsInstalled) ?? sourceCopies.FirstOrDefault());
            }
        }
        return directoryMatch;
    }

    internal static bool IsExternalLaunchAlive(string launchId)
    {
        if (!IsExternalLaunchId(launchId)) return true;
        if (!int.TryParse(launchId["external:".Length..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pid) || pid <= 0)
            return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }

    internal static async Task<GameCloseResult> RequestNormalCloseAsync(GameProcessEvidence? evidence, CancellationToken ct)
    {
        if (evidence is null || evidence.ProcessId <= 0) return GameCloseResult.ProcessNotIdentified;
        if (evidence.IsElevated) return GameCloseResult.Elevated;
        if (evidence.WindowHandle == 0 || !IsWindow(evidence.WindowHandle)) return GameCloseResult.WindowUnavailable;
        if (!PostMessage(evidence.WindowHandle, WmClose, 0, 0)) return GameCloseResult.AccessDenied;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsProcessAlive(evidence)) return GameCloseResult.Closed;
            await Task.Delay(150, ct);
        }
        return IsProcessAlive(evidence) ? GameCloseResult.StillRunning : GameCloseResult.Closed;
    }

    internal static GameCloseResult ForceClose(GameProcessEvidence? evidence)
    {
        if (evidence is null || evidence.ProcessId <= 0) return GameCloseResult.ProcessNotIdentified;
        if (evidence.IsElevated) return GameCloseResult.Elevated;
        try
        {
            using var process = Process.GetProcessById(evidence.ProcessId);
            if (process.HasExited) return GameCloseResult.Closed;
            if (evidence.CreationTimeUtcTicks != 0 && process.StartTime.ToUniversalTime().Ticks != evidence.CreationTimeUtcTicks)
                return GameCloseResult.ProcessNotIdentified;
            process.Kill(entireProcessTree: false);
            return GameCloseResult.Closed;
        }
        catch (System.ComponentModel.Win32Exception) { return GameCloseResult.AccessDenied; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        { return GameCloseResult.Failed; }
    }

    private static bool IsProcessAlive(GameProcessEvidence evidence)
    {
        try
        {
            using var process = Process.GetProcessById(evidence.ProcessId);
            if (process.HasExited) return false;
            return evidence.CreationTimeUtcTicks == 0
                || process.StartTime.ToUniversalTime().Ticks == evidence.CreationTimeUtcTicks;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsFullscreenGameWindow(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) return false;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width < 640 || height < 480) return false;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == 0) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return false;

        var monitorWidth = info.Monitor.Right - info.Monitor.Left;
        var monitorHeight = info.Monitor.Bottom - info.Monitor.Top;
        if (width < monitorWidth - 4 || height < monitorHeight - 4) return false;

        var style = unchecked((uint)GetWindowLongPtr(hwnd, GwlStyle).ToInt64());
        var hasNormalFrame = (style & WsCaption) == WsCaption && (style & WsThickFrame) == WsThickFrame;
        return !hasNormalFrame;
    }

    private static bool IsExactPathMatch(string normalizedExe, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) return false;
        try
        {
            return string.Equals(normalizedExe, Path.GetFullPath(candidate), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool TryGetContainingDirectory(string? filePath, out string directory)
    {
        directory = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathFullyQualified(filePath)) return false;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrWhiteSpace(dir)) return false;
            directory = dir;
            return true;
        }
        catch { return false; }
    }

    private static bool IsPathInsideDirectory(string normalizedExe, string directory)
    {
        try
        {
            var fullDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullDir.Length < 4) return false; // Never match a drive root like C:\
            return normalizedExe.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string ReadWindowClass(nint hwnd)
    {
        var buffer = new StringBuilder(128);
        var len = GetClassName(hwnd, buffer, buffer.Capacity);
        return len > 0 ? buffer.ToString(0, len) : string.Empty;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        var buffer = new StringBuilder(256);
        var len = GetWindowText(hwnd, buffer, buffer.Capacity);
        return len > 0 ? buffer.ToString(0, len).Trim() : string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder buffer, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder buffer, int maxCount);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);
}
