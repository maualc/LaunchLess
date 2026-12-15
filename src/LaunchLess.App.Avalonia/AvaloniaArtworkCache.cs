using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

internal enum ArtworkLoadPriority
{
    High = 0,
    Normal = 1,
    Low = 2
}

/// <summary>
/// Loads local or remote (Steam/Epic/GOG/metadata CDN) game covers, heroes, logos, and news/offer imagery
/// for Avalonia. Uses a byte-budgeted LRU memory cache with zero-I/O UI-thread fast lookup, priority-separated
/// off-UI-thread decoding/downloading, target cancellation on reuse/detach, fast direct Skia logo cropping
/// and off-thread blur rendering, TTL negative caching, and bounded disk caching.
/// </summary>
internal static class AvaloniaArtworkCache
{
    /// <summary>Unified portrait cover decode width for library grid, recently played, and startup preload.</summary>
    public const int LibraryCoverDecodeWidth = 260;

    /// <summary>Shared Console Mode decode widths to maximize LRU hit rate across Home, Library, Offers, and Game Page.</summary>
    public const int ConsoleCoverDecodeWidth = LibraryCoverDecodeWidth;
    public const int ConsoleLogoDecodeWidth = 680;
    public const int ConsoleHeroDecodeWidth = 1280;
    public const int ConsoleThumbnailDecodeWidth = 360;

    private const long MemoryBudgetBytes = 128L * 1024 * 1024;
    private const int MaxDiskCacheFiles = 4000;
    private const long MaxDiskCacheBytes = 512L * 1024 * 1024;
    private const long MissingLocalFileTtlMs = 15_000;
    private static readonly TimeSpan TransientFailureTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PermanentFailureTtl = TimeSpan.FromMinutes(5);

    private sealed record CacheEntry(string Key, string FastKey, Bitmap Bitmap, long EstimatedBytes);

    private sealed class ImageLoadState
    {
        public readonly object Sync = new();
        public long Generation;
        public CancellationTokenSource? CurrentCts;
        public bool DetachHooked;
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly int MaxDecodeWorkers = Math.Clamp(Environment.ProcessorCount / 2, 3, 6);
    private static readonly SemaphoreSlim DownloadGate = new(6, 6);
    private static readonly SemaphoreSlim LowPriorityDownloadGate = new(2, 2);
    private static readonly SemaphoreSlim DecodeGate = new(MaxDecodeWorkers, MaxDecodeWorkers);
    private static readonly SemaphoreSlim LowPriorityDecodeGate = new(2, 2);

    private static readonly object LruGate = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> LruIndex = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> FastMemoryIndex = new(StringComparer.Ordinal);
    private static readonly LinkedList<CacheEntry> LruList = new();
    private static long _retainedBytes;

    private static readonly ConditionalWeakTable<Image, ImageLoadState> ImageStates = new();
    private static readonly ConcurrentDictionary<string, DateTimeOffset> FailedUrls = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> MissingLocalFiles = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<string?>> InFlightDownloads = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> InFlightDecodes = new(StringComparer.Ordinal);
    private static readonly string DiskCacheDir = ResolveCacheDir();
    private static int _diskPruneScheduled;

    public static volatile bool LocalOnly;

    public static long RetainedMemoryBytes
    {
        get { lock (LruGate) return _retainedBytes; }
    }

    public static int RetainedBitmapCount
    {
        get { lock (LruGate) return LruIndex.Count; }
    }

    static AvaloniaArtworkCache()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(ProductIdentity.UserAgent("Artwork"));
    }

    private static string ResolveCacheDir()
    {
        var xdgCache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        var baseDir = !string.IsNullOrWhiteSpace(xdgCache)
            ? xdgCache
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        return Path.Combine(baseDir, "launchless", "artwork");
    }

    /// <summary>Clears retained decoded bitmaps (e.g. on minimize-to-tray or profile switch).</summary>
    public static void Clear()
    {
        lock (LruGate)
        {
            LruIndex.Clear();
            FastMemoryIndex.Clear();
            LruList.Clear();
            _retainedBytes = 0;
        }
        MissingLocalFiles.Clear();
    }

    /// <summary>Invalidates any cached entries referencing a local file that was replaced on disk.</summary>
    public static void InvalidateLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        MissingLocalFiles.TryRemove(path, out _);
        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { fullPath = path; }
        MissingLocalFiles.TryRemove(fullPath, out _);

