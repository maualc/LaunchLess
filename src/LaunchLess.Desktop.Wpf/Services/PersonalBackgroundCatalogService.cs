using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Services;

/// <summary>
/// Scans the user's personal backgrounds folder recursively off the UI thread with bounded depth and item counts,
/// and decodes full-screen images (capped at 1920 px without upscaling) and thumbnails through bounded LRU caches.
/// </summary>
internal static class PersonalBackgroundCatalogService
{
    public const string FolderPreferenceKey = PersonalBackgroundScannerCore.FolderPreferenceKey;
    public const int DefaultMaxDepth = PersonalBackgroundScannerCore.DefaultMaxDepth;
    public const int DefaultMaxItems = PersonalBackgroundScannerCore.DefaultMaxItems;
    public const int MaxFullDecodeWidth = PersonalBackgroundScannerCore.MaxFullDecodeWidth;
    public const int MaxFullCacheEntries = PersonalBackgroundScannerCore.MaxFullCacheEntries;
    public const int MaxThumbnailCacheEntries = PersonalBackgroundScannerCore.MaxThumbnailCacheEntries;
    private const long MaxFileBytes = 64L * 1024 * 1024;

    private static readonly object CacheLock = new();
    private static readonly LinkedList<(string Key, BitmapSource Image)> FullLru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> FullIndex = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Key, BitmapSource Image)> ThumbLru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> ThumbIndex = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The default managed personal backgrounds folder under AppData, untouched by app updates.</summary>
    public static string DefaultFolder(string appDataRoot) => PersonalBackgroundScannerCore.DefaultFolder(appDataRoot);

    /// <summary>Resolves the active personal backgrounds folder (custom user preference when valid, otherwise default managed folder).</summary>
    public static string ResolveFolder(string appDataRoot, string? configuredFolder) => PersonalBackgroundScannerCore.ResolveFolder(appDataRoot, configuredFolder);

    public static bool IsSupportedImageFile(string? path) => PersonalBackgroundScannerCore.IsSupportedImageFile(path);

    /// <summary>Scans <paramref name="rootFolder"/> recursively off the UI thread with bounded depth and count.</summary>
    public static Task<IReadOnlyList<PersonalBackgroundItem>> ScanAsync(
        string rootFolder,
        int maxDepth = DefaultMaxDepth,
        int maxItems = DefaultMaxItems,
        CancellationToken cancellationToken = default) =>
        PersonalBackgroundScannerCore.ScanAsync(rootFolder, maxDepth, maxItems, cancellationToken);

    public static IReadOnlyList<PersonalBackgroundItem> Scan(
        string rootFolder,
        int maxDepth = DefaultMaxDepth,
        int maxItems = DefaultMaxItems,
        CancellationToken cancellationToken = default) =>
        PersonalBackgroundScannerCore.Scan(rootFolder, maxDepth, maxItems, cancellationToken);

    /// <summary>Decodes a full background image off the UI thread, capped at 1920 px without upscaling, in an 8-item LRU cache.</summary>
    public static Task<BitmapSource?> LoadFullImageAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<BitmapSource?>(null);
        return Task.Run(() => DecodeWithCache(path, MaxFullDecodeWidth, FullLru, FullIndex, MaxFullCacheEntries), cancellationToken);
    }

    /// <summary>Decodes a thumbnail off the UI thread, capped at <paramref name="maxWidth"/> without upscaling, in a bounded LRU cache.</summary>
    public static Task<BitmapSource?> LoadThumbnailAsync(string? path, int maxWidth = 240, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult<BitmapSource?>(null);
        var width = Math.Clamp(maxWidth, 64, 480);
        return Task.Run(() => DecodeWithCache(path, width, ThumbLru, ThumbIndex, MaxThumbnailCacheEntries), cancellationToken);
    }

    public static int CachedFullImageCount
    {
        get { lock (CacheLock) return FullLru.Count; }
    }

    public static void ClearCaches()
    {
        lock (CacheLock)
        {
            FullLru.Clear();
            FullIndex.Clear();
            ThumbLru.Clear();
            ThumbIndex.Clear();
        }
    }

    private static BitmapSource? DecodeWithCache(
        string path,
        int maxDecodeWidth,
        LinkedList<(string Key, BitmapSource Image)> lru,
        Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> index,
        int capacity)
    {
        string fullPath;
        long stamp;
        try
        {
            fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length is <= 0 or > MaxFileBytes) return null;
            stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var cacheKey = $"{fullPath}|{stamp}|{maxDecodeWidth}";
        lock (CacheLock)
        {
            if (index.TryGetValue(cacheKey, out var node))
            {
                lru.Remove(node);
                lru.AddFirst(node);
                return node.Value.Image;
            }
        }

        var decoded = DecodeBounded(fullPath, maxDecodeWidth);
        if (decoded is null) return null;

        lock (CacheLock)
        {
            if (index.TryGetValue(cacheKey, out var existing))
            {
                lru.Remove(existing);
                lru.AddFirst(existing);
                return existing.Value.Image;
            }
            var node = new LinkedListNode<(string Key, BitmapSource Image)>((cacheKey, decoded));
            lru.AddFirst(node);
            index[cacheKey] = node;
            while (lru.Count > capacity)
            {
                var last = lru.Last!;
                lru.RemoveLast();
                index.Remove(last.Value.Key);
            }
        }
        return decoded;
    }

    private static BitmapSource? DecodeBounded(string fullPath, int maxDecodeWidth)
    {
        try
        {
            using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length is <= 0 or > MaxFileBytes) return null;
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);

            using var probeStream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(probeStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame is null || frame.PixelWidth <= 0 || frame.PixelHeight <= 0
                || frame.PixelWidth > 50000 || frame.PixelHeight > 50000
                || (long)frame.PixelWidth * frame.PixelHeight > 100_000_000L)
                return null;

            using var decodeStream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // Never upscale images smaller than maxDecodeWidth.
            if (frame.PixelWidth > maxDecodeWidth)
                image.DecodePixelWidth = maxDecodeWidth;
            image.StreamSource = decodeStream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }
}
