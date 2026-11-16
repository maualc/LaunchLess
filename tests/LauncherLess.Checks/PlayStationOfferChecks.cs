using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services.Offers;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static string PlayStationProduct(string id, string name, string kind, string basePrice, string discounted, string discountText, string platforms = "[\"PS5\"]", bool free = false) =>
        "{\"__typename\":\"Product\",\"id\":\"" + id + "\",\"name\":\"" + name + "\",\"storeDisplayClassification\":\"" + kind + "\",\"platforms\":" + platforms
        + ",\"price\":{\"basePrice\":\"" + basePrice + "\",\"discountedPrice\":\"" + discounted + "\",\"discountText\":\"" + discountText + "\",\"isFree\":" + (free ? "true" : "false") + "},"
        + "\"media\":[{\"role\":\"PREVIEW\",\"type\":\"VIDEO\",\"url\":\"https://vulcan.dl.playstation.net/v.mp4\"},"
        + "{\"role\":\"EDITION_KEY_ART\",\"type\":\"IMAGE\",\"url\":\"https://image.api.playstation.com/vulcan/ap/rnd/1/key.jpg\"},"
        + "{\"role\":\"BACKGROUND\",\"type\":\"IMAGE\",\"url\":\"https://image.api.playstation.com/vulcan/ap/rnd/1/bg.png\"}]}";

    private static string PlayStationPage(int total, params string[] products) =>
        "{\"data\":{\"categoryGridRetrieve\":{\"pageInfo\":{\"totalCount\":" + total + ",\"offset\":0,\"size\":100,\"isLast\":false},\"products\":[" + string.Join(",", products) + "],\"concepts\":null}}}";

    private static async Task RunPlayStationOfferChecksAsync()
    {
        // prices come as the text of each store, in the currency of the country
        (string Text, string Currency, long Minor)[] prices =
        [
            ("39,99 €", "EUR", 3999), ("$34.99", "USD", 3499), ("£59.99", "GBP", 5999), ("R$ 299,90", "BRL", 29990), ("¥7,980", "JPY", 7980),
            ("1.299,00 €", "EUR", 129900), ("1,299.00", "USD", 129900), ("19 €", "EUR", 1900), ("0,99 €", "EUR", 99), ("₩59,800", "KRW", 59800), ("49,9 €", "EUR", 4990)
        ];
        foreach (var (text, currency, minor) in prices)
            Check(PlayStationPriceParser.TryParse(text, currency, out var money) && money!.MinorUnits == minor && money.Currency == currency,
                $"El precio \"{text}\" se lee como {minor} unidades menores de {currency}");
        Check(!PlayStationPriceParser.TryParse("Gratis", "EUR", out _) && !PlayStationPriceParser.TryParse("", "EUR", out _) && !PlayStationPriceParser.TryParse(null, "EUR", out _)
            && !PlayStationPriceParser.TryParse("9,999.999.9", "EUR", out var odd) && odd is null && !PlayStationPriceParser.TryParse("1,5,5", "EUR", out _)
            && !PlayStationPriceParser.TryParse("12,5", "EU", out _),
            "Un texto sin precio o que habría que adivinar no da un importe");
        Check(PlayStationPriceParser.ParsePercent("-50 %") == 50 && PlayStationPriceParser.ParsePercent("-72%") == 72 && PlayStationPriceParser.ParsePercent("Oferta") is null
            && PlayStationPriceParser.ParsePercent("-0 %") is null && PlayStationPriceParser.ParsePercent("-150 %") is null,
            "El porcentaje se lee del texto del descuento y solo si es razonable");

        var observed = DateTimeOffset.Parse("2026-11-16T10:00:00Z");
        var json = PlayStationPage(10000,
            PlayStationProduct("UP0006-PPSA34015_00-27STANDARDBUNDLE", "EA SPORTS FC 27", "GAME_BUNDLE", "79,99 €", "39,99 €", "-50 %", "[\"PS4\",\"PS5\"]"),
            PlayStationProduct("EP1-PPSA1_00-ALL", "Juego completo", "FULL_GAME", "69,99 €", "19,59 €", "-72 %"),
            PlayStationProduct("EP1-PPSA1_00-ADDON", "Complemento", "ADD_ON_PACK", "10,00 €", "5,00 €", "-50 %"),
            PlayStationProduct("EP1-PPSA1_00-COINS", "Moneda", "VIRTUAL_CURRENCY", "10,00 €", "5,00 €", "-50 %"),
            PlayStationProduct("EP1-PPSA1_00-FREE", "Gratis", "FULL_GAME", "10,00 €", "0,00 €", "-100 %", free: true),
            PlayStationProduct("EP1-PPSA1_00-NODISC", "Sin rebaja", "FULL_GAME", "10,00 €", "10,00 €", "-0 %"),
            PlayStationProduct("EP1-PPSA1_00-LIAR", "Porcentaje falso", "FULL_GAME", "100,00 €", "90,00 €", "-80 %"),
            PlayStationProduct("mal id", "Id con espacio", "FULL_GAME", "10,00 €", "5,00 €", "-50 %"));
        var page = PlayStationOfferParsing.ParsePage(Encoding.UTF8.GetBytes(json), "ES", "es-ES", observed);
        Check(page is { Total: 10000, Returned: 8 } && page.Value.Offers.Select(offer => offer.OfferId).SequenceEqual(["UP0006-PPSA34015_00-27STANDARDBUNDLE", "EP1-PPSA1_00-ALL", "EP1-PPSA1_00-LIAR"]),
            "De la página de PlayStation solo se ofrecen juegos y ediciones rebajados (no complementos, moneda, gratuitos, sin rebaja ni ids dudosos)");
        var bundle = page!.Value.Offers[0];
        Check(bundle is { Provider: "PlayStationStore", Store: "PlayStation", Kind: GameOfferKind.Discount, DiscountPercent: 50, ActivationPlatform: "PS4 / PS5", CountryCode: "ES" }
            && bundle.CurrentPrice is { MinorUnits: 3999, Currency: "EUR" } && bundle.OriginalPrice is { MinorUnits: 7999 }
            && bundle.Url == "https://store.playstation.com/es-es/product/UP0006-PPSA34015_00-27STANDARDBUNDLE" && OfferUrlPolicy.IsTrustedOfferUrl(new Uri(bundle.Url!)),
            "La oferta de PlayStation tiene su precio en euros, su descuento, sus plataformas y el enlace a su página");
        Check(bundle.ImageUrl == "https://image.api.playstation.com/vulcan/ap/rnd/1/key.jpg?w=640" && bundle.HeroImageUrl == "https://image.api.playstation.com/vulcan/ap/rnd/1/bg.png?w=1920"
            && bundle.Conditions!.Contains("consola", StringComparison.Ordinal),
            "Las imágenes son del servicio de PlayStation con su ancho y la oferta avisa de que es de consola");
        Check(page.Value.Offers[2].DiscountPercent == 10, "Un porcentaje que no cuadra con los precios se sustituye por el calculado");
        Check(PlayStationOfferParsing.ParsePage("{\"message\":\"Query 000 not whitelisted\"}"u8, "ES", "es-ES", observed) is null
            && PlayStationOfferParsing.ParsePage("{\"data\":{\"otra\":1}}"u8, "ES", "es-ES", observed) is null,
            "Una respuesta que no es una página de categoría se reconoce como tal para probar otra consulta");
        var imageOnlyUs = PlayStationOfferParsing.ParsePage(Encoding.UTF8.GetBytes(PlayStationPage(1, PlayStationProduct("UP1-PPSA2_00-X", "Game", "FULL_GAME", "$69.99", "$34.99", "-50%"))), "US", "en-US", observed);
        Check(imageOnlyUs!.Value.Offers.Single().CurrentPrice is { MinorUnits: 3499, Currency: "USD" }, "La moneda de las ofertas sale del país de la consulta");
        Check(PlayStationOfferParsing.SafeImage("https://image.api.playstation.com.evil.example/a.jpg", 100) is null && PlayStationOfferParsing.SafeImage("http://image.api.playstation.com/a.jpg", 100) is null
            && PlayStationOfferParsing.SafeImage("https://user@image.api.playstation.com/a.jpg", 100) is null,
            "Solo se aceptan imágenes del servicio de PlayStation por HTTPS");
        var uri = PlayStationOfferParsing.RequestUri("https://web.np.playstation.com/api/graphql/v1/op", "es-ES", 200, 100, PlayStationOfferParsing.QueryHashes[0]);
        var query = uri.Query;
        Check(query.Contains("operationName=categoryGridRetrieve", StringComparison.Ordinal) && Uri.UnescapeDataString(query).Contains("\"offset\":200", StringComparison.Ordinal)
            && Uri.UnescapeDataString(query).Contains(PlayStationOfferParsing.DealsCategory, StringComparison.Ordinal) && Uri.UnescapeDataString(query).Contains(PlayStationOfferParsing.QueryHashes[0], StringComparison.Ordinal),
            "La petición lleva la categoría de ofertas, la página pedida y el hash de la consulta");
        Check(PlayStationOfferParsing.ResolveLocale("ES") == "es-ES" && PlayStationOfferParsing.ResolveLocale("ZZ") is null, "Cada país tiene su idioma de tienda");

        var requests = new List<(string Uri, bool Headers)>();
        var staleFirstHash = false;
        var allStale = false;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var address = request.RequestUri!.AbsoluteUri;
            requests.Add((address, request.Headers.Contains("x-apollo-operation-name") && request.Headers.TryGetValues("x-psn-store-locale-override", out var locale) && locale.Single() == "es-ES"));
            var stale = allStale || staleFirstHash && address.Contains(PlayStationOfferParsing.QueryHashes[0], StringComparison.Ordinal);
            if (stale) return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"message\":\"Query not whitelisted\"}") };
            var offset = int.Parse(Uri.UnescapeDataString(address).Split("\"offset\":")[1].Split('}')[0]);
            var products = Enumerable.Range(0, 100).Select(index => PlayStationProduct($"EP1-PPSA1_00-G{offset + index}", $"Juego {offset + index}", "FULL_GAME", "20,00 €", "10,00 €", "-50 %")).ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PlayStationPage(10000, products), Encoding.UTF8, "application/json") };
        }));
        using var provider = new PlayStationStoreOffersProvider(http);
        var stores = new HashSet<string>(["playstation"], StringComparer.OrdinalIgnoreCase);
        var result = await provider.FetchAsync(new GameOffersRequest("ES", stores, null, PageLimit: 2));
        Check(result is { State: OfferProviderState.Ready, IsComplete: true } && result.Offers.Count == 200 && requests.Count == 2 && requests.All(item => item.Headers)
            && Uri.UnescapeDataString(requests[1].Uri).Contains("\"offset\":100", StringComparison.Ordinal),
            "El proveedor lee las páginas de cien ofertas que se le piden con las cabeceras del servicio");
        requests.Clear();
        var capped = await provider.FetchAsync(new GameOffersRequest("ES", stores, null, PageLimit: 30));
        Check(capped.Offers.Count == 300 && requests.Count == 3, "Aunque la categoría tenga miles de elementos, solo se leen las primeras trescientas ofertas");
        requests.Clear();
        staleFirstHash = true;
        var fallback = await provider.FetchAsync(new GameOffersRequest("ES", stores, null, PageLimit: 1));
        Check(fallback.Offers.Count == 100 && requests.Count == 2 && requests[1].Uri.Contains(PlayStationOfferParsing.QueryHashes[1], StringComparison.Ordinal),
            "Si el servicio ya no acepta la primera consulta, se prueba con la siguiente");
        requests.Clear();
        allStale = true;
        var failed = false;
        try { await provider.FetchAsync(new GameOffersRequest("ES", stores, null, PageLimit: 1)); }
        catch (OfferApiException error) { failed = error.Failure == OfferApiFailure.Protocol && error.Message.Contains("PlayStation", StringComparison.Ordinal); }
        Check(failed && requests.Count == PlayStationOfferParsing.QueryHashes.Length, "Si ninguna consulta funciona, el fallo avisa de que la tienda ha cambiado (y se conserva la última copia)");
        requests.Clear();
        Check((await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["xbox"]), null))).State == OfferProviderState.Empty
            && (await provider.FetchAsync(new GameOffersRequest("ZZ", stores, null))).State == OfferProviderState.Empty && requests.Count == 0,
            "Con PlayStation desactivada o en un país sin catálogo no se pide nada");
        Check(OffersCatalogService.ScopeFor("PlayStationStore", "ES", stores) == "playstation-store:v1:ES", "PlayStation tiene su propio ámbito en la caché de ofertas");
    }
}
