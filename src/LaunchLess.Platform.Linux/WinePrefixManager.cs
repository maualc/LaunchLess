using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class WinePrefixManager(LinuxGameLauncher launcher)
{
    public static string GetDriveCDirectory(string prefixPath)
    {
        var full = Path.GetFullPath(prefixPath);
        var pfxDriveC = Path.Combine(full, "pfx", "drive_c");
        if (Directory.Exists(pfxDriveC)) return pfxDriveC;
        var directDriveC = Path.Combine(full, "drive_c");
        return Directory.Exists(directDriveC) ? directDriveC : pfxDriveC;
    }

    public static string GetSteamUserDirectory(string prefixPath)
    {
        var driveC = GetDriveCDirectory(prefixPath);
        var steamUser = Path.Combine(driveC, "users", "steamuser");
        if (Directory.Exists(steamUser)) return steamUser;
        var usersDir = Path.Combine(driveC, "users");
        if (Directory.Exists(usersDir))
        {
            var existing = Directory.EnumerateDirectories(usersDir)
                .FirstOrDefault(dir => !Path.GetFileName(dir).Equals("Public", StringComparison.OrdinalIgnoreCase));
            if (existing is not null) return existing;
        }
        return steamUser;
    }

    /// <summary>
    /// Maps a Windows save path template (e.g. %APPDATA%\Game, %LOCALAPPDATA%\Game, %USERPROFILE%\Documents\My Games\X,
    /// or C:\Users\foo\AppData\Roaming\Game) into the corresponding path inside a Wine/Proton prefix.
    /// </summary>
    public static string? ResolveWindowsSavePathInPrefix(string prefixPath, string windowsSavePath)
    {
        if (string.IsNullOrWhiteSpace(prefixPath) || string.IsNullOrWhiteSpace(windowsSavePath))
            return null;

        var driveC = GetDriveCDirectory(prefixPath);
        var userRoot = GetSteamUserDirectory(prefixPath);
        var normalized = windowsSavePath.Trim().Replace('\\', '/');

        string? mapped = null;
        if (TryStripPrefix(normalized, "%APPDATA%", out var rest) || TryStripPrefix(normalized, "{AppData}", out rest))
            mapped = CombineSafe(Path.Combine(userRoot, "AppData", "Roaming"), rest);
        else if (TryStripPrefix(normalized, "%LOCALAPPDATA%", out rest) || TryStripPrefix(normalized, "{LocalAppData}", out rest))
            mapped = CombineSafe(Path.Combine(userRoot, "AppData", "Local"), rest);
        else if (TryStripPrefix(normalized, "%USERPROFILE%", out rest) || TryStripPrefix(normalized, "{UserProfile}", out rest))
            mapped = CombineSafe(userRoot, rest);
        else if (TryStripPrefix(normalized, "%DOCUMENTS%", out rest) || TryStripPrefix(normalized, "{Documents}", out rest))
            mapped = CombineSafe(Path.Combine(userRoot, "Documents"), rest);
        else if (TryStripPrefix(normalized, "%PUBLIC%", out rest) || TryStripPrefix(normalized, "{Public}", out rest))
            mapped = CombineSafe(Path.Combine(driveC, "users", "Public"), rest);
        else if (TryStripPrefix(normalized, "%PROGRAMDATA%", out rest))
            mapped = CombineSafe(Path.Combine(driveC, "ProgramData"), rest);
        else if (normalized.StartsWith("C:/Users/", StringComparison.OrdinalIgnoreCase))
        {
            var remainder = normalized["C:/Users/".Length..];
            var slash = remainder.IndexOf('/');
            if (slash > 0)
            {
                var userSegment = remainder[..slash];
                var tail = remainder[(slash + 1)..];
                mapped = userSegment.Equals("Public", StringComparison.OrdinalIgnoreCase)
                    ? CombineSafe(Path.Combine(driveC, "users", "Public"), tail)
                    : CombineSafe(userRoot, tail);
            }
        }
        else if (normalized.StartsWith("C:/", StringComparison.OrdinalIgnoreCase))
        {
            mapped = CombineSafe(driveC, normalized["C:/".Length..]);
        }

        return mapped;
    }

    public ProcessStartInfo PreparePrefixTool(string prefixPath, string toolName, string? protonDirectory = null)
    {
        if (toolName is not ("winecfg" or "winetricks"))
            throw new ArgumentException("Only winecfg and winetricks are supported prefix tools.", nameof(toolName));
        if (!Path.IsPathFullyQualified(prefixPath))
            throw new ArgumentException("The prefix path must be absolute.", nameof(prefixPath));

        var fullPrefix = Path.GetFullPath(prefixPath);
        Directory.CreateDirectory(fullPrefix);

        if (toolName == "winetricks")
        {
            var winetricks = launcher.LocateExecutable("winetricks")
                ?? throw new FileNotFoundException("winetricks is not installed on PATH.", "winetricks");
            var start = new ProcessStartInfo(winetricks) { UseShellExecute = false, WorkingDirectory = fullPrefix };
            start.Environment["WINEPREFIX"] = Directory.Exists(Path.Combine(fullPrefix, "pfx")) ? Path.Combine(fullPrefix, "pfx") : fullPrefix;
            if (!string.IsNullOrWhiteSpace(protonDirectory))
            {
                var protonWine = Path.Combine(protonDirectory, "files", "bin", "wine");
                if (File.Exists(protonWine)) start.Environment["WINE"] = protonWine;
            }
            return start;
        }

        // winecfg: prefer umu-run winecfg if available so Proton prefix matches runtime, else system winecfg
        if (launcher.LocateExecutable("umu-run") is { } umu)
        {
            var start = new ProcessStartInfo(umu) { UseShellExecute = false, WorkingDirectory = fullPrefix };
            start.ArgumentList.Add("winecfg");
            start.Environment["WINEPREFIX"] = fullPrefix;
            if (!string.IsNullOrWhiteSpace(protonDirectory))
                start.Environment["PROTONPATH"] = protonDirectory;
            return start;
        }

        var winecfg = launcher.LocateExecutable("winecfg")
            ?? throw new FileNotFoundException("Neither umu-run nor winecfg was found on PATH.", "winecfg");
        var fallback = new ProcessStartInfo(winecfg) { UseShellExecute = false, WorkingDirectory = fullPrefix };
        fallback.Environment["WINEPREFIX"] = Directory.Exists(Path.Combine(fullPrefix, "pfx")) ? Path.Combine(fullPrefix, "pfx") : fullPrefix;
        return fallback;
    }

    public bool OpenDriveC(string prefixPath)
    {
        var dir = GetDriveCDirectory(prefixPath);
        var target = Directory.Exists(dir) ? dir : prefixPath;
        if (!Directory.Exists(target)) return false;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = false, ArgumentList = { target } });
            return p is not null;
        }
        catch { return false; }
    }

    private static bool TryStripPrefix(string input, string prefix, out string rest)
    {
        if (input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            rest = input[prefix.Length..].TrimStart('/');
            return true;
        }
        rest = "";
        return false;
    }

    private static string? CombineSafe(string baseDir, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return baseDir;
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or "..")) return null;
        var combined = Path.GetFullPath(Path.Combine([baseDir, .. segments]));
        return FileSystemPaths.IsOutsideRoot(Path.GetRelativePath(baseDir, combined)) ? null : combined;
    }
}
