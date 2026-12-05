namespace LaunchLess.Desktop.Services;

public enum NewsFeedGroup { Media, Esports, Official }

// A news source LaunchLess knows: where its feed is, what kind of source it is and which language of the application offers it.
// Site: the home page of the source, where its logo is looked for (a feed served by another site, as Google News, names it).
public sealed record NewsFeedSource(string Name, string Url, NewsFeedGroup Group, string Language, bool IsDefault = false, string? Site = null);

// The feeds Console suggests and follows from the start, by the language of the application. The sources that have a feed per
// country or language give the one of the language in use. A profile that has not chosen its own feeds follows the defaults.
public static class NewsFeedCatalog
{
    public const string PreferenceKey = "news.rss.feedUrls";
    public const string English = "en";
    public const string Spanish = "es";

    // Sheep Esports does not publish a feed of its own and turns away programs; its articles come through the search of Google News.
    private const string SheepEnglish = "https://news.google.com/rss/search?q=site:sheepesports.com&hl=en-GB&gl=GB&ceid=GB:en";
    private const string SheepSite = "https://www.sheepesports.com/";
    private const string SheepSpanish = "https://news.google.com/rss/search?q=site:sheepesports.com/es&hl=es&gl=ES&ceid=ES:es";

    private static readonly NewsFeedSource[] Sources =
    [
        new("PC Gamer", "https://www.pcgamer.com/rss/", NewsFeedGroup.Media, English, IsDefault: true),
        // IGN keeps a single English feed (its UK address leads to the same one) and a Spanish edition of its own
        new("IGN", "https://www.ign.com/rss/v2/articles/feed", NewsFeedGroup.Media, English, IsDefault: true),
        new("Rock Paper Shotgun", "https://www.rockpapershotgun.com/feed", NewsFeedGroup.Media, English),
        new("Sheep Esports", SheepEnglish, NewsFeedGroup.Esports, English, IsDefault: true, Site: SheepSite),
        new("Dexerto", "https://www.dexerto.com/feed/", NewsFeedGroup.Esports, English),
        new("PlayStation Blog", "https://blog.playstation.com/feed/", NewsFeedGroup.Official, English),
        new("Xbox Wire", "https://news.xbox.com/en-us/feed/", NewsFeedGroup.Official, English),
        new("Nintendo", "https://www.nintendo.com/en-gb/news.xml", NewsFeedGroup.Official, English),
        new("Steam", "https://store.steampowered.com/feeds/news/app/593110/", NewsFeedGroup.Official, English),

        new("HobbyConsolas", "https://www.hobbyconsolas.com/rss", NewsFeedGroup.Media, Spanish, IsDefault: true),
        new("Vandal", "https://vandal.elespanol.com/xml.cgi", NewsFeedGroup.Media, Spanish, IsDefault: true),
        new("IGN España", "https://es.ign.com/feed.xml", NewsFeedGroup.Media, Spanish),
        new("Sheep Esports", SheepSpanish, NewsFeedGroup.Esports, Spanish, IsDefault: true, Site: SheepSite),
        new("Movistar eSports", "https://movistaresports.com/feed/", NewsFeedGroup.Esports, Spanish),
        new("PlayStation Blog", "https://blog.es.playstation.com/feed/", NewsFeedGroup.Official, Spanish),
        new("Xbox Wire", "https://news.xbox.com/es-latam/feed/", NewsFeedGroup.Official, Spanish),
        new("Nintendo", "https://www.nintendo.com/es-es/news.xml", NewsFeedGroup.Official, Spanish),
        new("Steam", "https://store.steampowered.com/feeds/news/app/593110/?l=spanish", NewsFeedGroup.Official, Spanish)
    ];

    private static volatile IReadOnlyList<NewsFeedSource> _pluginSources = [];

    public static IReadOnlyList<NewsFeedSource> All => _pluginSources.Count == 0
        ? Sources
        : [.. Sources, .. _pluginSources];

    internal static void SetPluginSources(IReadOnlyList<NewsFeedSource> sources)
    {
        var builtInUrls = Sources.Select(s => s.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pluginSources = sources
            .Where(s => !builtInUrls.Contains(s.Url))
            .DistinctBy(s => s.Url, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // "en-US" and "es-ES" (the codes of the application) to the language of the sources.
    public static string LanguageOf(string? code) =>
        code?.StartsWith("es", StringComparison.OrdinalIgnoreCase) == true ? Spanish : English;

    public static IReadOnlyList<NewsFeedSource> For(string? code)
    {
        var language = LanguageOf(code);
        return All.Where(source => source.Language == language).ToArray();
    }

    public static IReadOnlyList<string> DefaultUrls(string? code) =>
        For(code).Where(source => source.IsDefault).Select(source => source.Url).ToArray();

    public static NewsFeedSource? Find(string? url) =>
        string.IsNullOrWhiteSpace(url) ? null
            : All.FirstOrDefault(source => string.Equals(source.Url, url.Trim(), StringComparison.OrdinalIgnoreCase));

    // The home page of the site a feed belongs to: the one the catalog names, else the scheme and host of the feed itself.
    public static Uri? SiteOf(string? url)
    {
        if (Find(url)?.Site is { } site && Uri.TryCreate(site, UriKind.Absolute, out var known)) return known;
        return Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? new Uri(uri.GetLeftPart(UriPartial.Authority) + "/") : null;
    }

    // What a feed is called: its name in the catalog, else the site it comes from.
    public static string DisplayName(string? url)
    {
        if (Find(url) is { } known) return known.Name;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? (uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host)
            : url ?? "";
    }
}
