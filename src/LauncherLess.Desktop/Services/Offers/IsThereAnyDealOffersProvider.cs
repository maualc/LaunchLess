using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class IsThereAnyDealOffersProvider : IGameOffersProvider, IDisposable
{
    private const string ApiBase = "https://api.isthereanydeal.com";
    private const int PageSize = 200;
    private const int MaximumPages = 20;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public IsThereAnyDealOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient("LauncherLess/0.9.1 (+https://github.com/LauncherLess/LauncherLess)");
    }

    public string Provider => "IsThereAnyDeal";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ApiKey))
            return new OfferProviderBatch(Provider, OfferProviderState.RequiresConfiguration, false, [], DateTimeOffset.UtcNow,
                "Configura tu clave de IsThereAnyDeal en Ajustes para consultar descuentos.");

        var country = NormalizeCountry(request.CountryCode);
        var shops = await GetSupportedShopsAsync(country, request.StoreIds, cancellationToken).ConfigureAwait(false);
        if (shops.Count == 0)
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow,
                "No hay tiendas seleccionadas disponibles para esta región.");

        var offers = new List<GameOffer>();
        var offsets = new HashSet<int>();
        var offset = 0;
        var complete = true;
        var pages = Math.Clamp(request.PageLimit, 1, MaximumPages);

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
            var (_, body) = await OfferHttp.GetBytesAsync(_http, uri, request.ApiKey, cancellationToken).ConfigureAwait(false);
            DealPage result;
            try { result = ParseDealPage(body, country); }
            catch (JsonException error) { throw new OfferApiException(OfferApiFailure.Protocol, "IsThereAnyDeal devolvió descuentos que no se pudieron leer.", error); }
            offers.AddRange(result.Offers);
            if (!result.HasMore) break;
            if (result.NextOffset <= offset) throw new OfferApiException(OfferApiFailure.Protocol, "IsThereAnyDeal devolvió un cursor de descuentos inválido.");
            offset = result.NextOffset;
            if (page == pages - 1) complete = false;
        }

        var observed = DateTimeOffset.UtcNow;
        return new OfferProviderBatch(Provider,
            offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            complete,
            offers,
            observed,
            complete
                ? $"{offers.Count} descuentos cargados para {country}."
                : $"Se cargaron {offers.Count} descuentos; la consulta superó el límite de {pages} páginas y la caché anterior se conserva.",
            complete ? null : "PageLimit");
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
            return shops.GroupBy(shop => shop.StoreId, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        }
        catch (JsonException error)
        {
            throw new OfferApiException(OfferApiFailure.Protocol, "La lista de tiendas de IsThereAnyDeal no se pudo leer.", error);
        }
    }

    public static IReadOnlyList<GameOffer> ParseDeals(byte[] body, string countryCode)
    {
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
            offers.Add(new GameOffer(
                "IsThereAnyDeal",
                id,
                title,
                GameOfferKind.Discount,
                OfferProductKind.Game,
                shop,
                NormalizeCountry(countryCode),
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
                ActivationPlatform: activation));
        }
        return offers;
    }

    public static string? MapStore(string title)
    {
        var normalized = title.Trim();
        if (normalized.Equals("Steam", StringComparison.OrdinalIgnoreCase)) return "steam";
        if (normalized.Equals("Epic Games Store", StringComparison.OrdinalIgnoreCase)) return "epic";
        if (normalized.Equals("GOG", StringComparison.OrdinalIgnoreCase) || normalized.Equals("GOG.com", StringComparison.OrdinalIgnoreCase)) return "gog";
        if (normalized.Equals("Humble Store", StringComparison.OrdinalIgnoreCase) || normalized.Equals("Humble Bundle", StringComparison.OrdinalIgnoreCase)) return "humble";
        if (normalized.Equals("Fanatical", StringComparison.OrdinalIgnoreCase)) return "fanatical";
        return null;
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
