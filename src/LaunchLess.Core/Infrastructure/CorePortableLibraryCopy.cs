using System.IO.Compression;
using LaunchLess.Core.Platform;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>
/// Options controlling what data is included in a cross-platform portable copy or ZIP archive.
/// </summary>
public sealed record PortableCopyOptions(
    bool IncludeMediaCache = true,
    bool IncludePluginManifests = true,
    bool IncludeSaveBackups = false,
    bool SanitizeCredentials = true,
    CompressionLevel CompressionLevel = CompressionLevel.Fastest)
{
    public static PortableCopyOptions Default { get; } = new();
}

/// <summary>
/// Summary of a completed portable library export.
/// </summary>
public sealed record PortableCopyResult(
    string OutputPath,
    bool IsArchive,
    int FilesCopied,
    long TotalBytes,
    int DatabasesSnapshotted);

/// <summary>
/// Cross-platform portable library copy and <c>.zip</c> exporter.
/// Safely snapshots SQLite library databases via SQLite Online Backup + <c>VACUUM INTO</c>,
/// optionally strips machine-bound secrets/sessions, copies media cache and plugin manifests,
/// and skips transient lock/temp/cache files.
/// </summary>
public static class CorePortableLibraryCopy
{
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Staging", "Browser", "Credentials", "Temporary", "Cache", "cef", "logs", "Logs", "Updates", "Runtimes", "Secrets"
    };

    private static readonly HashSet<string> SkippedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp", ".part", ".lock", ".crdownload", ".log", ".bak"
    };

    private static readonly HashSet<string> SkippedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store", "Thumbs.db", "desktop.ini", ".portable-id"
    };

    private static readonly string[] DatabaseSidecarSuffixes = ["-wal", "-shm", "-journal"];

    /// <summary>
    /// Creates a clean portable copy of <paramref name="profileDataRoot"/> inside <paramref name="destinationFolderPath"/>.
    /// </summary>
    public static async Task<PortableCopyResult> CopyPortableFolderAsync(
        string profileDataRoot,
        string destinationFolderPath,
        PortableCopyOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        options ??= PortableCopyOptions.Default;
        ct.ThrowIfCancellationRequested();

        var sourceRoot = ValidateSourceRoot(profileDataRoot);
        var destination = Path.GetFullPath(destinationFolderPath);
        ValidateDestination(sourceRoot, destination);

        var parent = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException("Destination folder must have a valid parent directory.");
        Directory.CreateDirectory(parent);

        var stagingRoot = Path.Combine(parent, ".launchless-portable-staging-" + Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(stagingRoot, "package");
        try
        {
            var stats = await StagePortablePayloadAsync(sourceRoot, payload, options, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (Directory.Exists(destination))
            {
                if (Directory.EnumerateFileSystemEntries(destination).Any())
                    throw new IOException($"Destination folder '{destination}' already exists and is not empty.");
                Directory.Delete(destination, recursive: false);
            }

            Directory.Move(payload, destination);
            progress?.Report($"Portable folder ready: {destination}");
            return new PortableCopyResult(destination, IsArchive: false, stats.FilesCopied, stats.TotalBytes, stats.DatabasesSnapshotted);
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    /// <summary>
    /// Creates a portable <c>.zip</c> archive of <paramref name="profileDataRoot"/> at <paramref name="destinationZipPath"/>.
    /// </summary>
    public static async Task<PortableCopyResult> CreatePortableZipAsync(
        string profileDataRoot,
        string destinationZipPath,
        PortableCopyOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        options ??= PortableCopyOptions.Default;
        ct.ThrowIfCancellationRequested();

        var sourceRoot = ValidateSourceRoot(profileDataRoot);
        var zipPath = Path.GetFullPath(destinationZipPath);
        if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            zipPath += ".zip";
        ValidateDestination(sourceRoot, zipPath);

        var parent = Path.GetDirectoryName(zipPath)
            ?? throw new InvalidOperationException("Destination archive must have a valid parent directory.");
        Directory.CreateDirectory(parent);

        var stagingRoot = Path.Combine(Path.GetTempPath(), "launchless-portable-" + Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(stagingRoot, "package");
        var pendingZip = Path.Combine(stagingRoot, "package.zip");
        try
        {
            var stats = await StagePortablePayloadAsync(sourceRoot, payload, options, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            progress?.Report("Compressing portable ZIP archive…");
            var archiveBytes = await WriteZipArchiveAsync(payload, pendingZip, options.CompressionLevel, progress, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            File.Move(pendingZip, zipPath, overwrite: true);
            progress?.Report($"Portable ZIP ready: {zipPath}");
            return new PortableCopyResult(zipPath, IsArchive: true, stats.FilesCopied, archiveBytes, stats.DatabasesSnapshotted);
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    private static async Task<(int FilesCopied, long TotalBytes, int DatabasesSnapshotted)> StagePortablePayloadAsync(
        string sourceRoot,
        string payloadRoot,
        PortableCopyOptions options,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(payloadRoot);
        var dataTargetRoot = Path.Combine(payloadRoot, "Data");
        Directory.CreateDirectory(dataTargetRoot);

        var databases = new List<(string SourcePath, string TargetPath)>();
        var filesToCopy = new List<(FileInfo Source, string TargetPath)>();

        progress?.Report("Scanning profile data directory…");
        CollectEntries(sourceRoot, sourceRoot, dataTargetRoot, options, databases, filesToCopy, ct);

        var dbsSnapshotted = 0;
        var filesCopied = 0;
        long totalBytes = 0;

        foreach (var (sourceDb, targetDb) in databases)
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(sourceRoot, sourceDb);
            progress?.Report($"Snapshotting database: {rel}");
            Directory.CreateDirectory(Path.GetDirectoryName(targetDb)!);
            await SnapshotSqliteDatabaseAsync(sourceDb, targetDb, options.SanitizeCredentials, ct).ConfigureAwait(false);
            dbsSnapshotted++;
            filesCopied++;
            totalBytes += new FileInfo(targetDb).Length;
        }

        for (var i = 0; i < filesToCopy.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (sourceFile, targetPath) = filesToCopy[i];
            if (i % 25 == 0)
                progress?.Report($"Copying portable files ({i + 1}/{filesToCopy.Count})…");
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await CopyFileAsync(sourceFile.FullName, targetPath, ct).ConfigureAwait(false);
            filesCopied++;
            totalBytes += sourceFile.Length;
        }

        // Write portable markers
        var markerPath = Path.Combine(payloadRoot, AppDataPaths.PortableMarker);
        await File.WriteAllTextAsync(markerPath, "LaunchLess Portable\n", ct).ConfigureAwait(false);
        filesCopied++;
        totalBytes += new FileInfo(markerPath).Length;

        var idPath = Path.Combine(dataTargetRoot, ".portable-id");
        await File.WriteAllTextAsync(idPath, Guid.NewGuid().ToString("N"), ct).ConfigureAwait(false);
        filesCopied++;
        totalBytes += new FileInfo(idPath).Length;

        return (filesCopied, totalBytes, dbsSnapshotted);
    }

    private static void CollectEntries(
        string rootDir,
        string currentDir,
        string targetDir,
        PortableCopyOptions options,
        List<(string SourcePath, string TargetPath)> databases,
        List<(FileInfo Source, string TargetPath)> filesToCopy,
        CancellationToken ct)
    {
        foreach (var file in Directory.EnumerateFiles(currentDir))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(file)) continue;

            var name = Path.GetFileName(file);
            if (SkippedFileNames.Contains(name)) continue;
            if (IsDatabaseSidecar(name)) continue;

            var ext = Path.GetExtension(name);
            if (SkippedFileExtensions.Contains(ext)) continue;

            var targetPath = Path.Combine(targetDir, name);
            if (ext.Equals(".db", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sqlite", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase))
            {
                databases.Add((file, targetPath));
            }
            else
            {
                filesToCopy.Add((new FileInfo(file), targetPath));
            }
        }

        foreach (var subDir in Directory.EnumerateDirectories(currentDir))
        {
            ct.ThrowIfCancellationRequested();
            if (IsReparsePoint(subDir)) continue;

            var dirName = Path.GetFileName(subDir);
            if (dirName.StartsWith('.') || SkippedDirectoryNames.Contains(dirName)) continue;

            if (dirName.Equals("Media", StringComparison.OrdinalIgnoreCase) && !options.IncludeMediaCache)
                continue;
            if (dirName.Equals("Plugins", StringComparison.OrdinalIgnoreCase) && !options.IncludePluginManifests)
                continue;
            if (dirName.Equals("GameSaveBackups", StringComparison.OrdinalIgnoreCase) && !options.IncludeSaveBackups)
                continue;

            CollectEntries(rootDir, subDir, Path.Combine(targetDir, dirName), options, databases, filesToCopy, ct);
        }
    }

    private static async Task SnapshotSqliteDatabaseAsync(
        string sourceDbPath,
        string targetDbPath,
        bool sanitizeCredentials,
        CancellationToken ct)
    {
        var workingCopy = Path.Combine(Path.GetTempPath(), "LaunchLessPortable-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = sourceDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = workingCopy,
                Pooling = false
            }.ToString());

            await source.OpenAsync(ct).ConfigureAwait(false);
            await copy.OpenAsync(ct).ConfigureAwait(false);
            source.BackupDatabase(copy);

            await using var cmd = copy.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode=DELETE; PRAGMA secure_delete=ON;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            var existingTables = await GetExistingTablesAsync(copy, ct).ConfigureAwait(false);

            if (existingTables.Contains("Preferences"))
            {
                cmd.CommandText = "DELETE FROM Preferences WHERE lower(Key) IN ('startup.enabled','startup.tray');";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (sanitizeCredentials)
            {
                await using var tx = (SqliteTransaction)await copy.BeginTransactionAsync(ct).ConfigureAwait(false);
                cmd.Transaction = tx;

                foreach (var prefTable in new[] { "Preferences", "ProfilePreferences" })
                {
                    if (!existingTables.Contains(prefTable)) continue;
                    cmd.CommandText = $"""
                        DELETE FROM {prefTable} WHERE lower(Key) GLOB '*protected*' OR lower(Key) GLOB '*apikey*'
                           OR lower(Key) GLOB '*token*' OR lower(Key) GLOB '*credential*' OR lower(Key) GLOB '*clientsecret*'
                           OR lower(Key) GLOB '*websession*' OR lower(Key) GLOB '*cookie*'
                           OR lower(Key) IN ('steam.id','steam.libraryauth.method','metadata.igdb.clientid','overlay.quickresume.enabled');
                        """;
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                if (existingTables.Contains("ProviderSessions"))
                {
                    cmd.CommandText = "DELETE FROM ProviderSessions;";
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (existingTables.Contains("DownloadEngineProfiles"))
                {
                    cmd.CommandText = "DELETE FROM DownloadEngineProfiles;";
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (existingTables.Contains("ProviderAccounts"))
                {
                    cmd.CommandText = "UPDATE ProviderAccounts SET IsActive=0;";
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (existingTables.Contains("DownloadJobs"))
                {
                    cmd.CommandText = "DELETE FROM DownloadJobs WHERE State IN ('Queued','Downloading','Paused','SetupPending','NeedsAccount','NeedsReview');";
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (existingTables.Contains("SyncJobs"))
                {
                    cmd.CommandText = "UPDATE SyncJobs SET State='Deferred' WHERE State='Running';";
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (existingTables.Contains("PluginSettings"))
                {
                    cmd.CommandText = "DELETE FROM PluginSettings WHERE lower(Key) LIKE '%secret%' OR lower(Key) LIKE '%token%' OR lower(Key) LIKE '%apikey%' OR lower(Key) LIKE '%password%';";
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                cmd.Transaction = null;
            }

            cmd.CommandText = "PRAGMA quick_check;";
            var check = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                throw new IOException($"SQLite integrity check failed while snapshotting '{Path.GetFileName(sourceDbPath)}'.");

            ct.ThrowIfCancellationRequested();
            if (File.Exists(targetDbPath)) File.Delete(targetDbPath);
            cmd.CommandText = "VACUUM INTO $target;";
            cmd.Parameters.AddWithValue("$target", targetDbPath);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            {
                try { if (File.Exists(workingCopy + suffix)) File.Delete(workingCopy + suffix); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<HashSet<string>> GetExistingTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            tables.Add(reader.GetString(0));
        return tables;
    }

    private static async Task<long> WriteZipArchiveAsync(
        string payloadRoot,
        string archivePath,
        CompressionLevel level,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var files = new DirectoryInfo(payloadRoot).EnumerateFiles("*", SearchOption.AllDirectories).ToArray();
        await using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var file = files[i];
                if (i % 25 == 0)
                    progress?.Report($"Compressing files ({i + 1}/{files.Length})…");
                var entryName = Path.GetRelativePath(payloadRoot, file.FullName).Replace('\\', '/');
                var entry = archive.CreateEntry(entryName, level);
                await using var input = file.OpenRead();
                await using var entryStream = entry.Open();
                await input.CopyToAsync(entryStream, 64 * 1024, ct).ConfigureAwait(false);
            }
        }
        return new FileInfo(archivePath).Length;
    }

    private static async Task CopyFileAsync(string sourcePath, string targetPath, CancellationToken ct)
    {
        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        await using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
        await input.CopyToAsync(output, 64 * 1024, ct).ConfigureAwait(false);
    }

    private static string ValidateSourceRoot(string profileDataRoot)
    {
        if (string.IsNullOrWhiteSpace(profileDataRoot))
            throw new ArgumentException("Profile data root is required.", nameof(profileDataRoot));
        var full = Path.GetFullPath(profileDataRoot);
        if (!Directory.Exists(full) || IsReparsePoint(full))
            throw new DirectoryNotFoundException($"Profile data root does not exist or is a symbolic link: '{full}'.");
        return full;
    }

    private static void ValidateDestination(string sourceRoot, string destinationFullPath)
    {
        var rel = Path.GetRelativePath(sourceRoot, destinationFullPath);
        if (!FileSystemPaths.IsOutsideRoot(rel))
            throw new InvalidOperationException("Portable destination cannot be inside the active profile data directory.");
    }

    private static bool IsDatabaseSidecar(string fileName)
    {
        foreach (var suffix in DatabaseSidecarSuffixes)
        {
            if (fileName.EndsWith(".db" + suffix, StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".sqlite" + suffix, StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".sqlite3" + suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !IsReparsePoint(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
