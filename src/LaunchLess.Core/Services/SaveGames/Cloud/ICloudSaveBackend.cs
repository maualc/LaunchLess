using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Desktop.Services.SaveGames.Cloud;

public sealed record CloudSaveSyncContext(
    Game Game,
    GameCopy? StoreCopy,
    string GameStableId,
    GameCloudSaveConfig Config,
    string LocalSaveDirectory,
    string ApplicationDataRoot);

public interface ICloudSaveBackend
{
    CloudSaveProviderKind Provider { get; }
    Task<CloudSaveComparison> InspectAsync(CloudSaveSyncContext context, CancellationToken ct = default);
    Task<CloudSaveSyncResult> SyncAsync(CloudSaveSyncContext context, CloudSaveResolution resolution, string? preSyncSnapshotId, CancellationToken ct = default);
}

public sealed record SaveFileDigest(string RelativePath, long Length, string Sha256, DateTimeOffset ModifiedAtUtc);

public sealed record SaveFolderFingerprint(
    IReadOnlyDictionary<string, SaveFileDigest> Files,
    string ManifestHash,
    DateTimeOffset? LatestModifiedUtc,
    long TotalBytes)
{
    public static SaveFolderFingerprint Empty { get; } = new(
        new Dictionary<string, SaveFileDigest>(FileSystemPaths.Comparer),
        "",
        null,
        0);

    public CloudSaveSideSummary ToSummary(string locationLabel) =>
        new(LatestModifiedUtc, Files.Count, TotalBytes, ManifestHash, locationLabel);
}

/// <summary>Computes deterministic SHA-256 fingerprints of save folders while enforcing SavePathSafety.</summary>
public static class SaveFolderFingerprinter
{
    public const int MaxFiles = 10_000;
    public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;

    public static async Task<SaveFolderFingerprint> ComputeAsync(string directory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return SaveFolderFingerprint.Empty;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        SavePathSafety.EnsureNoReparsePoints(root);

        var files = new SortedDictionary<string, SaveFileDigest>(FileSystemPaths.Comparer);
        long totalBytes = 0;
        DateTimeOffset? latestModified = null;
        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((root, 0));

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
                if (files.Count >= MaxFiles)
                    throw new InvalidDataException("The save folder contains too many files.");

                var info = new FileInfo(entry);
                totalBytes = checked(totalBytes + info.Length);
                if (totalBytes > MaxTotalBytes)
                    throw new InvalidDataException("The save folder exceeds the 2 GiB safety limit.");

                var relative = Path.GetRelativePath(root, entry).Replace(Path.DirectorySeparatorChar, '/');
                if (!OperatingSystem.IsWindows() && relative.Contains('\\'))
                    throw new InvalidDataException("A save filename uses a reserved path separator.");
                var sha = await ComputeFileSha256Async(entry, ct);
                var mod = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                if (latestModified is null || mod > latestModified) latestModified = mod;
                files[relative] = new SaveFileDigest(relative, info.Length, sha, mod);
            }
        }

        if (files.Count == 0) return SaveFolderFingerprint.Empty;

        using var manifestHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in files.Values)
        {
            var line = Encoding.UTF8.GetBytes($"{entry.RelativePath}\0{entry.Length}\0{entry.Sha256}\n");
            manifestHash.AppendData(line);
        }
        var hex = Convert.ToHexString(manifestHash.GetHashAndReset()).ToLowerInvariant();
        return new SaveFolderFingerprint(files, hex, latestModified, totalBytes);
    }

    public static IReadOnlyList<string> DiffRelativePaths(SaveFolderFingerprint left, SaveFolderFingerprint right)
    {
        var allKeys = new SortedSet<string>(left.Files.Keys, FileSystemPaths.Comparer);
        allKeys.UnionWith(right.Files.Keys);
        var diffs = new List<string>();
        foreach (var key in allKeys)
        {
            var hasLeft = left.Files.TryGetValue(key, out var l);
            var hasRight = right.Files.TryGetValue(key, out var r);
            if (!hasLeft || !hasRight || !string.Equals(l!.Sha256, r!.Sha256, StringComparison.OrdinalIgnoreCase))
                diffs.Add(key);
        }
        return diffs;
    }

    public static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct = default)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            sha.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }
}
