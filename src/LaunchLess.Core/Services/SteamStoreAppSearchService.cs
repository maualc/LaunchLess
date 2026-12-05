using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

public sealed record SteamStoreSearchMatch(
    uint AppId,
    string Name,
    string? TinyImageUrl = null,
    IReadOnlyList<string>? PortraitCoverUrls = null,
    string? ResolvedHeaderImageUrl = null,
    IReadOnlyList<string>? HeroBannerUrls = null,
    IReadOnlyList<string>? BackgroundFallbackUrls = null,
    IReadOnlyList<string>? LogoUrls = null,
    IReadOnlyList<string>? StoreCapsuleUrls = null,
    IReadOnlyList<string>? StoreScreenshotUrls = null,
    SteamStoreReviewSummary? ReviewSummary = null)
{
    public string PortraitCoverUrl =>
        PortraitCoverUrls is { Count: > 0 }
            ? PortraitCoverUrls[0]
            : $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{AppId.ToString(CultureInfo.InvariantCulture)}/library_600x900.jpg";

    public string HeaderImageUrl =>
        !string.IsNullOrWhiteSpace(ResolvedHeaderImageUrl)
            ? ResolvedHeaderImageUrl
            : $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{AppId.ToString(CultureInfo.InvariantCulture)}/header.jpg";

    public IEnumerable<string> EnumeratePortraitCoverUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (PortraitCoverUrls is not null)
        {
            foreach (var url in PortraitCoverUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                    yield return url;
            }
        }

        var appIdText = AppId.ToString(CultureInfo.InvariantCulture);
        var fastlyDefault = $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appIdText}/library_600x900.jpg";
        if (seen.Add(fastlyDefault)) yield return fastlyDefault;

        var akamaiDefault = $"https://cdn.akamai.steamstatic.com/steam/apps/{appIdText}/library_600x900.jpg";
        if (seen.Add(akamaiDefault)) yield return akamaiDefault;
    }

    public IEnumerable<string> EnumerateHeroBannerUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (HeroBannerUrls is not null)
        {
            foreach (var url in HeroBannerUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                    yield return url;
            }
        }

        var appIdText = AppId.ToString(CultureInfo.InvariantCulture);
        foreach (var fallback in new[]
        {
            $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appIdText}/library_hero_2x.jpg",
            $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appIdText}/library_hero.jpg",
            $"https://cdn.akamai.steamstatic.com/steam/apps/{appIdText}/library_hero.jpg"
        })
        {
            if (seen.Add(fallback)) yield return fallback;
        }
    }

    public IEnumerable<string> EnumerateHeroFallbackUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (BackgroundFallbackUrls is not null)
        {
            foreach (var url in BackgroundFallbackUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                    yield return url;
            }
        }

        if (!string.IsNullOrWhiteSpace(HeaderImageUrl) && seen.Add(HeaderImageUrl))
            yield return HeaderImageUrl;
    }

    public IEnumerable<string> EnumerateLogoUrls()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (LogoUrls is not null)
        {
            foreach (var url in LogoUrls)
            {
                if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
                    yield return url;
            }
        }

        var appIdText = AppId.ToString(CultureInfo.InvariantCulture);
        foreach (var fallback in new[]
        {
            $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appIdText}/logo_2x.png",
            $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appIdText}/logo.png",
            $"https://cdn.akamai.steamstatic.com/steam/apps/{appIdText}/logo_2x.png",
            $"https://cdn.akamai.steamstatic.com/steam/apps/{appIdText}/logo.png"
        })
        {
            if (seen.Add(fallback)) yield return fallback;
        }
    }
}

