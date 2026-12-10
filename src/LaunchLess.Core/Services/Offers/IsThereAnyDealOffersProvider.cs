using LaunchLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Offers;

public sealed class IsThereAnyDealOffersProvider : IGameOffersProvider, IDisposable
{
    private const string ApiBase = "https://api.isthereanydeal.com";
    private const int PageSize = 200;
    private const int MaximumPages = 100;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public IsThereAnyDealOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "IsThereAnyDeal";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            return new OfferProviderBatch(Provider, OfferProviderState.RequiresConfiguration, false, [], DateTimeOffset.UtcNow,
                "Configura tu clave de IsThereAnyDeal en Ajustes para consultar descuentos.");

        var country = NormalizeCountry(request.CountryCode);
        var offers = request.PreviousOffers?.ToList() ?? [];
        var offset = int.TryParse(request.ResumeCursor, NumberStyles.None, CultureInfo.InvariantCulture, out var resumeOffset) && resumeOffset >= 0
            ? resumeOffset
            : 0;
        IReadOnlyList<OfferShop> shops;
        try { shops = await GetSupportedShopsAsync(country, request.StoreIds, cancellationToken).ConfigureAwait(false); }
        catch (OfferApiException error) when (offers.Count > 0)
        {
            return new OfferProviderBatch(Provider, OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
                $"Se han conservado {offers.Count} descuentos; se continuará desde la página pendiente.", error.Failure.ToString(), offset.ToString(CultureInfo.InvariantCulture));
        }
        if (shops.Count == 0)
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow,
                "No hay tiendas seleccionadas disponibles para esta región.");

        var offsets = new HashSet<int>();
        var complete = true;
        var pages = Math.Clamp(request.PageLimit, 1, MaximumPages);
        string? nextCursor = null;

        for (var page = 0; page < pages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!offsets.Add(offset)) throw new OfferApiException(OfferApiFailure.Protocol, "IsThereAnyDeal repitió el cursor de descuentos.");
            var uri = OfferHttp.WithQuery($"{ApiBase}/deals/v2", [
                new("country", country),
                new("offset", offset.ToString(CultureInfo.InvariantCulture)),
                new("limit", PageSize.ToString(CultureInfo.InvariantCulture)),
                new("sort", "-cut"),
                new("shops", string.Join(',', shops.Select(shop => shop.Id)))
            ]);
            byte[] body;
            try { (_, body) = await OfferHttp.GetBytesAsync(_http, uri, request.ApiKey, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OfferApiException error) when (offers.Count > 0)
            {
                return new OfferProviderBatch(Provider, OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
                    $"Se han conservado {offers.Count} descuentos; se continuará desde la página pendiente.", error.Failure.ToString(), offset.ToString(CultureInfo.InvariantCulture));
            }
            DealPage result;
            try { result = ParseDealPage(body, country); }
            catch (JsonException) when (offers.Count > 0)
            {
                return new OfferProviderBatch(Provider, OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
                    $"Se han conservado {offers.Count} descuentos; se continuará desde la página pendiente.", "Protocol", offset.ToString(CultureInfo.InvariantCulture));
            }
            catch (JsonException error)
            {
                throw new OfferApiException(OfferApiFailure.Protocol, "IsThereAnyDeal devolvió descuentos que no se pudieron leer.", error);
            }
            offers.AddRange(result.Offers);
            DeduplicateOffers(offers);
            if (!result.HasMore) break;
            if (result.NextOffset <= offset) throw new OfferApiException(OfferApiFailure.Protocol, "IsThereAnyDeal devolvió un cursor de descuentos inválido.");
            offset = result.NextOffset;
            if (page == pages - 1)
            {
                complete = false;
                nextCursor = offset.ToString(CultureInfo.InvariantCulture);
            }
        }

        var observed = DateTimeOffset.UtcNow;
        return new OfferProviderBatch(Provider,
            offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            complete,
            offers,
            observed,
            complete
                ? $"{offers.Count} descuentos cargados para {country}."
                : $"Se cargaron {offers.Count} descuentos; el catálogo continúa en la página siguiente.",
            complete ? null : "PageLimit",
            nextCursor);
    }

    public async Task<IReadOnlyList<OfferShop>> GetSupportedShopsAsync(
        string countryCode, IReadOnlySet<string> selectedStoreIds, CancellationToken cancellationToken = default)
    {
        if (selectedStoreIds.Count == 0) return [];
        var uri = OfferHttp.WithQuery($"{ApiBase}/service/shops/v1", [new("country", NormalizeCountry(countryCode))]);
        var (_, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new OfferApiException(OfferApiFailure.Protocol, "La lista de tiendas de IsThereAnyDeal no es válida.");
            var shops = new List<OfferShop>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (!OfferMoney.TryReadInt64(item, "id", out var id) || id is <= 0 or > int.MaxValue) continue;
                var title = OfferMoney.ReadString(item, "title")?.Trim();
                if (string.IsNullOrWhiteSpace(title) || MapStore(title) is not { } store || !selectedStoreIds.Contains(store)) continue;
                shops.Add(new OfferShop((int)id, title, store));
            }
            return shops.GroupBy(shop => shop.Id).Select(group => group.First())
                .OrderBy(shop => shop.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (JsonException error)
        {
            throw new OfferApiException(OfferApiFailure.Protocol, "La lista de tiendas de IsThereAnyDeal no se pudo leer.", error);
        }
    }

    public async Task<IReadOnlyList<OfferPriceQuote>> FetchPricesAsync(
        string countryCode,
        IReadOnlyList<OfferShop> selectedShops,
        IReadOnlyList<string> gameIds,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new OfferApiException(OfferApiFailure.Authentication, "Configura una clave de IsThereAnyDeal para consultar precios.");
        if (gameIds.Count is < 1 or > 200 || gameIds.Any(id => !Guid.TryParse(id, out _)))
            throw new ArgumentException("La consulta debe contener entre 1 y 200 identificadores de juego válidos.", nameof(gameIds));
        if (selectedShops.Count == 0) return [];

        var country = NormalizeCountry(countryCode);
        var allowedShopIds = selectedShops.Select(shop => shop.Id).ToHashSet();
        var uri = OfferHttp.WithQuery($"{ApiBase}/games/prices/v3", [
            new("country", country),
            new("deals", "false"),
            new("vouchers", "false"),
            new("shops", string.Join(',', allowedShopIds.Order()))
        ]);
        var (_, body) = await OfferHttp.PostJsonBytesAsync(_http, uri, JsonSerializer.Serialize(gameIds), apiKey, cancellationToken).ConfigureAwait(false);
        return ParsePriceQuotes(body, country, allowedShopIds, DateTimeOffset.UtcNow);
    }

    public static IReadOnlyList<OfferPriceQuote> ParsePriceQuotes(
        byte[] body, string countryCode, IReadOnlySet<int> allowedShopIds, DateTimeOffset observedAtUtc)
    {
        var normalizedCountry = NormalizeCountry(countryCode);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new OfferApiException(OfferApiFailure.Protocol, "La respuesta de precios de IsThereAnyDeal no contiene una lista válida.");

            var quotes = new List<OfferPriceQuote>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var gameId = OfferMoney.ReadString(item, "id");
                if (string.IsNullOrWhiteSpace(gameId) || !Guid.TryParse(gameId, out _)
                    || !item.TryGetProperty("deals", out var deals) || deals.ValueKind != JsonValueKind.Array) continue;

                var itemHistoricalLow = ReadHistoricalLow(item, string.Empty, normalizedCountry);

                foreach (var deal in deals.EnumerateArray())
                {
                    if (!deal.TryGetProperty("shop", out var shopElement) || shopElement.ValueKind != JsonValueKind.Object
                        || !OfferMoney.TryReadInt64(shopElement, "id", out var rawShopId) || rawShopId is <= 0 or > int.MaxValue
                        || !allowedShopIds.Contains((int)rawShopId)) continue;
                    var shopName = OfferMoney.ReadString(shopElement, "name")?.Trim();
                    if (string.IsNullOrWhiteSpace(shopName) || MapStore(shopName) is null) continue;
                    if (ParseDate(OfferMoney.ReadString(deal, "expiry")) is { } expiry && expiry <= observedAtUtc) continue;
                    var price = ReadMoney(deal, "price");
                    if (price is null) continue;
                    var regular = ReadMoney(deal, "regular");
                    var discount = OfferMoney.TryReadInt64(deal, "cut", out var rawDiscount) && rawDiscount is >= 0 and <= 100
                        ? (int)rawDiscount : 0;
                    var historicalLow = ReadHistoricalLow(deal, shopName, normalizedCountry) ?? itemHistoricalLow;
                    quotes.Add(new OfferPriceQuote(gameId, shopName, price, regular, discount,
                        SafeDealUrl(OfferMoney.ReadString(deal, "url")), ParseDate(OfferMoney.ReadString(deal, "expiry")),
                        observedAtUtc, historicalLow));
                }
            }
            return quotes;
        }
        catch (JsonException error)
        {
            throw new OfferApiException(OfferApiFailure.Protocol, "IsThereAnyDeal devolvió precios que no se pudieron leer.", error);
        }
    }

    public static IReadOnlyList<GameOffer> ParseDeals(byte[] body, string countryCode)
    {
        var normalizedCountry = NormalizeCountry(countryCode);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new OfferApiException(OfferApiFailure.Protocol, "La respuesta de descuentos de IsThereAnyDeal no contiene una lista válida.");

        var offers = new List<GameOffer>();
        foreach (var item in list.EnumerateArray())
        {
            var id = OfferMoney.ReadString(item, "id");
            var title = OfferMoney.ReadString(item, "title")?.Trim();
            var type = ReadGameType(item);
            if (string.IsNullOrWhiteSpace(id) || !Guid.TryParse(id, out _) || string.IsNullOrWhiteSpace(title) || type != "game") continue;
            if (!item.TryGetProperty("deal", out var deal) || deal.ValueKind != JsonValueKind.Object) continue;
            var shop = deal.TryGetProperty("shop", out var shopElement) ? OfferMoney.ReadString(shopElement, "name")?.Trim() : null;
            if (string.IsNullOrWhiteSpace(shop)) continue;
            var price = ReadMoney(deal, "price");
            var regular = ReadMoney(deal, "regular");
            if (price is null || !OfferMoney.TryReadInt64(deal, "cut", out var cut) || cut is < 1 or > 100) continue;

            var activation = ReadNames(deal, "drm").FirstOrDefault();
            var image = item.TryGetProperty("assets", out var assets) ? OfferMoney.ReadString(assets, "boxart") : null;
            var url = OfferMoney.ReadString(deal, "url");
            var ends = ParseDate(OfferMoney.ReadString(deal, "expiry"));
            if (ends is { } end && end <= DateTimeOffset.UtcNow) continue;
            var timestamp = ParseDate(OfferMoney.ReadString(deal, "timestamp"));
            var historicalLow = ReadHistoricalLow(deal, shop, normalizedCountry)
                ?? ReadHistoricalLow(item, string.Empty, normalizedCountry);
            offers.Add(new GameOffer(
                "IsThereAnyDeal",
                id,
                title,
                GameOfferKind.Discount,
                OfferProductKind.Game,
                shop,
                normalizedCountry,
                price,
                regular,
                (int)cut,
                url,
                SafeImageUrl(image)?.AbsoluteUri,
                StartsAtUtc: null,
                EndsAtUtc: ends,
                Conditions: null,
                CanonicalGameId: id,
                SourceName: "IsThereAnyDeal",
                SourceUrl: "https://isthereanydeal.com/",
                ObservedAtUtc: timestamp ?? DateTimeOffset.UtcNow,
                AccessType: OfferAccessType.Unknown,
                ActivationPlatform: activation,
                HistoricalLow: historicalLow));
        }
        return offers;
    }

    private static OfferHistoricalLow? ReadHistoricalLow(JsonElement parent, string fallbackStore, string countryCode)
    {
        if (parent.ValueKind != JsonValueKind.Object) return null;

        if (parent.TryGetProperty("historyLow", out var historyLow) && historyLow.ValueKind == JsonValueKind.Object)
        {
            if (TryReadLowCandidate(historyLow, "all", fallbackStore: string.Empty, countryCode, isStoreSpecific: false) is { } allTime)
                return allTime;
            if (TryReadLowCandidate(historyLow, "y1", fallbackStore: string.Empty, countryCode, isStoreSpecific: false) is { } oneYear)
                return oneYear;
            if (TryParseLowEntry(historyLow, fallbackStore: string.Empty, countryCode, isStoreSpecific: false) is { } directHistory)
                return directHistory;
        }

        if (TryReadLowCandidate(parent, "storeLow", fallbackStore, countryCode, isStoreSpecific: true) is { } storeLow)
            return storeLow;

        return null;
    }

    private static OfferHistoricalLow? TryReadLowCandidate(
        JsonElement parent,
        string property,
        string fallbackStore,
        string countryCode,
        bool isStoreSpecific)
    {
        if (!parent.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.Object)
            return null;
        return TryParseLowEntry(element, fallbackStore, countryCode, isStoreSpecific);
    }

    private static OfferHistoricalLow? TryParseLowEntry(
        JsonElement element,
        string fallbackStore,
        string countryCode,
        bool isStoreSpecific)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;

        // ITAD responses expose either { price: { amount, amountInt, currency }, cut, shop, timestamp }
        // or a direct money object { amount, amountInt, currency, cut?, shop?, timestamp? }.
        var money = ReadMoney(element, "price") ?? OfferMoney.FromApi(element);
        if (money is null) return null;

        int? discount = OfferMoney.TryReadInt64(element, "cut", out var rawCut) && rawCut is >= 0 and <= 100
            ? (int)rawCut
            : null;
        var storeName = element.TryGetProperty("shop", out var shopElement) && shopElement.ValueKind == JsonValueKind.Object
            ? OfferMoney.ReadString(shopElement, "name")?.Trim()
            : OfferMoney.ReadString(element, "shop")?.Trim();
        var observedAt = ParseDate(OfferMoney.ReadString(element, "timestamp"));

        return new OfferHistoricalLow(
            Price: money,
            DiscountPercent: discount,
            StoreName: !string.IsNullOrWhiteSpace(storeName) ? storeName : fallbackStore,
            CountryCode: countryCode,
            ObservedAtUtc: observedAt,
            IsStoreSpecific: isStoreSpecific);
    }

    public static string? MapStore(string title)
    {
        var normalized = title.Trim();
        if (normalized.Equals("Steam", StringComparison.OrdinalIgnoreCase)) return "steam";
        if (normalized.Equals("Epic Games Store", StringComparison.OrdinalIgnoreCase)) return "epic";
        if (normalized.Equals("GOG", StringComparison.OrdinalIgnoreCase) || normalized.Equals("GOG.com", StringComparison.OrdinalIgnoreCase)) return "gog";
        if (normalized.Equals("Humble Store", StringComparison.OrdinalIgnoreCase) || normalized.Equals("Humble Bundle", StringComparison.OrdinalIgnoreCase)) return "humble";
        if (normalized.Equals("Green Man Gaming", StringComparison.OrdinalIgnoreCase) || normalized.Equals("GMG", StringComparison.OrdinalIgnoreCase)) return "gmg";
        return null;
    }

    private static void DeduplicateOffers(List<GameOffer> offers)
    {
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(offer => offer.ObservedAtUtc).First())
            .ToArray();
        offers.Clear();
        offers.AddRange(unique);
    }

    public static string NormalizeCountry(string countryCode)
    {
        var normalized = countryCode.Trim().ToUpperInvariant();
        if (normalized.Length != 2 || normalized.Any(character => !char.IsAsciiLetter(character)))
            throw new ArgumentException("El país debe ser un código ISO de dos letras.", nameof(countryCode));
        return normalized;
    }

    private static string ReadGameType(JsonElement item)
    {
        if (!item.TryGetProperty("type", out var value)) return "";
        if (value.ValueKind == JsonValueKind.String) return (value.GetString() ?? "").Trim().ToLowerInvariant();
        if (value.ValueKind == JsonValueKind.Object)
            return (OfferMoney.ReadString(value, "name") ?? OfferMoney.ReadString(value, "type") ?? "").Trim().ToLowerInvariant();
        return "";
    }

    private static OfferMoney? ReadMoney(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var value) ? OfferMoney.FromApi(value) : null;

    private static IReadOnlyList<string> ReadNames(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array) return [];
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()
                : item.ValueKind == JsonValueKind.Object ? OfferMoney.ReadString(item, "name") : null)
            .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!.Trim()).ToArray();
    }

    private static Uri? SafeImageUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("assets.isthereanydeal.com", StringComparison.OrdinalIgnoreCase)
        ? uri
        : null;

    private static string? SafeDealUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        return uri.IdnHost.Equals("itad.link", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.Equals("isthereanydeal.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".isthereanydeal.com", StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri : null;
    }

    private static DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
        ? parsed.ToUniversalTime()
        : null;

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }

    private sealed record DealPage(int NextOffset, bool HasMore, IReadOnlyList<GameOffer> Offers);

    private DealPage ParseDealPage(byte[] body, string country)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("list", out _)
            || !OfferMoney.TryReadInt64(root, "nextOffset", out var nextOffset)
            || !root.TryGetProperty("hasMore", out var hasMoreElement)
            || hasMoreElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new OfferApiException(OfferApiFailure.Protocol, "La respuesta paginada de IsThereAnyDeal no es válida.");
        return new DealPage(checked((int)nextOffset), hasMoreElement.GetBoolean(), ParseDeals(body, country));
    }
}

public sealed record OfferShop(int Id, string Title, string StoreId);
