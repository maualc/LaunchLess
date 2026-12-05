using LaunchLess.Desktop.Models;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

/// <summary>100% local folder / USB / NAS save synchronization + portable .zip export/import (zero external servers).</summary>
public sealed class LocalFolderSaveSyncBackend : ICloudSaveBackend
{
    private sealed record SyncFolderManifest(
        int FormatVersion,
        string GameStableId,
        string GameTitle,
        DateTimeOffset UpdatedAtUtc,
        string ManifestHash,
        int FileCount,
        long TotalBytes,
        IReadOnlyList<SaveFileDigest> Files);

    private const int MaxManifestBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public CloudSaveProviderKind Provider => CloudSaveProviderKind.LocalFolder;

    public async Task<CloudSaveComparison> InspectAsync(CloudSaveSyncContext context, CancellationToken ct = default)
    {
        var localLabel = string.IsNullOrWhiteSpace(context.LocalSaveDirectory)
            ? LocalizationService.TranslateKey("CloudSaveNoLocalFolder")
            : context.LocalSaveDirectory;

        if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
        {
            return new CloudSaveComparison(
                Provider,
                CloudSaveComparisonState.NotConfigured,
                SaveFolderFingerprint.Empty.ToSummary(localLabel),
                SaveFolderFingerprint.Empty.ToSummary(context.Config.TargetFolderRoot ?? ""),
                Array.Empty<string>(),
                LocalizationService.TranslateKey("CloudSaveNoLocalFolder"));
        }

        if (string.IsNullOrWhiteSpace(context.Config.TargetFolderRoot))
        {
            return new CloudSaveComparison(
                Provider,
                CloudSaveComparisonState.NotConfigured,
                SaveFolderFingerprint.Empty.ToSummary(localLabel),
                SaveFolderFingerprint.Empty.ToSummary(""),
                Array.Empty<string>(),
                LocalizationService.TranslateKey("CloudSaveLocalFolderNotConfigured"));
        }

        var targetRoot = context.Config.TargetFolderRoot.Trim();
        if (!Path.IsPathFullyQualified(targetRoot) || !Directory.Exists(targetRoot))
        {
            var localFpMissing = Directory.Exists(context.LocalSaveDirectory)
                ? await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct)
                : SaveFolderFingerprint.Empty;
            return new CloudSaveComparison(
                Provider,
                CloudSaveComparisonState.Unavailable,
                localFpMissing.ToSummary(localLabel),
                SaveFolderFingerprint.Empty.ToSummary(targetRoot),
                Array.Empty<string>(),
                LocalizationService.FormatKey("CloudSaveLocalFolderUnavailable", targetRoot));
        }

        ValidateTargetFolderSafety(targetRoot, context.LocalSaveDirectory, context.ApplicationDataRoot);
        SavePathSafety.EnsureNoReparsePoints(targetRoot);
        var remoteGameDir = GetRemoteGameFilesDir(targetRoot, context.GameStableId);

