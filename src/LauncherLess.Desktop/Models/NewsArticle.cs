using LauncherLess.Desktop.Services;
using System.Globalization;

namespace LauncherLess.Desktop.Models;

public sealed record NewsArticle(
    string FeedTitle,
    string Title,
    string Summary,
    string ArticleUrl,
    DateTimeOffset? PublishedAtUtc,
    string? ImageUrl = null,
    string? FeedUrl = null)
{
    public string PublishedLabel => PublishedAtUtc is { } published
        ? published.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)
        : LocalizationService.TranslateKey("NewsDateUnknown");

    // How long ago the article came out, in the words Console uses on its news panels.
    public string AgeLabel(DateTimeOffset now)
    {
        if (PublishedAtUtc is not { } published) return LocalizationService.TranslateKey("NewsDateUnknown");
        var age = now - published;
        if (age < TimeSpan.FromHours(1)) return LocalizationService.TranslateKey("NewsAgeJustNow");
        if (age < TimeSpan.FromDays(1)) return LocalizationService.FormatKey("NewsAgeHours", (int)age.TotalHours);
        if (age < TimeSpan.FromDays(7)) return LocalizationService.FormatKey("NewsAgeDays", (int)age.TotalDays);
        return published.ToLocalTime().ToString("d MMM", CultureInfo.CurrentCulture);
    }
}
