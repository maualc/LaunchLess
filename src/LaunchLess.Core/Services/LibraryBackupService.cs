using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Data.Sqlite;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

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
    private const long MaxMetadataImageBytes = 20L * 1024 * 1024;
    private const long MaxProfileAvatarLength = 20L * 1024 * 1024;
    private const string ProfileAvatarPreference = "profile.avatarPath";
    private const string ProfileAvatarRelativePath = "profile/avatar.png";
    private const int MaxEntries = 10_000;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private string DataRoot => Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!;
    private sealed record AvatarRestoreCheckpoint(string DestinationPath, string? BackupPath, bool Existed);

    public async Task ExportAsync(string destinationPath, CancellationToken ct = default)
    {
        var target = Path.GetFullPath(destinationPath);
        if (!target.EndsWith(".llbackup", StringComparison.OrdinalIgnoreCase)) target += ".llbackup";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = Path.Combine(Path.GetTempPath(), "LaunchLess", Guid.NewGuid().ToString("N"));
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
            var profileAvatars = await PrepareExportProfileAvatarsAsync(database, ct);
            files.AddRange(profileAvatars);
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
        var temp = Path.Combine(Path.GetTempPath(), "LaunchLess", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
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
        if (await HasRunningSessionsAsync(store.DatabasePath, ct)) throw new InvalidOperationException("Cierra los juegos controlados por LaunchLess antes de restaurar una copia completa.");
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        var manifest = validated.Manifest;
        var backupDirectory = Path.Combine(DataRoot, "Backups"); Directory.CreateDirectory(backupDirectory);
        var autoBackup = Path.Combine(backupDirectory, $"before-restore-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.llbackup");
        await ExportAsync(autoBackup, ct);
        var stagingRoot = Path.Combine(DataRoot, ".restore-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stagingRoot);
        var owner = await GetOwnerProfileAsync(ct);
        var createdMediaFiles = new List<string>();
        try
        {
            var stagedDatabase = Path.Combine(stagingRoot, "library.db");
            await ExtractDatabaseAsync(archive, stagedDatabase, ct);
            await new LibraryStore(stagedDatabase).InitializeAsync(ct);
            await RewriteBackupCoversAsync(archive, stagedDatabase, stagingRoot, createdMediaFiles, ct);
            // A profile's library takes the copy as its own data; its name and picture stay those of the profile list.
            IReadOnlyList<string> restoredAvatarPaths = owner is null ? await PrepareRestoreProfileAvatarAsync(archive, stagedDatabase, stagingRoot, ct) : [];
            await RemoveSecretsAndDisconnectAsync(stagedDatabase, ct);
            await CopyMachinePreferencesAsync(store.DatabasePath, stagedDatabase, ct);
            await CopyMachineSaveConfigurationAsync(store.DatabasePath, stagedDatabase, ct);
            await SetNewMetadataLibraryIdentityAsync(stagedDatabase, ct);
            if (owner is not null) await ProfileDirectory.BindDatabaseAsync(stagedDatabase, owner, adoptExistingProfile: true, ct);
            await ValidateDatabaseAsync(stagedDatabase, ct);
            IReadOnlySet<string> previousAvatarPaths = owner is null ? await GetProfileAvatarRelativePathsAsync(store.DatabasePath, ct) : new HashSet<string>();
            var avatarCheckpoints = new List<AvatarRestoreCheckpoint>();
            await SwapDatabaseAsync(stagedDatabase, store.DatabasePath, ct);
            try
            {
                InstallRestoredProfileAvatars(stagingRoot, restoredAvatarPaths, avatarCheckpoints);
                await new LibraryStore(store.DatabasePath).InitializeAsync(ct);
                await ValidateDatabaseAsync(store.DatabasePath, ct);
                store.MarkLibraryChanged();
                var rollback = store.DatabasePath + ".before-restore";
                if (File.Exists(rollback)) File.Delete(rollback);
                if (owner is null) RemoveUnreferencedProfileAvatars(previousAvatarPaths, restoredAvatarPaths);
            }
            catch
            {
                await RollbackDatabaseSwapAsync(store.DatabasePath, stagingRoot, ct);
                RestoreProfileAvatarFiles(avatarCheckpoints);
                throw;
            }
        }
        catch
        {
            RemoveCreatedMediaFiles(createdMediaFiles);
            throw;
        }
        finally { TryDeleteDirectory(stagingRoot); }
    }

    public async Task RestoreMergeAsync(string path, CancellationToken ct = default)
    {
        if (await HasRunningSessionsAsync(store.DatabasePath, ct)) throw new InvalidOperationException("Cierra los juegos controlados por LaunchLess antes de combinar una copia.");
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        var backupDirectory = Path.Combine(DataRoot, "Backups"); Directory.CreateDirectory(backupDirectory);
        await ExportAsync(Path.Combine(backupDirectory, $"before-merge-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.llbackup"), ct);
        var stagingRoot = Path.Combine(DataRoot, ".merge-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(stagingRoot);
        var createdMediaFiles = new List<string>();
        try
        {
            var incomingDatabase = Path.Combine(stagingRoot, "incoming.db");
            await ExtractDatabaseAsync(archive, incomingDatabase, ct);
            await new LibraryStore(incomingDatabase).InitializeAsync(ct);
            await RewriteBackupCoversAsync(archive, incomingDatabase, stagingRoot, createdMediaFiles, ct);
            var owner = await GetOwnerProfileAsync(ct);
            IReadOnlyList<string> restoredAvatarPaths = owner is null ? await PrepareRestoreProfileAvatarAsync(archive, incomingDatabase, stagingRoot, ct) : [];
            await RemoveSecretsAndDisconnectAsync(incomingDatabase, ct);
            var avatarCheckpoints = new List<AvatarRestoreCheckpoint>();
            InstallMissingRestoredProfileAvatars(stagingRoot, restoredAvatarPaths, avatarCheckpoints);
            try
            {
                await MergeDatabaseAsync(store.DatabasePath, incomingDatabase, validated.Manifest.SchemaVersion < 24, ct, singleProfile: owner is not null);
                if (owner is not null) await ProfileDirectory.BindDatabaseAsync(store.DatabasePath, owner, adoptExistingProfile: false, ct);
                await ValidateDatabaseAsync(store.DatabasePath, ct);
                store.MarkLibraryChanged();
            }
            catch
            {
                RestoreProfileAvatarFiles(avatarCheckpoints);
                throw;
            }
        }
        catch
        {
            RemoveCreatedMediaFiles(createdMediaFiles);
            throw;
        }
        finally { TryDeleteDirectory(stagingRoot); }
    }

    public async Task<BackupMergePreview> InspectMergeAsync(string path, CancellationToken ct = default)
    {
        var validated = await ValidateArchiveAsync(path, ct); await using var archiveStream = validated.Stream; using var archive = validated.Archive;
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tempRoot);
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
                DELETE FROM GameSaveTargets; DELETE FROM GameSaveSettings; DELETE FROM GameCloudSaveConfigs; DELETE FROM GameCloudSaveHistory;
                UPDATE PluginStates SET IsEnabled=0,HealthState='Disabled',GrantedPermissionsJson='{}',ConsecutiveFailures=0,LastError=NULL;
                DELETE FROM PluginSettings WHERE lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE '%password%';
                UPDATE GameLaunchTools SET IsEnabled=0;
                DELETE FROM GameLaunchOverrides;
                DELETE FROM Preferences WHERE lower(Key) LIKE '%protected%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%credential%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE 'media.policy.%' OR lower(Key) IN ('steam.id','steam.libraryauth.method','sync.paused','startup.enabled','startup.tray','epic.bootstrap.imported','metadata.igdb.clientid','metadata.libraryidentity','media.storageroot','media.storageroots','controller.monitor','controller.startup','controller.labels','controller.swap','ui.language');
                UPDATE GameCopies SET CoverCachePath=NULL,BackgroundCachePath=NULL,InstallState=CASE WHEN Store='Epic' THEN 'Unknown' ELSE InstallState END;
                DELETE FROM GameMetadataBatchUndo;
                DELETE FROM GameMetadataMedia WHERE IsManual=0 AND PinnedProvider IS NULL AND Source<>'Manual';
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
            query.CommandText = "SELECT GameId,LocalPath FROM GameMetadataMedia;";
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

    private async Task<IReadOnlyList<(string ArchivePath, string LocalPath)>> PrepareExportProfileAvatarsAsync(string database, CancellationToken ct)
    {
        var profiles = new List<LocalProfileInfo>();
        await using (var connection = await OpenDatabaseAsync(database, ct))
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles WHERE AvatarPath IS NOT NULL;";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                profiles.Add(new LocalProfileInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind)));
        }
        var result = new List<(string ArchivePath, string LocalPath)>();
        foreach (var profile in profiles)
        {
            var archivePath = LocalProfileAvatarStorage.ResolveRelativePath(profile);
            var source = archivePath is null ? null : LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile);
            if (archivePath is null || source is null || !File.Exists(source)
                || new FileInfo(source).Length is <= 0 or > MaxProfileAvatarLength)
            {
                await using var connection = await OpenDatabaseAsync(database, ct);
                await using var remove = connection.CreateCommand();
                remove.CommandText = "UPDATE LocalProfiles SET AvatarPath=NULL WHERE Id=$id; DELETE FROM ProfilePreferences WHERE ProfileId=$id AND Key=$key;";
                remove.Parameters.AddWithValue("$id", profile.Id);
                remove.Parameters.AddWithValue("$key", ProfileAvatarPreference);
                await remove.ExecuteNonQueryAsync(ct);
                continue;
            }
            var destination = Path.Combine(Path.GetDirectoryName(database)!, "profile-avatar-" + profile.Id + ".png");
            File.Copy(source, destination, overwrite: true);
            result.Add((archivePath, destination));
        }
        return result;
    }

    private async Task<IReadOnlyList<string>> PrepareRestoreProfileAvatarAsync(ZipArchive archive, string database, string stagingRoot, CancellationToken ct)
    {
        var profiles = new List<LocalProfileInfo>();
        await using (var connection = await OpenDatabaseAsync(database, ct))
        await using (var query = connection.CreateCommand())
        {
            query.CommandText = "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles WHERE AvatarPath IS NOT NULL;";
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                profiles.Add(new LocalProfileInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind)));
        }
        var restored = new List<string>();
        foreach (var profile in profiles)
        {
            var relativePath = LocalProfileAvatarStorage.ResolveRelativePath(profile);
            var entry = relativePath is null ? null : archive.GetEntry(relativePath);
            if (relativePath is null || entry is null || entry.Length is <= 0 or > MaxProfileAvatarLength)
            {
                await using var connection = await OpenDatabaseAsync(database, ct);
                await using var remove = connection.CreateCommand();
                remove.CommandText = "UPDATE LocalProfiles SET AvatarPath=NULL WHERE Id=$id; DELETE FROM ProfilePreferences WHERE ProfileId=$id AND Key=$key;";
                remove.Parameters.AddWithValue("$id", profile.Id);
                remove.Parameters.AddWithValue("$key", ProfileAvatarPreference);
                await remove.ExecuteNonQueryAsync(ct);
                continue;
            }
            var destination = Path.Combine(stagingRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await CopyArchiveEntryBoundedAsync(input, output, MaxProfileAvatarLength, ct);
            restored.Add(relativePath);
        }
        return restored;
    }

    private async Task<IReadOnlySet<string>> GetProfileAvatarRelativePathsAsync(string database, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = await OpenDatabaseAsync(database, ct);
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT Id,Name,AvatarPath,CreatedAtUtc FROM LocalProfiles WHERE AvatarPath IS NOT NULL;";
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var profile = new LocalProfileInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                DateTimeOffset.Parse(reader.GetString(3), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind));
            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is { } relative) result.Add(relative);
        }
        return result;
    }

    private void InstallRestoredProfileAvatars(string stagingRoot, IReadOnlyList<string> relativePaths,
        List<AvatarRestoreCheckpoint> checkpoints)
    {
        foreach (var relative in relativePaths)
        {
            if (!IsProfileAvatarPath(relative)) throw new InvalidDataException("La ubicación del avatar de perfil no es válida.");
            var staged = ResolveProfileAvatarPath(stagingRoot, relative);
            if (!File.Exists(staged)) throw new InvalidDataException("Falta un avatar declarado en la copia.");
            var destination = ResolveProfileAvatarPath(DataRoot, relative);
            var existed = File.Exists(destination);
            string? backup = null;
            if (existed)
            {
                backup = ResolveProfileAvatarPath(Path.Combine(stagingRoot, ".avatar-rollback"), relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(destination, backup, overwrite: true);
            }
            checkpoints.Add(new AvatarRestoreCheckpoint(destination, backup, existed));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(staged, destination, overwrite: true);
        }
    }

    private void InstallMissingRestoredProfileAvatars(string stagingRoot, IReadOnlyList<string> relativePaths,
        List<AvatarRestoreCheckpoint> checkpoints)
    {
        foreach (var relative in relativePaths)
        {
            if (!IsProfileAvatarPath(relative)) throw new InvalidDataException("La ubicación del avatar de perfil no es válida.");
            var staged = ResolveProfileAvatarPath(stagingRoot, relative);
            if (!File.Exists(staged)) throw new InvalidDataException("Falta un avatar declarado en la copia.");
            var destination = ResolveProfileAvatarPath(DataRoot, relative);
            if (File.Exists(destination)) continue;
            checkpoints.Add(new AvatarRestoreCheckpoint(destination, null, false));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(staged, destination, overwrite: false);
        }
    }

    private static void RestoreProfileAvatarFiles(IReadOnlyList<AvatarRestoreCheckpoint> checkpoints)
    {
        foreach (var checkpoint in checkpoints.Reverse())
        {
            if (checkpoint.Existed && checkpoint.BackupPath is not null && File.Exists(checkpoint.BackupPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(checkpoint.DestinationPath)!);
                File.Copy(checkpoint.BackupPath, checkpoint.DestinationPath, overwrite: true);
            }
            else if (File.Exists(checkpoint.DestinationPath)) File.Delete(checkpoint.DestinationPath);
        }
    }

    private void RemoveUnreferencedProfileAvatars(IReadOnlySet<string> oldPaths, IReadOnlyList<string> newPaths)
    {
        var keep = new HashSet<string>(newPaths, StringComparer.Ordinal);
        foreach (var relative in oldPaths)
        {
            if (keep.Contains(relative) || !IsProfileAvatarPath(relative)) continue;
            try
            {
                var path = ResolveProfileAvatarPath(DataRoot, relative);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ResolveProfileAvatarPath(string root, string relative)
    {
        if (!IsProfileAvatarPath(relative)) throw new InvalidDataException("La ubicación del avatar de perfil no es válida.");
        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("La ubicación del avatar de perfil no es válida.");
        return full;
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

    private async Task RewriteBackupCoversAsync(ZipArchive archive, string database, string tempRoot, List<string> createdMediaFiles, CancellationToken ct)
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
            createdMediaFiles.Add(finalPath);
            await using var update = db.CreateCommand(); update.CommandText = "UPDATE Games SET CoverPath=$path WHERE Id=$id;";
            update.Parameters.AddWithValue("$path", finalPath); update.Parameters.AddWithValue("$id", id); await update.ExecuteNonQueryAsync(ct);
        }
        await RewriteBackupMetadataMediaAsync(archive, database, tempRoot, createdMediaFiles, ct);
    }

    private async Task RewriteBackupMetadataMediaAsync(ZipArchive archive, string database, string tempRoot, List<string> createdMediaFiles, CancellationToken ct)
    {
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
            if (entry is null || entry.Length <= 0 || entry.Length > MaxMetadataImageBytes)
            {
                await using var remove = db.CreateCommand(); remove.CommandText = "DELETE FROM GameMetadataMedia WHERE GameId=$game AND Role=$role AND LocalPath=$marker;";
                remove.Parameters.AddWithValue("$game", gameId); remove.Parameters.AddWithValue("$role", role); remove.Parameters.AddWithValue("$marker", marker);
                await remove.ExecuteNonQueryAsync(ct);
                continue;
            }
            var stagingPath = Path.Combine(tempRoot, "metadata-" + Guid.NewGuid().ToString("N") + extension);
            await using (var input = entry.Open())
            await using (var output = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await CopyArchiveEntryBoundedAsync(input, output, MaxMetadataImageBytes, ct);
            if (!Enum.TryParse<MetadataImageRole>(role, ignoreCase: false, out _))
                throw new InvalidDataException("Rol de imagen de metadatos no válido.");
            var inspected = LaunchLess.Core.Platform.SkiaImageCodecService.Shared.InspectFile(stagingPath)
                ?? throw new InvalidDataException("La imagen de metadatos no es válida.");
            var normalizedExtension = inspected.Format switch { "png" => ".png", "jpeg" => ".jpg", "bmp" => ".bmp", "gif" => ".gif", _ => throw new InvalidDataException("El formato de imagen no está permitido.") };
            string contentHash;
            await using (var staged = new FileStream(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                contentHash = Convert.ToHexString(await SHA256.HashDataAsync(staged, ct)).ToLowerInvariant();
            var finalPath = Path.Combine(metadataRoot, contentHash + normalizedExtension);
            if (!File.Exists(finalPath))
            {
                File.Move(stagingPath, finalPath, overwrite: false);
                createdMediaFiles.Add(finalPath);
            }
            else
            {
                File.Delete(stagingPath);
            }
            await using var update = db.CreateCommand();
            update.CommandText = "UPDATE GameMetadataMedia SET LocalPath=$path WHERE GameId=$game AND Role=$role AND LocalPath=$marker;";
            update.Parameters.AddWithValue("$path", finalPath); update.Parameters.AddWithValue("$game", gameId); update.Parameters.AddWithValue("$role", role); update.Parameters.AddWithValue("$marker", marker);
            await update.ExecuteNonQueryAsync(ct);
        }
    }

    private static void RemoveCreatedMediaFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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
        command.CommandText = "PRAGMA secure_delete=ON; DELETE FROM ProviderSessions; DELETE FROM DownloadEngineProfiles; DELETE FROM DownloadJobs; DELETE FROM GameSaveTargets; DELETE FROM GameSaveSettings; DELETE FROM GameCloudSaveConfigs; DELETE FROM GameCloudSaveHistory; UPDATE ProviderAccounts SET IsActive=0,ConnectionRevision=ConnectionRevision+1; UPDATE PluginStates SET IsEnabled=0,HealthState='Disabled',GrantedPermissionsJson='{}',ConsecutiveFailures=0,LastError=NULL; DELETE FROM PluginSettings WHERE lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE '%password%'; UPDATE GameLaunchTools SET IsEnabled=0; DELETE FROM GameLaunchOverrides; DELETE FROM Preferences WHERE lower(Key) LIKE '%protected%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%credential%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE 'media.policy.%' OR lower(Key) IN ('steam.id','steam.libraryauth.method','sync.paused','startup.enabled','startup.tray','epic.bootstrap.imported','metadata.igdb.clientid','metadata.libraryidentity','media.storageroot','media.storageroots','controller.monitor','controller.startup','controller.labels','controller.swap','ui.language'); UPDATE GameCopies SET CoverCachePath=NULL,BackgroundCachePath=NULL,InstallState=CASE WHEN Store='Epic' THEN 'Unknown' ELSE InstallState END; VACUUM;";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task CopyMachineSaveConfigurationAsync(string source, string target, CancellationToken ct)
    {
        if (!File.Exists(source)) return;
        var roots = new List<(string Id, string StableGameId, string Path, string Created)>();
        var settings = new List<(string StableGameId, long Automatic, long Retention)>();
        var cloudConfigs = new List<(string StableGameId, string Provider, string Slot, string LocalOverride, string TargetRoot, long Before, long After, string? LastSynced, long? LastRemoteTs, string? LastBaseHash, string LastSyncState, string LastSyncSummary)>();
        await using (var current = await OpenDatabaseAsync(source, ct))
        {
            await using (var read = current.CreateCommand())
            {
                read.CommandText = "SELECT t.Id,g.StableId,t.RootPath,t.CreatedAtUtc FROM GameSaveTargets t JOIN Games g ON g.Id=t.GameId WHERE g.StableId IS NOT NULL;";
                await using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) roots.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
            }
            await using (var readSettings = current.CreateCommand())
            {
                readSettings.CommandText = "SELECT g.StableId,s.AutoBackup,s.RetentionCount FROM GameSaveSettings s JOIN Games g ON g.Id=s.GameId WHERE g.StableId IS NOT NULL;";
                await using var settingsReader = await readSettings.ExecuteReaderAsync(ct);
                while (await settingsReader.ReadAsync(ct)) settings.Add((settingsReader.GetString(0), settingsReader.GetInt64(1), settingsReader.GetInt64(2)));
            }
            await using var readCloud = current.CreateCommand();
            readCloud.CommandText = "SELECT g.StableId,c.Provider,c.RemoteSlotName,c.LocalPathOverride,c.TargetFolderRoot,c.AutoSyncBeforeLaunch,c.AutoSyncAfterExit,c.LastSyncedAtUtc,c.LastRemoteTimestampUnix,c.LastBaseManifestHash,c.LastSyncState,c.LastSyncSummary FROM GameCloudSaveConfigs c JOIN Games g ON g.Id=c.GameId WHERE g.StableId IS NOT NULL;";
            try
            {
                await using var cloudReader = await readCloud.ExecuteReaderAsync(ct);
                while (await cloudReader.ReadAsync(ct))
                    cloudConfigs.Add((
                        cloudReader.GetString(0),
                        cloudReader.GetString(1),
                        cloudReader.GetString(2),
                        cloudReader.GetString(3),
                        cloudReader.GetString(4),
                        cloudReader.GetInt64(5),
                        cloudReader.GetInt64(6),
                        cloudReader.IsDBNull(7) ? null : cloudReader.GetString(7),
                        cloudReader.IsDBNull(8) ? null : cloudReader.GetInt64(8),
                        cloudReader.IsDBNull(9) ? null : cloudReader.GetString(9),
                        cloudReader.IsDBNull(10) ? "Idle" : cloudReader.GetString(10),
                        cloudReader.IsDBNull(11) ? "" : cloudReader.GetString(11)));
            }
            catch (SqliteException) { }
        }
        await using var restored = await OpenDatabaseAsync(target, ct);
        await using var transaction = (SqliteTransaction)await restored.BeginTransactionAsync(ct);
        foreach (var root in roots)
        {
            await using var insert = restored.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO GameSaveTargets(Id,GameId,RootPath,CreatedAtUtc) SELECT $id,Id,$path,$created FROM Games WHERE StableId=$stable;";
            insert.Parameters.AddWithValue("$id", root.Id);
            insert.Parameters.AddWithValue("$path", root.Path);
            insert.Parameters.AddWithValue("$created", root.Created);
            insert.Parameters.AddWithValue("$stable", root.StableGameId);
            await insert.ExecuteNonQueryAsync(ct);
        }
        foreach (var setting in settings)
        {
            await using var insert = restored.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR IGNORE INTO GameSaveSettings(GameId,AutoBackup,RetentionCount)
                SELECT g.Id,CASE WHEN EXISTS(SELECT 1 FROM GameSaveTargets t WHERE t.GameId=g.Id) THEN $auto ELSE 0 END,$retention
                FROM Games g WHERE g.StableId=$stable;
                """;
            insert.Parameters.AddWithValue("$auto", setting.Automatic);
            insert.Parameters.AddWithValue("$retention", setting.Retention);
            insert.Parameters.AddWithValue("$stable", setting.StableGameId);
            await insert.ExecuteNonQueryAsync(ct);
        }
        foreach (var cloud in cloudConfigs)
        {
            await using var insert = restored.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT OR IGNORE INTO GameCloudSaveConfigs(GameId,Provider,RemoteSlotName,LocalPathOverride,TargetFolderRoot,AutoSyncBeforeLaunch,AutoSyncAfterExit,LastSyncedAtUtc,LastRemoteTimestampUnix,LastBaseManifestHash,LastSyncState,LastSyncSummary)
                SELECT g.Id,$provider,$slot,$local,$target,$before,$after,$lastSynced,$lastRemoteTs,$lastBaseHash,$lastSyncState,$lastSyncSummary FROM Games g WHERE g.StableId=$stable;
                """;
            insert.Parameters.AddWithValue("$provider", cloud.Provider);
            insert.Parameters.AddWithValue("$slot", cloud.Slot);
            insert.Parameters.AddWithValue("$local", cloud.LocalOverride);
            insert.Parameters.AddWithValue("$target", cloud.TargetRoot);
            insert.Parameters.AddWithValue("$before", cloud.Before);
            insert.Parameters.AddWithValue("$after", cloud.After);
            insert.Parameters.AddWithValue("$lastSynced", (object?)cloud.LastSynced ?? DBNull.Value);
            insert.Parameters.AddWithValue("$lastRemoteTs", (object?)cloud.LastRemoteTs ?? DBNull.Value);
            insert.Parameters.AddWithValue("$lastBaseHash", (object?)cloud.LastBaseHash ?? DBNull.Value);
            insert.Parameters.AddWithValue("$lastSyncState", cloud.LastSyncState);
            insert.Parameters.AddWithValue("$lastSyncSummary", cloud.LastSyncSummary);
            insert.Parameters.AddWithValue("$stable", cloud.StableGameId);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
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

    // The profile whose library this is, when each profile has its own library (null for a standalone library).
    private async Task<LocalProfileInfo?> GetOwnerProfileAsync(CancellationToken ct) =>
        store.Profiles is { } profiles ? await profiles.GetProfileAsync(await store.GetActiveLocalProfileIdAsync(ct), ct)
            ?? throw new InvalidOperationException("El perfil ya no existe.") : null;

    private async Task MergeDatabaseAsync(string destination, string incoming, bool legacyProfileData, CancellationToken ct, bool singleProfile = false)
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
            await MergeLocalProfilesAndPersonalDataAsync(connection, (SqliteTransaction)transaction, legacyProfileData, ct, singleProfile);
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
        var rows = new List<(long Id, string StableId, string Title)>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = tx; read.CommandText = "SELECT Id,StableId,Title FROM incoming.Games;";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }
        foreach (var row in rows)
        {
            await using var current = connection.CreateCommand(); current.Transaction = tx;
            current.CommandText = """
                SELECT DISTINCT d.Id FROM main.Games d WHERE d.StableId=$stable OR EXISTS(
                  SELECT 1 FROM incoming.GameCopies i JOIN main.GameCopies c ON c.Store=i.Store AND c.ExternalId=i.ExternalId AND c.ProviderNamespace IS i.ProviderNamespace AND c.CatalogItemId IS i.CatalogItemId
                  WHERE i.GameId=$incoming AND c.GameId=d.Id);
                """;
            current.Parameters.AddWithValue("$stable", row.StableId); current.Parameters.AddWithValue("$incoming", row.Id);
            await using var reader = await current.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (await reader.ReadAsync(ct)) throw new InvalidDataException($"Las copias de «{row.Title}» corresponden a varios grupos existentes. Se canceló la combinación para evitar unirlos incorrectamente.");
                await reader.DisposeAsync();
            }
        }
        await using var insert = connection.CreateCommand(); insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO main.Games(Title,Platform,ExecutablePath,Arguments,WorkingDirectory,CoverPath,Tags,IsFavorite,IsHidden,AddedAtUtc,StableId)
            SELECT i.Title,i.Platform,i.ExecutablePath,i.Arguments,i.WorkingDirectory,i.CoverPath,'',0,0,i.AddedAtUtc,i.StableId FROM incoming.Games i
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
                if (incomingEntry is null || incomingEntry.Length <= 0 || incomingEntry.Length > MaxMetadataImageBytes) return false;
            }
            else
            {
                incomingFilePath = Path.GetFullPath(incomingPath);
                if (string.Equals(incomingFilePath, Path.GetFullPath(localPath), LaunchLess.Core.Platform.FileSystemPaths.Comparison)) return true;
            }

            var local = new FileInfo(localPath);
            var incomingLength = incomingEntry?.Length ?? new FileInfo(incomingFilePath!).Length;
            if (!local.Exists || incomingLength <= 0 || incomingLength != local.Length || incomingLength > MaxMetadataImageBytes) return false;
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
                    INSERT INTO main.GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider)
                    SELECT $local,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride,ProviderKey,PinnedProvider
                    FROM incoming.GameMetadataFields WHERE GameId=$incoming
                    ON CONFLICT(GameId,Field) DO UPDATE SET Value=excluded.Value,Source=excluded.Source,ProviderId=excluded.ProviderId,
                        ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=excluded.IsManualOverride,ProviderKey=excluded.ProviderKey,
                        PinnedProvider=excluded.PinnedProvider
                    WHERE GameMetadataFields.IsManualOverride=0 AND (excluded.IsManualOverride=1 OR (GameMetadataFields.PinnedProvider IS NULL
                        AND (excluded.PinnedProvider IS NOT NULL OR GameMetadataFields.Value IS NULL AND excluded.Value IS NOT NULL)));
                    """;
                fields.Parameters.AddWithValue("$local", row.LocalGameId); fields.Parameters.AddWithValue("$incoming", row.IncomingGameId);
                changes += await fields.ExecuteNonQueryAsync(ct);
            }
            await using (var media = connection.CreateCommand())
            {
                media.Transaction = tx;
                media.CommandText = """
                    INSERT INTO main.GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,
                        ProviderKey,ProviderId,PinnedProvider)
                    SELECT $local,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim,ProviderKey,ProviderId,PinnedProvider
                    FROM incoming.GameMetadataMedia WHERE GameId=$incoming
                    ON CONFLICT(GameId,Role) DO UPDATE SET LocalPath=excluded.LocalPath,Source=excluded.Source,ProviderUrl=excluded.ProviderUrl,
                        IsManual=excluded.IsManual,UpdatedAtUtc=excluded.UpdatedAtUtc,FocusX=excluded.FocusX,FocusY=excluded.FocusY,
                        Zoom=excluded.Zoom,Scrim=excluded.Scrim,ProviderKey=excluded.ProviderKey,ProviderId=excluded.ProviderId,
                        PinnedProvider=excluded.PinnedProvider
                    WHERE GameMetadataMedia.IsManual=0 AND (excluded.IsManual=1 OR GameMetadataMedia.PinnedProvider IS NULL AND excluded.PinnedProvider IS NOT NULL);
                    """;
                media.Parameters.AddWithValue("$local", row.LocalGameId); media.Parameters.AddWithValue("$incoming", row.IncomingGameId);
                changes += await media.ExecuteNonQueryAsync(ct);
            }
            await using (var association = connection.CreateCommand())
            {
                association.Transaction = tx;
                association.CommandText = """
                    INSERT OR IGNORE INTO main.GameMetadataAssociations(GameId,Provider,ExternalId,ApprovedAtUtc,GameCopyId)
                    SELECT $local,a.Provider,a.ExternalId,a.ApprovedAtUtc,
                        (SELECT lc.Id FROM incoming.GameCopies ic JOIN main.GameCopies lc ON lc.GameId=$local
                            AND lc.Store=ic.Store AND lc.ExternalId=ic.ExternalId AND lc.ProviderNamespace IS ic.ProviderNamespace
                            AND lc.CatalogItemId IS ic.CatalogItemId WHERE ic.Id=a.GameCopyId LIMIT 1)
                    FROM incoming.GameMetadataAssociations a WHERE a.GameId=$incoming;
                    UPDATE main.GameMetadata SET AssociatedProvider=$provider,AssociatedExternalId=$external,AssociationApprovedAtUtc=$approved
                    WHERE GameId=$local AND AssociatedProvider IS NULL AND $provider IS NOT NULL;
                    """;
                association.Parameters.AddWithValue("$provider", (object?)row.Provider ?? DBNull.Value);
                association.Parameters.AddWithValue("$external", (object?)row.ExternalId ?? DBNull.Value);
                association.Parameters.AddWithValue("$approved", (object?)row.Approved ?? DBNull.Value);
                association.Parameters.AddWithValue("$local", row.LocalGameId);
                association.Parameters.AddWithValue("$incoming", row.IncomingGameId);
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

    // With singleProfile the library belongs to one profile: only the personal data of the copy's own profile (its active or first
    // one) joins it; the other profiles of an older shared copy are left out.
    private static async Task MergeLocalProfilesAndPersonalDataAsync(SqliteConnection connection, SqliteTransaction tx,
        bool legacyProfileData, CancellationToken ct, bool singleProfile = false)
    {
        await using (var map = connection.CreateCommand())
        {
            map.Transaction = tx;
            map.CommandText = "CREATE TEMP TABLE ProfileMergeMap(IncomingId TEXT PRIMARY KEY,LocalId TEXT NOT NULL);";
            await map.ExecuteNonQueryAsync(ct);
        }
        string? activeProfileId = null;
        if (legacyProfileData || singleProfile)
        {
            await using var active = connection.CreateCommand();
            active.Transaction = tx;
            active.CommandText = "SELECT COALESCE((SELECT Value FROM main.Preferences WHERE Key='profiles.active' AND EXISTS(SELECT 1 FROM main.LocalProfiles WHERE Id=Value)),(SELECT Id FROM main.LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1));";
            activeProfileId = (string?)await active.ExecuteScalarAsync(ct)
                ?? throw new InvalidDataException("No hay perfil local para combinar la copia anterior.");
            await using var mapLegacy = connection.CreateCommand();
            mapLegacy.Transaction = tx;
            mapLegacy.CommandText = singleProfile && !legacyProfileData
                ? "INSERT INTO temp.ProfileMergeMap(IncomingId,LocalId) SELECT Id,$active FROM incoming.LocalProfiles WHERE Id=COALESCE((SELECT Value FROM incoming.Preferences WHERE Key='profiles.active' AND EXISTS(SELECT 1 FROM incoming.LocalProfiles WHERE Id=Value)),(SELECT Id FROM incoming.LocalProfiles ORDER BY CreatedAtUtc,Name COLLATE NOCASE,Id LIMIT 1));"
                : "INSERT INTO temp.ProfileMergeMap(IncomingId,LocalId) SELECT Id,$active FROM incoming.LocalProfiles;";
            mapLegacy.Parameters.AddWithValue("$active", activeProfileId);
            await mapLegacy.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using var profiles = connection.CreateCommand();
            profiles.Transaction = tx;
            profiles.CommandText = "INSERT OR IGNORE INTO main.LocalProfiles(Id,Name,AvatarPath,CreatedAtUtc) SELECT Id,Name,AvatarPath,CreatedAtUtc FROM incoming.LocalProfiles; INSERT INTO temp.ProfileMergeMap(IncomingId,LocalId) SELECT Id,Id FROM incoming.LocalProfiles;";
            await profiles.ExecuteNonQueryAsync(ct);
        }

        await using (var gameMap = connection.CreateCommand())
        {
            gameMap.Transaction = tx;
            gameMap.CommandText = "CREATE TEMP TABLE ProfileGameMap AS SELECT incomingGame.Id AS IncomingId,localGame.Id AS LocalId FROM incoming.Games incomingGame JOIN main.Games localGame ON localGame.StableId=incomingGame.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies incomingCopy JOIN main.GameCopies localCopy ON localCopy.Store=incomingCopy.Store AND localCopy.ExternalId=incomingCopy.ExternalId AND localCopy.ProviderNamespace IS incomingCopy.ProviderNamespace AND localCopy.CatalogItemId IS incomingCopy.CatalogItemId WHERE incomingCopy.GameId=incomingGame.Id AND localCopy.GameId=localGame.Id); CREATE UNIQUE INDEX ProfileGameMap_Incoming ON ProfileGameMap(IncomingId);";
            await gameMap.ExecuteNonQueryAsync(ct);
        }

        await using (var ensureStates = connection.CreateCommand())
        {
            ensureStates.Transaction = tx;
            ensureStates.CommandText = "INSERT OR IGNORE INTO main.ProfileGameState(ProfileId,GameId) SELECT p.Id,g.Id FROM main.LocalProfiles p CROSS JOIN main.Games g;";
            await ensureStates.ExecuteNonQueryAsync(ct);
        }
        await using (var preferences = connection.CreateCommand())
        {
            preferences.Transaction = tx;
            preferences.CommandText = "INSERT OR IGNORE INTO main.ProfilePreferences(ProfileId,Key,Value) SELECT map.LocalId,p.Key,p.Value FROM incoming.ProfilePreferences p JOIN temp.ProfileMergeMap map ON map.IncomingId=p.ProfileId;";
            await preferences.ExecuteNonQueryAsync(ct);
        }
        await using (var syncNamesAndAvatars = connection.CreateCommand())
        {
            syncNamesAndAvatars.Transaction = tx;
            syncNamesAndAvatars.CommandText = """
                UPDATE main.LocalProfiles SET Name=COALESCE((
                    SELECT Value FROM main.ProfilePreferences p WHERE p.ProfileId=LocalProfiles.Id AND p.Key='profile.displayName'),Name)
                WHERE Name='Jugador' AND EXISTS(SELECT 1 FROM main.ProfilePreferences p WHERE p.ProfileId=LocalProfiles.Id AND p.Key='profile.displayName');
                UPDATE main.LocalProfiles SET AvatarPath=COALESCE(AvatarPath,(
                    SELECT Value FROM main.ProfilePreferences p WHERE p.ProfileId=LocalProfiles.Id AND p.Key='profile.avatarPath')
                ) WHERE AvatarPath IS NULL AND EXISTS(SELECT 1 FROM main.ProfilePreferences p WHERE p.ProfileId=LocalProfiles.Id AND p.Key='profile.avatarPath');
                """;
            await syncNamesAndAvatars.ExecuteNonQueryAsync(ct);
        }

        var states = new List<(string ProfileId, long GameId, string Tags, bool Favorite, bool Hidden, string CompletionStatus, string Notes, string? NotesUpdatedAtUtc)>();
        await using (var readStates = connection.CreateCommand())
        {
            readStates.Transaction = tx;
            readStates.CommandText = "SELECT map.LocalId,gameMap.LocalId,state.Tags,state.IsFavorite,state.IsHidden,COALESCE(state.CompletionStatus,'None'),COALESCE(state.Notes,''),state.NotesUpdatedAtUtc FROM incoming.ProfileGameState state JOIN temp.ProfileMergeMap map ON map.IncomingId=state.ProfileId JOIN temp.ProfileGameMap gameMap ON gameMap.IncomingId=state.GameId;";
            await using var reader = await readStates.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                states.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3) != 0, reader.GetInt64(4) != 0,
                    reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        foreach (var incoming in states)
        {
            string localTags = string.Empty;
            var localFavorite = false;
            var localHidden = false;
            var localCompletionStatus = GameCompletionStatus.None;
            var localNotes = string.Empty;
            string? localNotesUpdatedAt = null;
            await using (var readLocal = connection.CreateCommand())
            {
                readLocal.Transaction = tx;
                readLocal.CommandText = "SELECT Tags,IsFavorite,IsHidden,COALESCE(CompletionStatus,'None'),COALESCE(Notes,''),NotesUpdatedAtUtc FROM main.ProfileGameState WHERE ProfileId=$profile AND GameId=$game;";
                readLocal.Parameters.AddWithValue("$profile", incoming.ProfileId); readLocal.Parameters.AddWithValue("$game", incoming.GameId);
                await using var reader = await readLocal.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    localTags = reader.GetString(0); localFavorite = reader.GetInt64(1) != 0; localHidden = reader.GetInt64(2) != 0;
                    localCompletionStatus = reader.GetString(3); localNotes = reader.GetString(4);
                    localNotesUpdatedAt = reader.IsDBNull(5) ? null : reader.GetString(5);
                }
            }
            var tags = string.Join(", ", SplitTags(localTags).Concat(SplitTags(incoming.Tags)).Distinct(StringComparer.OrdinalIgnoreCase));
            var completionStatus = LibraryStore.MergeCompletionStatuses(localCompletionStatus, incoming.CompletionStatus);
            var (notes, notesUpdatedAt) = LibraryStore.MergeNotesContent(localNotes, localNotesUpdatedAt, incoming.Notes, incoming.NotesUpdatedAtUtc);
            await using var save = connection.CreateCommand();
            save.Transaction = tx;
            save.CommandText = "INSERT INTO main.ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden,CompletionStatus,Notes,NotesUpdatedAtUtc) VALUES($profile,$game,$tags,$favorite,$hidden,$completion,$notes,$notesUpdated) ON CONFLICT(ProfileId,GameId) DO UPDATE SET Tags=excluded.Tags,IsFavorite=excluded.IsFavorite,IsHidden=excluded.IsHidden,CompletionStatus=excluded.CompletionStatus,Notes=excluded.Notes,NotesUpdatedAtUtc=excluded.NotesUpdatedAtUtc;";
            save.Parameters.AddWithValue("$profile", incoming.ProfileId); save.Parameters.AddWithValue("$game", incoming.GameId);
            save.Parameters.AddWithValue("$tags", tags); save.Parameters.AddWithValue("$favorite", localFavorite || incoming.Favorite ? 1 : 0);
            save.Parameters.AddWithValue("$hidden", localHidden && incoming.Hidden ? 1 : 0);
            save.Parameters.AddWithValue("$completion", completionStatus);
            save.Parameters.AddWithValue("$notes", notes);
            save.Parameters.AddWithValue("$notesUpdated", (object?)notesUpdatedAt ?? DBNull.Value);
            await save.ExecuteNonQueryAsync(ct);
        }
        await using (var hltb = connection.CreateCommand())
        {
            hltb.Transaction = tx;
            hltb.CommandText = """
                INSERT INTO main.GameHowLongToBeat(GameId,HltbGameId,MatchedTitle,MainStoryMinutes,MainExtraMinutes,CompletionistMinutes,ObservedAtUtc)
                SELECT gameMap.LocalId,h.HltbGameId,h.MatchedTitle,h.MainStoryMinutes,h.MainExtraMinutes,h.CompletionistMinutes,h.ObservedAtUtc
                FROM incoming.GameHowLongToBeat h
                JOIN temp.ProfileGameMap gameMap ON gameMap.IncomingId=h.GameId
                WHERE 1=1
                ON CONFLICT(GameId) DO UPDATE SET
                    HltbGameId=excluded.HltbGameId,
                    MatchedTitle=excluded.MatchedTitle,
                    MainStoryMinutes=excluded.MainStoryMinutes,
                    MainExtraMinutes=excluded.MainExtraMinutes,
                    CompletionistMinutes=excluded.CompletionistMinutes,
                    ObservedAtUtc=excluded.ObservedAtUtc
                WHERE excluded.ObservedAtUtc > GameHowLongToBeat.ObservedAtUtc;
                """;
            await hltb.ExecuteNonQueryAsync(ct);
        }
        await using (var collections = connection.CreateCommand())
        {
            collections.Transaction = tx;
            collections.CommandText = "INSERT OR IGNORE INTO main.ProfileCollections(ProfileId,Name) SELECT map.LocalId,collection.Name FROM incoming.ProfileCollections collection JOIN temp.ProfileMergeMap map ON map.IncomingId=collection.ProfileId;";
            await collections.ExecuteNonQueryAsync(ct);
        }
        await using (var memberships = connection.CreateCommand())
        {
            memberships.Transaction = tx;
            memberships.CommandText = """
                INSERT OR IGNORE INTO main.ProfileGameCollections(ProfileId,GameId,CollectionId)
                SELECT profileMap.LocalId,gameMap.LocalId,localCollection.Id
                FROM incoming.ProfileGameCollections membership
                JOIN temp.ProfileMergeMap profileMap ON profileMap.IncomingId=membership.ProfileId
                JOIN temp.ProfileGameMap gameMap ON gameMap.IncomingId=membership.GameId
                JOIN incoming.ProfileCollections incomingCollection ON incomingCollection.ProfileId=membership.ProfileId AND incomingCollection.Id=membership.CollectionId
                JOIN main.ProfileCollections localCollection ON localCollection.ProfileId=profileMap.LocalId AND localCollection.Name=incomingCollection.Name COLLATE NOCASE;
                DROP TABLE temp.ProfileGameMap;
                """;
            await memberships.ExecuteNonQueryAsync(ct);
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
                INSERT OR IGNORE INTO main.PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State,StableId,ProfileId)
                SELECT g.Id,(SELECT d.Id FROM main.GameCopies d WHERE d.StableId=c.StableId OR (d.Store=c.Store AND d.ExternalId=c.ExternalId AND d.ProviderNamespace IS c.ProviderNamespace AND d.CatalogItemId IS c.CatalogItemId) LIMIT 1),s.StartedAtUtc,s.EndedAtUtc,s.DurationSeconds,CASE WHEN s.State='Running' THEN 'Interrupted' ELSE s.State END,s.StableId,
                    CASE WHEN s.ProfileId IS NULL THEN NULL ELSE COALESCE(profileMap.LocalId,s.ProfileId) END
                FROM incoming.PlaySessions s JOIN incoming.Games ig ON ig.Id=s.GameId JOIN main.Games g ON g.StableId=ig.StableId OR EXISTS(SELECT 1 FROM incoming.GameCopies linked JOIN main.GameCopies local ON local.Store=linked.Store AND local.ExternalId=linked.ExternalId AND local.ProviderNamespace IS linked.ProviderNamespace AND local.CatalogItemId IS linked.CatalogItemId WHERE linked.GameId=ig.Id AND local.GameId=g.Id)
                LEFT JOIN incoming.GameCopies c ON c.Id=s.GameCopyId
                LEFT JOIN temp.ProfileMergeMap profileMap ON profileMap.IncomingId=s.ProfileId
                WHERE s.ProfileId IS NULL OR profileMap.LocalId IS NOT NULL;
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
                INSERT INTO main.GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId,PlaytimeSeconds,PlaytimeObservedAtUtc,LastPlayedAtUtc,IsFamilyShared,OwnerSteamIds)
                SELECT a.Id,d.Id,o.IsPresent,o.LastSeenAtUtc,o.LastCompleteSyncId,o.PlaytimeSeconds,o.PlaytimeObservedAtUtc,o.LastPlayedAtUtc,o.IsFamilyShared,o.OwnerSteamIds FROM incoming.GameCopyOwnership o
                JOIN incoming.ProviderAccounts ia ON ia.Id=o.AccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.GameCopies ic ON ic.Id=o.GameCopyId JOIN main.GameCopies d ON d.StableId=ic.StableId OR (d.Store=ic.Store AND d.ExternalId=ic.ExternalId AND d.ProviderNamespace IS ic.ProviderNamespace AND d.CatalogItemId IS ic.CatalogItemId)
                WHERE 1=1
                ON CONFLICT(AccountId,GameCopyId) DO UPDATE SET
                    IsFamilyShared=CASE WHEN excluded.LastSeenAtUtc IS NOT NULL AND (GameCopyOwnership.LastSeenAtUtc IS NULL OR excluded.LastSeenAtUtc>GameCopyOwnership.LastSeenAtUtc) THEN excluded.IsFamilyShared ELSE GameCopyOwnership.IsFamilyShared END,
                    OwnerSteamIds=CASE WHEN excluded.LastSeenAtUtc IS NOT NULL AND (GameCopyOwnership.LastSeenAtUtc IS NULL OR excluded.LastSeenAtUtc>GameCopyOwnership.LastSeenAtUtc) THEN excluded.OwnerSteamIds ELSE GameCopyOwnership.OwnerSteamIds END,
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
        await using (var titles = connection.CreateCommand())
        {
            titles.Transaction = tx;
            titles.CommandText = """
                INSERT INTO main.AchievementTitles(Provider,ExternalTitleId,PlatformVariant,Title,IconUrl,SourceKind,FirstObservedAtUtc,LastObservedAtUtc,AssociationRevision)
                SELECT Provider,ExternalTitleId,PlatformVariant,Title,IconUrl,SourceKind,FirstObservedAtUtc,LastObservedAtUtc,AssociationRevision
                FROM incoming.AchievementTitles WHERE 1=1
                ON CONFLICT(Provider,ExternalTitleId,PlatformVariant) DO UPDATE SET
                    Title=CASE WHEN excluded.Title='' THEN AchievementTitles.Title ELSE excluded.Title END,
                    IconUrl=COALESCE(excluded.IconUrl,AchievementTitles.IconUrl),
                    LastObservedAtUtc=MAX(AchievementTitles.LastObservedAtUtc,excluded.LastObservedAtUtc);
                INSERT OR IGNORE INTO main.AchievementCatalogTitles(CatalogId,TitleId,SetRole,IsOfficial,EligibleForCompletion)
                SELECT c.Id,t.Id,l.SetRole,l.IsOfficial,l.EligibleForCompletion
                FROM incoming.AchievementCatalogTitles l
                JOIN incoming.AchievementCatalogs ic ON ic.Id=l.CatalogId
                JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId
                JOIN incoming.AchievementTitles it ON it.Id=l.TitleId
                JOIN main.AchievementTitles t ON t.Provider=it.Provider AND t.ExternalTitleId=it.ExternalTitleId AND t.PlatformVariant=it.PlatformVariant;
                INSERT INTO main.AchievementAccountTitles(ProviderAccountId,TitleId,FirstSeenAtUtc,LastObservedAtUtc)
                SELECT a.Id,t.Id,source.FirstSeenAtUtc,source.LastObservedAtUtc
                FROM incoming.AchievementAccountTitles source
                JOIN incoming.ProviderAccounts ia ON ia.Id=source.ProviderAccountId
                JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.AchievementTitles it ON it.Id=source.TitleId
                JOIN main.AchievementTitles t ON t.Provider=it.Provider AND t.ExternalTitleId=it.ExternalTitleId AND t.PlatformVariant=it.PlatformVariant
                WHERE 1=1
                ON CONFLICT(ProviderAccountId,TitleId) DO UPDATE SET
                    FirstSeenAtUtc=MIN(AchievementAccountTitles.FirstSeenAtUtc,excluded.FirstSeenAtUtc),
                    LastObservedAtUtc=MAX(AchievementAccountTitles.LastObservedAtUtc,excluded.LastObservedAtUtc);
                INSERT OR IGNORE INTO main.AchievementTitleBindings(TitleId,GameId,GameCopyId,MatchSource,MatchConfidence,AssociationRevision,UpdatedAtUtc)
                SELECT t.Id,COALESCE(localGame.Id,localCopy.GameId),localCopy.Id,b.MatchSource,b.MatchConfidence,b.AssociationRevision,b.UpdatedAtUtc
                FROM incoming.AchievementTitleBindings b
                JOIN incoming.AchievementTitles it ON it.Id=b.TitleId
                JOIN main.AchievementTitles t ON t.Provider=it.Provider AND t.ExternalTitleId=it.ExternalTitleId AND t.PlatformVariant=it.PlatformVariant
                LEFT JOIN incoming.Games ig ON ig.Id=b.GameId
                LEFT JOIN main.Games localGame ON localGame.StableId=ig.StableId
                LEFT JOIN incoming.GameCopies ic ON ic.Id=b.GameCopyId
                LEFT JOIN main.GameCopies localCopy ON localCopy.StableId=ic.StableId OR
                    (localCopy.Store=ic.Store AND localCopy.ExternalId=ic.ExternalId AND localCopy.ProviderNamespace IS ic.ProviderNamespace AND localCopy.CatalogItemId IS ic.CatalogItemId)
                WHERE localGame.Id IS NOT NULL OR localCopy.Id IS NOT NULL;
                """;
            await titles.ExecuteNonQueryAsync(ct);
        }
        await using (var definitions = connection.CreateCommand())
        {
            definitions.Transaction = tx;
            definitions.CommandText = """
                INSERT OR IGNORE INTO main.AchievementDefinitions(CatalogId,ExternalId,SetId,LockedName,UnlockedName,LockedDescription,UnlockedDescription,LockedIconUrl,UnlockedIconUrl,IsSecret,IsBase,ExperiencePoints,Tier,RarityPercent,ScoreValue,ScoreUnit,IsActive)
                SELECT d.Id,i.ExternalId,i.SetId,i.LockedName,i.UnlockedName,i.LockedDescription,i.UnlockedDescription,i.LockedIconUrl,i.UnlockedIconUrl,i.IsSecret,i.IsBase,i.ExperiencePoints,i.Tier,i.RarityPercent,i.ScoreValue,i.ScoreUnit,i.IsActive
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
                INSERT INTO main.AchievementSyncStates(ProviderAccountId,CatalogId,Mode,CatalogReadState,ProgressReadState,LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory)
                SELECT a.Id,c.Id,s.Mode,s.CatalogReadState,s.ProgressReadState,s.LastCatalogSuccessUtc,s.LastProgressSuccessUtc,s.LastAttemptUtc,s.LastErrorCategory
                FROM incoming.AchievementSyncStates s JOIN incoming.ProviderAccounts ia ON ia.Id=s.ProviderAccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.AchievementCatalogs ic ON ic.Id=s.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId WHERE s.ProgressReadState='Current'
                ON CONFLICT(ProviderAccountId,CatalogId,Mode) DO UPDATE SET CatalogReadState=excluded.CatalogReadState,ProgressReadState=excluded.ProgressReadState,LastCatalogSuccessUtc=excluded.LastCatalogSuccessUtc,LastProgressSuccessUtc=excluded.LastProgressSuccessUtc,LastAttemptUtc=excluded.LastAttemptUtc,LastErrorCategory=excluded.LastErrorCategory
                WHERE excluded.LastProgressSuccessUtc IS NOT NULL AND (AchievementSyncStates.LastProgressSuccessUtc IS NULL OR excluded.LastProgressSuccessUtc>AchievementSyncStates.LastProgressSuccessUtc);
                """;
            await states.ExecuteNonQueryAsync(ct);
        }
        await using (var playerStates = connection.CreateCommand())
        {
            playerStates.Transaction = tx;
            playerStates.CommandText = """
                INSERT INTO main.AchievementPlayerStates(ProviderAccountId,DefinitionId,Mode,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc)
                SELECT a.Id,d.Id,s.Mode,s.State,s.Progress,s.ProgressTarget,s.UnlockedAtUtc,s.ObservedAtUtc FROM incoming.AchievementPlayerStates s
                JOIN incoming.ProviderAccounts ia ON ia.Id=s.ProviderAccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
                JOIN incoming.AchievementDefinitions id ON id.Id=s.DefinitionId JOIN incoming.AchievementCatalogs ic ON ic.Id=id.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId
                JOIN main.AchievementDefinitions d ON d.CatalogId=c.Id AND d.SetId=id.SetId AND d.ExternalId=id.ExternalId
                JOIN incoming.AchievementSyncStates sourceState ON sourceState.ProviderAccountId=s.ProviderAccountId AND sourceState.CatalogId=id.CatalogId AND sourceState.Mode=s.Mode AND sourceState.ProgressReadState='Current' WHERE 1=1
                ON CONFLICT(ProviderAccountId,DefinitionId,Mode) DO UPDATE SET State=excluded.State,Progress=excluded.Progress,ProgressTarget=excluded.ProgressTarget,UnlockedAtUtc=excluded.UnlockedAtUtc,ObservedAtUtc=excluded.ObservedAtUtc WHERE excluded.ObservedAtUtc>AchievementPlayerStates.ObservedAtUtc;
                """;
            await playerStates.ExecuteNonQueryAsync(ct);
        }
        await using var awards = connection.CreateCommand(); awards.Transaction = tx;
        awards.CommandText = """
            INSERT INTO main.AchievementPlayerAwards(ProviderAccountId,CatalogId,SetId,AwardType,UnlockedAtUtc,ObservedAtUtc)
            SELECT a.Id,c.Id,s.SetId,s.AwardType,s.UnlockedAtUtc,s.ObservedAtUtc FROM incoming.AchievementPlayerAwards s
            JOIN incoming.ProviderAccounts ia ON ia.Id=s.ProviderAccountId JOIN main.ProviderAccounts a ON a.Provider=ia.Provider AND a.ExternalAccountId=ia.ExternalAccountId
            JOIN incoming.AchievementCatalogs ic ON ic.Id=s.CatalogId JOIN main.AchievementCatalogs c ON c.Provider=ic.Provider AND c.ScopeId=ic.ScopeId
            JOIN incoming.AchievementSyncStates sourceState ON sourceState.ProviderAccountId=s.ProviderAccountId AND sourceState.CatalogId=s.CatalogId AND sourceState.Mode='Default' AND sourceState.ProgressReadState='Current' WHERE 1=1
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
        await using var source = await OpenDatabaseAsync(sourcePath, ct);
        await using (var checkpoint = source.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await checkpoint.ExecuteNonQueryAsync(ct);
        }
        await using var destination = await OpenDatabaseAsync(destinationPath, ct, create: true);
        source.BackupDatabase(destination);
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
    private static bool IsProfileAvatarPath(string path)
    {
        if (path == ProfileAvatarRelativePath) return true;
        var parts = path.Split('/');
        return parts.Length == 3 && parts[0] == "profiles" && parts[2] is "avatar.png" or "avatar.gif"
            && parts[1].Length == 32 && parts[1].All(char.IsAsciiHexDigit);
    }
    private static bool IsSafeArchivePath(string path) => !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Contains('\\') && !path.Contains(':')
        && path.Split('/').All(part => part is not ("" or "." or "..")) && (path == "manifest.json" || path == "database/library.db" || path.StartsWith("covers/", StringComparison.Ordinal) || path.StartsWith("metadata/", StringComparison.Ordinal) || IsProfileAvatarPath(path));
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
