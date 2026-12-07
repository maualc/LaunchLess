using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Import;

public sealed record ImportedGameRecord(
    string SourceRecordId,
    string Title,
    string Store,
    string ExternalId,
    string? LaunchTarget,
    string? InstallDirectory,
    string CompletionStatus,
    string? RawCompletionStatusName,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Collections,
    bool IsFavorite,
    bool IsHidden,
    string Notes,
    int? UserRating,
    long? PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc,
    string? LocalCoverPath,
    bool IsUnmappedPlugin,
    string? UnmappedPluginId,
    int SkippedPluginFieldCount);

public sealed record ImportedLibraryPackage(
    string SourceKind,
    string SourceLabel,
    string FormatVersion,
    IReadOnlyList<ImportedGameRecord> Games,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> CustomCompletionStatuses,
    int UnmappedPluginGamesCount,
    int SkippedPluginFieldsTotal);

/// <summary>
/// Strictly passive, read-only Playnite 9/10/11 library reader.
/// Supports both Playnite library folders (copying locked .db files safely to temp) and Playnite .zip backups
/// with strict anti-zip-bomb (2 GB max) and Zip Slip/symlink guards. Never executes Playnite scripts or plugins.
/// </summary>
public static class PlayniteLibraryReader
{
    public const string SourceKind = "Playnite";
    private const long MaxZipUncompressedBytes = 2L * 1024 * 1024 * 1024; // 2 GB
    private const int MaxZipEntries = 50_000;

    private static readonly Dictionary<Guid, string> KnownPluginStores = new()
    {
        [Guid.Parse("cb91dfc9-b977-43bf-8e70-55f46e410fab")] = "Steam",
        [Guid.Parse("00000002-dbd1-46c6-b5d0-b1ba559d10e4")] = "Epic",
        [Guid.Parse("aebe8b7c-6dc3-4a66-af31-e7375c6b5e9e")] = "GOG",
        [Guid.Parse("402674cd-4af6-4886-b6ec-0e695bfa0688")] = "Amazon",
        [Guid.Parse("85dd7072-2f20-4686-ab32-6240eb2c6904")] = "EA",
        [Guid.Parse("c2f038e5-8b92-4877-91f1-da9094155fc5")] = "Ubisoft",
        [Guid.Parse("e3c26a3d-d695-4cb7-a769-5ff7612c7edd")] = "BattleNet",
        [Guid.Parse("88409022-088a-4de8-805a-fdbac291f00a")] = "Rockstar",
        [Guid.Parse("7e4fbb5e-2ae3-48d4-8ba0-6b30e7a4e287")] = "Xbox",
        [Guid.Parse("00000001-ebe8-49c6-92a0-22df96975a27")] = "Itch"
    };

