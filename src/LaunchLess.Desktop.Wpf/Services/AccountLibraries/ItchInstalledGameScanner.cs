using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.AccountLibraries;

/// <summary>
/// Reads locally installed Windows games from the official itch desktop client's butler.db SQLite
/// database in strict read-only mode (never modifying the client's database). Prefers headless launch
/// via itch-setup --appname itch --run-game when available, falling back to the verified cave executable.
/// </summary>
public sealed class ItchInstalledGameScanner
{
    private const long MaximumDatabaseBytes = 256L * 1024 * 1024;

    private static readonly HashSet<string> NonGameClassifications = new(StringComparer.OrdinalIgnoreCase)
    {
        "tool", "assets", "game_mod", "physical_game", "soundtrack", "other", "comic", "book"
    };

    private static readonly string[] IgnoredExecutableMarkers =
    [
        "unins", "uninstall", "crashhandler", "unitycrashhandler", "redist", "vcredist", "dxsetup", "ue4prereq", "ueprereq"
    ];

    public IReadOnlyList<InstalledGameImport> Scan(IEnumerable<string>? otherStoreInstallations = null)
    {
        var others = InstalledStoreScanner.NormalizeInstallDirectories(otherStoreInstallations);
        var dbPath = FindButlerDatabasePath();
        if (string.IsNullOrWhiteSpace(dbPath)) return [];
        var itchSetup = FindItchSetup();
        return ScanDatabase(dbPath, itchSetup, others);
    }

