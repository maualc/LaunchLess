using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class GamerPowerOffersProvider : IGameOffersProvider, IDisposable
{
    private static readonly Uri Endpoint = new("https://www.gamerpower.com/api/giveaways?platform=pc&type=game&sort-by=date");
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public GamerPowerOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "GamerPower";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        var observed = DateTimeOffset.UtcNow;
        var (status, body) = await OfferHttp.GetBytesAsync(_http, Endpoint, null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Created)
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], observed, "GamerPower no publica juegos gratis ahora mismo.");

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)) root = data;
            if (root.ValueKind != JsonValueKind.Array)
                throw new OfferApiException(OfferApiFailure.Protocol, "La respuesta de GamerPower no contiene una lista de ofertas válida.");

            var now = DateTimeOffset.UtcNow;
            var offers = new List<GameOffer>();
            foreach (var item in root.EnumerateArray())
            {
                var id = OfferMoney.ReadString(item, "id");
                var title = OfferMoney.ReadString(item, "title")?.Trim();
                var type = OfferMoney.ReadString(item, "type");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)
                    || !string.Equals(type, "game", StringComparison.OrdinalIgnoreCase)) continue;

                var platforms = ReadPlatformList(item);
                if (!HasPc(platforms)) continue;
                var end = ParseDate(OfferMoney.ReadString(item, "end_date"));
                if (end is { } expiry && expiry <= now) continue;

                var sourceUrl = SafeGamerPowerUrl(OfferMoney.ReadString(item, "gamerpower_url"));
                var thumbnail = SafeGamerPowerUrl(OfferMoney.ReadString(item, "thumbnail"));
                // Giveaways of other stores (IndieGala, itch.io, ...) would only fill a generic "PC" shelf: they are left out
                var activation = ResolveActivationPlatform(platforms);
                if (activation is null) continue;
                offers.Add(new GameOffer(
                    Provider,
                    id,
                    title,
                    GameOfferKind.Giveaway,
                    OfferProductKind.Game,
                    activation,
                    request.CountryCode,
                    CurrentPrice: null,
                    OriginalPrice: null,
                    DiscountPercent: null,
                    Url: sourceUrl?.AbsoluteUri,
                    ImageUrl: thumbnail?.AbsoluteUri,
                    StartsAtUtc: ParseDate(OfferMoney.ReadString(item, "published_date")),
                    EndsAtUtc: end,
                    Conditions: TrimOrNull(OfferMoney.ReadString(item, "instructions")),
                    CanonicalGameId: null,
                    SourceName: "GamerPower",
                    SourceUrl: "https://www.gamerpower.com/",
                    ObservedAtUtc: observed,
                    AccessType: OfferAccessType.Unknown,
                    ActivationPlatform: activation,
                    ReferenceWorth: TrimOrNull(OfferMoney.ReadString(item, "worth"))));
            }

            return new OfferProviderBatch(Provider,
                offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
                true,
                offers,
                observed,
                offers.Count == 0 ? "No hay promociones de juegos completos para PC." : $"{offers.Count} promociones de juegos para PC cargadas. Revisa los requisitos antes de abrir una oferta.");
        }
        catch (JsonException error)
        {
            throw new OfferApiException(OfferApiFailure.Protocol, "GamerPower devolvió datos que no se pudieron leer.", error);
        }
    }

    private static IReadOnlyList<string> ReadPlatformList(JsonElement item)
    {
        if (!item.TryGetProperty("platforms", out var value)) return [];
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Select(element => element.ValueKind == JsonValueKind.String ? element.GetString() : null)
                .Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!.Trim()).ToArray();
        return value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    private static bool HasPc(IReadOnlyList<string> platforms) => platforms.Any(platform =>
    {
        var normalized = platform.Trim().ToLowerInvariant();
        return normalized is "pc" or "windows" or "windows pc" or "pc (windows)" or "steam" or "epic games store" or "gog" or "gog.com" or "itch.io";
    });

    private static string? ResolveActivationPlatform(IReadOnlyList<string> platforms) => platforms
        .Select(platform => platform.Trim())
        .FirstOrDefault(platform => platform.Equals("Steam", StringComparison.OrdinalIgnoreCase)
            || platform.Equals("Epic Games Store", StringComparison.OrdinalIgnoreCase)
            || platform.Equals("GOG", StringComparison.OrdinalIgnoreCase)
            || platform.Equals("Humble", StringComparison.OrdinalIgnoreCase));

    private static Uri? SafeGamerPowerUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("gamerpower.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".gamerpower.com", StringComparison.OrdinalIgnoreCase))
        ? uri
        : null;

    private static DateTimeOffset? ParseDate(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
        ? parsed.ToUniversalTime()
        : null;

    private static string? TrimOrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
