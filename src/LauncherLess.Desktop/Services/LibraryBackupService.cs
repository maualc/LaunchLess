using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Metadata;
using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed record BackupFileEntry(string Path, long Length, string Sha256);
public sealed record BackupManifest(int FormatVersion, int SchemaVersion, string ApplicationVersion, DateTimeOffset CreatedAtUtc, IReadOnlyList<BackupFileEntry> Files);
public sealed record BackupPreview(string ApplicationVersion, DateTimeOffset CreatedAtUtc, int Games, int Copies, int Sessions, int Achievements, int Accounts, int SchemaVersion);
public sealed record BackupMergePreview(int IncomingGames, int NewGames, int MatchingGames, int TitleConflicts, int CoverConflicts, int GroupingConflicts, int NewSessions, IReadOnlyList<string> ExampleTitleConflicts)
{
    public int MetadataConflicts { get; init; }
}

public sealed class LibraryBackupService(LibraryStore store)
{
    private const long MaxExpandedLength = 2L * 1024 * 1024 * 1024;
    private const long MaxProfileAvatarLength = 20L * 1024 * 1024;
    private const string ProfileAvatarPreference = "profile.avatarPath";
    private const string ProfileAvatarRelativePath = "profile/avatar.png";
    private const int MaxEntries = 10_000;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private string DataRoot => Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!;

    public async Task ExportAsync(string destinationPath, CancellationToken ct = default)
    {
        var target = Path.GetFullPath(destinationPath);
        if (!target.EndsWith(".llbackup", StringComparison.OrdinalIgnoreCase)) target += ".llbackup";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = Path.Combine(Path.GetTempPath(), "LauncherLess", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var database = Path.Combine(temp, "library.db");
            await SnapshotDatabaseAsync(store.DatabasePath, database, ct);
            var covers = await PrepareExportSnapshotAsync(database, ct);
            var files = new List<(string ArchivePath, string LocalPath)> { ("database/library.db", database) };
            files.AddRange(covers.Select(item => ("covers/" + item.Name, item.Path)));
            var metadataMedia = await PrepareExportMetadataMediaAsync(database, ct);
            files.AddRange(metadataMedia.Select(item => ("metadata/" + item.Name, item.Path)));
            var profileAvatar = await PrepareExportProfileAvatarAsync(database, ct);
            if (profileAvatar is not null) files.Add((ProfileAvatarRelativePath, profileAvatar));
            if (files.Count + 1 > MaxEntries) throw new InvalidDataException("La copia contiene demasiados archivos para importarse de forma segura.");
            var fileEntries = new List<BackupFileEntry>(); long expanded = 0;
            foreach (var (archivePath, localPath) in files)
            {
                var info = new FileInfo(localPath); expanded += info.Length;
                if (expanded > MaxExpandedLength) throw new InvalidDataException("La copia supera el límite de 2 GB descomprimidos.");
                fileEntries.Add(new BackupFileEntry(archivePath, info.Length, await HashFileAsync(localPath, ct)));
            }
            var manifest = new BackupManifest(1, DatabaseMigrations.CurrentVersion, GetAppVersion(), DateTimeOffset.UtcNow, fileEntries);
            var tempArchive = Path.Combine(temp, "export.llbackup");
            await using (var output = new FileStream(tempArchive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var (archivePath, localPath) in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(archivePath, CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await using var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await input.CopyToAsync(entryStream, ct);
                }
                var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var manifestStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonOptions, ct);
            }
            File.Move(tempArchive, target, overwrite: true);
        }
        finally { TryDeleteDirectory(temp); }
    }

