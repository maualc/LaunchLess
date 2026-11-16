using LauncherLess.Desktop.Models.Offers;
using HtmlAgilityPack;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace LauncherLess.Desktop.Services.Offers;

/// <summary>
/// The games Steam lists as coming soon: its public search results with the "popular coming soon" filter, in Steam's own order
/// (the most wished-for first). They have no price, only a release date when Steam gives an exact one.
/// </summary>
public sealed class SteamComingSoonOffersProvider : IGameOffersProvider, IDisposable
{
    private const string SearchUrl = "https://store.steampowered.com/search/";
    private const int PageSize = 60;
    private static readonly string[] DateFormats = ["d MMM, yyyy", "dd MMM, yyyy", "MMM d, yyyy", "d MMM yyyy", "MMM dd, yyyy"];
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SteamComingSoonOffersProvider(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? OfferHttp.CreateClient(ProductIdentity.UserAgent("offers"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
    }

    public string Provider => "SteamComingSoon";

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.StoreIds.Contains("steam"))
            return new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "Steam está desactivada.");

        var country = IsThereAnyDealOffersProvider.NormalizeCountry(request.CountryCode);
        // the dates are read in English whatever the language of the app, so the page is asked for in English too
        var uri = OfferHttp.WithQuery(SearchUrl,
        [
            new("filter", "popularcomingsoon"),
            new("category1", "998"),
            new("cc", country.ToLowerInvariant()),
            new("l", "english"),
            new("count", PageSize.ToString(CultureInfo.InvariantCulture)),
            new("start", "0")
        ]);
        var (_, body) = await OfferHttp.GetBytesAsync(_http, uri, null, cancellationToken).ConfigureAwait(false);
        var offers = ParsePage(body, country);
        return new OfferProviderBatch(Provider, offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready, true, offers,
            DateTimeOffset.UtcNow, $"{offers.Count} juegos de Steam próximos a salir.");
    }

    public static IReadOnlyList<GameOffer> ParsePage(byte[] body, string countryCode)
    {
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var document = new HtmlDocument { OptionFixNestedTags = true, OptionAutoCloseOnEnd = true };
        document.LoadHtml(Encoding.UTF8.GetString(body));
        var container = document.DocumentNode.SelectSingleNode("//*[@id='search_result_container']")
            ?? throw new OfferApiException(OfferApiFailure.Protocol, "Steam devolvió una página que no contiene resultados de juegos próximos.");
        var rows = container.SelectNodes(".//*[contains(concat(' ',normalize-space(@class),' '),' search_result_row ')]")?.Cast<HtmlNode>().ToArray() ?? [];
        var observedAt = DateTimeOffset.UtcNow;
        var offers = new List<GameOffer>();
        foreach (var row in rows)
            if (TryParseRow(row, country, observedAt, out var offer)) offers.Add(offer);
        return offers.GroupBy(offer => offer.StableKey, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
    }

    // "27 Nov, 2026" is an exact day; "Nov 2026", "Q4 2026", "2027" or "Coming soon" are not, and stay as Steam's own words.
    public static bool TryParseReleaseDate(string? text, out DateTimeOffset date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!DateTime.TryParseExact(text.Trim(), DateFormats, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out var day)) return false;
        date = new DateTimeOffset(DateTime.SpecifyKind(day.Date, DateTimeKind.Utc));
        return true;
    }

    private static bool TryParseRow(HtmlNode row, string country, DateTimeOffset observedAt, out GameOffer offer)
    {
        offer = null!;
        var link = row.Name.Equals("a", StringComparison.OrdinalIgnoreCase) ? row : row.SelectSingleNode(".//a[@href]");
        if (link is null || !Uri.TryCreate(new Uri("https://store.steampowered.com/"), link.GetAttributeValue("href", ""), out var url)
            || !OfferUrlPolicy.IsTrustedOfferUrl(url)) return false;
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // only a single game (an app) is a game coming soon; bundles and packages are not
        if (segments.Length < 2 || !segments[0].Equals("app", StringComparison.OrdinalIgnoreCase) || !segments[1].All(char.IsAsciiDigit)) return false;
        var appId = segments[1];

        var title = ReadText(row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' search_name ')]//*[contains(concat(' ',normalize-space(@class),' '),' title ')]"));
        if (string.IsNullOrWhiteSpace(title)) title = link.GetAttributeValue("aria-label", null)?.Trim();
        if (string.IsNullOrWhiteSpace(title)) return false;

        var released = ReadText(row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' search_released ')]"));
        DateTimeOffset? releaseDate = TryParseReleaseDate(released, out var date) ? date : null;
        // a row that already carries a price is out already
        if (row.SelectSingleNode(".//*[@data-price-final]") is { } priced
            && long.TryParse(priced.GetAttributeValue("data-price-final", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var minor) && minor > 0) return false;

        var imageNode = row.SelectSingleNode(".//*[contains(concat(' ',normalize-space(@class),' '),' search_capsule ')]//img");
        var imageValue = imageNode?.GetAttributeValue("src", null) ?? imageNode?.GetAttributeValue("data-src", null);
        var image = Uri.TryCreate(imageValue, UriKind.Absolute, out var candidate) && OfferUrlPolicy.IsTrustedOfferImageUrl(candidate) ? candidate.AbsoluteUri : null;
        offer = new GameOffer(
            Provider: "SteamComingSoon",
            OfferId: "app:" + appId,
            Title: title,
            Kind: GameOfferKind.Discount,
            ProductKind: OfferProductKind.Game,
            Store: "Steam",
            CountryCode: country,
            CurrentPrice: null,
            OriginalPrice: null,
            DiscountPercent: null,
            Url: $"https://store.steampowered.com/app/{appId}/",
            ImageUrl: image,
            StartsAtUtc: null,
            EndsAtUtc: null,
            // Steam's own words when there is no exact day ("Q4 2026"); the day itself goes in ReleaseDate
            Conditions: releaseDate is null && !string.IsNullOrWhiteSpace(released) && !released.Equals("Coming soon", StringComparison.OrdinalIgnoreCase)
                && !released.Equals("To be announced", StringComparison.OrdinalIgnoreCase) ? released : null,
            CanonicalGameId: null,
            SourceName: "Steam Store",
            SourceUrl: "https://store.steampowered.com/explore/upcoming/",
            ObservedAtUtc: observedAt,
            AccessType: OfferAccessType.Unknown,
            ActivationPlatform: "Steam",
            ReleaseDate: releaseDate,
            StoreProductType: "app",
            StoreProductId: appId,
            PromotionMode: OfferPromotionMode.ComingSoon,
            HeroImageUrl: $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/header.jpg");
        return true;
    }

    private static string? ReadText(HtmlNode? node) => node is null ? null : HtmlEntity.DeEntitize(node.InnerText).Replace(' ', ' ').Trim();

    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
