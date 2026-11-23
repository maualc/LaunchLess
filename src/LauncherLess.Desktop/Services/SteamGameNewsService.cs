using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

// The patch notes and news a Steam game publishes on its own page (Steam serves them as one public feed per game). They are
// read when the game's page is opened and kept for a while in memory, so going back and forth between games does not ask again.
public sealed class SteamGameNewsService : IDisposable
{
    public const int MaximumArticles = 10;
    private const int MaximumEventPayloadBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan EventsTimeout = TimeSpan.FromSeconds(6);
    private static readonly Regex LanguageName = new("^[a-z]{2,20}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EventGidPattern = new("/view/(\\d{6,25})(?:/|\\?|$)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SafeImageFilePattern = new("^[A-Za-z0-9._-]{4,128}\\.(?:jpe?g|png|webp|gif)$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly NewsFeedService _feeds;
    private readonly bool _ownsFeeds;
    private readonly HttpClient? _eventsClient;
    private readonly bool _ownsEventsClient;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<NewsArticle> Articles)> _kept = new(StringComparer.Ordinal);

    public SteamGameNewsService(NewsFeedService? feeds = null, HttpClient? eventsClient = null)
    {
        _ownsFeeds = feeds is null;
        _feeds = feeds ?? new NewsFeedService();
        if (eventsClient is not null)
        {
            _eventsClient = eventsClient;
            _ownsEventsClient = false;
        }
        else if (_ownsFeeds)
        {
            _eventsClient = NewsHttp.CreateSafeClient("LauncherLess/1.0 (+SteamNews)");
            _ownsEventsClient = true;
        }
    }

    public static string FeedUrl(uint appId, string steamLanguage) =>
        $"https://store.steampowered.com/feeds/news/app/{appId}/?l={(LanguageName.IsMatch(steamLanguage) ? steamLanguage : "english")}";

    public static string PartnerEventsUrl(uint appId, string steamLanguage) =>
        $"https://store.steampowered.com/events/ajaxgetpartnereventspageable/?clan_accountid=0&appid={appId}&offset=0&count={MaximumArticles}&l={(LanguageName.IsMatch(steamLanguage) ? steamLanguage : "english")}&origin=https%3A%2F%2Fstore.steampowered.com";

    // The newest articles first. A game with no news, or a feed that cannot be read, gives an empty list (which is not kept, so the
    // next visit asks again).
    public async Task<IReadOnlyList<NewsArticle>> GetAsync(uint appId, string steamLanguage, CancellationToken cancellationToken = default)
    {
        var url = FeedUrl(appId, steamLanguage);
        lock (_gate)
            if (_kept.TryGetValue(url, out var entry) && DateTimeOffset.UtcNow - entry.At < KeepFor) return entry.Articles;

        IReadOnlyList<NewsArticle> articles;
        try { articles = await _feeds.RefreshAsync([url], cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or HttpRequestException or System.Xml.XmlException) { return []; }
        var newest = articles.Take(MaximumArticles).ToArray();
        if (newest.Length > 0 && _eventsClient is not null && newest.Any(item => string.IsNullOrWhiteSpace(item.ImageUrl)))
            newest = await EnrichMissingBannersAsync(appId, steamLanguage, newest, cancellationToken).ConfigureAwait(false);
        if (newest.Length > 0) lock (_gate) _kept[url] = (DateTimeOffset.UtcNow, newest);
        return newest;
    }

    private async Task<NewsArticle[]> EnrichMissingBannersAsync(uint appId, string steamLanguage, NewsArticle[] articles, CancellationToken cancellationToken)
    {
        if (_eventsClient is null) return articles;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EventsTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, PartnerEventsUrl(appId, steamLanguage));
            using var response = await _eventsClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return articles;
            if (response.Content.Headers.ContentLength is > MaximumEventPayloadBytes) return articles;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaximumEventPayloadBytes) return articles;
                await buffer.WriteAsync(chunk.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }
            var banners = ParsePartnerEventBanners(buffer.ToArray(), steamLanguage);
            if (banners.ByGid.Count == 0 && banners.ByTitle.Count == 0) return articles;
            var updated = new NewsArticle[articles.Length];
            for (var i = 0; i < articles.Length; i++)
            {
                var article = articles[i];
                if (!string.IsNullOrWhiteSpace(article.ImageUrl))
                {
                    updated[i] = article;
                    continue;
                }
                string? banner = null;
                var gidMatch = EventGidPattern.Match(article.ArticleUrl);
                if (gidMatch.Success) banners.ByGid.TryGetValue(gidMatch.Groups[1].Value, out banner);
                if (banner is null) banners.ByTitle.TryGetValue(article.Title.Trim(), out banner);
                updated[i] = banner is not null ? article with { ImageUrl = banner } : article;
            }
            return updated;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return articles; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            return articles;
        }
    }

    internal static (Dictionary<string, string> ByGid, Dictionary<string, string> ByTitle) ParsePartnerEventBanners(byte[] payload, string steamLanguage)
    {
        var byGid = new Dictionary<string, string>(StringComparer.Ordinal);
        var byTitle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 24 });
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("events", out var events)
            || events.ValueKind != JsonValueKind.Array)
            return (byGid, byTitle);

        var preferredLanguageIndex = string.Equals(steamLanguage, "spanish", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
        foreach (var ev in events.EnumerateArray())
        {
            if (ev.ValueKind != JsonValueKind.Object) continue;
            var clanId = TryReadClanAccountId(ev);
            if (clanId == 0) continue;
            var imageFile = TryReadBannerFile(ev, preferredLanguageIndex);
            if (imageFile is null) continue;
            var bannerUrl = $"https://clan.fastly.steamstatic.com/images/{clanId}/{imageFile}";
            if (ev.TryGetProperty("gid", out var gidEl) && gidEl.ValueKind == JsonValueKind.String
                && gidEl.GetString() is { Length: > 0 } gid)
                byGid.TryAdd(gid, bannerUrl);
            if (ev.TryGetProperty("announcement_body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.Object
                && bodyEl.TryGetProperty("gid", out var annGidEl) && annGidEl.ValueKind == JsonValueKind.String
                && annGidEl.GetString() is { Length: > 0 } annGid)
                byGid.TryAdd(annGid, bannerUrl);
            if (ev.TryGetProperty("event_name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                && nameEl.GetString() is { Length: > 0 } name)
                byTitle.TryAdd(name.Trim(), bannerUrl);
        }
        return (byGid, byTitle);
    }

    private static uint TryReadClanAccountId(JsonElement ev)
    {
        if (!ev.TryGetProperty("clan_steamid", out var clanEl)) return 0;
        ulong steamId64 = 0;
        if (clanEl.ValueKind == JsonValueKind.String)
            ulong.TryParse(clanEl.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out steamId64);
        else if (clanEl.ValueKind == JsonValueKind.Number)
            clanEl.TryGetUInt64(out steamId64);
        return steamId64 == 0 ? 0 : (uint)(steamId64 & 0xFFFFFFFFUL);
    }

    private static string? TryReadBannerFile(JsonElement ev, int preferredLanguageIndex)
    {
        if (!ev.TryGetProperty("jsondata", out var jsonEl) || jsonEl.ValueKind != JsonValueKind.String) return null;
        var raw = jsonEl.GetString();
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256 * 1024) return null;
        try
        {
            using var meta = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 16 });
            if (meta.RootElement.ValueKind != JsonValueKind.Object) return null;
            return PickLocalizedImage(meta.RootElement, "localized_capsule_image", preferredLanguageIndex)
                ?? PickLocalizedImage(meta.RootElement, "localized_title_image", preferredLanguageIndex)
                ?? PickLocalizedImage(meta.RootElement, "localized_spotlight_image", preferredLanguageIndex);
        }
        catch (JsonException) { return null; }
    }

    private static string? PickLocalizedImage(JsonElement root, string propertyName, int preferredIndex)
    {
        if (!root.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var items = new List<string?>();
        foreach (var item in arr.EnumerateArray())
            items.Add(item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null);
        if (preferredIndex >= 0 && preferredIndex < items.Count && IsSafeImageFile(items[preferredIndex]))
            return items[preferredIndex];
        if (items.Count > 0 && IsSafeImageFile(items[0]))
            return items[0];
        return items.FirstOrDefault(IsSafeImageFile);
    }

    private static bool IsSafeImageFile(string? value) =>
        !string.IsNullOrWhiteSpace(value) && SafeImageFilePattern.IsMatch(value);

    public void Dispose()
    {
        if (_ownsFeeds) _feeds.Dispose();
        if (_ownsEventsClient) _eventsClient?.Dispose();
    }
}
