using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>Reads currently discounted products exposed by Epic's public promotions feed.</summary>
public sealed class EpicStoreOffersProvider : IGameOffersProvider, IDisposable
{
    private const string Endpoint = "https://store-site-backend-static.ak.epicgames.com/freeGamesPromotions";
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public EpicStoreOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "EpicStore";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("epic"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Epic Games Store está desactivada.");

        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        var locale = EpicOfferParsing.ResolveLocale(country);
        var uri = OfferHttp.WithQuery(Endpoint,
        [
            new("locale", locale), new("country", country), new("allowCountries", country)
        ]);
        var (status, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false);
        if (status != System.Net.HttpStatusCode.OK)
            throw new OfferApiException(OfferApiFailure.Protocol, "Epic no devolvió su feed público de promociones.");
        return EpicOfferParsing.ParseStorePromotions(body, country, locale);
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}

public sealed class EpicPromotionsOffersProvider : IGameOffersProvider, IDisposable
{
    private const string PromotionsUrl = "https://store-site-backend-static.ak.epicgames.com/freeGamesPromotions";
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public EpicPromotionsOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "EpicPromotions";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("epic"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Epic Games Store está desactivada.");
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        var locale = EpicOfferParsing.ResolveLocale(country);
        var uri = OfferHttp.WithQuery(PromotionsUrl,
        [
            new("locale", locale), new("country", country), new("allowCountries", country)
        ]);
        var (status, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false);
        if (status != System.Net.HttpStatusCode.OK)
            throw new OfferApiException(OfferApiFailure.Protocol, "Epic no devolvió el catálogo de promociones gratuitas esperado.");
        return EpicOfferParsing.ParsePromotions(body, country, locale);
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}

public static class EpicOfferParsing
{
    public static OfferProviderBatch ParseStorePromotions(byte[] body, string country, string locale)
    {
        using var document = ParseDocument(body, "Epic devolvió una respuesta que no es JSON.");
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("Catalog", out var catalog) || catalog.ValueKind != JsonValueKind.Object
            || !catalog.TryGetProperty("searchStore", out var search) || search.ValueKind != JsonValueKind.Object
            || !search.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            throw new OfferApiException(OfferApiFailure.Protocol, "Epic devolvió un catálogo promocional con un formato inesperado.");

        var now = DateTimeOffset.UtcNow;
        var offers = new List<GameOffer>();
        foreach (var element in elements.EnumerateArray())
        {
            var promotion = FindActivePromotion(element, now);
            if (promotion is { } active && TryCreateDiscount(element, country, locale, now, active, out var offer))
                offers.Add(offer);
        }
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(groupOffer => groupOffer.EndsAtUtc ?? DateTimeOffset.MaxValue).First()).ToArray();
        return new OfferProviderBatch("EpicStore", unique.Length == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            true, unique, now, unique.Length == 0
                ? "Epic no publica descuentos de pago en su feed promocional para esta región."
                : $"{unique.Length} descuentos de Epic cargados desde su feed promocional para {country}.");
    }

    public static OfferProviderBatch ParsePromotions(byte[] body, string country, string locale)
    {
        using var document = ParseDocument(body, "Epic no devolvió una lista de promociones que se pueda leer.");
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("Catalog", out var catalog) || catalog.ValueKind != JsonValueKind.Object
            || !catalog.TryGetProperty("searchStore", out var search) || search.ValueKind != JsonValueKind.Object
            || !search.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array)
            throw new OfferApiException(OfferApiFailure.Protocol, "Epic devolvió promociones con un formato inesperado.");

