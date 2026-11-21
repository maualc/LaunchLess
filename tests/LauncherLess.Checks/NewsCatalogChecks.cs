using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Text;

internal static partial class Program
{
    // The catalog of news sources by language, and what the feed reader does with the feeds of those sources.
    private static void RunNewsCatalogChecks()
    {
        var english = NewsFeedCatalog.For("en-US");
        var spanish = NewsFeedCatalog.For("es-ES");
        Check(NewsFeedCatalog.LanguageOf("es-ES") == "es" && NewsFeedCatalog.LanguageOf("en-US") == "en" && NewsFeedCatalog.LanguageOf(null) == "en",
            "El idioma de las fuentes sale del idioma de la aplicación");
        Check(NewsFeedCatalog.All.All(source => NewsFeedService.TryValidateFeedUrl(source.Url, out var uri) && uri.Scheme == Uri.UriSchemeHttps),
            "Todas las fuentes del catálogo tienen una dirección HTTPS válida");
        Check(NewsFeedCatalog.All.Select(source => source.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count() == NewsFeedCatalog.All.Count,
            "Ninguna dirección se repite en el catálogo");
        Check(!NewsFeedCatalog.All.Any(source => source.Name.Contains("PCGamesN", StringComparison.OrdinalIgnoreCase)
            || source.Url.Contains("pcgamesn", StringComparison.OrdinalIgnoreCase)), "PCGamesN ya no está entre las fuentes");

        string[] Names(IEnumerable<NewsFeedSource> sources) => sources.Select(source => source.Name).ToArray();
        Check(Names(english).Contains("IGN") && Names(english).Contains("Dexerto") && Names(english).Contains("Rock Paper Shotgun") && !NewsFeedCatalog.DefaultUrls("en-US").Contains("https://www.rockpapershotgun.com/feed") && Names(english).Contains("Sheep Esports")
            && !Names(english).Contains("Movistar eSports") && !Names(english).Contains("HobbyConsolas") && !Names(english).Contains("Vandal") && !Names(english).Contains("IGN España"),
            "En inglés están IGN, Sheep Esports, Dexerto y Rock Paper Shotgun (sugerida, no seguida de fábrica), y no las fuentes en castellano");
        Check(Names(spanish).Contains("IGN España") && Names(spanish).Contains("HobbyConsolas") && Names(spanish).Contains("Vandal")
            && Names(spanish).Contains("Sheep Esports") && Names(spanish).Contains("Movistar eSports") && !Names(spanish).Contains("Dexerto") && !Names(spanish).Contains("PC Gamer"),
            "En castellano están IGN España, HobbyConsolas, Vandal, Sheep Esports y Movistar eSports, y no Dexerto");
        foreach (var language in new[] { english, spanish })
            Check(new[] { "PlayStation Blog", "Xbox Wire", "Nintendo", "Steam" }.All(name => language.Any(source => source.Name == name && source.Group == NewsFeedGroup.Official)),
                "Cada idioma ofrece las fuentes oficiales: PlayStation Blog, Xbox Wire, Nintendo y Steam");
        Check(english.Single(source => source.Name == "Sheep Esports").Url.Contains("hl=en-GB", StringComparison.Ordinal)
            && spanish.Single(source => source.Name == "Sheep Esports").Url.Contains("hl=es", StringComparison.Ordinal),
            "Sheep Esports se sigue en su edición británica o española según el idioma");
        Check(Names(NewsFeedCatalog.DefaultUrls("en-US").Select(url => NewsFeedCatalog.Find(url)!)).SequenceEqual(["PC Gamer", "IGN", "Sheep Esports"]),
            "De fábrica, en inglés: PC Gamer, IGN y Sheep Esports");
        Check(Names(NewsFeedCatalog.DefaultUrls("es-ES").Select(url => NewsFeedCatalog.Find(url)!)).SequenceEqual(["HobbyConsolas", "Vandal", "Sheep Esports"]),
            "De fábrica, en castellano: HobbyConsolas, Vandal y Sheep Esports");
        Check(NewsFeedCatalog.DefaultUrls("en-US").Concat(NewsFeedCatalog.DefaultUrls("es-ES")).Count() <= NewsFeedService.MaximumFeeds * 2
            && NewsFeedService.ParseFeedUrls(string.Join('\n', NewsFeedCatalog.For("es-ES").Select(source => source.Url))).Count == spanish.Count,
            "Todas las fuentes de un idioma caben en el límite de fuentes");
        Check(NewsFeedCatalog.DisplayName("https://www.ign.com/rss/v2/articles/feed") == "IGN" && NewsFeedCatalog.DisplayName("https://www.example.org/feed") == "example.org",
            "Una fuente se llama como el catálogo, y las demás como su sitio");

        // the rows of Console follow the feed an article came from
        Check(NewsFeedService.Normalize(" https://www.pcgamer.com/rss/ ") == "https://www.pcgamer.com/rss/", "La dirección de una fuente se normaliza para reconocer sus artículos");

        var rss = """
            <rss version="2.0"><channel><title>"site:sheepesports.com" - Google News</title>
              <item><title>Lec finals set - Sheep Esports</title><link>https://news.google.com/rss/articles/abc</link>
                <description><![CDATA[<a href="https://news.google.com/rss/articles/abc">Lec finals set - Sheep Esports</a>&nbsp;&nbsp;<font color="#6f6f6f">Sheep Esports</font>]]></description>
                <pubDate>Thu, 12 Nov 2026 15:00:00 GMT</pubDate></item>
              <item><title>Un titular normal</title><link>https://news.example/b</link><description>Su resumen propio, que no repite el titular.</description>
                <pubDate>vie, 13 nov 2026 08:00:00 +0100</pubDate></item>
            </channel></rss>
            """;
        var sheep = english.Single(source => source.Name == "Sheep Esports").Url;
        var articles = NewsFeedService.ParseFeed(rss, "fallback", new Uri(sheep));
        Check(articles[0].FeedTitle == "Sheep Esports" && articles[0].Title == "Lec finals set" && articles[0].Summary.Length == 0,
            "Una fuente del catálogo toma su nombre, quita su nombre del titular y no repite el titular en el resumen");
        Check(articles[0].FeedUrl == new Uri(sheep).AbsoluteUri && articles[1].FeedUrl == articles[0].FeedUrl, "Cada artículo recuerda de qué fuente viene");
        Check(articles[1].PublishedAtUtc == DateTimeOffset.Parse("2026-11-13T07:00:00Z") && articles[1].Summary.StartsWith("Su resumen", StringComparison.Ordinal),
            "Las fechas escritas en castellano se entienden y un resumen propio se conserva");
        Check(NewsFeedService.TrimSourceSuffix("Headline | IGN", "IGN") == "Headline" && NewsFeedService.TrimSourceSuffix("IGN", "IGN") == "IGN"
            && NewsFeedService.TrimSourceSuffix("Headline about IGN", "IGN") == "Headline about IGN", "Solo se quita el nombre de la fuente al final del titular");

        var utf8 = Encoding.UTF8.GetBytes("<rss><channel><title>Ñandú</title></channel></rss>");
        var latin = Encoding.Latin1.GetBytes("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><rss><channel><title>Ñandú</title></channel></rss>");
        Check(NewsFeedService.DecodeFeed(latin, latin.Length, "ISO-8859-1").Contains("Ñandú", StringComparison.Ordinal)
            && NewsFeedService.DecodeFeed(latin, latin.Length, null).Contains("Ñandú", StringComparison.Ordinal)
            && NewsFeedService.DecodeFeed(utf8, utf8.Length, "utf-8").Contains("Ñandú", StringComparison.Ordinal),
            "El texto de una fuente se lee con la codificación que declara (cabecera o declaración XML)");
        var windows = Encoding.GetEncoding("windows-1252").GetBytes("<rss><channel><title>Pokémon “nuevo”</title></channel></rss>");
        Check(NewsFeedService.DecodeFeed(windows, windows.Length, "windows-1252").Contains("“nuevo”", StringComparison.Ordinal), "También se leen las fuentes en windows-1252");
    }

    // Reads every feed of the catalog from the network and checks it gives articles that read well.
    private static async Task RunNewsFeedsLiveChecksAsync()
    {
        using var service = new NewsFeedService();
        using var finder = new NewsArticlePictureFinder();
        foreach (var source in NewsFeedCatalog.All)
        {
            var articles = await service.RefreshAsync([source.Url]);
            // the articles that come without a picture ask their own page for one
            var without = articles.Where(article => article.ImageUrl is null).ToArray();
            var recovered = (await Task.WhenAll(without.Select(article => finder.FindAsync(article.ArticleUrl, CancellationToken.None)))).Count(picture => picture is not null);
            Console.WriteLine($"{source.Language} {source.Name,-18} {articles.Count,3} artículos · con imagen {articles.Count(article => article.ImageUrl is not null),3} · en su página {recovered,2} de {without.Length,2} · con fecha {articles.Count(article => article.PublishedAtUtc.HasValue),3} · {articles.FirstOrDefault()?.Title}");
            Check(articles.Count >= 3, $"{source.Name} ({source.Language}) devuelve artículos");
            Check(articles.All(article => article.FeedTitle == source.Name && article.FeedUrl == new Uri(source.Url).AbsoluteUri), $"{source.Name} marca sus artículos con su nombre y su dirección");
            Check(articles.All(article => !article.Title.Contains('�') && !article.Title.Contains("Ã") && !article.Title.Contains("Â")), $"{source.Name} se lee sin caracteres rotos");
            Check(articles.Count(article => article.PublishedAtUtc.HasValue) >= articles.Count * 3 / 4, $"{source.Name} da fecha a sus artículos");
        }
    }
}
