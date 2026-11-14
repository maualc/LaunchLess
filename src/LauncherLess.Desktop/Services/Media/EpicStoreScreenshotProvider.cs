using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Media;

/// <summary>
/// Promotional images published on a game's Epic Games Store page. The product is identified by the namespace of a
/// confirmed Epic copy in the library, translated to its store page through Epic's public product index, so no title
/// matching is involved. Real gameplay screenshots come first, wherever the product keeps them (a game with several
/// modes keeps them on the pages of its modes). Games without a store page simply yield no candidates.
/// </summary>
public sealed class EpicStoreScreenshotProvider : IGameMediaProvider, IDisposable
{
    public const string ProviderName = "Epic";

    /// <summary>
    /// Raised whenever the choice or the order of a page's images changes: the images stored under an older version are
    /// forgotten once and chosen again. It is also the revision that Epic's stored images carry.
    /// </summary>
    internal const long RankingVersion = 1;

    private const int MaximumResponseBytes = 8 * 1024 * 1024;
    private const int MaximumCandidates = 6;
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromHours(12);
    private static readonly Uri IndexEndpoint = new("https://store-content-ipv4.ak.epicgames.com/api/content/productmapping");
    private static readonly string[] ImageHostNames =
        ["cdn1.unrealengine.com", "cdn2.unrealengine.com", "cdn1.epicgames.com", "cdn2.epicgames.com"];
    private static readonly HashSet<string> ImageHostSet = new(ImageHostNames, StringComparer.OrdinalIgnoreCase);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private ProductIndex? _index;

    public EpicStoreScreenshotProvider(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromSeconds(20);
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+https://github.com/maualc/LauncherLess)");
    }

