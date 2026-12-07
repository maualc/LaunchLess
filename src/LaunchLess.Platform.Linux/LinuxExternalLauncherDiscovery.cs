using System.Runtime.Versioning;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxDiscoveredExternalGame(
    string Launcher,
    string Store,
    string ExternalId,
    string Title,
    string ExecutablePath,
    string WorkingDirectory,
    string? WinePrefixPath,
    bool IsWindowsExecutable)
{
    public string Subtitle => WinePrefixPath is { Length: > 0 }
        ? $"{Launcher} · {Store} · Proton prefix"
        : $"{Launcher} · {Store}";
}

public sealed record LinuxExternalImportSummary(int Imported, int Skipped);

[SupportedOSPlatform("linux")]
public static class LinuxExternalLauncherDiscovery
{
    public static IReadOnlyList<LinuxDiscoveredExternalGame> Discover(
        string? homeDirectory = null,
        Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var home = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home)) return [];

        var results = new List<LinuxDiscoveredExternalGame>();
        var seenExecutables = new HashSet<string>(StringComparer.Ordinal);

        var configHome = ResolveXdg(getEnvironment("XDG_CONFIG_HOME"), Path.Combine(home, ".config"));
        var dataHome = ResolveXdg(getEnvironment("XDG_DATA_HOME"), Path.Combine(home, ".local", "share"));

        foreach (var heroicRoot in new[]
        {
            Path.Combine(configHome, "heroic"),
            Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic")
        }.Distinct(StringComparer.Ordinal))
        {
            if (Directory.Exists(heroicRoot))
                DiscoverHeroic(heroicRoot, results, seenExecutables);
        }

        foreach (var lutrisDb in new[]
        {
            Path.Combine(dataHome, "lutris", "pga.db"),
            Path.Combine(home, ".var", "app", "net.lutris.Lutris", "data", "lutris", "pga.db")
        }.Distinct(StringComparer.Ordinal))
        {
            if (File.Exists(lutrisDb))
                DiscoverLutris(lutrisDb, configHome, home, results, seenExecutables);
        }

        var winePrefixes = new List<string>();
        var launchlessPrefixes = Path.Combine(dataHome, "launchless", "Prefixes");
        if (Directory.Exists(launchlessPrefixes))
        {
            try { winePrefixes.AddRange(Directory.EnumerateDirectories(launchlessPrefixes)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        foreach (var extraRoot in new[]
        {
            Path.Combine(home, ".local", "share", "bottles", "bottles"),
            Path.Combine(home, ".var", "app", "com.usebottles.bottles", "data", "bottles", "bottles"),
            Path.Combine(home, ".local", "share", "Steam", "steamapps", "compatdata"),
            Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps", "compatdata"),
            Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam", "steamapps", "compatdata")
        })
        {
            if (!Directory.Exists(extraRoot)) continue;
            try { winePrefixes.AddRange(Directory.EnumerateDirectories(extraRoot)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        foreach (var existing in results)
        {
            if (!string.IsNullOrWhiteSpace(existing.WinePrefixPath))
                winePrefixes.Add(existing.WinePrefixPath);
        }
        foreach (var wineGame in LinuxWineStoreScanner.DiscoverInPrefixes(winePrefixes))
        {
            if (seenExecutables.Add(wineGame.ExecutablePath))
                results.Add(wineGame);
        }

        return results
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Launcher, StringComparer.Ordinal)
            .ToArray();
    }

    public static LaunchLess.Desktop.Services.Import.ImportedLibraryPackage ToImportPackage(
        string sourceKind,
        string sourceLabel,
        IReadOnlyList<LinuxDiscoveredExternalGame> games)
    {
        var records = games.Select(game => new LaunchLess.Desktop.Services.Import.ImportedGameRecord(
            SourceRecordId: $"{game.Launcher.ToLowerInvariant()}:{game.Store.ToLowerInvariant()}:{game.ExternalId}",
            Title: game.Title,
            Store: game.Store,
            ExternalId: game.ExternalId,
            LaunchTarget: game.ExecutablePath,
            InstallDirectory: game.WorkingDirectory,
            CompletionStatus: "NotPlayed",
            RawCompletionStatusName: null,
            Tags: [game.Launcher],
            Collections: [],
            IsFavorite: false,
            IsHidden: false,
            Notes: game.WinePrefixPath is { Length: > 0 } ? $"Imported from {game.Launcher} (Proton prefix: {game.WinePrefixPath})" : $"Imported from {game.Launcher}",
            UserRating: null,
            PlaytimeSeconds: null,
            LastPlayedAtUtc: null,
            LocalCoverPath: null,
            IsUnmappedPlugin: false,
            UnmappedPluginId: null,
            SkippedPluginFieldCount: 0)).ToArray();
        return LaunchLess.Desktop.Services.Import.LibraryImportEngine.BuildExternalPackage(sourceKind, sourceLabel, records);
    }

    public static async Task<LinuxExternalImportSummary> ImportAsync(
        LibraryStore store,
        IReadOnlyList<LinuxDiscoveredExternalGame> games,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(games);
        if (games.Count == 0) return new(0, 0);

        var existingGames = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
        var existingPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var existing in existingGames)
        {
            if (!string.IsNullOrWhiteSpace(existing.ExecutablePath))
                existingPaths.Add(Path.GetFullPath(existing.ExecutablePath));
            foreach (var copy in existing.SourceCopies)
            {
                if (!string.IsNullOrWhiteSpace(copy.LaunchTarget) && Path.IsPathFullyQualified(copy.LaunchTarget))
                    existingPaths.Add(Path.GetFullPath(copy.LaunchTarget));
            }
        }

        var imported = 0;
        var skipped = 0;
        foreach (var item in games)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(item.ExecutablePath) || !Path.IsPathFullyQualified(item.ExecutablePath))
            {
                skipped++;
                continue;
            }
            var fullPath = Path.GetFullPath(item.ExecutablePath);
            if (!File.Exists(fullPath) || !existingPaths.Add(fullPath))
            {
                skipped++;
                continue;
            }

            var platform = item.IsWindowsExecutable ? "Windows (Proton)" : "Linux";
            var gameId = await store.SaveGameAsync(new GameDraft(
                item.Title,
                platform,
                fullPath,
                "",
                item.WorkingDirectory,
                null,
                item.Launcher,
                ""), cancellationToken: ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(item.WinePrefixPath) && Path.IsPathFullyQualified(item.WinePrefixPath))
            {
                var saved = (await store.GetGamesAsync(item.Title, "all", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false))
                    .FirstOrDefault(candidate => candidate.Id == gameId);
                var copy = saved?.SourceCopies.FirstOrDefault(candidate =>
                    string.Equals(Path.GetFullPath(candidate.LaunchTarget), fullPath, StringComparison.Ordinal))
                    ?? saved?.SourceCopies.FirstOrDefault();
                if (copy is { StableId.Length: > 0 })
                {
                    await store.SaveLinuxRuntimeAsync(copy.StableId,
                        new LinuxGameRuntime(LinuxRuntimeKind.Proton, WinePrefixPath: Path.GetFullPath(item.WinePrefixPath)),
                        ct).ConfigureAwait(false);
                }
            }
            imported++;
        }

        return new(imported, skipped);
    }

    private static void DiscoverHeroic(
        string heroicRoot,
        List<LinuxDiscoveredExternalGame> results,
        HashSet<string> seenExecutables)
    {
        var legendaryInstalled = Path.Combine(heroicRoot, "legendaryConfig", "legendary", "installed.json");
        if (File.Exists(legendaryInstalled))
            ReadHeroicLegendary(heroicRoot, legendaryInstalled, results, seenExecutables);

        var gogInstalled = Path.Combine(heroicRoot, "gog_store", "installed.json");
        if (File.Exists(gogInstalled))
            ReadHeroicGog(heroicRoot, gogInstalled, results, seenExecutables);

        var nileInstalled = Path.Combine(heroicRoot, "nile_config", "nile", "installed.json");
        if (File.Exists(nileInstalled))
            ReadHeroicNile(heroicRoot, nileInstalled, results, seenExecutables);
    }

    private static void ReadHeroicLegendary(
        string heroicRoot,
        string installedFile,
        List<LinuxDiscoveredExternalGame> results,
        HashSet<string> seenExecutables)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(installedFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (var entry in doc.RootElement.EnumerateObject())
            {
                var obj = entry.Value;
                if (obj.ValueKind != JsonValueKind.Object) continue;
                if (obj.TryGetProperty("is_dlc", out var dlc) && dlc.ValueKind == JsonValueKind.True) continue;
                var appName = GetString(obj, "app_name") ?? entry.Name;
                var title = GetString(obj, "title") ?? appName;
                var installPath = GetString(obj, "install_path");
                var executable = GetString(obj, "executable");
                if (string.IsNullOrWhiteSpace(installPath) || string.IsNullOrWhiteSpace(executable)) continue;
                var fullExe = ResolveContainedFile(installPath, executable);
                if (fullExe is null || !seenExecutables.Add(fullExe)) continue;
                var prefix = ReadHeroicPrefix(heroicRoot, appName);
                var isWin = fullExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                results.Add(new("Heroic", "Epic", appName, title, fullExe, Path.GetDirectoryName(fullExe) ?? installPath, prefix, isWin));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "Could not read Heroic Epic catalog.", error);
        }
    }

    private static void ReadHeroicGog(
        string heroicRoot,
        string installedFile,
        List<LinuxDiscoveredExternalGame> results,
        HashSet<string> seenExecutables)
    {
        try
        {
            var titles = ReadHeroicTitleMap(Path.Combine(heroicRoot, "gog_store", "library.json"), "games", "app_name", "title");
            using var doc = JsonDocument.Parse(File.ReadAllText(installedFile));
            if (!doc.RootElement.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Array) return;
            foreach (var obj in installed.EnumerateArray())
            {
                if (obj.ValueKind != JsonValueKind.Object) continue;
                if (obj.TryGetProperty("is_dlc", out var dlc) && dlc.ValueKind == JsonValueKind.True) continue;
                var appName = GetString(obj, "appName");
                var installPath = GetString(obj, "install_path");
                if (string.IsNullOrWhiteSpace(appName) || string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) continue;
                var platform = GetString(obj, "platform") ?? "windows";
                var fullExe = FindGameExecutable(installPath, platform.Equals("linux", StringComparison.OrdinalIgnoreCase));
                if (fullExe is null || !seenExecutables.Add(fullExe)) continue;
                var title = titles.GetValueOrDefault(appName) ?? Path.GetFileName(installPath.TrimEnd('/'));
                var prefix = ReadHeroicPrefix(heroicRoot, appName);
                var isWin = fullExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                results.Add(new("Heroic", "GOG", appName, title, fullExe, Path.GetDirectoryName(fullExe) ?? installPath, prefix, isWin));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "Could not read Heroic GOG catalog.", error);
        }
    }

    private static void ReadHeroicNile(
        string heroicRoot,
        string installedFile,
        List<LinuxDiscoveredExternalGame> results,
        HashSet<string> seenExecutables)
    {
        try
        {
            var titles = ReadHeroicTitleMap(Path.Combine(heroicRoot, "nile_config", "nile", "library.json"), "games", "id", "title");
            using var doc = JsonDocument.Parse(File.ReadAllText(installedFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
            foreach (var obj in doc.RootElement.EnumerateArray())
            {
                if (obj.ValueKind != JsonValueKind.Object) continue;
                var id = GetString(obj, "id");
                var installPath = GetString(obj, "path");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath)) continue;
                var fullExe = FindGameExecutable(installPath, preferLinux: false);
                if (fullExe is null || !seenExecutables.Add(fullExe)) continue;
                var title = titles.GetValueOrDefault(id) ?? Path.GetFileName(installPath.TrimEnd('/'));
                var prefix = ReadHeroicPrefix(heroicRoot, id);
                var isWin = fullExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                results.Add(new("Heroic", "Amazon", id, title, fullExe, Path.GetDirectoryName(fullExe) ?? installPath, prefix, isWin));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "Could not read Heroic Amazon catalog.", error);
        }
    }

    private static void DiscoverLutris(
        string databasePath,
        string configHome,
        string home,
        List<LinuxDiscoveredExternalGame> results,
        HashSet<string> seenExecutables)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            var hasConfigPath = HasColumn(connection, "games", "configpath");
            using var command = connection.CreateCommand();
            command.CommandText = hasConfigPath
                ? "SELECT name, slug, runner, directory, executable, configpath FROM games WHERE installed = 1 AND name IS NOT NULL;"
                : "SELECT name, slug, runner, directory, executable, '' FROM games WHERE installed = 1 AND name IS NOT NULL;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var title = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim();
                var slug = reader.IsDBNull(1) ? "" : reader.GetString(1).Trim();
                var runner = reader.IsDBNull(2) ? "" : reader.GetString(2).Trim();
                var directory = reader.IsDBNull(3) ? "" : reader.GetString(3).Trim();
                var executable = reader.IsDBNull(4) ? "" : reader.GetString(4).Trim();
                var configPath = reader.IsDBNull(5) ? "" : reader.GetString(5).Trim();
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(executable)) continue;

                var fullExe = Path.IsPathFullyQualified(executable)
                    ? Path.GetFullPath(executable)
                    : !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory)
                        ? ResolveContainedFile(directory, executable)
                        : null;
                if (fullExe is null || !File.Exists(fullExe) || !seenExecutables.Add(fullExe)) continue;

                var workDir = !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)
                    ? Path.GetFullPath(directory)
                    : Path.GetDirectoryName(fullExe) ?? "";
                var isWin = runner.Equals("wine", StringComparison.OrdinalIgnoreCase)
                    || fullExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                var lutrisPrefix = ReadLutrisPrefix(configHome, home, configPath);
                results.Add(new("Lutris", string.IsNullOrWhiteSpace(runner) ? "Local" : runner,
                    string.IsNullOrWhiteSpace(slug) ? title : slug, title, fullExe, workDir, lutrisPrefix, isWin));
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "Could not read Lutris database.", error);
        }
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(1) && reader.GetString(1).Equals(column, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (SqliteException) { }
        return false;
    }

    private static string? ReadLutrisPrefix(string configHome, string home, string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath) || configPath.Contains('/') || configPath.Contains("..", StringComparison.Ordinal))
            return null;
        foreach (var yamlPath in new[]
        {
            Path.Combine(configHome, "lutris", "games", configPath + ".yml"),
            Path.Combine(home, ".var", "app", "net.lutris.Lutris", "config", "lutris", "games", configPath + ".yml")
        })
        {
            if (!File.Exists(yamlPath)) continue;
            try
            {
                foreach (var raw in File.ReadLines(yamlPath))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith("prefix:", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = line["prefix:".Length..].Trim().Trim('\'', '"');
                    if (value.StartsWith("~/", StringComparison.Ordinal))
                        value = Path.Combine(home, value[2..]);
                    if (Path.IsPathFullyQualified(value) && Directory.Exists(value))
                        return Path.GetFullPath(value);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string? ReadHeroicPrefix(string heroicRoot, string appName)
    {
        if (string.IsNullOrWhiteSpace(appName) || appName.Contains('/') || appName.Contains("..", StringComparison.Ordinal))
            return null;
        var configPath = Path.Combine(heroicRoot, "GamesConfig", appName + ".json");
        if (!File.Exists(configPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            if (doc.RootElement.TryGetProperty(appName, out var section)
                && section.ValueKind == JsonValueKind.Object
                && GetString(section, "winePrefix") is { Length: > 0 } prefix
                && Path.IsPathFullyQualified(prefix))
                return Path.GetFullPath(prefix);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private static Dictionary<string, string> ReadHeroicTitleMap(string libraryPath, string arrayProperty, string idProperty, string titleProperty)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(libraryPath)) return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(libraryPath));
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement
                : doc.RootElement.TryGetProperty(arrayProperty, out var nested) && nested.ValueKind == JsonValueKind.Array
                    ? nested
                    : default;
            if (items.ValueKind != JsonValueKind.Array) return map;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = GetString(item, idProperty);
                var title = GetString(item, titleProperty);
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(title))
                    map[id] = title;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return map;
    }

    private static string? ResolveContainedFile(string root, string relativeOrAbsolute)
    {
        if (!Path.IsPathFullyQualified(root)) return null;
        var rootFull = Path.GetFullPath(root);
        var normalized = relativeOrAbsolute.Replace('\\', '/').TrimStart('/');
        var candidate = Path.GetFullPath(Path.Combine(rootFull, normalized));
        if (FileSystemPaths.IsOutsideRoot(Path.GetRelativePath(rootFull, candidate))) return null;
        return File.Exists(candidate) ? candidate : null;
    }

    private static string? FindGameExecutable(string installPath, bool preferLinux)
    {
        if (preferLinux)
        {
            var startSh = Path.Combine(installPath, "start.sh");
            if (File.Exists(startSh)) return Path.GetFullPath(startSh);
        }
        try
        {
            var files = Directory.EnumerateFiles(installPath, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 2,
                IgnoreInaccessible = true
            }).OrderBy(path => path.Length).ToArray();
            if (preferLinux)
            {
                var sh = files.FirstOrDefault(path => path.EndsWith(".sh", StringComparison.OrdinalIgnoreCase));
                if (sh is not null) return Path.GetFullPath(sh);
            }
            var exe = files.FirstOrDefault(path =>
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(path).StartsWith("unins", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(path).Contains("CrashReporter", StringComparison.OrdinalIgnoreCase));
            return exe is null ? null : Path.GetFullPath(exe);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string ResolveXdg(string? envValue, string fallback) =>
        !string.IsNullOrWhiteSpace(envValue) && Path.IsPathFullyQualified(envValue) ? envValue : fallback;

    private static string? GetString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
