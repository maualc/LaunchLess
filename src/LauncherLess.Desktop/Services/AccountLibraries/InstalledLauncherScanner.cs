using LauncherLess.Desktop.Models;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.AccountLibraries;

public sealed class InstalledLauncherScanner
{
    private static readonly Regex RockstarUninstall = new(
        @"(?:""(?<path>[^""]*\\(?:Launcher|uninstall)\.exe)""|(?<path>[^\s""]*\\(?:Launcher|uninstall)\.exe))\s+-uninstall=(?<id>[a-z0-9_]+)(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Dictionary<string, string[]> RockstarExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gta5"] = ["GTA5.exe", "PlayGTAV.exe"], ["gta5_gen9"] = ["GTA5_Enhanced.exe", "GTA5_Enhanced_BE.exe"],
        ["rdr"] = ["RDR.exe"], ["rdr2"] = ["RDR2.exe"], ["lanoire"] = ["LANoire.exe"], ["lanoirevr"] = ["LANoireVR.exe"],
        ["mp3"] = ["MaxPayne3.exe"], ["gtasa"] = ["gta_sa.exe"], ["gta3"] = ["gta3.exe"], ["gtavc"] = ["gta-vc.exe"],
        ["bully"] = ["Bully.exe"], ["gta4"] = ["GTAIV.exe"],
        ["gta3unreal"] = ["Gameface/Binaries/Win64/LibertyCity.exe"], ["gtavcunreal"] = ["Gameface/Binaries/Win64/ViceCity.exe"],
        ["gtasaunreal"] = ["Gameface/Binaries/Win64/SanAndreas.exe"]
    };
    public IReadOnlyList<InstalledGameImport> Scan(IEnumerable<string>? otherStoreInstallations = null)
    {
        var otherStoreRoots = InstalledStoreScanner.NormalizeInstallDirectories(otherStoreInstallations);
        var result = new List<InstalledGameImport>();
        foreach (var entry in InstalledStoreScanner.GetInstalledUninstallEntries())
        {
            if (!IsRockstarPublisher(entry.Publisher) || string.IsNullOrWhiteSpace(entry.InstallLocation) || !Directory.Exists(entry.InstallLocation)) continue;
            var rockstar = ParseRockstar(entry, otherStoreRoots);
            if (rockstar is not null) { result.Add(rockstar); continue; }
        }
        return result.GroupBy(game => (game.Store, game.ExternalId)).Select(group => group.First()).ToArray();
    }

    internal static InstalledGameImport? ParseRockstar(InstalledStoreScanner.InstalledApplicationEntry entry,
        IEnumerable<string>? otherStoreInstallations = null) =>
        IsRockstarPublisher(entry.Publisher)
            ? ParseRockstar(entry.DisplayName, entry.InstallLocation, entry.UninstallString, otherStoreInstallations)
            : null;

    public static InstalledGameImport? ParseRockstar(string title, string directory, string uninstall, IEnumerable<string>? otherStoreInstallations = null)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var match = RockstarUninstall.Match(uninstall ?? "");
        if (!match.Success || !RockstarExecutables.TryGetValue(match.Groups["id"].Value, out var executables)) return null;
        var root = NormalizeDirectory(directory);
        var uninstaller = NormalizeDirectory(match.Groups["path"].Value);
        if (root is null || uninstaller is null || !Directory.Exists(root) || !File.Exists(uninstaller)
            || !IsAllowedRockstarUninstaller(root, uninstaller)) return null;

        var excludedRoots = InstalledStoreScanner.NormalizeInstallDirectories(otherStoreInstallations);
        if (InstalledStoreScanner.HasOtherStoreInstallation(root, excludedRoots)) return null;

        var executable = executables.Select(relative => Path.GetFullPath(Path.Combine(root, relative)))
            .FirstOrDefault(path => IsWithinDirectory(root, path) && File.Exists(path));
        return executable is null ? null : new("Rockstar", match.Groups["id"].Value, title.Trim(), executable, "", root);
    }

    public static string? FindRockstarLauncher()
    {
        var custom = InstalledStoreScanner.GetInstalledUninstallEntries()
            .Where(entry => entry.DisplayName.Contains("Rockstar Games Launcher", StringComparison.OrdinalIgnoreCase))
            .Where(entry => IsRockstarPublisher(entry.Publisher))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.InstallLocation))
            .Select(entry => Path.Combine(entry.InstallLocation, "Launcher.exe"));
        var defaults = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Select(root => Path.Combine(root, "Rockstar Games", "Launcher", "Launcher.exe"));
        return custom.Concat(defaults).FirstOrDefault(File.Exists);
    }

    private static bool IsRockstarPublisher(string publisher) =>
        publisher.Contains("Rockstar", StringComparison.OrdinalIgnoreCase)
        || publisher.Contains("Take-Two", StringComparison.OrdinalIgnoreCase);

    private static bool IsAllowedRockstarUninstaller(string gameRoot, string executablePath)
    {
        if (IsWithinDirectory(gameRoot, executablePath)) return true;
        var segments = executablePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Zip(segments.Skip(1), (left, right) => left.Equals("Rockstar Games", StringComparison.OrdinalIgnoreCase)
            && right.Equals("Launcher", StringComparison.OrdinalIgnoreCase)).Any(matches => matches);
    }

    private static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static bool IsWithinDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.TrimEndingDirectorySeparator(directory), path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    public static string? FindEaClient()
    {
        var candidates = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(root => Path.Combine(root, "Electronic Arts", "EA Desktop", "EA Desktop", "EADesktop.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

}
