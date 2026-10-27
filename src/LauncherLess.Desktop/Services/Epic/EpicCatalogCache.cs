using LauncherLess.Desktop.Models.Epic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Services.Epic;

public sealed class EpicCatalogCache : IDisposable
{
    private const int MaxImageBytes = 12 * 1024 * 1024;
    private readonly string _root;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _downloads = new(3,3);
    public EpicCatalogCache(string root, HttpClient? http = null)
    {
        _root = Path.GetFullPath(root);
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}) { Timeout = TimeSpan.FromSeconds(25) };
    }
    private sealed record CachedCatalog(DateTimeOffset FetchedAtUtc, EpicCatalogItem Item);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public async Task<EpicCatalogItem?> GetCatalogAsync(EpicApiClient api, EpicSession session, EpicLibraryItem item, CancellationToken ct)
    {
        var path = Path.Combine(_root, "catalog", Hash(item.Namespace + ":" + item.CatalogItemId) + ".json");
        CachedCatalog? cached = null;
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 2 * 1024 * 1024)
                cached = JsonSerializer.Deserialize<CachedCatalog>(await File.ReadAllTextAsync(path, ct));
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        if (cached?.Item is { Title: not null, Categories: not null, Images: not null } && cached.Item.Images.All(i=>i is not null && i.Url is not null && i.Type is not null) && cached.FetchedAtUtc > DateTimeOffset.UtcNow.AddHours(-24)) return cached.Item;
        var catalog = await api.GetCatalogAsync(session, item, ct);
        if (catalog is not null)
        {
            try { await AtomicWriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(new CachedCatalog(DateTimeOffset.UtcNow, catalog)), ct); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return catalog;
    }

    public static EpicImage? SelectImage(IReadOnlyList<EpicImage> images, bool portrait)
    {
        var types = portrait ? new[] { "DieselGameBoxTall", "OfferImageTall", "ProductImageTall" }
                             : new[] { "DieselGameBoxWide", "OfferImageWide", "DieselStoreFrontWide", "Featured" };
        foreach (var type in types)
        {
            var image = images.FirstOrDefault(i => string.Equals(i.Type,type, StringComparison.OrdinalIgnoreCase));
            if (image is not null) return image;
        }
        return images.Where(i => i.Width > 0 && i.Height > 0 && (portrait ? (double)i.Width / i.Height < 0.85 : (double)i.Width / i.Height > 1.4))
            .OrderByDescending(i => (long)i.Width * i.Height).FirstOrDefault();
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
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxImageBytes) return null;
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
            if (bytes.Length < 8 || !(bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4e && bytes[3] == 0x47 || bytes[0] == 0xff && bytes[1] == 0xd8)) return null;
            output.Position = 0;
            var decoder = BitmapDecoder.Create(output, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand);
            if (decoder.Frames.Count == 0 || decoder.Frames[0].PixelWidth > 30000 || decoder.Frames[0].PixelHeight > 30000) return null;
            await AtomicWriteAsync(path, bytes, ct);
            return path;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException) { return null; }
        finally { _downloads.Release(); }
    }

    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temporary, bytes, ct); ct.ThrowIfCancellationRequested(); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static bool IsValidCachedImage(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length is <= 8 or > MaxImageBytes) return false;
            using var stream = File.OpenRead(path);
            var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.DelayCreation,BitmapCacheOption.OnDemand);
            return decoder.Frames.Count>0 && decoder.Frames[0].PixelWidth<=30000 && decoder.Frames[0].PixelHeight<=30000;
        }
        catch(Exception exception) when(exception is IOException or NotSupportedException or System.IO.FileFormatException or UnauthorizedAccessException) { return false; }
    }
    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
