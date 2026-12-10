using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Core.Services.Media;

/// <summary>
/// Extracts embedded cover art from local audio tracks or discovers sibling folder cover art
/// (cover.jpg, folder.jpg, front.png, etc.), caching extracted artwork into a profile cache directory.
/// </summary>
public sealed class CoreMusicArtworkService
{
    private static readonly string[] SiblingCoverNames =
    [
        "cover.jpg",
        "cover.jpeg",
        "cover.png",
        "folder.jpg",
        "folder.jpeg",
        "folder.png",
        "front.jpg",
        "front.jpeg",
        "front.png",
        "album.jpg",
        "album.jpeg",
        "album.png"
    ];

    private readonly string _cacheDirectory;
    private readonly ConcurrentDictionary<string, string?> _memoryCache = new(StringComparer.OrdinalIgnoreCase);

    public string CacheDirectory => _cacheDirectory;

    public CoreMusicArtworkService(string profileCacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileCacheDirectory))
            throw new ArgumentException("Cache directory must be specified.", nameof(profileCacheDirectory));
        _cacheDirectory = Path.Combine(profileCacheDirectory, "music-artwork");
    }

    public Task<string?> ResolveArtworkPathAsync(string? trackPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => ResolveArtworkPath(trackPath), cancellationToken);
    }

    public string? ResolveArtworkPath(string? trackPath)
    {
        if (string.IsNullOrWhiteSpace(trackPath)) return null;

        string normalizedPath;
        long lastWriteTicks;
        try
        {
            if (!File.Exists(trackPath)) return null;
            normalizedPath = Path.GetFullPath(trackPath);
            lastWriteTicks = File.GetLastWriteTimeUtc(normalizedPath).Ticks;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var cacheKey = $"{normalizedPath}|{lastWriteTicks}";
        if (_memoryCache.TryGetValue(cacheKey, out var existing))
        {
            if (existing is null || File.Exists(existing))
                return existing;
        }

        var resolved = TryExtractAndCacheEmbedded(normalizedPath, lastWriteTicks)
            ?? TryFindSiblingArtwork(normalizedPath);

        if (_memoryCache.Count >= 512)
            _memoryCache.Clear();
        _memoryCache[cacheKey] = resolved;
        return resolved;
    }

    public void ClearMemoryCache() => _memoryCache.Clear();

    private string? TryExtractAndCacheEmbedded(string normalizedTrackPath, long lastWriteTicks)
    {
        try
        {
            var hash = ComputeCacheHash(normalizedTrackPath, lastWriteTicks);
            var jpgPath = Path.Combine(_cacheDirectory, $"{hash}.jpg");
            if (File.Exists(jpgPath)) return jpgPath;
            var pngPath = Path.Combine(_cacheDirectory, $"{hash}.png");
            if (File.Exists(pngPath)) return pngPath;

            var artwork = CoreAudioTagReader.ReadArtwork(normalizedTrackPath);
            if (artwork.Picture is not { Length: >= 8 } bytes) return null;
            if (bytes.Length > CoreAudioTagReader.MaximumArtworkBytes) return null;

            var extension = DetectImageExtension(bytes);
            if (extension is null) return null;

            Directory.CreateDirectory(_cacheDirectory);
            var targetPath = Path.Combine(_cacheDirectory, $"{hash}{extension}");
            if (!File.Exists(targetPath))
            {
                var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(tempPath, bytes);
                    File.Move(tempPath, targetPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    if (!File.Exists(targetPath)) return null;
                }
            }
            return targetPath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryFindSiblingArtwork(string normalizedTrackPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(normalizedTrackPath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;

            var filesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (!string.IsNullOrEmpty(name))
                    filesByName.TryAdd(name, file);
            }

            foreach (var candidateName in SiblingCoverNames)
            {
                if (filesByName.TryGetValue(candidateName, out var candidatePath) && IsValidImageFile(candidatePath))
                    return candidatePath;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return null;
    }

    private static bool IsValidImageFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 8 || info.Length > CoreAudioTagReader.MaximumArtworkBytes)
                return false;
            Span<byte> header = stackalloc byte[12];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var read = stream.Read(header);
            return read >= 8 && DetectImageExtension(header[..read]) is not null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string? DetectImageExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return ".png";
        return null;
    }

    private static string ComputeCacheHash(string normalizedPath, long lastWriteTicks)
    {
        var input = Encoding.UTF8.GetBytes($"{normalizedPath.ToUpperInvariant()}|{lastWriteTicks}");
        var digest = SHA256.HashData(input);
        return Convert.ToHexString(digest[..12]).ToLowerInvariant();
    }
}
