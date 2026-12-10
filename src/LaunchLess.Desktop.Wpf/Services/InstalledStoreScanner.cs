using LaunchLess.Desktop.Models;
using Microsoft.Win32;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services;

public sealed class InstalledStoreScanner
{
    private static readonly Regex GogUninstallId = new(@"^(\d+)_is1$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IReadOnlyList<InstalledGameImport> Scan()
    {
        var epicGames = ScanEpicGames();
        var gogGames = ScanGogGames();
        var otherStoreInstallations = epicGames.Select(game => game.WorkingDirectory)
            .Concat(gogGames.Select(game => game.WorkingDirectory))
            .Concat(SteamInstallationScanner.Scan().Values)
            .ToArray();
        return epicGames
            .Concat(gogGames)
            .Concat(new AccountLibraries.EaInstalledGameScanner().Scan(otherStoreInstallations))
            .Concat(new AccountLibraries.UbisoftInstalledGameScanner().Scan(otherStoreInstallations))
            .Concat(new AccountLibraries.BattleNetInstalledGameScanner().Scan(otherStoreInstallations))
            .Concat(new AccountLibraries.XboxInstalledGameScanner().Scan(otherStoreInstallations))
            .Concat(new AccountLibraries.ItchInstalledGameScanner().Scan(otherStoreInstallations))
            .Concat(new AccountLibraries.InstalledLauncherScanner().Scan(otherStoreInstallations))
            .GroupBy(game => $"{game.Store}:{game.ExternalId}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static IReadOnlyList<InstalledGameImport> ScanEpicGames() => new Epic.EpicInstalledGameScanner().Scan().Games;

    internal static IReadOnlyList<InstalledGameImport> ScanGogGames()
    {
        var imports = new List<InstalledGameImport>();
        foreach (var entry in GetInstalledUninstallEntries())
        {
            var match = GogUninstallId.Match(entry.Key);
            if (!match.Success
                || entry.Key.StartsWith("GOGPACK", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(entry.Publisher, "GOG.com", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(entry.InstallLocation)
                || !Directory.Exists(entry.InstallLocation))
            {
                continue;
            }

            var gameId = match.Groups[1].Value;
            var manifestPath = Path.Combine(entry.InstallLocation, $"goggame-{gameId}.info");
            var launchTask = ReadGogPrimaryTask(manifestPath, entry.InstallLocation);
            if (launchTask is null)
            {
                continue;
            }

            imports.Add(new InstalledGameImport(
                "GOG",
                gameId,
                string.IsNullOrWhiteSpace(entry.DisplayName) ? $"Juego de GOG {gameId}" : entry.DisplayName,
                launchTask.Value.LaunchTarget,
                launchTask.Value.Arguments,
                launchTask.Value.WorkingDirectory));
        }

        return imports;
    }

    internal static IEnumerable<string> GetEpicManifestDirectories()
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "EpicGamesLauncher", "Data", "Manifests")
        };

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var key = machine.OpenSubKey(@"SOFTWARE\Epic Games\EpicGamesLauncher");
                var appData = key?.GetValue("AppDataPath") as string;
                if (string.IsNullOrWhiteSpace(appData))
                {
                    continue;
                }

                appData = Environment.ExpandEnvironmentVariables(appData.Trim());
                candidates.Add(Path.GetFileName(appData).Equals("Manifests", StringComparison.OrdinalIgnoreCase)
                    ? appData
                    : Path.Combine(appData, "Manifests"));
            }
            catch (Exception)
            {
                // The manifest's default ProgramData path remains available as a fallback.
            }
        }

        return candidates;
    }

