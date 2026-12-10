using System.Globalization;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Platform.Linux;

/// <summary>
/// Reads locally installed itch.io games on Linux from the official itch desktop client's
/// <c>butler.db</c> SQLite database in strict read-only mode (never writing to the client's DB).
/// Checks both native XDG (<c>~/.config/itch/db/butler.db</c>) and Flatpak
/// (<c>~/.var/app/io.itch.itch/config/itch/db/butler.db</c>) locations, excludes non-game items
/// (tools, assets, soundtracks, comics, books), and verifies executable paths before importing.
/// </summary>
public static class LinuxItchInstalledScanner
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

    public static IReadOnlyList<InstalledGameImport> Scan(
        string? homeDirectory = null,
        Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var home = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home)) return [];

        var xdgConfig = getEnvironment("XDG_CONFIG_HOME");
        var configHome = !string.IsNullOrWhiteSpace(xdgConfig) && Path.IsPathFullyQualified(xdgConfig)
            ? xdgConfig
            : Path.Combine(home, ".config");

        string[] dbCandidates =
        [
            Path.Combine(configHome, "itch", "db", "butler.db"),
            Path.Combine(home, ".var", "app", "io.itch.itch", "config", "itch", "db", "butler.db")
        ];

        var byId = new Dictionary<string, InstalledGameImport>(StringComparer.OrdinalIgnoreCase);
        foreach (var dbPath in dbCandidates.Distinct(StringComparer.Ordinal))
        {
            if (!File.Exists(dbPath)) continue;
            foreach (var item in ScanDatabase(dbPath))
                byId.TryAdd(item.ExternalId, item);
        }

        return byId.Values
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<InstalledGameImport> ScanDatabase(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath)) return [];
        try
        {
            var info = new FileInfo(dbPath);
            if (!info.Exists || info.Length is 0 or > MaximumDatabaseBytes) return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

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
            var locCols = ReadTableColumns(connection, "install_locations");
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

            var hasLoc = locCols.Contains("id") && locCols.Contains("path") && locIdCol != "''";
            var locJoin = hasLoc ? $"LEFT JOIN install_locations l ON l.id = {locIdCol}" : "";
            var locPathCol = hasLoc ? "COALESCE(l.path, '')" : "''";

            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT c.id, c.game_id, {folderCol}, {locPathCol}, {verdictCol},
                       g.title, {classCol}, {coverCol}
                FROM caves c
                JOIN games g ON g.id = c.game_id {locJoin};
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var gameId = ReadId(reader, 1);
                var folder = ReadText(reader, 2);
                var locPath = ReadText(reader, 3);
                var verdictJson = ReadText(reader, 4);
                var title = ReadText(reader, 5);
                var classification = ReadText(reader, 6);
                var coverUrl = ReadText(reader, 7);

                if (string.IsNullOrWhiteSpace(gameId) || string.IsNullOrWhiteSpace(title)) continue;
                if (!string.IsNullOrWhiteSpace(classification) && NonGameClassifications.Contains(classification))
                    continue;

                var installDir = ResolveInstallDirectory(locPath, folder);
                if (installDir is null || !Directory.Exists(installDir)) continue;

                var exe = ResolveLaunchExecutable(installDir, verdictJson);
                if (exe is null || !File.Exists(exe)) continue;

                var normalizedCover = Uri.TryCreate(coverUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                    ? uri.AbsoluteUri
                    : null;

                results.TryAdd(gameId, new InstalledGameImport(
                    Store: "Itch",
                    ExternalId: gameId,
                    Name: title.Trim(),
                    LaunchTarget: exe,
                    Arguments: "",
                    WorkingDirectory: Path.GetDirectoryName(exe) ?? installDir,
                    CoverUrl: normalizedCover));
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }

        return results.Values
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static string? ResolveInstallDirectory(string locationPath, string folderName)
    {
        if (string.IsNullOrWhiteSpace(locationPath) || string.IsNullOrWhiteSpace(folderName)) return null;
        try
        {
            var root = Path.GetFullPath(locationPath);
            var candidate = Path.GetFullPath(Path.Combine(root, folderName));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return candidate;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? ResolveLaunchExecutable(string installDir, string verdictJson)
    {
        var root = Path.GetFullPath(installDir);
        if (!string.IsNullOrWhiteSpace(verdictJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(verdictJson);
                if (doc.RootElement.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in candidates.EnumerateArray())
                    {
                        if (!c.TryGetProperty("path", out var p) || p.ValueKind != JsonValueKind.String) continue;
                        var rel = p.GetString();
                        if (string.IsNullOrWhiteSpace(rel)) continue;
                        var full = Path.GetFullPath(Path.Combine(root, rel));
                        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) continue;
                        if (IsIgnoredExecutable(full)) continue;
                        return full;
                    }
                }
            }
            catch (JsonException) { }
        }

        try
        {
            var fallback = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    var ext = Path.GetExtension(f);
                    return ext.Equals(".x86_64", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".sh", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".AppImage", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase);
                })
                .FirstOrDefault(f => !IsIgnoredExecutable(f));
            return fallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsIgnoredExecutable(string path)
    {
        var file = Path.GetFileNameWithoutExtension(path);
        return IgnoredExecutableMarkers.Any(marker => file.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> ReadTableColumns(SqliteConnection connection, string table)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1)) cols.Add(reader.GetString(1));
        }
        return cols;
    }

    private static string ReadText(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal).Trim();

    private static string ReadId(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return "";
        return reader.GetFieldType(ordinal) == typeof(long)
            ? reader.GetInt64(ordinal).ToString(CultureInfo.InvariantCulture)
            : reader.GetString(ordinal).Trim();
    }
}
