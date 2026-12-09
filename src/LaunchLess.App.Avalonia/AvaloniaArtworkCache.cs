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
/// Loads local or remote (Steam/Epic/GOG/metadata CDN) game covers, heroes, and logos for Avalonia,
/// caching downloaded images on disk and decoded bitmaps in memory so Linux matches Windows artwork parity.
/// </summary>
internal static class AvaloniaArtworkCache
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly SemaphoreSlim DownloadGate = new(6, 6);
    private static readonly ConcurrentDictionary<string, Bitmap> MemoryCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> FailedUrls = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Task<string?>> InFlightDownloads = new(StringComparer.Ordinal);
    private static readonly string DiskCacheDir = ResolveCacheDir();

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
        var appId = steamAppId ?? game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game?.MediaSteamAppId;
        if (!string.IsNullOrWhiteSpace(appId))
        {
            var lib2x = GameArtworkResolver.ForSteamApp(appId, "library_600x900_2x.jpg");
            var lib = GameArtworkResolver.ForSteamApp(appId, "library_600x900.jpg");
            var hdr = GameArtworkResolver.ForSteamApp(appId, "header.jpg");
            if (!string.IsNullOrWhiteSpace(lib2x)) list.Add(lib2x);
            if (!string.IsNullOrWhiteSpace(lib)) list.Add(lib);
            if (!string.IsNullOrWhiteSpace(hdr)) list.Add(hdr);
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
        var appId = steamAppId ?? game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game?.MediaSteamAppId;
        if (!string.IsNullOrWhiteSpace(appId))
        {
            var hero = GameArtworkResolver.ForSteamApp(appId, "library_hero.jpg");
            var hdr = GameArtworkResolver.ForSteamApp(appId, "header.jpg");
            if (!string.IsNullOrWhiteSpace(hero)) list.Add(hero);
            if (!string.IsNullOrWhiteSpace(hdr)) list.Add(hdr);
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
        var appId = steamAppId ?? game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId ?? game?.MediaSteamAppId;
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
    /// Loads a transparent game title logo, crops transparent margins (matching Windows GameLogoArtwork),
    /// and binds it to <paramref name="target"/>.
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

        foreach (var candidate in candidates)
        {
            var cacheKey = $"logo-crop|{decodeWidth}|{candidate}";
            if (MemoryCache.TryGetValue(cacheKey, out var cachedBmp))
            {
                target.Source = cachedBmp;
                onLoaded?.Invoke(true);
                return;
            }
            if (!IsHttpUrl(candidate) && File.Exists(candidate) && TryDecodeCroppedLogoAndCache(candidate, cacheKey, decodeWidth, out var localBmp))
            {
                target.Source = localBmp;
                onLoaded?.Invoke(true);
                return;
            }
            if (IsHttpUrl(candidate))
            {
                var diskPath = GetDiskCachePath(candidate);
                if (File.Exists(diskPath) && TryDecodeCroppedLogoAndCache(diskPath, cacheKey, decodeWidth, out var diskBmp))
                {
                    target.Source = diskBmp;
                    onLoaded?.Invoke(true);
                    return;
                }
            }
        }

        var tagToken = Guid.NewGuid();
        target.Tag = tagToken;
        _ = Task.Run(async () =>
        {
            Bitmap? resolved = null;
            foreach (var candidate in candidates)
            {
                if (ct.IsCancellationRequested) return;
                var cacheKey = $"logo-crop|{decodeWidth}|{candidate}";
                if (!IsHttpUrl(candidate))
                {
                    if (File.Exists(candidate) && TryDecodeCroppedLogoAndCache(candidate, cacheKey, decodeWidth, out var localBmp))
                    {
                        resolved = localBmp;
                        break;
                    }
                    continue;
                }
                if (FailedUrls.ContainsKey(candidate)) continue;
                var filePath = await DownloadToCacheAsync(candidate, ct).ConfigureAwait(false);
                if (filePath is null) continue;
                if (TryDecodeCroppedLogoAndCache(filePath, cacheKey, decodeWidth, out var bmp))
                {
                    resolved = bmp;
                    break;
                }
            }

            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!Equals(target.Tag, tagToken)) return;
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
                if (MemoryCache.Count < 450)
                    MemoryCache.TryAdd(cacheKey, bitmap);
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

    /// <summary>
    /// Attaches the first available artwork bitmap from <paramref name="candidates"/> to <paramref name="target"/>.
    /// Serves immediately from memory/disk cache if available, otherwise downloads in the background and updates on UI thread.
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

        // Fast path: memory cache or local/cached disk file
        foreach (var candidate in candidates)
        {
            var cacheKey = $"{decodeWidth}|{candidate}";
            if (MemoryCache.TryGetValue(cacheKey, out var cachedBmp))
            {
                target.Source = cachedBmp;
                onLoaded?.Invoke(true);
                return;
            }

            if (!IsHttpUrl(candidate))
            {
                if (File.Exists(candidate) && TryDecodeAndCache(candidate, cacheKey, decodeWidth, out var localBmp))
                {
                    target.Source = localBmp;
                    onLoaded?.Invoke(true);
                    return;
                }
            }
            else
            {
                var diskPath = GetDiskCachePath(candidate);
                if (File.Exists(diskPath) && TryDecodeAndCache(diskPath, cacheKey, decodeWidth, out var diskBmp))
                {
                    target.Source = diskBmp;
                    onLoaded?.Invoke(true);
                    return;
                }
            }
        }

        // Async path: fetch first working remote candidate
        var tagToken = Guid.NewGuid();
        target.Tag = tagToken;
        _ = Task.Run(async () =>
        {
            Bitmap? resolved = null;
            foreach (var candidate in candidates)
            {
                if (ct.IsCancellationRequested) return;
                if (!IsHttpUrl(candidate) || FailedUrls.ContainsKey(candidate)) continue;

                var filePath = await DownloadToCacheAsync(candidate, ct).ConfigureAwait(false);
                if (filePath is null) continue;

                var cacheKey = $"{decodeWidth}|{candidate}";
                if (TryDecodeAndCache(filePath, cacheKey, decodeWidth, out var bmp))
                {
                    resolved = bmp;
                    break;
                }
            }

            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!Equals(target.Tag, tagToken)) return;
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

    public static async Task<Bitmap?> LoadBitmapAsync(IReadOnlyList<string> candidates, int decodeWidth, CancellationToken ct = default)
    {
        foreach (var candidate in candidates)
        {
            if (ct.IsCancellationRequested) return null;
            var cacheKey = $"{decodeWidth}|{candidate}";
            if (MemoryCache.TryGetValue(cacheKey, out var cachedBmp))
                return cachedBmp;

            if (!IsHttpUrl(candidate))
            {
                if (File.Exists(candidate) && TryDecodeAndCache(candidate, cacheKey, decodeWidth, out var localBmp))
                    return localBmp;
            }
            else
            {
                if (FailedUrls.ContainsKey(candidate)) continue;
                var filePath = await DownloadToCacheAsync(candidate, ct).ConfigureAwait(false);
                if (filePath is not null && TryDecodeAndCache(filePath, cacheKey, decodeWidth, out var bmp))
                    return bmp;
            }
        }
        return null;
    }

    private static Task<string?> DownloadToCacheAsync(string url, CancellationToken ct)
    {
        var diskPath = GetDiskCachePath(url);
        if (File.Exists(diskPath)) return Task.FromResult<string?>(diskPath);

        return InFlightDownloads.GetOrAdd(url, _ => FetchFileCoreAsync(url, diskPath, ct));
    }

    private static async Task<string?> FetchFileCoreAsync(string url, string diskPath, CancellationToken ct)
    {
        var acquired = false;
        try
        {
            await DownloadGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (File.Exists(diskPath)) return diskPath;

            Directory.CreateDirectory(DiskCacheDir);
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode is 404 or 403 or 410)
                    FailedUrls.TryAdd(url, 0);
                return null;
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 64)
            {
                FailedUrls.TryAdd(url, 0);
                return null;
            }

            var tmp = diskPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, diskPath, overwrite: true);
            return diskPath;
        }
        catch
        {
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
            if (MemoryCache.Count < 450)
                MemoryCache.TryAdd(cacheKey, bitmap);
            return true;
        }
        catch
        {
            bitmap = null!;
            return false;
        }
    }

    private static bool IsHttpUrl(string value) =>
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static string GetDiskCachePath(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var ext = url.Contains(".png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
        return Path.Combine(DiskCacheDir, hash + ext);
    }
}
