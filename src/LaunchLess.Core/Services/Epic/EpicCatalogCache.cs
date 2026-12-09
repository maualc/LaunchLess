using LaunchLess.Desktop.Models.Epic;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkiaSharp;

namespace LaunchLess.Desktop.Services.Epic;

public sealed class EpicCatalogCache : IDisposable
{
    private const int CatalogFormatVersion = 5;
    private const int MaxImageBytes = 12 * 1024 * 1024;
    private readonly string _root;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _downloads = new(3,3);
    private readonly ConcurrentDictionary<EpicFailure, byte> _storeMetadataFailures = new();
    public EpicCatalogCache(string root, HttpClient? http = null)
    {
        _root = Path.GetFullPath(root);
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(25) };
    }
    private sealed record CachedCatalog(int Version, DateTimeOffset FetchedAtUtc, EpicCatalogItem Item, bool StoreMetadataFetched = false);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public IReadOnlyCollection<EpicFailure> StoreMetadataFailureCategories => _storeMetadataFailures.Keys.ToArray();
    public void ResetStoreMetadataDiagnostics() => _storeMetadataFailures.Clear();

    public async Task<EpicCatalogItem?> GetCatalogAsync(EpicApiClient api, EpicSession session, EpicLibraryItem item, CancellationToken ct)
    {
        var path = Path.Combine(_root, "catalog", Hash(LocalizationService.CurrentCode + ":" + item.Namespace + ":" + item.CatalogItemId) + ".json");
        CachedCatalog? cached = null;
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 2 * 1024 * 1024)
                cached = JsonSerializer.Deserialize<CachedCatalog>(await File.ReadAllTextAsync(path, ct));
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        if (cached is { Version: CatalogFormatVersion, Item: { Title: not null, Categories: not null, Images: not null } }
            && cached.Item.Images.All(i=>i is not null && i.Url is not null && i.Type is not null)
            && cached.FetchedAtUtc > DateTimeOffset.UtcNow.AddHours(-24))
        {
            if (cached.StoreMetadataFetched) return cached.Item;
            var enriched = await AddStoreMetadataAsync(api, session, item, cached.Item, ct);
            if (enriched.StoreMetadataFetched)
            {
                try
                {
                    await AtomicWriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(
                        new CachedCatalog(CatalogFormatVersion, cached.FetchedAtUtc, enriched.Item, true)), ct);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            return enriched.Item;
        }
        var catalog = await api.GetCatalogAsync(session, item, ct);
        if (catalog is not null)
        {
            var enriched = await AddStoreMetadataAsync(api, session, item, catalog, ct);
            try { await AtomicWriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(new CachedCatalog(CatalogFormatVersion,
                DateTimeOffset.UtcNow, enriched.Item, enriched.StoreMetadataFetched)), ct); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            return enriched.Item;
        }
        return catalog;
    }

    private async Task<(EpicCatalogItem Item, bool StoreMetadataFetched)> AddStoreMetadataAsync(
        EpicApiClient api, EpicSession session, EpicLibraryItem ownedItem, EpicCatalogItem catalog, CancellationToken ct)
    {
        try
        {
            var store = await api.GetStoreMetadataAsync(session, ownedItem, ct);
            var fallbackDescription = string.Equals(catalog.Description?.Trim(), catalog.Title.Trim(), StringComparison.OrdinalIgnoreCase)
                ? null : catalog.Description;
            var storeDescription = string.Equals(store.Description?.Trim(), catalog.Title.Trim(), StringComparison.OrdinalIgnoreCase)
                ? null : store.Description;
            var genres = store.Genres is { Count: > 0 } ? store.Genres : catalog.Genres;
            return (catalog with
            {
                Description = storeDescription ?? fallbackDescription,
                ReleaseDate = store.ReleaseDate ?? catalog.ReleaseDate,
                Genres = genres,
                Developer = store.Developer ?? catalog.Developer,
                Publisher = store.Publisher ?? catalog.Publisher,
                ControllerSupport = store.ControllerSupport
            }, true);
        }
        catch (EpicApiException exception) when (exception.Failure is EpicFailure.Authentication or EpicFailure.Permission or EpicFailure.RateLimited or EpicFailure.Service or EpicFailure.Protocol)
        {
            _storeMetadataFailures.TryAdd(exception.Failure, 0);
            return (catalog, false);
        }
    }

    public static EpicImage? SelectImage(IReadOnlyList<EpicImage> images, bool portrait)
    {
        var types = portrait
            ? new[] { "DieselGameBoxTall", "OfferImageTall", "ProductImageTall", "DieselStoreFrontTall", "CodeRedemption_340x440", "Thumbnail" }
            : new[] { "DieselGameBoxWide", "OfferImageWide", "DieselStoreFrontWide", "DieselGameBox", "Featured", "FeaturedMedia" };
        foreach (var type in types)
        {
            var image = images.FirstOrDefault(i => string.Equals(i.Type, type, StringComparison.OrdinalIgnoreCase));
            if (image is not null) return image;
        }
        var byRatio = images.Where(i => i.Width > 0 && i.Height > 0 && (portrait ? (double)i.Width / i.Height < 0.85 : (double)i.Width / i.Height > 1.4))
            .OrderByDescending(i => (long)i.Width * i.Height).FirstOrDefault();
        if (byRatio is not null) return byRatio;
        if (!portrait) return null;

        // Older/F2P/delisted Epic titles (e.g. Dauntless, Core) may only ship wide/box keyImages.
        // Prefer an official box/wide Epic image over leaving the cover blank.
        foreach (var fallbackType in new[] { "DieselGameBox", "DieselGameBoxWide", "OfferImageWide", "DieselStoreFrontWide", "Featured", "FeaturedMedia" })
        {
            var fallback = images.FirstOrDefault(i => string.Equals(i.Type, fallbackType, StringComparison.OrdinalIgnoreCase));
            if (fallback is not null) return fallback;
        }
        return images
            .Where(i => !string.Equals(i.Type, "DieselGameBoxLogo", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(i.Type, "ProductLogo", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => (long)Math.Max(1, i.Width) * Math.Max(1, i.Height))
            .FirstOrDefault();
    }

    public async Task<EpicMediaUpdate> GetMediaAsync(EpicOwnedGame game, CancellationToken ct)
    {
        var images = game.Catalog?.Images ?? [];
        var cover = SelectImage(images, true);
        var background = SelectImage(images, false);
        var coverTask = TryDownloadAsync(cover?.Url, ct);
        var backgroundTask = TryDownloadAsync(background?.Url, ct);
        await Task.WhenAll(coverTask, backgroundTask);
        return new EpicMediaUpdate(game.Item, cover?.Url, background?.Url, await coverTask, await backgroundTask);
    }

    private async Task<string?> TryDownloadAsync(string? url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return null;
        var path = Path.Combine(_root, "images", Hash(url!) + ".image");
        if (IsValidCachedImage(path)) return path;
        await _downloads.WaitAsync(ct);
        try
        {
            if (IsValidCachedImage(path)) return path;
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode
                || (response.RequestMessage?.RequestUri is { } finalUri && finalUri.Scheme != Uri.UriSchemeHttps)
                || response.Content.Headers.ContentLength > MaxImageBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int length;
            while ((length = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (output.Length + length > MaxImageBytes) return null;
                await output.WriteAsync(buffer.AsMemory(0,length), ct);
            }
            var bytes = output.ToArray();
            if (!HasSupportedImageSignature(bytes)) return null;
            output.Position = 0;
            using var managed = new SKManagedStream(output, disposeManagedStream: false);
            using var codec = SKCodec.Create(managed, out var createResult);
            if (codec is null || createResult != SKCodecResult.Success
                || codec.Info.Width <= 0 || codec.Info.Height <= 0
                || codec.Info.Width > 30000 || codec.Info.Height > 30000) return null;
            await AtomicWriteAsync(path, bytes, ct);
            return path;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException) { return null; }
        finally { _downloads.Release(); }
    }

    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, ct); ct.ThrowIfCancellationRequested(); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static bool HasSupportedImageSignature(byte[] bytes)
    {
        if (bytes.Length < 12) return false;
        // PNG
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return true;
        // JPEG
        if (bytes[0] == 0xFF && bytes[1] == 0xD8) return true;
        // WebP (RIFF....WEBP)
        if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return true;
        return false;
    }

    private static bool IsValidCachedImage(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length is <= 8 or > MaxImageBytes) return false;
            using var stream = File.OpenRead(path);
            using var managed = new SKManagedStream(stream, disposeManagedStream: false);
            using var codec = SKCodec.Create(managed);
            return codec is not null && codec.Info.Width > 0 && codec.Info.Height > 0
                && codec.Info.Width <= 30000 && codec.Info.Height <= 30000;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }
    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
