using LaunchLess.Desktop.Models.Offers;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace LaunchLess.Desktop.Services.Offers;

/// <summary>PC games on sale in the Xbox store, read from the catalog service xbox.com itself uses; it needs no account or key.</summary>
public sealed class XboxStoreOffersProvider : IGameOffersProvider, IDisposable
{
    private const string Endpoint = "https://emerald.xboxservices.com/xboxcomfd/browse";
    private const int MaximumPages = 8;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public XboxStoreOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "XboxStore";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("xbox"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Xbox está desactivada.");
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        if (XboxOfferParsing.ResolveLocale(country) is not { } locale)
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Xbox no ofrece su catálogo de ofertas en este país.");

        var offers = request.PreviousOffers?.ToList() ?? [];
        var token = request.ResumeCursor;
        var pages = Math.Clamp(request.PageLimit, 1, MaximumPages);
        var complete = false;
        for (var fetched = 0; fetched < pages; fetched++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = OfferHttp.WithQuery(Endpoint, [new("locale", locale)]);
            var headers = new Dictionary<string, string> { ["x-ms-api-version"] = "1.1", ["MS-CV"] = XboxOfferParsing.CorrelationVector() };
            byte[] body;
            try { (_, body) = await OfferHttp.PostJsonBytesAsync(_http, uri, XboxOfferParsing.BrowseBody(token), null, cancellationToken, extraHeaders: headers).ConfigureAwait(false); }
            catch (OfferApiException) when (offers.Count > 0)
            {
                return new OfferProviderBatch(Provider, OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
                    $"{offers.Count} ofertas de Xbox cargadas; el catálogo continúa en la página siguiente.", "Service", token);
            }
            XboxBrowsePage page;
            try { page = XboxOfferParsing.ParseBrowse(body, country, locale, DateTimeOffset.UtcNow); }
            catch (JsonException error)
            {
                throw new OfferApiException(OfferApiFailure.Protocol, "Xbox devolvió un catálogo de ofertas que no se pudo leer.", error);
            }
            offers.AddRange(page.Offers);
            token = page.NextToken;
            if (!page.HasMore) { complete = true; break; }
        }
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.Ordinal).Select(group => group.First()).ToList();
        return new OfferProviderBatch(Provider, unique.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready, complete, unique, DateTimeOffset.UtcNow,
            complete ? $"{unique.Count} ofertas de Xbox cargadas." : $"{unique.Count} ofertas de Xbox cargadas; el catálogo continúa en la página siguiente.",
            complete ? null : "PageLimit", complete ? null : token);
    }

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}

/// <summary>The games included in PC Game Pass, shown as temporary access rather than as a discount or a gift.</summary>
public sealed class XboxGamePassOffersProvider : IGameOffersProvider, IDisposable
{
    private const string ListEndpoint = "https://catalog.gamepass.com/sigls/v2";
    internal const string CatalogEndpoint = Media.XboxStoreMediaProvider.CatalogEndpoint;
    // the list of every PC game of the subscription
    private const string PcListId = "fdd9e2a7-0fee-49f6-ad69-4354098401ff";
    private const int BatchSize = 20, MaximumBatches = 5;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public XboxGamePassOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
    }

    public string Provider => "XboxGamePass";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("xbox"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Xbox está desactivada.");
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        if (XboxOfferParsing.ResolveLocale(country) is not { } locale)
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "PC Game Pass no está disponible en este país.");

        var (status, listBody) = await OfferHttp.GetBytesAsync(_http, OfferHttp.WithQuery(ListEndpoint,
            [new("id", PcListId), new("language", locale.ToLowerInvariant()), new("market", country)]), null, cancellationToken).ConfigureAwait(false);
        if (status != System.Net.HttpStatusCode.OK) throw new OfferApiException(OfferApiFailure.Protocol, "Microsoft no devolvió la lista de PC Game Pass.");
        IReadOnlyList<string> ids;
        try { ids = XboxOfferParsing.ParsePassIds(listBody); }
        catch (JsonException error) { throw new OfferApiException(OfferApiFailure.Protocol, "La lista de PC Game Pass no se pudo leer.", error); }

        var offers = request.PreviousOffers?.ToList() ?? [];
        var offset = int.TryParse(request.ResumeCursor, NumberStyles.None, CultureInfo.InvariantCulture, out var resume) && resume > 0 ? resume : 0;
        var batches = Math.Clamp(request.PageLimit, 1, MaximumBatches);
        for (var fetched = 0; fetched < batches && offset < ids.Count; fetched++, offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = OfferHttp.WithQuery(CatalogEndpoint, [new("languages", locale.ToLowerInvariant()), new("market", country),
                new("bigIds", string.Join(',', ids.Skip(offset).Take(BatchSize)))]);
            try
            {
                var (_, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false);
                offers.AddRange(XboxOfferParsing.ParsePassCatalog(body, country, locale, DateTimeOffset.UtcNow));
            }
            catch (Exception error) when (error is OfferApiException or JsonException && offers.Count > 0)
            {
                return Partial(offers, offset);
            }
            catch (JsonException error)
            {
                throw new OfferApiException(OfferApiFailure.Protocol, "El catálogo de PC Game Pass no se pudo leer.", error);
            }
        }
        var unique = offers.GroupBy(offer => offer.StableKey, StringComparer.Ordinal).Select(group => group.First()).ToList();
        var complete = offset >= ids.Count;
        return complete
            ? new OfferProviderBatch(Provider, unique.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready, true, unique, DateTimeOffset.UtcNow,
                $"{unique.Count} juegos de PC Game Pass cargados.")
            : Partial(unique, offset);
    }

    private OfferProviderBatch Partial(IReadOnlyList<GameOffer> offers, int offset) => new(Provider, OfferProviderState.Ready, false, offers, DateTimeOffset.UtcNow,
        $"{offers.Count} juegos de PC Game Pass cargados; la lista continúa.", "PageLimit", offset.ToString(CultureInfo.InvariantCulture));

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
