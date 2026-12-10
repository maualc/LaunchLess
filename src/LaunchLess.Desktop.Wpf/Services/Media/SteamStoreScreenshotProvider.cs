using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Media;

public sealed class SteamStoreScreenshotProvider : IGameMediaProvider, IDisposable
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    internal static readonly IReadOnlySet<string> ScreenshotHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "shared.akamai.steamstatic.com",
        "cdn.akamai.steamstatic.com",
        "shared.fastly.steamstatic.com",
        "cdn.fastly.steamstatic.com",
        "shared.cloudflare.steamstatic.com",
        "cdn.cloudflare.steamstatic.com",
        "shared.steamstatic.com",
        "cdn.steamstatic.com",
        "steamcdn-a.akamaihd.net"
    };
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SteamStoreScreenshotProvider(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    public async Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(context.Provider, "Steam", StringComparison.Ordinal)
            || !uint.TryParse(context.ExternalProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)
            || appId == 0)
            throw new InvalidDataException("La galería Steam requiere el AppID de una copia Steam confirmada.");

        var endpoint = new Uri($"https://store.steampowered.com/api/appdetails?appids={appId.ToString(CultureInfo.InvariantCulture)}&l=english");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("Steam respondió con una redirección inesperada al consultar capturas.");
        response.EnsureSuccessStatusCode();
        var payload = await ReadBoundedAsync(response, cancellationToken);
        try { return ParseCandidates(payload, context); }
        catch (JsonException exception) { throw new InvalidDataException("Steam devolvió una lista de capturas no válida.", exception); }
    }

    internal static IReadOnlyList<MediaCandidate> ParseCandidates(byte[] payload, MediaQueryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(context.ExternalProductId, out var app)
            || !app.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True
            || !app.TryGetProperty("data", out var data)
            || !data.TryGetProperty("screenshots", out var screenshots)
            || screenshots.ValueKind != JsonValueKind.Array)
            return Array.Empty<MediaCandidate>();

        var candidates = new List<MediaCandidate>(6);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var screenshot in screenshots.EnumerateArray())
        {
            if (screenshot.ValueKind != JsonValueKind.Object) continue;
            var mediaId = screenshot.TryGetProperty("id", out var id)
                ? id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var numeric)
                    ? numeric.ToString(CultureInfo.InvariantCulture)
                    : id.ValueKind == JsonValueKind.String ? id.GetString() ?? string.Empty : string.Empty
                : string.Empty;
            var source = screenshot.TryGetProperty("path_full", out var path) && path.ValueKind == JsonValueKind.String
                ? path.GetString() : null;
            if (string.IsNullOrWhiteSpace(mediaId) || !Uri.TryCreate(source, UriKind.Absolute, out var uri)
                || !IsApprovedScreenshotUri(uri) || !seen.Add(mediaId)) continue;
            candidates.Add(new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Steam", context.ExternalProductId,
                mediaId, uri, candidates.Count));
            if (candidates.Count == 6) break;
        }
        return candidates;
    }

    internal static bool IsApprovedScreenshotUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443
        && uri.HostNameType == UriHostNameType.Dns && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Fragment) && ScreenshotHosts.Contains(uri.IdnHost);

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("La lista de capturas de Steam supera el tamaño permitido.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("La lista de capturas de Steam supera el tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