        var now = DateTimeOffset.UtcNow;
        var offers = new List<GameOffer>();
        foreach (var element in elements.EnumerateArray())
        {
            var current = FindFreePromotion(element, "promotionalOffers", now);
            var isUpcoming = false;
            if (current is null)
            {
                current = FindFreePromotion(element, "upcomingPromotionalOffers", now);
                isUpcoming = current is not null;
            }
            if (current is not { } promotion || !TryCreateMoney(element, "price", "originalPrice", out var original)
                || original is null || original.MinorUnits <= 0
                || !TryCreateMoney(element, "price", "discountPrice", out var currentPrice) || currentPrice is null
                || !TryCreateProductIdentity(element, out var id, out var namespaceId, out var title)) continue;
            if (currentPrice.MinorUnits != 0)
            {
                if (!isUpcoming || !OfferMoney.TryFromMinorUnits(0, currentPrice.Currency, currentPrice.FractionDigits, out currentPrice)) continue;
            }

            var url = ReadProductUrl(element, locale);
            if (url is null) continue;
            var image = ReadImageUrl(element);
            var offerId = $"{namespaceId}:{id}";
            offers.Add(new GameOffer(
                Provider: "EpicPromotions",
                OfferId: offerId,
                Title: title,
                Kind: GameOfferKind.Giveaway,
                ProductKind: OfferProductKind.Game,
                Store: "Epic Games Store",
                CountryCode: country,
                CurrentPrice: currentPrice,
                OriginalPrice: original,
                DiscountPercent: 100,
                Url: url.AbsoluteUri,
                ImageUrl: image?.AbsoluteUri,
                StartsAtUtc: promotion.Start,
                EndsAtUtc: promotion.End,
                Conditions: isUpcoming && promotion.Start is { } starts ? $"La promoción empieza el {starts.ToLocalTime():g}." : null,
                CanonicalGameId: null,
                SourceName: "Epic Games Store",
                SourceUrl: "https://store.epicgames.com/free-games",
                ObservedAtUtc: now,
                AccessType: OfferAccessType.StoreClaim,
                ActivationPlatform: "Epic Games Store",
                StoreProductType: "catalogItem",
                StoreProductId: id,
                PromotionMode: OfferPromotionMode.TemporaryGiveaway,
                // the wide art fills the card's picture; without it only the small portrait cover is left to show
                HeroImageUrl: ReadWideImageUrl(element)?.AbsoluteUri));
        }

        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(offer => offer.StartsAtUtc ?? DateTimeOffset.MinValue).First()).ToArray();
        return new OfferProviderBatch("EpicPromotions", unique.Length == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            true, unique, now, unique.Length == 0 ? "Epic no publica juegos gratuitos en este momento." : $"{unique.Length} promociones gratuitas de Epic cargadas.");
    }

    internal static string ResolveLocale(string country) => country.ToUpperInvariant() switch
    {
        "ES" => "es-ES", "GB" => "en-GB", "US" or "CA" or "AU" => "en-US", "DE" => "de-DE",
        "FR" => "fr-FR", "IT" => "it-IT", "JP" => "ja-JP", "PL" => "pl-PL", "BR" => "pt-BR",
        "KR" => "ko-KR", "CN" => "zh-CN", "TW" => "zh-TW", "RU" => "ru-RU", _ => "en-US"
    };

    private static bool TryCreateDiscount(JsonElement element, string country, string locale, DateTimeOffset observedAt,
        EpicPromotion promotion, out GameOffer offer)
    {
        offer = null!;
        if (!TryCreateProductIdentity(element, out var id, out var namespaceId, out var title)
            || !TryCreateMoney(element, "price", "originalPrice", out var original)
            || !TryCreateMoney(element, "price", "discountPrice", out var current)
            || original is null || current is null || original.MinorUnits <= current.MinorUnits || current.MinorUnits <= 0) return false;

        var discount = (int)Math.Round((original.MinorUnits - current.MinorUnits) * 100m / original.MinorUnits, MidpointRounding.AwayFromZero);
        if (discount is < 1 or > 99) return false;
        var url = ReadProductUrl(element, locale);
        if (url is null) return false;
        var image = ReadImageUrl(element);
        var offerId = $"{namespaceId}:{id}";
        offer = new GameOffer(
            Provider: "EpicStore",
            OfferId: offerId,
            Title: title,
            Kind: GameOfferKind.Discount,
            ProductKind: OfferProductKind.Game,
            Store: "Epic Games Store",
            CountryCode: country,
            CurrentPrice: current,
            OriginalPrice: original,
            DiscountPercent: discount,
            Url: url.AbsoluteUri,
            ImageUrl: image?.AbsoluteUri,
            StartsAtUtc: promotion.Start,
            EndsAtUtc: promotion.End,
            Conditions: null,
            CanonicalGameId: null,
            SourceName: "Epic Games Store",
            SourceUrl: $"https://store.epicgames.com/{locale}/browse",
            ObservedAtUtc: observedAt,
            AccessType: OfferAccessType.Unknown,
            ActivationPlatform: "Epic Games Store",
            StoreProductType: "catalogItem",
            StoreProductId: id,
            PromotionMode: OfferPromotionMode.Discount,
            HeroImageUrl: ReadWideImageUrl(element)?.AbsoluteUri,
            Description: OfferMoney.ReadString(element, "description"));
        return true;
    }

    private static EpicPromotion? FindFreePromotion(JsonElement element, string property, DateTimeOffset now)
    {
        if (!element.TryGetProperty("promotions", out var promotions) || promotions.ValueKind != JsonValueKind.Object
            || !promotions.TryGetProperty(property, out var groups) || groups.ValueKind != JsonValueKind.Array) return null;
        var found = new List<EpicPromotion>();
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("promotionalOffers", out var nested) || nested.ValueKind != JsonValueKind.Array) continue;
            foreach (var promotion in nested.EnumerateArray())
            {
                if (!promotion.TryGetProperty("discountSetting", out var setting) || setting.ValueKind != JsonValueKind.Object
                    || !OfferMoney.TryReadInt64(setting, "discountPercentage", out var percent) || percent != 0) continue;
                var start = ReadDate(OfferMoney.ReadString(promotion, "startDate"));
                var end = ReadDate(OfferMoney.ReadString(promotion, "endDate"));
                if (start is null || end is null || end <= now || (property == "promotionalOffers" && start > now)
                    || (property == "upcomingPromotionalOffers" && start <= now)) continue;
                found.Add(new EpicPromotion(start, end));
            }
        }
        return property == "promotionalOffers"
            ? found.OrderBy(promotion => promotion.End).FirstOrDefault()
            : found.OrderBy(promotion => promotion.Start).FirstOrDefault();
    }

    private static EpicPromotion? FindActivePromotion(JsonElement element, DateTimeOffset now)
    {
        if (!element.TryGetProperty("promotions", out var promotions) || promotions.ValueKind != JsonValueKind.Object
            || !promotions.TryGetProperty("promotionalOffers", out var groups) || groups.ValueKind != JsonValueKind.Array) return null;
        return groups.EnumerateArray()
            .Where(group => group.TryGetProperty("promotionalOffers", out var nested) && nested.ValueKind == JsonValueKind.Array)
            .SelectMany(group => group.GetProperty("promotionalOffers").EnumerateArray())
            .Select(promotion => new EpicPromotion(
                ReadDate(OfferMoney.ReadString(promotion, "startDate")),
                ReadDate(OfferMoney.ReadString(promotion, "endDate"))))
            .Where(promotion => promotion.Start is { } start && promotion.End is { } end && start <= now && end > now)
            .OrderBy(promotion => promotion.End)
            .FirstOrDefault();
    }

    private static bool TryCreateMoney(JsonElement element, string priceProperty, string amountProperty, out OfferMoney? money)
    {
        money = null;
        if (!element.TryGetProperty(priceProperty, out var price) || price.ValueKind != JsonValueKind.Object
            || !price.TryGetProperty("totalPrice", out var totalPrice) || totalPrice.ValueKind != JsonValueKind.Object
            || !OfferMoney.TryReadInt64(totalPrice, amountProperty, out var amount) || amount < 0) return false;
        var currency = OfferMoney.ReadString(totalPrice, "currencyCode");
        var digits = totalPrice.TryGetProperty("currencyInfo", out var info) && info.ValueKind == JsonValueKind.Object
            && OfferMoney.TryReadInt64(info, "decimals", out var decimalCount) ? (int)decimalCount : -1;
        return OfferMoney.TryFromMinorUnits(amount, currency, digits, out money);
    }

    private static bool TryCreateProductIdentity(JsonElement element, out string id, out string namespaceId, out string title)
    {
        id = OfferMoney.ReadString(element, "id")?.Trim() ?? string.Empty;
        namespaceId = OfferMoney.ReadString(element, "namespace")?.Trim() ?? string.Empty;
        title = OfferMoney.ReadString(element, "title")?.Trim() ?? string.Empty;
        return id.Length > 0 && namespaceId.Length > 0 && title.Length > 0;
    }

    private static Uri? ReadProductUrl(JsonElement element, string locale)
    {
        var raw = OfferMoney.ReadString(element, "url");
        if (Uri.TryCreate(new Uri("https://store.epicgames.com/"), raw, out var direct)
            && OfferUrlPolicy.IsTrustedOfferUrl(direct)) return direct;
        var slug = ReadProductHomeSlug(element)
            ?? OfferMoney.ReadString(element, "productSlug")
            ?? OfferMoney.ReadString(element, "urlSlug");
        if (string.IsNullOrWhiteSpace(slug)) return null;
        slug = slug.Trim().Trim('/');
        var candidate = new Uri($"https://store.epicgames.com/{locale}/p/{slug}", UriKind.Absolute);
        return OfferUrlPolicy.IsTrustedOfferUrl(candidate) ? candidate : null;
    }

    private static string? ReadProductHomeSlug(JsonElement element)
    {
        if (!element.TryGetProperty("catalogNs", out var catalogNs) || catalogNs.ValueKind != JsonValueKind.Object
            || !catalogNs.TryGetProperty("mappings", out var mappings) || mappings.ValueKind != JsonValueKind.Array) return null;
        foreach (var mapping in mappings.EnumerateArray())
        {
            if (OfferMoney.ReadString(mapping, "pageType")?.Equals("productHome", StringComparison.OrdinalIgnoreCase) == true
                && OfferMoney.ReadString(mapping, "pageSlug") is { Length: > 0 } slug) return slug;
        }
        return null;
    }

    private static Uri? ReadImageUrl(JsonElement element)
    {
        if (!element.TryGetProperty("keyImages", out var images) || images.ValueKind != JsonValueKind.Array) return null;
        var choices = images.EnumerateArray().Select(image => new
            {
                Type = OfferMoney.ReadString(image, "type"),
                Url = OfferMoney.ReadString(image, "url")
            })
            .OrderBy(image => image.Type switch
            {
                "OfferImageTall" or "DieselGameBoxTall" => 0,
                "OfferImageWide" or "DieselGameBoxWide" => 1,
                "Thumbnail" => 2,
                _ => 3
            });
        foreach (var choice in choices)
            if (Uri.TryCreate(choice.Url, UriKind.Absolute, out var uri) && OfferUrlPolicy.IsTrustedOfferImageUrl(uri)) return uri;
        return null;
    }

    private static Uri? ReadWideImageUrl(JsonElement element)
    {
        if (!element.TryGetProperty("keyImages", out var images) || images.ValueKind != JsonValueKind.Array) return null;
        var choices = images.EnumerateArray().Select(image => new
        {
            Type = OfferMoney.ReadString(image, "type"),
            Url = OfferMoney.ReadString(image, "url")
        }).Where(image => image.Type is "OfferImageWide" or "DieselGameBoxWide" or "Thumbnail");
        foreach (var choice in choices)
            if (Uri.TryCreate(choice.Url, UriKind.Absolute, out var uri) && OfferUrlPolicy.IsTrustedOfferImageUrl(uri)) return uri;
        return null;
    }

    private static DateTimeOffset? ReadDate(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

    private static JsonDocument ParseDocument(byte[] body, string message)
    {
        try { return JsonDocument.Parse(body); }
        catch (JsonException error) { throw new OfferApiException(OfferApiFailure.Protocol, message, error); }
    }

    private sealed record EpicPromotion(DateTimeOffset? Start, DateTimeOffset? End);
}
