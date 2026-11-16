using LauncherLess.Desktop.Models;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

// The patch notes and news a Steam game publishes on its own page (Steam serves them as one public feed per game). They are
// read when the game's page is opened and kept for a while in memory, so going back and forth between games does not ask again.
public sealed class SteamGameNewsService : IDisposable
{
    public const int MaximumArticles = 10;
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(45);
    private static readonly Regex LanguageName = new("^[a-z]{2,20}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly NewsFeedService _feeds;
    private readonly bool _ownsFeeds;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<NewsArticle> Articles)> _kept = new(StringComparer.Ordinal);

    public SteamGameNewsService(NewsFeedService? feeds = null)
    {
        _ownsFeeds = feeds is null;
        _feeds = feeds ?? new NewsFeedService();
    }

    public static string FeedUrl(uint appId, string steamLanguage) =>
        $"https://store.steampowered.com/feeds/news/app/{appId}/?l={(LanguageName.IsMatch(steamLanguage) ? steamLanguage : "english")}";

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
        if (newest.Length > 0) lock (_gate) _kept[url] = (DateTimeOffset.UtcNow, newest);
        return newest;
    }

    public void Dispose() { if (_ownsFeeds) _feeds.Dispose(); }
}
