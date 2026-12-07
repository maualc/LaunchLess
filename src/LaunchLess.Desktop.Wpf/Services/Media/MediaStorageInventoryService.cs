using LaunchLess.Desktop.Infrastructure;
using System.IO;

namespace LaunchLess.Desktop.Services.Media;

public sealed record MediaStorageRootUsage(string RootPath, bool IsActive, long OriginalBytes, long ThumbnailBytes,
    long TemporaryBytes, IReadOnlyDictionary<GameMediaKind, long> OriginalBytesByKind, long TotalBytes);

public sealed record MediaStorageUsage(string ActiveRoot, long ActiveRootLimitBytes, long ActiveRootUsedBytes,
    long ActiveRootAvailableBytes, long AllKnownRootsUsedBytes, IReadOnlyList<MediaStorageRootUsage> Roots,
    IReadOnlyList<string> InaccessibleRoots);

public sealed record MediaCleanupPreview(GameMediaKind Kind, int AssetCount, long BytesToFree, int ProtectedAssetsKept);
public sealed record MediaCleanupResult(GameMediaKind Kind, int AssetsCleared, int FilesDeleted, long BytesFreed,
    int ProtectedAssetsKept, int FilesRetainedAfterError);

public sealed class MediaStorageInventoryService(LibraryStore store)
{
    public Task<MediaStorageUsage> GetUsageAsync(CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        var knownRoots = await MediaStorageSettings.GetManagedRootsAsync(store, cancellationToken);
        var activeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(await MediaStorageSettings.GetRootAsync(store, cancellationToken)));
        var entries = await store.GetMediaStorageEntriesAsync(cancellationToken);
        var kindsByPath = entries.Where(entry => entry.StorageKind == MediaStorageKind.Managed && !string.IsNullOrWhiteSpace(entry.LocalPath))
            .GroupBy(entry => NormalizePath(entry.LocalPath!), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Kind).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        var kindsByHash = entries.Where(entry => entry.StorageKind == MediaStorageKind.Managed && !string.IsNullOrWhiteSpace(entry.ContentHash))
            .GroupBy(entry => entry.ContentHash!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Kind).Distinct().ToArray(), StringComparer.OrdinalIgnoreCase);
        var roots = new List<MediaStorageRootUsage>();
        var inaccessible = new List<string>();

        foreach (var root in knownRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            if (!MediaFileStore.IsSafeExistingStorageRoot(root)) { inaccessible.Add(root); continue; }
            var originals = 0L; var thumbnails = 0L; var temporary = 0L;
            var byKind = Enum.GetValues<GameMediaKind>().ToDictionary(kind => kind, _ => 0L);
            var hashBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var originalsRoot = Path.Combine(root, "Originals");
            var thumbnailsRoot = Path.Combine(root, "Thumbnails");
            var temporaryRoot = Path.Combine(root, "Temporary");

            foreach (var path in TryEnumerateFiles(originalsRoot, root, inaccessible))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSafeOwnedOriginal(path)) continue;
                if (!TryGetLength(path, root, inaccessible, out var length)) continue;
                originals = checked(originals + length);
                var hash = Path.GetFileNameWithoutExtension(path);
                hashBytes[hash] = checked(hashBytes.GetValueOrDefault(hash) + length);
                if (kindsByPath.TryGetValue(NormalizePath(path), out var pathKinds) && pathKinds.Length == 1)
                    byKind[pathKinds[0]] = checked(byKind[pathKinds[0]] + length);
            }

            foreach (var path in TryEnumerateFiles(thumbnailsRoot, root, inaccessible))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSafeThumbnail(path)) continue;
                if (!TryGetLength(path, root, inaccessible, out var length)) continue;
                thumbnails = checked(thumbnails + length);
                var hash = Path.GetFileName(path)[..64];
                if (kindsByHash.TryGetValue(hash, out var hashKinds) && hashKinds.Length == 1)
                    byKind[hashKinds[0]] = checked(byKind[hashKinds[0]] + length);
            }

            foreach (var path in TryEnumerateFiles(temporaryRoot, root, inaccessible))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSafeTemporary(path)) continue;
                if (TryGetLength(path, root, inaccessible, out var length)) temporary = checked(temporary + length);
            }

            roots.Add(new MediaStorageRootUsage(root, string.Equals(root, activeRoot, StringComparison.OrdinalIgnoreCase),
                originals, thumbnails, temporary, byKind, checked(originals + thumbnails + temporary)));
        }
        var youtubeClips = GetYouTubeClips(inaccessible);
        if (youtubeClips.Count != 0)
        {
            var bytes = youtubeClips.Sum(clip => clip.Length);
            var byKind = Enum.GetValues<GameMediaKind>().ToDictionary(kind => kind, kind => kind == GameMediaKind.Trailer ? bytes : 0L);
            roots.Add(new MediaStorageRootUsage(YouTubeCacheRoot, false, bytes, 0, 0, byKind, bytes));
        }
        var active = roots.FirstOrDefault(root => root.IsActive);
        var activeBytes = active?.TotalBytes ?? 0;
        var limit = MediaStorageSettings.DefaultMaximumCacheBytes;
        return new MediaStorageUsage(activeRoot, limit, activeBytes, Math.Max(0, limit - activeBytes),
            roots.Sum(root => root.TotalBytes), roots, inaccessible);
    }, cancellationToken);

    public Task<MediaCleanupPreview> PreviewCleanupAsync(GameMediaKind kind, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var roots = await ExistingManagedRootsAsync(cancellationToken);
            var preview = await store.GetMediaCacheCleanupPreviewAsync(kind, roots, cancellationToken);
            var clips = kind == GameMediaKind.Trailer ? GetYouTubeClips([]) : [];
            return new MediaCleanupPreview(kind, preview.AssetCount + clips.Count,
                preview.OriginalBytes + clips.Sum(clip => clip.Length), preview.ProtectedAssetCount);
        }, cancellationToken);

    public Task<MediaCleanupResult> ClearCachedContentAsync(GameMediaKind kind, CancellationToken cancellationToken = default) =>
        Task.Run(() => ClearCachedContentCoreAsync(kind, cancellationToken), cancellationToken);

    private async Task<MediaCleanupResult> ClearCachedContentCoreAsync(GameMediaKind kind, CancellationToken ct)
    {
        var roots = await ExistingManagedRootsAsync(ct);
        var gates = roots.Select(root => MediaFileStore.GetGateForRoot(root))
            .Distinct().ToArray();
        foreach (var gate in gates) await gate.WaitAsync(ct);
        try
        {
            var rootsToClear = roots.Where(root => SafeDirectoryExists(Path.Combine(root, "Originals"))).ToArray();
            var preview = await store.GetMediaCacheCleanupPreviewAsync(kind, rootsToClear, ct);
            var freed = 0L; var deleted = 0; var failures = 0;
            bool TryDeleteOriginal(string path)
            {
                var root = rootsToClear.FirstOrDefault(candidate => IsWithin(Path.Combine(candidate, "Originals"), path));
                if (root is null || !IsSafeOwnedOriginalPath(root, path, Path.GetFileNameWithoutExtension(path))) { failures++; return false; }
                try
                {
                    if (!File.Exists(path)) return true;
                    var size = new FileInfo(path).Length;
                    File.Delete(path); freed = checked(freed + size); deleted++;
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { failures++; return false; }
            }
            var plan = await store.ClearManagedMediaCacheAsync(kind, rootsToClear, TryDeleteOriginal, ct);
            foreach (var root in roots)
            {
                var thumbnailsRoot = Path.Combine(root, "Thumbnails");
                if (!SafeDirectoryExists(thumbnailsRoot)) continue;
                foreach (var hash in plan.ThumbnailHashes)
                foreach (var path in Directory.EnumerateFiles(thumbnailsRoot, hash + "-*.png", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!IsSafeThumbnail(path)) { failures++; continue; }
                    try
                    {
                        var size = new FileInfo(path).Length;
                        File.Delete(path); freed = checked(freed + size); deleted++;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { failures++; }
                }
            }
            var assetsCleared = plan.AssetCount;
            if (kind == GameMediaKind.Trailer)
            {
                var youtubeGate = MediaFileStore.GetGateForRoot(YouTubeCacheRoot);
                var acquireYoutubeGate = !gates.Contains(youtubeGate);
                if (acquireYoutubeGate) await youtubeGate.WaitAsync(ct);
                try
                {
                    foreach (var clip in GetYouTubeClips([]))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            File.Delete(clip.Path);
                            freed = checked(freed + clip.Length);
                            deleted++;
                            assetsCleared++;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failures++; }
                    }
                }
                finally { if (acquireYoutubeGate) youtubeGate.Release(); }
            }
            return new MediaCleanupResult(kind, assetsCleared, deleted, freed, preview.ProtectedAssetCount, failures);
        }
        finally
        {
            for (var index = gates.Length - 1; index >= 0; index--) gates[index].Release();
        }
    }

    private string YouTubeCacheRoot => YouTubeTrailerPreviewService.CacheRootFor(store.DatabasePath);

    private List<(string Path, long Length)> GetYouTubeClips(ICollection<string> inaccessible)
    {
        var root = YouTubeCacheRoot;
        var clips = new List<(string Path, long Length)>();
        foreach (var path in TryEnumerateFiles(root, root, inaccessible))
            if (YouTubeTrailerPreviewService.IsCompletedClip(path) && IsSafeOwnedOriginal(path)
                && TryGetLength(path, root, inaccessible, out var length)) clips.Add((path, length));
        return clips;
    }

    private async Task<string[]> ExistingManagedRootsAsync(CancellationToken ct)
    {
        var roots = await MediaStorageSettings.GetManagedRootsAsync(store, ct);
        return roots.Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(MediaFileStore.IsSafeExistingStorageRoot).ToArray();
    }

    private static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SafeDirectoryExists(string path) => MediaFileStore.IsSafeExistingStorageRoot(path);

    private static string[] TryEnumerateFiles(string folder, string root, ICollection<string> inaccessible)
    {
        if (!SafeDirectoryExists(folder)) return [];
        try { return Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (!inaccessible.Contains(root, StringComparer.OrdinalIgnoreCase)) inaccessible.Add(root);
            return [];
        }
    }

    private static bool TryGetLength(string path, string root, ICollection<string> inaccessible, out long length)
    {
        try { length = new FileInfo(path).Length; return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            length = 0;
            if (!inaccessible.Contains(root, StringComparer.OrdinalIgnoreCase)) inaccessible.Add(root);
            return false;
        }
    }

    private static bool IsSafeOwnedOriginal(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            var stem = Path.GetFileNameWithoutExtension(name);
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && stem.Length == 64 && stem.All(Uri.IsHexDigit)
                && Path.GetExtension(path) is ".png" or ".jpg" or ".bmp" or ".gif" or ".mp4" or ".webm" or ".lltrailer";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private static bool IsSafeOwnedOriginalPath(string root, string path, string hash) =>
        IsWithin(Path.Combine(root, "Originals"), path)
        && string.Equals(Path.GetFileNameWithoutExtension(path), hash, StringComparison.OrdinalIgnoreCase)
        && IsSafeOwnedOriginal(path) && SafeDirectoryExists(Path.Combine(root, "Originals"));

    private static bool IsSafeThumbnail(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || !name.EndsWith(".png", StringComparison.Ordinal)
                || name.Length < 70 || name[64] != '-' || !name.AsSpan(0, 64).ToString().All(Uri.IsHexDigit)) return false;
            return int.TryParse(name.AsSpan(65, name.Length - 69), out var size) && size is >= 16 and <= 1024;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private static bool IsSafeTemporary(string path)
    {
        try
        {
            var name = Path.GetFileName(path);
            var suffix = name.EndsWith(".download.part", StringComparison.Ordinal) ? ".download.part" : ".part";
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
                && name.EndsWith(suffix, StringComparison.Ordinal) && name.Length == 32 + suffix.Length
                && name.AsSpan(0, 32).ToString().All(Uri.IsHexDigit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private static bool IsWithin(string root, string candidate)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(candidate));
        return relative != "." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }
}
