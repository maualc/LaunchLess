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

    private static readonly string[] EditionSuffixes =
    [
        "game of the year edition",
        "the definitive edition",
        "digital deluxe edition",
        "complete edition",
        "standard edition",
        "premium edition",
        "deluxe edition",
        "gold edition",
        "ultimate edition",
        "definitive edition",
        "enhanced edition",
        "special edition",
        "anniversary edition",
        "collector s edition",
        "collectors edition",
        "digital edition",
        "director s cut",
        "directors cut",
        "pc edition",
        "windows edition",
        "steam edition",
        "gog edition",
        "goty edition",
        "remastered",
        "enhanced",
        "goty",
        "pc",
        "windows"
    ];

    public async Task<uint?> FindAppIdByTitlesAsync(IEnumerable<string> titles, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(titles);
        var exactCandidates = new List<(string Raw, string Normalized)>();
        var seenNormalized = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in titles)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256) continue;
            var normalized = NormalizeTitle(raw);
            if (normalized.Length == 0 || !seenNormalized.Add(normalized)) continue;
            exactCandidates.Add((raw.Trim(), normalized));
        }

        var fetchedResponses = new List<(string Normalized, IReadOnlyList<(uint AppId, string Name)> Items)>(exactCandidates.Count);
        foreach (var (raw, normalized) in exactCandidates)
        {
            var items = await SearchAppsAsync(raw, cancellationToken);
            if (TryMatchExactAppId(items, normalized) is { } appId)
                return appId;
            fetchedResponses.Add((normalized, items));
        }

        foreach (var (normalized, items) in fetchedResponses)
        {
            if (TryMatchStrippedAppId(items, normalized) is { } appId)
                return appId;
        }

        foreach (var (raw, _) in exactCandidates)
        {
            foreach (var stripped in BuildFallbackCandidates(raw))
            {
                var normalized = NormalizeTitle(stripped);
                if (normalized.Length == 0 || !seenNormalized.Add(normalized)) continue;
                var items = await SearchAppsAsync(stripped, cancellationToken);
                if (TryMatchExactAppId(items, normalized) is { } exactAppId)
                    return exactAppId;
                if (TryMatchStrippedAppId(items, normalized) is { } strippedAppId)
                    return strippedAppId;
            }
        }

        return null;
    }

    internal static IReadOnlyList<string> BuildFallbackCandidates(string title)
    {
        var normalized = NormalizeTitle(title);
        if (normalized.Length == 0) return [];
        var results = new List<string>();
        var current = normalized;
        while (TryStripEditionSuffix(current, out var stripped))
        {
            if (stripped.Replace(" ", "", StringComparison.Ordinal).Length < 4) break;
            results.Add(stripped);
            current = stripped;
        }
        return results;
    }

    private static string StripAllEditionSuffixes(string normalized)
    {
        var current = normalized;
        while (TryStripEditionSuffix(current, out var stripped))
        {
            if (stripped.Replace(" ", "", StringComparison.Ordinal).Length < 4) break;
            current = stripped;
        }
        return current;
    }

    private static bool TryStripEditionSuffix(string normalized, out string stripped)
    {
        foreach (var suffix in EditionSuffixes)
        {
            var token = " " + suffix;
            if (normalized.EndsWith(token, StringComparison.Ordinal))
            {
                stripped = normalized[..^token.Length].TrimEnd();
                if (stripped.Length > 0) return true;
            }
        }
        stripped = string.Empty;
        return false;
    }

    private static uint? TryMatchExactAppId(IReadOnlyList<(uint AppId, string Name)> items, string normalizedTitle)
    {
        var exactAppIds = new HashSet<uint>();
        foreach (var (appId, name) in items)
        {
            if (!string.Equals(NormalizeTitle(name), normalizedTitle, StringComparison.Ordinal)) continue;
            exactAppIds.Add(appId);
            if (exactAppIds.Count > 1) return null;
        }
        return exactAppIds.Count == 1 ? exactAppIds.Single() : null;
    }

    private static uint? TryMatchStrippedAppId(IReadOnlyList<(uint AppId, string Name)> items, string normalizedTarget)
    {
        var strippedTarget = StripAllEditionSuffixes(normalizedTarget);
        if (strippedTarget.Replace(" ", "", StringComparison.Ordinal).Length < 4) return null;
        var matchedAppIds = new HashSet<uint>();
        foreach (var (appId, name) in items)
        {
            var normalizedItem = NormalizeTitle(name);
            if (normalizedItem.Length == 0) continue;
            if (!string.Equals(StripAllEditionSuffixes(normalizedItem), strippedTarget, StringComparison.Ordinal)) continue;
            matchedAppIds.Add(appId);
            if (matchedAppIds.Count > 1) return null;
        }
        return matchedAppIds.Count == 1 ? matchedAppIds.Single() : null;
    }

    private static string CleanSearchTerm(string title) =>
        title.Replace("™", "", StringComparison.Ordinal)
            .Replace("®", "", StringComparison.Ordinal)
            .Replace("©", "", StringComparison.Ordinal)
            .Trim();

    public async Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (title.Length > 256) return null;
        var normalizedTitle = NormalizeTitle(title);
        if (normalizedTitle.Length == 0) return null;
        var items = await SearchAppsAsync(title, cancellationToken);
        return TryMatchExactAppId(items, normalizedTitle);
    }

    private async Task<IReadOnlyList<(uint AppId, string Name)>> SearchAppsAsync(string title, CancellationToken cancellationToken)
    {
        var normalizedTitle = NormalizeTitle(title);
        if (normalizedTitle.Length == 0) return [];
        var searchTerm = CleanSearchTerm(title);
        if (searchTerm.Length == 0) searchTerm = normalizedTitle;

        var endpoint = new Uri($"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(searchTerm)}&cc=us&l=english");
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
                || items.ValueKind != JsonValueKind.Array) return [];

            var results = new List<(uint AppId, string Name)>();
            foreach (var item in items.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                    || !string.Equals(type.GetString(), "app", StringComparison.Ordinal)
                    || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("id", out var id) || !TryReadAppId(id, out var appId)) continue;
                var itemName = name.GetString();
                if (!string.IsNullOrWhiteSpace(itemName))
                    results.Add((appId, itemName));
            }
            return results;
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

    internal static string NormalizeTitle(string title)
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
