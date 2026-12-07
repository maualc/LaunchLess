using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using HtmlAgilityPack;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;

namespace LaunchLess.Core.Services.Metadata;

public sealed record CoreStoreDetails(
    MetadataFieldSource Source,
    string ProductId,
    IReadOnlyDictionary<GameMetadataField, string?> Fields,
    ControllerSupport ControllerSupport = ControllerSupport.Unknown,
    string Locale = "",
    string? DescriptionHtml = null)
{
    public GameMetadataSnapshot FillMissingFields(GameMetadataSnapshot saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var fields = new Dictionary<GameMetadataField, GameMetadataFieldValue>(saved.Fields);
        foreach (var (field, value) in Fields)
        {
            if (fields.TryGetValue(field, out var existing)
                && (existing.IsManualOverride || !string.IsNullOrWhiteSpace(existing.Value)))
                continue;
            string? normalized;
            try { normalized = MetadataValueCodec.Normalize(field, value); }
            catch (ArgumentException) { continue; }
            if (normalized is not null)
                fields[field] = new GameMetadataFieldValue(normalized, Source, ProductId, ObservedAtUtc: null, IsManualOverride: false);
        }
        return saved with { Fields = fields };
    }
}

/// <summary>
/// Cross-platform public storefront metadata reader for Steam Store API, itch.io game pages,
/// and Xbox Display Catalog (no user authentication required).
/// </summary>
public sealed class CoreStoreGameDetailsService : IDisposable
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConcurrentDictionary<(string Store, string Id, string Market, string Locale), (DateTimeOffset Expires, CoreStoreDetails? Details)> _cache = new();

    public CoreStoreGameDetailsService(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? CreateDefaultHttpClient();
    }

    public async Task<CoreStoreDetails?> GetDetailsAsync(GameCopy copy, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (copy.IsRetired) return null;

        return copy.Store switch
        {
            "Steam" when TryParseSteamAppId(copy.ExternalId, out var appId) =>
                await GetSteamDetailsAsync(appId, ct).ConfigureAwait(false),
            "Itch" when ItchGameId(copy) is { } itchId =>
                await GetItchDetailsAsync(itchId, ct).ConfigureAwait(false),
            "Xbox" when XboxProductId(copy) is { } xboxId =>
                await GetXboxDetailsAsync(xboxId, ct).ConfigureAwait(false),
            _ => null
        };
    }

    public async Task<SteamStoreMetadata?> GetSteamStoreMetadataAsync(uint appId, CancellationToken ct = default)
    {
        var details = await GetSteamDetailsAsync(appId, ct).ConfigureAwait(false);
        return details is null
            ? null
            : new SteamStoreMetadata(appId, details.Fields, details.ControllerSupport, details.Locale, details.DescriptionHtml);
    }

    public async Task<CoreStoreDetails?> GetSteamDetailsAsync(uint appId, CancellationToken ct = default)
    {
        if (appId == 0) return null;
        var id = appId.ToString(CultureInfo.InvariantCulture);
        var market = NormalizeCountry(LocalizationService.ProviderRegion.TwoLetterISORegionName);
        var locale = LocalizationService.CurrentCode;
        var key = ("Steam", id, market, locale);
        if (_cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Details;

        CoreStoreDetails? details = null;
        try
        {
            details = await ReadSteamAsync(appId, market, locale, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { }
        ct.ThrowIfCancellationRequested();

        CachePut(key, details);
        return details;
    }

    public async Task<CoreStoreDetails?> GetItchDetailsAsync(string itchId, CancellationToken ct = default)
    {
        if (!IsItchId(itchId)) return null;
        var key = ("Itch", itchId, "", "");
        if (_cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Details;

        CoreStoreDetails? details = null;
        try
        {
            details = await ReadItchAsync(itchId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { }
        ct.ThrowIfCancellationRequested();

        CachePut(key, details);
        return details;
    }

    public async Task<CoreStoreDetails?> GetXboxDetailsAsync(string productId, CancellationToken ct = default)
    {
        if (!IsXboxProductId(productId)) return null;
        var normalizedId = productId.ToUpperInvariant();
        var market = NormalizeCountry(LocalizationService.ProviderRegion.TwoLetterISORegionName);
        var locale = LocalizationService.CurrentCode;
        var key = ("Xbox", normalizedId, market, locale);
        if (_cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Details;

        CoreStoreDetails? details = null;
        try
        {
            details = await ReadXboxAsync(normalizedId, market, locale, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { }
        ct.ThrowIfCancellationRequested();

        CachePut(key, details);
        return details;
    }

    private void CachePut((string Store, string Id, string Market, string Locale) key, CoreStoreDetails? details)
    {
        if (_cache.Count >= 256) _cache.Clear();
        _cache[key] = (DateTimeOffset.UtcNow.AddMinutes(details is null ? 2 : 30), details);
    }

    private async Task<CoreStoreDetails?> ReadSteamAsync(uint appId, string market, string locale, CancellationToken ct)
    {
        var key = appId.ToString(CultureInfo.InvariantCulture);
        var language = LocalizationService.SteamLanguage;
        var uri = new Uri($"https://store.steampowered.com/api/appdetails?appids={key}&cc={Uri.EscapeDataString(market)}&l={Uri.EscapeDataString(language)}");
        var payload = await ReadBoundedTextAsync(uri, ct).ConfigureAwait(false);
        if (payload is null) return null;

        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty(key, out var result) || result.ValueKind != JsonValueKind.Object)
            return null;
        if (!result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        if (!string.Equals(ReadString(data, "type"), "game", StringComparison.OrdinalIgnoreCase))
            return null;

        var fields = new Dictionary<GameMetadataField, string?>();
        var descriptionHtml = ReadString(data, "about_the_game");
        if (string.IsNullOrWhiteSpace(descriptionHtml)) descriptionHtml = ReadString(data, "detailed_description");
        var description = MetadataValueCodec.HtmlToPlainText(descriptionHtml);
        if (description.Length == 0) description = MetadataValueCodec.HtmlToPlainText(ReadString(data, "short_description"));
        if (description.Length > 20_000) description = description[..20_000].TrimEnd();
        if (description.Length > 0) fields[GameMetadataField.Description] = description;

        var releaseDate = ReadSteamReleaseDate(data);
        if (releaseDate is not null) fields[GameMetadataField.ReleaseDate] = releaseDate;

        var genres = ReadSteamNameArray(data, "genres", "description");
        if (genres.Length > 0) fields[GameMetadataField.Genres] = string.Join(Environment.NewLine, genres);
        var developers = ReadStringArray(data, "developers");
        if (developers.Length > 0) fields[GameMetadataField.Developers] = string.Join(Environment.NewLine, developers);
        var publishers = ReadStringArray(data, "publishers");
        if (publishers.Length > 0) fields[GameMetadataField.Publishers] = string.Join(Environment.NewLine, publishers);

        if (data.TryGetProperty("metacritic", out var metacritic)
            && metacritic.ValueKind == JsonValueKind.Object
            && metacritic.TryGetProperty("score", out var score)
            && score.TryGetInt32(out var rating)
            && rating is >= 0 and <= 100)
        {
            fields[GameMetadataField.ProviderRating] = rating.ToString(CultureInfo.InvariantCulture);
        }

        var support = ControllerSupport.Unknown;
        if (data.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
        {
            var ids = categories.EnumerateArray()
                .Where(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out _))
                .Select(c => c.GetProperty("id").GetInt32())
                .ToArray();
            support = ids.Contains(28) ? ControllerSupport.Full : ids.Contains(18) ? ControllerSupport.Partial : ControllerSupport.Unknown;
        }

        return fields.Values.Any(v => !string.IsNullOrWhiteSpace(v))
            ? new CoreStoreDetails(MetadataFieldSource.Steam, key, fields, support, locale, descriptionHtml)
            : null;
    }

    private async Task<CoreStoreDetails?> ReadXboxAsync(string id, string market, string locale, CancellationToken ct)
    {
        var uri = OfferHttp.WithQuery(XboxStoreMediaProvider.CatalogEndpoint,
            [new("bigIds", id), new("market", market), new("languages", locale.ToLowerInvariant())]);
        var response = await ReadBoundedTextAsync(uri, ct).ConfigureAwait(false);
        if (response is null) return null;

        using var document = JsonDocument.Parse(response);
        foreach (var product in ReadArray(document.RootElement, "Products"))
        {
            if (!string.Equals(ReadString(product, "ProductId"), id, StringComparison.OrdinalIgnoreCase)) continue;
            var listing = ReadArray(product, "LocalizedProperties").FirstOrDefault();
            var marketAvailability = ReadArray(product, "MarketProperties").FirstOrDefault();
            product.TryGetProperty("Properties", out var properties);
            var genres = ReadArray(properties, "Categories")
                .Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString());
            var date = ReadString(marketAvailability, "OriginalReleaseDate");
            var description = MetadataValueCodec.HtmlToPlainText(ReadString(listing, "ProductDescription"));
            var fields = new Dictionary<GameMetadataField, string?>
            {
                [GameMetadataField.Description] = description.Length > 0
                    ? description
                    : MetadataValueCodec.HtmlToPlainText(ReadString(listing, "ShortDescription")),
                [GameMetadataField.Developers] = ReadString(listing, "DeveloperName"),
                [GameMetadataField.Publishers] = ReadString(listing, "PublisherName"),
                [GameMetadataField.Genres] = string.Join('\n', genres.DefaultIfEmpty(ReadString(properties, "Category"))),
                [GameMetadataField.ReleaseDate] = DateOnly.TryParseExact(date.Split('T')[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var release)
                    && release.Year is >= 1970 and < 2100
                    ? release.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null
            };
            return fields.Values.Any(value => !string.IsNullOrWhiteSpace(value))
                ? new CoreStoreDetails(MetadataFieldSource.Xbox, id, fields, Locale: locale)
                : null;
        }
        return null;
    }

    private async Task<CoreStoreDetails?> ReadItchAsync(string id, CancellationToken ct)
    {
        var widget = await ReadBoundedTextAsync(new Uri($"https://itch.io/embed/{id}"), ct).ConfigureAwait(false);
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
                var html = await ReadBoundedTextAsync(uri, ct).ConfigureAwait(false);
                if (html is not null) ReadItchProject(ParseHtml(html), fields);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
        }

        return fields.Values.Any(value => !string.IsNullOrWhiteSpace(value))
            ? new CoreStoreDetails(MetadataFieldSource.Itch, id, fields)
            : null;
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
            if (field is not { } key || (label == "Published" && fields.ContainsKey(key))) continue;
            var value = MetadataValueCodec.HtmlToPlainText(cells[1].InnerHtml);
            if (value.Length > 0) fields[key] = value;
        }
        if (fields.TryGetValue(GameMetadataField.Publishers, out var publisher)
            && publisher == fields.GetValueOrDefault(GameMetadataField.Developers))
        {
            fields.Remove(GameMetadataField.Developers);
        }
    }

    private async Task<string?> ReadBoundedTextAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is > MaxResponseBytes) return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes) return null;
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static bool TryParseSteamAppId(string? value, out uint appId)
    {
        appId = 0;
        return !string.IsNullOrWhiteSpace(value)
            && uint.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            && appId > 0;
    }

    private static string? ItchGameId(GameCopy copy)
    {
        if (IsItchId(copy.ProviderNamespace)) return copy.ProviderNamespace;
        var id = copy.ExternalId.StartsWith("itch:", StringComparison.OrdinalIgnoreCase) ? copy.ExternalId[5..] : null;
        return IsItchId(id) ? id : null;
    }

    private static bool IsItchId(string? value) =>
        value is { Length: > 0 and <= 12 } && value.All(char.IsAsciiDigit);

    private static string? XboxProductId(GameCopy copy)
    {
        if (IsXboxProductId(copy.CatalogItemId)) return copy.CatalogItemId!.ToUpperInvariant();
        if (IsXboxProductId(copy.ExternalId)) return copy.ExternalId.ToUpperInvariant();
        if (Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var launch)
            && launch.Scheme == "xbox" && launch.Host == "game"
            && launch.Segments is ["/", var candidate] && IsXboxProductId(candidate))
            return candidate.ToUpperInvariant();

        return copy.SourceTitle.Trim().ToLowerInvariant() switch
        {
            "minecraft" or "minecraft for windows" or "minecraft for windows 10" or "minecraft: windows 10 edition"
                or "minecraft: bedrock edition" => "9NBLGGH2JHXJ",
            "minecraft launcher" => "9PGW18NPBZV5",
            "minecraft: java edition" => "9PJ8266BHFWN",
            "minecraft: java & bedrock edition for pc" => "9NXP44L49SHJ",
            _ => null
        };
    }

    private static bool IsXboxProductId(string? value) =>
        value is { Length: 12 } && value.All(char.IsAsciiLetterOrDigit) && value.Any(char.IsAsciiLetter);

    private static Uri? GetItchProjectUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.Host.EndsWith(".itch.io", StringComparison.OrdinalIgnoreCase)
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Segments.Length == 2
            ? uri
            : null;

    private static string? ReadSteamReleaseDate(JsonElement data)
    {
        if (!data.TryGetProperty("release_date", out var release) || release.ValueKind != JsonValueKind.Object) return null;
        var value = ReadString(release, "date").Trim();
        if (value.Length == 0) return null;
        foreach (var culture in new[] { CultureInfo.CurrentUICulture, CultureInfo.GetCultureInfo("en-US"), CultureInfo.InvariantCulture })
        {
            if (DateTime.TryParse(value, culture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
                return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static string[] ReadSteamNameArray(JsonElement data, string property, string nameProperty)
    {
        if (!data.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray()
            .Select(value => ReadString(value, nameProperty))
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();
    }

    private static string[] ReadStringArray(JsonElement data, string property)
    {
        if (!data.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array) return [];
        return values.EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => (value.GetString() ?? string.Empty).Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();
    }

    private static IEnumerable<JsonElement> ReadArray(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
            : [];

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string NormalizeCountry(string? country) =>
        !string.IsNullOrWhiteSpace(country) && country.Trim().Length == 2
            ? country.Trim().ToUpperInvariant()
            : "US";

    private static HtmlNode ParseHtml(string html)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        return doc.DocumentNode;
    }

    private static HtmlNode? FindClass(HtmlNode? node, string cssClass) =>
        node?.Descendants().FirstOrDefault(item => item.HasClass(cssClass));

    private static HttpClient CreateDefaultHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
        DefaultRequestHeaders = { UserAgent = { new("LaunchLess", "1.0") } }
    };

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}

/// <summary>
/// Built-in cross-platform Steam metadata provider implementing <see cref="IGameMetadataProvider"/>
/// via <see cref="SteamStoreAppSearchService"/> and <see cref="CoreStoreGameDetailsService"/>.
/// </summary>
public sealed class CoreSteamMetadataProvider : IGameMetadataProvider, IDisposable
{
    private readonly SteamStoreAppSearchService _search;
    private readonly CoreStoreGameDetailsService _details;
    private readonly bool _ownsSearch;
    private readonly bool _ownsDetails;

    public CoreSteamMetadataProvider(
        SteamStoreAppSearchService? search = null,
        CoreStoreGameDetailsService? details = null)
    {
        _ownsSearch = search is null;
        _ownsDetails = details is null;
        _search = search ?? new SteamStoreAppSearchService();
        _details = details ?? new CoreStoreGameDetailsService();
    }

    public string Name => "Steam";
    public string Id => "Steam";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var title = query.Title.Trim();
        if (title.Length < 2 || title.Length > 120 || title.Any(char.IsControl))
            throw new ArgumentException("Escribe un título de entre 2 y 120 caracteres.", nameof(query));

        IReadOnlyList<SteamStoreSearchMatch> matches;
        try
        {
            matches = await _search.SearchMatchesAsync(title, limit: 15, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.Network, "No se pudo conectar con Steam.", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, ex.Message, ex);
        }

        return matches.Select(MapSearchMatch).ToArray();
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (!uint.TryParse(externalId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "El AppID de Steam no es válido.");

        var detailsTask = _details.GetSteamDetailsAsync(appId, cancellationToken);
        Task<SteamStoreSearchMatch?> artworkTask = FetchArtworkSafeAsync(appId, cancellationToken);
        await Task.WhenAll(detailsTask, artworkTask).ConfigureAwait(false);

        var details = await detailsTask.ConfigureAwait(false);
        var artwork = await artworkTask.ConfigureAwait(false);
        if (details is null && artwork is null)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "Steam no devolvió detalles para este AppID.");

        var fields = details is not null
            ? new Dictionary<GameMetadataField, string?>(details.Fields)
            : new Dictionary<GameMetadataField, string?>();

        DateTimeOffset? releaseDate = null;
        if (fields.TryGetValue(GameMetadataField.ReleaseDate, out var rawDate)
            && !string.IsNullOrWhiteSpace(rawDate)
            && DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
        {
            releaseDate = parsedDate;
        }

        var images = BuildImages(appId, artwork, out var backgrounds);
        var title = artwork?.Name ?? $"Steam App {appId}";
        return new MetadataCandidate(
            "Steam",
            appId.ToString(CultureInfo.InvariantCulture),
            title,
            ["PC (Microsoft Windows)", "Linux"],
            releaseDate,
            fields,
            images)
        {
            BackgroundImageCandidates = backgrounds
        };
    }

    private async Task<SteamStoreSearchMatch?> FetchArtworkSafeAsync(uint appId, CancellationToken ct)
    {
        try { return await _search.GetAppArtworkAsync(appId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or IOException) { return null; }
    }

    private static MetadataCandidate MapSearchMatch(SteamStoreSearchMatch match)
    {
        var images = BuildImages(match.AppId, match, out var backgrounds);
        return new MetadataCandidate(
            "Steam",
            match.AppId.ToString(CultureInfo.InvariantCulture),
            match.Name,
            ["PC (Microsoft Windows)", "Linux"],
            ReleaseDate: null,
            new Dictionary<GameMetadataField, string?>(),
            images)
        {
            BackgroundImageCandidates = backgrounds
        };
    }

    private static Dictionary<MetadataImageRole, string?> BuildImages(
        uint appId,
        SteamStoreSearchMatch? match,
        out string[] backgrounds)
    {
        var images = new Dictionary<MetadataImageRole, string?>();
        if (match is not null)
        {
            if (match.EnumeratePortraitCoverUrls().FirstOrDefault() is { } cover)
                images[MetadataImageRole.Cover] = cover;
            backgrounds = match.EnumerateHeroBannerUrls()
                .Concat(match.EnumerateHeroFallbackUrls())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
            if (backgrounds.Length > 0)
                images[MetadataImageRole.Background] = backgrounds[0];
            if (match.EnumerateLogoUrls().FirstOrDefault() is { } logo)
                images[MetadataImageRole.Logo] = logo;
            if (!string.IsNullOrWhiteSpace(match.TinyImageUrl))
                images[MetadataImageRole.Icon] = match.TinyImageUrl;
        }
        else
        {
            var idText = appId.ToString(CultureInfo.InvariantCulture);
            images[MetadataImageRole.Cover] = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{idText}/library_600x900.jpg";
            var hero = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{idText}/library_hero.jpg";
            images[MetadataImageRole.Background] = hero;
            images[MetadataImageRole.Logo] = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{idText}/logo.png";
            backgrounds = [hero];
        }

        return images;
    }

    public void Dispose()
    {
        if (_ownsSearch) _search.Dispose();
        if (_ownsDetails) _details.Dispose();
    }
}

/// <summary>
/// Built-in cross-platform Epic Games Store metadata provider implementing <see cref="IGameMetadataProvider"/>.
/// Uses Epic's public catalog GraphQL/content endpoints and optionally enriches with authenticated
/// <see cref="EpicApiClient"/> metadata when a session provider is supplied.
/// </summary>
public sealed class CoreEpicMetadataProvider : IGameMetadataProvider, IDisposable
{
    private const string GraphQlEndpoint = "https://graphql.epicgames.com/graphql";
    private const string ProductMappingEndpoint = "https://store-content-ipv4.ak.epicgames.com/api/content/productmapping";
    private const int MaxResponseBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromHours(12);

    private const string SearchStoreQuery = """
        query searchStoreQuery($keywords: String!, $country: String!, $locale: String!, $count: Int!) {
          Catalog {
            searchStore(keywords: $keywords, country: $country, locale: $locale, count: $count, category: "games/edition/base|bundles/games") {
              elements {
                id
                title
                namespace
                description
                effectiveDate
                releaseDate
                seller { name }
                developerDisplayName
                publisherDisplayName
                keyImages { type url }
                categories { path }
                tags { name }
              }
            }
          }
        }
        """;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly EpicApiClient? _authenticatedClient;
    private readonly Func<CancellationToken, Task<EpicSession?>>? _sessionProvider;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, MetadataCandidate Candidate)> _detailsCache = new(StringComparer.OrdinalIgnoreCase);
    private (DateTimeOffset Expires, IReadOnlyDictionary<string, string> Slugs)? _productIndex;

    public CoreEpicMetadataProvider(
        HttpClient? httpClient = null,
        EpicApiClient? authenticatedClient = null,
        Func<CancellationToken, Task<EpicSession?>>? sessionProvider = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All
        })
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestHeaders = { UserAgent = { new("LaunchLess", "1.0") } }
        };
        _authenticatedClient = authenticatedClient;
        _sessionProvider = sessionProvider;
    }

    public string Name => "Epic";
    public string Id => "Epic";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var title = query.Title.Trim();
        if (title.Length < 2 || title.Length > 120 || title.Any(char.IsControl))
            throw new ArgumentException("Escribe un título de entre 2 y 120 caracteres.", nameof(query));

        var country = LocalizationService.ProviderRegion.TwoLetterISORegionName;
        if (string.IsNullOrWhiteSpace(country) || country.Length != 2) country = "US";
        var locale = LocalizationService.CurrentCode;

        var payload = JsonSerializer.Serialize(new
        {
            query = SearchStoreQuery,
            variables = new
            {
                keywords = title,
                country = country.ToUpperInvariant(),
                locale,
                count = 15
            }
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlEndpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        byte[] bytes;
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new MetadataProviderException(MetadataProviderFailure.RateLimited, "Epic Games Store limitó temporalmente las búsquedas.");
            if (!response.IsSuccessStatusCode)
                throw new MetadataProviderException(MetadataProviderFailure.ServiceUnavailable, $"Epic Games Store respondió HTTP {(int)response.StatusCode}.");
            bytes = await ReadBoundedAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (MetadataProviderException) { throw; }
        catch (HttpRequestException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.Network, "No se pudo conectar con Epic Games Store.", ex);
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || !data.TryGetProperty("Catalog", out var catalog)
                || !catalog.TryGetProperty("searchStore", out var search)
                || !search.TryGetProperty("elements", out var elements)
                || elements.ValueKind != JsonValueKind.Array)
                return [];

            var results = new List<MetadataCandidate>();
            foreach (var element in elements.EnumerateArray())
            {
                if (ParseSearchElement(element) is not { } candidate) continue;
                if (query.Year is { } year && candidate.ReleaseDate?.Year != year) continue;
                results.Add(candidate);
                if (_detailsCache.Count < 512)
                    _detailsCache[candidate.ExternalId] = (DateTimeOffset.UtcNow.AddMinutes(10), candidate);
            }
            return results;
        }
        catch (JsonException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "Epic Games Store devolvió JSON no válido.", ex);
        }
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "Identificador de Epic Games no válido.");

        var trimmedId = externalId.Trim();
        if (_detailsCache.TryGetValue(trimmedId, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Candidate;

        // Support "namespace:catalogItemId" or raw "namespace"
        var parts = trimmedId.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ns = parts[0];
        var catalogItemId = parts.Length >= 2 ? parts[1] : null;

        if (_authenticatedClient is not null && _sessionProvider is not null)
        {
            try
            {
                var session = await _sessionProvider(cancellationToken).ConfigureAwait(false);
                if (session is not null)
                {
                    var item = new EpicLibraryItem(ns, catalogItemId ?? ns, ns, "PUBLIC", Title: null);
                    var storeMeta = await _authenticatedClient.GetStoreMetadataAsync(session, item, cancellationToken).ConfigureAwait(false);
                    var catalog = catalogItemId is not null
                        ? await _authenticatedClient.GetCatalogAsync(session, item, cancellationToken).ConfigureAwait(false)
                        : null;
                    if (catalog is not null || storeMeta.Description is not null || storeMeta.Developer is not null)
                    {
                        var authCandidate = BuildAuthenticatedCandidate(trimmedId, storeMeta, catalog);
                        _detailsCache[trimmedId] = (DateTimeOffset.UtcNow.AddMinutes(10), authCandidate);
                        return authCandidate;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is EpicApiException or HttpRequestException or IOException)
            {
                // Fall back to public product page metadata below.
            }
        }

        if (!IsEpicNamespace(ns))
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "Identificador de Epic Games no válido.");

        var slugs = await GetProductIndexAsync(cancellationToken).ConfigureAwait(false);
        if (!slugs.TryGetValue(ns, out var slug))
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "No se encontró el juego en el catálogo público de Epic Games.");

        var locale = LocalizationService.CurrentCode;
        var productJson = await FetchPublicProductPageAsync(slug, locale, cancellationToken).ConfigureAwait(false)
            ?? (!string.Equals(locale, "en-US", StringComparison.OrdinalIgnoreCase)
                ? await FetchPublicProductPageAsync(slug, "en-US", cancellationToken).ConfigureAwait(false)
                : null);

        if (productJson is null)
            throw new MetadataProviderException(MetadataProviderFailure.NotFound, "Epic Games no devolvió la ficha del juego.");

        try
        {
            using var doc = JsonDocument.Parse(productJson);
            var candidate = ParsePublicProductPage(doc.RootElement, trimmedId)
                ?? throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La ficha de Epic Games no contenía metadatos válidos.");
            _detailsCache[trimmedId] = (DateTimeOffset.UtcNow.AddMinutes(10), candidate);
            return candidate;
        }
        catch (JsonException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "Epic Games devolvió una ficha JSON no válida.", ex);
        }
    }

    private async Task<byte[]?> FetchPublicProductPageAsync(string slug, string locale, CancellationToken ct)
    {
        var uri = new Uri($"https://store-content-ipv4.ak.epicgames.com/api/{Uri.EscapeDataString(locale)}/content/products/{Uri.EscapeDataString(slug)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new MetadataProviderException(MetadataProviderFailure.RateLimited, "Epic Games limitó temporalmente las peticiones.");
        if (!response.IsSuccessStatusCode) return null;
        return await ReadBoundedAsync(response, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, string>> GetProductIndexAsync(CancellationToken ct)
    {
        if (_productIndex is { } cached && cached.Expires > DateTimeOffset.UtcNow)
            return cached.Slugs;

        await _indexGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_productIndex is { } current && current.Expires > DateTimeOffset.UtcNow)
                return current.Slugs;

            using var request = new HttpRequestMessage(HttpMethod.Get, ProductMappingEndpoint);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new MetadataProviderException(MetadataProviderFailure.ServiceUnavailable, $"Epic Games respondió HTTP {(int)response.StatusCode}.");
            var payload = await ReadBoundedAsync(response, ct).ConfigureAwait(false);
            var slugs = EpicStoreScreenshotProvider.ParseIndex(payload);
            _productIndex = (DateTimeOffset.UtcNow + IndexLifetime, slugs);
            return slugs;
        }
        catch (JsonException ex)
        {
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "El índice de productos de Epic Games no es válido.", ex);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    private static MetadataCandidate BuildAuthenticatedCandidate(string externalId, EpicStoreMetadata meta, EpicCatalogItem? catalog)
    {
        var description = meta.Description ?? catalog?.Description;
        var releaseText = meta.ReleaseDate ?? catalog?.ReleaseDate;
        DateTimeOffset? releaseDate = null;
        if (!string.IsNullOrWhiteSpace(releaseText)
            && DateTimeOffset.TryParse(releaseText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            releaseDate = parsed;
        }

        var genres = meta.Genres is { Count: > 0 } ? meta.Genres : catalog?.Genres;
        var developer = meta.Developer ?? catalog?.Developer;
        var publisher = meta.Publisher ?? catalog?.Publisher;

        var fields = new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = description,
            [GameMetadataField.ReleaseDate] = releaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            [GameMetadataField.Genres] = genres is { Count: > 0 } ? string.Join(Environment.NewLine, genres) : null,
            [GameMetadataField.Developers] = developer,
            [GameMetadataField.Publishers] = publisher
        };

        var images = new Dictionary<MetadataImageRole, string?>();
        var backgrounds = new List<string>();
        if (catalog?.Images is { Count: > 0 } keyImages)
        {
            ExtractEpicImages(keyImages.Select(i => (i.Type, i.Url)), images, backgrounds);
        }

        return new MetadataCandidate(
            "Epic",
            externalId,
            catalog?.Title ?? externalId,
            ["PC (Microsoft Windows)"],
            releaseDate,
            fields,
            images)
        {
            BackgroundImageCandidates = backgrounds
        };
    }

    private static MetadataCandidate? ParseSearchElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var title = ReadString(element, "title").Trim();
        var ns = ReadString(element, "namespace").Trim();
        var id = ReadString(element, "id").Trim();
        if (title.Length == 0 || (ns.Length == 0 && id.Length == 0)) return null;

        var externalId = ns.Length > 0 && id.Length > 0 ? $"{ns}:{id}" : (ns.Length > 0 ? ns : id);
        var description = MetadataValueCodec.HtmlToPlainText(ReadString(element, "description"));
        var developer = ReadString(element, "developerDisplayName").Trim();
        var publisher = ReadString(element, "publisherDisplayName").Trim();
        if (publisher.Length == 0 && element.TryGetProperty("seller", out var seller) && seller.ValueKind == JsonValueKind.Object)
            publisher = ReadString(seller, "name").Trim();

        DateTimeOffset? releaseDate = null;
        var rawDate = ReadString(element, "releaseDate");
        if (string.IsNullOrWhiteSpace(rawDate)) rawDate = ReadString(element, "effectiveDate");
        if (DateTimeOffset.TryParse(rawDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate)
            && parsedDate.Year is >= 1975 and <= 2200)
        {
            releaseDate = parsedDate;
        }

        var fields = new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = description.Length > 0 ? description : null,
            [GameMetadataField.ReleaseDate] = releaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            [GameMetadataField.Developers] = developer.Length > 0 ? developer : null,
            [GameMetadataField.Publishers] = publisher.Length > 0 ? publisher : null
        };

        var images = new Dictionary<MetadataImageRole, string?>();
        var backgrounds = new List<string>();
        if (element.TryGetProperty("keyImages", out var keyImages) && keyImages.ValueKind == JsonValueKind.Array)
        {
            var pairs = keyImages.EnumerateArray()
                .Where(img => img.ValueKind == JsonValueKind.Object)
                .Select(img => (ReadString(img, "type"), ReadString(img, "url")));
            ExtractEpicImages(pairs, images, backgrounds);
        }

        return new MetadataCandidate(
            "Epic",
            externalId,
            title,
            ["PC (Microsoft Windows)"],
            releaseDate,
            fields,
            images)
        {
            BackgroundImageCandidates = backgrounds
        };
    }

    private static MetadataCandidate? ParsePublicProductPage(JsonElement root, string externalId)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var title = ReadString(root, "productName").Trim();

        string? description = null;
        string? developer = null;
        string? publisher = null;
        DateTimeOffset? releaseDate = null;
        var images = new Dictionary<MetadataImageRole, string?>();
        var backgrounds = new List<string>();

        if (root.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array)
        {
            foreach (var page in pages.EnumerateArray())
            {
                if (page.ValueKind != JsonValueKind.Object || !string.Equals(ReadString(page, "type"), "productHome", StringComparison.Ordinal))
                    continue;
                if (!page.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    continue;

                if (data.TryGetProperty("about", out var about) && about.ValueKind == JsonValueKind.Object)
                {
                    if (title.Length == 0) title = ReadString(about, "title").Trim();
                    description = MetadataValueCodec.HtmlToPlainText(ReadString(about, "description"));
                    developer = ReadString(about, "developerAttribution").Trim();
                    publisher = ReadString(about, "publisherAttribution").Trim();
                    if (about.TryGetProperty("image", out var aboutImage) && aboutImage.ValueKind == JsonValueKind.Object)
                    {
                        var src = ReadString(aboutImage, "src");
                        if (IsSafeHttpsUrl(src)) images.TryAdd(MetadataImageRole.Cover, src);
                    }
                }

                if (data.TryGetProperty("hero", out var hero) && hero.ValueKind == JsonValueKind.Object)
                {
                    var bg = ReadString(hero, "backgroundImageUrl");
                    if (IsSafeHttpsUrl(bg))
                    {
                        images.TryAdd(MetadataImageRole.Background, bg);
                        backgrounds.Add(bg);
                    }
                    var logo = ReadString(hero, "logoImage") is { Length: > 0 } rawLogo
                        ? rawLogo
                        : (hero.TryGetProperty("logoImage", out var logoObj) && logoObj.ValueKind == JsonValueKind.Object
                            ? ReadString(logoObj, "src")
                            : "");
                    if (IsSafeHttpsUrl(logo)) images.TryAdd(MetadataImageRole.Logo, logo);
                }

                if (data.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    var rawRelease = ReadString(meta, "releaseDate");
                    if (DateTimeOffset.TryParse(rawRelease, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                        && parsed.Year is >= 1975 and <= 2200)
                        releaseDate = parsed;
                    if (string.IsNullOrWhiteSpace(developer)) developer = ReadString(meta, "developer").Trim();
                    if (string.IsNullOrWhiteSpace(publisher)) publisher = ReadString(meta, "publisher").Trim();
                }
                break;
            }
        }

        if (title.Length == 0) return null;
        var fields = new Dictionary<GameMetadataField, string?>
        {
            [GameMetadataField.Description] = string.IsNullOrWhiteSpace(description) ? null : description,
            [GameMetadataField.ReleaseDate] = releaseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            [GameMetadataField.Developers] = string.IsNullOrWhiteSpace(developer) ? null : developer,
            [GameMetadataField.Publishers] = string.IsNullOrWhiteSpace(publisher) ? null : publisher
        };

        return new MetadataCandidate(
            "Epic",
            externalId,
            title,
            ["PC (Microsoft Windows)"],
            releaseDate,
            fields,
            images)
        {
            BackgroundImageCandidates = backgrounds
        };
    }

    private static void ExtractEpicImages(
        IEnumerable<(string Type, string Url)> keyImages,
        Dictionary<MetadataImageRole, string?> images,
        List<string> backgrounds)
    {
        string? tall = null, wide = null, logo = null, thumb = null;
        foreach (var (type, url) in keyImages)
        {
            if (!IsSafeHttpsUrl(url)) continue;
            if (type is "OfferImageTall" or "DieselGameBoxTall" or "VaultClosed")
                tall ??= url;
            else if (type is "DieselStoreFrontWide" or "OfferImageWide" or "DieselGameBoxWide" or "FeaturedMedia")
            {
                wide ??= url;
                if (!backgrounds.Contains(url, StringComparer.OrdinalIgnoreCase))
                    backgrounds.Add(url);
            }
            else if (type is "ProductLogo" or "DieselGameBoxLogo")
                logo ??= url;
            else if (type is "Thumbnail" or "DieselGameBox")
                thumb ??= url;
        }

        if ((tall ?? thumb) is { } cover) images[MetadataImageRole.Cover] = cover;
        if (wide is not null) images[MetadataImageRole.Background] = wide;
        if (logo is not null) images[MetadataImageRole.Logo] = logo;
        if (thumb is not null) images[MetadataImageRole.Icon] = thumb;
    }

    private static bool IsSafeHttpsUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static bool IsEpicNamespace(string? value) =>
        value is { Length: > 0 and <= 64 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de Epic Games supera el tamaño permitido.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxResponseBytes)
                throw new MetadataProviderException(MetadataProviderFailure.InvalidResponse, "La respuesta de Epic Games supera el tamaño permitido.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        _indexGate.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
