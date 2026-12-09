using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Loads local or remote (Steam/Epic/GOG/metadata CDN) game covers, heroes, logos, and news/offer imagery
/// for Avalonia. Uses a 64 MiB byte-budgeted LRU memory cache, off-UI-thread decoding with bounded workers,
/// mtime-validated local keys, TTL negative caching, and bounded disk caching (matching Windows PreparedImageCache).
/// </summary>
internal static class AvaloniaArtworkCache
{
    /// <summary>Unified portrait cover decode width for library grid, recently played, and startup preload.</summary>
    public const int LibraryCoverDecodeWidth = 260;

    private const long MemoryBudgetBytes = 96L * 1024 * 1024;
    private const int MaxDiskCacheFiles = 4000;
    private const long MaxDiskCacheBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan TransientFailureTtl = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PermanentFailureTtl = TimeSpan.FromMinutes(5);

    private sealed record CacheEntry(string Key, Bitmap Bitmap, long EstimatedBytes);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly SemaphoreSlim DownloadGate = new(6, 6);
    private static readonly SemaphoreSlim DecodeGate = new(4, 4);
    private static readonly object LruGate = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> LruIndex = new(StringComparer.Ordinal);
    private static readonly LinkedList<CacheEntry> LruList = new();
    private static long _retainedBytes;

