using LauncherLess.Desktop.Services;
using System.Net;
using System.Net.Http;
using System.Text;

internal static partial class Program
{
    private static string SteamNewsFeed(int count) => """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0"><channel><title>Sample Game - News</title><link>https://store.steampowered.com/</link>
        """ + string.Concat(Enumerable.Range(1, count).Select(index => $$"""
          <item><title>Patch {{index}}.0 notes</title><link>https://store.steampowered.com/news/app/440/view/{{index}}</link>
            <description>&lt;img src="https://clan.fastly.steamstatic.com/images/{{index}}.jpg"&gt; Fixes for update {{index}}.</description>
            <pubDate>Mon, {{index:00}} Nov 2026 10:00:00 +0000</pubDate></item>
        """)) + "</channel></rss>";

    // The patch notes and news of a Steam game, without any window: the address that is asked for, what is read from the feed and how it is kept.
    private static async Task RunSteamGameNewsChecksAsync()
    {
        Check(SteamGameNewsService.FeedUrl(440, "spanish") == "https://store.steampowered.com/feeds/news/app/440/?l=spanish"
            && SteamGameNewsService.FeedUrl(440, "english").EndsWith("?l=english", StringComparison.Ordinal),
            "Las noticias de un juego se piden a su canal público de Steam en el idioma de la aplicación");
        Check(SteamGameNewsService.FeedUrl(10, "../evil?x=").EndsWith("?l=english", StringComparison.Ordinal),
            "Un idioma con caracteres raros no entra en la dirección");

        var requests = new List<Uri>();
        var feed = SteamNewsFeed(14);
        using var client = new HttpClient(new OfferFakeHandler((request, _) =>
        {
            lock (requests) requests.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed, Encoding.UTF8, "application/rss+xml") };
        }));
        using var service = new SteamGameNewsService(new NewsFeedService(client));
        var articles = await service.GetAsync(440, "english");
        Check(articles.Count == SteamGameNewsService.MaximumArticles && requests.Count == 1 && requests[0].AbsoluteUri.Contains("/feeds/news/app/440/", StringComparison.Ordinal),
            "Se leen como mucho diez artículos del canal del juego");
        Check(articles.Select(item => item.PublishedAtUtc).SequenceEqual(articles.Select(item => item.PublishedAtUtc).OrderByDescending(date => date)),
            "Los artículos van del más reciente al más antiguo");
        Check(articles[0].Title.StartsWith("Patch ", StringComparison.Ordinal) && articles[0].ArticleUrl.StartsWith("https://store.steampowered.com/news/app/440/", StringComparison.Ordinal)
            && articles[0].ImageUrl is { } picture && picture.StartsWith("https://clan.fastly.steamstatic.com/", StringComparison.Ordinal),
            "Cada artículo trae su título, su enlace y la imagen que lleva dentro");

        await service.GetAsync(440, "english");
        Check(requests.Count == 1, "Volver a abrir la página del mismo juego no vuelve a pedir el canal");
        await service.GetAsync(440, "spanish");
        Check(requests.Count == 2 && requests[1].Query.Contains("l=spanish", StringComparison.Ordinal), "Otro idioma sí se pide de nuevo");

        var calls = 0;
        using var emptyClient = new HttpClient(new OfferFakeHandler((_, _) =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SteamNewsFeed(2), Encoding.UTF8, "application/rss+xml") };
        }));
        using var flaky = new SteamGameNewsService(new NewsFeedService(emptyClient));
        var failed = await flaky.GetAsync(730, "english");
        var retried = await flaky.GetAsync(730, "english");
        Check(failed.Count == 0 && retried.Count == 2 && calls == 2, "Un fallo del canal no se guarda: la siguiente visita lo vuelve a pedir");

        using var garbageClient = new HttpClient(new OfferFakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not a feed", Encoding.UTF8, "text/html") }));
        using var garbage = new SteamGameNewsService(new NewsFeedService(garbageClient));
        Check((await garbage.GetAsync(570, "english")).Count == 0, "Una respuesta que no es un canal se queda en una lista vacía sin romper la página");

        var feedWithoutImages = """
            <?xml version="1.0" encoding="UTF-8"?>
            <rss version="2.0"><channel><title>Sample Game - News</title><link>https://store.steampowered.com/</link>
              <item><title>Store Update 2.5.0</title><link>https://store.steampowered.com/news/app/1808500/view/5011223344</link>
                <description>Notes without inline image.</description>
                <pubDate>Tue, 10 Nov 2026 10:00:00 +0000</pubDate></item>
              <item><title>Hotfix 2.4.1</title><link>https://store.steampowered.com/news/app/1808500/view/9999999999</link>
                <description>Matched by title fallback.</description>
                <pubDate>Thu, 05 Nov 2026 10:00:00 +0000</pubDate></item>
            </channel></rss>
            """;
        var partnerEventsJson = """
            {"success":1,"events":[
              {"gid":"5011223344","clan_steamid":"103582791471145455","event_name":"Store Update 2.5.0","jsondata":"{\"localized_capsule_image\":[\"abc123banner.png\",null,null,null,\"es_banner.jpg\"]}"},
              {"gid":"7777777777","clan_steamid":"103582791471145455","event_name":"Hotfix 2.4.1","jsondata":"{\"localized_capsule_image\":[\"../evil.jpg\",\"hotfix241.jpg\"]}"}
            ]}
            """;
        using var rssNoImgClient = new HttpClient(new OfferFakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feedWithoutImages, Encoding.UTF8, "application/rss+xml") }));
        using var eventsClient = new HttpClient(new OfferFakeHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(partnerEventsJson, Encoding.UTF8, "application/json") }));
        using var enrichedService = new SteamGameNewsService(new NewsFeedService(rssNoImgClient), eventsClient);
        var enriched = await enrichedService.GetAsync(1808500, "spanish");
        Check(enriched.Count == 2
            && enriched[0].ImageUrl == "https://clan.fastly.steamstatic.com/images/41624047/es_banner.jpg"
            && enriched[1].ImageUrl == "https://clan.fastly.steamstatic.com/images/41624047/hotfix241.jpg",
            "Las noticias sin imagen en el RSS recuperan el banner del evento oficial de Steam por GID o título");
    }
}
