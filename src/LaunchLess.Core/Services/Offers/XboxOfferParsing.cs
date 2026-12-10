using LaunchLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Offers;

/// <summary>What one page of the Xbox store browse answer holds.</summary>
public sealed record XboxBrowsePage(IReadOnlyList<GameOffer> Offers, bool HasMore, string? NextToken);

/// <summary>Reads the answers of the public Xbox and Microsoft Store catalog services into offers for PC games.</summary>
public static class XboxOfferParsing
{
    // Microsoft prices a catalog by market and language: the locale decides both
    private static readonly Dictionary<string, string> Locales = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ES"] = "es-ES", ["US"] = "en-US", ["GB"] = "en-GB", ["MX"] = "es-MX", ["AR"] = "es-AR", ["CL"] = "es-CL", ["CO"] = "es-CO",
        ["BR"] = "pt-BR", ["PT"] = "pt-PT", ["DE"] = "de-DE", ["AT"] = "de-AT", ["FR"] = "fr-FR", ["BE"] = "fr-BE", ["IT"] = "it-IT",
        ["NL"] = "nl-NL", ["PL"] = "pl-PL", ["SE"] = "sv-SE", ["NO"] = "nb-NO", ["DK"] = "da-DK", ["FI"] = "fi-FI", ["IE"] = "en-IE",
        ["CA"] = "en-CA", ["AU"] = "en-AU", ["NZ"] = "en-NZ", ["JP"] = "ja-JP", ["KR"] = "ko-KR", ["TR"] = "tr-TR", ["ZA"] = "en-ZA",
        ["IN"] = "en-IN", ["CH"] = "de-CH", ["CZ"] = "cs-CZ", ["HU"] = "hu-HU", ["GR"] = "el-GR", ["RU"] = "ru-RU", ["TW"] = "zh-TW",
        ["HK"] = "zh-HK", ["SG"] = "en-SG", ["PE"] = "es-PE"
    };

    public static string? ResolveLocale(string country) => Locales.TryGetValue(country, out var locale) ? locale : null;

    public static string WebLink(string locale, string productId) =>
        $"https://www.xbox.com/{locale}/games/store/p/{Uri.EscapeDataString(productId)}";

    /// <summary>The filters of the browse service for PC games on sale, most discounted first (it takes them as base64 JSON).</summary>
    public static string BrowseFilters() => Convert.ToBase64String(Encoding.UTF8.GetBytes(
        "{\"orderby\":{\"id\":\"orderby\",\"choices\":[{\"id\":\"DiscountPercentage desc\"}]},"
        + "\"Price\":{\"id\":\"Price\",\"choices\":[{\"id\":\"OnSale\"}]},\"PlayWith\":{\"id\":\"PlayWith\",\"choices\":[{\"id\":\"PC\"}]}}"));

    public static string BrowseBody(string? continuationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["Filters"] = BrowseFilters(), ["ReturnFilters"] = false, ["ChannelKeyToBeUsedInResponse"] = "BROWSE"
        };
        if (!string.IsNullOrEmpty(continuationToken)) body["EncodedCT"] = continuationToken;
        return JsonSerializer.Serialize(body);
    }

    /// <summary>A "correlation vector" the service asks for: a base of 16 characters and a counter.</summary>
    public static string CorrelationVector() => Convert.ToBase64String(Guid.NewGuid().ToByteArray())[..16] + ".0";

    /// <summary>Only pictures of the Microsoft store image service are used.</summary>
    public static string? SafeImage(string? url, int width)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443
            || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IdnHost.Equals("store-images.s-microsoft.com", StringComparison.OrdinalIgnoreCase)) return null;
        return $"{uri.GetLeftPart(UriPartial.Path)}?w={width.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>The end of a promotion; the service says "never" with a date far in the future.</summary>
    public static DateTimeOffset? ParseEnd(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string[] formats = ["MM/dd/yyyy HH:mm:ss", "M/d/yyyy H:mm:ss", "yyyy-MM-ddTHH:mm:ss.fffffffZ", "yyyy-MM-ddTHH:mm:ssZ"];
        if (!DateTimeOffset.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) return null;
        return parsed.Year > 2100 ? null : parsed;
    }

    private static OfferMoney? Money(double amount, string? currency)
    {
        if (currency is null || amount < 0 || double.IsNaN(amount) || double.IsInfinity(amount)) return null;
        var digits = OfferMoney.GetFractionDigitsForCurrency(currency);
        var minor = Math.Round((decimal)amount * (decimal)Math.Pow(10, digits), MidpointRounding.AwayFromZero);
        return minor > long.MaxValue / 2 ? null : OfferMoney.TryFromMinorUnits((long)minor, currency, digits, out var money) ? money : null;
    }

    /// <summary>Reads an answer of the browse service: the PC games on sale of one page and the token of the next.</summary>
    public static XboxBrowsePage ParseBrowse(ReadOnlySpan<byte> json, string country, string locale, DateTimeOffset observedAt)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("productSummaries", out var products) || products.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("channels", out var channels) || channels.ValueKind != JsonValueKind.Object)
            throw new JsonException("La respuesta de Xbox no tiene la estructura esperada.");
        string? token = null;
        var hasMore = false;
        if (channels.TryGetProperty("BROWSE", out var browse) && browse.ValueKind == JsonValueKind.Object)
        {
            token = ReadString(browse, "encodedCT");
            hasMore = token is not null && DecodeHasMore(token);
        }
        var offers = new List<GameOffer>();
        foreach (var product in products.EnumerateArray())
            if (TryCreateOffer(product, country, locale, observedAt, out var offer)) offers.Add(offer);
        return new XboxBrowsePage(offers, hasMore, hasMore ? token : null);
    }

    // the token is base64 of a small JSON that says whether there is more
    private static bool DecodeHasMore(string token)
    {
        try
        {
            using var inner = JsonDocument.Parse(Convert.FromBase64String(token));
            return inner.RootElement.ValueKind == JsonValueKind.Object && inner.RootElement.TryGetProperty("HasMore", out var more) && more.ValueKind == JsonValueKind.True;
        }
        catch (Exception error) when (error is FormatException or JsonException) { return false; }
    }

    private static bool TryCreateOffer(JsonElement product, string country, string locale, DateTimeOffset observedAt, out GameOffer offer)
    {
        offer = null!;
        var id = ReadString(product, "productId");
        var title = ReadString(product, "title")?.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title) || id.Length > 32 || !id.All(char.IsAsciiLetterOrDigit)) return false;
        if (ReadString(product, "productKind") is { } kind && !kind.Equals("Game", StringComparison.OrdinalIgnoreCase)) return false;
        // the service lists what runs on consoles too: only what can be played on a PC is an offer here
        if (!product.TryGetProperty("availableOn", out var platforms) || platforms.ValueKind != JsonValueKind.Array
            || !platforms.EnumerateArray().Any(platform => platform.ValueKind == JsonValueKind.String && platform.GetString() == "PC")) return false;
        if (!product.TryGetProperty("specificPrices", out var prices) || !prices.TryGetProperty("purchaseable", out var purchaseable)
            || purchaseable.ValueKind != JsonValueKind.Array || purchaseable.GetArrayLength() == 0) return false;
        var price = purchaseable[0];
        if (!TryReadDouble(price, "listPrice", out var list) || !TryReadDouble(price, "msrp", out var msrp) || msrp <= list || list < 0) return false;
        var currency = ReadString(price, "currency");
        var current = Money(list, currency);
        var original = Money(msrp, currency);
        if (current is null || original is null) return false;
        var discount = (int)Math.Round((1 - list / msrp) * 100, MidpointRounding.AwayFromZero);
        if (discount is < 1 or > 100) return false;

        string? hero = null, card = null;
        if (product.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
        {
            var superHero = ReadImage(images, "superHeroArt");
            var box = ReadImage(images, "boxArt");
            hero = SafeImage(superHero, 1920);
            card = SafeImage(superHero ?? box, 960);
        }
        var released = DateTimeOffset.TryParse(ReadString(product, "releaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : (DateTimeOffset?)null;
        var isFree = list == 0;
        offer = new GameOffer(
            "XboxStore", id, title, isFree ? GameOfferKind.Giveaway : GameOfferKind.Discount, OfferProductKind.Game, "Xbox", country,
            current, original, discount, WebLink(locale, id), card,
            StartsAtUtc: null, EndsAtUtc: ParseEnd(ReadString(price, "endDateUtc")), Conditions: null, CanonicalGameId: null,
            SourceName: "Xbox", SourceUrl: $"https://www.xbox.com/{locale}/games/all-games/pc", ObservedAtUtc: observedAt,
            AccessType: OfferAccessType.StoreClaim, ActivationPlatform: "Xbox / Microsoft Store",
            ReleaseDate: released, StoreProductType: "xbox-product", StoreProductId: id,
            PromotionMode: isFree ? OfferPromotionMode.TemporaryGiveaway : OfferPromotionMode.Discount,
            HeroImageUrl: hero, Description: ReadString(product, "shortDescription")?.Trim());
        return true;
    }

    /// <summary>Reads an answer of the Microsoft Store display catalog for the games of PC Game Pass.</summary>
    public static IReadOnlyList<GameOffer> ParsePassCatalog(ReadOnlySpan<byte> json, string country, string locale, DateTimeOffset observedAt)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        if (!document.RootElement.TryGetProperty("Products", out var products) || products.ValueKind != JsonValueKind.Array)
            throw new JsonException("El catálogo de Microsoft no tiene la estructura esperada.");
        var offers = new List<GameOffer>();
        foreach (var product in products.EnumerateArray())
        {
            var id = ReadString(product, "ProductId");
            if (string.IsNullOrWhiteSpace(id) || id.Length > 32 || !id.All(char.IsAsciiLetterOrDigit)) continue;
            if (!product.TryGetProperty("LocalizedProperties", out var localized) || localized.ValueKind != JsonValueKind.Array || localized.GetArrayLength() == 0) continue;
            var properties = localized[0];
            var title = ReadString(properties, "ProductTitle")?.Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;
            string? hero = null, box = null;
            if (properties.TryGetProperty("Images", out var pictures) && pictures.ValueKind == JsonValueKind.Array)
            {
                foreach (var picture in pictures.EnumerateArray())
                {
                    var purpose = ReadString(picture, "ImagePurpose");
                    var uri = ReadString(picture, "Uri");
                    if (uri is not null && uri.StartsWith("//", StringComparison.Ordinal)) uri = "https:" + uri;
                    if (purpose is "TitledHeroArt" or "SuperHeroArt" && hero is null) hero = uri;
                    else if (purpose == "BoxArt" && box is null) box = uri;
                }
            }
            OfferMoney? reference = null;
            if (product.TryGetProperty("DisplaySkuAvailabilities", out var skus) && skus.ValueKind == JsonValueKind.Array)
            {
                foreach (var sku in skus.EnumerateArray())
                {
                    if (!sku.TryGetProperty("Availabilities", out var availabilities) || availabilities.ValueKind != JsonValueKind.Array) continue;
                    foreach (var availability in availabilities.EnumerateArray())
                    {
                        if (!availability.TryGetProperty("OrderManagementData", out var management) || !management.TryGetProperty("Price", out var price)) continue;
                        if (TryReadDouble(price, "MSRP", out var msrp) && msrp > 0) { reference = Money(msrp, ReadString(price, "CurrencyCode")); break; }
                    }
                    if (reference is not null) break;
                }
            }
            offers.Add(new GameOffer(
                "XboxGamePass", id, title, GameOfferKind.Giveaway, OfferProductKind.Game, "Xbox", country,
                null, reference, null, WebLink(locale, id), SafeImage(hero ?? box, 960),
                StartsAtUtc: null, EndsAtUtc: null, Conditions: "PC Game Pass", CanonicalGameId: null,
                SourceName: "Xbox", SourceUrl: "https://www.xbox.com/xbox-game-pass/pc-game-pass", ObservedAtUtc: observedAt,
                AccessType: OfferAccessType.StoreClaim, ActivationPlatform: "PC Game Pass",
                StoreProductType: "xbox-product", StoreProductId: id, PromotionMode: OfferPromotionMode.TemporaryAccess,
                HeroImageUrl: SafeImage(hero, 1920), Description: ReadString(properties, "ShortDescription")?.Trim()));
        }
        return offers;
    }

    /// <summary>The product ids of a Game Pass list (its first element describes the list and has no id).</summary>
    public static IReadOnlyList<string> ParsePassIds(ReadOnlySpan<byte> json)
    {
        using var document = JsonDocument.Parse(json.ToArray());
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("La lista de PC Game Pass no tiene la estructura esperada.");
        return document.RootElement.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.Object ? ReadString(item, "id") : null)
            .Where(id => id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiLetterOrDigit))
            .Select(id => id!).Distinct(StringComparer.Ordinal).ToList();
    }

    private static string? ReadImage(JsonElement images, string name) =>
        images.TryGetProperty(name, out var image) && image.ValueKind == JsonValueKind.Object ? ReadString(image, "url") : null;

    private static string? ReadString(JsonElement parent, string property) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryReadDouble(JsonElement parent, string property, out double value)
    {
        value = 0;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out value);
    }
}
