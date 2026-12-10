using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxExternalGameMatch(
    int Pid,
    ulong StartTime,
    string Title,
    long? GameId,
    long? GameCopyId,
    string? ExecutablePath,
    string? SteamAppId,
    string MatchedReason);

/// <summary>
/// Detects running games on Linux via procfs that were launched outside LaunchLess,
/// enabling the in-game overlay and session controls for any active game.
/// </summary>
public static class LinuxExternalGameDetector
{
    private const int SigTerm = 15;
    private const int SigKill = 9;

    internal static readonly HashSet<string> IgnoredExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        // Linux shells & system
        "systemd", "bash", "zsh", "sh", "fish", "dbus-daemon", "pipewire", "wireplumber",
        "pulseaudio", "xdg-desktop-portal", "gnome-shell", "plasmashell", "kwin_wayland",
        "kwin_x11", "hyprland", "sway", "Xorg", "Xwayland", "gamescope", "gamemoded",
        "mangohud", "wineserver", "explorer.exe", "services.exe", "svchost.exe", "conhost.exe",
        // Browsers
        "firefox", "chrome", "chromium", "brave", "vivaldi", "opera", "zen", "epiphany",
        // Editors & dev tools
        "code", "cursor", "rider", "idea", "nvim", "vim", "dotnet", "node", "python3",
        // Comms & media
        "discord", "spotify", "telegram-desktop", "vlc", "mpv", "obs",
        // Launchers & runtime plumbing
        "launchless", "LaunchLess.App.Avalonia", "steam", "steamwebhelper", "heroic",
        "lutris", "bottles", "legendary", "gogdl", "nile", "umu-run", "pressure-vessel",
        "reaper", "pv-adverb", "bwrap", "srt-bwrap", "fossilize_replay"
    };

    internal static readonly string[] IgnoredExecutableSubstrings =
    [
        "crashhandler", "crashreporter", "crashpad", "unins0", "vcredist",
        "dxsetup", "easyanticheat_eos_setup", "battleye_install"
    ];

    internal static readonly string[] KnownGamePathSegments =
    [
        "/steamapps/common/",
        "/games/heroic/",
        "/gog games/",
        "/itch/apps/",
        "/heroic/prefixes/",
        "/epic games/",
        "/ubisoft game launcher/games/",
        "/ea games/"
    ];

    internal static readonly string[] ExcludedPathSegments =
    [
        "/steamapps/common/proton",
        "/steamapps/common/steamlinuxruntime",
        "/steamapps/common/steamworks shared",
        "/lutris/runners/",
        "/heroic/tools/",
        "/epic games/launcher/"
    ];

    private static readonly HashSet<string> WineLoaderExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "wine", "wine64", "wine-preloader", "wine64-preloader"
    };

    private static readonly HashSet<string> WrapperExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "wine", "wine64", "wine-preloader", "wine64-preloader", "start.sh", "run.sh", "launch.sh"
    };

    public static IReadOnlyList<LinuxExternalGameMatch> DetectRunningGames(
        IReadOnlyList<Game> libraryGames,
        string procRoot = "/proc")
    {
        if (!Directory.Exists(procRoot))
            return [];

        libraryGames ??= [];
        var selfPid = Environment.ProcessId;
        var candidates = new List<(LinuxExternalGameMatch Match, int Priority, bool IsWrapper)>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };

        foreach (var directory in Directory.EnumerateDirectories(procRoot, "*", options))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                || pid <= 1 || pid == selfPid)
                continue;

            var info = LinuxProcfs.ReadProcessInfo(pid, procRoot);
            if (info is null || info.State is 'Z' or 'X')
                continue;

            var candidate = EvaluateProcess(info, libraryGames, procRoot);
            if (candidate is not null)
                candidates.Add(candidate.Value);
        }

        if (candidates.Count <= 1)
            return candidates.Count == 1 ? [candidates[0].Match] : [];

        var deduplicated = new Dictionary<(long GameId, string Title), (LinuxExternalGameMatch Match, int Priority, bool IsWrapper)>(
            new MatchKeyComparer());

        foreach (var item in candidates)
        {
            var key = (item.Match.GameId ?? 0L, item.Match.Title);
            if (!deduplicated.TryGetValue(key, out var existing) || IsBetterCandidate(item, existing))
                deduplicated[key] = item;
        }

        return deduplicated.Values
            .OrderByDescending(entry => entry.Match.GameId.HasValue)
            .ThenBy(entry => entry.Priority)
            .ThenBy(entry => entry.Match.Pid)
            .Select(entry => entry.Match)
            .ToArray();
    }

    public static bool IsMatchAlive(LinuxExternalGameMatch match, string procRoot = "/proc")
    {
        if (match is null || match.Pid <= 1)
            return false;
        var proc = LinuxProcfs.ReadProcess(match.Pid, procRoot);
        if (proc is not { State: not ('Z' or 'X') } found)
            return false;
        return match.StartTime == 0 || found.StartTime == match.StartTime;
    }

    [SupportedOSPlatform("linux")]
    public static bool TryRequestClose(LinuxExternalGameMatch match) =>
        TrySendSignal(match, SigTerm);

    [SupportedOSPlatform("linux")]
    public static bool TryForceClose(LinuxExternalGameMatch match) =>
        TrySendSignal(match, SigKill);

    [SupportedOSPlatform("linux")]
    private static bool TrySendSignal(LinuxExternalGameMatch match, int signal)
    {
        if (!IsMatchAlive(match))
            return false;
        try
        {
            return Kill(match.Pid, signal) == 0;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static bool IsIgnoredExecutable(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        var trimmed = fileName.Trim();
        if (IgnoredExecutables.Contains(trimmed))
            return true;
        foreach (var fragment in IgnoredExecutableSubstrings)
        {
            if (trimmed.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsExcludedPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var normalized = NormalizeUnixPath(path);
        foreach (var segment in ExcludedPathSegments)
        {
            if (normalized.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool IsKnownGameInstallPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var normalized = NormalizeUnixPath(path);
        if (IsExcludedPath(normalized))
            return false;
        foreach (var segment in KnownGamePathSegments)
        {
            if (normalized.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static (LinuxExternalGameMatch Match, int Priority, bool IsWrapper)? EvaluateProcess(
        LinuxProcessInfo info,
        IReadOnlyList<Game> libraryGames,
        string procRoot)
    {
        var rawExePath = info.ExecutablePath;
        var exeName = ExtractFileName(rawExePath);
        var isWineLoader = !string.IsNullOrWhiteSpace(exeName) && WineLoaderExecutables.Contains(exeName)
            || (!string.IsNullOrWhiteSpace(info.CommandName) && WineLoaderExecutables.Contains(info.CommandName));

        var cmdTarget = ExtractCommandLineExecutable(info.CommandLine);
        var cmdTargetName = ExtractFileName(cmdTarget);

        // Skip ignored executables by comm, exe filename, or Wine/command-line target filename.
        if (IsIgnoredExecutable(info.CommandName)
            || IsIgnoredExecutable(exeName)
            || IsIgnoredExecutable(cmdTargetName))
            return null;

        // Skip processes running from excluded runtime/launcher paths (except Wine loaders running an actual game in cmdline).
        if (!isWineLoader && (IsExcludedPath(rawExePath) || IsExcludedPath(cmdTarget)))
            return null;
        if (isWineLoader && IsExcludedPath(cmdTarget))
            return null;
        if (string.IsNullOrWhiteSpace(rawExePath) && string.IsNullOrWhiteSpace(cmdTarget) && IsExcludedPath(info.CommandLine))
            return null;

        var steamAppId = ReadSteamAppId(info.Pid, procRoot);
        var effectiveExe = !isWineLoader && !string.IsNullOrWhiteSpace(rawExePath)
            ? rawExePath
            : !string.IsNullOrWhiteSpace(cmdTarget) ? cmdTarget : rawExePath;
        var isWrapper = isWineLoader || IsWrapperExecutable(effectiveExe ?? info.CommandName);

        // Priority 1: Library match by executable path, containing directory, or Proton/Wine command line.
        if (libraryGames.Count > 0 && TryMatchLibraryByPath(info, effectiveExe, libraryGames) is { } pathMatch)
        {
            return (new LinuxExternalGameMatch(
                Pid: info.Pid,
                StartTime: info.StartTime,
                Title: pathMatch.Game.Title,
                GameId: pathMatch.Game.Id,
                GameCopyId: pathMatch.Copy?.Id,
                ExecutablePath: effectiveExe,
                SteamAppId: steamAppId,
                MatchedReason: pathMatch.Reason), Priority: 1, IsWrapper: isWrapper);
        }

        // Priority 2: Library match by SteamAppId environment variable.
        if (libraryGames.Count > 0 && !string.IsNullOrWhiteSpace(steamAppId)
            && TryMatchLibraryBySteamAppId(steamAppId, libraryGames) is { } steamMatch)
        {
            return (new LinuxExternalGameMatch(
                Pid: info.Pid,
                StartTime: info.StartTime,
                Title: steamMatch.Game.Title,
                GameId: steamMatch.Game.Id,
                GameCopyId: steamMatch.Copy.Id,
                ExecutablePath: effectiveExe,
                SteamAppId: steamAppId,
                MatchedReason: "SteamAppId"), Priority: 2, IsWrapper: isWrapper);
        }

        // Priority 3: Known Linux game install path match.
        string? knownPathSource = null;
        if (IsKnownGameInstallPath(effectiveExe))
            knownPathSource = effectiveExe;
        else if (IsKnownGameInstallPath(rawExePath))
            knownPathSource = rawExePath;
        else if (IsKnownGameInstallPath(info.CommandLine))
            knownPathSource = info.CommandLine;
        else if (IsKnownGameInstallPath(info.WorkingDirectory))
            knownPathSource = info.WorkingDirectory;

        if (knownPathSource is not null)
        {
            var title = InferTitleFromKnownPath(knownPathSource)
                ?? InferTitleFromExecutable(effectiveExe, info.CommandName);
            return (new LinuxExternalGameMatch(
                Pid: info.Pid,
                StartTime: info.StartTime,
                Title: title,
                GameId: null,
                GameCopyId: null,
                ExecutablePath: effectiveExe,
                SteamAppId: steamAppId,
                MatchedReason: "KnownGamePath"), Priority: 3, IsWrapper: isWrapper);
        }

        return null;
    }

    private static (Game Game, GameCopy? Copy, string Reason)? TryMatchLibraryByPath(
        LinuxProcessInfo info,
        string? effectiveExe,
        IReadOnlyList<Game> libraryGames)
    {
        var normalizedExe = NormalizeComparablePath(effectiveExe);
        var normalizedRawExe = NormalizeComparablePath(info.ExecutablePath);
        var normalizedCwd = NormalizeComparablePath(info.WorkingDirectory);
        var normalizedCmdline = string.IsNullOrWhiteSpace(info.CommandLine)
            ? null
            : NormalizeUnixPath(info.CommandLine);

        (Game Game, GameCopy? Copy, string Reason)? bestDirMatch = null;
        var bestDirLength = 0;

        foreach (var game in libraryGames)
        {
            var sourceCopies = game.SourceCopies.Count > 0 ? game.SourceCopies : game.Copies;
            var fallbackCopy = sourceCopies.FirstOrDefault(copy => copy.IsInstalled) ?? sourceCopies.FirstOrDefault();

            foreach (var copy in sourceCopies)
            {
                if (IsExactPathMatch(normalizedExe, copy.LaunchTarget)
                    || IsExactPathMatch(normalizedRawExe, copy.LaunchTarget))
                    return (game, copy, "LibraryPath");

                ConsiderDirectoryMatch(
                    GetContainingDirectory(copy.LaunchTarget),
                    game, copy, normalizedExe, normalizedRawExe, normalizedCwd, normalizedCmdline,
                    ref bestDirMatch, ref bestDirLength);
                ConsiderDirectoryMatch(
                    copy.WorkingDirectory,
                    game, copy, normalizedExe, normalizedRawExe, normalizedCwd, normalizedCmdline,
                    ref bestDirMatch, ref bestDirLength);
            }

            if (IsExactPathMatch(normalizedExe, game.ExecutablePath)
                || IsExactPathMatch(normalizedRawExe, game.ExecutablePath))
                return (game, fallbackCopy, "LibraryPath");

            ConsiderDirectoryMatch(
                GetContainingDirectory(game.ExecutablePath),
                game, fallbackCopy, normalizedExe, normalizedRawExe, normalizedCwd, normalizedCmdline,
                ref bestDirMatch, ref bestDirLength);
            ConsiderDirectoryMatch(
                game.WorkingDirectory,
                game, fallbackCopy, normalizedExe, normalizedRawExe, normalizedCwd, normalizedCmdline,
                ref bestDirMatch, ref bestDirLength);
        }

        return bestDirMatch;
    }

    private static void ConsiderDirectoryMatch(
        string? candidateDir,
        Game game,
        GameCopy? copy,
        string? normalizedExe,
        string? normalizedRawExe,
        string? normalizedCwd,
        string? normalizedCmdline,
        ref (Game Game, GameCopy? Copy, string Reason)? bestMatch,
        ref int bestLength)
    {
        var dir = NormalizeComparablePath(candidateDir);
        if (string.IsNullOrEmpty(dir) || dir.Length < 4 || dir.Length <= bestLength)
            return;

        if (IsInsideDirectory(normalizedExe, dir)
            || IsInsideDirectory(normalizedRawExe, dir)
            || IsInsideDirectory(normalizedCwd, dir))
        {
            bestLength = dir.Length;
            bestMatch = (game, copy, "LibraryPath");
            return;
        }

        if (!string.IsNullOrEmpty(normalizedCmdline)
            && (normalizedCmdline.Contains(dir + "/", StringComparison.OrdinalIgnoreCase)
                || normalizedCmdline.EndsWith(dir, StringComparison.OrdinalIgnoreCase)))
        {
            bestLength = dir.Length;
            bestMatch = (game, copy, "LibraryCommandLine");
        }
    }

    private static (Game Game, GameCopy Copy)? TryMatchLibraryBySteamAppId(
        string steamAppId,
        IReadOnlyList<Game> libraryGames)
    {
        foreach (var game in libraryGames)
        {
            var sourceCopies = game.SourceCopies.Count > 0 ? game.SourceCopies : game.Copies;
            foreach (var copy in sourceCopies)
            {
                if (string.Equals(copy.Store, "Steam", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(copy.ExternalId?.Trim(), steamAppId, StringComparison.Ordinal))
                    return (game, copy);
            }
        }
        return null;
    }

    private static string? ReadSteamAppId(int pid, string procRoot)
    {
        var value = LinuxProcfs.ReadProcessEnvironmentVariable(pid, "SteamAppId", procRoot)
            ?? LinuxProcfs.ReadProcessEnvironmentVariable(pid, "SteamGameId", procRoot);
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed == "0" ? null : trimmed;
    }

    private static bool IsBetterCandidate(
        (LinuxExternalGameMatch Match, int Priority, bool IsWrapper) candidate,
        (LinuxExternalGameMatch Match, int Priority, bool IsWrapper) existing)
    {
        if (candidate.Match.GameId.HasValue != existing.Match.GameId.HasValue)
            return candidate.Match.GameId.HasValue;
        if (candidate.Priority != existing.Priority)
            return candidate.Priority < existing.Priority;
        if (candidate.IsWrapper != existing.IsWrapper)
            return !candidate.IsWrapper;
        return !string.IsNullOrWhiteSpace(candidate.Match.ExecutablePath)
            && string.IsNullOrWhiteSpace(existing.Match.ExecutablePath);
    }

    private static bool IsWrapperExecutable(string? pathOrName)
    {
        var name = ExtractFileName(pathOrName);
        if (string.IsNullOrWhiteSpace(name))
            return false;
        return WrapperExecutableNames.Contains(name)
            || name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractCommandLineExecutable(string? cmdline)
    {
        if (string.IsNullOrWhiteSpace(cmdline))
            return null;
        var trimmed = cmdline.Trim();
        if (trimmed.Length == 0)
            return null;

        // If quoted, return the quoted token.
        if (trimmed[0] is '"' or '\'')
        {
            var quote = trimmed[0];
            var end = trimmed.IndexOf(quote, 1);
            if (end > 1)
                return trimmed[1..end];
        }

        // If the command line contains a path with an explicit .exe/.x86_64/.bin/.AppImage suffix, capture up to that extension
        // so paths with spaces (e.g. "Z:\...\Hollow Knight\Hollow Knight.exe --fullscreen") remain intact.
        var extEnd = FindExecutableExtensionEnd(trimmed);
        if (extEnd > 0)
        {
            // If preceded by another flag or wrapper token separated by " /" or " Z:\", pick the last path start before extEnd.
            var slice = trimmed[..extEnd];
            var wineDriveIdx = FindLastWineDriveIndex(slice);
            if (wineDriveIdx >= 0)
                return slice[wineDriveIdx..].Trim();
            var slashArgIdx = slice.LastIndexOf(" /", StringComparison.Ordinal);
            if (slashArgIdx >= 0)
                return slice[(slashArgIdx + 1)..].Trim();
            return slice.Trim();
        }

        var firstSpace = trimmed.IndexOf(' ');
        return firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
    }

    private static int FindExecutableExtensionEnd(string text)
    {
        ReadOnlySpan<string> extensions = [".exe", ".x86_64", ".x86", ".bin", ".appimage"];
        var best = -1;
        foreach (var ext in extensions)
        {
            var idx = text.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                var end = idx + ext.Length;
                if (end == text.Length || char.IsWhiteSpace(text[end]) || text[end] is '"' or '\'')
                {
                    if (end > best) best = end;
                    break;
                }
                idx = text.IndexOf(ext, end, StringComparison.OrdinalIgnoreCase);
            }
        }
        return best;
    }

    private static int FindLastWineDriveIndex(string text)
    {
        for (var i = text.Length - 3; i >= 0; i--)
        {
            if (char.IsAsciiLetter(text[i]) && text[i + 1] == ':' && text[i + 2] is '\\' or '/'
                && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                return i;
        }
        return -1;
    }

    private static string? InferTitleFromKnownPath(string path)
    {
        var normalized = NormalizeUnixPath(path);
        foreach (var segment in KnownGamePathSegments)
        {
            var idx = normalized.IndexOf(segment, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            var start = idx + segment.Length;
            if (start >= normalized.Length) continue;
            var slash = normalized.IndexOf('/', start);
            var folder = (slash > start ? normalized[start..slash] : normalized[start..]).Trim();
            if (!string.IsNullOrWhiteSpace(folder))
                return folder;
        }
        return null;
    }

    private static string InferTitleFromExecutable(string? executablePath, string commandName)
    {
        var fileName = ExtractFileName(executablePath);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            if (!string.IsNullOrWhiteSpace(stem))
                return stem;
        }
        return string.IsNullOrWhiteSpace(commandName) ? "Unknown Game" : commandName;
    }

    private static bool IsExactPathMatch(string? normalizedProcessPath, string? libraryCandidate)
    {
        if (string.IsNullOrEmpty(normalizedProcessPath) || string.IsNullOrWhiteSpace(libraryCandidate))
            return false;
        var normalizedCandidate = NormalizeComparablePath(libraryCandidate);
        return !string.IsNullOrEmpty(normalizedCandidate)
            && string.Equals(normalizedProcessPath, normalizedCandidate, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInsideDirectory(string? normalizedPath, string normalizedDir)
    {
        if (string.IsNullOrEmpty(normalizedPath))
            return false;
        return normalizedPath.Equals(normalizedDir, StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith(normalizedDir + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetContainingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var normalized = NormalizeUnixPath(path).TrimEnd('/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash > 0 ? normalized[..lastSlash] : null;
    }

    private static string? NormalizeComparablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var normalized = NormalizeUnixPath(path.Trim()).TrimEnd('/');
        if (normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '/')
            normalized = normalized[2..];
        return normalized.Length == 0 ? null : normalized;
    }

    private static string NormalizeUnixPath(string path) =>
        path.Replace('\\', '/');

    private static string? ExtractFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var normalized = NormalizeUnixPath(path.Trim()).TrimEnd('/');
        var slash = normalized.LastIndexOf('/');
        var name = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private sealed class MatchKeyComparer : IEqualityComparer<(long GameId, string Title)>
    {
        public bool Equals((long GameId, string Title) x, (long GameId, string Title) y) =>
            x.GameId == y.GameId && string.Equals(x.Title, y.Title, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((long GameId, string Title) obj) =>
            HashCode.Combine(obj.GameId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Title ?? string.Empty));
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int sig);
}