        var localFp = Directory.Exists(context.LocalSaveDirectory)
            ? await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct)
            : SaveFolderFingerprint.Empty;
        var remoteFp = Directory.Exists(remoteGameDir)
            ? await SaveFolderFingerprinter.ComputeAsync(remoteGameDir, ct)
            : SaveFolderFingerprint.Empty;

        var diffs = SaveFolderFingerprinter.DiffRelativePaths(localFp, remoteFp);
        var state = ClassifyThreeWay(localFp.ManifestHash, remoteFp.ManifestHash, context.Config.LastBaseManifestHash);
        var summary = state switch
        {
            CloudSaveComparisonState.UpToDate => LocalizationService.TranslateKey("CloudSaveStateUpToDate"),
            CloudSaveComparisonState.UploadNeeded => LocalizationService.FormatKey("CloudSaveStateUploadNeeded", diffs.Count),
            CloudSaveComparisonState.DownloadNeeded => LocalizationService.FormatKey("CloudSaveStateDownloadNeeded", diffs.Count),
            CloudSaveComparisonState.Conflict => LocalizationService.FormatKey("CloudSaveStateConflict", diffs.Count),
            _ => LocalizationService.TranslateKey("CloudSaveStateUnavailable")
        };

        return new CloudSaveComparison(
            Provider,
            state,
            localFp.ToSummary(localLabel),
            remoteFp.ToSummary(remoteGameDir),
            diffs,
            summary);
    }

    public async Task<CloudSaveSyncResult> SyncAsync(
        CloudSaveSyncContext context,
        CloudSaveResolution resolution,
        string? preSyncSnapshotId,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        if (resolution == CloudSaveResolution.Skip)
        {
            return new CloudSaveSyncResult(true, CloudSaveComparisonState.Conflict, "Skipped", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveSyncSkipped"), now);
        }

        if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory))
        {
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.NotConfigured, "None", preSyncSnapshotId,
                LocalizationService.TranslateKey("CloudSaveNoLocalFolder"), now);
        }

        var targetRoot = context.Config.TargetFolderRoot.Trim();
        if (!Path.IsPathFullyQualified(targetRoot) || !Directory.Exists(targetRoot))
        {
            return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", preSyncSnapshotId,
                LocalizationService.FormatKey("CloudSaveLocalFolderUnavailable", targetRoot), now);
        }

        ValidateTargetFolderSafety(targetRoot, context.LocalSaveDirectory, context.ApplicationDataRoot);
        SavePathSafety.EnsureNoReparsePoints(targetRoot);
        var gameSlotRoot = Path.Combine(targetRoot, SanitizeSlotSegment(context.GameStableId));
        var remoteFilesDir = Path.Combine(gameSlotRoot, "files");

        if (resolution == CloudSaveResolution.KeepLocalUpload)
        {
            if (string.IsNullOrWhiteSpace(context.LocalSaveDirectory) || !Directory.Exists(context.LocalSaveDirectory))
                throw new DirectoryNotFoundException(LocalizationService.TranslateKey("CloudSaveLocalMissing"));

            var localFp = await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct);
            Directory.CreateDirectory(gameSlotRoot);
            SavePathSafety.EnsureNoReparsePoints(gameSlotRoot);
            await MirrorDirectoryAtomicallyAsync(context.LocalSaveDirectory, remoteFilesDir, ct);
            var manifest = new SyncFolderManifest(1, context.GameStableId, context.Game.Title, now,
                localFp.ManifestHash, localFp.Files.Count, localFp.TotalBytes, localFp.Files.Values.ToArray());
            await WriteManifestAtomicallyAsync(Path.Combine(gameSlotRoot, "sync-manifest.json"), manifest, ct);

            return new CloudSaveSyncResult(true, CloudSaveComparisonState.UpToDate, "Upload", preSyncSnapshotId,
                LocalizationService.FormatKey("CloudSaveUploadedCount", localFp.Files.Count), now,
                UpdatedBaseManifestHash: localFp.ManifestHash);
        }

        if (resolution == CloudSaveResolution.UseRemoteDownload)
        {
            if (!Directory.Exists(remoteFilesDir))
                throw new DirectoryNotFoundException(LocalizationService.TranslateKey("CloudSaveRemoteEmpty"));

            var remoteFp = await SaveFolderFingerprinter.ComputeAsync(remoteFilesDir, ct);
            Directory.CreateDirectory(context.LocalSaveDirectory);
            SavePathSafety.EnsureNoReparsePoints(context.LocalSaveDirectory);
            await SyncDirectoryIntoLiveTargetAsync(remoteFilesDir, context.LocalSaveDirectory, remoteFp.Files.Keys, ct);
            var verifiedLocal = await SaveFolderFingerprinter.ComputeAsync(context.LocalSaveDirectory, ct);

            return new CloudSaveSyncResult(true, CloudSaveComparisonState.UpToDate, "Download", preSyncSnapshotId,
                LocalizationService.FormatKey("CloudSaveDownloadedCount", remoteFp.Files.Count), now,
                UpdatedBaseManifestHash: verifiedLocal.ManifestHash);
        }

        return new CloudSaveSyncResult(false, CloudSaveComparisonState.Unavailable, "None", preSyncSnapshotId,
            LocalizationService.TranslateKey("CloudSaveStateUnavailable"), now);
    }

    public static async Task<string> ExportPortableZipAsync(
        Game game,
        string gameStableId,
        string localSaveDirectory,
        string destinationZipPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localSaveDirectory) || !Directory.Exists(localSaveDirectory))
            throw new DirectoryNotFoundException(LocalizationService.TranslateKey("CloudSaveLocalMissing"));

        var fp = await SaveFolderFingerprinter.ComputeAsync(localSaveDirectory, ct);
        if (fp.Files.Count == 0)
            throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveLocalEmpty"));

        var destFull = Path.GetFullPath(destinationZipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
        var tempZip = destFull + ".pending-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var manifest = new SyncFolderManifest(1, gameStableId, game.Title, DateTimeOffset.UtcNow,
                fp.ManifestHash, fp.Files.Count, fp.TotalBytes, fp.Files.Values.ToArray());

            await using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var digest in fp.Files.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    var sourceFile = SavePathSafety.GetSafeChildPath(localSaveDirectory, digest.RelativePath);
                    var entry = archive.CreateEntry("files/" + digest.RelativePath, CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await using var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await input.CopyToAsync(entryStream, ct);
                }

                var manifestEntry = archive.CreateEntry("save-manifest.json", CompressionLevel.Optimal);
                await using var manifestStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonOptions, ct);
            }

            File.Move(tempZip, destFull, overwrite: true);
            return fp.ManifestHash;
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    public static async Task<int> ImportPortableZipAsync(
        string sourceZipPath,
        string localSaveDirectory,
        CancellationToken ct = default)
    {
        if (!File.Exists(sourceZipPath))
            throw new FileNotFoundException(LocalizationService.TranslateKey("CloudSaveZipNotFound"), sourceZipPath);

        Directory.CreateDirectory(localSaveDirectory);
        SavePathSafety.EnsureNoReparsePoints(localSaveDirectory);

        var staging = Path.Combine(Path.GetTempPath(), "ll-savezip-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            SyncFolderManifest? manifest;
            await using (var fs = new FileStream(sourceZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false))
            {
                var manifestEntry = archive.GetEntry("save-manifest.json")
                    ?? throw new InvalidDataException(LocalizationService.TranslateKey("CloudSaveZipInvalidManifest"));
                if (manifestEntry.Length > MaxManifestBytes)
                    throw new InvalidDataException(LocalizationService.TranslateKey("CloudSaveZipInvalidManifest"));
                await using (var ms = manifestEntry.Open())
                {
                    using var mem = new MemoryStream();
                    var mBuf = new byte[32 * 1024];
                    int mRead;
                    while ((mRead = await ms.ReadAsync(mBuf, ct)) > 0)
                    {
                        if (mem.Length + mRead > MaxManifestBytes)
                            throw new InvalidDataException(LocalizationService.TranslateKey("CloudSaveZipInvalidManifest"));
                        mem.Write(mBuf, 0, mRead);
                    }
                    mem.Position = 0;
                    manifest = await JsonSerializer.DeserializeAsync<SyncFolderManifest>(mem, JsonOptions, ct);
                }
                if (manifest is null || manifest.FormatVersion != 1 || manifest.Files is null
                    || manifest.Files.Count == 0 || manifest.Files.Count > SaveFolderFingerprinter.MaxFiles)
                    throw new InvalidDataException(LocalizationService.TranslateKey("CloudSaveZipInvalidManifest"));

                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalBytes = 0;
                var copyBuffer = new byte[64 * 1024];
                foreach (var expected in manifest.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (expected is null || string.IsNullOrWhiteSpace(expected.RelativePath)
                        || string.IsNullOrWhiteSpace(expected.Sha256)
                        || !seenPaths.Add(expected.RelativePath.Replace('\\', '/')))
                        throw new InvalidDataException(LocalizationService.TranslateKey("CloudSaveZipInvalidManifest"));

                    var zipEntry = archive.GetEntry("files/" + expected.RelativePath)
                        ?? throw new InvalidDataException(LocalizationService.FormatKey("CloudSaveZipMissingFile", expected.RelativePath));
                    var stagedFile = SavePathSafety.GetSafeChildPath(staging, expected.RelativePath);
                    SavePathSafety.CreateDirectoriesWithoutReparsePoints(staging, Path.GetDirectoryName(stagedFile)!);

                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    await using (var src = zipEntry.Open())
                    await using (var dst = new FileStream(stagedFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, copyBuffer.Length, FileOptions.Asynchronous))
                    {
                        int read;
                        while ((read = await src.ReadAsync(copyBuffer, ct)) > 0)
                        {
                            totalBytes = checked(totalBytes + read);
                            if (totalBytes > SaveFolderFingerprinter.MaxTotalBytes)
                                throw new InvalidDataException("The save archive exceeds the 2 GiB safety limit.");
                            sha.AppendData(copyBuffer, 0, read);
                            await dst.WriteAsync(copyBuffer.AsMemory(0, read), ct);
                        }
                    }

                    var actualSha = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actualSha, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(LocalizationService.FormatKey("CloudSaveZipCorruptFile", expected.RelativePath));
                }
            }

            await SyncDirectoryIntoLiveTargetAsync(staging, localSaveDirectory,
                manifest.Files.Select(f => f.RelativePath.Replace('\\', '/')), ct);
            return manifest.Files.Count;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    public static CloudSaveComparisonState ClassifyThreeWay(string localHash, string remoteHash, string? lastBaseHash)
    {
        var hasLocal = !string.IsNullOrEmpty(localHash);
        var hasRemote = !string.IsNullOrEmpty(remoteHash);
        if (!hasLocal && !hasRemote) return CloudSaveComparisonState.UpToDate;
        if (string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
            return CloudSaveComparisonState.UpToDate;
        if (hasLocal && !hasRemote) return CloudSaveComparisonState.UploadNeeded;
        if (!hasLocal && hasRemote) return CloudSaveComparisonState.DownloadNeeded;

        if (!string.IsNullOrEmpty(lastBaseHash))
        {
            var localChanged = !string.Equals(localHash, lastBaseHash, StringComparison.OrdinalIgnoreCase);
            var remoteChanged = !string.Equals(remoteHash, lastBaseHash, StringComparison.OrdinalIgnoreCase);
            if (localChanged && !remoteChanged) return CloudSaveComparisonState.UploadNeeded;
            if (!localChanged && remoteChanged) return CloudSaveComparisonState.DownloadNeeded;
        }
        return CloudSaveComparisonState.Conflict;
    }

    private static string GetRemoteGameFilesDir(string targetRoot, string gameStableId) =>
        Path.Combine(targetRoot, SanitizeSlotSegment(gameStableId), "files");

    private static string SanitizeSlotSegment(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((raw ?? "game").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "game" : cleaned;
    }

    private static void ValidateTargetFolderSafety(string targetRoot, string localSaveDirectory, string applicationDataRoot)
    {
        var targetFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        var driveRoot = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(targetFull) ?? "");
        if (string.Equals(targetFull, driveRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(LocalizationService.FormatKey("CloudSaveLocalFolderUnavailable", targetRoot));
        if (!string.IsNullOrWhiteSpace(applicationDataRoot) && SavePathSafety.IsWithin(targetFull, applicationDataRoot))
            throw new InvalidOperationException(LocalizationService.FormatKey("CloudSaveLocalFolderUnavailable", targetRoot));
        if (!string.IsNullOrWhiteSpace(localSaveDirectory) && Path.IsPathFullyQualified(localSaveDirectory))
        {
            var localFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localSaveDirectory));
            if (SavePathSafety.IsWithin(targetFull, localFull) || SavePathSafety.IsWithin(localFull, targetFull))
                throw new InvalidOperationException(LocalizationService.FormatKey("CloudSaveLocalFolderUnavailable", targetRoot));
        }
    }

    private static async Task MirrorDirectoryAtomicallyAsync(string sourceDir, string targetDir, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(targetDir)!;
        Directory.CreateDirectory(parent);
        var staging = targetDir + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);
        try
        {
            await CopyFilesIntoTargetAsync(sourceDir, staging, ct);
            var backup = targetDir + ".prev-" + Guid.NewGuid().ToString("N")[..8];
            if (Directory.Exists(targetDir))
                Directory.Move(targetDir, backup);
            try
            {
                Directory.Move(staging, targetDir);
            }
            catch
            {
                if (!Directory.Exists(targetDir) && Directory.Exists(backup))
                    Directory.Move(backup, targetDir);
                throw;
            }
            try
            {
                if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("CloudSaveSync", "Failed deleting temporary previous cloud sync directory", error);
            }
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
        }
    }

    private static async Task SyncDirectoryIntoLiveTargetAsync(
        string sourceRoot,
        string targetRoot,
        IEnumerable<string> expectedRelativePaths,
        CancellationToken ct)
    {
        await CopyFilesIntoTargetAsync(sourceRoot, targetRoot, ct);

        // Remove stale local files that are no longer present in the remote/ZIP snapshot so 3-way hashes match.
        var expectedSet = new HashSet<string>(
            expectedRelativePaths.Select(p => p.Replace('\\', '/')),
            StringComparer.OrdinalIgnoreCase);
        var dstFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        foreach (var existingFile in EnumerateFilesSafely(dstFull, ct))
        {
            var rel = Path.GetRelativePath(dstFull, existingFile).Replace('\\', '/');
            if (!expectedSet.Contains(rel))
                File.Delete(existingFile);
        }
    }

    private static IEnumerable<string> EnumerateFilesSafely(string root, CancellationToken ct)
    {
        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((root, 0));
        var count = 0;
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            if (current.Depth > 64)
                throw new InvalidDataException("Save folders are nested too deeply.");
            SavePathSafety.EnsureNoReparsePoints(current.Dir);

            foreach (var entry in Directory.EnumerateFileSystemEntries(current.Dir))
            {
                ct.ThrowIfCancellationRequested();
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("A save folder contains a symbolic link or junction.");
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    pending.Push((entry, current.Depth + 1));
                    continue;
                }
                count++;
                if (count > SaveFolderFingerprinter.MaxFiles)
                    throw new InvalidDataException("The save folder contains too many files.");
                yield return entry;
            }
        }
    }

    private static async Task CopyFilesIntoTargetAsync(string sourceRoot, string targetRoot, CancellationToken ct)
    {
        var srcFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        var dstFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
        SavePathSafety.EnsureNoReparsePoints(srcFull);
        SavePathSafety.EnsureNoReparsePoints(dstFull);

        long totalBytes = 0;
        foreach (var file in EnumerateFilesSafely(srcFull, ct))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            totalBytes = checked(totalBytes + info.Length);
            if (totalBytes > SaveFolderFingerprinter.MaxTotalBytes)
                throw new InvalidDataException("The save folder exceeds the 2 GiB safety limit.");

            var relative = Path.GetRelativePath(srcFull, file);
            var destFile = SavePathSafety.GetSafeChildPath(dstFull, relative);
            var destDir = Path.GetDirectoryName(destFile)!;
            SavePathSafety.CreateDirectoriesWithoutReparsePoints(dstFull, destDir);

            var tempFile = destFile + ".lltmp-" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                await using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                {
                    await input.CopyToAsync(output, ct);
                }
                File.SetLastWriteTimeUtc(tempFile, info.LastWriteTimeUtc);
                File.Move(tempFile, destFile, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }
    }

    private static async Task WriteManifestAtomicallyAsync(string manifestPath, SyncFolderManifest manifest, CancellationToken ct)
    {
        var temp = manifestPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(fs, manifest, JsonOptions, ct);
            File.Move(temp, manifestPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }
}
