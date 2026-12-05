using System.Globalization;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private async void NewsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var saved = await library.Store.GetPreferenceAsync(NewsFeedCatalog.PreferenceKey, ct);
            var feeds = saved is null ? NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode)
                : NewsFeedService.ParseFeedUrls(saved);
            _status.Text = "Loading news…";
            using var reader = new NewsFeedService();
            var articles = await reader.RefreshAsync(feeds, ct);
            _status.Text = $"News refreshed · {articles.Count:N0} articles";
            await ShowNewsAsync("Gaming news", articles, feeds.Count == 0 ? "No feeds are selected." : "No articles are available right now.");
        });
    }

    private async void GameNewsClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is not LibraryEntry entry || !TryGetNewsAppId(entry, out var appId)) return;
        await RunLibraryOperationAsync(async () =>
        {
            _status.Text = "Loading Steam news…";
            using var reader = new SteamGameNewsService();
            var articles = await reader.GetAsync(appId, LocalizationService.SteamLanguage, _closing.Token);
            _status.Text = $"Steam news refreshed · {articles.Count:N0} articles";
            await ShowNewsAsync(entry.Title, articles, "Steam has no recent news for this game.");
        });
    }

    private Task ShowNewsAsync(string heading, IReadOnlyList<NewsArticle> articles, string empty)
    {
        var rows = RowsOrEmpty(articles.Select(article => new InsightRow(article.Title,
            string.Join(Environment.NewLine, new[] { $"{article.FeedTitle} · {article.PublishedLabel}", article.Summary }
                .Where(text => !string.IsNullOrWhiteSpace(text))),
            NewsFeedService.TryValidateArticleUrl(article.ArticleUrl, out var link) ? link : null)), empty);
        return ShowInsightsAsync("News", heading, "", [new("Latest", rows)]);
    }

    private static bool TryGetNewsAppId(LibraryEntry entry, out uint appId) =>
        uint.TryParse(entry.SteamAppId ?? entry.SteamMediaId, NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId > 0;
}
