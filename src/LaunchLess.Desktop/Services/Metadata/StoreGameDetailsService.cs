using HtmlAgilityPack;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Offers;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Metadata;

internal sealed class StoreGameDetailsService(HttpClient? http = null)
{
    private static readonly HttpClient PublicHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        DefaultRequestHeaders = { UserAgent = { new("LaunchLess", "1.0") } }
    };

    private readonly HttpClient _http = http ?? PublicHttp;
    private readonly ConcurrentDictionary<(string Store, string Id, string Market, string Locale),
        (DateTimeOffset Expires, StoreDetails? Details)> _cache = new();

    internal sealed record StoreDetails(MetadataFieldSource Source, string ProductId,
        IReadOnlyDictionary<GameMetadataField, string?> Fields)
    {
        internal GameMetadataSnapshot FillMissingFields(GameMetadataSnapshot saved)
        {
            var fields = new Dictionary<GameMetadataField, GameMetadataFieldValue>(saved.Fields);
            foreach (var (field, value) in Fields)
            {
                if (fields.TryGetValue(field, out var existing)
                    && (existing.IsManualOverride || !string.IsNullOrWhiteSpace(existing.Value))) continue;
                string? normalized;
                try { normalized = MetadataValueCodec.Normalize(field, value); }
                catch (ArgumentException) { continue; }
                if (normalized is not null) fields[field] = new(normalized, Source, ProductId, null, false);
            }
            return saved with { Fields = fields };
        }
    }

    internal async Task<StoreDetails?> GetDetailsAsync(GameCopy copy, CancellationToken ct)
    {
        var id = copy.Store switch
        {
            "Itch" => ItchGameId(copy),
            "Xbox" => XboxProductId(copy),
            _ => null
        };
        if (id is null || copy.IsRetired) return null;

        var market = copy.Store == "Xbox" ? LocalizationService.ProviderRegion.TwoLetterISORegionName : "";
        var locale = copy.Store == "Xbox" ? LocalizationService.CurrentCode : "";
        var key = (copy.Store, id, market, locale);
        if (_cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Details;

        StoreDetails? details = null;
        try
        {
            details = copy.Store == "Itch"
                ? await ReadItchAsync(id, ct).ConfigureAwait(false)
                : await ReadXboxAsync(id, market, locale, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { }
        ct.ThrowIfCancellationRequested();
        if (_cache.Count >= 256) _cache.Clear();
        _cache[key] = (DateTimeOffset.UtcNow.AddMinutes(details is null ? 2 : 30), details);
        return details;
    }

    private static string? ItchGameId(GameCopy copy)
    {
        if (IsItchId(copy.ProviderNamespace)) return copy.ProviderNamespace;
        var id = copy.ExternalId.StartsWith("itch:", StringComparison.OrdinalIgnoreCase) ? copy.ExternalId[5..] : null;
        return IsItchId(id) ? id : null;

        static bool IsItchId(string? value) => value is { Length: > 0 and <= 12 } && value.All(char.IsAsciiDigit);
    }

    private static string? XboxProductId(GameCopy copy)
    {
        if (IsProductId(copy.CatalogItemId)) return copy.CatalogItemId!.ToUpperInvariant();
        if (IsProductId(copy.ExternalId)) return copy.ExternalId.ToUpperInvariant();
        if (Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var launch) && launch.Scheme == "xbox" && launch.Host == "game"
            && launch.Segments is ["/", var candidate] && IsProductId(candidate))
            return candidate.ToUpperInvariant();
        // Xbox can identify these copies by title ID or package family name instead of a Store product ID.
        return copy.SourceTitle.Trim().ToLowerInvariant() switch
        {
            "minecraft" or "minecraft for windows" or "minecraft for windows 10" or "minecraft: windows 10 edition"
                or "minecraft: bedrock edition" => "9NBLGGH2JHXJ",
            "minecraft launcher" => "9PGW18NPBZV5",
            "minecraft: java edition" => "9PJ8266BHFWN",
            "minecraft: java & bedrock edition for pc" => "9NXP44L49SHJ",
            _ => null
        };

        static bool IsProductId(string? value) => value is { Length: 12 }
            && value.All(char.IsAsciiLetterOrDigit) && value.Any(char.IsAsciiLetter);
    }

    private async Task<StoreDetails?> ReadXboxAsync(string id, string market, string locale, CancellationToken ct)
    {
        var uri = OfferHttp.WithQuery(XboxGamePassOffersProvider.CatalogEndpoint,
            [new("bigIds", id), new("market", market), new("languages", locale.ToLowerInvariant())]);
        var response = await ReadPageAsync(uri, ct).ConfigureAwait(false);
        if (response is null) return null;
        using var document = JsonDocument.Parse(response);
        foreach (var product in ReadArray(document.RootElement, "Products"))
        {
            if (!string.Equals(AccountLibraryClient.Text(product, "ProductId"), id, StringComparison.OrdinalIgnoreCase)) continue;
            var listing = ReadArray(product, "LocalizedProperties").FirstOrDefault();
            var marketAvailability = ReadArray(product, "MarketProperties").FirstOrDefault();
            product.TryGetProperty("Properties", out var properties);
            var genres = ReadArray(properties, "Categories")
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString());
            var date = AccountLibraryClient.Text(marketAvailability, "OriginalReleaseDate");
            var description = MetadataValueCodec.HtmlToPlainText(AccountLibraryClient.Text(listing, "ProductDescription"));
            var fields = new Dictionary<GameMetadataField, string?>
            {
                [GameMetadataField.Description] = description.Length > 0 ? description
                    : MetadataValueCodec.HtmlToPlainText(AccountLibraryClient.Text(listing, "ShortDescription")),
                [GameMetadataField.Developers] = AccountLibraryClient.Text(listing, "DeveloperName"),
                [GameMetadataField.Publishers] = AccountLibraryClient.Text(listing, "PublisherName"),
                [GameMetadataField.Genres] = string.Join('\n', genres.DefaultIfEmpty(AccountLibraryClient.Text(properties, "Category"))),
                [GameMetadataField.ReleaseDate] = DateOnly.TryParseExact(date.Split('T')[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var release)
                    && release.Year is >= 1970 and < 2100 ? release.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null
            };
            return fields.Values.Any(value => !string.IsNullOrWhiteSpace(value)) ? new(MetadataFieldSource.Xbox, id, fields) : null;
        }
        return null;
    }

    private static IEnumerable<JsonElement> ReadArray(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];

    private async Task<StoreDetails?> ReadItchAsync(string id, CancellationToken ct)
    {
        var widget = await ReadPageAsync(new Uri($"https://itch.io/embed/{id}"), ct).ConfigureAwait(false);
        if (widget is null) return null;
        var summary = FindClass(ParseHtml(widget), "game_summary");
        var project = FindClass(summary, "game_title")?.Descendants("a").FirstOrDefault()?.GetAttributeValue("href", "");
        var authors = MetadataValueCodec.HtmlToPlainText(FindClass(summary, "author_row")?.Descendants("a").FirstOrDefault()?.InnerHtml);
        var fields = new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = MetadataValueCodec.HtmlToPlainText(summary?.Element("h3")?.InnerHtml),
            [GameMetadataField.Developers] = authors
        };
        if (GetItchProjectUri(project) is { } uri)
        {
            try
            {
                var html = await ReadPageAsync(uri, ct).ConfigureAwait(false);
                if (html is not null) ReadItchProject(ParseHtml(html), fields);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
        }
        return fields.Values.Any(value => !string.IsNullOrWhiteSpace(value)) ? new(MetadataFieldSource.Itch, id, fields) : null;
    }

    private static void ReadItchProject(HtmlNode page, Dictionary<GameMetadataField, string?> fields)
    {
        var description = MetadataValueCodec.HtmlToPlainText(FindClass(page, "formatted_description")?.InnerHtml);
        if (description.Length > 0) fields[GameMetadataField.Description] = description;
        foreach (var row in FindClass(page, "game_info_panel_widget")?.Descendants("tr") ?? [])
        {
            var cells = row.Elements("td").Take(2).ToArray();
            if (cells.Length != 2) continue;
            var label = MetadataValueCodec.HtmlToPlainText(cells[0].InnerHtml);
            var field = label switch
            {
                "Author" or "Authors" or "Developer" => GameMetadataField.Developers,
                "Publisher" => GameMetadataField.Publishers,
                "Genre" or "Genres" => GameMetadataField.Genres,
                "Release date" or "Published" => GameMetadataField.ReleaseDate,
                _ => (GameMetadataField?)null
            };
            if (field is not { } key || label == "Published" && fields.ContainsKey(key)) continue;
            var value = MetadataValueCodec.HtmlToPlainText(cells[1].InnerHtml);
            if (value.Length > 0) fields[key] = value;
        }
        if (fields.TryGetValue(GameMetadataField.Publishers, out var publisher)
            && publisher == fields.GetValueOrDefault(GameMetadataField.Developers))
            fields.Remove(GameMetadataField.Developers);
    }

    private static Uri? GetItchProjectUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && uri.Host.EndsWith(".itch.io", StringComparison.OrdinalIgnoreCase) && uri.UserInfo.Length == 0
        && uri.Query.Length == 0 && uri.Segments.Length == 2 ? uri : null;

    private async Task<string?> ReadPageAsync(Uri uri, CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null;
    }

    private static HtmlNode ParseHtml(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc.DocumentNode;
    }

    private static HtmlNode? FindClass(HtmlNode? node, string cssClass) => node?.Descendants().FirstOrDefault(item => item.HasClass(cssClass));
}
