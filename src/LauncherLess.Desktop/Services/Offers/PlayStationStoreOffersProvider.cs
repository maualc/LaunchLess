using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>Reads the localized price texts of the PlayStation Store ("39,99 €", "$34.99", "¥7,980") into a price of a currency.</summary>
public static partial class PlayStationPriceParser
{
    [GeneratedRegex("\\d+")]
    private static partial Regex Digits();

    /// <summary>The amount in the minor units of <paramref name="currency"/>; false when the text cannot be read without guessing.</summary>
    public static bool TryParse(string? text, string currency, out OfferMoney? money)
    {
        money = null;
        if (string.IsNullOrWhiteSpace(text) || currency.Length != 3) return false;
        var cleaned = new string(text.Where(character => char.IsAsciiDigit(character) || character is '.' or ',').ToArray()).Trim('.', ',');
        if (cleaned.Length == 0 || !cleaned.Any(char.IsAsciiDigit)) return false;
        var fractionDigits = OfferMoney.GetFractionDigitsForCurrency(currency);
        int lastDot = cleaned.LastIndexOf('.'), lastComma = cleaned.LastIndexOf(',');
        char? decimalSeparator = null;
        if (lastDot >= 0 && lastComma >= 0) decimalSeparator = lastDot > lastComma ? '.' : ',';
        else if (lastDot >= 0 || lastComma >= 0)
        {
            var separator = lastDot >= 0 ? '.' : ',';
            var after = cleaned.Length - Math.Max(lastDot, lastComma) - 1;
            // one separator followed by three digits is a thousands separator, unless the currency has three decimals
            if (cleaned.Count(character => character == separator) == 1 && (after != 3 || fractionDigits == 3)) decimalSeparator = separator;
        }
        string whole = cleaned, fraction = "";
        if (decimalSeparator is { } decimalMark)
        {
            // a decimal mark appears once; "9,999.999.9" would have to be guessed
            if (cleaned.Count(character => character == decimalMark) > 1) return false;
            var index = cleaned.LastIndexOf(decimalMark);
            whole = cleaned[..index];
            fraction = cleaned[(index + 1)..];
        }
        // what is left of the decimal mark is digits in groups of three ("1.299", "7,980")
        var groups = whole.Split(['.', ','], StringSplitOptions.None);
        if (groups.Length > 1 && (groups[0].Length is < 1 or > 3 || groups.Skip(1).Any(group => group.Length != 3))) return false;
        whole = new string(whole.Where(char.IsAsciiDigit).ToArray());
        if (whole.Length == 0) whole = "0";
        if (whole.Length > 12 || fraction.Length > fractionDigits || !fraction.All(char.IsAsciiDigit)) return false;
        fraction = fraction.PadRight(fractionDigits, '0');
        if (!long.TryParse(whole + fraction, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)) return false;
        return OfferMoney.TryFromMinorUnits(minor, currency, fractionDigits, out money);
    }

    /// <summary>The percentage in a discount text such as "-50 %".</summary>
    public static int? ParsePercent(string? text) =>
        text is not null && Digits().Match(text) is { Success: true } match && int.TryParse(match.Value, out var value) && value is > 0 and <= 100 ? value : null;
}

/// <summary>Reads the answers of the PlayStation Store category service into offers (games for PlayStation consoles, not for this PC).</summary>
public static class PlayStationOfferParsing
{
    public const string DealsCategory = "3f772501-f6f8-49b7-abac-874a88ca4897";
    // the service only runs queries it knows by hash: the ones the store's own pages used, newest first
    public static readonly string[] QueryHashes =
    [
        "257713466fc3264850aa473409a29088e3a4115e6e69e9fb3e061c8dd5b9f5c6",
        "4ce7d410a4db2c8b635a48c1dcec375906ff63b19dadd87e073f8fd0c0481d35"
    ];