    internal static IReadOnlyList<InstalledApplicationEntry> GetInstalledUninstallEntries()
    {
        var entries = new List<InstalledApplicationEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstallKey = baseKey.OpenSubKey(uninstallPath);
                    if (uninstallKey is null)
                    {
                        continue;
                    }

                    foreach (var keyName in uninstallKey.GetSubKeyNames())
                    {
                        if (!seen.Add($"{hive}:{view}:{keyName}"))
                        {
                            continue;
                        }

                        try
                        {
                            using var gameKey = uninstallKey.OpenSubKey(keyName);
                            if (gameKey is null)
                            {
                                continue;
                            }

                            entries.Add(new InstalledApplicationEntry(
                                keyName,
                                gameKey.GetValue("Publisher") as string ?? string.Empty,
                                gameKey.GetValue("DisplayName") as string ?? string.Empty,
                                gameKey.GetValue("InstallLocation") as string ?? string.Empty,
                                gameKey.GetValue("UninstallString") as string ?? string.Empty,
                                gameKey.GetValue("DisplayIcon") as string ?? string.Empty));
                        }
                        catch (Exception)
                        {
                            // One malformed registry entry should not prevent scanning the others.
                        }
                    }
                }
                catch (Exception)
                {
                    // Registry views may be absent or inaccessible on some Windows installations.
                }
            }
        }

        return entries;
    }

    internal static HashSet<string> NormalizeInstallDirectories(IEnumerable<string>? directories)
    {
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories ?? [])
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            try { normalized.Add(Path.GetFullPath(directory.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
            catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        }
        return normalized;
    }

    internal static bool HasOtherStoreInstallation(string directory, IReadOnlySet<string> knownInstallDirectories)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var normalized = Path.GetFullPath(directory.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return knownInstallDirectories.Contains(normalized);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static (string LaunchTarget, string Arguments, string WorkingDirectory)? ReadGogPrimaryTask(
        string manifestPath,
        string installDirectory)
    {
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (!TryGetProperty(document.RootElement, "playTasks", out var tasks)
                || tasks.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var candidates = tasks.EnumerateArray().ToArray();
            var primary = candidates.FirstOrDefault(task => ReadBoolean(task, "isPrimary"));
            if (primary.ValueKind == JsonValueKind.Undefined)
            {
                primary = candidates.FirstOrDefault();
            }

            var relativePath = ReadString(primary, "path");
            if (relativePath.Length == 0 || Path.IsPathRooted(relativePath))
            {
                return null;
            }

            var root = Path.GetFullPath(installDirectory);
            var launchTarget = Path.GetFullPath(Path.Combine(root, relativePath));
            if (!IsWithinDirectory(root, launchTarget) || !File.Exists(launchTarget))
            {
                return null;
            }

            var workingDirectory = ReadString(primary, "workingDir");
            workingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(launchTarget) ?? root
                : Path.GetFullPath(Path.Combine(root, workingDirectory));
            if (!IsWithinDirectory(root, workingDirectory) || !Directory.Exists(workingDirectory))
            {
                workingDirectory = Path.GetDirectoryName(launchTarget) ?? root;
            }

            var arguments = ReadString(primary, "arguments");
            if (arguments.Length == 0)
            {
                arguments = ReadString(primary, "params");
            }

            return (launchTarget, arguments, workingDirectory);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string BuildEpicLaunchUri(JsonElement manifest, string appName)
    {
        var catalogNamespace = ReadString(manifest, "CatalogNamespace");
        var catalogItemId = ReadString(manifest, "CatalogItemId");
        if (catalogNamespace.Length > 0 && catalogItemId.Length > 0)
        {
            return $"com.epicgames.launcher://apps/{Uri.EscapeDataString(catalogNamespace)}%3A{Uri.EscapeDataString(catalogItemId)}%3A{Uri.EscapeDataString(appName)}?action=launch&silent=true";
        }

        return $"com.epicgames.launcher://apps/{Uri.EscapeDataString(appName)}?action=launch&silent=true";
    }

    internal static string ReadString(JsonElement element, string property) =>
        TryGetProperty(element, property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    internal static bool ReadBoolean(JsonElement element, string property) =>
        TryGetProperty(element, property, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool TryGetProperty(JsonElement element, string property, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var candidate in element.EnumerateObject())
            {
                if (string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase))
                {
                    value = candidate.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool IsWithinDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.TrimEndingDirectorySeparator(directory), path);
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal sealed record InstalledApplicationEntry(string Key, string Publisher, string DisplayName, string InstallLocation, string UninstallString, string DisplayIcon);
}
