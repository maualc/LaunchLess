using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

// Many feeds carry no picture for their articles. The article's own page does: the address of the picture that the site shows when
// the page is shared (its Open Graph or Twitter card image). This reads the start of that page, never more than a few
// hundred kilobytes, and only looks at its <meta> tags. Only an address comes out of it: the picture is fetched, checked and
// kept by NewsImageCache, as any other. Answers are remembered while the app runs, so a page is asked for once. The home page of
// a site is read the same way for the logos it names (its <link> icons).
public sealed class NewsArticlePictureFinder : IDisposable
{
    public const int MaximumPageBytes = 256 * 1024;
    private const int MaximumRemembered = 600;
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(8);
    private static readonly string[] PictureProperties = ["og:image:secure_url", "og:image", "og:image:url", "twitter:image", "twitter:image:src"];
    private static readonly Regex MetaTag = new("<meta\\b[^>]{0,2000}>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex LinkTag = new("<link\\b[^>]{0,2000}>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex IconSize = new("(\\d{1,4})[xX](\\d{1,4})", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex Attribute = new("([a-zA-Z_:][-a-zA-Z0-9_:.]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'>]+))", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _pages = new(3, 3);
    private readonly ConcurrentDictionary<string, string?> _answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _icons = new(StringComparer.OrdinalIgnoreCase);

    public NewsArticlePictureFinder(HttpClient? client = null)
    {
        if (client is not null) { _client = client; return; }
        _client = NewsHttp.CreateSafeClient("LauncherLess/1.0 (+news pictures)");
        _ownsClient = true;
    }

    // Google News only passes its readers on to the publisher: its page has nothing to say about the article.
    public static bool CanLookInto(string? articleUrl) =>
        NewsFeedService.TryValidateArticleUrl(articleUrl, out var uri)
        && !uri.Host.Equals("news.google.com", StringComparison.OrdinalIgnoreCase);

    // The picture of an article's page, or null (nothing found, the page would not answer, or it is not a page to read).
    public async Task<string?> FindAsync(string? articleUrl, CancellationToken cancellationToken)
    {
        if (!CanLookInto(articleUrl) || !NewsFeedService.TryValidateArticleUrl(articleUrl, out var page)) return null;
        var key = page.AbsoluteUri;
        if (_answers.TryGetValue(key, out var known)) return known;
        await _pages.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_answers.TryGetValue(key, out var meanwhile)) return meanwhile;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PageTimeout);
            var head = await ReadHeadAsync(page, timeout.Token).ConfigureAwait(false);
            var picture = head is { } read ? ExtractPictureUrl(read.Html, read.Uri) : null;
            Remember(key, picture);
            return picture;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { Remember(key, null); return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or InvalidOperationException) { Remember(key, null); return null; }
        finally { _pages.Release(); }
    }

    private void Remember(string key, string? picture)
    {
        if (_answers.Count >= MaximumRemembered) _answers.Clear();
        _answers[key] = picture;
    }

    // The logos of a site, best first, or none. The addresses its home page names come first; the usual address of the Apple touch
    // icon closes the list, for the sites that name none.
    public async Task<IReadOnlyList<string>> FindSiteIconsAsync(Uri? site, CancellationToken cancellationToken)
    {
        if (site is null || !NewsFeedService.TryValidateArticleUrl(site.AbsoluteUri, out var home)) return [];
        var key = home.AbsoluteUri;
        if (_icons.TryGetValue(key, out var known)) return known;
        var fallback = new Uri(home, "/apple-touch-icon.png").AbsoluteUri;
        await _pages.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_icons.TryGetValue(key, out var meanwhile)) return meanwhile;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(PageTimeout);
            var head = await ReadHeadAsync(home, timeout.Token).ConfigureAwait(false);
            var icons = (head is { } read ? ExtractIconUrls(read.Html, read.Uri) : []).Append(fallback)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return _icons[key] = icons;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return _icons[key] = [fallback]; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or InvalidOperationException) { return _icons[key] = [fallback]; }
        finally { _pages.Release(); }
    }

    private async Task<(string Html, Uri Uri)?> ReadHeadAsync(Uri initial, CancellationToken cancellationToken)
    {
        var uri = initial;
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml;q=0.9, */*;q=0.1");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirects == 3 || response.Headers.Location is null) return null;
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                // the same site (with or without www) and nothing else: a link of a feed does not get to send the reader elsewhere
                if (!NewsFeedService.TryValidateArticleUrl(next.AbsoluteUri, out var validated)
                    || !NewsHttp.AllowRedirectScheme(uri, validated)
                    || !SameSite(validated, initial)) return null;
                uri = validated;
                continue;
            }
            if (!response.IsSuccessStatusCode) return null;
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not null && !type.Contains("html", StringComparison.OrdinalIgnoreCase)) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (buffer.Length < MaximumPageBytes)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                buffer.Write(chunk, 0, Math.Min(read, MaximumPageBytes - (int)buffer.Length));
                // the tags are in the head: the rest of the page is not read
                if (ContainsEndOfHead(chunk, read)) break;
            }
            return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), uri);
        }
        return null;
    }

    private static bool ContainsEndOfHead(byte[] chunk, int length) =>
        Encoding.UTF8.GetString(chunk, 0, length).Contains("</head>", StringComparison.OrdinalIgnoreCase);

    private static bool SameSite(Uri candidate, Uri origin)
    {
        static string Bare(Uri uri) => uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..] : uri.IdnHost;
        return string.Equals(Bare(candidate), Bare(origin), StringComparison.OrdinalIgnoreCase);
    }

    // The picture the page says it is shown with: Open Graph first, then the card of Twitter. Tags may name their attributes in
    // any order, with either kind of quote or none.
    internal static string? ExtractPictureUrl(string html, Uri pageUri)
    {
        if (string.IsNullOrEmpty(html)) return null;
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Match tag in MetaTag.Matches(html))
            {
                string? name = null, content = null;
                foreach (Match attribute in Attribute.Matches(tag.Value))
                {
                    var key = attribute.Groups[1].Value.ToLowerInvariant();
                    var value = attribute.Groups[2].Success ? attribute.Groups[2].Value : attribute.Groups[3].Success ? attribute.Groups[3].Value : attribute.Groups[4].Value;
                    if (key is "property" or "name" or "itemprop") name ??= value.Trim().ToLowerInvariant();
                    else if (key == "content") content ??= value;
                }
                if (name is not null && content is not null && Array.IndexOf(PictureProperties, name) >= 0) found.TryAdd(name, content);
            }
        }
        catch (RegexMatchTimeoutException) { return null; }
        foreach (var property in PictureProperties)
            if (found.TryGetValue(property, out var address)
                && NewsFeedService.TryResolveImageUri(WebUtility.HtmlDecode(address), pageUri, out var picture))
                return picture.AbsoluteUri;
        return null;
    }

    // The icons a page names in its <link> tags that a picture can be made of, best first: the Apple touch icons (large, square
    // and drawn to stand on their own), then the other icons from the largest. Icon files (.ico), vector ones and those smaller
    // than 32 pixels are left out.
    internal static IReadOnlyList<string> ExtractIconUrls(string html, Uri pageUri)
    {
        if (string.IsNullOrEmpty(html)) return [];
        var found = new List<(string Url, int Score)>();
        try
        {
            foreach (Match tag in LinkTag.Matches(html))
            {
                string? rel = null, href = null, sizes = null, type = null;
                foreach (Match attribute in Attribute.Matches(tag.Value))
                {
                    var key = attribute.Groups[1].Value.ToLowerInvariant();
                    var value = attribute.Groups[2].Success ? attribute.Groups[2].Value : attribute.Groups[3].Success ? attribute.Groups[3].Value : attribute.Groups[4].Value;
                    if (key == "rel") rel ??= value.Trim().ToLowerInvariant();
                    else if (key == "href") href ??= value;
                    else if (key == "sizes") sizes ??= value;
                    else if (key == "type") type ??= value.Trim().ToLowerInvariant();
                }
                if (rel is null || href is null) continue;
                var words = rel.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var touch = words.Any(word => word.StartsWith("apple-touch-icon", StringComparison.Ordinal));
                if (!touch && !words.Contains("icon")) continue;
                if (type is not null && (type.Contains("svg", StringComparison.Ordinal) || type.Contains("icon", StringComparison.Ordinal))) continue;
                if (!NewsFeedService.TryResolveImageUri(WebUtility.HtmlDecode(href), pageUri, out var icon)) continue;
                var path = icon.AbsolutePath;
                if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) continue;
                var size = 0;
                if (sizes is not null)
                    foreach (Match match in IconSize.Matches(sizes))
                        size = Math.Max(size, Math.Min(int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                            int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)));
                if (size is > 0 and < 32) continue;
                if (size == 0) size = touch ? 180 : 32;
                found.Add((icon.AbsoluteUri, (touch ? 10000 : 0) + Math.Min(size, 512)));
            }
        }
        catch (RegexMatchTimeoutException) { return []; }
        return found.OrderByDescending(item => item.Score).Select(item => item.Url).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
        _pages.Dispose();
    }
}
