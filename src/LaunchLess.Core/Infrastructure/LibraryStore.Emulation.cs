using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Core.Platform;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    private static string ToPortableStoredPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim();
        if (AppDataPaths.IsPortable && !string.IsNullOrWhiteSpace(AppDataPaths.PortablePackageRoot))
            return LaunchLess.Desktop.Services.Emulation.EmulatorSaveManagerService.ToPortablePath(trimmed, AppDataPaths.PortablePackageRoot);
        return trimmed;
    }

    private static string ResolvePortableStoredPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (!string.IsNullOrWhiteSpace(AppDataPaths.PortablePackageRoot))
            return LaunchLess.Desktop.Services.Emulation.EmulatorSaveManagerService.ResolvePortablePath(path, AppDataPaths.PortablePackageRoot);
        return path;
    }

    public static string NormalizeRomPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var normalized = ResolvePortableStoredPath(path).Trim();
        try
        {
            if (Path.IsPathFullyQualified(normalized) || OperatingSystem.IsWindows()) normalized = Path.GetFullPath(normalized);
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { }
        return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
    }

    public async Task<IReadOnlyList<EmulatorProfile>> GetEmulatorProfilesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Name, PresetKey, ExecutablePath, ArgumentsTemplate, WorkingDirectory,
                   RetroArchCorePath, SystemKey, IsAutoDetected, IsEnabled, UpdatedAtUtc
            FROM EmulatorProfiles
            ORDER BY IsEnabled DESC, Name COLLATE NOCASE;
            """;
        var list = new List<EmulatorProfile>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new EmulatorProfile(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                ResolvePortableStoredPath(reader.GetString(3)),
                reader.GetString(4),
                ResolvePortableStoredPath(reader.GetString(5)),
                ResolvePortableStoredPath(reader.GetString(6)),
                reader.GetString(7),
                reader.GetInt64(8) != 0,
                reader.GetInt64(9) != 0,
                ParseDate(reader.GetString(10)) ?? DateTimeOffset.UtcNow));
        }
        return list;
    }

    public async Task<EmulatorProfile> SaveEmulatorProfileAsync(EmulatorProfile profile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profile.Name))
            throw new ArgumentException("Introduce un nombre para el emulador.", nameof(profile));
        if (string.IsNullOrWhiteSpace(profile.ExecutablePath))
            throw new ArgumentException("Selecciona el ejecutable del emulador.", nameof(profile));

        var now = UtcNow();
        var executable = profile.ExecutablePath.Trim();
        var workingDir = string.IsNullOrWhiteSpace(profile.WorkingDirectory)
            ? (Path.GetDirectoryName(executable) ?? "")
            : profile.WorkingDirectory.Trim();
        var corePath = profile.RetroArchCorePath?.Trim() ?? "";
        var args = string.IsNullOrWhiteSpace(profile.ArgumentsTemplate) ? "\"{rom}\"" : profile.ArgumentsTemplate.Trim();

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        long id;
        if (profile.Id <= 0)
        {
            command.CommandText = """
                INSERT INTO EmulatorProfiles (
                    Name, PresetKey, ExecutablePath, ArgumentsTemplate, WorkingDirectory,
                    RetroArchCorePath, SystemKey, IsAutoDetected, IsEnabled, UpdatedAtUtc)
                VALUES ($name, $preset, $exe, $args, $dir, $core, $sys, $auto, $enabled, $now);
                SELECT last_insert_rowid();
                """;
        }
        else
        {
            command.CommandText = """
                UPDATE EmulatorProfiles
                SET Name=$name, PresetKey=$preset, ExecutablePath=$exe, ArgumentsTemplate=$args,
                    WorkingDirectory=$dir, RetroArchCorePath=$core, SystemKey=$sys,
                    IsAutoDetected=$auto, IsEnabled=$enabled, UpdatedAtUtc=$now
                WHERE Id=$id;
                SELECT $id;
                """;
            command.Parameters.AddWithValue("$id", profile.Id);
        }
        command.Parameters.AddWithValue("$name", profile.Name.Trim());
        command.Parameters.AddWithValue("$preset", string.IsNullOrWhiteSpace(profile.PresetKey) ? "custom" : profile.PresetKey.Trim());
        command.Parameters.AddWithValue("$exe", ToPortableStoredPath(executable));
        command.Parameters.AddWithValue("$args", args);
        command.Parameters.AddWithValue("$dir", ToPortableStoredPath(workingDir));
        command.Parameters.AddWithValue("$core", ToPortableStoredPath(corePath));
        command.Parameters.AddWithValue("$sys", profile.SystemKey?.Trim() ?? "");
        command.Parameters.AddWithValue("$auto", profile.IsAutoDetected ? 1 : 0);
        command.Parameters.AddWithValue("$enabled", profile.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$now", now);

        id = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return profile with
        {
            Id = id,
            Name = profile.Name.Trim(),
            ExecutablePath = ResolvePortableStoredPath(executable),
            ArgumentsTemplate = args,
            WorkingDirectory = ResolvePortableStoredPath(workingDir),
            RetroArchCorePath = ResolvePortableStoredPath(corePath),
            SystemKey = profile.SystemKey?.Trim() ?? "",
            UpdatedAtUtc = ParseDate(now) ?? DateTimeOffset.UtcNow
        };
    }

    public async Task DeleteEmulatorProfileAsync(long profileId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM EmulatorProfiles WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", profileId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<RomScanFolder>> GetRomScanFoldersAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, FolderPath, SystemKey, RaConsoleId, EmulatorProfileId,
                   IncludeSubfolders, ExtensionsOverride, IsEnabled, LastScannedAtUtc
            FROM RomScanFolders
            ORDER BY IsEnabled DESC, SystemKey COLLATE NOCASE, FolderPath COLLATE NOCASE;
            """;
        var list = new List<RomScanFolder>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RomScanFolder(
                reader.GetInt64(0),
                ResolvePortableStoredPath(reader.GetString(1)),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.GetInt64(5) != 0,
                reader.GetString(6),
                reader.GetInt64(7) != 0,
                reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8))));
        }
        return list;
    }

    public async Task<RomScanFolder> SaveRomScanFolderAsync(RomScanFolder folder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folder.FolderPath))
            throw new ArgumentException("Selecciona una carpeta de ROMs.", nameof(folder));
        if (string.IsNullOrWhiteSpace(folder.SystemKey))
            throw new ArgumentException("Selecciona una consola o sistema.", nameof(folder));

        var resolvedPath = Path.GetFullPath(ResolvePortableStoredPath(folder.FolderPath.Trim()));
        var storedPath = ToPortableStoredPath(resolvedPath);
        var systemKey = folder.SystemKey.Trim();
        var extOverride = folder.ExtensionsOverride?.Trim() ?? "";

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        if (folder.Id <= 0)
        {
            command.CommandText = """
                INSERT INTO RomScanFolders (
                    FolderPath, SystemKey, RaConsoleId, EmulatorProfileId,
                    IncludeSubfolders, ExtensionsOverride, IsEnabled, LastScannedAtUtc)
                VALUES ($path, $sys, $console, $emu, $sub, $ext, $enabled, $scanned)
                ON CONFLICT(FolderPath, SystemKey) DO UPDATE SET
                    RaConsoleId=excluded.RaConsoleId,
                    EmulatorProfileId=excluded.EmulatorProfileId,
                    IncludeSubfolders=excluded.IncludeSubfolders,
                    ExtensionsOverride=excluded.ExtensionsOverride,
                    IsEnabled=excluded.IsEnabled;
                SELECT Id FROM RomScanFolders WHERE FolderPath=$path COLLATE NOCASE AND SystemKey=$sys;
                """;
        }
        else
        {
            command.CommandText = """
                UPDATE RomScanFolders
                SET FolderPath=$path, SystemKey=$sys, RaConsoleId=$console, EmulatorProfileId=$emu,
                    IncludeSubfolders=$sub, ExtensionsOverride=$ext, IsEnabled=$enabled
                WHERE Id=$id;
                SELECT $id;
                """;
            command.Parameters.AddWithValue("$id", folder.Id);
        }
        command.Parameters.AddWithValue("$path", storedPath);
        command.Parameters.AddWithValue("$sys", systemKey);
        command.Parameters.AddWithValue("$console", folder.RaConsoleId);
        command.Parameters.AddWithValue("$emu", (object?)folder.EmulatorProfileId ?? DBNull.Value);
        command.Parameters.AddWithValue("$sub", folder.IncludeSubfolders ? 1 : 0);
        command.Parameters.AddWithValue("$ext", extOverride);
        command.Parameters.AddWithValue("$enabled", folder.IsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$scanned", (object?)Format(folder.LastScannedAtUtc) ?? DBNull.Value);

        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return folder with { Id = id, FolderPath = resolvedPath, SystemKey = systemKey, ExtensionsOverride = extOverride };
    }

    public async Task DeleteRomScanFolderAsync(long folderId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM RomScanFolders WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", folderId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<RomCopyMetadata?> GetRomCopyMetadataAsync(long gameCopyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameCopyId, ScanFolderId, EmulatorProfileId, SystemKey, RaConsoleId,
                   RomPathNormalized, ArchiveEntryName, FileSizeBytes, FileModifiedUtc,
                   DiscGroupKey, DiscNumber, RomHash, RomHashAlgorithm, RomHashState,
                   RaMatchState, RaGameId, RaMatchedTitle, LastVerifiedAtUtc
            FROM RomCopyMetadata WHERE GameCopyId=$copy;
            """;
        command.Parameters.AddWithValue("$copy", gameCopyId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadRomCopyMetadata(reader) : null;
    }

    public async Task<IReadOnlyList<RomCopyMetadata>> GetAllRomCopyMetadataAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.GameCopyId, m.ScanFolderId, m.EmulatorProfileId, m.SystemKey, m.RaConsoleId,
                   m.RomPathNormalized, m.ArchiveEntryName, m.FileSizeBytes, m.FileModifiedUtc,
                   m.DiscGroupKey, m.DiscNumber, m.RomHash, m.RomHashAlgorithm, m.RomHashState,
                   m.RaMatchState, m.RaGameId, m.RaMatchedTitle, m.LastVerifiedAtUtc
            FROM RomCopyMetadata m
            JOIN GameCopies c ON c.Id=m.GameCopyId
            WHERE c.IsRetired=0;
            """;
        var list = new List<RomCopyMetadata>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(ReadRomCopyMetadata(reader));
        return list;
    }

    public async Task<HashSet<string>> GetRetiredEmulatorRomPathsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ExternalId FROM RetiredCopies WHERE Store='Emulador'
            UNION
            SELECT ExternalId FROM GameCopies WHERE Store='Emulador' AND IsRetired=1;
            """;
        var set = new HashSet<string>(FileSystemPaths.Comparer);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var raw = reader.GetString(0);
            if (!string.IsNullOrWhiteSpace(raw)) set.Add(NormalizeRomPath(raw));
        }
        return set;
    }

    public async Task<DateTimeOffset?> GetRetroAchievementsConsoleCacheTimestampAsync(int consoleId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CachedAtUtc FROM RetroAchievementsConsoleCache WHERE RaConsoleId=$console;";
        command.Parameters.AddWithValue("$console", consoleId);
        var value = await command.ExecuteScalarAsync(ct) as string;
        return ParseDate(value);
    }

    public async Task SaveRetroAchievementsHashIndexAsync(
        int consoleId,
        IReadOnlyList<RetroAchievementsHashEntry> entries,
        CancellationToken ct = default)
    {
        var now = UtcNow();
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM RetroAchievementsHashIndex WHERE RaConsoleId=$console;";
            clear.Parameters.AddWithValue("$console", consoleId);
            await clear.ExecuteNonQueryAsync(ct);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO RetroAchievementsHashIndex (
                    RaConsoleId, Hash, RaGameId, Title, ImageIconUrl, BoxArtUrl, NumAchievements, Points, CachedAtUtc)
                VALUES ($console, $hash, $gameId, $title, $icon, $box, $num, $points, $now)
                ON CONFLICT(RaConsoleId, Hash) DO UPDATE SET
                    RaGameId=excluded.RaGameId, Title=excluded.Title, ImageIconUrl=excluded.ImageIconUrl,
                    BoxArtUrl=excluded.BoxArtUrl, NumAchievements=excluded.NumAchievements,
                    Points=excluded.Points, CachedAtUtc=excluded.CachedAtUtc;
                """;
            var pConsole = insert.Parameters.Add("$console", SqliteType.Integer);
            var pHash = insert.Parameters.Add("$hash", SqliteType.Text);
            var pGameId = insert.Parameters.Add("$gameId", SqliteType.Text);
            var pTitle = insert.Parameters.Add("$title", SqliteType.Text);
            var pIcon = insert.Parameters.Add("$icon", SqliteType.Text);
            var pBox = insert.Parameters.Add("$box", SqliteType.Text);
            var pNum = insert.Parameters.Add("$num", SqliteType.Integer);
            var pPoints = insert.Parameters.Add("$points", SqliteType.Integer);
            var pNow = insert.Parameters.Add("$now", SqliteType.Text);
            pConsole.Value = consoleId;
            pNow.Value = now;

            var distinctGames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Hash) || string.IsNullOrWhiteSpace(entry.RaGameId)) continue;
                pHash.Value = entry.Hash.Trim().ToLowerInvariant();
                pGameId.Value = entry.RaGameId.Trim();
                pTitle.Value = entry.Title ?? "";
                pIcon.Value = (object?)SafeHttpsUrl(entry.ImageIconUrl) ?? DBNull.Value;
                pBox.Value = (object?)SafeHttpsUrl(entry.BoxArtUrl) ?? DBNull.Value;
                pNum.Value = entry.NumAchievements;
                pPoints.Value = entry.Points;
                await insert.ExecuteNonQueryAsync(ct);
                distinctGames.Add(entry.RaGameId.Trim());
            }

            await using var cacheMeta = connection.CreateCommand();
            cacheMeta.Transaction = transaction;
            cacheMeta.CommandText = """
                INSERT INTO RetroAchievementsConsoleCache (RaConsoleId, CachedAtUtc, GameCount, HashCount)
                VALUES ($console, $now, $games, $hashes)
                ON CONFLICT(RaConsoleId) DO UPDATE SET
                    CachedAtUtc=excluded.CachedAtUtc, GameCount=excluded.GameCount, HashCount=excluded.HashCount;
                """;
            cacheMeta.Parameters.AddWithValue("$console", consoleId);
            cacheMeta.Parameters.AddWithValue("$now", now);
            cacheMeta.Parameters.AddWithValue("$games", distinctGames.Count);
            cacheMeta.Parameters.AddWithValue("$hashes", entries.Count);
            await cacheMeta.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<RetroAchievementsHashEntry>> LookupRetroAchievementsByHashAsync(
        int consoleId,
        string hash,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hash)) return [];
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT RaConsoleId, Hash, RaGameId, Title, ImageIconUrl, BoxArtUrl, NumAchievements, Points, CachedAtUtc
            FROM RetroAchievementsHashIndex
            WHERE RaConsoleId=$console AND Hash=$hash;
            """;
        command.Parameters.AddWithValue("$console", consoleId);
        command.Parameters.AddWithValue("$hash", hash.Trim().ToLowerInvariant());
        var list = new List<RetroAchievementsHashEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RetroAchievementsHashEntry(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                ParseDate(reader.GetString(8)) ?? DateTimeOffset.UtcNow));
        }
        return list;
    }

    public async Task<IReadOnlyList<RetroAchievementsCatalogGame>> SearchRetroAchievementsCatalogAsync(
        int? consoleId,
        string query,
        int limit = 40,
        CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var trimmed = query?.Trim() ?? "";
        command.CommandText = """
            SELECT RaConsoleId, RaGameId, Title, MAX(ImageIconUrl), MAX(BoxArtUrl), MAX(NumAchievements), MAX(Points)
            FROM RetroAchievementsHashIndex
            WHERE ($console IS NULL OR RaConsoleId=$console)
              AND ($query='' OR Title LIKE $pattern COLLATE NOCASE OR RaGameId=$query)
            GROUP BY RaConsoleId, RaGameId, Title
            ORDER BY CASE WHEN NumAchievements > 0 THEN 0 ELSE 1 END, Title COLLATE NOCASE
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$console", (object?)consoleId ?? DBNull.Value);
        command.Parameters.AddWithValue("$query", trimmed);
        command.Parameters.AddWithValue("$pattern", $"%{trimmed}%");
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 200));
        var list = new List<RetroAchievementsCatalogGame>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RetroAchievementsCatalogGame(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5),
                reader.GetInt32(6)));
        }
        return list;
    }

    public async Task<RomImportReport> ImportScannedRomsAsync(
        RomScanFolder folder,
        EmulatorProfile emulator,
        IReadOnlyList<RomScanCandidate> candidates,
        bool markMissingInFolder = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(emulator);
        ArgumentNullException.ThrowIfNull(candidates);

        var now = UtcNow();
        var added = 0;
        var updated = 0;
        var unchanged = 0;
        var relocated = 0;
        var markedMissing = 0;
        var skippedRetired = 0;
        var raLinked = 0;
        var multiDiscGrouped = 0;

        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        var retiredPaths = new HashSet<string>(FileSystemPaths.Comparer);
        await using (var readRetired = connection.CreateCommand())
        {
            readRetired.Transaction = transaction;
            readRetired.CommandText = """
                SELECT ExternalId FROM RetiredCopies WHERE Store='Emulador'
                UNION
                SELECT ExternalId FROM GameCopies WHERE Store='Emulador' AND IsRetired=1;
                """;
            await using var reader = await readRetired.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var value = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(value)) retiredPaths.Add(NormalizeRomPath(value));
            }
        }

        // Load existing non-retired emulator copies for path & hash relocation matching (plus unchanged incremental detection)
        var existingByPath = new Dictionary<string, (long CopyId, long GameId, string ExternalId, long? ScanFolderId, long? EmulatorProfileId, string SystemKey, int ConsoleId, string? ExistingRaMatch, string? ExistingRaGameId, string InstallState, string LaunchTarget, string Arguments, string WorkingDirectory, long FileSizeBytes, DateTimeOffset? FileModifiedUtc, string? RomHash)>(FileSystemPaths.Comparer);
        var existingByHash = new Dictionary<(int ConsoleId, string Hash), List<(long CopyId, long GameId, string ExternalId, string? ExistingRaMatch, string? ExistingRaGameId)>>();
        var folderCopyIds = new Dictionary<long, string>();

        await using (var readExisting = connection.CreateCommand())
        {
            readExisting.Transaction = transaction;
            readExisting.CommandText = """
                SELECT c.Id, c.GameId, c.ExternalId, m.ScanFolderId, m.EmulatorProfileId, COALESCE(m.SystemKey, ''),
                       m.RaConsoleId, m.RomHash, m.RaMatchState, m.RaGameId,
                       c.InstallState, c.LaunchTarget, c.Arguments, COALESCE(c.WorkingDirectory, ''),
                       COALESCE(m.FileSizeBytes, -1), m.FileModifiedUtc
                FROM GameCopies c
                LEFT JOIN RomCopyMetadata m ON m.GameCopyId=c.Id
                WHERE c.Store='Emulador' AND c.IsRetired=0;
                """;
            await using var reader = await readExisting.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var copyId = reader.GetInt64(0);
                var gameId = reader.GetInt64(1);
                var extId = ResolvePortableStoredPath(reader.GetString(2));
                var normPath = NormalizeRomPath(extId);
                var scanFolderId = reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3);
                var emulatorProfileId = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4);
                var systemKey = reader.GetString(5);
                var consoleId = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);
                var hash = reader.IsDBNull(7) ? null : reader.GetString(7);
                var raMatch = reader.IsDBNull(8) ? null : reader.GetString(8);
                var raGameId = reader.IsDBNull(9) ? null : reader.GetString(9);
                var installState = reader.GetString(10);
                var launchTarget = ResolvePortableStoredPath(reader.GetString(11));
                var launchArgs = reader.GetString(12);
                var workingDir = ResolvePortableStoredPath(reader.GetString(13));
                var fileSize = reader.GetInt64(14);
                var fileModified = reader.IsDBNull(15) ? null : ParseDate(reader.GetString(15));

                existingByPath[normPath] = (copyId, gameId, extId, scanFolderId, emulatorProfileId, systemKey, consoleId, raMatch, raGameId, installState, launchTarget, launchArgs, workingDir, fileSize, fileModified, hash);
                if (scanFolderId == folder.Id) folderCopyIds[copyId] = normPath;
                if (consoleId > 0 && !string.IsNullOrWhiteSpace(hash))
                {
                    var key = (consoleId, hash.ToLowerInvariant());
                    if (!existingByHash.TryGetValue(key, out var list))
                    {
                        list = [];
                        existingByHash[key] = list;
                    }
                    list.Add((copyId, gameId, extId, raMatch, raGameId));
                }
            }
        }

        var seenCopyIds = new HashSet<long>();
        var importedGameIds = new HashSet<long>();
        var execDir = string.IsNullOrWhiteSpace(emulator.WorkingDirectory)
            ? (Path.GetDirectoryName(emulator.ExecutablePath) ?? "")
            : emulator.WorkingDirectory;

        var discGroups = LaunchLess.Desktop.Services.Emulation.RomMultiDiscService.GroupMultiDiscCandidates(candidates);
        foreach (var group in discGroups)
        {
            var candidate = group.PrimaryCandidate;
            ct.ThrowIfCancellationRequested();
            if (retiredPaths.Contains(candidate.RomPathNormalized) || candidate.IsRetired)
            {
                skippedRetired++;
                continue;
            }
            if (group.AllDiscs.Count > 1) multiDiscGrouped++;

            long copyId;
            long gameId;
            string? existingRaMatch = null;
            string? existingRaGameId = null;

            if (existingByPath.TryGetValue(candidate.RomPathNormalized, out var exact))
            {
                copyId = exact.CopyId;
                gameId = exact.GameId;
                existingRaMatch = exact.ExistingRaMatch;
                existingRaGameId = exact.ExistingRaGameId;
                seenCopyIds.Add(copyId);

                var preserveUser = string.Equals(existingRaMatch, RomRaMatchStates.UserConfirmed, StringComparison.Ordinal);
                var raUnchanged = preserveUser
                    || (string.Equals(existingRaGameId, candidate.RaGameId, StringComparison.Ordinal)
                        && string.Equals(existingRaMatch, candidate.RaMatchState, StringComparison.Ordinal));
                var expectedFolderId = folder.Id > 0 ? folder.Id : (long?)null;
                var expectedEmulatorId = emulator.Id > 0 ? emulator.Id : (long?)null;
                var isCompletelyUnchanged = string.Equals(exact.InstallState, "Installed", StringComparison.Ordinal)
                    && exact.ScanFolderId == expectedFolderId
                    && exact.EmulatorProfileId == expectedEmulatorId
                    && string.Equals(exact.SystemKey, candidate.SystemKey, StringComparison.OrdinalIgnoreCase)
                    && exact.ConsoleId == candidate.RaConsoleId
                    && string.Equals(exact.LaunchTarget, emulator.ExecutablePath, FileSystemPaths.Comparison)
                    && string.Equals(exact.Arguments, emulator.ArgumentsTemplate, StringComparison.Ordinal)
                    && string.Equals(exact.WorkingDirectory, execDir, FileSystemPaths.Comparison)
                    && exact.FileSizeBytes == candidate.FileSizeBytes
                    && exact.FileModifiedUtc == candidate.FileModifiedUtc
                    && string.Equals(exact.RomHash, candidate.RomHash, StringComparison.OrdinalIgnoreCase)
                    && raUnchanged;

                if (isCompletelyUnchanged)
                {
                    if (group.AllDiscs.Count > 1)
                    {
                        var discEntries = LaunchLess.Desktop.Services.Emulation.RomMultiDiscService.ToDiscEntries(copyId, group.AllDiscs);
                        await SaveRomDiscEntriesWithinTransactionAsync(connection, transaction, copyId, discEntries, ct);
                    }
                    unchanged++;
                    continue;
                }

                await UpdateEmulatorCopyAfterScanAsync(connection, transaction, copyId, emulator, execDir, candidate, now, ct);
                updated++;
            }
            else if (!string.IsNullOrWhiteSpace(candidate.RomHash)
                     && existingByHash.TryGetValue((candidate.RaConsoleId, candidate.RomHash.ToLowerInvariant()), out var hashMatches)
                     && hashMatches.FirstOrDefault(item => !seenCopyIds.Contains(item.CopyId)
                         && Path.IsPathFullyQualified(item.ExternalId) && !File.Exists(item.ExternalId)) is { CopyId: > 0 } moved)
            {
                // Moved or renamed ROM: relocate existing copy in place without losing playtime, sessions, or user customization
                copyId = moved.CopyId;
                gameId = moved.GameId;
                existingRaMatch = moved.ExistingRaMatch;
                existingRaGameId = moved.ExistingRaGameId;
                seenCopyIds.Add(copyId);

                await UpdateEmulatorCopyAfterScanAsync(connection, transaction, copyId, emulator, execDir, candidate, now, ct);
                relocated++;
            }
            else
            {
                // Insert new Game + GameCopy
                var title = candidate.DisplayTitle;
                await using (var insertGame = connection.CreateCommand())
                {
                    insertGame.Transaction = transaction;
                    insertGame.CommandText = """
                        INSERT INTO Games (Title, Platform, ExecutablePath, Arguments, WorkingDirectory, Tags, AddedAtUtc)
                        VALUES ($title, $platform, $exe, $args, $dir, '', $now);
                        SELECT last_insert_rowid();
                        """;
                    insertGame.Parameters.AddWithValue("$title", title);
                    insertGame.Parameters.AddWithValue("$platform", candidate.PlatformDisplayName);
                    insertGame.Parameters.AddWithValue("$exe", ToPortableStoredPath(emulator.ExecutablePath));
                    insertGame.Parameters.AddWithValue("$args", emulator.ArgumentsTemplate);
                    insertGame.Parameters.AddWithValue("$dir", ToPortableStoredPath(execDir));
                    insertGame.Parameters.AddWithValue("$now", now);
                    gameId = Convert.ToInt64(await insertGame.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }

                await using (var insertCopy = connection.CreateCommand())
                {
                    insertCopy.Transaction = transaction;
                    insertCopy.CommandText = """
                        INSERT INTO GameCopies (
                            GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory,
                            LastSyncedAtUtc, InstallState, InstallationObservedAtUtc, SourceTitle, CoverUrl, EvidenceKind)
                        VALUES ($game, 'Emulador', $rom, $emu, $args, $dir, $now, 'Installed', $now, $title, $cover, 'EmulatedRom');
                        SELECT last_insert_rowid();
                        """;
                    insertCopy.Parameters.AddWithValue("$game", gameId);
                    insertCopy.Parameters.AddWithValue("$rom", ToPortableStoredPath(candidate.RomPath));
                    insertCopy.Parameters.AddWithValue("$emu", ToPortableStoredPath(emulator.ExecutablePath));
                    insertCopy.Parameters.AddWithValue("$args", emulator.ArgumentsTemplate);
                    insertCopy.Parameters.AddWithValue("$dir", ToPortableStoredPath(execDir));
                    insertCopy.Parameters.AddWithValue("$now", now);
                    insertCopy.Parameters.AddWithValue("$title", candidate.DisplayTitle);
                    insertCopy.Parameters.AddWithValue("$cover", (object?)SafeHttpsUrl(candidate.RaCoverUrl) ?? DBNull.Value);
                    copyId = Convert.ToInt64(await insertCopy.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }

                seenCopyIds.Add(copyId);
                importedGameIds.Add(gameId);
                added++;
            }

            importedGameIds.Add(gameId);

            // Respect existing UserConfirmed RA match!
            var preserveUserMatch = string.Equals(existingRaMatch, RomRaMatchStates.UserConfirmed, StringComparison.Ordinal);
            var effectiveRaMatchState = preserveUserMatch ? RomRaMatchStates.UserConfirmed : candidate.RaMatchState;
            var effectiveRaGameId = preserveUserMatch ? existingRaGameId : candidate.RaGameId;
            var effectiveRaTitle = preserveUserMatch ? null : candidate.RaMatchedTitle;

            await UpsertRomCopyMetadataWithinTransactionAsync(connection, transaction, new RomCopyMetadata(
                copyId,
                folder.Id > 0 ? folder.Id : null,
                emulator.Id > 0 ? emulator.Id : null,
                candidate.SystemKey,
                candidate.RaConsoleId,
                candidate.RomPathNormalized,
                candidate.ArchiveEntryName ?? "",
                candidate.FileSizeBytes,
                candidate.FileModifiedUtc,
                candidate.DiscGroupKey,
                candidate.DiscNumber,
                candidate.RomHash,
                candidate.RomHashAlgorithm,
                candidate.RomHashState,
                effectiveRaMatchState,
                effectiveRaGameId,
                effectiveRaTitle,
                ParseDate(now)), preserveUserMatch, ct);

            if (group.AllDiscs.Count > 1)
            {
                var discEntries = LaunchLess.Desktop.Services.Emulation.RomMultiDiscService.ToDiscEntries(copyId, group.AllDiscs);
                await SaveRomDiscEntriesWithinTransactionAsync(connection, transaction, copyId, discEntries, ct);
            }

            if (!preserveUserMatch
                && candidate.RaMatchState == RomRaMatchStates.AutoMatched
                && !string.IsNullOrWhiteSpace(candidate.RaGameId))
            {
                await UpsertAndBindRetroAchievementsTitleWithinTransactionAsync(
                    connection,
                    transaction,
                    candidate.RaGameId,
                    candidate.PlatformDisplayName,
                    candidate.RaMatchedTitle ?? candidate.CleanTitle,
                    candidate.RaCoverUrl,
                    gameId,
                    copyId,
                    "RomHash",
                    now,
                    ct);
                raLinked++;
            }
        }

        if (markMissingInFolder && folder.Id > 0)
        {
            foreach (var (existingCopyId, _) in folderCopyIds)
            {
                if (seenCopyIds.Contains(existingCopyId)) continue;
                await using var mark = connection.CreateCommand();
                mark.Transaction = transaction;
                mark.CommandText = """
                    UPDATE GameCopies
                    SET InstallState='NotInstalled', InstallationObservedAtUtc=$now
                    WHERE Id=$copy AND Store='Emulador' AND IsRetired=0;
                    """;
                mark.Parameters.AddWithValue("$copy", existingCopyId);
                mark.Parameters.AddWithValue("$now", now);
                if (await mark.ExecuteNonQueryAsync(ct) > 0) markedMissing++;
            }
        }

        if (folder.Id > 0)
        {
            await using var stamp = connection.CreateCommand();
            stamp.Transaction = transaction;
            stamp.CommandText = "UPDATE RomScanFolders SET LastScannedAtUtc=$now WHERE Id=$id;";
            stamp.Parameters.AddWithValue("$now", now);
            stamp.Parameters.AddWithValue("$id", folder.Id);
            await stamp.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);

        // Best-effort automatic registration of emulator save directories for transactional snapshots & BYO cloud sync
        if (importedGameIds.Count > 0)
        {
            foreach (var importedGameId in importedGameIds)
            {
                try
                {
                    await LaunchLess.Desktop.Services.Emulation.EmulatorSaveManagerService
                        .RegisterEmulatorSaveTargetsForGameAsync(this, importedGameId, emulator, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLog.Warning("EmulatorSaveManager", $"Could not auto-register emulator save folder for game {importedGameId}.", ex);
                }
            }
        }

        MarkLibraryChanged();
        return new RomImportReport(added, updated, relocated, markedMissing, skippedRetired, raLinked, candidates.Count, unchanged, multiDiscGrouped);
    }

    public async Task BindRomToRetroAchievementsAsync(
        long gameCopyId,
        string raGameId,
        string raTitle,
        string platformVariant,
        string? coverUrl,
        string matchSource = "UserConfirmed",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(raGameId))
            throw new ArgumentException("Selecciona un juego válido de RetroAchievements.", nameof(raGameId));

        var now = UtcNow();
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        long gameId;
        string romPath;
        await using (var findCopy = connection.CreateCommand())
        {
            findCopy.Transaction = transaction;
            findCopy.CommandText = "SELECT GameId, ExternalId FROM GameCopies WHERE Id=$copy AND Store='Emulador';";
            findCopy.Parameters.AddWithValue("$copy", gameCopyId);
            await using var reader = await findCopy.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("No se encontró la copia emulada seleccionada.");
            gameId = reader.GetInt64(0);
            romPath = reader.GetString(1);
        }

        await UpsertAndBindRetroAchievementsTitleWithinTransactionAsync(
            connection, transaction, raGameId.Trim(), platformVariant, raTitle, coverUrl, gameId, gameCopyId, matchSource, now, ct);

        await using (var updateMeta = connection.CreateCommand())
        {
            updateMeta.Transaction = transaction;
            updateMeta.CommandText = """
                INSERT INTO RomCopyMetadata (
                    GameCopyId, RomPathNormalized, RomHashState, RaMatchState, RaGameId, RaMatchedTitle, LastVerifiedAtUtc)
                VALUES ($copy, $path, 'Pending', $state, $raId, $raTitle, $now)
                ON CONFLICT(GameCopyId) DO UPDATE SET
                    RaMatchState=excluded.RaMatchState,
                    RaGameId=excluded.RaGameId,
                    RaMatchedTitle=excluded.RaMatchedTitle,
                    LastVerifiedAtUtc=excluded.LastVerifiedAtUtc;
                """;
            updateMeta.Parameters.AddWithValue("$copy", gameCopyId);
            updateMeta.Parameters.AddWithValue("$path", NormalizeRomPath(romPath));
            updateMeta.Parameters.AddWithValue("$state", matchSource == "UserConfirmed" ? RomRaMatchStates.UserConfirmed : RomRaMatchStates.AutoMatched);
            updateMeta.Parameters.AddWithValue("$raId", raGameId.Trim());
            updateMeta.Parameters.AddWithValue("$raTitle", raTitle ?? "");
            updateMeta.Parameters.AddWithValue("$now", now);
            await updateMeta.ExecuteNonQueryAsync(ct);
        }

        if (SafeHttpsUrl(coverUrl) is { } safeCover)
        {
            await using var updateCover = connection.CreateCommand();
            updateCover.Transaction = transaction;
            updateCover.CommandText = """
                UPDATE GameCopies
                SET CoverUrl=COALESCE(NULLIF(CoverUrl,''), $cover)
                WHERE Id=$copy;
                """;
            updateCover.Parameters.AddWithValue("$copy", gameCopyId);
            updateCover.Parameters.AddWithValue("$cover", safeCover);
            await updateCover.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task UnbindRomRetroAchievementsAsync(long gameCopyId, CancellationToken ct = default)
    {
        var now = UtcNow();
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        await using (var removeBinding = connection.CreateCommand())
        {
            removeBinding.Transaction = transaction;
            removeBinding.CommandText = """
                DELETE FROM AchievementTitleBindings
                WHERE GameCopyId=$copy
                  AND TitleId IN (SELECT Id FROM AchievementTitles WHERE Provider='RetroAchievements');
                DELETE FROM AchievementCatalogCopies
                WHERE GameCopyId=$copy
                  AND CatalogId IN (SELECT Id FROM AchievementCatalogs WHERE Provider='RetroAchievements');
                UPDATE RomCopyMetadata
                SET RaMatchState='Unmatched', RaGameId=NULL, RaMatchedTitle=NULL, LastVerifiedAtUtc=$now
                WHERE GameCopyId=$copy;
                """;
            removeBinding.Parameters.AddWithValue("$copy", gameCopyId);
            removeBinding.Parameters.AddWithValue("$now", now);
            await removeBinding.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<AchievementTarget>> GetBoundRetroAchievementsTargetsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.ExternalTitleId, t.PlatformVariant, t.Title, b.GameId, b.GameCopyId, t.AssociationRevision, t.SourceKind
            FROM AchievementTitles t
            JOIN AchievementTitleBindings b ON b.TitleId=t.Id
            LEFT JOIN GameCopies c ON c.Id=b.GameCopyId
            WHERE t.Provider='RetroAchievements'
              AND (c.Id IS NULL OR c.IsRetired=0)
            ORDER BY t.Title COLLATE NOCASE;
            """;
        var list = new List<AchievementTarget>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var gameId = reader.GetString(0);
            list.Add(new AchievementTarget(
                "RetroAchievements",
                gameId,
                gameId,
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.GetInt64(5),
                SourceKind: reader.GetString(6)));
        }
        return list;
    }

    public async Task<AchievementTarget?> GetRetroAchievementsTargetForCopyAsync(long gameCopyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.ExternalTitleId, t.PlatformVariant, t.Title, b.GameId, b.GameCopyId, t.AssociationRevision, t.SourceKind
            FROM AchievementTitleBindings b
            JOIN AchievementTitles t ON t.Id=b.TitleId
            JOIN GameCopies c ON c.Id=$copy
            WHERE t.Provider='RetroAchievements'
              AND (b.GameCopyId=$copy OR (b.GameCopyId IS NULL AND b.GameId=c.GameId))
            ORDER BY CASE WHEN b.GameCopyId=$copy THEN 0 ELSE 1 END, b.UpdatedAtUtc DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$copy", gameCopyId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var raGameId = reader.GetString(0);
        return new AchievementTarget(
            "RetroAchievements",
            raGameId,
            raGameId,
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetInt64(5),
            SourceKind: reader.GetString(6));
    }

    private static async Task UpdateEmulatorCopyAfterScanAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long copyId,
        EmulatorProfile emulator,
        string execDir,
        RomScanCandidate candidate,
        string now,
        CancellationToken ct)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE GameCopies
            SET ExternalId=$rom,
                LaunchTarget=$emu,
                Arguments=$args,
                WorkingDirectory=$dir,
                LastSyncedAtUtc=$now,
                InstallState='Installed',
                InstallationObservedAtUtc=$now,
                CoverUrl=CASE
                    WHEN CoverUrl IS NULL OR CoverUrl='' OR CoverUrl LIKE 'https://media.retroachievements.org/%'
                        THEN COALESCE($cover, CoverUrl)
                    ELSE CoverUrl
                END
            WHERE Id=$copy;
            """;
        update.Parameters.AddWithValue("$copy", copyId);
        update.Parameters.AddWithValue("$rom", ToPortableStoredPath(candidate.RomPath));
        update.Parameters.AddWithValue("$emu", ToPortableStoredPath(emulator.ExecutablePath));
        update.Parameters.AddWithValue("$args", emulator.ArgumentsTemplate);
        update.Parameters.AddWithValue("$dir", ToPortableStoredPath(execDir));
        update.Parameters.AddWithValue("$now", now);
        update.Parameters.AddWithValue("$cover", (object?)SafeHttpsUrl(candidate.RaCoverUrl) ?? DBNull.Value);
        await update.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertRomCopyMetadataWithinTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        RomCopyMetadata meta,
        bool preserveUserRaMatch,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = preserveUserRaMatch
            ? """
              INSERT INTO RomCopyMetadata (
                  GameCopyId, ScanFolderId, EmulatorProfileId, SystemKey, RaConsoleId,
                  RomPathNormalized, ArchiveEntryName, FileSizeBytes, FileModifiedUtc,
                  DiscGroupKey, DiscNumber, RomHash, RomHashAlgorithm, RomHashState,
                  RaMatchState, RaGameId, RaMatchedTitle, LastVerifiedAtUtc)
              VALUES ($copy, $folder, $emu, $sys, $console, $path, $entry, $size, $mod,
                      $discGroup, $discNum, $hash, $alg, $hashState, $raState, $raId, $raTitle, $verified)
              ON CONFLICT(GameCopyId) DO UPDATE SET
                  ScanFolderId=excluded.ScanFolderId,
                  EmulatorProfileId=excluded.EmulatorProfileId,
                  SystemKey=excluded.SystemKey,
                  RaConsoleId=excluded.RaConsoleId,
                  RomPathNormalized=excluded.RomPathNormalized,
                  ArchiveEntryName=excluded.ArchiveEntryName,
                  FileSizeBytes=excluded.FileSizeBytes,
                  FileModifiedUtc=excluded.FileModifiedUtc,
                  DiscGroupKey=excluded.DiscGroupKey,
                  DiscNumber=excluded.DiscNumber,
                  RomHash=excluded.RomHash,
                  RomHashAlgorithm=excluded.RomHashAlgorithm,
                  RomHashState=excluded.RomHashState,
                  LastVerifiedAtUtc=excluded.LastVerifiedAtUtc;
              """
            : """
              INSERT INTO RomCopyMetadata (
                  GameCopyId, ScanFolderId, EmulatorProfileId, SystemKey, RaConsoleId,
                  RomPathNormalized, ArchiveEntryName, FileSizeBytes, FileModifiedUtc,
                  DiscGroupKey, DiscNumber, RomHash, RomHashAlgorithm, RomHashState,
                  RaMatchState, RaGameId, RaMatchedTitle, LastVerifiedAtUtc)
              VALUES ($copy, $folder, $emu, $sys, $console, $path, $entry, $size, $mod,
                      $discGroup, $discNum, $hash, $alg, $hashState, $raState, $raId, $raTitle, $verified)
              ON CONFLICT(GameCopyId) DO UPDATE SET
                  ScanFolderId=excluded.ScanFolderId,
                  EmulatorProfileId=excluded.EmulatorProfileId,
                  SystemKey=excluded.SystemKey,
                  RaConsoleId=excluded.RaConsoleId,
                  RomPathNormalized=excluded.RomPathNormalized,
                  ArchiveEntryName=excluded.ArchiveEntryName,
                  FileSizeBytes=excluded.FileSizeBytes,
                  FileModifiedUtc=excluded.FileModifiedUtc,
                  DiscGroupKey=excluded.DiscGroupKey,
                  DiscNumber=excluded.DiscNumber,
                  RomHash=excluded.RomHash,
                  RomHashAlgorithm=excluded.RomHashAlgorithm,
                  RomHashState=excluded.RomHashState,
                  RaMatchState=excluded.RaMatchState,
                  RaGameId=excluded.RaGameId,
                  RaMatchedTitle=excluded.RaMatchedTitle,
                  LastVerifiedAtUtc=excluded.LastVerifiedAtUtc;
              """;
        command.Parameters.AddWithValue("$copy", meta.GameCopyId);
        command.Parameters.AddWithValue("$folder", (object?)meta.ScanFolderId ?? DBNull.Value);
        command.Parameters.AddWithValue("$emu", (object?)meta.EmulatorProfileId ?? DBNull.Value);
        command.Parameters.AddWithValue("$sys", meta.SystemKey);
        command.Parameters.AddWithValue("$console", meta.RaConsoleId);
        command.Parameters.AddWithValue("$path", meta.RomPathNormalized);
        command.Parameters.AddWithValue("$entry", meta.ArchiveEntryName);
        command.Parameters.AddWithValue("$size", meta.FileSizeBytes);
        command.Parameters.AddWithValue("$mod", (object?)Format(meta.FileModifiedUtc) ?? DBNull.Value);
        command.Parameters.AddWithValue("$discGroup", meta.DiscGroupKey);
        command.Parameters.AddWithValue("$discNum", (object?)meta.DiscNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", (object?)meta.RomHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$alg", (object?)meta.RomHashAlgorithm ?? DBNull.Value);
        command.Parameters.AddWithValue("$hashState", meta.RomHashState);
        command.Parameters.AddWithValue("$raState", meta.RaMatchState);
        command.Parameters.AddWithValue("$raId", (object?)meta.RaGameId ?? DBNull.Value);
        command.Parameters.AddWithValue("$raTitle", (object?)meta.RaMatchedTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$verified", (object?)Format(meta.LastVerifiedAtUtc) ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertAndBindRetroAchievementsTitleWithinTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string raGameId,
        string platformVariant,
        string title,
        string? iconUrl,
        long gameId,
        long gameCopyId,
        string matchSource,
        string now,
        CancellationToken ct)
    {
        // Reuse existing RA AchievementTitles row by ExternalTitleId if already observed from RA history
        long titleId = 0;
        long revision = 1;
        await using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT Id, AssociationRevision
                FROM AchievementTitles
                WHERE Provider='RetroAchievements' AND ExternalTitleId=$external
                ORDER BY CASE WHEN PlatformVariant=$platform THEN 0 ELSE 1 END, Id
                LIMIT 1;
                """;
            find.Parameters.AddWithValue("$external", raGameId);
            find.Parameters.AddWithValue("$platform", platformVariant);
            await using var reader = await find.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                titleId = reader.GetInt64(0);
                revision = reader.GetInt64(1) + 1;
            }
        }

        if (titleId == 0)
        {
            await using var insertTitle = connection.CreateCommand();
            insertTitle.Transaction = transaction;
            insertTitle.CommandText = """
                INSERT INTO AchievementTitles (
                    Provider, ExternalTitleId, PlatformVariant, Title, IconUrl, SourceKind,
                    FirstObservedAtUtc, LastObservedAtUtc, AssociationRevision)
                VALUES ('RetroAchievements', $external, $platform, $title, $icon, $source, $now, $now, 1);
                SELECT last_insert_rowid();
                """;
            insertTitle.Parameters.AddWithValue("$external", raGameId);
            insertTitle.Parameters.AddWithValue("$platform", platformVariant);
            insertTitle.Parameters.AddWithValue("$title", title);
            insertTitle.Parameters.AddWithValue("$icon", (object?)SafeHttpsUrl(iconUrl) ?? DBNull.Value);
            insertTitle.Parameters.AddWithValue("$source", matchSource == "RomHash" ? "RomHash" : "Manual");
            insertTitle.Parameters.AddWithValue("$now", now);
            titleId = Convert.ToInt64(await insertTitle.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            revision = 2;
        }
        else
        {
            // Never overwrite an existing UserConfirmed binding with an automatic RomHash binding
            if (matchSource == "RomHash")
            {
                await using var checkBinding = connection.CreateCommand();
                checkBinding.Transaction = transaction;
                checkBinding.CommandText = "SELECT MatchSource FROM AchievementTitleBindings WHERE TitleId=$title;";
                checkBinding.Parameters.AddWithValue("$title", titleId);
                var existingSource = await checkBinding.ExecuteScalarAsync(ct) as string;
                if (string.Equals(existingSource, "UserConfirmed", StringComparison.Ordinal))
                    return;
            }

            await using var touchTitle = connection.CreateCommand();
            touchTitle.Transaction = transaction;
            touchTitle.CommandText = """
                UPDATE AchievementTitles
                SET LastObservedAtUtc=$now,
                    Title=CASE WHEN Title='' THEN $title ELSE Title END,
                    IconUrl=COALESCE(IconUrl, $icon),
                    AssociationRevision=$revision
                WHERE Id=$id;
                """;
            touchTitle.Parameters.AddWithValue("$id", titleId);
            touchTitle.Parameters.AddWithValue("$now", now);
            touchTitle.Parameters.AddWithValue("$title", title);
            touchTitle.Parameters.AddWithValue("$icon", (object?)SafeHttpsUrl(iconUrl) ?? DBNull.Value);
            touchTitle.Parameters.AddWithValue("$revision", revision);
            await touchTitle.ExecuteNonQueryAsync(ct);
        }

        // Ensure a single copy doesn't keep stale RA bindings to a different RA title
        await using (var clearOldCopyBindings = connection.CreateCommand())
        {
            clearOldCopyBindings.Transaction = transaction;
            clearOldCopyBindings.CommandText = """
                DELETE FROM AchievementTitleBindings
                WHERE GameCopyId=$copy AND TitleId<>$title
                  AND TitleId IN (SELECT Id FROM AchievementTitles WHERE Provider='RetroAchievements');
                """;
            clearOldCopyBindings.Parameters.AddWithValue("$copy", gameCopyId);
            clearOldCopyBindings.Parameters.AddWithValue("$title", titleId);
            await clearOldCopyBindings.ExecuteNonQueryAsync(ct);
        }

        await using (var bind = connection.CreateCommand())
        {
            bind.Transaction = transaction;
            bind.CommandText = """
                INSERT INTO AchievementTitleBindings (
                    TitleId, GameId, GameCopyId, MatchSource, MatchConfidence, AssociationRevision, UpdatedAtUtc)
                VALUES ($title, $game, $copy, $source, 'Confirmed', $revision, $now)
                ON CONFLICT(TitleId) DO UPDATE SET
                    GameId=excluded.GameId,
                    GameCopyId=excluded.GameCopyId,
                    MatchSource=excluded.MatchSource,
                    MatchConfidence='Confirmed',
                    AssociationRevision=excluded.AssociationRevision,
                    UpdatedAtUtc=excluded.UpdatedAtUtc;
                INSERT OR IGNORE INTO AchievementCatalogCopies(GameCopyId, CatalogId)
                    SELECT $copy, link.CatalogId FROM AchievementCatalogTitles link WHERE link.TitleId=$title;
                """;
            bind.Parameters.AddWithValue("$title", titleId);
            bind.Parameters.AddWithValue("$game", gameId);
            bind.Parameters.AddWithValue("$copy", gameCopyId);
            bind.Parameters.AddWithValue("$source", matchSource);
            bind.Parameters.AddWithValue("$revision", revision);
            bind.Parameters.AddWithValue("$now", now);
            await bind.ExecuteNonQueryAsync(ct);
        }
    }

    private static RomCopyMetadata ReadRomCopyMetadata(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.IsDBNull(1) ? null : reader.GetInt64(1),
        reader.IsDBNull(2) ? null : reader.GetInt64(2),
        reader.GetString(3),
        reader.GetInt32(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetInt64(7),
        reader.IsDBNull(8) ? null : ParseDate(reader.GetString(8)),
        reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetInt32(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.GetString(13),
        reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.IsDBNull(17) ? null : ParseDate(reader.GetString(17)));
}