    private static readonly ConcurrentDictionary<string, DateTimeOffset> FailedUrls = new(StringComparer.Ordinal);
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
            LruList.Clear();
            _retainedBytes = 0;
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
    /// Preloads a batch of artwork items into memory (and disk cache when allowNetwork is true).
    /// Used by startup preload and viewport cover prefetching.
    /// </summary>
    public static async Task<int> PreloadBatchAsync(
        IEnumerable<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)> items,
        bool allowNetwork,
        CancellationToken ct = default)
    {
        var loaded = 0;
        var tasks = new List<Task>();
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested) break;
            if (item.Candidates.Count == 0) continue;
            tasks.Add(Task.Run(async () =>
            {
                if (ct.IsCancellationRequested) return;
                var bmp = await ResolveBitmapCoreAsync(item.Candidates, item.DecodeWidth, item.IsLogo, allowNetwork, ct).ConfigureAwait(false);
                if (bmp is not null) Interlocked.Increment(ref loaded);
            }, ct));
        }
        if (tasks.Count > 0)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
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
        CancellationToken ct = default)
    {
        if (candidates.Count == 0)
        {
            onLoaded?.Invoke(false);
            return;
        }

        // Instant zero-latency path: already decoded in LRU memory cache
        foreach (var candidate in candidates)
        {
            var key = BuildCacheKey(candidate, decodeWidth, isLogo: true);
            if (key is not null && TryGetFromMemory(key, out var cachedBmp))
            {
                target.Tag = null;
                target.Source = cachedBmp;
                onLoaded?.Invoke(true);
                return;
            }
        }

        if (ct.IsCancellationRequested) return;
        var tagToken = Guid.NewGuid();
        target.Tag = tagToken;
        var allowNet = !LocalOnly;
        _ = Task.Run(async () =>
        {
            Bitmap? resolved;
            try
            {
                resolved = await ResolveBitmapCoreAsync(candidates, decodeWidth, isLogo: true, allowNetwork: allowNet, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || !Equals(target.Tag, tagToken)) return;
                if (resolved is not null)
                {
                    target.Source = resolved;
                    onLoaded?.Invoke(true);
                }
                else
                {
                    onLoaded?.Invoke(false);
                }
            });
        }, ct);
    }

    /// <summary>
    /// Attaches the first available artwork bitmap from <paramref name="candidates"/> to <paramref name="target"/>.
    /// Serves immediately from LRU memory cache, otherwise decodes/downloads off the UI thread.
    /// </summary>
    public static void LoadIntoImage(
        Image target,
        IReadOnlyList<string> candidates,
        int decodeWidth,
        Action<bool>? onLoaded = null,
        CancellationToken ct = default)
    {
        if (candidates.Count == 0)
        {
            onLoaded?.Invoke(false);
            return;
        }

        // Instant zero-latency path: already decoded in LRU memory cache
        foreach (var candidate in candidates)
        {
            var key = BuildCacheKey(candidate, decodeWidth, isLogo: false);
            if (key is not null && TryGetFromMemory(key, out var cachedBmp))
            {
                target.Tag = null;
                target.Source = cachedBmp;
                onLoaded?.Invoke(true);
                return;
            }
        }

        if (ct.IsCancellationRequested) return;
        var tagToken = Guid.NewGuid();
        target.Tag = tagToken;
        var allowNet = !LocalOnly;
        _ = Task.Run(async () =>
        {
            Bitmap? resolved;
            try
            {
                resolved = await ResolveBitmapCoreAsync(candidates, decodeWidth, isLogo: false, allowNetwork: allowNet, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || !Equals(target.Tag, tagToken)) return;
                if (resolved is not null)
                {
                    target.Source = resolved;
                    onLoaded?.Invoke(true);
                }
                else
                {
                    onLoaded?.Invoke(false);
                }
            });
        }, ct);
    }

    public static Task<Bitmap?> LoadBitmapAsync(IReadOnlyList<string> candidates, int decodeWidth, CancellationToken ct = default) =>
        ResolveBitmapCoreAsync(candidates, decodeWidth, isLogo: false, allowNetwork: !LocalOnly, ct);

    /// <summary>
    /// Fast synchronous check against the in-memory 64 MiB LRU cache (zero disk/network I/O).
    /// Allows OfferRow and card builders to bind preloaded artwork immediately with zero flicker.
    /// </summary>
    public static bool TryGetCachedBitmap(IReadOnlyList<string> candidates, int decodeWidth, out Bitmap? bitmap)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var key = BuildCacheKey(candidate, decodeWidth, isLogo: false);
            if (key is not null && TryGetFromMemory(key, out var cached))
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
            : DownloadToCacheAsync(url, ct);

    private static async Task<Bitmap?> ResolveBitmapCoreAsync(
        IReadOnlyList<string> candidates,
        int decodeWidth,
        bool isLogo,
        bool allowNetwork,
        CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            if (ct.IsCancellationRequested) return null;
            if (string.IsNullOrWhiteSpace(candidate)) continue;

            var key = BuildCacheKey(candidate, decodeWidth, isLogo);
            if (key is not null && TryGetFromMemory(key, out var cachedBmp))
                return cachedBmp;

            string? filePath = null;
            if (!IsHttpUrl(candidate))
            {
                if (File.Exists(candidate))
                    filePath = candidate;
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
                    filePath = await DownloadToCacheAsync(candidate, ct).ConfigureAwait(false);
                }
            }

            if (filePath is null) continue;
            var finalKey = BuildCacheKey(candidate, decodeWidth, isLogo, filePath) ?? $"{(isLogo ? "logo-crop" : "img")}|{decodeWidth}|{candidate}";
            if (TryGetFromMemory(finalKey, out var raceBmp))
                return raceBmp;

            try
            {
                var decodeTask = InFlightDecodes.GetOrAdd(
                    finalKey,
                    _ => DecodeFileSharedAsync(filePath, finalKey, decodeWidth, isLogo));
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

    private static async Task<Bitmap?> DecodeFileSharedAsync(string filePath, string finalKey, int decodeWidth, bool isLogo)
    {
        var acquired = false;
        try
        {
            await DecodeGate.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (TryGetFromMemory(finalKey, out var raced))
                return raced;

            if (isLogo)
            {
                if (TryDecodeCroppedLogoAndCache(filePath, finalKey, decodeWidth, out var logoBmp))
                    return logoBmp;
            }
            else
            {
                if (TryDecodeAndCache(filePath, finalKey, decodeWidth, out var bmp))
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
            if (acquired) DecodeGate.Release();
            InFlightDecodes.TryRemove(finalKey, out _);
        }
    }

    private static Task<T> WaitWithCancellationAsync<T>(Task<T> sharedTask, CancellationToken ct) =>
        ct.CanBeCanceled && !sharedTask.IsCompleted ? sharedTask.WaitAsync(ct) : sharedTask;

    internal static bool TryDecodeCroppedLogoAndCache(string filePath, string cacheKey, int maxWidth, out Bitmap bitmap)
    {
        try
        {
            using var original = SKBitmap.Decode(filePath);
            if (original is null || original.Width <= 1 || original.Height <= 1)
                return TryDecodeAndCache(filePath, cacheKey, maxWidth, out bitmap);

            var width = original.Width;
            var height = original.Height;
            var minX = width;
            var minY = height;
            var maxX = -1;
            var maxY = -1;

            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    if (original.GetPixel(x, y).Alpha <= 8) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            SKBitmap working = original;
            SKBitmap? cropped = null;
            try
            {
                if (maxX >= minX && maxY >= minY && (minX > 0 || minY > 0 || maxX < width - 1 || maxY < height - 1))
                {
                    var cropW = maxX - minX + 1;
                    var cropH = maxY - minY + 1;
                    cropped = new SKBitmap(cropW, cropH, original.ColorType, original.AlphaType);
                    using var canvas = new SKCanvas(cropped);
                    canvas.DrawBitmap(original, new SKRect(minX, minY, maxX + 1, maxY + 1), new SKRect(0, 0, cropW, cropH));
                    working = cropped;
                }

                using var image = SKImage.FromBitmap(working);
                using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                using var ms = new MemoryStream();
                encoded.SaveTo(ms);
                ms.Position = 0;
                bitmap = maxWidth > 0 && working.Width > maxWidth
                    ? Bitmap.DecodeToWidth(ms, maxWidth)
                    : new Bitmap(ms);
                PutInMemory(cacheKey, bitmap);
                return true;
            }
            finally
            {
                cropped?.Dispose();
            }
        }
        catch
        {
            return TryDecodeAndCache(filePath, cacheKey, maxWidth, out bitmap);
        }
    }

    private static async Task<string?> DownloadToCacheAsync(string url, CancellationToken ct)
    {
        var diskPath = GetDiskCachePath(url);
        if (File.Exists(diskPath)) return diskPath;
        if (IsTemporarilyFailed(url)) return null;

        ScheduleDiskCachePrune();
        var shared = InFlightDownloads.GetOrAdd(url, _ => FetchFileCoreAsync(url, diskPath));
        try
        {
            return await WaitWithCancellationAsync(shared, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<string?> FetchFileCoreAsync(string url, string diskPath)
    {
        var acquired = false;
        try
        {
            await DownloadGate.WaitAsync().ConfigureAwait(false);
            acquired = true;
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
            if (acquired) DownloadGate.Release();
            InFlightDownloads.TryRemove(url, out _);
        }
    }

    private static bool TryDecodeAndCache(string filePath, string cacheKey, int decodeWidth, out Bitmap bitmap)
    {
        try
        {
            using var stream = File.OpenRead(filePath);
            bitmap = decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
            PutInMemory(cacheKey, bitmap);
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
                    PutInMemory(cacheKey, bitmap);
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

    private static bool TryGetFromMemory(string key, out Bitmap bitmap)
    {
        lock (LruGate)
        {
            if (LruIndex.TryGetValue(key, out var node))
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

    private static void PutInMemory(string key, Bitmap bitmap)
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

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, bitmap, estimated));
            LruList.AddFirst(node);
            LruIndex[key] = node;
            _retainedBytes += estimated;

            while (_retainedBytes > MemoryBudgetBytes && LruList.Count > 1 && LruList.Last is { } tail)
            {
                LruList.RemoveLast();
                LruIndex.Remove(tail.Value.Key);
                _retainedBytes -= tail.Value.EstimatedBytes;
            }
        }
    }

    private static string? BuildCacheKey(string candidate, int decodeWidth, bool isLogo, string? resolvedLocalPath = null)
    {
        var prefix = isLogo ? "logo-crop" : "img";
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
