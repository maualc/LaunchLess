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
            && alpha.Url == "https://store.steampowered.com/app/1000/" && alpha.HeroImageUrl!.EndsWith("/apps/1000/header.jpg", StringComparison.Ordinal),
            "Un juego con día de salida lo guarda como fecha de salida, sin precio, con su página de Steam y su cabecera");
        Check(offers[1].Title == "Beta & Co" && offers[1].ReleaseDate is null && offers[1].Conditions == "Q4 2099" && offers[1].ReleaseLabel == "Q4 2099"
            && offers[2].Conditions is null && offers[2].ReleaseDate is null && offers[2].ReleaseLabel == LocalizationService.Translate("Próximamente"),
            "Sin día exacto se conservan las palabras de Steam (\"Q4 2099\") y \"Coming soon\" se muestra como Próximamente");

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

        var requests = new List<Uri>();
        using var client = new HttpClient(new OfferFakeHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page, Encoding.UTF8, "text/html") };
        }));
        using var provider = new SteamComingSoonOffersProvider(client);
        var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null));
        Check(batch.IsComplete && batch.State == OfferProviderState.Ready && batch.Offers.Count == 3 && requests.Count == 1
            && requests[0].Query.Contains("filter=popularcomingsoon", StringComparison.Ordinal) && requests[0].Query.Contains("category1=998", StringComparison.Ordinal)
            && requests[0].Query.Contains("cc=es", StringComparison.Ordinal),
            "Se pide a Steam la lista de los más esperados que aún no han salido, solo juegos, en el país elegido");
        var off = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["gog"]), null));
        Check(off.State == OfferProviderState.Empty && requests.Count == 1, "Con Steam desactivada no se pide nada");

        using var broken = new SteamComingSoonOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>no results</html>", Encoding.UTF8, "text/html") })));
        var failed = false;
        try { await broken.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null)); }
        catch (OfferApiException) { failed = true; }
        Check(failed, "Una página que no es la de resultados es un fallo del proveedor, no una lista vacía");

        Check(OffersCatalogService.ScopeFor("SteamComingSoon", "ES", new HashSet<string>(["steam"])) == "steam-coming-soon:v1:ES",
            "La caché de los próximos lanzamientos tiene su propio ámbito");
    }
}