public sealed record SteamStoreReviewSummary(string Label, int Count);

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
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("LaunchLess/1.0 (+https://github.com/maualc/LaunchLess)");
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
        foreach (var candidate in new[] { normalized, current }.Distinct(StringComparer.Ordinal))
        {
            if (TryReplaceTrailingRomanNumeral(candidate, out var arabic) && !results.Contains(arabic, StringComparer.Ordinal))
                results.Add(arabic);
        }
        return results;
    }

    private static bool TryReplaceTrailingRomanNumeral(string normalized, out string replaced)
    {
        foreach (var (roman, arabic) in new[] { (" ii", " 2"), (" iii", " 3"), (" iv", " 4"), (" vi", " 6") })
        {
            if (normalized.EndsWith(roman, StringComparison.Ordinal))
            {
                var stem = normalized[..^roman.Length];
                if (stem.Replace(" ", "", StringComparison.Ordinal).Length >= 4)
                {
                    replaced = stem + arabic;
                    return true;
                }
            }
        }
        replaced = string.Empty;
        return false;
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

    public async Task<IReadOnlyList<SteamStoreSearchMatch>> SearchMatchesAsync(
        string query,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 256) return [];
        var normalized = NormalizeTitle(query);
        if (normalized.Length == 0) return [];
        var searchTerm = CleanSearchTerm(query);
        if (searchTerm.Length == 0) searchTerm = normalized;
        var country = LocalizationService.ProviderRegion.TwoLetterISORegionName;
        if (string.IsNullOrWhiteSpace(country) || country.Length != 2) country = "US";
        else country = country.ToUpperInvariant();
        var language = LocalizationService.SteamLanguage;
        var capped = Math.Clamp(limit, 1, 20);
        var items = await FetchGameSuggestionsAsync(searchTerm, capped, country, language, cancellationToken);
        var seen = new HashSet<uint>();
        var matches = new List<SteamStoreSearchMatch>(Math.Min(capped, items.Count));
        foreach (var item in items)
        {
            if (!seen.Add(item.AppId)) continue;
            matches.Add(item);
            if (matches.Count >= capped) break;
        }
        return matches;
    }

    private async Task<IReadOnlyList<SteamStoreSearchMatch>> FetchGameSuggestionsAsync(
        string searchTerm,
        int maxResults,
        string countryCode,
        string language,
        CancellationToken cancellationToken)
    {
        var inputJson = JsonSerializer.Serialize(new
        {
            search_term = searchTerm,
            max_results = maxResults,
            filters = new
            {
                type_filters = new
                {
                    include_games = true,
                    include_dlc = false,
                    include_software = false,
                    include_videos = false,
                    include_hardware = false,
                    include_mods = false,
                    include_soundtracks = false,
                    include_demos = false,
                    include_bundles = false
                }
            },
            context = new
            {
                language,
                country_code = countryCode
            },
            data_request = new
            {
                include_assets = true,
                include_assets_without_overrides = true
            }
        });

        var endpoint = new Uri($"https://api.steampowered.com/IStoreQueryService/SearchSuggestions/v1/?input_json={Uri.EscapeDataString(inputJson)}");
        return await FetchStoreItemsAsync(endpoint, requireGame: true, cancellationToken);
    }

    internal Task<SteamStoreSearchMatch?> GetAppArtworkAsync(uint appId, CancellationToken cancellationToken) =>
        GetAppDetailsAsync(appId, LocalizationService.ProviderRegion.TwoLetterISORegionName.ToUpperInvariant(), false, cancellationToken);

    internal Task<SteamStoreSearchMatch?> GetFeaturedOfferMediaAsync(uint appId, string countryCode, CancellationToken cancellationToken) =>
        GetAppDetailsAsync(appId, countryCode, true, cancellationToken);

    private async Task<SteamStoreSearchMatch?> GetAppDetailsAsync(
        uint appId, string countryCode, bool includeFeaturedMedia, CancellationToken cancellationToken)
    {
        var inputJson = JsonSerializer.Serialize(new
        {
            ids = new[] { new { appid = appId } },
            context = new { language = LocalizationService.SteamLanguage, country_code = countryCode },
            data_request = new
            {
                include_assets = true,
                include_assets_without_overrides = true,
                include_screenshots = includeFeaturedMedia,
                include_reviews = includeFeaturedMedia
            }
        });
        var endpoint = new Uri($"https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json={Uri.EscapeDataString(inputJson)}");
        var items = await FetchStoreItemsAsync(endpoint, requireGame: false, cancellationToken);
        return items.FirstOrDefault(item => item.AppId == appId);
    }

    private async Task<IReadOnlyList<SteamStoreSearchMatch>> FetchStoreItemsAsync(
        Uri endpoint, bool requireGame, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            throw new InvalidDataException("Steam returned an unexpected redirect while searching for the game.");
        if (response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", Port: 443 }
            || !string.Equals(response.RequestMessage.RequestUri.IdnHost, "api.steampowered.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Steam returned an unexpected address while searching for the game.");
        response.EnsureSuccessStatusCode();

        var payload = await ReadBoundedAsync(response, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("response", out var responseElement)
                || responseElement.ValueKind != JsonValueKind.Object
                || !responseElement.TryGetProperty("store_items", out var items)
                || items.ValueKind != JsonValueKind.Array)
                return [];

            var results = new List<SteamStoreSearchMatch>();
            foreach (var item in items.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object) continue;

                // Strictly keep full games only: EStoreItemType.App (0) and EStoreAppType.Game (0).
                if (requireGame && (!TryReadInt32(item, "item_type", out var itemType) || itemType != 0
                    || !TryReadInt32(item, "type", out var appType) || appType != 0)) continue;

                if (!item.TryGetProperty("appid", out var appIdElement) || !TryReadAppId(appIdElement, out var appId)) continue;
                if (!item.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String) continue;
                var itemName = nameElement.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(itemName)) continue;

                var portraitUrls = new List<string>();
                var heroBannerUrls = new List<string>();
                var backgroundFallbackUrls = new List<string>();
                var logoUrls = new List<string>();
                var storeCapsuleUrls = new List<string>();
                string? headerUrl = null;
                string? smallCapsuleUrl = null;

                CollectStoreItemAssets(item, "assets", portraitUrls, heroBannerUrls, backgroundFallbackUrls, logoUrls, storeCapsuleUrls, ref headerUrl, ref smallCapsuleUrl);
                CollectStoreItemAssets(item, "assets_without_overrides", portraitUrls, heroBannerUrls, backgroundFallbackUrls, logoUrls, storeCapsuleUrls, ref headerUrl, ref smallCapsuleUrl);

                results.Add(new SteamStoreSearchMatch(
                    appId,
                    itemName,
                    TinyImageUrl: smallCapsuleUrl,
                    PortraitCoverUrls: portraitUrls.Count > 0 ? portraitUrls : null,
                    ResolvedHeaderImageUrl: headerUrl,
                    HeroBannerUrls: heroBannerUrls.Count > 0 ? heroBannerUrls : null,
                    BackgroundFallbackUrls: backgroundFallbackUrls.Count > 0 ? backgroundFallbackUrls : null,
                    LogoUrls: logoUrls.Count > 0 ? logoUrls : null,
                    StoreCapsuleUrls: storeCapsuleUrls.Count > 0 ? storeCapsuleUrls : null,
                    StoreScreenshotUrls: ReadStoreScreenshots(item, appId),
                    ReviewSummary: ReadStoreReviews(item)));
            }

            return results;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Steam returned an invalid game search result.", exception);
        }
    }

    private static void CollectStoreItemAssets(
        JsonElement item,
        string propertyName,
        List<string> portraitUrls,
        List<string> heroBannerUrls,
        List<string> backgroundFallbackUrls,
        List<string> logoUrls,
        List<string> storeCapsuleUrls,
        ref string? headerUrl,
        ref string? smallCapsuleUrl)
    {
        if (!item.TryGetProperty(propertyName, out var assets) || assets.ValueKind != JsonValueKind.Object) return;
        if (!assets.TryGetProperty("asset_url_format", out var formatElement) || formatElement.ValueKind != JsonValueKind.String) return;
        var format = formatElement.GetString();
        if (string.IsNullOrWhiteSpace(format)) return;

        AddResolvedAsset(assets, format, "main_capsule_2x", storeCapsuleUrls);
        AddResolvedAsset(assets, format, "main_capsule", storeCapsuleUrls);
        AddResolvedAsset(assets, format, "library_capsule", portraitUrls);
        AddResolvedAsset(assets, format, "library_capsule_2x", portraitUrls);
        AddResolvedAsset(assets, format, "hero_capsule", portraitUrls);

        AddResolvedAsset(assets, format, "library_hero_2x", heroBannerUrls);
        AddResolvedAsset(assets, format, "library_hero", heroBannerUrls);

        AddResolvedAsset(assets, format, "raw_page_background", backgroundFallbackUrls);
        AddResolvedAsset(assets, format, "page_background", backgroundFallbackUrls);

        AddResolvedAsset(assets, format, "library_logo_2x", logoUrls);
        AddResolvedAsset(assets, format, "library_logo", logoUrls);
        AddResolvedAsset(assets, format, "logo_2x", logoUrls);
        AddResolvedAsset(assets, format, "logo", logoUrls);

        headerUrl ??= ResolveStoreAssetUrl(format, ReadStringProperty(assets, "header"))
            ?? ResolveStoreAssetUrl(format, ReadStringProperty(assets, "main_capsule"));
        smallCapsuleUrl ??= ResolveStoreAssetUrl(format, ReadStringProperty(assets, "small_capsule"));
    }

    private static IReadOnlyList<string>? ReadStoreScreenshots(JsonElement item, uint appId)
    {
        if (!item.TryGetProperty("screenshots", out var screenshots) || screenshots.ValueKind != JsonValueKind.Object
            || !screenshots.TryGetProperty("all_ages_screenshots", out var gallery) || gallery.ValueKind != JsonValueKind.Array)
            return null;

        var appPath = $"steam/apps/{appId.ToString(CultureInfo.InvariantCulture)}/";
        var candidates = new List<(int Order, string Url)>();
        foreach (var image in gallery.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object || ReadStringProperty(image, "filename") is not { } file
                || !file.StartsWith(appPath, StringComparison.Ordinal)
                || ResolveStoreAssetUrl("${FILENAME}", file) is not { } url) continue;
            candidates.Add((TryReadInt32(image, "ordinal", out var order) ? order : int.MaxValue, url));
        }

        return candidates.OrderBy(image => image.Order).Select(image => image.Url)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
    }

    private static SteamStoreReviewSummary? ReadStoreReviews(JsonElement item)
    {
        if (!item.TryGetProperty("reviews", out var reviews) || reviews.ValueKind != JsonValueKind.Object) return null;
        return ReadSummary("summary_language_specific") ?? ReadSummary("summary_filtered");

        SteamStoreReviewSummary? ReadSummary(string key) =>
            reviews.TryGetProperty(key, out var summary) && summary.ValueKind == JsonValueKind.Object
            && TryReadInt32(summary, "review_count", out var count) && count > 0
            && ReadStringProperty(summary, "review_score_label") is { Length: > 0 } label
                ? new SteamStoreReviewSummary(label, count) : null;
    }

    private static void AddResolvedAsset(JsonElement assets, string format, string fieldName, List<string> target)
    {
        var resolved = ResolveStoreAssetUrl(format, ReadStringProperty(assets, fieldName));
        if (resolved is not null && !target.Contains(resolved, StringComparer.OrdinalIgnoreCase))
            target.Add(resolved);
    }

    private static string? ReadStringProperty(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryReadInt32(JsonElement obj, string propertyName, out int value)
    {
        value = -1;
        if (!obj.TryGetProperty(propertyName, out var prop)) return false;
        if (prop.ValueKind == JsonValueKind.Number) return prop.TryGetInt32(out value);
        if (prop.ValueKind == JsonValueKind.String)
            return int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        return false;
    }

    private static string? ResolveStoreAssetUrl(string assetUrlFormat, string? fileName)
    {
        if (string.IsNullOrWhiteSpace(assetUrlFormat) || string.IsNullOrWhiteSpace(fileName)) return null;
        if (!assetUrlFormat.Contains("${FILENAME}", StringComparison.Ordinal)) return null;

        var trimmedFile = fileName.Trim().TrimStart('/');
        if (trimmedFile.Length == 0
            || trimmedFile.Contains("..", StringComparison.Ordinal)
            || trimmedFile.Contains('\\', StringComparison.Ordinal)
            || trimmedFile.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        var relative = assetUrlFormat.Trim().TrimStart('/').Replace("${FILENAME}", trimmedFile, StringComparison.Ordinal);
        if (relative.Contains("..", StringComparison.Ordinal)
            || relative.Contains('\\', StringComparison.Ordinal)
            || relative.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        var candidate = $"https://shared.fastly.steamstatic.com/store_item_assets/{relative}";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.IdnHost, "shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private async Task<IReadOnlyList<(uint AppId, string Name)>> SearchAppsAsync(string title, CancellationToken cancellationToken)
    {
        var normalizedTitle = NormalizeTitle(title);
        if (normalizedTitle.Length == 0) return [];
        var searchTerm = CleanSearchTerm(title);
        if (searchTerm.Length == 0) searchTerm = normalizedTitle;
        var items = await FetchStoreSearchAsync(searchTerm, "us", "english", cancellationToken);
        return items.Select(item => (item.AppId, item.Name)).ToArray();
    }

    private async Task<IReadOnlyList<SteamStoreSearchMatch>> FetchStoreSearchAsync(
        string searchTerm,
        string country,
        string language,
        CancellationToken cancellationToken)
    {
        var endpoint = new Uri($"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(searchTerm)}&cc={Uri.EscapeDataString(country)}&l={Uri.EscapeDataString(language)}");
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

            var results = new List<SteamStoreSearchMatch>();
            foreach (var item in items.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                    || !string.Equals(type.GetString(), "app", StringComparison.Ordinal)
                    || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("id", out var id) || !TryReadAppId(id, out var appId)) continue;
                var itemName = name.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(itemName)) continue;
                string? tinyImage = null;
                if (item.TryGetProperty("tiny_image", out var imageElement)
                    && imageElement.ValueKind == JsonValueKind.String
                    && imageElement.GetString() is { } rawImage
                    && Uri.TryCreate(rawImage, UriKind.Absolute, out var imageUri)
                    && imageUri.Scheme == Uri.UriSchemeHttps)
                {
                    tinyImage = imageUri.AbsoluteUri;
                }
                results.Add(new SteamStoreSearchMatch(appId, itemName, tinyImage));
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
