using LauncherLess.Desktop.Models.Offers;
using HtmlAgilityPack;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>Reads Steam's public, paginated specials search results.</summary>
public sealed class SteamStoreOffersProvider : IGameOffersProvider, IDisposable
{
    private const string SearchUrl = "https://store.steampowered.com/search/";
    private const int PageSize = 100;
    private const int MaximumPages = 30;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SteamStoreOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
    }

    public string Provider => "SteamStore";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("steam"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Steam está desactivada.");

        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        var offers = request.PreviousOffers?.ToList() ?? [];
        var start = ParseCursor(request.ResumeCursor);
        var pages = Math.Clamp(request.PageLimit, 1, MaximumPages);

        for (var page = 0; page < pages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = OfferHttp.WithQuery(SearchUrl,
            [
                new("specials", "1"),
                new("category1", "998"),
                new("cc", country.ToLowerInvariant()),
                new("l", ResolveLanguage(country)),
                new("count", PageSize.ToString(CultureInfo.InvariantCulture)),
                new("start", start.ToString(CultureInfo.InvariantCulture))
            ]);

            byte[] body;
            try { (_, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OfferApiException error) when (offers.Count > 0)
            {
                return Partial(offers, start, error.Failure.ToString());
            }

            SteamSearchPage result;
            try { result = ParsePage(body, country); }
            catch (OfferApiException) when (offers.Count > 0)
            {
                return Partial(offers, start, "Protocol");
            }

            offers.AddRange(result.Offers);
            Deduplicate(offers);
            if (result.RowCount < PageSize)
                return Complete(offers, country);

            start = checked(start + PageSize);
        }

        return new OfferProviderBatch(Provider, offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            false, offers, DateTimeOffset.UtcNow,
            $"Se han cargado {offers.Count} ofertas de Steam; el catálogo continúa en la página siguiente.",
            "PageLimit", start.ToString(CultureInfo.InvariantCulture));
    }

    public static SteamSearchPage ParsePage(byte[] body, string countryCode)
    {
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var currency = ResolveCurrency(country, out var fractionDigits);
        var html = Encoding.UTF8.GetString(body);
        var document = new HtmlDocument { OptionFixNestedTags = true, OptionAutoCloseOnEnd = true };
        document.LoadHtml(html);

        var container = document.DocumentNode.SelectSingleNode("//*[@id='search_result_container']");
        if (container is null)
            throw new OfferApiException(OfferApiFailure.Protocol, "Steam devolvió una página que no contiene resultados de ofertas.");

        var selectedRows = container.SelectNodes(".//*[contains(concat(' ',normalize-space(@class),' '),' search_result_row ')]");
        var rows = selectedRows is null ? Array.Empty<HtmlNode>() : selectedRows.Cast<HtmlNode>().ToArray();
        var observedAt = DateTimeOffset.UtcNow;
        var offers = new List<GameOffer>();
        foreach (var row in rows)
            if (TryParseRow(row, country, currency, fractionDigits, observedAt, out var offer)) offers.Add(offer);

        return new SteamSearchPage(rows.Length, offers);
    }

    public static bool TryParseLocalizedMoney(string? text, string currency, int fractionDigits, out OfferMoney? money)
    {
        money = null;
        if (string.IsNullOrWhiteSpace(text) || fractionDigits is < 0 or > 3) return false;
        var numeric = new string(text.Where(ch => char.IsDigit(ch) || ch is '.' or ',').ToArray());
        if (numeric.Length == 0 || numeric.Any(ch => !char.IsDigit(ch) && ch is not ('.' or ','))) return false;

        var lastDot = numeric.LastIndexOf('.');
        var lastComma = numeric.LastIndexOf(',');
        char? decimalSeparator = null;
        if (lastDot >= 0 && lastComma >= 0)
        {
            var last = Math.Max(lastDot, lastComma);
            var digitsAfter = numeric.Length - last - 1;
            if (digitsAfter is > 0 and <= 3) decimalSeparator = numeric[last];
        }
        else if (lastDot >= 0 || lastComma >= 0)
        {
            var separator = lastDot >= 0 ? '.' : ',';
            var digitsAfter = numeric.Length - numeric.LastIndexOf(separator) - 1;
            if (digitsAfter == fractionDigits && fractionDigits > 0) decimalSeparator = separator;
            else if (digitsAfter is > 0 and < 3 && fractionDigits > 0) decimalSeparator = separator;
        }

        var normalized = decimalSeparator is { } decimalMark
            ? string.Concat(numeric.Where(ch => char.IsDigit(ch) || ch == decimalMark)).Replace(decimalMark, '.')
            : new string(numeric.Where(char.IsDigit).ToArray());
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount < 0)
            return false;
        var scale = fractionDigits switch { 0 => 1m, 1 => 10m, 2 => 100m, 3 => 1000m, _ => throw new ArgumentOutOfRangeException(nameof(fractionDigits)) };
        var minor = amount * scale;
        if (minor != decimal.Truncate(minor) || minor > long.MaxValue) return false;
        return OfferMoney.TryFromMinorUnits(decimal.ToInt64(minor), currency, fractionDigits, out money);
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }

    private static bool TryParseRow(HtmlNode row, string country, string currency, int fractionDigits,
        DateTimeOffset observedAt, out GameOffer offer)
    {
        offer = null!;
        var linkNode = row.Name.Equals("a", StringComparison.OrdinalIgnoreCase)
            ? row
            : row.SelectSingleNode(".//a[@href]");
        if (linkNode is null || !Uri.TryCreate(new Uri("https://store.steampowered.com/"), linkNode.GetAttributeValue("href", ""), out var url)
            || !OfferUrlPolicy.IsTrustedOfferUrl(url)
            || !TryGetProductIdentity(url, out var productType, out var productId)) return false;

        var title = ReadNodeText(row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' search_name ')]//*[contains(concat(' ',normalize-space(@class),' '),' title ')]"));
        if (string.IsNullOrWhiteSpace(title)) title = linkNode.GetAttributeValue("aria-label", null)?.Trim();
        if (string.IsNullOrWhiteSpace(title)) return false;

        var price = row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' discount_block ')]")
            ?? row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' search_price_discount_combined ')]");
        if (price is null || !int.TryParse(price.GetAttributeValue("data-discount", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var discount)
            || discount is < 1 or > 100
            || !long.TryParse(price.GetAttributeValue("data-price-final", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var currentMinor)) return false;

        var originalText = ReadNodeText(price.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' discount_original_price ')]"));
        if (!TryParseLocalizedMoney(originalText, currency, fractionDigits, out var original)
            || !OfferMoney.TryFromMinorUnits(currentMinor, currency, fractionDigits, out var current)
            || original is null || current is null || original.MinorUnits <= current.MinorUnits || original.MinorUnits == 0) return false;

        var imageNode = row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' search_capsule ')]//img");
        var imageValue = imageNode?.GetAttributeValue("src", null) ?? imageNode?.GetAttributeValue("data-src", null);
        var image = Uri.TryCreate(imageValue, UriKind.Absolute, out var candidateImage) && OfferUrlPolicy.IsTrustedOfferImageUrl(candidateImage)
            ? candidateImage.AbsoluteUri
            : null;
        var temporaryAccess = discount == 100 && current.MinorUnits == 0;
        var namespacedId = $"{productType}:{productId}";
        offer = new GameOffer(
            Provider: "SteamStore",
            OfferId: namespacedId,
            Title: title,
            Kind: temporaryAccess ? GameOfferKind.Giveaway : GameOfferKind.Discount,
            ProductKind: productType == "app" ? OfferProductKind.Game : OfferProductKind.Bundle,
            Store: "Steam",
            CountryCode: country,
            CurrentPrice: current,
            OriginalPrice: original,
            DiscountPercent: discount,
            Url: url.AbsoluteUri,
            ImageUrl: image,
            StartsAtUtc: null,
            EndsAtUtc: null,
            Conditions: temporaryAccess ? "Acceso temporal gratuito en Steam. Comprueba las fechas en la tienda." : null,
            CanonicalGameId: null,
            SourceName: "Steam Store",
            SourceUrl: "https://store.steampowered.com/specials/",
            ObservedAtUtc: observedAt,
            AccessType: temporaryAccess ? OfferAccessType.StoreClaim : OfferAccessType.Unknown,
            ActivationPlatform: "Steam",
            StoreProductType: productType,
            StoreProductId: productId,
            PromotionMode: temporaryAccess ? OfferPromotionMode.TemporaryAccess : OfferPromotionMode.Discount,
            HeroImageUrl: productType == "app"
                ? $"https://cdn.akamai.steamstatic.com/steam/apps/{productId}/header.jpg"
                : null);
        return true;
    }

    private static bool TryGetProductIdentity(Uri url, out string productType, out string productId)
    {
        productType = string.Empty;
        productId = string.Empty;
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2) return false;
        productType = segments[0].ToLowerInvariant();
        if (productType is not ("app" or "sub" or "bundle")
            || segments[1].Length == 0 || !segments[1].All(char.IsAsciiDigit)) return false;
        productId = segments[1];
        return true;
    }

    private static string? ReadNodeText(HtmlNode? node) => node is null
        ? null
        : HtmlEntity.DeEntitize(node.InnerText).Replace('\u00a0', ' ').Trim();

    private static string ResolveCurrency(string country, out int fractionDigits)
    {
        if (country.ToUpperInvariant() is "AR" or "TR")
        {
            fractionDigits = 2;
            return "USD";
        }
        try
        {
            var region = new RegionInfo(country);
            var currency = region.ISOCurrencySymbol.ToUpperInvariant();
            fractionDigits = OfferMoney.GetFractionDigitsForCurrency(currency);
            return currency;
        }
        catch (ArgumentException)
        {
            fractionDigits = 2;
            return "USD";
        }
    }

    private static string ResolveLanguage(string country) => country switch
    {
        "ES" => "spanish", "DE" => "german", "FR" => "french", "GB" => "english",
        "PL" => "polish", "JP" => "japanese", "BR" => "brazilian", "RU" => "russian",
        "CN" => "schinese", "TW" => "tchinese", "KR" => "koreana", "IT" => "italian",
        _ => "english"
    };

    private static int ParseCursor(string? cursor) => int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
        && start >= 0 && start <= 2_000_000 ? start : 0;

    private static OfferProviderBatch Complete(IReadOnlyList<GameOffer> offers, string country) =>
        new("SteamStore", offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready, true, offers,
            DateTimeOffset.UtcNow, $"{offers.Count} descuentos de Steam cargados para {country}.");

    private static OfferProviderBatch Partial(IReadOnlyList<GameOffer> offers, int nextStart, string error) =>
        new("SteamStore", OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
            $"Se conservaron {offers.Count} ofertas de Steam; se continuará desde la página pendiente.",
            error, nextStart.ToString(CultureInfo.InvariantCulture));

    private static void Deduplicate(List<GameOffer> offers)
    {
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(offer => offer.ObservedAtUtc).First()).ToArray();
        offers.Clear();
        offers.AddRange(unique);
    }

    public sealed record SteamSearchPage(int RowCount, IReadOnlyList<GameOffer> Offers);
}
