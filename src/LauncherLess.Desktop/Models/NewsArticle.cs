using LauncherLess.Desktop.Services;
using System.Globalization;

namespace LauncherLess.Desktop.Models;

public sealed record NewsArticle(
    string FeedTitle,
    string Title,
    string Summary,
    string ArticleUrl,
    DateTimeOffset? PublishedAtUtc)
{
    public string PublishedLabel => PublishedAtUtc is { } published
        ? published.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)
        : LocalizationService.TranslateKey("NewsDateUnknown");
}
