using System.Collections.Concurrent;
using System.Text.Json;
using LaunchLess.Desktop.Models;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Lightweight profile-scoped local disk &amp; memory cache for per-game detail payloads
/// (Steam HTML descriptions and Steam game news) so game details open immediately on repeat launches
/// and remain available offline, mirroring Windows' local caching experience.
/// </summary>
internal sealed class LocalDetailsDiskCache
{
    private static readonly TimeSpan DescriptionTtl = TimeSpan.FromDays(3);
    private static readonly TimeSpan NewsTtl = TimeSpan.FromHours(6);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed record CachedDescriptionRecord(string Html, DateTimeOffset SavedAtUtc);
    private sealed record CachedNewsRecord(List<CachedNewsItem> Items, DateTimeOffset SavedAtUtc);
    private sealed record CachedNewsItem(string FeedTitle, string Title, string? Summary, string? ArticleUrl, DateTimeOffset? PublishedAtUtc, string? ImageUrl);

    private readonly string _descDir;
    private readonly string _newsDir;
    private readonly ConcurrentDictionary<string, CachedDescriptionRecord> _descMem = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedNewsRecord> _newsMem = new(StringComparer.OrdinalIgnoreCase);

    public LocalDetailsDiskCache(string profileDataRoot)
    {
        var root = Path.Combine(profileDataRoot, "Cache", "GameDetails");
        _descDir = Path.Combine(root, "descriptions");
        _newsDir = Path.Combine(root, "news");
    }

    public bool TryGetDescriptionHtml(string steamAppId, string lang, out string html, out bool isFresh)
    {
        html = "";
        isFresh = false;
        var key = SanitizeKey($"{steamAppId}_{lang}");
        if (_descMem.TryGetValue(key, out var mem))
        {
            html = mem.Html;
            isFresh = (DateTimeOffset.UtcNow - mem.SavedAtUtc) < DescriptionTtl;
            return !string.IsNullOrWhiteSpace(html);
        }

        var path = Path.Combine(_descDir, key + ".json");
        if (!File.Exists(path)) return false;
        try
        {
            var json = File.ReadAllText(path);
            var rec = JsonSerializer.Deserialize<CachedDescriptionRecord>(json, JsonOpts);
            if (rec is null || string.IsNullOrWhiteSpace(rec.Html)) return false;
            _descMem[key] = rec;
            html = rec.Html;
            isFresh = (DateTimeOffset.UtcNow - rec.SavedAtUtc) < DescriptionTtl;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void SaveDescriptionHtml(string steamAppId, string lang, string html)
    {
        if (string.IsNullOrWhiteSpace(steamAppId) || string.IsNullOrWhiteSpace(html)) return;
        var key = SanitizeKey($"{steamAppId}_{lang}");
        var rec = new CachedDescriptionRecord(html, DateTimeOffset.UtcNow);
        _descMem[key] = rec;
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(_descDir);
                var path = Path.Combine(_descDir, key + ".json");
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(rec, JsonOpts));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        });
    }

    public bool TryGetGameNews(string steamAppId, string lang, out IReadOnlyList<NewsArticle> articles, out bool isFresh)
    {
        articles = [];
        isFresh = false;
        var key = SanitizeKey($"{steamAppId}_{lang}");
        if (_newsMem.TryGetValue(key, out var mem))
        {
            articles = ToArticles(mem.Items);
            isFresh = (DateTimeOffset.UtcNow - mem.SavedAtUtc) < NewsTtl;
            return articles.Count > 0;
        }

        var path = Path.Combine(_newsDir, key + ".json");
        if (!File.Exists(path)) return false;
        try
        {
            var json = File.ReadAllText(path);
            var rec = JsonSerializer.Deserialize<CachedNewsRecord>(json, JsonOpts);
            if (rec is null || rec.Items.Count == 0) return false;
            _newsMem[key] = rec;
            articles = ToArticles(rec.Items);
            isFresh = (DateTimeOffset.UtcNow - rec.SavedAtUtc) < NewsTtl;
            return articles.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public void SaveGameNews(string steamAppId, string lang, IReadOnlyList<NewsArticle> articles)
    {
        if (string.IsNullOrWhiteSpace(steamAppId) || articles.Count == 0) return;
        var key = SanitizeKey($"{steamAppId}_{lang}");
        var items = articles.Select(a => new CachedNewsItem(
            a.FeedTitle, a.Title, a.Summary, a.ArticleUrl, a.PublishedAtUtc, a.ImageUrl)).ToList();
        var rec = new CachedNewsRecord(items, DateTimeOffset.UtcNow);
        _newsMem[key] = rec;
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(_newsDir);
                var path = Path.Combine(_newsDir, key + ".json");
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(rec, JsonOpts));
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        });
    }

    private static IReadOnlyList<NewsArticle> ToArticles(List<CachedNewsItem> items) =>
        items.Select(i => new NewsArticle(
            i.FeedTitle,
            i.Title,
            i.Summary ?? "",
            i.ArticleUrl ?? "",
            i.PublishedAtUtc,
            i.ImageUrl)).ToArray();

    private static string SanitizeKey(string raw) =>
        string.Concat(raw.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}