        lock (LruGate)
        {
            var keysToRemove = new List<string>();
            foreach (var (k, node) in LruIndex)
            {
                if (k.Contains(path, StringComparison.Ordinal)
                    || k.Contains(fullPath, StringComparison.Ordinal)
                    || node.Value.FastKey.Contains(path, StringComparison.Ordinal))
                {
                    keysToRemove.Add(k);
                }
            }
            foreach (var key in keysToRemove)
            {
                if (!LruIndex.Remove(key, out var node)) continue;
                LruList.Remove(node);
                _retainedBytes -= node.Value.EstimatedBytes;
                if (FastMemoryIndex.TryGetValue(node.Value.FastKey, out var mapped)
                    && string.Equals(mapped, key, StringComparison.Ordinal))
                {
                    FastMemoryIndex.Remove(node.Value.FastKey);
                }
            }
        }
    }

    /// <summary>Cancels any pending asynchronous artwork load bound to <paramref name="target"/>.</summary>
    public static void CancelImageLoad(Image target)
    {
        if (!ImageStates.TryGetValue(target, out var state)) return;
        CancellationTokenSource? oldCts;
        lock (state.Sync)
        {
            state.Generation++;
            oldCts = state.CurrentCts;
            state.CurrentCts = null;
        }
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }
    }

    /// <summary>Schedules a one-time background disk cache pruning pass to keep cache bounded.</summary>
    public static void ScheduleDiskCachePrune()
    {
        if (Interlocked.Exchange(ref _diskPruneScheduled, 1) != 0) return;
        _ = Task.Run(PruneDiskCacheCore);
    }

    private static void PruneDiskCacheCore()
    {
        try
        {
            if (!Directory.Exists(DiskCacheDir)) return;
            var files = new DirectoryInfo(DiskCacheDir)
                .EnumerateFiles()
                .Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            long totalBytes = 0;
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                totalBytes += file.Length;
                if (i >= MaxDiskCacheFiles || totalBytes > MaxDiskCacheBytes)
                {
                    try { file.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    public static IReadOnlyList<string> GetCoverCandidates(Game? game, string? steamAppId = null)
    {
        var list = new List<string>();
        if (game is not null)
        {
            if (!string.IsNullOrWhiteSpace(game.CoverPath)) list.Add(game.CoverPath);
            if (!string.IsNullOrWhiteSpace(game.MetadataCoverPath)) list.Add(game.MetadataCoverPath);
            foreach (var c in game.ArtworkCandidates)
            {
                if (!string.IsNullOrWhiteSpace(c)) list.Add(c);
            }
        }
        var appId = !string.IsNullOrWhiteSpace(steamAppId)
            ? steamAppId
            : game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game?.MediaSteamAppId;
        if (!string.IsNullOrWhiteSpace(appId))
        {
            var lib2x = GameArtworkResolver.ForSteamApp(appId, "library_600x900_2x.jpg");
            var lib = GameArtworkResolver.ForSteamApp(appId, "library_600x900.jpg");
            var hdr = GameArtworkResolver.ForSteamApp(appId, "header.jpg");
            if (!string.IsNullOrWhiteSpace(lib2x)) list.Add(lib2x);
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900_2x.jpg");
            if (!string.IsNullOrWhiteSpace(lib)) list.Add(lib);
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg");
            if (!string.IsNullOrWhiteSpace(hdr)) list.Add(hdr);
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg");
        }
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<string> GetHeroCandidates(Game? game, string? steamAppId = null)
    {
        var list = new List<string>();
        if (game is not null)
        {
            if (!string.IsNullOrWhiteSpace(game.MetadataBackgroundPath)) list.Add(game.MetadataBackgroundPath);
            if (!string.IsNullOrWhiteSpace(game.PromotionalBackgroundPath)) list.Add(game.PromotionalBackgroundPath);
            foreach (var c in game.HeroArtworkCandidates)
            {
                if (!string.IsNullOrWhiteSpace(c)) list.Add(c);
            }
        }
        var appId = !string.IsNullOrWhiteSpace(steamAppId)
            ? steamAppId
            : game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game?.MediaSteamAppId;
        if (!string.IsNullOrWhiteSpace(appId))
        {
            var hero = GameArtworkResolver.ForSteamApp(appId, "library_hero.jpg");
            var hdr = GameArtworkResolver.ForSteamApp(appId, "header.jpg");
            if (!string.IsNullOrWhiteSpace(hero)) list.Add(hero);
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero_2x.jpg");
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg");
            if (!string.IsNullOrWhiteSpace(hdr)) list.Add(hdr);
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg");
        }
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<string> GetLogoCandidates(Game? game, string? steamAppId = null, string? cachedLogoPath = null)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(cachedLogoPath))
            list.Add(cachedLogoPath);
        if (game is not null && !string.IsNullOrWhiteSpace(game.MetadataLogoPath))
            list.Add(game.MetadataLogoPath);
        if (game is not null && !string.IsNullOrWhiteSpace(game.LogoSource))
            list.Add(game.LogoSource);
        var appId = !string.IsNullOrWhiteSpace(steamAppId)
            ? steamAppId
            : game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game?.MediaSteamAppId;
        if (!string.IsNullOrWhiteSpace(appId))
        {
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/logo_2x.png");
            list.Add($"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/logo_2x.png");
            var logo = GameArtworkResolver.ForSteamApp(appId, "logo.png");
            if (!string.IsNullOrWhiteSpace(logo)) list.Add(logo);
            list.Add($"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/logo.png");
        }
        return list.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Preloads a batch of artwork items into memory (and disk cache when allowNetwork is true)
    /// using a bounded worker pool so background prefetching never starves visible UI loads.
    /// </summary>
    public static async Task<int> PreloadBatchAsync(
        IEnumerable<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)> items,
        bool allowNetwork,
        CancellationToken ct = default,
        ArtworkLoadPriority priority = ArtworkLoadPriority.Low)
    {
        var queue = new ConcurrentQueue<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)>();
        foreach (var item in items)
        {
            if (item.Candidates.Count == 0) continue;
            // Skip items already warm in RAM without scheduling worker overhead.
            var prefix = item.IsLogo ? "logo-crop" : "img";
            if (TryGetCachedBitmapCore(item.Candidates, item.DecodeWidth, prefix, out _))
                continue;
            queue.Enqueue(item);
        }

        if (queue.IsEmpty || ct.IsCancellationRequested)
            return 0;

        var workerCount = Math.Min(queue.Count, priority == ArtworkLoadPriority.Low ? 2 : MaxDecodeWorkers);
        var loaded = 0;
        var workers = new Task[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && queue.TryDequeue(out var next))
                {
                    try
                    {
                        var bmp = await ResolveBitmapCoreAsync(
                            next.Candidates,
                            next.DecodeWidth,
                            isLogo: next.IsLogo,
                            blurSigma: 0f,
                            allowNetwork: allowNetwork,
                            priority: priority,
                            ct: ct).ConfigureAwait(false);
                        if (bmp is not null)
                            Interlocked.Increment(ref loaded);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }, ct);
        }

        try { await Task.WhenAll(workers).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        return loaded;
    }

    /// <summary>
    /// Loads a transparent game title logo, crops transparent margins (matching Windows GameLogoArtwork),
    /// and binds it to <paramref name="target"/> without blocking the UI thread on disk/Skia decoding.
    /// </summary>
    public static void LoadLogoIntoImage(
        Image target,
        IReadOnlyList<string> candidates,
        int decodeWidth,
        Action<bool>? onLoaded = null,
        CancellationToken ct = default,
        ArtworkLoadPriority priority = ArtworkLoadPriority.High)
    {
        LoadIntoImageInternal(target, candidates, decodeWidth, isLogo: true, blurSigma: 0f, onLoaded, ct, priority);
    }

    /// <summary>
    /// Attaches the first available artwork bitmap from <paramref name="candidates"/> to <paramref name="target"/>.
    /// Serves immediately from LRU memory cache with zero filesystem I/O, otherwise decodes/downloads off the UI thread.
    /// </summary>
    public static void LoadIntoImage(
        Image target,
        IReadOnlyList<string> candidates,
        int decodeWidth,
        Action<bool>? onLoaded = null,
        CancellationToken ct = default,
        ArtworkLoadPriority priority = ArtworkLoadPriority.High)
    {
        LoadIntoImageInternal(target, candidates, decodeWidth, isLogo: false, blurSigma: 0f, onLoaded, ct, priority);
    }

    /// <summary>
    /// Decodes a small blurred variant off the UI thread via Skia and caches it, avoiding expensive live BlurEffect passes.
    /// </summary>
    public static void LoadBlurredIntoImage(
        Image target,
        IReadOnlyList<string> candidates,
        int decodeWidth,
        float blurSigma = 10f,
        Action<bool>? onLoaded = null,
        CancellationToken ct = default,
        ArtworkLoadPriority priority = ArtworkLoadPriority.Normal)
    {
        LoadIntoImageInternal(target, candidates, decodeWidth, isLogo: false, blurSigma: Math.Max(1f, blurSigma), onLoaded, ct, priority);
    }

    private static void LoadIntoImageInternal(
        Image target,
        IReadOnlyList<string> candidates,
        int decodeWidth,
        bool isLogo,
        float blurSigma,
        Action<bool>? onLoaded,
        CancellationToken ct,
        ArtworkLoadPriority priority)
    {
        if (candidates.Count == 0)
        {
            CancelImageLoad(target);
            onLoaded?.Invoke(false);
            return;
        }

        var prefix = GetVariantPrefix(isLogo, blurSigma);
        if (TryGetCachedBitmapCore(candidates, decodeWidth, prefix, out var cachedBmp) && cachedBmp is not null)
        {
            CancelImageLoad(target);
            target.Source = cachedBmp;
            onLoaded?.Invoke(true);
            return;
        }

        if (ct.IsCancellationRequested) return;

        var (state, gen, linkedCts) = BeginImageLoad(target, ct);
        var linkedToken = linkedCts.Token;
        var allowNet = !LocalOnly;

        _ = Task.Run(async () =>
        {
            Bitmap? resolved;
            try
            {
                resolved = await ResolveBitmapCoreAsync(
                    candidates,
                    decodeWidth,
                    isLogo: isLogo,
                    blurSigma: blurSigma,
                    allowNetwork: allowNet,
                    priority: priority,
                    ct: linkedToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (linkedToken.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (linkedToken.IsCancellationRequested || !IsCurrentGeneration(state, gen))
                    return;
                if (resolved is not null)
                {
                    target.Source = resolved;
                    onLoaded?.Invoke(true);
                }
                else
                {
                    onLoaded?.Invoke(false);
                }
            }, priority == ArtworkLoadPriority.Low ? DispatcherPriority.Background : DispatcherPriority.Normal);
        }, linkedToken);
    }

    private static (ImageLoadState State, long Generation, CancellationTokenSource LinkedCts) BeginImageLoad(Image target, CancellationToken externalCt)
    {
        var state = ImageStates.GetOrCreateValue(target);
        CancellationTokenSource? oldCts;
        long gen;
        var nextCts = externalCt.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(externalCt)
            : new CancellationTokenSource();

        var needHook = false;
        lock (state.Sync)
        {
            state.Generation++;
            gen = state.Generation;
            oldCts = state.CurrentCts;
            state.CurrentCts = nextCts;
            if (!state.DetachHooked)
            {
                state.DetachHooked = true;
                needHook = true;
            }
        }

        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }

        if (needHook)
        {
            target.DetachedFromVisualTree += (_, _) => CancelImageLoad(target);
        }

        return (state, gen, nextCts);
    }

    private static bool IsCurrentGeneration(ImageLoadState state, long gen)
    {
        lock (state.Sync) return state.Generation == gen;
    }

    public static Task<Bitmap?> LoadBitmapAsync(
        IReadOnlyList<string> candidates,
        int decodeWidth,
        CancellationToken ct = default,
        ArtworkLoadPriority priority = ArtworkLoadPriority.High) =>
        ResolveBitmapCoreAsync(candidates, decodeWidth, isLogo: false, blurSigma: 0f, allowNetwork: !LocalOnly, priority, ct);

    /// <summary>
    /// Fast zero-I/O synchronous check against the in-memory LRU cache.
    /// Allows cards and virtualized tiles to bind preloaded artwork immediately with zero flicker or stat() calls.
    /// </summary>
    public static bool TryGetCachedBitmap(IReadOnlyList<string> candidates, int decodeWidth, out Bitmap? bitmap) =>
        TryGetCachedBitmapCore(candidates, decodeWidth, "img", out bitmap);

    public static bool TryGetCachedLogoBitmap(IReadOnlyList<string> candidates, int decodeWidth, out Bitmap? bitmap) =>
        TryGetCachedBitmapCore(candidates, decodeWidth, "logo-crop", out bitmap);

    private static bool TryGetCachedBitmapCore(IReadOnlyList<string> candidates, int decodeWidth, string prefix, out Bitmap? bitmap)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var fastKey = BuildFastKey(candidate, decodeWidth, prefix);
            if (TryGetFromMemoryFast(fastKey, out var cached))
            {
                bitmap = cached;
                return true;
            }
        }
        bitmap = null;
        return false;
    }

    public static Task<string?> EnsureDownloadedAsync(string url, CancellationToken ct = default) =>
        !IsHttpUrl(url)
            ? Task.FromResult(File.Exists(url) ? url : null)
            : DownloadToCacheAsync(url, ArtworkLoadPriority.High, ct);

    private static async Task<Bitmap?> ResolveBitmapCoreAsync(
        IReadOnlyList<string> candidates,
        int decodeWidth,
        bool isLogo,
        float blurSigma,
        bool allowNetwork,
        ArtworkLoadPriority priority,
        CancellationToken ct)
    {
        var prefix = GetVariantPrefix(isLogo, blurSigma);
        foreach (var candidate in candidates)
        {
            if (ct.IsCancellationRequested) return null;
            if (string.IsNullOrWhiteSpace(candidate)) continue;

            var fastKey = BuildFastKey(candidate, decodeWidth, prefix);
            if (IsHttpUrl(candidate) && TryGetFromMemoryFast(fastKey, out var cachedHttp))
                return cachedHttp;

            string? filePath = null;
            if (!IsHttpUrl(candidate))
            {
                if (IsRecentlyMissingLocalFile(candidate))
                    continue;

                if (File.Exists(candidate))
                {
                    filePath = candidate;
                }
                else
                {
                    MarkLocalFileMissing(candidate);
                    continue;
                }
            }
            else
            {
                var diskPath = GetDiskCachePath(candidate);
                if (File.Exists(diskPath))
                {
                    filePath = diskPath;
                }
                else if (allowNetwork && !IsTemporarilyFailed(candidate))
                {
                    filePath = await DownloadToCacheAsync(candidate, priority, ct).ConfigureAwait(false);
                }
            }

            if (filePath is null) continue;
            var finalKey = BuildCacheKey(candidate, decodeWidth, prefix, filePath) ?? fastKey;
            if (TryGetFromMemory(finalKey, fastKey, out var raceBmp))
                return raceBmp;

            try
            {
                var decodeTask = InFlightDecodes.GetOrAdd(
                    finalKey,
                    _ => DecodeFileSharedAsync(filePath, finalKey, fastKey, decodeWidth, isLogo, blurSigma, priority));
                var decoded = await WaitWithCancellationAsync(decodeTask, ct).ConfigureAwait(false);
                if (decoded is not null)
                    return decoded;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return null;
    }

    private static async Task<Bitmap?> DecodeFileSharedAsync(
        string filePath,
        string finalKey,
        string fastKey,
        int decodeWidth,
        bool isLogo,
        float blurSigma,
        ArtworkLoadPriority priority)
    {
        var acquiredLow = false;
        var acquiredMain = false;
        try
        {
            if (priority == ArtworkLoadPriority.Low)
            {
                await LowPriorityDecodeGate.WaitAsync().ConfigureAwait(false);
                acquiredLow = true;
            }
            await DecodeGate.WaitAsync().ConfigureAwait(false);
            acquiredMain = true;

            if (TryGetFromMemory(finalKey, fastKey, out var raced))
                return raced;

            if (isLogo)
            {
                if (TryDecodeCroppedLogoAndCache(filePath, finalKey, fastKey, decodeWidth, out var logoBmp))
                    return logoBmp;
            }
            else if (blurSigma > 0f)
            {
                if (TryDecodeBlurredAndCache(filePath, finalKey, fastKey, decodeWidth, blurSigma, out var blurBmp))
                    return blurBmp;
            }
            else
            {
                if (TryDecodeAndCache(filePath, finalKey, fastKey, decodeWidth, out var bmp))
                    return bmp;
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (acquiredMain) DecodeGate.Release();
            if (acquiredLow) LowPriorityDecodeGate.Release();
            InFlightDecodes.TryRemove(finalKey, out _);
        }
    }

    private static Task<T> WaitWithCancellationAsync<T>(Task<T> sharedTask, CancellationToken ct) =>
        ct.CanBeCanceled && !sharedTask.IsCompleted ? sharedTask.WaitAsync(ct) : sharedTask;

    internal static bool TryDecodeCroppedLogoAndCache(string filePath, string cacheKey, int maxWidth, out Bitmap bitmap) =>
        TryDecodeCroppedLogoAndCache(filePath, cacheKey, BuildFastKey(filePath, maxWidth, "logo-crop"), maxWidth, out bitmap);

    private static bool TryDecodeCroppedLogoAndCache(string filePath, string cacheKey, string fastKey, int maxWidth, out Bitmap bitmap)
    {
        try
        {
            using var original = DecodeSkBitmapBgra(filePath, maxDecodeDimension: 2048);
            if (original is null || original.Width <= 1 || original.Height <= 1)
                return TryDecodeAndCache(filePath, cacheKey, fastKey, maxWidth, out bitmap);

            var width = original.Width;
            var height = original.Height;
            var minX = width;
            var minY = height;
            var maxX = -1;
            var maxY = -1;

            var pixmap = original.PeekPixels();
            if (pixmap is not null && pixmap.ColorType == SKColorType.Bgra8888)
            {
                var pixels = pixmap.GetPixelSpan();
                var rowBytes = pixmap.RowBytes;
                for (var y = 0; y < height; y++)
                {
                    var rowOffset = y * rowBytes;
                    var rowLeft = -1;
                    var leftLimit = Math.Min(minX, width);
                    for (var x = 0; x < leftLimit; x++)
                    {
                        if (pixels[rowOffset + (x << 2) + 3] > 8)
                        {
                            rowLeft = x;
                            minX = x;
                            break;
                        }
                    }

                    var rowHasPixel = rowLeft >= 0;
                    var rightLimit = rowHasPixel ? Math.Max(maxX, rowLeft) : 0;
                    for (var x = width - 1; x >= rightLimit; x--)
                    {
                        if (pixels[rowOffset + (x << 2) + 3] > 8)
                        {
                            if (x > maxX) maxX = x;
                            if (!rowHasPixel && x < minX) minX = x;
                            rowHasPixel = true;
                            break;
                        }
                    }

                    if (rowHasPixel)
                    {
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            else
            {
                minX = 0;
                minY = 0;
                maxX = width - 1;
                maxY = height - 1;
            }

            var cropX = maxX >= minX && maxY >= minY ? minX : 0;
            var cropY = maxX >= minX && maxY >= minY ? minY : 0;
            var cropW = maxX >= minX && maxY >= minY ? (maxX - minX + 1) : width;
            var cropH = maxX >= minX && maxY >= minY ? (maxY - minY + 1) : height;

            var outW = maxWidth > 0 && cropW > maxWidth ? maxWidth : cropW;
            var outH = outW == cropW
                ? cropH
                : Math.Max(1, (int)Math.Round(cropH * (outW / (double)cropW)));

            var wb = new WriteableBitmap(
                new PixelSize(outW, outH),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);

            using (var fb = wb.Lock())
            {
                var dstInfo = new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(dstInfo, fb.Address, fb.RowBytes);
                if (surface is null)
                {
                    wb.Dispose();
                    return TryDecodeAndCache(filePath, cacheKey, fastKey, maxWidth, out bitmap);
                }

                var canvas = surface.Canvas;
                canvas.Clear(SKColors.Transparent);
                using var srcImage = SKImage.FromBitmap(original);
                canvas.DrawImage(
                    srcImage,
                    new SKRect(cropX, cropY, cropX + cropW, cropY + cropH),
                    new SKRect(0, 0, outW, outH),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }

            bitmap = wb;
            PutInMemory(cacheKey, fastKey, bitmap);
            return true;
        }
        catch
        {
            return TryDecodeAndCache(filePath, cacheKey, fastKey, maxWidth, out bitmap);
        }
    }

    private static bool TryDecodeBlurredAndCache(
        string filePath,
        string cacheKey,
        string fastKey,
        int decodeWidth,
        float blurSigma,
        out Bitmap bitmap)
    {
        try
        {
            var maxDim = decodeWidth > 0 ? decodeWidth : 128;
            using var original = DecodeSkBitmapBgra(filePath, maxDecodeDimension: maxDim);
            if (original is null || original.Width <= 0 || original.Height <= 0)
            {
                bitmap = null!;
                return false;
            }

            var outW = original.Width > maxDim ? maxDim : original.Width;
            var outH = outW == original.Width
                ? original.Height
                : Math.Max(1, (int)Math.Round(original.Height * (outW / (double)original.Width)));

            var wb = new WriteableBitmap(
                new PixelSize(outW, outH),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);

            using (var fb = wb.Lock())
            {
                var dstInfo = new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(dstInfo, fb.Address, fb.RowBytes);
                if (surface is null)
                {
                    wb.Dispose();
                    bitmap = null!;
                    return false;
                }

                var canvas = surface.Canvas;
                canvas.Clear(SKColors.Transparent);
                using var filter = SKImageFilter.CreateBlur(blurSigma, blurSigma, SKShaderTileMode.Clamp);
                using var paint = new SKPaint { ImageFilter = filter, IsAntialias = true };
                using var srcImage = SKImage.FromBitmap(original);
                canvas.DrawImage(
                    srcImage,
                    new SKRect(0, 0, original.Width, original.Height),
                    new SKRect(0, 0, outW, outH),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                    paint);
            }

            bitmap = wb;
            PutInMemory(cacheKey, fastKey, bitmap);
            return true;
        }
        catch
        {
            bitmap = null!;
            return false;
        }
    }

    private static SKBitmap? DecodeSkBitmapBgra(string filePath, int maxDecodeDimension)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
            return null;

        var srcW = codec.Info.Width;
        var srcH = codec.Info.Height;
        if (srcW <= 0 || srcH <= 0)
            return null;

        var targetW = srcW;
        var targetH = srcH;
        if (maxDecodeDimension > 0 && Math.Max(srcW, srcH) > maxDecodeDimension)
        {
            var scale = maxDecodeDimension / (float)Math.Max(srcW, srcH);
            var scaled = codec.GetScaledDimensions(scale);
            if (scaled.Width > 0 && scaled.Height > 0)
            {
                targetW = scaled.Width;
                targetH = scaled.Height;
            }
        }

        var decodeInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bmp = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, bmp.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bmp.Dispose();
            return null;
        }
        return bmp;
    }

    private static async Task<string?> DownloadToCacheAsync(string url, ArtworkLoadPriority priority, CancellationToken ct)
    {
        var diskPath = GetDiskCachePath(url);
        if (File.Exists(diskPath)) return diskPath;
        if (IsTemporarilyFailed(url)) return null;

        ScheduleDiskCachePrune();
        var shared = InFlightDownloads.GetOrAdd(url, _ => FetchFileCoreAsync(url, diskPath, priority));
        try
        {
            return await WaitWithCancellationAsync(shared, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<string?> FetchFileCoreAsync(string url, string diskPath, ArtworkLoadPriority priority)
    {
        var acquiredLow = false;
        var acquiredMain = false;
        try
        {
            if (priority == ArtworkLoadPriority.Low)
            {
                await LowPriorityDownloadGate.WaitAsync().ConfigureAwait(false);
                acquiredLow = true;
            }
            await DownloadGate.WaitAsync().ConfigureAwait(false);
            acquiredMain = true;
            if (File.Exists(diskPath)) return diskPath;

            Directory.CreateDirectory(DiskCacheDir);
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var ttl = (int)resp.StatusCode is 404 or 403 or 410 ? PermanentFailureTtl : TransientFailureTtl;
                FailedUrls[url] = DateTimeOffset.UtcNow + ttl;
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (bytes.Length < 64)
            {
                FailedUrls[url] = DateTimeOffset.UtcNow + PermanentFailureTtl;
                return null;
            }

            var tmp = diskPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, diskPath, overwrite: true);
            FailedUrls.TryRemove(url, out _);
            return diskPath;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            FailedUrls[url] = DateTimeOffset.UtcNow + TransientFailureTtl;
            return null;
        }
        finally
        {
            if (acquiredMain) DownloadGate.Release();
            if (acquiredLow) LowPriorityDownloadGate.Release();
            InFlightDownloads.TryRemove(url, out _);
        }
    }

    private static bool TryDecodeAndCache(string filePath, string cacheKey, string fastKey, int decodeWidth, out Bitmap bitmap)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            bitmap = decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
            PutInMemory(cacheKey, fastKey, bitmap);
            return true;
        }
        catch
        {
            // SkiaSharp on Linux does not bundle libavif; transcode cached .avif images once to .png via ffmpeg/avifdec.
            if (filePath.EndsWith(".avif", StringComparison.OrdinalIgnoreCase)
                && TryTranscodeAvifToPng(filePath, out var pngPath))
            {
                try
                {
                    using var pngStream = File.OpenRead(pngPath);
                    bitmap = decodeWidth > 0 ? Bitmap.DecodeToWidth(pngStream, decodeWidth) : new Bitmap(pngStream);
                    PutInMemory(cacheKey, fastKey, bitmap);
                    return true;
                }
                catch { }
            }
            bitmap = null!;
            return false;
        }
    }

    private static bool TryTranscodeAvifToPng(string avifPath, out string pngPath)
    {
        pngPath = avifPath + ".png";
        if (File.Exists(pngPath) && new FileInfo(pngPath).Length > 64)
            return true;

        var tmpPath = pngPath + "." + Guid.NewGuid().ToString("N") + ".tmp.png";
        try
        {
            var candidates = new (string Tool, string[] Args)[]
            {
                ("ffmpeg", ["-y", "-v", "error", "-i", avifPath, "-frames:v", "1", tmpPath]),
                ("avifdec", [avifPath, tmpPath]),
                ("magick", [avifPath, tmpPath])
            };
            foreach (var (tool, args) in candidates)
            {
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo(tool)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true
                    };
                    foreach (var a in args) psi.ArgumentList.Add(a);
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc is null) continue;
                    if (!proc.WaitForExit(8000))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        continue;
                    }
                    if (proc.ExitCode == 0 && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 64)
                    {
                        File.Move(tmpPath, pngPath, overwrite: true);
                        return true;
                    }
                }
                catch { }
            }
        }
        finally
        {
            if (File.Exists(tmpPath)) try { File.Delete(tmpPath); } catch { }
        }
        return false;
    }

    private static bool TryGetFromMemoryFast(string fastKey, out Bitmap bitmap)
    {
        lock (LruGate)
        {
            if (LruIndex.TryGetValue(fastKey, out var direct))
            {
                LruList.Remove(direct);
                LruList.AddFirst(direct);
                bitmap = direct.Value.Bitmap;
                return true;
            }
            if (FastMemoryIndex.TryGetValue(fastKey, out var realKey)
                && LruIndex.TryGetValue(realKey, out var node))
            {
                LruList.Remove(node);
                LruList.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }
        bitmap = null!;
        return false;
    }

    private static bool TryGetFromMemory(string key, string fastKey, out Bitmap bitmap)
    {
        lock (LruGate)
        {
            if (LruIndex.TryGetValue(key, out var node))
            {
                LruList.Remove(node);
                LruList.AddFirst(node);
                FastMemoryIndex[fastKey] = key;
                bitmap = node.Value.Bitmap;
                return true;
            }
        }
        bitmap = null!;
        return false;
    }

    private static void PutInMemory(string key, string fastKey, Bitmap bitmap)
    {
        var estimated = Math.Max(4096L, (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L);
        lock (LruGate)
        {
            if (LruIndex.TryGetValue(key, out var existing))
            {
                LruList.Remove(existing);
                _retainedBytes -= existing.Value.EstimatedBytes;
                LruIndex.Remove(key);
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, fastKey, bitmap, estimated));
            LruList.AddFirst(node);
            LruIndex[key] = node;
            FastMemoryIndex[fastKey] = key;
            _retainedBytes += estimated;

            while (_retainedBytes > MemoryBudgetBytes && LruList.Count > 1 && LruList.Last is { } tail)
            {
                LruList.RemoveLast();
                LruIndex.Remove(tail.Value.Key);
                if (FastMemoryIndex.TryGetValue(tail.Value.FastKey, out var mapped)
                    && string.Equals(mapped, tail.Value.Key, StringComparison.Ordinal))
                {
                    FastMemoryIndex.Remove(tail.Value.FastKey);
                }
                _retainedBytes -= tail.Value.EstimatedBytes;
            }
        }
    }

    private static string GetVariantPrefix(bool isLogo, float blurSigma) =>
        isLogo ? "logo-crop" : blurSigma > 0f ? $"blur-{(int)MathF.Round(blurSigma)}" : "img";

    private static string BuildFastKey(string candidate, int decodeWidth, string prefix) =>
        $"{prefix}|{decodeWidth}|{candidate}";

    private static string? BuildCacheKey(string candidate, int decodeWidth, string prefix, string? resolvedLocalPath = null)
    {
        if (IsHttpUrl(candidate))
            return $"{prefix}|{decodeWidth}|{candidate}";

        var path = resolvedLocalPath ?? candidate;
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            return $"{prefix}|{decodeWidth}|{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return $"{prefix}|{decodeWidth}|{candidate}";
        }
    }

    private static bool IsRecentlyMissingLocalFile(string path)
    {
        if (!MissingLocalFiles.TryGetValue(path, out var expiryTicks))
            return false;
        if (Environment.TickCount64 < expiryTicks)
            return true;
        MissingLocalFiles.TryRemove(path, out _);
        return false;
    }

    private static void MarkLocalFileMissing(string path)
    {
        if (MissingLocalFiles.Count >= 4096)
            MissingLocalFiles.Clear();
        MissingLocalFiles[path] = Environment.TickCount64 + MissingLocalFileTtlMs;
    }

    private static bool IsTemporarilyFailed(string url)
    {
        if (!FailedUrls.TryGetValue(url, out var until)) return false;
        if (DateTimeOffset.UtcNow < until) return true;
        FailedUrls.TryRemove(url, out _);
        return false;
    }

    private static bool IsHttpUrl(string value) =>
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static string GetDiskCachePath(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var ext = url.Contains(".avif", StringComparison.OrdinalIgnoreCase) ? ".avif"
            : url.Contains(".webp", StringComparison.OrdinalIgnoreCase) ? ".webp"
            : url.Contains(".png", StringComparison.OrdinalIgnoreCase) ? ".png"
            : url.Contains(".gif", StringComparison.OrdinalIgnoreCase) ? ".gif"
            : url.Contains(".mp4", StringComparison.OrdinalIgnoreCase) ? ".mp4"
            : url.Contains(".webm", StringComparison.OrdinalIgnoreCase) ? ".webm"
            : ".jpg";
        return Path.Combine(DiskCacheDir, hash + ext);
    }
}
