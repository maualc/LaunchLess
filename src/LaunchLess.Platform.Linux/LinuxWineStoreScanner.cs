using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public static class LinuxWineStoreScanner
{
    private sealed record StoreLayout(string Store, string[] RelativeInstallRoots);

    private static readonly StoreLayout[] Layouts =
    [
        new("EA", ["Program Files/EA Games", "Program Files (x86)/Origin Games"]),
        new("Ubisoft", ["Program Files (x86)/Ubisoft/Ubisoft Game Launcher/games", "Program Files/Ubisoft/Ubisoft Game Launcher/games"]),
        new("Battle.net", ["Program Files (x86)/Battle.net", "Program Files (x86)/Blizzard", "Program Files/Blizzard"]),
        new("Rockstar", ["Program Files/Rockstar Games", "Program Files (x86)/Rockstar Games"])
    ];

    private static readonly HashSet<string> IgnoredExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "unins000.exe", "uninstall.exe", "setup.exe", "vcredist_x64.exe", "vcredist_x86.exe",
        "dxsetup.exe", "crashpad_handler.exe", "eac_launcher.exe", "ubisoftconnect.exe",
        "upc.exe", "eadesktop.exe", "ealauncher.exe", "launcher.exe", "socialclubhelper.exe",
        "battle.net.exe", "battle.net launcher.exe", "agent.exe"
    };

    public static IReadOnlyList<string> DiscoverAllKnownPrefixes(XdgPlatformPaths paths)
    {
        var prefixes = new HashSet<string>(FileSystemPaths.Comparer);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. LaunchLess managed prefixes
        var llPrefixes = Path.Combine(paths.DataDirectory, "Prefixes");
        AddSubdirectories(llPrefixes, prefixes);

        // 2. Steam compatdata (native, Flatpak, Snap)
        foreach (var steam in new LinuxSteamInstallation(paths).FindClients())
        {
            var compatData = Path.Combine(steam.Root, "steamapps", "compatdata");
            AddSubdirectories(compatData, prefixes);
        }

        // 3. Bottles (native & Flatpak)
        if (!string.IsNullOrWhiteSpace(home))
        {
            AddSubdirectories(Path.Combine(home, ".local", "share", "bottles", "bottles"), prefixes);
            AddSubdirectories(Path.Combine(home, ".var", "app", "com.usebottles.bottles", "data", "bottles", "bottles"), prefixes);
            AddSubdirectories(Path.Combine(home, "Games", "Heroic", "Prefixes"), prefixes);
        }

        return prefixes.ToArray();
    }

    private static void AddSubdirectories(string root, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
                target.Add(Path.GetFullPath(dir));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static IReadOnlyList<LinuxDiscoveredExternalGame> DiscoverInPrefixes(IEnumerable<string> prefixDirectories)
    {
        var results = new List<LinuxDiscoveredExternalGame>();
        var seen = new HashSet<string>(FileSystemPaths.Comparer);

        foreach (var prefix in prefixDirectories.Distinct(FileSystemPaths.Comparer))
        {
            if (string.IsNullOrWhiteSpace(prefix) || !Directory.Exists(prefix)) continue;
            var driveC = WinePrefixManager.GetDriveCDirectory(prefix);
            if (!Directory.Exists(driveC)) continue;

            foreach (var layout in Layouts)
            {
                foreach (var relRoot in layout.RelativeInstallRoots)
                {
                    var storeDir = Path.Combine(driveC, relRoot.Replace('/', Path.DirectorySeparatorChar));
                    if (!Directory.Exists(storeDir)) continue;
                    IEnumerable<string> gameFolders;
                    try { gameFolders = Directory.EnumerateDirectories(storeDir); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }

                    foreach (var folder in gameFolders)
                    {
                        var folderName = Path.GetFileName(folder);
                        if (string.IsNullOrWhiteSpace(folderName)
                            || folderName.Equals("Launcher", StringComparison.OrdinalIgnoreCase)
                            || folderName.Equals("Social Club", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var exe = FindPrimaryExecutable(folder);
                        if (exe is null || !seen.Add(exe)) continue;
                        results.Add(new LinuxDiscoveredExternalGame(
                            Launcher: "WinePrefix",
                            Store: layout.Store,
                            ExternalId: $"{layout.Store.ToLowerInvariant()}:{folderName.ToLowerInvariant()}",
                            Title: folderName,
                            ExecutablePath: exe,
                            WorkingDirectory: Path.GetDirectoryName(exe) ?? folder,
                            WinePrefixPath: Path.GetFullPath(prefix),
                            IsWindowsExecutable: true));
                    }
                }
            }
        }

        return results.OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static string? FindPrimaryExecutable(string gameFolder)
    {
        try
        {
            var candidates = Directory.EnumerateFiles(gameFolder, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(f => !IgnoredExecutables.Contains(Path.GetFileName(f)))
                .OrderByDescending(f => new FileInfo(f).Length)
                .ToArray();
            if (candidates.Length > 0) return candidates[0];

            // Fallback one level deeper (e.g. bin/Game.exe)
            foreach (var sub in Directory.EnumerateDirectories(gameFolder).Take(6))
            {
                var nested = Directory.EnumerateFiles(sub, "*.exe", SearchOption.TopDirectoryOnly)
                    .Where(f => !IgnoredExecutables.Contains(Path.GetFileName(f)))
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .FirstOrDefault();
                if (nested is not null) return nested;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
