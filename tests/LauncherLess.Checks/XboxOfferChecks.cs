using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services.Offers;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static string XboxToken(bool hasMore, int skip) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"HasMore\":{(hasMore ? "true" : "false")},\"SkipCount\":{skip},\"TotalCount\":128}}"));

    // The shape of a real browse answer (reduced): a discounted PC game, a console-only game, a free-to-play one and a few oddities.
    private static string XboxBrowseJson(bool hasMore = true, string firstId = "9P1LWFXNQVQ0") => """
        {"channels":{"BROWSE":{"channelKey":"BROWSE","encodedCT":"@TOKEN@"}},"productSummaries":[
          {"productId":"@FIRST@","title":"Bridge Constructor","productKind":"Game","availableOn":["XboxOne","PC","Handheld"],"shortDescription":"Puentes y zombis.",
           "releaseDate":"2020-11-19T00:00:00.0000000Z",
           "images":{"superHeroArt":{"url":"https://store-images.s-microsoft.com/image/apps.1.2.3","width":3840,"height":2160},"boxArt":{"url":"https://evil.example/box.png"}},
           "specificPrices":{"purchaseable":[{"listPrice":0.99,"msrp":9.99,"discountPercentage":90.09,"currency":"EUR","endDateUtc":"11/20/2026 09:59:59"}]}},
          {"productId":"9NCONSOLE001","title":"Solo consola","productKind":"Game","availableOn":["XboxSeriesX","XCloud"],
           "specificPrices":{"purchaseable":[{"listPrice":5,"msrp":10,"currency":"EUR","endDateUtc":"12/30/9998 00:00:00"}]}},
          {"productId":"9NFREETOPLAY","title":"Gratis para siempre","productKind":"Game","availableOn":["PC"],
           "specificPrices":{"purchaseable":[{"listPrice":0.0,"msrp":0.0,"currency":"EUR"}]}},
          {"productId":"C12N0W3G401J","title":"Sin fecha de fin","productKind":"Game","availableOn":["PC"],
           "images":{"boxArt":{"url":"https://store-images.s-microsoft.com/image/apps.9.9.9"}},
           "specificPrices":{"purchaseable":[{"listPrice":2.29,"msrp":14.99,"currency":"EUR","endDateUtc":"12/30/2799 23:59:59"}]}},
          {"productId":"9NREGALO0001","title":"Regalo temporal","productKind":"Game","availableOn":["PC"],
           "specificPrices":{"purchaseable":[{"listPrice":0.0,"msrp":19.99,"currency":"EUR","endDateUtc":"11/22/2026 17:00:00"}]}},
          {"productId":"9NYENJAPON01","title":"Yenes","productKind":"Game","availableOn":["PC"],
           "specificPrices":{"purchaseable":[{"listPrice":1980,"msrp":3960,"currency":"JPY"}]}},
          {"productId":"9NADDON00001","title":"Complemento","productKind":"Durable","availableOn":["PC"],
           "specificPrices":{"purchaseable":[{"listPrice":1,"msrp":2,"currency":"EUR"}]}},
          {"productId":"mal/id","title":"Id con barra","productKind":"Game","availableOn":["PC"],
           "specificPrices":{"purchaseable":[{"listPrice":1,"msrp":2,"currency":"EUR"}]}}
        ],"availabilitySummaries":[]}
        """.Replace("@TOKEN@", XboxToken(hasMore, 25)).Replace("@FIRST@", firstId);

    private static async Task RunXboxOfferChecksAsync()
    {
        var observed = DateTimeOffset.Parse("2026-11-16T10:00:00Z");
        var page = XboxOfferParsing.ParseBrowse(Encoding.UTF8.GetBytes(XboxBrowseJson()), "ES", "es-ES", observed);
        Check(page.Offers.Select(offer => offer.OfferId).SequenceEqual(["9P1LWFXNQVQ0", "C12N0W3G401J", "9NREGALO0001", "9NYENJAPON01"]),
            "De la página de Xbox solo se ofrecen los juegos de PC rebajados (no los de consola, los gratuitos de siempre, los complementos ni ids dudosos)");
        var bridge = page.Offers[0];
        Check(bridge is { Provider: "XboxStore", Store: "Xbox", Kind: GameOfferKind.Discount, DiscountPercent: 90, CountryCode: "ES", ActivationPlatform: "Xbox / Microsoft Store" }
            && bridge.CurrentPrice is { MinorUnits: 99, Currency: "EUR", FractionDigits: 2 } && bridge.OriginalPrice is { MinorUnits: 999 },
            "El precio y el descuento de Xbox se guardan en céntimos con su moneda");
        Check(bridge.EndsAtUtc == DateTimeOffset.Parse("2026-11-20T09:59:59Z") && page.Offers[1].EndsAtUtc is null,
            "La fecha de fin se lee como UTC y una fecha lejanísima significa que no termina");
        Check(bridge.Url == "https://www.xbox.com/es-ES/games/store/p/9P1LWFXNQVQ0" && bridge.StoreProductId == "9P1LWFXNQVQ0" && bridge.StoreProductType == "xbox-product"
            && OfferUrlPolicy.IsTrustedOfferUrl(new Uri(bridge.Url!)),
            "La oferta de Xbox enlaza con la página del producto, que es una dirección de confianza");
        Check(bridge.ImageUrl == "https://store-images.s-microsoft.com/image/apps.1.2.3?w=960" && bridge.HeroImageUrl == "https://store-images.s-microsoft.com/image/apps.1.2.3?w=1920"
            && page.Offers[1].ImageUrl == "https://store-images.s-microsoft.com/image/apps.9.9.9?w=960",
            "Las imágenes salen del servicio de imágenes de Microsoft con el ancho pedido, y la carátula sirve si no hay arte horizontal");
        Check(page.Offers[2] is { Kind: GameOfferKind.Giveaway, EffectivePromotionMode: OfferPromotionMode.TemporaryGiveaway, EndsAtUtc: not null } && page.Offers[2].CurrentPrice!.MinorUnits == 0,
            "Un juego de pago que se regala un tiempo es un regalo temporal con su fecha de fin");
        Check(page.Offers[3].CurrentPrice is { MinorUnits: 1980, Currency: "JPY", FractionDigits: 0 } && page.Offers[3].DiscountPercent == 50,
            "Una moneda sin decimales no se multiplica por cien");
        Check(page is { HasMore: true, NextToken: not null } && XboxOfferParsing.ParseBrowse(Encoding.UTF8.GetBytes(XboxBrowseJson(hasMore: false)), "ES", "es-ES", observed) is { HasMore: false, NextToken: null },
            "El token de la página siguiente solo se conserva mientras la respuesta dice que hay más");
        Check(XboxOfferParsing.SafeImage("https://store-images.s-microsoft.com:444/x", 100) is null && XboxOfferParsing.SafeImage("http://store-images.s-microsoft.com/x", 100) is null
            && XboxOfferParsing.SafeImage("https://store-images.s-microsoft.com.evil.example/x", 100) is null && XboxOfferParsing.SafeImage("https://user@store-images.s-microsoft.com/x", 100) is null,
            "Solo se aceptan imágenes del servicio de Microsoft por HTTPS");
        var threw = false;
        try { XboxOfferParsing.ParseBrowse("{\"otra\":1}"u8, "ES", "es-ES", observed); } catch (JsonException) { threw = true; }
        Check(threw, "Una respuesta que no tiene la estructura del catálogo de Xbox se rechaza");

        var body = JsonDocument.Parse(XboxOfferParsing.BrowseBody("TOKEN")).RootElement;
        var filters = Encoding.UTF8.GetString(Convert.FromBase64String(body.GetProperty("Filters").GetString()!));
        Check(filters.Contains("DiscountPercentage desc", StringComparison.Ordinal) && filters.Contains("OnSale", StringComparison.Ordinal) && filters.Contains("\"PC\"", StringComparison.Ordinal)
            && body.GetProperty("EncodedCT").GetString() == "TOKEN" && !JsonDocument.Parse(XboxOfferParsing.BrowseBody(null)).RootElement.TryGetProperty("EncodedCT", out _),
            "La petición pide los juegos de PC en oferta por descuento y reenvía el token solo desde la segunda página");
        Check(XboxOfferParsing.ResolveLocale("ES") == "es-ES" && XboxOfferParsing.ResolveLocale("us") == "en-US" && XboxOfferParsing.ResolveLocale("ZZ") is null
            && XboxOfferParsing.CorrelationVector().Length == 18 && XboxOfferParsing.CorrelationVector().EndsWith(".0", StringComparison.Ordinal),
            "Cada país tiene su idioma de catálogo y el vector de correlación tiene la forma que pide el servicio");

        var requests = new List<(string Uri, string Body, bool Headers)>();
        var failSecondPage = false;
        using var http = new HttpClient(new FakeHandler((request, number) =>
        {
            var text = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            requests.Add((request.RequestUri!.AbsoluteUri, text,
                request.Headers.Contains("MS-CV") && request.Headers.TryGetValues("x-ms-api-version", out var version) && version.Single() == "1.1"));
            if (text.Contains("EncodedCT", StringComparison.Ordinal) && failSecondPage) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var json = text.Contains("EncodedCT", StringComparison.Ordinal) ? XboxBrowseJson(hasMore: false, firstId: "9P2SEGUNDA01") : XboxBrowseJson();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }));
        using var provider = new XboxStoreOffersProvider(http);
        var stores = new HashSet<string>(["xbox"], StringComparer.OrdinalIgnoreCase);
        var result = await provider.FetchAsync(new GameOffersRequest("ES", stores, null));
        Check(result is { State: OfferProviderState.Ready, IsComplete: true, NextCursor: null } && result.Offers.Count == 5 && requests.Count == 2
            && requests.All(item => item.Uri == "https://emerald.xboxservices.com/xboxcomfd/browse?locale=es-ES" && item.Headers),
            "El proveedor sigue las páginas hasta que no hay más y pide cada una con sus cabeceras");
        Check(!requests[0].Body.Contains("EncodedCT", StringComparison.Ordinal) && requests[1].Body.Contains(XboxToken(true, 25), StringComparison.Ordinal),
            "La segunda página se pide con el token de la primera");
        requests.Clear();
        var limited = await provider.FetchAsync(new GameOffersRequest("ES", stores, null, PageLimit: 1));
        Check(limited is { State: OfferProviderState.Ready, IsComplete: false } && limited.NextCursor == XboxToken(true, 25) && requests.Count == 1,
            "Con un límite de páginas el proveedor devuelve lo leído y el cursor para continuar");
        requests.Clear();
        var resumed = await provider.FetchAsync(new GameOffersRequest("ES", stores, null, ResumeCursor: limited.NextCursor, PreviousOffers: limited.Offers));
        Check(resumed.IsComplete && resumed.Offers.Count == 5 && requests.Count == 1 && requests[0].Body.Contains(limited.NextCursor!, StringComparison.Ordinal),
            "Una consulta interrumpida continúa desde su cursor sin repetir lo ya leído");
        requests.Clear();
        failSecondPage = true;
        var cut = await provider.FetchAsync(new GameOffersRequest("ES", stores, null));
        Check(cut is { State: OfferProviderState.Ready, IsComplete: false, NextCursor: not null } && cut.Offers.Count == 4,
            "Si falla una página, se conserva lo ya leído y se puede continuar luego");
        requests.Clear();
        Check((await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null))).State == OfferProviderState.Empty
            && (await provider.FetchAsync(new GameOffersRequest("ZZ", stores, null))).State == OfferProviderState.Empty && requests.Count == 0,
            "Con Xbox desactivada o en un país sin catálogo no se pide nada");

        // PC Game Pass: the list of ids, then the catalog in batches of twenty
        var passIds = Enumerable.Range(1, 25).Select(number => "9PASS" + number.ToString("D7")).ToArray();
        var listJson = "[{\"siglId\":\"x\",\"title\":\"Todos los juegos de PC\"}," + string.Join(",", passIds.Select(id => "{\"id\":\"" + id + "\"}")) + ",{\"id\":\"mal/id\"},{\"id\":\"" + passIds[0] + "\"}]";
        Check(XboxOfferParsing.ParsePassIds(Encoding.UTF8.GetBytes(listJson)).SequenceEqual(passIds), "La lista de PC Game Pass da sus ids sin la cabecera, sin duplicados ni ids dudosos");
        var catalogRequests = new List<string>();
        using var passHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var address = request.RequestUri!.AbsoluteUri;
            catalogRequests.Add(address);
            if (address.Contains("catalog.gamepass.com", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listJson, Encoding.UTF8, "application/json") };
            var ids = Uri.UnescapeDataString(address[(address.IndexOf("bigIds=", StringComparison.Ordinal) + 7)..]).Split(',');
            const string productTemplate = """
                {"ProductId":"@ID@","LocalizedProperties":[{"ProductTitle":"Juego @ID@","ShortDescription":"Incluido","Images":[
                  {"ImagePurpose":"BoxArt","Uri":"//store-images.s-microsoft.com/image/box.@ID@"},{"ImagePurpose":"TitledHeroArt","Uri":"//store-images.s-microsoft.com/image/hero.@ID@"}]}],
                 "DisplaySkuAvailabilities":[{"Availabilities":[{"OrderManagementData":{"Price":{"CurrencyCode":"EUR","ListPrice":9.99,"MSRP":19.99}}}]}]}
                """;
            var products = string.Join(",", ids.Select(id => productTemplate.Replace("@ID@", id)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Products\":[" + products + "]}", Encoding.UTF8, "application/json") };
        }));
        using var passProvider = new XboxGamePassOffersProvider(passHttp);
        var pass = await passProvider.FetchAsync(new GameOffersRequest("ES", stores, null));
        Check(pass is { State: OfferProviderState.Ready, IsComplete: true } && pass.Offers.Count == 25 && catalogRequests.Count == 3,
            "PC Game Pass se lee en lotes de veinte juegos tras pedir su lista");
        var first = pass.Offers[0];
        Check(first is { Provider: "XboxGamePass", Kind: GameOfferKind.Giveaway, EffectivePromotionMode: OfferPromotionMode.TemporaryAccess, Conditions: "PC Game Pass", CurrentPrice: null, ActivationPlatform: "PC Game Pass" }
            && first.OriginalPrice is { MinorUnits: 1999 } && first.ImageUrl == "https://store-images.s-microsoft.com/image/hero." + passIds[0] + "?w=960"
            && first.CardPriceLabel.Length > 0 && first.ShortKindLabel.Length > 0,
            "Los juegos de PC Game Pass se muestran como acceso temporal, sin precio, con su precio de compra como referencia");
        catalogRequests.Clear();
        var passPage = await passProvider.FetchAsync(new GameOffersRequest("ES", stores, null, PageLimit: 1));
        Check(passPage is { IsComplete: false, NextCursor: "20" } && passPage.Offers.Count == 20 && catalogRequests.Count == 2,
            "Con un límite de lotes, PC Game Pass devuelve el desplazamiento por el que seguir");

        Check(OffersCatalogService.ScopeFor("XboxStore", "ES", stores) == "xbox-store:v1:ES" && OffersCatalogService.ScopeFor("XboxGamePass", "US", stores) == "xbox-gamepass:v1:US",
            "Los proveedores de Xbox tienen su propio ámbito en la caché de ofertas");
        Check(OfferUrlPolicy.IsTrustedOfferUrl(new Uri("https://www.xbox.com/es-ES/games/store/p/9P1LWFXNQVQ0")) && OfferUrlPolicy.IsTrustedOfferUrl(new Uri("https://apps.microsoft.com/detail/9NBLGGH4R315"))
            && !OfferUrlPolicy.IsTrustedOfferUrl(new Uri("https://xbox.com.evil.example/p/1")) && !OfferUrlPolicy.IsTrustedOfferUrl(new Uri("http://www.xbox.com/p/1")),
            "Los enlaces de xbox.com y de la tienda de Microsoft son de confianza y sus imitaciones no");
    }
}