    private static readonly Dictionary<string, string> Locales = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ES"] = "es-ES", ["US"] = "en-US", ["GB"] = "en-GB", ["MX"] = "es-MX", ["AR"] = "es-AR", ["CL"] = "es-CL", ["CO"] = "es-CO",
        ["BR"] = "pt-BR", ["PT"] = "pt-PT", ["DE"] = "de-DE", ["AT"] = "de-AT", ["FR"] = "fr-FR", ["IT"] = "it-IT", ["NL"] = "nl-NL",
        ["PL"] = "pl-PL", ["SE"] = "sv-SE", ["NO"] = "no-NO", ["DK"] = "da-DK", ["FI"] = "fi-FI", ["IE"] = "en-IE", ["CA"] = "en-CA",
        ["AU"] = "en-AU", ["NZ"] = "en-NZ", ["JP"] = "ja-JP", ["KR"] = "ko-KR", ["TR"] = "tr-TR", ["ZA"] = "en-ZA", ["IN"] = "en-IN"
    };

    public static string? ResolveLocale(string country) => Locales.TryGetValue(country, out var locale) ? locale : null;

    // what is a game or an edition of one; add-ons, currency and the like are not offers here
    private static readonly HashSet<string> GameKinds = new(StringComparer.OrdinalIgnoreCase) { "FULL_GAME", "PREMIUM_EDITION", "GAME_BUNDLE" };

    public static Uri RequestUri(string endpoint, string locale, int offset, int size, string hash)
    {
        var variables = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = DealsCategory, ["pageArgs"] = new Dictionary<string, int> { ["size"] = size, ["offset"] = offset },
            ["sortBy"] = null, ["filterBy"] = Array.Empty<string>(), ["facetOptions"] = Array.Empty<string>()
        });
        var extensions = JsonSerializer.Serialize(new { persistedQuery = new { version = 1, sha256Hash = hash } });
        return OfferHttp.WithQuery(endpoint, [new("operationName", "categoryGridRetrieve"), new("variables", variables), new("extensions", extensions)]);
    }

    /// <summary>Only pictures of the PlayStation image service are used, at the width asked for.</summary>
    public static string? SafeImage(string? url, int width)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443
            || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IdnHost.Equals("image.api.playstation.com", StringComparison.OrdinalIgnoreCase)) return null;
        return $"{uri.GetLeftPart(UriPartial.Path)}?w={width.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The offers of one page and the total of the category; null when the answer is not a category grid (an unknown query, for example).</summary>
    public static (IReadOnlyList<GameOffer> Offers, int Total, int Returned)? ParsePage(ReadOnlySpan<byte> json, string country, string locale, DateTimeOffset observedAt)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("categoryGridRetrieve", out var grid) || grid.ValueKind != JsonValueKind.Object) return null;
        var total = grid.TryGetProperty("pageInfo", out var info) && info.TryGetProperty("totalCount", out var count) && count.TryGetInt32(out var value) ? value : 0;
        var currency = CurrencyOf(country);
        var offers = new List<GameOffer>();
        var returned = 0;
        if (grid.TryGetProperty("products", out var products) && products.ValueKind == JsonValueKind.Array)
        {
            foreach (var product in products.EnumerateArray())
            {
                returned++;
                if (TryCreateOffer(product, country, locale, currency, observedAt, out var offer)) offers.Add(offer);
            }
        }
        return (offers, total, returned);
    }

    private static string CurrencyOf(string country)
    {
        switch (country.ToUpperInvariant())
        {
            case "AR" or "BO" or "CL" or "CO" or "CR" or "DO" or "EC" or "GT" or "HN" or "MX" or "NI" or "PA" or "PE" or "PY" or "SV" or "UY":
                return "USD";
        }
        try { return new System.Globalization.RegionInfo(country).ISOCurrencySymbol; }
        catch (ArgumentException) { return "USD"; }
    }

    private static bool TryCreateOffer(JsonElement product, string country, string locale, string currency, DateTimeOffset observedAt, out GameOffer offer)
    {
        offer = null!;
        var id = ReadString(product, "id");
        var title = ReadString(product, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title) || id.Length > 80 || !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')) return false;
        if (ReadString(product, "storeDisplayClassification") is not { } kind || !GameKinds.Contains(kind)) return false;
        if (!product.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object) return false;
        if (price.TryGetProperty("isFree", out var free) && free.ValueKind == JsonValueKind.True) return false;
        if (!PlayStationPriceParser.TryParse(ReadString(price, "discountedPrice"), currency, out var current) || current is null
            || !PlayStationPriceParser.TryParse(ReadString(price, "basePrice"), currency, out var original) || original is null
            || original.MinorUnits <= current.MinorUnits) return false;
        // the text says the percentage; a text that disagrees with the prices is not trusted
        var computed = (int)Math.Round((1 - (double)current.MinorUnits / original.MinorUnits) * 100, MidpointRounding.AwayFromZero);
        var discount = PlayStationPriceParser.ParsePercent(ReadString(price, "discountText")) is { } stated && Math.Abs(stated - computed) <= 1 ? stated : computed;
        if (discount is < 1 or > 99) return false;

        string? cover = null, hero = null;
        if (product.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Array)
        {
            string? Pick(params string[] roles) => roles.Select(role => media.EnumerateArray()
                .Where(item => ReadString(item, "type") == "IMAGE" && ReadString(item, "role") == role).Select(item => ReadString(item, "url")).FirstOrDefault(url => url is not null))
                .FirstOrDefault(url => url is not null);
            cover = SafeImage(Pick("EDITION_KEY_ART", "GAMEHUB_COVER_ART", "FOUR_BY_THREE_BANNER", "MASTER"), 640);
            hero = SafeImage(Pick("SIXTEEN_BY_NINE_BANNER", "BACKGROUND", "MASTER"), 1920);
        }
        var platforms = product.TryGetProperty("platforms", out var list) && list.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()))
            : "";
        offer = new GameOffer(
            "PlayStationStore", id, title, GameOfferKind.Discount, OfferProductKind.Game, "PlayStation", country,
            current, original, discount, $"https://store.playstation.com/{locale.ToLowerInvariant()}/product/{Uri.EscapeDataString(id)}", cover ?? hero,
            StartsAtUtc: null, EndsAtUtc: null, Conditions: "Juego de consola · no se puede jugar en este PC", CanonicalGameId: null,
            SourceName: "PlayStation Store", SourceUrl: $"https://store.playstation.com/{locale.ToLowerInvariant()}/pages/deals", ObservedAtUtc: observedAt,
            AccessType: OfferAccessType.StoreClaim, ActivationPlatform: platforms.Length > 0 ? platforms : "PlayStation",
            StoreProductType: "playstation-product", StoreProductId: id, PromotionMode: OfferPromotionMode.Discount, HeroImageUrl: hero);
        return true;
    }

    private static string? ReadString(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// The games on sale in the PlayStation Store, read from the category service its own web store uses. They are console games: the
/// store is off until it is chosen and its offers say they cannot be played on this PC. The service runs only queries it knows by
/// hash, so when the first one stops working the next is tried, and when none does the last good copy stays.
/// </summary>
public sealed class PlayStationStoreOffersProvider : IGameOffersProvider, IDisposable
{
    private const string Endpoint = "https://web.np.playstation.com/api/graphql/v1/op";
    private const int PageSize = 100, MaximumOffers = 300;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public PlayStationStoreOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "PlayStationStore";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("playstation"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "PlayStation Store está desactivada.");
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        if (PlayStationOfferParsing.ResolveLocale(country) is not { } locale)
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "PlayStation Store no ofrece su catálogo de ofertas en este país.");

        var offers = new List<GameOffer>();
        var offset = 0;
        var pages = Math.Clamp(request.PageLimit, 1, MaximumOffers / PageSize);
        for (var fetched = 0; fetched < pages; fetched++, offset += PageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parsed = await FetchPageAsync(locale, country, offset, cancellationToken).ConfigureAwait(false);
            if (parsed is null)
            {
                if (offers.Count > 0) break;
                throw new OfferApiException(OfferApiFailure.Protocol, "La PlayStation Store ha cambiado y ya no se puede leer; se muestra la última copia.");
            }
            offers.AddRange(parsed.Value.Offers);
            if (parsed.Value.Returned < PageSize || offset + PageSize >= parsed.Value.Total) break;
        }
        // the category lists thousands of items (add-ons, currency...): the first pages hold the best sales and that is all that is read
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.Ordinal).Select(group => group.First()).Take(MaximumOffers).ToList();
        return new OfferProviderBatch(Provider, unique.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready, true, unique, DateTimeOffset.UtcNow,
            $"{unique.Count} ofertas de PlayStation Store cargadas.");
    }

    private async Task<(IReadOnlyList<GameOffer> Offers, int Total, int Returned)?> FetchPageAsync(string locale, string country, int offset, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { ["x-apollo-operation-name"] = "categoryGridRetrieve", ["x-psn-store-locale-override"] = locale };
        foreach (var hash in PlayStationOfferParsing.QueryHashes)
        {
            try
            {
                var (_, body) = await OfferHttp.GetBytesAsync(_http, PlayStationOfferParsing.RequestUri(Endpoint, locale, offset, PageSize, hash), null, cancellationToken, extraHeaders: headers).ConfigureAwait(false);
                if (PlayStationOfferParsing.ParsePage(body, country, locale, DateTimeOffset.UtcNow) is { } page) return page;
            }
            catch (JsonException) { }
            catch (OfferApiException) when (!cancellationToken.IsCancellationRequested) { }   // an unknown query is refused: try the next one
        }
        return null;
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