    internal static IReadOnlyCollection<string> ApprovedImageHosts => ImageHostNames;

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, ProviderName, StringComparison.Ordinal) || !IsNamespace(context.ExternalProductId))
            throw new InvalidDataException("La galería de Epic requiere el espacio de nombres de una copia de Epic confirmada.");

        var slugs = await GetIndexAsync(cancellationToken);
        if (!slugs.TryGetValue(context.ExternalProductId, out var slug)) return Array.Empty<MediaCandidate>();

        var endpoint = new Uri($"https://store-content-ipv4.ak.epicgames.com/api/en-US/content/products/{slug}");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureNotRedirected(response);
        if (response.StatusCode == HttpStatusCode.NotFound) return Array.Empty<MediaCandidate>();
        response.EnsureSuccessStatusCode();
        var payload = await ReadBoundedAsync(response, cancellationToken);
        try { return ParseCandidates(payload, context); }
        catch (JsonException exception) { throw new InvalidDataException("Epic devolvió una ficha de tienda no válida.", exception); }
    }

    internal static IReadOnlyList<MediaCandidate> ParseCandidates(byte[] payload, MediaQueryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return Array.Empty<MediaCandidate>();
        var productNamespace = ReadString(root, "namespace");
        if (productNamespace is null) return Array.Empty<MediaCandidate>();
        if (!string.Equals(productNamespace, context.ExternalProductId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Epic devolvió imágenes de otro producto.");

        // Only the game's own pages count: its add-ons carry their own, unrelated art. The pages of its modes are read
        // too, but only for their gameplay screenshots.
        if (!TryArray(root, "pages", out var pages)) return Array.Empty<MediaCandidate>();
        JsonElement home = default;
        var modes = new List<JsonElement>();
        foreach (var page in pages.EnumerateArray())
        {
            if (page.ValueKind != JsonValueKind.Object || !TryObject(page, "data", out var pageData)) continue;
            var type = ReadString(page, "type");
            if (string.Equals(type, "productHome", StringComparison.Ordinal) && home.ValueKind != JsonValueKind.Object) home = pageData;
            else if (string.Equals(type, "experience", StringComparison.Ordinal)) modes.Add(pageData);
        }
        if (home.ValueKind != JsonValueKind.Object) return Array.Empty<MediaCandidate>();

        // Gameplay screenshots first, one from each page in turn so a game with several modes shows them all; then the
        // home page's own pictures (its gallery, then its carousel); its main picture only when nothing else is usable.
        var homeImages = PageImages(home).ToList();
        var screenshots = new List<List<Uri>> { homeImages.Where(IsGameplayScreenshot).ToList() };
        screenshots.AddRange(modes.Select(mode => PageImages(mode).Where(IsGameplayScreenshot).ToList()));
        var images = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(Uri image)
        {
            if (images.Count < MaximumCandidates && seen.Add(image.AbsoluteUri)) images.Add(image);
        }
        foreach (var image in TakeInTurns(screenshots)) Add(image);
        foreach (var image in homeImages) Add(image);
        if (images.Count == 0 && TryObject(home, "hero", out var hero) && NormalizeImage(ReadString(hero, "backgroundImageUrl")) is { } heroImage)
            Add(heroImage);

        var candidates = new List<MediaCandidate>(images.Count);
        foreach (var image in images)
            candidates.Add(new MediaCandidate(GameMediaKind.PromotionalScreenshot, ProviderName, context.ExternalProductId,
                MediaId(image), image, candidates.Count));
        return candidates;
    }

    internal static IReadOnlyDictionary<string, string> ParseIndex(byte[] payload)
    {
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 8 });
        var slugs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return slugs;
        foreach (var entry in document.RootElement.EnumerateObject())
            if (IsNamespace(entry.Name) && entry.Value.ValueKind == JsonValueKind.String
                && entry.Value.GetString() is { } slug && IsSlug(slug))
                slugs[entry.Name] = slug;
        return slugs;
    }

    internal static bool IsApprovedImageUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443
        && uri.HostNameType == UriHostNameType.Dns && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment) && ImageHostSet.Contains(uri.IdnHost);

    private async Task<IReadOnlyDictionary<string, string>> GetIndexAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _index) is { } cached && cached.ExpiresAtUtc > DateTimeOffset.UtcNow) return cached.Slugs;
        await _indexGate.WaitAsync(cancellationToken);
        try
        {
            if (_index is { } current && current.ExpiresAtUtc > DateTimeOffset.UtcNow) return current.Slugs;
            using var request = new HttpRequestMessage(HttpMethod.Get, IndexEndpoint);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            EnsureNotRedirected(response);
            response.EnsureSuccessStatusCode();
            var payload = await ReadBoundedAsync(response, cancellationToken);
            IReadOnlyDictionary<string, string> slugs;
            try { slugs = ParseIndex(payload); }
            catch (JsonException exception) { throw new InvalidDataException("Epic devolvió un índice de productos no válido.", exception); }
            Volatile.Write(ref _index, new ProductIndex(DateTimeOffset.UtcNow + IndexLifetime, slugs));
            return slugs;
        }
        finally { _indexGate.Release(); }
    }

    // Epic's page and namespace identifiers are plain ASCII; anything else is never put into an address.
    private static bool IsNamespace(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool IsSlug(string? value) =>
        value is { Length: > 0 and <= 128 } && value[0] != '-'
        && value.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    // The pictures of one page: its screenshot gallery, then the stills of its carousel (videos are not handled here).
    private static IEnumerable<Uri> PageImages(JsonElement data)
    {
        if (TryObject(data, "gallery", out var gallery) && TryArray(gallery, "galleryImages", out var galleryImages))
            foreach (var item in galleryImages.EnumerateArray())
                if (NormalizeImage(ReadString(item, "src")) is { } image) yield return image;
        if (TryObject(data, "carousel", out var carousel) && TryArray(carousel, "items", out var items))
            foreach (var item in items.EnumerateArray())
                if (TryObject(item, "image", out var picture) && NormalizeImage(ReadString(picture, "src")) is { } image) yield return image;
    }

    // Epic names its gameplay stills "...-gameplayscreenshot-01-3840x2160-<hash>.jpg"; a name with "logo" has lettering over it.
    private static bool IsGameplayScreenshot(Uri image)
    {
        var name = image.Segments[^1];
        return (name.Contains("screenshot", StringComparison.OrdinalIgnoreCase) || name.Contains("gameplay", StringComparison.OrdinalIgnoreCase))
            && !name.Contains("logo", StringComparison.OrdinalIgnoreCase);
    }

    // The first of each list, then the second of each, and so on.
    private static IEnumerable<Uri> TakeInTurns(IReadOnlyList<List<Uri>> lists)
    {
        for (var round = 0; ; round++)
        {
            var any = false;
            foreach (var list in lists)
            {
                if (round >= list.Count) continue;
                any = true;
                yield return list[round];
            }
            if (!any) yield break;
        }
    }

    // The full-size original: resize parameters some pages append are dropped with the rest of the query.
    private static Uri? NormalizeImage(string? source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || !IsApprovedImageUri(uri)) return null;
        var clean = new Uri(uri.GetLeftPart(UriPartial.Path));
        var extension = Path.GetExtension(clean.AbsolutePath);
        return extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ? clean : null;
    }

    private static string MediaId(Uri image) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(image.AbsoluteUri)))[..32].ToLowerInvariant();

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool TryObject(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryArray(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;
    }

    private static void EnsureNotRedirected(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("Epic respondió con una redirección inesperada al consultar la tienda.");
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("La respuesta de la tienda de Epic supera el tamaño permitido.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("La respuesta de la tienda de Epic supera el tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        _indexGate.Dispose();
        if (_ownsHttp) _http.Dispose();
    }

    private sealed record ProductIndex(DateTimeOffset ExpiresAtUtc, IReadOnlyDictionary<string, string> Slugs);
}
