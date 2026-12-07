using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public enum SteamDistribution { Native, Flatpak, Snap }

public sealed record LinuxSteamClient(SteamDistribution Distribution, string Root);

public sealed record LinuxSteamInstalledGame(
    string AppId,
    string Title,
    string InstallPath,
    SteamDistribution Distribution);

public sealed class LinuxSteamInstallation(XdgPlatformPaths paths)
{
    public const string FlatpakAppId = "com.valvesoftware.Steam";

    public IReadOnlyList<LinuxSteamClient> FindClients()
    {
        var home = paths.HomeDirectory;
        var flatpakData = Path.Combine(home, ".var", "app", FlatpakAppId);
        LinuxSteamClient[] candidates =
        [
            new(SteamDistribution.Native, Path.Combine(paths.DataHome, "Steam")),
            new(SteamDistribution.Native, Path.Combine(home, ".local", "share", "Steam")),
            new(SteamDistribution.Native, Path.Combine(home, ".steam", "steam")),
            new(SteamDistribution.Native, Path.Combine(home, ".steam", "root")),
            new(SteamDistribution.Flatpak, Path.Combine(flatpakData, ".local", "share", "Steam")),
            new(SteamDistribution.Flatpak, Path.Combine(flatpakData, "data", "Steam")),
            new(SteamDistribution.Snap, Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam")),
            new(SteamDistribution.Snap, Path.Combine(home, "snap", "steam", "current", ".local", "share", "Steam"))
        ];

        var found = new List<LinuxSteamClient>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (!Directory.Exists(Path.Combine(candidate.Root, "steamapps"))) continue;
            var folder = new DirectoryInfo(candidate.Root);
            try
            {
                var canonical = folder.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? folder.FullName;
                if (seen.Add(canonical)) found.Add(candidate with { Root = canonical });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    public IReadOnlyList<SteamInstalledGame> ReadInstalledGames(LinuxSteamClient client) =>
        SteamInstallationScanner.ReadInstalledGames(client.Root);

    /// <summary>Lists every installed Steam game across Native, Flatpak, and Snap Steam libraries with its resolved <c>InstallPath</c>.</summary>
    public IReadOnlyList<LinuxSteamInstalledGame> ReadAllInstalledGames()
    {
        var byAppId = new Dictionary<string, LinuxSteamInstalledGame>(StringComparer.Ordinal);
        foreach (var client in FindClients())
        {
            foreach (var game in ReadInstalledGames(client))
            {
                if (!byAppId.ContainsKey(game.AppId))
                    byAppId[game.AppId] = new LinuxSteamInstalledGame(game.AppId, game.Title, game.InstallDirectory, client.Distribution);
            }
        }
        return byAppId.Values.ToArray();
    }

    /// <summary>Finds the local installation directory for a Steam AppId across all discovered Linux Steam clients.</summary>
    public string? FindInstallPath(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        var clean = appId.Trim();
        foreach (var client in FindClients())
        {
            foreach (var game in ReadInstalledGames(client))
            {
                if (string.Equals(game.AppId, clean, StringComparison.Ordinal))
                    return game.InstallDirectory;
            }
        }
        return null;
    }

    /// <summary>Finds the local Steam <c>config/avatarcache/&lt;steamId&gt;.png</c> picture across native, Flatpak, and Snap Steam installs.</summary>
    public string? FindAccountAvatarCache(string? steamId)
    {
        if (string.IsNullOrWhiteSpace(steamId)) return null;
        foreach (var client in FindClients())
        {
            if (SteamInstallationScanner.AccountAvatarCache(steamId, client.Root) is { } found)
                return found;
        }
        return null;
    }
}