    private static readonly HashSet<string> StandardPlayniteFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "_id", "Id", "GameId", "PluginId", "Name", "SortingName", "Description", "Notes", "InstallDirectory",
        "IsInstalled", "IsInstalling", "IsUninstalling", "IsLaunching", "IsRunning", "IsCustomGame",
        "Hidden", "Favorite", "Playtime", "LastActivity", "PlayCount", "Added", "Modified",
        "ReleaseDate", "UserScore", "CriticScore", "CommunityScore", "Version", "Manual",
        "CoverImage", "BackgroundImage", "Icon", "TagIds", "CategoryIds", "PlatformIds",
        "GenreIds", "DeveloperIds", "PublisherIds", "SeriesIds", "AgeRatingIds", "RegionIds",
        "FeatureIds", "SourceId", "CompletionStatusId", "GameActions", "Roms", "Links",
        "EnableSystemHdr", "OverrideInstallState", "IncludeLibraryPluginAction",
        "PreScript", "PostScript", "GameStartedScript", "UseGlobalPreScript", "UseGlobalPostScript",
        "UseGlobalGameStartedScript", "InstallSize", "RecentActivity"
    };

    public static string? TryDetectDefaultLibraryFolder()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData)) return null;
        var candidate = Path.Combine(appData, "Playnite", "library");
        return Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "games.db"))
            ? candidate
            : null;
    }

    public static string MapCompletionStatusName(string? name, IReadOnlyDictionary<string, string>? customOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return GameCompletionStatus.None;
        var trimmed = name.Trim();
        if (customOverrides is not null && customOverrides.TryGetValue(trimmed, out var overridden))
            return GameCompletionStatus.Normalize(overridden);

        return trimmed.ToLowerInvariant() switch
        {
            "plan to play" or "por jugar" or "backlog" or "planned" => GameCompletionStatus.PlanToPlay,
            "playing" or "jugando" or "in progress" => GameCompletionStatus.Playing,
            "on hold" or "en pausa" or "paused" => GameCompletionStatus.OnHold,
            "beaten" or "terminado" or "finished" => GameCompletionStatus.Beaten,
            "completed" or "completado" or "100%" => GameCompletionStatus.Completed,
            "abandoned" or "abandonado" or "dropped" => GameCompletionStatus.Abandoned,
            "not played" or "none" or "sin estado" => GameCompletionStatus.None,
            _ => GameCompletionStatus.None
        };
    }

    public static bool IsStandardCompletionStatusName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        return name.Trim().ToLowerInvariant() is
            "plan to play" or "por jugar" or "backlog" or "planned" or
            "playing" or "jugando" or "in progress" or
            "on hold" or "en pausa" or "paused" or
            "beaten" or "terminado" or "finished" or
            "completed" or "completado" or "100%" or
            "abandoned" or "abandonado" or "dropped" or
            "not played" or "none" or "sin estado";
    }

    public static Task<ImportedLibraryPackage> ReadAsync(
        string folderOrZipPath,
        IReadOnlyDictionary<string, string>? customStatusMap = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadCore(folderOrZipPath, customStatusMap, cancellationToken), cancellationToken);

    private static ImportedLibraryPackage ReadCore(
        string folderOrZipPath,
        IReadOnlyDictionary<string, string>? customStatusMap,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(folderOrZipPath))
            throw new ArgumentException("Selecciona una carpeta o copia .zip de Playnite.", nameof(folderOrZipPath));

        var fullPath = Path.GetFullPath(folderOrZipPath);
        string? tempDir = null;
        try
        {
            string libraryDir;
            string? filesRoot = null;

            if (File.Exists(fullPath) && fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess-PlayniteImport-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                ExtractZipSafely(fullPath, tempDir, cancellationToken);
                libraryDir = LocateLibraryDirectory(tempDir);
                var candidateFiles = Path.Combine(libraryDir, "files");
                if (Directory.Exists(candidateFiles)) filesRoot = candidateFiles;
            }
            else if (Directory.Exists(fullPath))
            {
                libraryDir = LocateLibraryDirectory(fullPath);
                var candidateFiles = Path.Combine(libraryDir, "files");
                if (Directory.Exists(candidateFiles)) filesRoot = candidateFiles;
                // Copy .db files into a temporary directory if needed so a running Playnite lock never blocks reading.
                tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess-PlayniteSnap-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                CopyDbFilesReadOnly(libraryDir, tempDir, cancellationToken);
                libraryDir = tempDir;
            }
            else
            {
                throw new FileNotFoundException("No se encontró la carpeta o archivo .zip de Playnite.", fullPath);
            }

            var warnings = new List<string>();
            var gamesDbPath = Path.Combine(libraryDir, "games.db");
            List<Dictionary<string, object?>> rawGames;
            var formatVersion = "Playnite 9/10/11 (LiteDB v4)";

            if (File.Exists(gamesDbPath))
            {
                rawGames = LiteDbV4Reader.ReadDocuments(gamesDbPath, cancellationToken);
            }
            else
            {
                var jsonGamesDir = Path.Combine(libraryDir, "games");
                if (Directory.Exists(jsonGamesDir))
                {
                    rawGames = ReadJsonDirectory(jsonGamesDir, cancellationToken);
                    formatVersion = "Playnite Legacy (JSON)";
                }
                else
                {
                    throw new InvalidDataException("No se encontró games.db en la carpeta o copia de Playnite seleccionada.");
                }
            }

            var tagsMap = ReadLookupTable(libraryDir, "tags.db", warnings, cancellationToken);
            var categoriesMap = ReadLookupTable(libraryDir, "categories.db", warnings, cancellationToken);
            var statusesMap = ReadLookupTable(libraryDir, "completionstatuses.db", warnings, cancellationToken);
            _ = ReadLookupTable(libraryDir, "platforms.db", warnings, cancellationToken, warnIfMissing: false);
            _ = ReadLookupTable(libraryDir, "sources.db", warnings, cancellationToken, warnIfMissing: false);
            _ = ReadLookupTable(libraryDir, "companies.db", warnings, cancellationToken, warnIfMissing: false);
            _ = ReadLookupTable(libraryDir, "genres.db", warnings, cancellationToken, warnIfMissing: false);

            var customStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var records = new List<ImportedGameRecord>(rawGames.Count);
            var unmappedPluginGames = 0;
            var skippedFieldsTotal = 0;

            foreach (var doc in rawGames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var recordId = ReadIdString(doc, "_id") ?? ReadIdString(doc, "Id") ?? Guid.NewGuid().ToString("D");
                var title = ReadString(doc, "Name");
                if (string.IsNullOrWhiteSpace(title)) continue;

                var pluginGuid = ReadGuid(doc, "PluginId");
                var gameId = ReadString(doc, "GameId") ?? string.Empty;
                var installDir = ReadString(doc, "InstallDirectory");
                var (store, launchTarget, isUnmapped, unmappedId) = ResolveStoreAndTarget(doc, pluginGuid, gameId, installDir);
                if (isUnmapped) unmappedPluginGames++;

                var externalId = !string.IsNullOrWhiteSpace(gameId)
                    ? gameId
                    : !string.IsNullOrWhiteSpace(launchTarget) ? launchTarget : recordId;

                var rawStatusId = ReadIdString(doc, "CompletionStatusId");
                var rawStatusName = rawStatusId is not null && statusesMap.TryGetValue(rawStatusId, out var statusLabel)
                    ? statusLabel
                    : null;
                if (!string.IsNullOrWhiteSpace(rawStatusName) && !IsStandardCompletionStatusName(rawStatusName))
                    customStatuses.Add(rawStatusName);
                var mappedStatus = MapCompletionStatusName(rawStatusName, customStatusMap);

                var tags = ResolveIdList(doc, "TagIds", tagsMap);
                var collections = ResolveIdList(doc, "CategoryIds", categoriesMap);

                var isFavorite = ReadBool(doc, "Favorite");
                var isHidden = ReadBool(doc, "Hidden");
                var notes = ReadString(doc, "Notes") ?? string.Empty;
                var userScore = ReadNullableInt(doc, "UserScore");
                var playtimeSeconds = ReadNullableLong(doc, "Playtime");
                var lastActivity = ReadNullableDate(doc, "LastActivity");

                string? localCover = null;
                var coverRef = ReadString(doc, "CoverImage");
                if (!string.IsNullOrWhiteSpace(coverRef) && filesRoot is not null)
                {
                    var normalizedRel = coverRef.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                    var candidate = Path.GetFullPath(Path.Combine(filesRoot, normalizedRel));
                    if (candidate.StartsWith(Path.GetFullPath(filesRoot), StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
                        localCover = candidate;
                }

                var skippedFields = 0;
                foreach (var key in doc.Keys)
                {
                    if (!StandardPlayniteFields.Contains(key)) skippedFields++;
                }
                if (doc.ContainsKey("PreScript") || doc.ContainsKey("PostScript") || doc.ContainsKey("GameStartedScript"))
                {
                    // Playnite scripts are intentionally never imported or executed.
                    if (!string.IsNullOrWhiteSpace(ReadString(doc, "PreScript"))) skippedFields++;
                    if (!string.IsNullOrWhiteSpace(ReadString(doc, "PostScript"))) skippedFields++;
                    if (!string.IsNullOrWhiteSpace(ReadString(doc, "GameStartedScript"))) skippedFields++;
                }
                skippedFieldsTotal += skippedFields;

                records.Add(new ImportedGameRecord(
                    SourceRecordId: recordId,
                    Title: title.Trim(),
                    Store: store,
                    ExternalId: externalId,
                    LaunchTarget: launchTarget,
                    InstallDirectory: installDir,
                    CompletionStatus: mappedStatus,
                    RawCompletionStatusName: rawStatusName,
                    Tags: tags,
                    Collections: collections,
                    IsFavorite: isFavorite,
                    IsHidden: isHidden,
                    Notes: notes,
                    UserRating: userScore,
                    PlaytimeSeconds: playtimeSeconds,
                    LastPlayedAtUtc: lastActivity,
                    LocalCoverPath: localCover,
                    IsUnmappedPlugin: isUnmapped,
                    UnmappedPluginId: unmappedId,
                    SkippedPluginFieldCount: skippedFields));
            }

            if (unmappedPluginGames > 0)
            {
                warnings.Add(LocalizationService.FormatKey("ImportPlayniteUnmappedPluginsWarning", unmappedPluginGames));
            }
            if (skippedFieldsTotal > 0)
            {
                warnings.Add(LocalizationService.FormatKey("ImportPlayniteSkippedFieldsWarning", skippedFieldsTotal));
            }

            return new ImportedLibraryPackage(
                SourceKind: SourceKind,
                SourceLabel: Path.GetFileName(fullPath),
                FormatVersion: formatVersion,
                Games: records,
                Warnings: warnings,
                CustomCompletionStatuses: customStatuses.OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToArray(),
                UnmappedPluginGamesCount: unmappedPluginGames,
                SkippedPluginFieldsTotal: skippedFieldsTotal);
        }
        finally
        {
            if (tempDir is not null)
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch { }
            }
        }
    }

    private static (string Store, string? LaunchTarget, bool IsUnmapped, string? UnmappedPluginId) ResolveStoreAndTarget(
        Dictionary<string, object?> doc,
        Guid pluginId,
        string gameId,
        string? installDir)
    {
        if (pluginId != Guid.Empty && KnownPluginStores.TryGetValue(pluginId, out var knownStore))
        {
            var uri = knownStore switch
            {
                "Steam" when !string.IsNullOrWhiteSpace(gameId) => $"steam://rungameid/{gameId}",
                "Epic" when !string.IsNullOrWhiteSpace(gameId) => $"com.epicgames.launcher://apps/{gameId}?action=launch&silent=true",
                "GOG" when !string.IsNullOrWhiteSpace(gameId) => $"goggalaxy://openGameView/{gameId}",
                "Xbox" when !string.IsNullOrWhiteSpace(gameId) => $"xbox-app://{gameId}",
                "Itch" when !string.IsNullOrWhiteSpace(gameId) => $"itch://games/{gameId}",
                _ => ExtractFirstExecutableAction(doc, installDir) ?? string.Empty
            };
            return (knownStore, uri, false, null);
        }

        if (HasEmulatorAction(doc))
        {
            return ("Emulador", ExtractFirstRomOrExecutable(doc, installDir), false, null);
        }

        var localExe = ExtractFirstExecutableAction(doc, installDir);
        if (pluginId == Guid.Empty)
            return ("Equipo", localExe, false, null);

        return ("Equipo", localExe, true, pluginId.ToString("D"));
    }

    private static bool HasEmulatorAction(Dictionary<string, object?> doc)
    {
        if (!doc.TryGetValue("GameActions", out var actionsObj) || actionsObj is not List<object?> actions)
            return false;
        foreach (var action in actions)
        {
            if (action is Dictionary<string, object?> map && ReadNullableInt(map, "Type") == 2)
                return true;
        }
        return false;
    }

    private static string? ExtractFirstRomOrExecutable(Dictionary<string, object?> doc, string? installDir)
    {
        if (doc.TryGetValue("Roms", out var romsObj) && romsObj is List<object?> roms)
        {
            foreach (var rom in roms)
            {
                if (rom is Dictionary<string, object?> map)
                {
                    var path = ExpandPlaynitePath(ReadString(map, "Path"), installDir);
                    if (!string.IsNullOrWhiteSpace(path)) return path;
                }
            }
        }
        return ExtractFirstExecutableAction(doc, installDir);
    }

    private static string? ExtractFirstExecutableAction(Dictionary<string, object?> doc, string? installDir)
    {
        if (doc.TryGetValue("GameActions", out var actionsObj) && actionsObj is List<object?> actions)
        {
            foreach (var action in actions)
            {
                if (action is Dictionary<string, object?> map)
                {
                    var path = ExpandPlaynitePath(ReadString(map, "Path"), installDir);
                    if (!string.IsNullOrWhiteSpace(path)) return path;
                }
            }
        }
        return null;
    }

    private static string? ExpandPlaynitePath(string? rawPath, string? installDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var expanded = rawPath.Trim();
        if (!string.IsNullOrWhiteSpace(installDir))
            expanded = expanded.Replace("{InstallDir}", installDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        return expanded;
    }

    private static Dictionary<string, string> ReadLookupTable(
        string libraryDir,
        string fileName,
        List<string> warnings,
        CancellationToken cancellationToken,
        bool warnIfMissing = true)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(libraryDir, fileName);
        if (!File.Exists(path))
        {
            if (warnIfMissing)
                warnings.Add(LocalizationService.FormatKey("ImportPlayniteMissingAuxFile", fileName));
            return map;
        }

        try
        {
            var docs = LiteDbV4Reader.ReadDocuments(path, cancellationToken);
            foreach (var doc in docs)
            {
                var id = ReadIdString(doc, "_id") ?? ReadIdString(doc, "Id");
                var name = ReadString(doc, "Name");
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                    map[id] = name.Trim();
            }
        }
        catch (Exception error)
        {
            warnings.Add($"{fileName}: {error.Message}");
        }
        return map;
    }

    private static List<string> ResolveIdList(Dictionary<string, object?> doc, string field, Dictionary<string, string> lookup)
    {
        if (!doc.TryGetValue(field, out var raw) || raw is not List<object?> items) return [];
        var result = new List<string>(items.Count);
        foreach (var item in items)
        {
            var key = FormatIdValue(item);
            if (key is not null && lookup.TryGetValue(key, out var label) && !string.IsNullOrWhiteSpace(label))
                result.Add(label);
        }
        return result;
    }

    private static List<Dictionary<string, object?>> ReadJsonDirectory(string dir, CancellationToken ct)
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    list.Add(ConvertJsonObject(doc.RootElement));
            }
            catch { }
        }
        return list;
    }

    private static Dictionary<string, object?> ConvertJsonObject(JsonElement element)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in element.EnumerateObject())
            dict[prop.Name] = ConvertJsonValue(prop.Value);
        return dict;
    }

    private static object? ConvertJsonValue(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Object => ConvertJsonObject(el),
        JsonValueKind.Array => el.EnumerateArray().Select(ConvertJsonValue).ToList(),
        _ => null
    };

    private static void CopyDbFilesReadOnly(string sourceDir, string destinationDir, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*.db"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destinationDir, Path.GetFileName(file));
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }

    private static void ExtractZipSafely(string zipPath, string destinationRoot, CancellationToken cancellationToken)
    {
        var fullRoot = Path.GetFullPath(destinationRoot);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) fullRoot += Path.DirectorySeparatorChar;

        long totalBytes = 0;
        var entryCount = 0;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++entryCount > MaxZipEntries)
                throw new InvalidDataException("El archivo .zip supera el límite máximo de entradas permitidas.");

            // Reject Unix symlink mode bits if present in ExternalAttributes
            var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
                throw new InvalidDataException("El archivo .zip contiene enlaces simbólicos no permitidos.");

            var normalizedEntry = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalizedEntry) || normalizedEntry.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("El archivo .zip contiene rutas fuera de destino (Zip Slip).");

            var destPath = Path.GetFullPath(Path.Combine(fullRoot, normalizedEntry));
            if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("El archivo .zip contiene rutas fuera de destino (Zip Slip).");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            // Only extract Playnite database files and safe cover image files; skip scripts/executables.
            var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext is not (".db" or ".json" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif"))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            using var input = entry.Open();
            using var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                totalBytes += read;
                if (totalBytes > MaxZipUncompressedBytes)
                    throw new InvalidDataException("El archivo .zip supera el límite máximo descomprimido de 2 GB.");
                output.Write(buffer, 0, read);
            }
        }
    }

    private static string LocateLibraryDirectory(string root)
    {
        if (File.Exists(Path.Combine(root, "games.db")) || Directory.Exists(Path.Combine(root, "games")))
            return root;
        var nested = Path.Combine(root, "library");
        if (File.Exists(Path.Combine(nested, "games.db")) || Directory.Exists(Path.Combine(nested, "games")))
            return nested;
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            if (File.Exists(Path.Combine(dir, "games.db"))) return dir;
        }
        return root;
    }

    private static string? ReadIdString(Dictionary<string, object?> doc, string key) =>
        doc.TryGetValue(key, out var val) ? FormatIdValue(val) : null;

    private static string? FormatIdValue(object? val) => val switch
    {
        Guid g => g.ToString("D"),
        string s when !string.IsNullOrWhiteSpace(s) => s.Trim(),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static Guid ReadGuid(Dictionary<string, object?> doc, string key)
    {
        if (!doc.TryGetValue(key, out var val) || val is null) return Guid.Empty;
        if (val is Guid g) return g;
        if (val is string s && Guid.TryParse(s, out var parsed)) return parsed;
        return Guid.Empty;
    }

    private static string? ReadString(Dictionary<string, object?> doc, string key) =>
        doc.TryGetValue(key, out var val) && val is string s ? s : null;

    private static bool ReadBool(Dictionary<string, object?> doc, string key) =>
        doc.TryGetValue(key, out var val) && val is bool b && b;

    private static int? ReadNullableInt(Dictionary<string, object?> doc, string key)
    {
        if (!doc.TryGetValue(key, out var val) || val is null) return null;
        return val switch
        {
            int i => i,
            long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
            double d => (int)Math.Round(d),
            _ => null
        };
    }

    private static long? ReadNullableLong(Dictionary<string, object?> doc, string key)
    {
        if (!doc.TryGetValue(key, out var val) || val is null) return null;
        return val switch
        {
            long l when l >= 0 => l,
            int i when i >= 0 => i,
            double d when d >= 0 => (long)Math.Round(d),
            _ => null
        };
    }

    private static DateTimeOffset? ReadNullableDate(Dictionary<string, object?> doc, string key)
    {
        if (!doc.TryGetValue(key, out var val) || val is null) return null;
        if (val is DateTimeOffset dto) return dto;
        if (val is string s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return parsed;
        return null;
    }
}
