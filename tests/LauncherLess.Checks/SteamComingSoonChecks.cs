using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using System.Net;
using System.Net.Http;
using System.Text;

internal static partial class Program
{
    private static string SteamSoonRow(string href, string title, string released, string? price = null, string image = "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/1/capsule_231x87.jpg") =>
        $$"""
        <a href="{{href}}" class="search_result_row ds_collapse_flag"><div class="col search_capsule"><img src="{{image}}"></div>
          <div class="responsive_search_name_combined"><div class="col search_name ellipsis"><span class="title">{{title}}</span></div>
            <div class="col search_released responsive_secondrow">{{released}}</div>
            <div class="col search_price_discount_combined responsive_secondrow" {{(price is null ? "" : $"data-price-final=\"{price}\"")}}></div></div></a>
        """;

    private static string SteamSoonPage(params string[] rows) =>
        "<html><body><div id=\"search_result_container\"><div id=\"search_resultsRows\">" + string.Concat(rows) + "</div></div></body></html>";

    // The unreleased games of Steam, without any window: what is read from its search page, and how they behave as offers.
    private static async Task RunSteamComingSoonChecksAsync()
    {
        var page = SteamSoonPage(
            SteamSoonRow("https://store.steampowered.com/app/1000/Alpha_Game/?snr=1", "Alpha Game", "27 Nov, 2099"),
            SteamSoonRow("https://store.steampowered.com/app/2000/Beta_Game/", "Beta &amp; Co", "Q4 2099"),
            SteamSoonRow("https://store.steampowered.com/app/3000/Gamma/", "Gamma", "Coming soon"),
            SteamSoonRow("https://store.steampowered.com/bundle/4000/Bundle/", "A bundle", "Dec 2099"),
            SteamSoonRow("https://store.steampowered.com/app/5000/Out_already/", "Out already", "1 Jan, 2020", price: "1999"),
            SteamSoonRow("https://evil.example/app/6000/Nope/", "Elsewhere", "1 Jan, 2099"),
            SteamSoonRow("https://store.steampowered.com/app/1000/Alpha_Game/", "Alpha Game again", "27 Nov, 2099"));
        var offers = SteamComingSoonOffersProvider.ParsePage(Encoding.UTF8.GetBytes(page), "ES");
        Check(offers.Select(offer => offer.OfferId).SequenceEqual(["app:1000", "app:2000", "app:3000"]),
            "Se leen los juegos sueltos de Steam y no se leen lotes, juegos ya a la venta, enlaces de fuera de Steam ni repetidos");
        var alpha = offers[0];
        Check(alpha.IsComingSoon && alpha.Provider == "SteamComingSoon" && alpha.Store == "Steam" && alpha.CurrentPrice is null && alpha.ReleaseDate is { Year: 2099, Month: 11, Day: 27 }
            && alpha.Url == "https://store.steampowered.com/app/1000/" && alpha.HeroImageUrl!.EndsWith("/apps/1000/library_hero.jpg", StringComparison.Ordinal) && alpha.SteamAppId == "1000",
            "Un juego con día de salida lo guarda como fecha de salida, sin precio, con su página de Steam y el fondo que Steam guarda de todo juego");
        Check(offers[1].Title == "Beta & Co" && offers[1].ReleaseDate is null && offers[1].Conditions == "Q4 2099" && offers[1].ReleaseLabel == "Q4 2099"
            && offers[2].Conditions is null && offers[2].ReleaseDate is null && offers[2].ReleaseLabel == LocalizationService.Translate("Próximamente"),
            "Sin día exacto se conservan las palabras de Steam (\"Q4 2099\") y \"Coming soon\" se muestra como Próximamente");

        // the shelf keeps Steam's order (the most wished-for first), not the alphabetical one the catalog gives its offers
        Check(offers.Select(offer => offer.ListRank).SequenceEqual([0, 1, 2]), "Cada juego guarda su posición en la lista de Steam");
        var shelfService = new ControllerStoreCatalogService(new OfferEditorialSelector(OfferPopularityCatalog.LoadBuiltIn()));
        var shelfItems = offers.Reverse().Select(offer => new ControllerStoreItem(offer, offer.StableKey, offer.StableKey, false, null, ControllerSupport.Unknown, null)).ToArray();
        var shelf = shelfService.Create(shelfItems, null, false, false, "fixture", DateTimeOffset.UtcNow);
        Check(shelf.ComingSoon.Select(item => item.Offer.OfferId).SequenceEqual(["app:1000", "app:2000", "app:3000"]) && shelf.All.Count == 0,
            "El estante Próximamente enseña los juegos en el orden de Steam, aunque el catálogo los entregue de otra forma, y no los mezcla con las ofertas");

        var now = DateTimeOffset.UtcNow;
        Check(offers.All(offer => offer.GetPromotionState(now) == OfferPromotionState.Upcoming && offer.IsUpcoming && offer.ShortKindLabel == LocalizationService.Translate("PRÓXIMAMENTE")),
            "Los juegos próximos cuentan como lo que aún no ha empezado");
        Check(alpha.GetPromotionState(new DateTimeOffset(2099, 11, 27, 12, 0, 0, TimeSpan.Zero)) == OfferPromotionState.Ended
            && alpha.GetPromotionState(new DateTimeOffset(2099, 11, 26, 12, 0, 0, TimeSpan.Zero)) == OfferPromotionState.Upcoming,
            "Al llegar su día de salida el juego deja de ser un próximo lanzamiento");
        Check(alpha.CardPriceLabel == alpha.ReleaseLabel && !string.IsNullOrEmpty(alpha.ReleaseLabel) && !alpha.IsDiscount,
            "La tarjeta enseña la fecha de salida en vez de un precio");

        Check(SteamComingSoonOffersProvider.TryParseReleaseDate("5 Mar, 2027", out var day) && day.Month == 3 && day.Day == 5
            && SteamComingSoonOffersProvider.TryParseReleaseDate("Mar 5, 2027", out var american) && american == day
            && !SteamComingSoonOffersProvider.TryParseReleaseDate("Q1 2027", out _) && !SteamComingSoonOffersProvider.TryParseReleaseDate("2027", out _)
            && !SteamComingSoonOffersProvider.TryParseReleaseDate("Mar 2027", out _) && !SteamComingSoonOffersProvider.TryParseReleaseDate("", out _),
            "Solo se lee como fecha un día completo, no un mes, un trimestre ni un año");

        // the pictures Steam lists for each game (as its store service answers, trimmed from a real answer)
        const string assetsJson = """
            {"response":{"store_items":[
              {"appid":1000,"name":"Alpha Game","assets":{"asset_url_format":"steam/apps/1000/${FILENAME}?t=1793627236",
                "main_capsule":"aaa/capsule_616x353.jpg","main_capsule_2x":"aaa/capsule_616x353_2x.jpg","library_capsule":"bbb/library_capsule.jpg","library_hero":"ccc/library_hero.jpg"}},
              {"appid":2000,"name":"Beta","assets":{"asset_url_format":"steam/apps/2000/${FILENAME}","main_capsule":"ddd/capsule_616x353.jpg"}},
              {"appid":3000,"name":"Gamma"},
              {"appid":9999,"name":"Not asked","assets":{"asset_url_format":"steam/apps/9999/${FILENAME}","library_hero":"zzz/library_hero.jpg"}}
            ]}}
            """;
        var withArt = SteamComingSoonOffersProvider.ApplyArtwork(offers, Encoding.UTF8.GetBytes(assetsJson));
        Check(withArt[0].ImageUrl == "https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/1000/aaa/capsule_616x353_2x.jpg?t=1793627236"
            && withArt[0].CoverImageUrl!.Contains("/apps/1000/bbb/library_capsule.jpg", StringComparison.Ordinal)
            && withArt[0].HeroImageUrl!.Contains("/apps/1000/ccc/library_hero.jpg", StringComparison.Ordinal),
            "Cada juego recibe el cartel ancho, la carátula vertical y el fondo que Steam lista para él");
        Check(withArt[1].ImageUrl!.EndsWith("/apps/2000/ddd/capsule_616x353.jpg", StringComparison.Ordinal) && withArt[1].CoverImageUrl is null
            && withArt[1].HeroImageUrl == offers[1].HeroImageUrl && withArt[2] == offers[2],
            "Lo que Steam no lista se queda como estaba y el cartel ancho normal sirve si no hay el doble");
        Check(SteamComingSoonOffersProvider.ApplyArtwork(offers, Encoding.UTF8.GetBytes("{\"response\":{}}")).SequenceEqual(offers),
            "Una respuesta sin lista de juegos no cambia las imágenes");
        var hostile = SteamComingSoonOffersProvider.ApplyArtwork(offers.Take(1).ToArray(), Encoding.UTF8.GetBytes(
            "{\"response\":{\"store_items\":[{\"appid\":1000,\"assets\":{\"asset_url_format\":\"steam/apps/1000/${FILENAME}\",\"main_capsule_2x\":\"../../x.jpg\"}}]}}"));
        Check(hostile[0].ImageUrl == offers[0].ImageUrl && hostile[0].CoverImageUrl is null,
            "Una ruta de imagen que sale de la carpeta de Steam se ignora");

        var requests = new List<Uri>();
        using var client = new HttpClient(new OfferFakeHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return request.RequestUri!.Host == "api.steampowered.com"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(assetsJson, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "text/html") };
        }));
        using var provider = new SteamComingSoonOffersProvider(client);
        var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null));
        var search = requests.First(request => request.Host == "store.steampowered.com");
        Check(batch.IsComplete && batch.State == OfferProviderState.Ready && batch.Offers.Count == 3 && requests.Count == 2
            && search.Query.Contains("filter=popularcomingsoon", StringComparison.Ordinal) && search.Query.Contains("category1=998", StringComparison.Ordinal)
            && search.Query.Contains("cc=es", StringComparison.Ordinal),
            "Se pide a Steam la lista de los más esperados que aún no han salido, solo juegos, en el país elegido");
        var assetsRequest = requests.Single(request => request.Host == "api.steampowered.com");
        var assetsInput = Uri.UnescapeDataString(assetsRequest.Query);
        Check(assetsRequest.AbsolutePath == "/IStoreBrowseService/GetItems/v1/" && assetsInput.Contains("\"appid\":1000", StringComparison.Ordinal)
            && assetsInput.Contains("\"appid\":3000", StringComparison.Ordinal) && assetsInput.Contains("\"include_assets\":true", StringComparison.Ordinal)
            && batch.Offers[0].CoverImageUrl is not null && batch.Offers[0].ImageUrl!.Contains("capsule_616x353_2x", StringComparison.Ordinal),
            "Las imágenes de toda la lista se piden en una sola consulta al servicio de la tienda y llegan a las ofertas");
        var off = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["gog"]), null));
        Check(off.State == OfferProviderState.Empty && requests.Count == 2, "Con Steam desactivada no se pide nada");

        // the pictures are an extra: when the store service fails the list is still the list
        using var noArt = new SteamComingSoonOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
            request.RequestUri!.Host == "api.steampowered.com"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not json</html>", Encoding.UTF8, "text/html") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "text/html") })));
        var plain = await noArt.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null));
        Check(plain.State == OfferProviderState.Ready && plain.Offers.Count == 3 && plain.Offers[0].CoverImageUrl is null
            && plain.Offers[0].HeroImageUrl!.EndsWith("/apps/1000/library_hero.jpg", StringComparison.Ordinal),
            "Si falla la consulta de imágenes la lista sigue completa, con la miniatura y el fondo de siempre");

        // where the art is looked for
        Check(OfferArtworkResolver.GetCoverSources(withArt[0])[0] == withArt[0].CoverImageUrl
            && !OfferArtworkResolver.GetCoverSources(withArt[0]).Any(source => source.EndsWith("library_600x900.jpg", StringComparison.Ordinal)),
            "La carátula de un juego próximo es la que lista Steam, sin adivinar una que aún no existe");
        var heroes = OfferArtworkResolver.GetHeroSources(withArt[0]);
        Check(heroes.Count >= 2 && heroes[0].EndsWith("/apps/1000/library_hero.jpg", StringComparison.Ordinal) && heroes.Contains(withArt[0].HeroImageUrl!),
            "El fondo de un juego próximo es el de la biblioteca de Steam, y el que lista Steam si ese falta");

        using var broken = new SteamComingSoonOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>no results</html>", Encoding.UTF8, "text/html") })));
        var failed = false;
        try { await broken.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null)); }
        catch (OfferApiException) { failed = true; }
        Check(failed, "Una página que no es la de resultados es un fallo del proveedor, no una lista vacía");

        Check(OffersCatalogService.ScopeFor("SteamComingSoon", "ES", new HashSet<string>(["steam"])) == "steam-coming-soon:v2:ES",
            "La caché de los próximos lanzamientos tiene su propio ámbito");
    }
}