    public async Task<BackupPreview> InspectAsync(string path, CancellationToken ct = default)
    {
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        var manifest = validated.Manifest;
        var temp = Path.Combine(Path.GetTempPath(), "LauncherLess", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
        try
        {
            var db = Path.Combine(temp, "library.db");
            await ExtractDatabaseAsync(archive, db, ct);
            await using var connection = await OpenDatabaseAsync(db, ct);
            return new BackupPreview(manifest.ApplicationVersion, manifest.CreatedAtUtc,
                await CountAsync(connection, "Games", ct), await CountAsync(connection, "GameCopies", ct),
                await CountAsync(connection, "PlaySessions", ct), await CountAsync(connection, "AchievementDefinitions", ct),
                await CountAsync(connection, "ProviderAccounts", ct), manifest.SchemaVersion);
        }
        finally { TryDeleteDirectory(temp); }
    }

    public async Task RestoreReplaceAsync(string path, CancellationToken ct = default)
    {
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        var manifest = validated.Manifest;
        if (await HasRunningSessionsAsync(store.DatabasePath, ct)) throw new InvalidOperationException("Cierra los juegos controlados por LauncherLess antes de restaurar una copia completa.");
        var backupDirectory = Path.Combine(DataRoot, "Backups"); Directory.CreateDirectory(backupDirectory);
        var autoBackup = Path.Combine(backupDirectory, $"before-restore-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.llbackup");
        await ExportAsync(autoBackup, ct);
        var stagingRoot = Path.Combine(DataRoot, ".restore-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stagingRoot);
        try
        {
            var stagedDatabase = Path.Combine(stagingRoot, "library.db");
            await ExtractDatabaseAsync(archive, stagedDatabase, ct);
            await new LibraryStore(stagedDatabase).InitializeAsync(ct);
            await RewriteBackupCoversAsync(archive, stagedDatabase, stagingRoot, ct);
            await PrepareRestoreProfileAvatarAsync(archive, stagedDatabase, stagingRoot, ct);
            await RemoveSecretsAndDisconnectAsync(stagedDatabase, ct);
            await CopyMachinePreferencesAsync(store.DatabasePath, stagedDatabase, ct);
            await SetNewMetadataLibraryIdentityAsync(stagedDatabase, ct);
            await ValidateDatabaseAsync(stagedDatabase, ct);
            var targetAvatar = Path.Combine(DataRoot, "profile", "avatar.png");
            var stagedAvatarBackup = Path.Combine(stagingRoot, "profile-avatar-before-restore.png");
            var hadAvatar = File.Exists(targetAvatar);
            if (hadAvatar) File.Copy(targetAvatar, stagedAvatarBackup, overwrite: true);
            await SwapDatabaseAsync(stagedDatabase, store.DatabasePath, ct);
            try
            {
                var incomingAvatar = Path.Combine(stagingRoot, "profile", "avatar.png");
                if (File.Exists(incomingAvatar))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetAvatar)!);
                    File.Copy(incomingAvatar, targetAvatar, overwrite: true);
                }
                await new LibraryStore(store.DatabasePath).InitializeAsync(ct);
                await ValidateDatabaseAsync(store.DatabasePath, ct);
                var rollback = store.DatabasePath + ".before-restore";
                if (File.Exists(rollback)) File.Delete(rollback);
            }
            catch
            {
                await RollbackDatabaseSwapAsync(store.DatabasePath, stagingRoot, ct);
                if (hadAvatar && File.Exists(stagedAvatarBackup)) File.Copy(stagedAvatarBackup, targetAvatar, overwrite: true);
                else if (!hadAvatar && File.Exists(targetAvatar)) File.Delete(targetAvatar);
                throw;
            }
        }
        finally { TryDeleteDirectory(stagingRoot); }
    }

    public async Task RestoreMergeAsync(string path, CancellationToken ct = default)
    {
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        if (await HasRunningSessionsAsync(store.DatabasePath, ct)) throw new InvalidOperationException("Cierra los juegos controlados por LauncherLess antes de combinar una copia.");
        var backupDirectory = Path.Combine(DataRoot, "Backups"); Directory.CreateDirectory(backupDirectory);
        await ExportAsync(Path.Combine(backupDirectory, $"before-merge-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.llbackup"), ct);
        var stagingRoot = Path.Combine(DataRoot, ".merge-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stagingRoot);
        try
        {
            var incomingDatabase = Path.Combine(stagingRoot, "incoming.db");
            await ExtractDatabaseAsync(archive, incomingDatabase, ct);
            await new LibraryStore(incomingDatabase).InitializeAsync(ct);
            await RewriteBackupCoversAsync(archive, incomingDatabase, stagingRoot, ct);
            await PrepareRestoreProfileAvatarAsync(archive, incomingDatabase, stagingRoot, ct);
            await RemoveSecretsAndDisconnectAsync(incomingDatabase, ct);
            await MergeDatabaseAsync(store.DatabasePath, incomingDatabase, ct);
            await ValidateDatabaseAsync(store.DatabasePath, ct);
            await MergeConsoleProfileAsync(incomingDatabase, stagingRoot, ct);
        }
        finally { TryDeleteDirectory(stagingRoot); }
    }

    public async Task<BackupMergePreview> InspectMergeAsync(string path, CancellationToken ct = default)
    {
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        var tempRoot = Path.Combine(Path.GetTempPath(), "LauncherLess", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tempRoot);
        try
        {
            var incoming = Path.Combine(tempRoot, "incoming.db"); await ExtractDatabaseAsync(archive, incoming, ct);
            await new LibraryStore(incoming).InitializeAsync(ct);
            await using var connection = await OpenDatabaseAsync(store.DatabasePath, ct);
            await using (var attach = connection.CreateCommand()) { attach.CommandText = "ATTACH DATABASE $path AS incoming;"; attach.Parameters.AddWithValue("$path", incoming); await attach.ExecuteNonQueryAsync(ct); }
            try
            {
                var incomingGames = await ScalarIntAsync(connection, "SELECT COUNT(*) FROM incoming.Games;", ct);
                var newGames = await ScalarIntAsync(connection, """
                    SELECT COUNT(*) FROM incoming.Games g WHERE NOT EXISTS(SELECT 1 FROM main.Games d WHERE d.StableId=g.StableId)
                      AND NOT EXISTS(SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies d ON d.Store=i.Store AND d.ExternalId=i.ExternalId AND d.ProviderNamespace IS i.ProviderNamespace AND d.CatalogItemId IS i.CatalogItemId WHERE i.GameId=g.Id);
                    """, ct);
                var titleConflicts = await ScalarIntAsync(connection, """
                    SELECT COUNT(DISTINCT g.Id) FROM incoming.Games g JOIN main.Games d ON d.StableId=g.StableId OR EXISTS(
                      SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies c ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId WHERE i.GameId=g.Id AND c.GameId=d.Id)
                    WHERE g.Title<>d.Title COLLATE NOCASE;
                    """, ct);
                var coverConflicts = await ScalarIntAsync(connection, """
                    SELECT COUNT(DISTINCT g.Id) FROM incoming.Games g JOIN main.Games d ON d.StableId=g.StableId OR EXISTS(
                      SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies c ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId WHERE i.GameId=g.Id AND c.GameId=d.Id)
                    WHERE g.CoverPath IS NOT NULL AND d.CoverPath IS NOT NULL AND g.CoverPath<>d.CoverPath;
                    """, ct);
                var groupingConflicts = await ScalarIntAsync(connection, """
                    SELECT COUNT(*) FROM incoming.Games g WHERE (SELECT COUNT(DISTINCT c.GameId) FROM incoming.GameCopies i JOIN main.GameCopies c
                      ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId WHERE i.GameId=g.Id)>1;
                    """, ct);
                var newSessions = await ScalarIntAsync(connection, "SELECT COUNT(*) FROM incoming.PlaySessions i WHERE NOT EXISTS(SELECT 1 FROM main.PlaySessions d WHERE d.StableId=i.StableId);", ct);
                var metadataConflicts = await CountMetadataConflictsAsync(connection, archive, ct);
                var examples = new List<string>();
                await using (var query = connection.CreateCommand())
                {
                    query.CommandText = """
                        SELECT g.Title,d.Title FROM incoming.Games g JOIN main.Games d ON d.StableId=g.StableId OR EXISTS(
                          SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies c ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId WHERE i.GameId=g.Id AND c.GameId=d.Id)
                        WHERE g.Title<>d.Title COLLATE NOCASE LIMIT 5;
                        """;
                    await using var reader = await query.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) examples.Add($"{reader.GetString(0)} → {reader.GetString(1)}");
                }
                return new BackupMergePreview(incomingGames, newGames, incomingGames - newGames, titleConflicts, coverConflicts, groupingConflicts, newSessions, examples)
                { MetadataConflicts = metadataConflicts };
            }
            finally { await using var detach = connection.CreateCommand(); detach.CommandText = "DETACH DATABASE incoming;"; await detach.ExecuteNonQueryAsync(CancellationToken.None); }
        }
        finally { TryDeleteDirectory(tempRoot); }
    }

    private async Task<List<(string Name, string Path)>> PrepareExportSnapshotAsync(string database, CancellationToken ct)
    {
        var covers = new List<(string Name, string Path)>();
        await using var connection = await OpenDatabaseAsync(database, ct);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                PRAGMA secure_delete=ON;
                UPDATE PlaySessions SET State='Interrupted',EndedAtUtc=COALESCE(EndedAtUtc,$now) WHERE State='Running';
                UPDATE ProviderAccounts SET IsActive=0;
                DELETE FROM ProviderSessions; DELETE FROM DownloadEngineProfiles; DELETE FROM DownloadJobs;
                DELETE FROM Preferences WHERE lower(Key) LIKE '%protected%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%credential%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE 'media.policy.%' OR lower(Key) IN ('steam.id','steam.libraryauth.method','sync.paused','startup.enabled','startup.tray','epic.bootstrap.imported','metadata.igdb.clientid','metadata.libraryidentity','media.storageroot','media.storageroots','controller.monitor','controller.startup','controller.labels','controller.swap','ui.language');
                UPDATE GameCopies SET CoverCachePath=NULL,BackgroundCachePath=NULL,InstallState=CASE WHEN Store='Epic' THEN 'Unknown' ELSE InstallState END;
                DELETE FROM GameMetadataMedia WHERE IsManual=0;
                UPDATE MediaAssets SET LocalPath=NULL,SourceUri=NULL,Availability=CASE
                    WHEN EXISTS(SELECT 1 FROM GameMediaLinks l WHERE l.AssetId=MediaAssets.Id AND l.ProviderMediaId IS NOT NULL)
                    THEN 'RemoteOnly' ELSE 'Unavailable' END WHERE StorageKind='Managed';
                UPDATE MediaAssets SET SourceUri=NULL,Availability='Missing' WHERE StorageKind='ExternalReference';
                """;
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); await command.ExecuteNonQueryAsync(ct);
        }
        var rows = new List<(long Id, string StableId, string? Path)>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT Id,StableId,CoverPath FROM Games WHERE CoverPath IS NOT NULL AND CoverPath<>'';";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }
        foreach (var (id, stableId, coverPath) in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (coverPath is null || !Path.IsPathFullyQualified(coverPath) || !File.Exists(coverPath)) continue;
            var info = new FileInfo(coverPath); if (info.Length > 100 * 1024 * 1024) continue;
            var ext = Path.GetExtension(coverPath).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")) continue;
            var name = stableId + ext; var local = Path.Combine(Path.GetDirectoryName(database)!, "cover-" + name);
            File.Copy(coverPath, local, overwrite: true); covers.Add((name, local));
            await using var update = connection.CreateCommand(); update.CommandText = "UPDATE Games SET CoverPath=$path WHERE Id=$id;";
            update.Parameters.AddWithValue("$path", "backup://" + name); update.Parameters.AddWithValue("$id", id); await update.ExecuteNonQueryAsync(ct);
        }
        await using (var vacuum = connection.CreateCommand()) { vacuum.CommandText = "VACUUM;"; await vacuum.ExecuteNonQueryAsync(ct); }
        return covers;
    }

    private async Task<List<(string Name, string Path)>> PrepareExportMetadataMediaAsync(string database, CancellationToken ct)
    {
        var export = new List<(string Name, string Path)>();
        var metadataRoot = Path.Combine(DataRoot, "Media", "Metadata");
        await using var connection = await OpenDatabaseAsync(database, ct);
        var rows = new List<(long GameId, string? LocalPath)>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT GameId,LocalPath FROM GameMetadataMedia WHERE IsManual=1;";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var path = row.LocalPath;
            if (string.IsNullOrWhiteSpace(path) || !IsManagedMediaPath(metadataRoot, path) || !File.Exists(path))
            {
                await DeleteMetadataMediaSnapshotRowAsync(connection, row.GameId, path, ct);
                continue;
            }
            var info = new FileInfo(path);
            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (info.Length is <= 0 or > 20 * 1024 * 1024 || extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
                || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                await DeleteMetadataMediaSnapshotRowAsync(connection, row.GameId, path, ct);
                continue;
            }
            var stableId = await GetGameStableIdAsync(connection, row.GameId, ct);
            if (stableId is null)
            {
                await DeleteMetadataMediaSnapshotRowAsync(connection, row.GameId, path, ct);
                continue;
            }
            var name = Guid.NewGuid().ToString("N") + extension;
            var local = Path.Combine(Path.GetDirectoryName(database)!, "metadata-" + name);
            File.Copy(path, local, overwrite: true);
            export.Add((name, local));
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE GameMetadataMedia SET LocalPath=$path WHERE GameId=$game AND LocalPath=$old;";
            update.Parameters.AddWithValue("$path", "backup://metadata/" + name); update.Parameters.AddWithValue("$game", row.GameId); update.Parameters.AddWithValue("$old", path);
            await update.ExecuteNonQueryAsync(ct);
        }
        return export;
    }

    private async Task<string?> PrepareExportProfileAvatarAsync(string database, CancellationToken ct)
    {
        string? preference;
        await using (var connection = await OpenDatabaseAsync(database, ct))
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT Value FROM Preferences WHERE Key=$key;";
            query.Parameters.AddWithValue("$key", ProfileAvatarPreference);
            preference = (string?)await query.ExecuteScalarAsync(ct);
        }
        var source = Path.Combine(DataRoot, "profile", "avatar.png");
        if (preference != ProfileAvatarRelativePath || !File.Exists(source) || new FileInfo(source).Length is <= 0 or > MaxProfileAvatarLength)
        {
            if (preference is not null)
            {
                await using var connection = await OpenDatabaseAsync(database, ct);
                await using var remove = connection.CreateCommand();
                remove.CommandText = "DELETE FROM Preferences WHERE Key=$key;";
                remove.Parameters.AddWithValue("$key", ProfileAvatarPreference);
                await remove.ExecuteNonQueryAsync(ct);
            }
            return null;
        }
        var destination = Path.Combine(Path.GetDirectoryName(database)!, "profile-avatar.png");
        File.Copy(source, destination, overwrite: true);
        return destination;
    }

    private async Task PrepareRestoreProfileAvatarAsync(ZipArchive archive, string database, string stagingRoot, CancellationToken ct)
    {
        string? preference;
        await using (var connection = await OpenDatabaseAsync(database, ct))
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT Value FROM Preferences WHERE Key=$key;";
            query.Parameters.AddWithValue("$key", ProfileAvatarPreference);
            preference = (string?)await query.ExecuteScalarAsync(ct);
        }
        if (preference is null) return;
        var entry = preference == ProfileAvatarRelativePath ? archive.GetEntry(ProfileAvatarRelativePath) : null;
        if (entry is null || entry.Length is <= 0 or > MaxProfileAvatarLength)
        {
            await using var connection = await OpenDatabaseAsync(database, ct);
            await using var remove = connection.CreateCommand();
            remove.CommandText = "DELETE FROM Preferences WHERE Key=$key;";
            remove.Parameters.AddWithValue("$key", ProfileAvatarPreference);
            await remove.ExecuteNonQueryAsync(ct);
            return;
        }
        var destination = Path.Combine(stagingRoot, "profile", "avatar.png");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using var input = entry.Open();
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await CopyArchiveEntryBoundedAsync(input, output, MaxProfileAvatarLength, ct);
    }

    private async Task MergeConsoleProfileAsync(string incomingDatabase, string stagingRoot, CancellationToken ct)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var incoming = await OpenDatabaseAsync(incomingDatabase, ct))
        await using (var query = incoming.CreateCommand())
        {
            query.CommandText = "SELECT Key,Value FROM Preferences WHERE Key IN ('profile.displayName','profile.consoleScope','profile.avatarPath');";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) values[reader.GetString(0)] = reader.GetString(1);
        }
        var updates = new Dictionary<string, string>(StringComparer.Ordinal);
        if (values.TryGetValue("profile.displayName", out var name) && name.Trim().Length is > 0 and <= 32)
            updates["profile.displayName"] = name.Trim();
        if (values.TryGetValue("profile.consoleScope", out var scope) && scope is "all" or "controller")
            updates["profile.consoleScope"] = scope;

        var stagedAvatar = Path.Combine(stagingRoot, "profile", "avatar.png");
        var includeAvatar = values.GetValueOrDefault(ProfileAvatarPreference) == ProfileAvatarRelativePath && File.Exists(stagedAvatar);
        var avatarPath = Path.Combine(DataRoot, "profile", "avatar.png");
        var avatarDirectory = Path.GetDirectoryName(avatarPath)!;
        var avatarTemp = Path.Combine(avatarDirectory, ".restore-avatar-" + Guid.NewGuid().ToString("N") + ".png");
        var avatarBackup = Path.Combine(stagingRoot, "profile-avatar-before-merge.png");
        var hadAvatar = File.Exists(avatarPath);
        if (includeAvatar)
        {
            Directory.CreateDirectory(avatarDirectory);
            if (hadAvatar) File.Copy(avatarPath, avatarBackup, overwrite: true);
            File.Copy(stagedAvatar, avatarTemp, overwrite: false);
            updates[ProfileAvatarPreference] = ProfileAvatarRelativePath;
        }
        if (updates.Count == 0) return;

        try
        {
            if (includeAvatar) File.Move(avatarTemp, avatarPath, overwrite: true);
            await using var destination = await OpenDatabaseAsync(store.DatabasePath, ct);
            using var transaction = destination.BeginTransaction();
            foreach (var (key, value) in updates)
            {
                await using var save = destination.CreateCommand();
                save.Transaction = transaction;
                save.CommandText = "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
                save.Parameters.AddWithValue("$key", key);
                save.Parameters.AddWithValue("$value", value);
                await save.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        catch
        {
            if (includeAvatar)
            {
                if (hadAvatar && File.Exists(avatarBackup)) File.Copy(avatarBackup, avatarPath, overwrite: true);
                else if (!hadAvatar && File.Exists(avatarPath)) File.Delete(avatarPath);
            }
            throw;
        }
        finally { if (File.Exists(avatarTemp)) File.Delete(avatarTemp); }
    }

    private static bool IsManagedMediaPath(string root, string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var full = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, full);
        return relative != "." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static async Task<string?> GetGameStableIdAsync(SqliteConnection connection, long gameId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT StableId FROM Games WHERE Id=$id;"; command.Parameters.AddWithValue("$id", gameId);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private static async Task DeleteMetadataMediaSnapshotRowAsync(SqliteConnection connection, long gameId, string? localPath, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM GameMetadataMedia WHERE GameId=$game AND LocalPath IS $path;";
        command.Parameters.AddWithValue("$game", gameId); command.Parameters.AddWithValue("$path", (object?)localPath ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task<(FileStream Stream, ZipArchive Archive, BackupManifest Manifest)> ValidateArchiveAsync(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists || info.Length > MaxExpandedLength) throw new InvalidDataException("El archivo de copia no existe o es demasiado grande.");
        var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count is 0 or > MaxEntries) throw new InvalidDataException("La copia contiene un número de archivos no válido.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long expanded = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName;
                if (name.Contains('\\') || !names.Add(name) || !IsSafeArchivePath(name) || IsSymbolicLink(entry)) throw new InvalidDataException("La copia contiene rutas duplicadas o no permitidas.");
                expanded = checked(expanded + entry.Length); if (expanded > MaxExpandedLength) throw new InvalidDataException("La copia supera el límite de 2 GB descomprimidos.");
            }
            var manifestEntry = archive.GetEntry("manifest.json") ?? throw new InvalidDataException("Falta el manifiesto de la copia.");
            BackupManifest? manifest;
            await using (var input = manifestEntry.Open()) manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(input, JsonOptions, ct);
            if (manifest is null || manifest.Files is null || manifest.FormatVersion != 1 || manifest.SchemaVersion > DatabaseMigrations.CurrentVersion || manifest.SchemaVersion < 4)
                throw new InvalidDataException("Esta copia tiene un formato o esquema que esta versión no admite.");
            if (archive.GetEntry("database/library.db") is null || manifest.Files.Count + 1 != archive.Entries.Count)
                throw new InvalidDataException("La lista de archivos de la copia está incompleta.");
            var declaredFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Files)
            {
                if (file is null || file.Path is null || file.Sha256 is null || file.Path == "manifest.json" || !IsSafeArchivePath(file.Path)
                    || !declaredFiles.Add(file.Path) || !IsValidSha256(file.Sha256)
                    || archive.GetEntry(file.Path) is not { } entry || entry.Length != file.Length)
                    throw new InvalidDataException("La copia contiene un archivo distinto al declarado en el manifiesto.");
                if (!string.Equals(await HashEntryAsync(entry, ct), file.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"No se pudo verificar el contenido de {file.Path}.");
            }
            names.Remove("manifest.json");
            if (!declaredFiles.SetEquals(names) || !declaredFiles.Contains("database/library.db"))
                throw new InvalidDataException("El manifiesto no describe exactamente todos los archivos de la copia.");
            return (stream, archive, manifest);
        }
        catch { stream.Dispose(); throw; }
    }

    private static async Task ExtractDatabaseAsync(ZipArchive archive, string destination, CancellationToken ct)
    {
        var entry = archive.GetEntry("database/library.db") ?? throw new InvalidDataException("Falta la base de datos de la copia.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await using var input = entry.Open(); await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await input.CopyToAsync(output, ct);
    }

    private async Task RewriteBackupCoversAsync(ZipArchive archive, string database, string tempRoot, CancellationToken ct)
    {
        var coverRoot = Path.Combine(DataRoot, "Media", "Covers"); Directory.CreateDirectory(coverRoot);
        var incoming = new List<(long Id, string Marker)>();
        await using (var connection = await OpenDatabaseAsync(database, ct))
        {
            await using var query = connection.CreateCommand(); query.CommandText = "SELECT Id,CoverPath FROM Games WHERE CoverPath LIKE 'backup://%';";
            await using var reader = await query.ExecuteReaderAsync(ct); while (await reader.ReadAsync(ct)) incoming.Add((reader.GetInt64(0), reader.GetString(1)[9..]));
        }
        await using var db = await OpenDatabaseAsync(database, ct);
        foreach (var (id, name) in incoming)
        {
            var entry = archive.GetEntry("covers/" + name);
            if (entry is null) continue;
            var safeName = Path.GetFileName(name);
            if (!string.Equals(name, safeName, StringComparison.Ordinal)) throw new InvalidDataException("Nombre de portada no válido.");
            var finalPath = Path.Combine(coverRoot, Guid.NewGuid().ToString("N") + Path.GetExtension(safeName).ToLowerInvariant());
            var temp = Path.Combine(tempRoot, safeName);
            await using (var input = entry.Open()) await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous)) await input.CopyToAsync(output, ct);
            File.Move(temp, finalPath, overwrite: true);
            await using var update = db.CreateCommand(); update.CommandText = "UPDATE Games SET CoverPath=$path WHERE Id=$id;";
            update.Parameters.AddWithValue("$path", finalPath); update.Parameters.AddWithValue("$id", id); await update.ExecuteNonQueryAsync(ct);
        }
        await RewriteBackupMetadataMediaAsync(archive, database, tempRoot, ct);
    }

    private async Task RewriteBackupMetadataMediaAsync(ZipArchive archive, string database, string tempRoot, CancellationToken ct)
    {
        using var imageStore = new MetadataImageStore(DataRoot);
        var metadataRoot = Path.Combine(DataRoot, "Media", "Metadata");
        Directory.CreateDirectory(metadataRoot);
        var incoming = new List<(long GameId, string Role, string Marker)>();
        await using (var connection = await OpenDatabaseAsync(database, ct))
        {
            await using var query = connection.CreateCommand();
            query.CommandText = "SELECT GameId,Role,LocalPath FROM GameMetadataMedia WHERE LocalPath LIKE 'backup://metadata/%';";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) incoming.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }
        await using var db = await OpenDatabaseAsync(database, ct);
        foreach (var (gameId, role, marker) in incoming)
        {
            ct.ThrowIfCancellationRequested();
            var name = marker["backup://metadata/".Length..];
            var extension = Path.GetExtension(name).ToLowerInvariant();
            if (!string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal) || extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
                throw new InvalidDataException("Nombre de imagen de metadatos no válido.");
            var entry = archive.GetEntry("metadata/" + name);
            if (entry is null || entry.Length <= 0 || entry.Length > MetadataImageStore.MaximumFileBytes)
            {
                await using var remove = db.CreateCommand(); remove.CommandText = "DELETE FROM GameMetadataMedia WHERE GameId=$game AND Role=$role AND LocalPath=$marker;";
                remove.Parameters.AddWithValue("$game", gameId); remove.Parameters.AddWithValue("$role", role); remove.Parameters.AddWithValue("$marker", marker);
                await remove.ExecuteNonQueryAsync(ct);
                continue;
            }
            var stagingPath = Path.Combine(tempRoot, "metadata-" + Guid.NewGuid().ToString("N") + extension);
            await using (var input = entry.Open())
            await using (var output = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await CopyArchiveEntryBoundedAsync(input, output, MetadataImageStore.MaximumFileBytes, ct);
            if (!Enum.TryParse<MetadataImageRole>(role, ignoreCase: false, out var imageRole))
                throw new InvalidDataException("Rol de imagen de metadatos no válido.");
            var prepared = await imageStore.PrepareAsync(imageRole,
                new MetadataImageEdit(MetadataChangeAction.Set, LocalPath: stagingPath, Source: MetadataFieldSource.Manual), ct);
            await using var update = db.CreateCommand();
            update.CommandText = "UPDATE GameMetadataMedia SET LocalPath=$path WHERE GameId=$game AND Role=$role AND LocalPath=$marker;";
            update.Parameters.AddWithValue("$path", prepared.LocalPath); update.Parameters.AddWithValue("$game", gameId); update.Parameters.AddWithValue("$role", role); update.Parameters.AddWithValue("$marker", marker);
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task CopyArchiveEntryBoundedAsync(Stream input, Stream output, long maxBytes, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024]; long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) throw new InvalidDataException("La imagen de metadatos supera el límite permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static async Task RemoveSecretsAndDisconnectAsync(string database, CancellationToken ct)
    {
        await using var connection = await OpenDatabaseAsync(database, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA secure_delete=ON; DELETE FROM ProviderSessions; DELETE FROM DownloadEngineProfiles; DELETE FROM DownloadJobs; UPDATE ProviderAccounts SET IsActive=0; DELETE FROM Preferences WHERE lower(Key) LIKE '%protected%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%credential%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE 'media.policy.%' OR lower(Key) IN ('steam.id','steam.libraryauth.method','sync.paused','startup.enabled','startup.tray','epic.bootstrap.imported','metadata.igdb.clientid','metadata.libraryidentity','media.storageroot','media.storageroots','controller.monitor','controller.startup','controller.labels','controller.swap','ui.language'); UPDATE GameCopies SET CoverCachePath=NULL,BackgroundCachePath=NULL,InstallState=CASE WHEN Store='Epic' THEN 'Unknown' ELSE InstallState END; VACUUM;";
        await command.ExecuteNonQueryAsync(ct);
    }

    private async Task CopyMachinePreferencesAsync(string source, string target, CancellationToken ct)
    {
        var local = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(source))
        {
            await using var current = await OpenDatabaseAsync(source, ct);
            await using var query = current.CreateCommand(); query.CommandText = "SELECT Key,Value FROM Preferences WHERE Key LIKE 'startup.%' OR lower(Key) LIKE 'media.policy.%' OR lower(Key) IN ('sync.paused','media.storageroot','media.storageroots','controller.monitor','controller.startup','controller.labels','controller.swap','ui.language');";
            await using var reader = await query.ExecuteReaderAsync(ct); while (await reader.ReadAsync(ct)) local[reader.GetString(0)] = reader.GetString(1);
        }
        await using var restored = await OpenDatabaseAsync(target, ct);
        foreach (var item in local)
        {
            await using var save = restored.CreateCommand(); save.CommandText = "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
            save.Parameters.AddWithValue("$key", item.Key); save.Parameters.AddWithValue("$value", item.Value); await save.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task MergeDatabaseAsync(string destination, string incoming, CancellationToken ct)
    {
        await using var connection = await OpenDatabaseAsync(destination, ct);
        await using (var attach = connection.CreateCommand()) { attach.CommandText = "ATTACH DATABASE $path AS incoming;"; attach.Parameters.AddWithValue("$path", incoming); await attach.ExecuteNonQueryAsync(ct); }
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await MergeGamesAsync(connection, (SqliteTransaction)transaction, ct);
            await MergeMetadataAsync(connection, (SqliteTransaction)transaction, ct);
            await MergeCollectionsAndCopiesAsync(connection, (SqliteTransaction)transaction, ct);
            await MergeGameMediaAsync(connection, (SqliteTransaction)transaction, ct);
            await MergeSessionsAndLegacyAchievementsAsync(connection, (SqliteTransaction)transaction, ct);
            await MergeProviderAchievementsAsync(connection, (SqliteTransaction)transaction, ct);
            await using (var invalidatePreviews = connection.CreateCommand())
            {
                invalidatePreviews.Transaction = (SqliteTransaction)transaction;
                invalidatePreviews.CommandText = "INSERT INTO main.Preferences(Key,Value) VALUES('metadata.libraryIdentity',$identity) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
                invalidatePreviews.Parameters.AddWithValue("$identity", Guid.NewGuid().ToString("N"));
                await invalidatePreviews.ExecuteNonQueryAsync(ct);
            }
            await using (var check = connection.CreateCommand())
            {
                check.Transaction = (SqliteTransaction)transaction; check.CommandText = "PRAGMA main.foreign_key_check;";
                await using var reader = await check.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct)) throw new InvalidDataException("La combinación produciría relaciones de datos no válidas.");
            }
            await transaction.CommitAsync(ct);
        }
        catch { await transaction.RollbackAsync(CancellationToken.None); throw; }
        finally { await using var detach = connection.CreateCommand(); detach.CommandText = "DETACH DATABASE incoming;"; await detach.ExecuteNonQueryAsync(CancellationToken.None); }
    }

    private static async Task MergeGameMediaAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            CREATE TEMP TABLE MediaGameMap AS
              SELECT ig.Id AS IncomingId,d.Id AS LocalId FROM incoming.Games ig JOIN main.Games d
                ON d.StableId=ig.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies lc
                  ON lc.Store=ic.Store AND lc.ExternalId=ic.ExternalId AND lc.ProviderNamespace IS ic.ProviderNamespace
                    AND lc.CatalogItemId IS ic.CatalogItemId WHERE ic.GameId=ig.Id AND lc.GameId=d.Id);
            CREATE TEMP TABLE MediaCopyMap AS
              SELECT ic.Id AS IncomingId,lc.Id AS LocalId FROM incoming.GameCopies ic JOIN main.GameCopies lc
                ON lc.StableId=ic.StableId OR (lc.Store=ic.Store AND lc.ExternalId=ic.ExternalId
                  AND lc.ProviderNamespace IS ic.ProviderNamespace AND lc.CatalogItemId IS ic.CatalogItemId);
            CREATE UNIQUE INDEX MediaGameMap_Incoming ON MediaGameMap(IncomingId);
            CREATE UNIQUE INDEX MediaCopyMap_Incoming ON MediaCopyMap(IncomingId);
            """;
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM incoming.MediaAssets a JOIN main.MediaAssets b ON a.Id=b.Id
                      WHERE a.Kind<>b.Kind OR a.StorageKind<>b.StorageKind OR a.ContentHash IS NOT b.ContentHash)
                 + (SELECT COUNT(*) FROM incoming.GameMediaLinks l
                      LEFT JOIN MediaGameMap gm ON gm.IncomingId=l.GameId
                      LEFT JOIN MediaCopyMap cm ON cm.IncomingId=l.GameCopyId
                      LEFT JOIN main.GameCopies c ON c.Id=cm.LocalId
                      WHERE gm.LocalId IS NULL OR (l.GameCopyId IS NOT NULL AND (cm.LocalId IS NULL OR c.GameId<>gm.LocalId)));
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0)
            throw new InvalidDataException("La copia contiene medios con identidades o relaciones incompatibles.");
        command.CommandText = """
            INSERT OR IGNORE INTO main.MediaAssets SELECT * FROM incoming.MediaAssets;
            INSERT OR IGNORE INTO main.MediaSourceBindings(GameId,Provider,ExternalProductId,Revision,ConfirmedAtUtc)
              SELECT map.LocalId,b.Provider,b.ExternalProductId,b.Revision,b.ConfirmedAtUtc
              FROM incoming.MediaSourceBindings b JOIN MediaGameMap map ON map.IncomingId=b.GameId;
            UPDATE main.GameMediaLinks AS existing SET IsPinned=MAX(existing.IsPinned,COALESCE((
              SELECT MAX(l.IsPinned) FROM incoming.GameMediaLinks l JOIN MediaGameMap gm ON gm.IncomingId=l.GameId
              WHERE gm.LocalId=existing.GameId AND l.Provider=existing.Provider AND l.ExternalProductId=existing.ExternalProductId
                AND l.ProviderMediaId=existing.ProviderMediaId),0)),
              SortOrder=MIN(existing.SortOrder,COALESCE((SELECT MIN(l.SortOrder) FROM incoming.GameMediaLinks l
                JOIN MediaGameMap gm ON gm.IncomingId=l.GameId WHERE gm.LocalId=existing.GameId AND l.Provider=existing.Provider
                  AND l.ExternalProductId=existing.ExternalProductId AND l.ProviderMediaId=existing.ProviderMediaId),existing.SortOrder)),
              GameCopyId=COALESCE(existing.GameCopyId,(SELECT cm.LocalId FROM incoming.GameMediaLinks l
                JOIN MediaGameMap gm ON gm.IncomingId=l.GameId JOIN MediaCopyMap cm ON cm.IncomingId=l.GameCopyId
                WHERE gm.LocalId=existing.GameId AND l.Provider=existing.Provider AND l.ExternalProductId=existing.ExternalProductId
                  AND l.ProviderMediaId=existing.ProviderMediaId ORDER BY l.Id LIMIT 1))
              WHERE existing.ProviderMediaId IS NOT NULL;
            UPDATE main.GameMediaLinks AS existing SET
              IsPinned=MAX(existing.IsPinned,COALESCE((SELECT MAX(l.IsPinned) FROM incoming.GameMediaLinks l
                JOIN MediaGameMap gm ON gm.IncomingId=l.GameId LEFT JOIN MediaCopyMap cm ON cm.IncomingId=l.GameCopyId
                WHERE gm.LocalId=existing.GameId AND l.ProviderMediaId IS NULL AND l.AssetId=existing.AssetId
                  AND l.Provider=existing.Provider AND l.ExternalProductId=existing.ExternalProductId
                  AND (cm.LocalId IS existing.GameCopyId OR cm.LocalId IS NULL OR existing.GameCopyId IS NULL)),0)),
              SortOrder=MIN(existing.SortOrder,COALESCE((SELECT MIN(l.SortOrder) FROM incoming.GameMediaLinks l
                JOIN MediaGameMap gm ON gm.IncomingId=l.GameId LEFT JOIN MediaCopyMap cm ON cm.IncomingId=l.GameCopyId
                WHERE gm.LocalId=existing.GameId AND l.ProviderMediaId IS NULL AND l.AssetId=existing.AssetId
                  AND l.Provider=existing.Provider AND l.ExternalProductId=existing.ExternalProductId
                  AND (cm.LocalId IS existing.GameCopyId OR cm.LocalId IS NULL OR existing.GameCopyId IS NULL)),existing.SortOrder)),
              GameCopyId=COALESCE(existing.GameCopyId,(SELECT cm.LocalId FROM incoming.GameMediaLinks l
                JOIN MediaGameMap gm ON gm.IncomingId=l.GameId JOIN MediaCopyMap cm ON cm.IncomingId=l.GameCopyId
                WHERE gm.LocalId=existing.GameId AND l.ProviderMediaId IS NULL AND l.AssetId=existing.AssetId
                  AND l.Provider=existing.Provider AND l.ExternalProductId=existing.ExternalProductId ORDER BY l.Id LIMIT 1))
              WHERE existing.ProviderMediaId IS NULL;
            INSERT OR IGNORE INTO main.GameMediaLinks(GameId,GameCopyId,AssetId,Provider,ExternalProductId,ProviderMediaId,SortOrder,IsPinned,AssociationRevision)
              SELECT gm.LocalId,cm.LocalId,l.AssetId,l.Provider,l.ExternalProductId,l.ProviderMediaId,l.SortOrder,l.IsPinned,l.AssociationRevision
              FROM incoming.GameMediaLinks l JOIN MediaGameMap gm ON gm.IncomingId=l.GameId
              LEFT JOIN MediaCopyMap cm ON cm.IncomingId=l.GameCopyId
              WHERE (l.GameCopyId IS NULL OR cm.LocalId IS NOT NULL)
                AND NOT EXISTS(SELECT 1 FROM main.GameMediaLinks existing WHERE existing.GameId=gm.LocalId
                  AND existing.AssetId=l.AssetId AND (existing.GameCopyId IS cm.LocalId OR (l.ProviderMediaId IS NULL AND (existing.GameCopyId IS NULL OR cm.LocalId IS NULL))) AND existing.Provider=l.Provider
                  AND existing.ExternalProductId=l.ExternalProductId AND existing.ProviderMediaId IS l.ProviderMediaId);
            DROP TABLE MediaCopyMap;
            DROP TABLE MediaGameMap;
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task MergeGamesAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        var rows = new List<(long Id, string StableId, string Title, string Tags, bool Favorite, bool Hidden)>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = tx; read.CommandText = "SELECT Id,StableId,Title,Tags,IsFavorite,IsHidden FROM incoming.Games;";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4) != 0, reader.GetInt64(5) != 0));
        }
        foreach (var row in rows)
        {
            await using var current = connection.CreateCommand(); current.Transaction = tx;
            current.CommandText = """
                SELECT DISTINCT d.Id,d.Tags,d.IsFavorite,d.IsHidden FROM main.Games d WHERE d.StableId=$stable OR EXISTS(
                  SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies c ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId
                  WHERE i.GameId=$incoming AND c.GameId=d.Id);
                """;
            current.Parameters.AddWithValue("$stable", row.StableId); current.Parameters.AddWithValue("$incoming", row.Id);
            await using var reader = await current.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (await reader.ReadAsync(ct)) throw new InvalidDataException($"Las copias de «{row.Title}» corresponden a varios grupos existentes. Se canceló la combinación para evitar unirlos incorrectamente.");
                await reader.DisposeAsync();
                await using var mapped = connection.CreateCommand(); mapped.Transaction = tx;
                mapped.CommandText = """
                    SELECT d.Id,d.Tags,d.IsFavorite,d.IsHidden FROM main.Games d WHERE d.StableId=$stable OR EXISTS(
                      SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies c ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId
                      WHERE i.GameId=$incoming AND c.GameId=d.Id) LIMIT 1;
                    """;
                mapped.Parameters.AddWithValue("$stable", row.StableId); mapped.Parameters.AddWithValue("$incoming", row.Id);
                await using var mappedReader = await mapped.ExecuteReaderAsync(ct); await mappedReader.ReadAsync(ct);
                var id = mappedReader.GetInt64(0); var tags = SplitTags(mappedReader.GetString(1)).Concat(SplitTags(row.Tags)).Distinct(StringComparer.OrdinalIgnoreCase);
                var favorite = mappedReader.GetInt64(2) != 0 || row.Favorite; var hidden = mappedReader.GetInt64(3) != 0 && row.Hidden; await mappedReader.DisposeAsync();
                await using var update = connection.CreateCommand(); update.Transaction = tx; update.CommandText = "UPDATE main.Games SET Tags=$tags,IsFavorite=$favorite,IsHidden=$hidden WHERE Id=$id;";
                update.Parameters.AddWithValue("$tags", string.Join(", ", tags)); update.Parameters.AddWithValue("$favorite", favorite ? 1 : 0); update.Parameters.AddWithValue("$hidden", hidden ? 1 : 0); update.Parameters.AddWithValue("$id", id);
                await update.ExecuteNonQueryAsync(ct);
            }
        }
        await using var insert = connection.CreateCommand(); insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO main.Games(Title,Platform,ExecutablePath,Arguments,WorkingDirectory,CoverPath,Tags,IsFavorite,IsHidden,AddedAtUtc,StableId)
            SELECT i.Title,i.Platform,i.ExecutablePath,i.Arguments,i.WorkingDirectory,i.CoverPath,i.Tags,i.IsFavorite,i.IsHidden,i.AddedAtUtc,i.StableId FROM incoming.Games i
            WHERE NOT EXISTS(SELECT 1 FROM main.Games d WHERE d.StableId=i.StableId OR EXISTS(
              SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies c ON c.Store=ic.Store AND c.ExternalId=ic.ExternalId AND c.ProviderNamespace IS ic.ProviderNamespace AND c.CatalogItemId IS ic.CatalogItemId WHERE ic.GameId=i.Id AND c.GameId=d.Id));
            """;
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> CountMetadataConflictsAsync(SqliteConnection connection, ZipArchive archive, CancellationToken ct)
    {
        var fieldConflicts = await ScalarIntAsync(connection, """
            SELECT COUNT(*) FROM incoming.GameMetadataFields incomingField
            JOIN incoming.Games incomingGame ON incomingGame.Id=incomingField.GameId
            JOIN main.Games localGame ON localGame.StableId=incomingGame.StableId OR EXISTS(
                SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies lc ON lc.Store=ic.Store AND lc.ExternalId=ic.ExternalId
                    AND lc.ProviderNamespace IS ic.ProviderNamespace AND lc.CatalogItemId IS ic.CatalogItemId
                WHERE ic.GameId=incomingGame.Id AND lc.GameId=localGame.Id)
            JOIN main.GameMetadataFields localField ON localField.GameId=localGame.Id AND localField.Field=incomingField.Field
            WHERE incomingField.IsManualOverride=1 AND localField.IsManualOverride=1 AND incomingField.Value IS NOT localField.Value;
            """, ct);
        var mediaRows = new List<(string IncomingPath, string LocalPath)>();
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = """
                SELECT incomingMedia.LocalPath,localMedia.LocalPath FROM incoming.GameMetadataMedia incomingMedia
                JOIN incoming.Games incomingGame ON incomingGame.Id=incomingMedia.GameId
                JOIN main.Games localGame ON localGame.StableId=incomingGame.StableId OR EXISTS(
                    SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies lc ON lc.Store=ic.Store AND lc.ExternalId=ic.ExternalId
                        AND lc.ProviderNamespace IS ic.ProviderNamespace AND lc.CatalogItemId IS ic.CatalogItemId
                    WHERE ic.GameId=incomingGame.Id AND lc.GameId=localGame.Id)
                JOIN main.GameMetadataMedia localMedia ON localMedia.GameId=localGame.Id AND localMedia.Role=incomingMedia.Role
                WHERE incomingMedia.IsManual=1 AND localMedia.IsManual=1;
                """;
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) mediaRows.Add((reader.GetString(0), reader.GetString(1)));
        }
        var mediaConflicts = 0;
        foreach (var (incomingPath, localPath) in mediaRows.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            if (!await ManualImagesMatchAsync(archive, incomingPath, localPath, ct)) mediaConflicts++;
        }
        return fieldConflicts + mediaConflicts;
    }

    private static async Task<bool> ManualImagesMatchAsync(ZipArchive archive, string incomingPath, string localPath, CancellationToken ct)
    {
        try
        {
            var markerPrefix = "backup://metadata/";
            ZipArchiveEntry? incomingEntry = null;
            string? incomingFilePath = null;
            if (incomingPath.StartsWith(markerPrefix, StringComparison.Ordinal))
            {
                var name = incomingPath[markerPrefix.Length..];
                if (name.Length == 0 || !string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal)) return false;
                incomingEntry = archive.GetEntry("metadata/" + name);
                if (incomingEntry is null || incomingEntry.Length <= 0 || incomingEntry.Length > MetadataImageStore.MaximumFileBytes) return false;
            }
            else
            {
                incomingFilePath = Path.GetFullPath(incomingPath);
                if (string.Equals(incomingFilePath, Path.GetFullPath(localPath), StringComparison.OrdinalIgnoreCase)) return true;
            }

            var local = new FileInfo(localPath);
            var incomingLength = incomingEntry?.Length ?? new FileInfo(incomingFilePath!).Length;
            if (!local.Exists || incomingLength <= 0 || incomingLength != local.Length || incomingLength > MetadataImageStore.MaximumFileBytes) return false;
            await using var incomingStream = incomingEntry is not null
                ? incomingEntry.Open()
                : new FileStream(incomingFilePath!, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var localStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var incomingHash = await System.Security.Cryptography.SHA256.HashDataAsync(incomingStream, ct);
            var localHash = await System.Security.Cryptography.SHA256.HashDataAsync(localStream, ct);
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(incomingHash, localHash);
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        catch (PathTooLongException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task MergeMetadataAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        var rows = new List<(long IncomingGameId, long LocalGameId, long Revision, string? Provider, string? ExternalId, string? Approved, string? Updated)>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT im.GameId,localGame.Id,im.Revision,im.AssociatedProvider,im.AssociatedExternalId,im.AssociationApprovedAtUtc,im.UpdatedAtUtc
                FROM incoming.GameMetadata im JOIN incoming.Games incomingGame ON incomingGame.Id=im.GameId
                JOIN main.Games localGame ON localGame.StableId=incomingGame.StableId OR EXISTS(
                    SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies lc ON lc.Store=ic.Store AND lc.ExternalId=ic.ExternalId
                        AND lc.ProviderNamespace IS ic.ProviderNamespace AND lc.CatalogItemId IS ic.CatalogItemId
                    WHERE ic.GameId=incomingGame.Id AND lc.GameId=localGame.Id);
                """;
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }

        foreach (var row in rows)
        {
            var changes = 0;
            await using (var ensure = connection.CreateCommand())
            {
                ensure.Transaction = tx;
                ensure.CommandText = "INSERT OR IGNORE INTO main.GameMetadata(GameId,Revision,AssociatedProvider,AssociatedExternalId,AssociationApprovedAtUtc,UpdatedAtUtc) VALUES($game,$revision,$provider,$external,$approved,$updated);";
                ensure.Parameters.AddWithValue("$game", row.LocalGameId); ensure.Parameters.AddWithValue("$revision", row.Revision);
                ensure.Parameters.AddWithValue("$provider", (object?)row.Provider ?? DBNull.Value); ensure.Parameters.AddWithValue("$external", (object?)row.ExternalId ?? DBNull.Value);
                ensure.Parameters.AddWithValue("$approved", (object?)row.Approved ?? DBNull.Value); ensure.Parameters.AddWithValue("$updated", row.Updated ?? DateTimeOffset.UtcNow.ToString("O"));
                await ensure.ExecuteNonQueryAsync(ct);
            }
            await using (var fields = connection.CreateCommand())
            {
                fields.Transaction = tx;
                fields.CommandText = """
                    INSERT INTO main.GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                    SELECT $local,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride FROM incoming.GameMetadataFields WHERE GameId=$incoming
                    ON CONFLICT(GameId,Field) DO UPDATE SET Value=excluded.Value,Source=excluded.Source,ProviderId=excluded.ProviderId,
                        ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=excluded.IsManualOverride
                    WHERE GameMetadataFields.IsManualOverride=0 AND (excluded.IsManualOverride=1 OR (GameMetadataFields.Value IS NULL AND excluded.Value IS NOT NULL));
                    """;
                fields.Parameters.AddWithValue("$local", row.LocalGameId); fields.Parameters.AddWithValue("$incoming", row.IncomingGameId);
                changes += await fields.ExecuteNonQueryAsync(ct);
            }
            await using (var media = connection.CreateCommand())
            {
                media.Transaction = tx;
                media.CommandText = """
                    INSERT INTO main.GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim)
                    SELECT $local,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim FROM incoming.GameMetadataMedia WHERE GameId=$incoming
                    ON CONFLICT(GameId,Role) DO UPDATE SET LocalPath=excluded.LocalPath,Source=excluded.Source,ProviderUrl=excluded.ProviderUrl,
                        IsManual=excluded.IsManual,UpdatedAtUtc=excluded.UpdatedAtUtc,FocusX=excluded.FocusX,FocusY=excluded.FocusY,
                        Zoom=excluded.Zoom,Scrim=excluded.Scrim
                    WHERE GameMetadataMedia.IsManual=0 AND excluded.IsManual=1;
                    """;
                media.Parameters.AddWithValue("$local", row.LocalGameId); media.Parameters.AddWithValue("$incoming", row.IncomingGameId);
                changes += await media.ExecuteNonQueryAsync(ct);
            }
            await using (var association = connection.CreateCommand())
            {
                association.Transaction = tx;
                association.CommandText = """
                    UPDATE main.GameMetadata SET AssociatedProvider=$provider,AssociatedExternalId=$external,AssociationApprovedAtUtc=$approved
                    WHERE GameId=$local AND AssociatedProvider IS NULL AND $provider IS NOT NULL;
                    """;
                association.Parameters.AddWithValue("$provider", (object?)row.Provider ?? DBNull.Value);
                association.Parameters.AddWithValue("$external", (object?)row.ExternalId ?? DBNull.Value);
                association.Parameters.AddWithValue("$approved", (object?)row.Approved ?? DBNull.Value);
                association.Parameters.AddWithValue("$local", row.LocalGameId);
                changes += await association.ExecuteNonQueryAsync(ct);
            }
            if (changes > 0)
            {
                await using var revision = connection.CreateCommand(); revision.Transaction = tx;
                revision.CommandText = "UPDATE main.GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$game;";
                revision.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O")); revision.Parameters.AddWithValue("$game", row.LocalGameId);
                await revision.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static async Task SetNewMetadataLibraryIdentityAsync(string database, CancellationToken ct)
    {
        await using var connection = await OpenDatabaseAsync(database, ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Preferences(Key,Value) VALUES('metadata.libraryIdentity',$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
        command.Parameters.AddWithValue("$value", Guid.NewGuid().ToString("N"));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task MergeCollectionsAndCopiesAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await using (var collections = connection.CreateCommand())
        {
            collections.Transaction = tx;
            collections.CommandText = "INSERT INTO main.Collections(Name,StableId) SELECT i.Name,i.StableId FROM incoming.Collections i WHERE NOT EXISTS(SELECT 1 FROM main.Collections d WHERE d.StableId=i.StableId OR d.Name=i.Name COLLATE NOCASE);";
            await collections.ExecuteNonQueryAsync(ct);
        }
        var columns = await GetTableColumnsAsync(connection, "GameCopies", ct);
        var names = columns.Where(column => column != "Id").ToArray();
        var projection = names.Select(column => column switch
        {
            "GameId" => "(SELECT d.Id FROM main.Games d JOIN incoming.Games g ON g.StableId=d.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies c ON c.Store=ic.Store AND c.ExternalId=ic.ExternalId AND c.ProviderNamespace IS ic.ProviderNamespace AND c.CatalogItemId IS ic.CatalogItemId WHERE ic.GameId=g.Id AND c.GameId=d.Id) WHERE g.Id=i.GameId LIMIT 1) AS GameId",
            _ => "i.[" + column + "]"
        });
        var notExists = "NOT EXISTS(SELECT 1 FROM main.GameCopies d WHERE d.StableId=i.StableId OR (d.Store=i.Store AND d.ExternalId=i.ExternalId AND d.ProviderNamespace IS i.ProviderNamespace AND d.CatalogItemId IS i.CatalogItemId))";
        await using (var copies = connection.CreateCommand())
        {
            copies.Transaction = tx;
            copies.CommandText = $"INSERT OR IGNORE INTO main.GameCopies({string.Join(',', names.Select(name => "[" + name + "]"))}) SELECT {string.Join(',', projection)} FROM incoming.GameCopies i WHERE {notExists} AND EXISTS(SELECT 1 FROM main.Games d JOIN incoming.Games g ON g.StableId=d.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies ic JOIN main.GameCopies c ON c.Store=ic.Store AND c.ExternalId=ic.ExternalId AND c.ProviderNamespace IS ic.ProviderNamespace AND c.CatalogItemId IS ic.CatalogItemId WHERE ic.GameId=g.Id AND c.GameId=d.Id) WHERE g.Id=i.GameId);";
            await copies.ExecuteNonQueryAsync(ct);
        }
        await using (var times = connection.CreateCommand())
        {
            times.Transaction = tx;
            times.CommandText = """
                CREATE TEMP TABLE IncomingActivePlaytime AS
                SELECT c.StableId,c.Store,c.ExternalId,c.ProviderNamespace,c.CatalogItemId,c.PlaytimeSeconds,
                       c.PlaytimeState,c.PlaytimeObservedAtUtc,c.LastPlayedAtUtc,c.LastSyncedAtUtc
                FROM incoming.GameCopies c
                JOIN incoming.GameCopyOwnership o ON o.GameCopyId=c.Id
                JOIN incoming.ProviderAccounts ia ON ia.Id=o.AccountId
                JOIN main.ProviderAccounts da ON da.Provider=ia.Provider AND da.ExternalAccountId=ia.ExternalAccountId AND da.IsActive=1
                WHERE c.PlaytimeSeconds IS NOT NULL AND c.PlaytimeState IN ('Available','Stale');
                UPDATE main.GameCopies AS d SET
                    PlaytimeSeconds=(SELECT i.PlaytimeSeconds FROM temp.IncomingActivePlaytime i
                        WHERE i.StableId=d.StableId OR (i.Store=d.Store AND i.ExternalId=d.ExternalId AND i.ProviderNamespace IS d.ProviderNamespace AND i.CatalogItemId IS d.CatalogItemId)
                        ORDER BY i.PlaytimeObservedAtUtc DESC,i.LastSyncedAtUtc DESC LIMIT 1),
                    PlaytimeState=(SELECT i.PlaytimeState FROM temp.IncomingActivePlaytime i
                        WHERE i.StableId=d.StableId OR (i.Store=d.Store AND i.ExternalId=d.ExternalId AND i.ProviderNamespace IS d.ProviderNamespace AND i.CatalogItemId IS d.CatalogItemId)
                        ORDER BY i.PlaytimeObservedAtUtc DESC,i.LastSyncedAtUtc DESC LIMIT 1),
                    PlaytimeObservedAtUtc=(SELECT i.PlaytimeObservedAtUtc FROM temp.IncomingActivePlaytime i
                        WHERE i.StableId=d.StableId OR (i.Store=d.Store AND i.ExternalId=d.ExternalId AND i.ProviderNamespace IS d.ProviderNamespace AND i.CatalogItemId IS d.CatalogItemId)
                        ORDER BY i.PlaytimeObservedAtUtc DESC,i.LastSyncedAtUtc DESC LIMIT 1),
                    LastPlayedAtUtc=(SELECT i.LastPlayedAtUtc FROM temp.IncomingActivePlaytime i
                        WHERE i.StableId=d.StableId OR (i.Store=d.Store AND i.ExternalId=d.ExternalId AND i.ProviderNamespace IS d.ProviderNamespace AND i.CatalogItemId IS d.CatalogItemId)
                        ORDER BY i.PlaytimeObservedAtUtc DESC,i.LastSyncedAtUtc DESC LIMIT 1),
                    LastSyncedAtUtc=(SELECT i.LastSyncedAtUtc FROM temp.IncomingActivePlaytime i
                        WHERE i.StableId=d.StableId OR (i.Store=d.Store AND i.ExternalId=d.ExternalId AND i.ProviderNamespace IS d.ProviderNamespace AND i.CatalogItemId IS d.CatalogItemId)
                        ORDER BY i.PlaytimeObservedAtUtc DESC,i.LastSyncedAtUtc DESC LIMIT 1)
                WHERE EXISTS(SELECT 1 FROM temp.IncomingActivePlaytime i
                    WHERE (i.StableId=d.StableId OR (i.Store=d.Store AND i.ExternalId=d.ExternalId AND i.ProviderNamespace IS d.ProviderNamespace AND i.CatalogItemId IS d.CatalogItemId))
                      AND (d.PlaytimeObservedAtUtc IS NULL OR i.PlaytimeObservedAtUtc>d.PlaytimeObservedAtUtc));
                DROP TABLE temp.IncomingActivePlaytime;
                """;
            await times.ExecuteNonQueryAsync(ct);
        }
        await using (var links = connection.CreateCommand())
        {
            links.Transaction = tx;
            links.CommandText = "INSERT OR IGNORE INTO main.GameCollections(GameId,CollectionId) SELECT d.Id,c.Id FROM incoming.GameCollections link JOIN incoming.Games ig ON ig.Id=link.GameId JOIN main.Games d ON d.StableId=ig.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies mc ON mc.Store=i.Store AND mc.ExternalId=i.ExternalId AND mc.ProviderNamespace IS i.ProviderNamespace AND mc.CatalogItemId IS i.CatalogItemId WHERE i.GameId=ig.Id AND mc.GameId=d.Id) JOIN incoming.Collections ic ON ic.Id=link.CollectionId JOIN main.Collections c ON c.Name=ic.Name COLLATE NOCASE;";
            await links.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task MergeSessionsAndLegacyAchievementsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await using (var sessions = connection.CreateCommand())
        {
            sessions.Transaction = tx;
            sessions.CommandText = """
                INSERT OR IGNORE INTO main.PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State,StableId)
                SELECT g.Id,(SELECT d.Id FROM main.GameCopies d WHERE d.StableId=c.StableId OR (d.Store=c.Store AND d.ExternalId=c.ExternalId AND d.ProviderNamespace IS c.ProviderNamespace AND d.CatalogItemId IS c.CatalogItemId) LIMIT 1),s.StartedAtUtc,s.EndedAtUtc,s.DurationSeconds,CASE WHEN s.State='Running' THEN 'Interrupted' ELSE s.State END,s.StableId
                FROM incoming.PlaySessions s JOIN incoming.Games ig ON ig.Id=s.GameId JOIN main.Games g ON g.StableId=ig.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies linked JOIN main.GameCopies local ON local.Store=linked.Store AND local.ExternalId=linked.ExternalId AND local.ProviderNamespace IS linked.ProviderNamespace AND local.CatalogItemId IS linked.CatalogItemId WHERE linked.GameId=ig.Id AND local.GameId=g.Id)
                LEFT JOIN incoming.GameCopies c ON c.Id=s.GameCopyId;
                """;
            await sessions.ExecuteNonQueryAsync(ct);
        }
        await using var achievements = connection.CreateCommand(); achievements.Transaction = tx;
        achievements.CommandText = "INSERT OR IGNORE INTO main.GameAchievements(GameCopyId,ExternalId,Name,Description,IconUrl,IsUnlocked,UnlockedAtUtc,IsSecret) SELECT d.Id,a.ExternalId,a.Name,a.Description,a.IconUrl,a.IsUnlocked,a.UnlockedAtUtc,a.IsSecret FROM incoming.GameAchievements a JOIN incoming.GameCopies c ON c.Id=a.GameCopyId JOIN main.GameCopies d ON d.StableId=c.StableId OR (d.Store=c.Store AND d.ExternalId=c.ExternalId AND d.ProviderNamespace IS c.ProviderNamespace AND d.CatalogItemId IS c.CatalogItemId);";
        await achievements.ExecuteNonQueryAsync(ct);
    }

    private static async Task MergeProviderAchievementsAsync(SqliteConnection connection, SqliteTransaction tx, CancellationToken ct)
    {
        await using (var accounts = connection.CreateCommand())
        {
            accounts.Transaction = tx; accounts.CommandText = "INSERT OR IGNORE INTO main.ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive,LastSuccessfulSyncUtc) SELECT Provider,ExternalAccountId,DisplayName,0,LastSuccessfulSyncUtc FROM incoming.ProviderAccounts;";
            await accounts.ExecuteNonQueryAsync(ct);
        }
        await using (var ownership = connection.CreateCommand())
        {
            ownership.Transaction = tx;
                ownership.CommandText = """
                INSERT INTO main.GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId,PlaytimeSeconds,PlaytimeObservedAtUtc,LastPlayedAtUtc)
                SELECT a.Id,d.Id,o.IsPresent,o.LastSeenAtUtc,o.LastCompleteSyncId,o.PlaytimeSeconds,o.PlaytimeObservedAtUtc,o.LastPlayedAtUtc FROM incoming.GameCopyOwnership o
                JOIN incoming.ProviderAccounts ia ON ia.Id=o.AccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.GameCopies ic ON ic.Id=o.GameCopyId JOIN main.GameCopies d ON d.StableId=ic.StableId OR (d.Store=ic.Store AND d.ExternalId=ic.ExternalId AND d.ProviderNamespace IS ic.ProviderNamespace AND d.CatalogItemId IS ic.CatalogItemId)
                WHERE 1=1
                ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET
                    IsPresent=CASE WHEN excluded.LastSeenAtUtc IS NOT NULL AND (GameCopyOwnership.LastSeenAtUtc IS NULL OR excluded.LastSeenAtUtc>GameCopyOwnership.LastSeenAtUtc) THEN excluded.IsPresent ELSE GameCopyOwnership.IsPresent END,
                    LastSeenAtUtc=CASE WHEN excluded.LastSeenAtUtc IS NOT NULL AND (GameCopyOwnership.LastSeenAtUtc IS NULL OR excluded.LastSeenAtUtc>GameCopyOwnership.LastSeenAtUtc) THEN excluded.LastSeenAtUtc ELSE GameCopyOwnership.LastSeenAtUtc END,
                    LastCompleteSyncId=CASE WHEN excluded.LastSeenAtUtc IS NOT NULL AND (GameCopyOwnership.LastSeenAtUtc IS NULL OR excluded.LastSeenAtUtc>GameCopyOwnership.LastSeenAtUtc) THEN excluded.LastCompleteSyncId ELSE GameCopyOwnership.LastCompleteSyncId END,
                    PlaytimeSeconds=CASE WHEN excluded.PlaytimeObservedAtUtc IS NOT NULL AND (GameCopyOwnership.PlaytimeObservedAtUtc IS NULL OR excluded.PlaytimeObservedAtUtc>GameCopyOwnership.PlaytimeObservedAtUtc) THEN excluded.PlaytimeSeconds ELSE GameCopyOwnership.PlaytimeSeconds END,
                    PlaytimeObservedAtUtc=CASE WHEN excluded.PlaytimeObservedAtUtc IS NOT NULL AND (GameCopyOwnership.PlaytimeObservedAtUtc IS NULL OR excluded.PlaytimeObservedAtUtc>GameCopyOwnership.PlaytimeObservedAtUtc) THEN excluded.PlaytimeObservedAtUtc ELSE GameCopyOwnership.PlaytimeObservedAtUtc END,
                    LastPlayedAtUtc=CASE WHEN excluded.PlaytimeObservedAtUtc IS NOT NULL AND (GameCopyOwnership.PlaytimeObservedAtUtc IS NULL OR excluded.PlaytimeObservedAtUtc>GameCopyOwnership.PlaytimeObservedAtUtc) THEN excluded.LastPlayedAtUtc ELSE GameCopyOwnership.LastPlayedAtUtc END;
                """;
            await ownership.ExecuteNonQueryAsync(ct);
        }
        await using (var catalogs = connection.CreateCommand())
        {
            catalogs.Transaction = tx; catalogs.CommandText = "INSERT OR IGNORE INTO main.AchievementCatalogs(Provider,ScopeId,Locale,CatalogState,CatalogObservedAtUtc,UniqueDefinitionCount) SELECT Provider,ScopeId,Locale,CatalogState,CatalogObservedAtUtc,UniqueDefinitionCount FROM incoming.AchievementCatalogs;";
            await catalogs.ExecuteNonQueryAsync(ct);
        }
        await using (var definitions = connection.CreateCommand())
        {
            definitions.Transaction = tx;
            definitions.CommandText = """
                INSERT OR IGNORE INTO main.AchievementDefinitions(CatalogId,ExternalId,SetId,LockedName,UnlockedName,LockedDescription,UnlockedDescription,LockedIconUrl,UnlockedIconUrl,IsSecret,IsBase,ExperiencePoints,Tier,RarityPercent,IsActive)
                SELECT d.Id,i.ExternalId,i.SetId,i.LockedName,i.UnlockedName,i.LockedDescription,i.UnlockedDescription,i.LockedIconUrl,i.UnlockedIconUrl,i.IsSecret,i.IsBase,i.ExperiencePoints,i.Tier,i.RarityPercent,i.IsActive
                FROM incoming.AchievementDefinitions i JOIN incoming.AchievementCatalogs ic ON ic.Id=i.CatalogId JOIN main.AchievementCatalogs d ON d.Provider=ic.Provider AND d.ScopeId=ic.ScopeId;
                """;
            await definitions.ExecuteNonQueryAsync(ct);
        }
        await using (var links = connection.CreateCommand())
        {
            links.Transaction = tx;
            links.CommandText = "INSERT OR IGNORE INTO main.AchievementCatalogCopies(GameCopyId,CatalogId) SELECT d.Id,c.Id FROM incoming.AchievementCatalogCopies l JOIN incoming.GameCopies ic ON ic.Id=l.GameCopyId JOIN main.GameCopies d ON d.StableId=ic.StableId OR (d.Store=ic.Store AND d.ExternalId=ic.ExternalId AND d.ProviderNamespace IS ic.ProviderNamespace AND d.CatalogItemId IS ic.CatalogItemId) JOIN incoming.AchievementCatalogs ix ON ix.Id=l.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ix.Provider AND c.ScopeId=ix.ScopeId;";
            await links.ExecuteNonQueryAsync(ct);
        }
        await using (var states = connection.CreateCommand())
        {
            states.Transaction = tx;
            states.CommandText = """
                INSERT INTO main.AchievementSyncStates(ProviderAccountId,CatalogId,CatalogReadState,ProgressReadState,LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory)
                SELECT a.Id,c.Id,s.CatalogReadState,s.ProgressReadState,s.LastCatalogSuccessUtc,s.LastProgressSuccessUtc,s.LastAttemptUtc,s.LastErrorCategory
                FROM incoming.AchievementSyncStates s JOIN incoming.ProviderAccounts ia ON ia.Id=s.ProviderAccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.AchievementCatalogs ic ON ic.Id=s.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId WHERE s.ProgressReadState='Current'
                ON CONFLICT(ProviderAccountId,CatalogId) DO UPDATE SET CatalogReadState=excluded.CatalogReadState,ProgressReadState=excluded.ProgressReadState,LastCatalogSuccessUtc=excluded.LastCatalogSuccessUtc,LastProgressSuccessUtc=excluded.LastProgressSuccessUtc,LastAttemptUtc=excluded.LastAttemptUtc,LastErrorCategory=excluded.LastErrorCategory
                WHERE excluded.LastProgressSuccessUtc IS NOT NULL AND (AchievementSyncStates.LastProgressSuccessUtc IS NULL OR excluded.LastProgressSuccessUtc>AchievementSyncStates.LastProgressSuccessUtc);
                """;
            await states.ExecuteNonQueryAsync(ct);
        }
        await using (var playerStates = connection.CreateCommand())
        {
            playerStates.Transaction = tx;
            playerStates.CommandText = """
                INSERT INTO main.AchievementPlayerStates(ProviderAccountId,DefinitionId,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc)
                SELECT a.Id,d.Id,s.State,s.Progress,s.ProgressTarget,s.UnlockedAtUtc,s.ObservedAtUtc FROM incoming.AchievementPlayerStates s
                JOIN incoming.ProviderAccounts ia ON ia.Id=s.ProviderAccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.AchievementDefinitions id ON id.Id=s.DefinitionId JOIN incoming.AchievementCatalogs ic ON ic.Id=id.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId
                JOIN main.AchievementDefinitions d ON d.CatalogId=c.Id AND d.SetId=id.SetId AND d.ExternalId=id.ExternalId
                JOIN incoming.AchievementSyncStates sourceState ON sourceState.ProviderAccountId=s.ProviderAccountId AND sourceState.CatalogId=id.CatalogId AND sourceState.ProgressReadState='Current' WHERE 1=1
                ON CONFLICT(ProviderAccountId,DefinitionId) DO UPDATE SET State=excluded.State,Progress=excluded.Progress,ProgressTarget=excluded.ProgressTarget,UnlockedAtUtc=excluded.UnlockedAtUtc,ObservedAtUtc=excluded.ObservedAtUtc WHERE excluded.ObservedAtUtc>AchievementPlayerStates.ObservedAtUtc;
                """;
            await playerStates.ExecuteNonQueryAsync(ct);
        }
        await using var awards = connection.CreateCommand(); awards.Transaction = tx;
        awards.CommandText = """
            INSERT INTO main.AchievementPlayerAwards(ProviderAccountId,CatalogId,SetId,AwardType,UnlockedAtUtc,ObservedAtUtc)
            SELECT a.Id,c.Id,s.SetId,s.AwardType,s.UnlockedAtUtc,s.ObservedAtUtc FROM incoming.AchievementPlayerAwards s
            JOIN incoming.ProviderAccounts ia ON ia.Id=s.ProviderAccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
            JOIN incoming.AchievementCatalogs ic ON ic.Id=s.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId
            JOIN incoming.AchievementSyncStates sourceState ON sourceState.ProviderAccountId=s.ProviderAccountId AND sourceState.CatalogId=s.CatalogId AND sourceState.ProgressReadState='Current' WHERE 1=1
            ON CONFLICT(ProviderAccountId,CatalogId,SetId,AwardType) DO UPDATE SET UnlockedAtUtc=excluded.UnlockedAtUtc,ObservedAtUtc=excluded.ObservedAtUtc WHERE excluded.ObservedAtUtc>AchievementPlayerAwards.ObservedAtUtc;
            """;
        await awards.ExecuteNonQueryAsync(ct);
    }

    private static IEnumerable<string> SplitTags(string value) => value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(item => item.Length > 0);
    private static async Task<string[]> GetTableColumnsAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.CommandText = $"PRAGMA main.table_info([{table}]);";
        var result = new List<string>(); await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetString(1)); return result.ToArray();
    }
    private static async Task<bool> HasRunningSessionsAsync(string database, CancellationToken ct)
    {
        await using var connection = await OpenDatabaseAsync(database, ct); await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE State='Running');"; return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 0;
    }
    private static async Task<int> CountAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.CommandText = $"SELECT COUNT(*) FROM [{table}];"; return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }
    private static async Task<int> ScalarIntAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql; return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }
    private static async Task<SqliteConnection> OpenDatabaseAsync(string path, CancellationToken ct, bool create = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite, ForeignKeys = true, Pooling = false }.ToString());
        await connection.OpenAsync(ct); return connection;
    }
    private static async Task SnapshotDatabaseAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        await using var source = await OpenDatabaseAsync(sourcePath, ct); await using var destination = await OpenDatabaseAsync(destinationPath, ct, create: true); source.BackupDatabase(destination);
    }
    private static async Task ValidateDatabaseAsync(string path, CancellationToken ct)
    {
        await using var connection = await OpenDatabaseAsync(path, ct);
        await using var integrity = connection.CreateCommand(); integrity.CommandText = "PRAGMA integrity_check;";
        if (!string.Equals(Convert.ToString(await integrity.ExecuteScalarAsync(ct)), "ok", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("La base de datos de la copia no supera la verificación de integridad.");
        await using var foreign = connection.CreateCommand(); foreign.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await foreign.ExecuteReaderAsync(ct); if (await reader.ReadAsync(ct)) throw new InvalidDataException("La copia contiene relaciones de datos no válidas.");
    }
    private static async Task SwapDatabaseAsync(string staged, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await CheckpointAndCloseAsync(destination, ct);
        await CheckpointAndCloseAsync(staged, ct);
        var rollback = destination + ".before-restore"; if (File.Exists(rollback)) File.Delete(rollback);
        if (File.Exists(destination)) File.Move(destination, rollback, overwrite: true);
        try { File.Move(staged, destination); }
        catch { if (File.Exists(rollback)) File.Move(rollback, destination, overwrite: true); throw; }
    }
    private static async Task RollbackDatabaseSwapAsync(string destination, string stagingRoot, CancellationToken ct)
    {
        await Task.Yield(); SqliteConnection.ClearAllPools(); DeleteSqliteSidecars(destination); var rollback = destination + ".before-restore";
        if (File.Exists(destination)) File.Delete(destination);
        if (File.Exists(rollback)) File.Move(rollback, destination, overwrite: true);
    }
    private static async Task CheckpointAndCloseAsync(string database, CancellationToken ct)
    {
        if (!File.Exists(database)) return;
        SqliteConnection.ClearAllPools();
        await using (var connection = await OpenDatabaseAsync(database, ct))
        {
            await using var checkpoint = connection.CreateCommand(); checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);"; await checkpoint.ExecuteNonQueryAsync(ct);
            await using var journal = connection.CreateCommand(); journal.CommandText = "PRAGMA journal_mode=DELETE;"; await journal.ExecuteScalarAsync(ct);
        }
        SqliteConnection.ClearAllPools();
        DeleteSqliteSidecars(database);
    }
    private static void DeleteSqliteSidecars(string database)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = database + suffix;
            if (File.Exists(sidecar)) File.Delete(sidecar);
        }
    }
    private static bool IsSafeArchivePath(string path) => !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Contains('\\') && !path.Contains(':')
        && path.Split('/').All(part => part is not ("" or "." or "..")) && (path == "manifest.json" || path == "database/library.db" || path.StartsWith("covers/", StringComparison.Ordinal) || path.StartsWith("metadata/", StringComparison.Ordinal) || path == ProfileAvatarRelativePath);
    private static bool IsValidSha256(string value) => value.Length == 64 && value.All(character => char.IsAsciiHexDigit(character));
    private static bool IsSymbolicLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;
    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
    private static async Task<string> HashEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = entry.Open(); return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
    private static string GetAppVersion() => typeof(LibraryBackupService).Assembly.GetName().Version?.ToString() ?? "unknown";
    private static void TryDeleteDirectory(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
}
