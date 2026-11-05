using LauncherLess.Desktop.Models;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.AccountLibraries;

public sealed class InstalledLauncherScanner
{
    private static readonly Dictionary<string, string[]> RockstarExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gta5"] = ["GTA5.exe", "PlayGTAV.exe"], ["gta5_gen9"] = ["GTA5_Enhanced.exe", "GTA5_Enhanced_BE.exe"],
        ["rdr"] = ["RDR.exe"], ["rdr2"] = ["RDR2.exe"], ["lanoire"] = ["LANoire.exe"], ["lanoirevr"] = ["LANoireVR.exe"],
        ["mp3"] = ["MaxPayne3.exe"], ["gtasa"] = ["gta_sa.exe"], ["gta3"] = ["gta3.exe"], ["gtavc"] = ["gta-vc.exe"],
        ["bully"] = ["Bully.exe"], ["gta4"] = ["GTAIV.exe"],
        ["gta3unreal"] = ["Gameface/Binaries/Win64/LibertyCity.exe"], ["gtavcunreal"] = ["Gameface/Binaries/Win64/ViceCity.exe"],
        ["gtasaunreal"] = ["Gameface/Binaries/Win64/SanAndreas.exe"]
    };
    public IReadOnlyList<InstalledGameImport> Scan()
    {
        var result = new List<InstalledGameImport>();
        foreach (var entry in InstalledStoreScanner.GetInstalledUninstallEntries())
        {
            if (string.IsNullOrWhiteSpace(entry.InstallLocation) || !Directory.Exists(entry.InstallLocation)) continue;
            var rockstar = ParseRockstar(entry.DisplayName, entry.InstallLocation, entry.UninstallString);
            if (rockstar is not null) { result.Add(rockstar); continue; }
        }
        return result.GroupBy(game => (game.Store, game.ExternalId)).Select(group => group.First()).ToArray();
    }

    public static InstalledGameImport? ParseRockstar(string title, string directory, string uninstall)
    {
        var match = Regex.Match(uninstall, @"(?:Launcher|uninstall)\.exe[""\s]+.*?-uninstall=([a-z0-9_]+)(?:\s|$|"")", RegexOptions.IgnoreCase);
        if (!match.Success || !RockstarExecutables.TryGetValue(match.Groups[1].Value, out var executables) || !Directory.Exists(directory)) return null;
        var executable = executables.Select(relative => Path.GetFullPath(Path.Combine(directory, relative))).FirstOrDefault(File.Exists);
        return executable is null ? null : new("Rockstar", match.Groups[1].Value, title, executable, "", Path.GetFullPath(directory));
    }

    public static string? FindRockstarLauncher()
    {
        var custom = InstalledStoreScanner.GetInstalledUninstallEntries()
            .Where(entry => entry.DisplayName.Contains("Rockstar Games Launcher", StringComparison.OrdinalIgnoreCase))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.InstallLocation))
            .Select(entry => Path.Combine(entry.InstallLocation, "Launcher.exe"));
        var defaults = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Select(root => Path.Combine(root, "Rockstar Games", "Launcher", "Launcher.exe"));
        return custom.Concat(defaults).FirstOrDefault(File.Exists);
    }

    public static string? FindEaClient()
    {
        var candidates = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(root => Path.Combine(root, "Electronic Arts", "EA Desktop", "EA Desktop", "EADesktop.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

}
