using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class GogOffersProvider : IGameOffersProvider, IDisposable
{
    private const string CatalogUrl = "https://catalog.gog.com/v1/catalog";
    private const int PageSize = 48;
    private const int MaximumPages = 30;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public GogOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient("LauncherLess/0.10.0 (+https://github.com/LauncherLess/LauncherLess)");
    }

    public string Provider => "GogCatalog";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("gog"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "GOG está desactivado.");

        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        var currency = ResolveCurrency(country);
        var offers = request.PreviousOffers?.ToList() ?? [];
        var page = int.TryParse(request.ResumeCursor, NumberStyles.None, CultureInfo.InvariantCulture, out var resumePage) && resumePage > 0
            ? resumePage
            : 1;
        var pages = Math.Clamp(request.PageLimit, 1, MaximumPages);
        int? totalPages = null;
        string? nextCursor = null;

        for (var fetched = 0; fetched < pages; fetched++, page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = OfferHttp.WithQuery(CatalogUrl, [
                new("limit", PageSize.ToString(CultureInfo.InvariantCulture)),
                new("order", "desc:trending"),
                new("discounted", "eq:true"),
                new("productType", "in:game,pack,dlc"),
                new("page", page.ToString(CultureInfo.InvariantCulture)),
                new("countryCode", country),
                new("locale", "en-US"),
                new("currencyCode", currency)
            ]);

            byte[] body;
            try { (_, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OfferApiException error) when (offers.Count > 0)
            {
                return Partial(offers, country, page, error.Failure.ToString());
            }

            GogPage result;
            try { result = ParsePage(body, country); }
            catch (JsonException) when (offers.Count > 0)
            {
                return Partial(offers, page, "Protocol");
            }
            catch (JsonException error)
            {
                throw new OfferApiException(OfferApiFailure.Protocol, "GOG devolvió un catálogo de ofertas que no se pudo leer.", error);
            }
            totalPages = result.Pages;
            offers.AddRange(result.Offers);
            Deduplicate(offers);

            if (page >= result.Pages)
            {
                return new OfferProviderBatch(Provider, offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
                    true, offers, DateTimeOffset.UtcNow, $"{offers.Count} ofertas de GOG cargadas.");
            }
            if (fetched == pages - 1) nextCursor = (page + 1).ToString(CultureInfo.InvariantCulture);
        }

        var isComplete = totalPages is { } lastPage && page > lastPage;
        return new OfferProviderBatch(Provider, offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            isComplete, offers, DateTimeOffset.UtcNow,
            isComplete ? $"{offers.Count} ofertas de GOG cargadas." : $"{offers.Count} ofertas de GOG cargadas; el catálogo continúa en la página siguiente.",
            isComplete ? null : "PageLimit", isComplete ? null : nextCursor);
    }

    public static GogPage ParsePage(byte[] body, string countryCode)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("products", out var products)
            || products.ValueKind != JsonValueKind.Array || !OfferMoney.TryReadInt64(root, "pages", out var pages)
            || pages < 0 || pages > int.MaxValue)
            throw new JsonException("La respuesta de catálogo de GOG no tiene la paginación esperada.");

        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var observedAt = DateTimeOffset.UtcNow;
        var offers = new List<GameOffer>();
        foreach (var product in products.EnumerateArray())
        {
            if (!TryCreateOffer(product, country, observedAt, out var offer)) continue;
            offers.Add(offer);
        }
        return new GogPage((int)pages, offers);
    }

    private static bool TryCreateOffer(JsonElement product, string country, DateTimeOffset observedAt, out GameOffer offer)
    {
        offer = null!;
        var id = OfferMoney.ReadString(product, "id")?.Trim();
        var title = OfferMoney.ReadString(product, "title")?.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return false;
        var productType = ParseProductKind(OfferMoney.ReadString(product, "productType"));
        if (productType == OfferProductKind.Unknown) return false;
        if (!product.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Object) return false;

        var current = ReadMoney(price, "finalMoney") ?? ReadMoney(price, "final");
        var original = ReadMoney(price, "baseMoney") ?? ReadMoney(price, "base");
        if (current is null || original is null || original.Amount <= current.Amount) return false;
        var discount = ReadDiscount(price, original, current);
        if (discount is not > 0) return false;

        var storeLink = SafeGogUrl(OfferMoney.ReadString(product, "storeLink"))
            ?? SafeGogUrl($"https://www.gog.com/en/game/{Uri.EscapeDataString(id)}");
        if (storeLink is null) return false;
        var image = SafeImageUrl(OfferMoney.ReadString(product, "coverVertical"))
            ?? SafeImageUrl(OfferMoney.ReadString(product, "coverHorizontal"));
        var operatingSystem = ReadFirstString(product, "operatingSystems");
        DateTimeOffset? releaseDate = DateTimeOffset.TryParse(OfferMoney.ReadString(product, "releaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedReleaseDate)
            ? parsedReleaseDate
            : null;
        offer = new GameOffer(
            "GogCatalog", id, title, GameOfferKind.Discount, productType, "GOG.com", country,
            current, original, discount, storeLink.AbsoluteUri, image?.AbsoluteUri,
            StartsAtUtc: null, EndsAtUtc: null, Conditions: null, CanonicalGameId: null,
            SourceName: "GOG.com", SourceUrl: "https://www.gog.com/", ObservedAtUtc: observedAt,
            AccessType: OfferAccessType.Unknown, ActivationPlatform: string.IsNullOrWhiteSpace(operatingSystem) ? null : operatingSystem,
            ReleaseDate: releaseDate);
        return true;
    }

    private static OfferMoney? ReadMoney(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        return OfferMoney.FromApi(value);
    }

    private static int? ReadDiscount(JsonElement price, OfferMoney original, OfferMoney current)
    {
        if (original.Currency != current.Currency || original.Amount <= 0) return null;
        var percent = (int)Math.Round((1m - current.Amount / original.Amount) * 100m, MidpointRounding.AwayFromZero);
        return percent is > 0 and <= 100 ? percent : null;
    }

    private static void Deduplicate(List<GameOffer> offers)
    {
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(offer => offer.ObservedAtUtc).First())
            .ToArray();
        offers.Clear();
        offers.AddRange(unique);
    }

    private static OfferProductKind ParseProductKind(string? type) => type?.Trim().ToLowerInvariant() switch
    {
        "game" => OfferProductKind.Game,
        "pack" => OfferProductKind.Bundle,
        "dlc" => OfferProductKind.Dlc,
        _ => OfferProductKind.Unknown
    };

    private static string? ReadFirstString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) return item.GetString();
        return null;
    }

    private static Uri? SafeGogUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.IdnHost.Equals("gog.com", StringComparison.OrdinalIgnoreCase) || uri.IdnHost.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase))
        ? uri
        : null;

    private static Uri? SafeImageUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.IdnHost.Equals("gog-statics.com", StringComparison.OrdinalIgnoreCase) || uri.IdnHost.EndsWith(".gog-statics.com", StringComparison.OrdinalIgnoreCase))
        ? uri
        : null;

    private static string ResolveCurrency(string country)
    {
        try { return new RegionInfo(country).ISOCurrencySymbol.ToUpperInvariant(); }
        catch (ArgumentException) { return "USD"; }
    }

    private static OfferProviderBatch Partial(IReadOnlyList<GameOffer> offers, int nextPage, string error) =>
        new("GogCatalog", OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
            $"Se han conservado {offers.Count} ofertas de GOG; se continuará desde la página pendiente.", error, nextPage.ToString(CultureInfo.InvariantCulture));

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    public sealed record GogPage(int Pages, IReadOnlyList<GameOffer> Offers);
}
