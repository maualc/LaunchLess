using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services;

// Many feeds carry no picture for their articles. The article's own page does: the address of the picture that the site shows when
// the page is shared (its Open Graph or Twitter card image). This reads the start of that page, never more than a few
// hundred kilobytes, and only looks at its <meta> tags. Only an address comes out of it: the picture is fetched, checked and
// kept by NewsImageCache, as any other. Answers are remembered while the app runs, so a page is asked for once.
public sealed class NewsArticlePictureFinder : IDisposable
{
    public const int MaximumPageBytes = 256 * 1024;
    private const int MaximumRemembered = 600;
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(8);
    private static readonly string[] PictureProperties = ["og:image:secure_url", "og:image", "og:image:url", "twitter:image", "twitter:image:src"];
    private static readonly Regex MetaTag = new("<meta\\b[^>]{0,2000}>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex Attribute = new("([a-zA-Z_:][-a-zA-Z0-9_:.]*)\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'>]+))", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _pages = new(3, 3);
    private readonly ConcurrentDictionary<string, string?> _answers = new(StringComparer.OrdinalIgnoreCase);

    public NewsArticlePictureFinder(HttpClient? client = null)
    {
        if (client is not null) { _client = client; return; }
        _client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+news pictures)");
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
            var picture = await ReadPictureAsync(page, timeout.Token).ConfigureAwait(false);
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

    private async Task<string?> ReadPictureAsync(Uri initial, CancellationToken cancellationToken)
    {
        var uri = initial;
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml;q=0.9, */*;q=0.1");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is null) return null;
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                // the same site (with or without www) and nothing else: a link of a feed does not get to send the reader elsewhere
                if (!NewsFeedService.TryValidateArticleUrl(next.AbsoluteUri, out var validated) || !SameSite(validated, initial)) return null;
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
            return ExtractPictureUrl(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), uri);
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

    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
        _pages.Dispose();
    }
}
