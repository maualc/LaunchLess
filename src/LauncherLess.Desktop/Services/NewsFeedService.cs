using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace LauncherLess.Desktop.Services;

public sealed class NewsFeedService : IDisposable
{
    public const int MaximumFeeds = 5;
    public const int MaximumArticlesPerFeed = 12;
    public const int MaximumArticleSummaryLength = 420;
    private const int MaximumFeedBytes = 1024 * 1024;
    private const int MaximumFeedUrlLength = 2048;
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(8);
    private static readonly Regex HtmlTagPattern = new("<[^>]{0,2048}>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HtmlBlockBreakPattern = new("<\\s*(?:br|/p|/div|/li|/h[1-6]|/blockquote|/tr|/section|/article)\\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ScriptStylePattern = new("<(script|style)\\b[^>]*>.*?</\\1\\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex WhitespacePattern = new("\\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex InlineImage = new("<img\\b[^>]{0,2048}?\\bsrc\\s*=\\s*[\"']([^\"']{1,2048})[\"']", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex ImageFileName = new("\\.(jpe?g|png|gif|bmp)(\\?|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private readonly HttpClient _client;
    private readonly bool _ownsClient;

    public NewsFeedService(HttpClient? client = null)
    {
        if (client is not null)
        {
            _client = client;
            return;
        }

        _client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+RSS reader)");
        _ownsClient = true;
    }

    public static IReadOnlyList<string> ParseFeedUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (text.Length > MaximumFeeds * MaximumFeedUrlLength)
            throw new InvalidOperationException(LocalizationService.TranslateKey("NewsFeedLimit"));

        var urls = text.Split(['\r', '\n', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (urls.Length > MaximumFeeds)
            throw new InvalidOperationException(LocalizationService.TranslateKey("NewsFeedLimit"));
        if (urls.Any(url => url.Length > MaximumFeedUrlLength || !TryValidateFeedUrl(url, out _)))
            throw new InvalidOperationException(LocalizationService.TranslateKey("NewsFeedInvalid"));
        return urls;
    }

    public static bool TryValidateFeedUrl(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumFeedUrlLength
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(parsed.Host)
            || !string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Fragment)) return false;
        uri = parsed;
        return true;
    }

    public static bool TryValidateArticleUrl(string? value, out Uri uri)
    {
        if (!TryValidateFeedUrl(value, out uri)) return false;
        return true;
    }

    public async Task<IReadOnlyList<NewsArticle>> RefreshAsync(IEnumerable<string> feedUrls,
        CancellationToken cancellationToken = default)
    {
        var urls = ParseFeedUrls(string.Join(Environment.NewLine, feedUrls));
        if (urls.Count == 0) return [];
        var requests = urls.Select(url => ReadFeedSafelyAsync(url, cancellationToken)).ToArray();
        var feeds = await Task.WhenAll(requests).ConfigureAwait(false);
        return feeds.SelectMany(feed => feed)
            .OrderByDescending(article => article.PublishedAtUtc.HasValue)
            .ThenByDescending(article => article.PublishedAtUtc)
            .ThenBy(article => article.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(40)
            .ToArray();
    }

    public static IReadOnlyList<NewsArticle> ParseFeed(string xml, string fallbackTitle, Uri feedUri)
    {
        ArgumentNullException.ThrowIfNull(xml);
        if (Encoding.UTF8.GetByteCount(xml) > MaximumFeedBytes)
            throw new InvalidDataException("The news feed is larger than the allowed limit.");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumFeedBytes,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, settings);
        var document = XDocument.Load(reader, LoadOptions.None);
        var root = document.Root ?? throw new InvalidDataException("The news feed is empty.");
        var isAtom = root.Name.LocalName.Equals("feed", StringComparison.OrdinalIgnoreCase);
        var channel = isAtom ? root : root.Elements().FirstOrDefault(element => element.Name.LocalName.Equals("channel", StringComparison.OrdinalIgnoreCase)) ?? root;
        var feedTitle = CleanText(Child(channel, "title")?.Value, 180);
        if (feedTitle.Length == 0) feedTitle = fallbackTitle;
        var items = root.Descendants().Where(element => element.Name.LocalName == (isAtom ? "entry" : "item"));
        var articles = new List<NewsArticle>(MaximumArticlesPerFeed);
        foreach (var item in items.Take(MaximumArticlesPerFeed))
        {
            var title = CleanText(Child(item, "title")?.Value, 180);
            var link = isAtom ? AtomLink(item) : Child(item, "link")?.Value;
            if (title.Length == 0 || !TryResolveArticleUri(link, feedUri, out var articleUri)) continue;
            var rawSummary = Child(item, isAtom ? "summary" : "description")?.Value
                ?? Child(item, "encoded")?.Value
                ?? Child(item, "content")?.Value;
            var summary = CleanText(rawSummary, MaximumArticleSummaryLength);
            var dateText = Child(item, "pubDate")?.Value ?? Child(item, "published")?.Value
                ?? Child(item, "updated")?.Value ?? Child(item, "date")?.Value;
            DateTimeOffset? publishedAt = DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;
            articles.Add(new NewsArticle(feedTitle, title, summary, articleUri.AbsoluteUri, publishedAt,
                FindImageUrl(item, feedUri)));
        }
        return articles;
    }

    // The article's own picture: a media thumbnail, a media content or an enclosure that is an image, else the first
    // image in the text. Only an address is kept: nothing is fetched while the feed is read.
    internal static string? FindImageUrl(XElement item, Uri feedUri)
    {
        foreach (var element in item.Elements().Where(element => element.Name.LocalName is "thumbnail" or "content" or "enclosure"))
        {
            var address = (string?)element.Attribute("url");
            if (string.IsNullOrWhiteSpace(address)) continue;
            var type = (string?)element.Attribute("type");
            var medium = (string?)element.Attribute("medium");
            var isImage = element.Name.LocalName == "thumbnail"
                || type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
                || string.Equals(medium, "image", StringComparison.OrdinalIgnoreCase)
                || type is null && medium is null && IsImageFileName(address);
            if (isImage && TryResolveImageUri(address, feedUri, out var image)) return image.AbsoluteUri;
        }
        foreach (var name in new[] { "description", "encoded", "summary", "content" })
        {
            var html = WebUtility.HtmlDecode(Child(item, name)?.Value ?? "");
            if (html.Length == 0) continue;
            try
            {
                var match = InlineImage.Match(html);
                if (match.Success && TryResolveImageUri(WebUtility.HtmlDecode(match.Groups[1].Value), feedUri, out var image))
                    return image.AbsoluteUri;
            }
            catch (RegexMatchTimeoutException) { }
        }
        return null;
    }

    private static bool IsImageFileName(string address)
    {
        try { return ImageFileName.IsMatch(address); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool TryResolveImageUri(string? address, Uri feedUri, out Uri image)
    {
        image = null!;
        if (string.IsNullOrWhiteSpace(address) || address.Length > MaximumFeedUrlLength) return false;
        var candidate = Uri.TryCreate(address.Trim(), UriKind.Absolute, out var absolute) ? absolute
            : Uri.TryCreate(feedUri, address.Trim(), out var relative) ? relative : null;
        if (candidate is null || !TryValidateFeedUrl(candidate.AbsoluteUri, out var validated)) return false;
        image = validated;
        return true;
    }

    private async Task<IReadOnlyList<NewsArticle>> ReadFeedSafelyAsync(string feedUrl, CancellationToken cancellationToken)
    {
        if (!TryValidateFeedUrl(feedUrl, out var feedUri)) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(FeedTimeout);
        try
        {
            var content = await ReadBoundedResponseAsync(feedUri, timeout.Token).ConfigureAwait(false);
            return ParseFeed(content, feedUri.Host, feedUri);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or XmlException or InvalidOperationException)
        { return []; }
    }

    private async Task<string> ReadBoundedResponseAsync(Uri initialUri, CancellationToken cancellationToken)
    {
        var uri = initialUri;
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml, text/xml, */*;q=0.1");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirects == 3 || response.Headers.Location is null) throw new HttpRequestException("Too many redirects.");
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                if (!TryValidateFeedUrl(next.AbsoluteUri, out var validated) || !string.Equals(validated.IdnHost, uri.IdnHost, StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("The feed redirect is not trusted.");
                uri = validated;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumFeedBytes) throw new InvalidDataException("The news feed is too large.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaximumFeedBytes) throw new InvalidDataException("The news feed is too large.");
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        throw new HttpRequestException("Too many redirects.");
    }

    private static XElement? Child(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(element => element.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static string? AtomLink(XElement entry)
    {
        var link = entry.Elements().Where(element => element.Name.LocalName == "link")
            .OrderBy(element => (string?)element.Attribute("rel") is "alternate" or null ? 0 : 1)
            .FirstOrDefault();
        return (string?)link?.Attribute("href") ?? link?.Value;
    }

    private static bool TryResolveArticleUri(string? link, Uri feedUri, out Uri articleUri)
    {
        articleUri = null!;
        if (string.IsNullOrWhiteSpace(link)) return false;
        var candidate = Uri.TryCreate(link.Trim(), UriKind.Absolute, out var absolute) ? absolute
            : Uri.TryCreate(feedUri, link.Trim(), out var relative) ? relative : null;
        if (candidate is null || !TryValidateArticleUrl(candidate.AbsoluteUri, out var validated)) return false;
        articleUri = validated;
        return true;
    }

    private static string CleanText(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var plain = WebUtility.HtmlDecode(value);
        plain = ScriptStylePattern.Replace(plain, " ");
        plain = HtmlBlockBreakPattern.Replace(plain, " ");
        plain = HtmlTagPattern.Replace(plain, string.Empty);
        plain = WebUtility.HtmlDecode(plain);
        plain = WhitespacePattern.Replace(plain, " ").Trim();
        return plain.Length <= maximumLength ? plain : plain[..(maximumLength - 1)].TrimEnd() + "…";
    }

    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
    }
}
