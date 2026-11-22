using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.AccountLibraries;

public sealed record GogProductArtwork(string? CoverUrl, string? BackgroundUrl);

/// <summary>
/// Reads official vertical box art and background URLs for a GOG product ID from GOG's public catalog endpoint.
/// </summary>
public sealed class GogArtworkClient : IDisposable
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public GogArtworkClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromSeconds(15);
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+https://github.com/maualc/LauncherLess)");
    }

    public async Task<GogProductArtwork?> FetchArtworkAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (!ulong.TryParse(externalId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var productId) || productId == 0)
            return null;

        var endpoint = new Uri($"https://api.gog.com/v2/games/{productId}");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("GOG returned an unexpected redirect while reading product artwork.");
        if (response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", Port: 443 }
            || !string.Equals(response.RequestMessage.RequestUri.IdnHost, "api.gog.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GOG returned an unexpected address while reading product artwork.");
        response.EnsureSuccessStatusCode();

        var payload = await ReadBoundedAsync(response, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("_links", out var links)
                || links.ValueKind != JsonValueKind.Object)
                return null;

            var cover = ReadSafeImageHref(links, "boxArtImage");
            var background = ReadSafeImageHref(links, "backgroundImage")
                ?? ReadSafeImageHref(links, "galaxyBackgroundImage");
            return cover is null && background is null ? null : new GogProductArtwork(cover, background);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("GOG returned invalid product artwork metadata.", exception);
        }
    }

    private static string? ReadSafeImageHref(JsonElement links, string key)
    {
        if (!links.TryGetProperty(key, out var entry) || entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("href", out var href) || href.ValueKind != JsonValueKind.String)
            return null;
        var value = href.GetString()?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || uri.UserInfo.Length > 0)
            return null;
        var host = uri.IdnHost;
        var isGogHost = host.Equals("gog-statics.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".gog-statics.com", StringComparison.OrdinalIgnoreCase);
        if (!isGogHost || GameArtworkResolver.IsExtensionlessGogAssetUrl(uri.AbsoluteUri))
            return null;
        return uri.AbsoluteUri;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("GOG product artwork response exceeds the allowed size.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("GOG product artwork response exceeds the allowed size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
