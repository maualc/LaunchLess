using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed class SteamStoreAppSearchService : IDisposable
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SteamStoreAppSearchService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ownsHttp = httpClient is null;
        if (_ownsHttp) _http.Timeout = TimeSpan.FromSeconds(20);
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+https://github.com/maualc/LauncherLess)");
    }

    public async Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Length > 256) return null;
        var normalizedTitle = NormalizeTitle(title);
        if (normalizedTitle.Length == 0) return null;

        var endpoint = new Uri($"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(title.Trim())}&cc=us&l=english");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("Steam returned an unexpected redirect while searching for the game.");
        if (response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", Port: 443 }
            || !string.Equals(response.RequestMessage.RequestUri.IdnHost, "store.steampowered.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Steam returned an unexpected address while searching for the game.");
        response.EnsureSuccessStatusCode();

        var payload = await ReadBoundedAsync(response, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 24 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array) return null;

            var exactAppIds = new HashSet<uint>();
            foreach (var item in items.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                    || !string.Equals(type.GetString(), "app", StringComparison.Ordinal)
                    || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || !string.Equals(NormalizeTitle(name.GetString() ?? ""), normalizedTitle, StringComparison.Ordinal)
                    || !item.TryGetProperty("id", out var id) || !TryReadAppId(id, out var appId)) continue;
                exactAppIds.Add(appId);
                if (exactAppIds.Count > 1) return null;
            }
            return exactAppIds.Count == 1 ? exactAppIds.Single() : null;
        }
        catch (JsonException exception) { throw new InvalidDataException("Steam returned an invalid game search result.", exception); }
    }

    private static bool TryReadAppId(JsonElement value, out uint appId)
    {
        appId = 0;
        return value.ValueKind == JsonValueKind.Number
            ? value.TryGetUInt32(out appId) && appId > 0
            : value.ValueKind == JsonValueKind.String
                && uint.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out appId)
                && appId > 0;
    }

    private static string NormalizeTitle(string title)
    {
        var normalized = title.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
            else if (builder.Length > 0 && builder[^1] != ' ') builder.Append(' ');
        }
        return builder.ToString().Trim();
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("Steam's game search result exceeds the allowed response size.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("Steam's game search result exceeds the allowed response size.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