    internal static IReadOnlyList<InstalledGameImport> ScanDatabase(
        string dbPath,
        string? itchSetupPath,
        IReadOnlySet<string>? otherStoreInstallations = null)
    {
        try
        {
            var info = new FileInfo(dbPath);
            if (!info.Exists || info.Length is 0 or > MaximumDatabaseBytes) return [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }

        var results = new Dictionary<string, InstalledGameImport>(StringComparer.OrdinalIgnoreCase);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 3
        };

        try
        {
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();

            var caveCols = ReadTableColumns(connection, "caves");
            var gameCols = ReadTableColumns(connection, "games");
            var locationCols = ReadTableColumns(connection, "install_locations");
            if (caveCols.Count == 0 || gameCols.Count == 0) return [];

            var folderCol = caveCols.Contains("install_folder_name") ? "c.install_folder_name"
                : caveCols.Contains("install_folder") ? "c.install_folder" : "''";
            var locIdCol = caveCols.Contains("install_location_id") ? "c.install_location_id"
                : caveCols.Contains("install_location") ? "c.install_location" : "''";
            var verdictCol = caveCols.Contains("verdict") ? "c.verdict" : "''";
            var classCol = gameCols.Contains("classification") ? "g.classification" : "''";
            var coverCol = gameCols.Contains("still_cover_url") && gameCols.Contains("cover_url")
                ? "COALESCE(NULLIF(g.still_cover_url,''), g.cover_url)"
                : gameCols.Contains("cover_url") ? "g.cover_url" : "''";

            var hasLocations = locationCols.Contains("id") && locationCols.Contains("path") && locIdCol != "''";
            var locationJoin = hasLocations ? $"LEFT JOIN install_locations l ON l.id = {locIdCol}" : "";
            var locationPathCol = hasLocations ? "COALESCE(l.path, '')" : "''";

            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT c.id, c.game_id, {folderCol}, {locationPathCol}, {verdictCol},
                       g.title, {classCol}, {coverCol}
                FROM caves c
                JOIN games g ON g.id = c.game_id;
                """.Replace("JOIN games g ON g.id = c.game_id;", $"JOIN games g ON g.id = c.game_id {locationJoin};");

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var caveId = ReadText(reader, 0);
                var gameId = ReadId(reader, 1);
                var folder = ReadText(reader, 2);
                var locationPath = ReadText(reader, 3);
                var verdictJson = ReadText(reader, 4);
                var title = ReadText(reader, 5);
                var classification = ReadText(reader, 6);
                var coverUrl = ReadText(reader, 7);

                if (gameId.Length == 0 || title.Length == 0 || !IsGameClassification(classification))
                    continue;

                var installDir = ResolveInstallDirectory(locationPath, folder);
                if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
                    continue;
                if (otherStoreInstallations is not null && InstalledStoreScanner.HasOtherStoreInstallation(installDir, otherStoreInstallations))
                    continue;

                var verifiedExe = ExtractExecutableFromVerdict(verdictJson, installDir)
                    ?? FindFallbackExecutable(installDir);

                string launchTarget;
                string arguments;
                if (!string.IsNullOrWhiteSpace(itchSetupPath) && File.Exists(itchSetupPath) && gameId.All(char.IsAsciiDigit))
                {
                    launchTarget = itchSetupPath;
                    arguments = BuildRunGameArguments(gameId);
                }
                else if (!string.IsNullOrWhiteSpace(verifiedExe))
                {
                    launchTarget = verifiedExe;
                    arguments = "";
                }
                else
                {
                    // Skip non-Windows or web-only caves with neither itch-setup nor a Windows executable.
                    continue;
                }

                var externalId = "itch:" + gameId;
                var safeCover = Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri) && coverUri.Scheme == Uri.UriSchemeHttps
                    ? coverUri.AbsoluteUri : null;

                results.TryAdd(externalId, new InstalledGameImport(
                    "Itch",
                    externalId,
                    title,
                    launchTarget,
                    arguments,
                    installDir,
                    ProviderNamespace: gameId,
                    CatalogItemId: caveId.Length > 0 ? caveId : null,
                    CoverUrl: safeCover));
            }
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }

        return results.Values.ToArray();
    }

    public static string BuildRunGameArguments(string gameId) => $"--appname itch --run-game {gameId}";

    internal static bool IsGameClassification(string? classification)
    {
        if (string.IsNullOrWhiteSpace(classification)) return true;
        var normalized = classification.Trim();
        if (normalized.Equals("game", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("default", StringComparison.OrdinalIgnoreCase))
            return true;
        return !NonGameClassifications.Contains(normalized);
    }

    internal static string? ExtractExecutableFromVerdict(string? verdictJson, string installDir)
    {
        if (string.IsNullOrWhiteSpace(verdictJson) || string.IsNullOrWhiteSpace(installDir)) return null;
        try
        {
            using var doc = JsonDocument.Parse(verdictJson, new JsonDocumentOptions { MaxDepth = 32 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("candidates", out var candidates)
                || candidates.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var candidate in candidates.EnumerateArray())
            {
                if (candidate.ValueKind != JsonValueKind.Object) continue;
                var flavor = AccountLibraryClient.Text(candidate, "flavor").Trim();
                if (flavor.Length > 0 && !flavor.Equals("windows", StringComparison.OrdinalIgnoreCase))
                    continue;

                var relative = AccountLibraryClient.Text(candidate, "path").Trim();
                if (relative.Length == 0 || Path.IsPathRooted(relative)
                    || !relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    continue;

                var full = Path.GetFullPath(Path.Combine(installDir, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (IsWithinDirectory(installDir, full) && File.Exists(full))
                    return full;
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or IOException or NotSupportedException) { }
        return null;
    }

    private static string? FindFallbackExecutable(string installDir)
    {
        try
        {
            var topExes = Directory.EnumerateFiles(installDir, "*.exe", SearchOption.TopDirectoryOnly)
                .Where(path =>
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    return !IgnoredExecutableMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));
                })
                .OrderByDescending(path => new FileInfo(path).Length)
                .ToArray();
            return topExes.FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ResolveInstallDirectory(string locationPath, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            if (Path.IsPathRooted(folder))
                return Path.GetFullPath(folder);
            if (string.IsNullOrWhiteSpace(locationPath)) return null;
            var root = Path.GetFullPath(locationPath);
            var combined = Path.GetFullPath(Path.Combine(root, folder));
            return IsWithinDirectory(root, combined) ? combined : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static string? FindButlerDatabasePath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "itch", "db", "butler.db"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "itch", "db", "butler.db")
        };
        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) return Path.GetFullPath(candidate); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public static string? FindItchSetup()
    {
        var candidates = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            candidates.Add(Path.Combine(localAppData, "itch", "itch-setup.exe"));

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var chosenFile = Path.Combine(appData, "itch", "broth", "itch-setup", "chosen-version");
            try
            {
                if (File.Exists(chosenFile))
                {
                    var version = File.ReadAllText(chosenFile).Trim();
                    if (version.Length > 0 && version.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                        candidates.Add(Path.Combine(appData, "itch", "broth", "itch-setup", "versions", version, "itch-setup.exe"));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        foreach (var scheme in new[] { "itch", "itchio" })
        {
            if (ExternalClientAvailability.FindProtocolExecutable(scheme) is { } protoExe
                && Path.GetFileName(protoExe).Equals("itch-setup.exe", StringComparison.OrdinalIgnoreCase))
                candidates.Add(protoExe);
        }

        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) return Path.GetFullPath(candidate); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    public static string? FindClient()
    {
        var candidates = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var itchRoot = Path.Combine(localAppData, "itch");
            candidates.Add(Path.Combine(itchRoot, "itch.exe"));
            if (Directory.Exists(itchRoot))
            {
                try
                {
                    foreach (var appDir in Directory.EnumerateDirectories(itchRoot, "app-*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        candidates.Add(Path.Combine(appDir, "itch.exe"));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        if (FindItchSetup() is { } setup) candidates.Add(setup);
        foreach (var scheme in new[] { "itch", "itchio" })
        {
            if (ExternalClientAvailability.FindProtocolExecutable(scheme) is { } protoExe)
                candidates.Add(protoExe);
        }
        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) return Path.GetFullPath(candidate); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static HashSet<string> ReadTableColumns(SqliteConnection connection, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1)) columns.Add(reader.GetString(1));
        }
        return columns;
    }

    private static string ReadText(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetValue(ordinal)?.ToString()?.Trim() ?? "";

    private static string ReadId(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return "";
        var value = reader.GetValue(ordinal);
        return value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture).Trim()
            : value?.ToString()?.Trim() ?? "";
    }

    private static bool IsWithinDirectory(string directory, string path)
    {
        var relative = Path.GetRelativePath(Path.TrimEndingDirectorySeparator(directory), path);
        return !Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
}
