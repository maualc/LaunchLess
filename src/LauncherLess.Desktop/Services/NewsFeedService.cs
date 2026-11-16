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
    public const int MaximumFeeds = 12;
    public const int MaximumArticlesPerFeed = 12;
    public const int MaximumArticleSummaryLength = 420;
    private const int MaximumFeedBytes = 2 * 1024 * 1024;
    private const int MaximumFeedUrlLength = 2048;
    private static readonly TimeSpan FeedTimeout = TimeSpan.FromSeconds(8);
    private static readonly Regex HtmlTagPattern = new("<[^>]{0,2048}>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HtmlBlockBreakPattern = new("<\\s*(?:br|/p|/div|/li|/h[1-6]|/blockquote|/tr|/section|/article)\\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ScriptStylePattern = new("<(script|style)\\b[^>]*>.*?</\\1\\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex WhitespacePattern = new("\\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex InlineImage = new("<img\\b[^>]{0,2048}?\\bsrc\\s*=\\s*[\"']([^\"']{1,2048})[\"']", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex ImageFileName = new("\\.(jpe?g|png|gif|bmp)(\\?|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex NamespaceDeclaration = new("\\s+xmlns(?::[A-Za-z_][\\w.-]*)?\\s*=\\s*(?:\"[^\"]*\"|'[^']*')", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly Regex NumericDate = new("^(?:[^\\d\\s]+,?\\s+)?(\\d{1,2})\\s+([^\\d\\s]+?)\\.?\\s+(\\d{4})\\s+(\\d{1,2}):(\\d{2})(?::(\\d{2}))?\\s*([+-]\\d{4}|[A-Za-z]{1,5})?$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static readonly string[] SpanishMonths = ["ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sep", "oct", "nov", "dic"];
    private static readonly CultureInfo[] DateCultures = [CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("es-ES")];
    private static readonly Regex DeclaredEncodingPattern = new("encoding\\s*=\\s*[\"']([^\"']{1,40})[\"']", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private readonly HttpClient _client;
    private readonly bool _ownsClient;

    static NewsFeedService() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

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
            .Take(MaximumFeeds * MaximumArticlesPerFeed)
            .ToArray();
    }

    // How a feed address is written in NewsArticle.FeedUrl, so an article can be matched to the feed it came from.
    public static string Normalize(string? url) =>
        TryValidateFeedUrl(url, out var uri) ? uri.AbsoluteUri : (url ?? "").Trim();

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
            IgnoreProcessingInstructions = true,
            CheckCharacters = false
        };
        XDocument document;
        try { document = LoadFeedDocument(xml, settings); }
        catch (XmlException)
        {
            // some feeds repeat a namespace declaration in their first tag; the document is read again without the repeats
            document = LoadFeedDocument(RemoveRepeatedNamespaces(xml), settings);
        }
        var root = document.Root ?? throw new InvalidDataException("The news feed is empty.");
        var isAtom = root.Name.LocalName.Equals("feed", StringComparison.OrdinalIgnoreCase);
        var channel = isAtom ? root : root.Elements().FirstOrDefault(element => element.Name.LocalName.Equals("channel", StringComparison.OrdinalIgnoreCase)) ?? root;
        var feedTitle = CleanText(Child(channel, "title")?.Value, 180);
        if (feedTitle.Length == 0) feedTitle = fallbackTitle;
        // a feed the catalog knows is called what the catalog calls it (some feeds are named after their search or their section)
        var known = NewsFeedCatalog.Find(feedUri.OriginalString) ?? NewsFeedCatalog.Find(feedUri.AbsoluteUri);
        if (known is not null) feedTitle = known.Name;
        var items = root.Descendants().Where(element => element.Name.LocalName == (isAtom ? "entry" : "item"));
        var articles = new List<NewsArticle>(MaximumArticlesPerFeed);
        foreach (var item in items.Take(MaximumArticlesPerFeed))
        {
            var rawTitle = CleanText(Child(item, "title")?.Value, 180);
            var title = TrimSourceSuffix(rawTitle, feedTitle);
            var link = isAtom ? AtomLink(item) : Child(item, "link")?.Value;
            if (title.Length == 0 || !TryResolveArticleUri(link, feedUri, out var articleUri)) continue;
            var rawSummary = Child(item, isAtom ? "summary" : "description")?.Value
                ?? Child(item, "encoded")?.Value
                ?? Child(item, "content")?.Value;
            var summary = CleanText(rawSummary, MaximumArticleSummaryLength);
            // a summary that only repeats the headline and the name of the source (as a news search does) says nothing
            if (summary.StartsWith(rawTitle, StringComparison.OrdinalIgnoreCase) && summary.Length - rawTitle.Length <= 60) summary = string.Empty;
            var dateText = Child(item, "pubDate")?.Value ?? Child(item, "published")?.Value
                ?? Child(item, "updated")?.Value ?? Child(item, "date")?.Value;
            articles.Add(new NewsArticle(feedTitle, title, summary, articleUri.AbsoluteUri, ParseDate(dateText),
                FindImageUrl(item, feedUri), feedUri.AbsoluteUri));
        }
        return articles;
    }

    private static XDocument LoadFeedDocument(string xml, XmlReaderSettings settings)
    {
        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, settings);
        return XDocument.Load(reader, LoadOptions.None);
    }

    internal static string RemoveRepeatedNamespaces(string xml)
    {
        try
        {
            var start = xml.IndexOf("<rss", StringComparison.OrdinalIgnoreCase);
            if (start < 0) start = xml.IndexOf("<feed", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return xml;
            var end = xml.IndexOf('>', start);
            if (end < 0) return xml;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var tag = NamespaceDeclaration.Replace(xml[start..end], match =>
            {
                var name = match.Value.TrimStart().Split('=')[0].Trim();
                return seen.Add(name) ? match.Value : string.Empty;
            });
            return xml[..start] + tag + xml[end..];
        }
        catch (RegexMatchTimeoutException) { return xml; }
    }

    // Dates come in the language of the feed too ("vie, 13 nov 2026 08:00:00 +0100").
    internal static DateTimeOffset? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var culture in DateCultures)
            if (DateTimeOffset.TryParse(text.Trim(), culture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)) return date;
        return ParseSpanishDate(text.Trim());
    }

    // "vie, 13 nov 2026 08:00:00 +0100": the day of the week is ignored and the month is read by its first three letters,
    // so the reading does not depend on how this PC writes the names of days and months.
    private static DateTimeOffset? ParseSpanishDate(string text)
    {
        try
        {
            if (NumericDate.Match(text) is not { Success: true } match) return null;
            var name = match.Groups[2].Value.ToLowerInvariant();
            var month = Array.IndexOf(SpanishMonths, name.Length >= 3 ? name[..3] : name) + 1;
            if (month == 0) return null;
            var zone = match.Groups[7].Value;
            var offset = TimeSpan.Zero;
            if (zone.Length == 5 && (zone[0] is '+' or '-')
                && int.TryParse(zone.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
                && int.TryParse(zone.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
                offset = new TimeSpan(hours, minutes, 0) * (zone[0] == '-' ? -1 : 1);
            var local = new DateTime(int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture), month, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture),
                match.Groups[6].Success ? int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture) : 0);
            return new DateTimeOffset(local, offset).ToUniversalTime();
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or RegexMatchTimeoutException) { return null; }
    }

    // "Headline - Source" is a headline of its own: the name of the source goes.
    internal static string TrimSourceSuffix(string title, string source)
    {
        if (source.Length == 0) return title;
        foreach (var separator in new[] { " - ", " \u2013 ", " | ", " \u2014 " })
            if (title.EndsWith(separator + source, StringComparison.OrdinalIgnoreCase) && title.Length > separator.Length + source.Length)
                return title[..^(separator.Length + source.Length)].TrimEnd();
        return title;
    }

    // The text of a feed, read with the encoding it declares (the header, else its XML declaration), UTF-8 when it says nothing.
    internal static string DecodeFeed(byte[] bytes, int length, string? charset)
    {
        var declared = length > 0 ? DeclaredEncoding(bytes, Math.Min(length, 200)) : null;
        var encoding = FindEncoding(charset) ?? FindEncoding(declared) ?? Encoding.UTF8;
        var text = encoding.GetString(bytes, 0, length);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    private static string? DeclaredEncoding(byte[] bytes, int length)
    {
        try { return DeclaredEncodingPattern.Match(Encoding.ASCII.GetString(bytes, 0, length)) is { Success: true } match ? match.Groups[1].Value : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private static Encoding? FindEncoding(string? name)
    {
        name = name?.Trim().Trim('"', '\'');
        if (string.IsNullOrEmpty(name)) return null;
        if (name.Equals("utf-8", StringComparison.OrdinalIgnoreCase)) return Encoding.UTF8;
        if (name.Equals("iso-8859-1", StringComparison.OrdinalIgnoreCase) || name.Equals("latin1", StringComparison.OrdinalIgnoreCase)) return Encoding.Latin1;
        try { return Encoding.GetEncoding(name); }
        catch (ArgumentException) { return null; }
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

    internal static bool TryResolveImageUri(string? address, Uri feedUri, out Uri image)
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
            return DecodeFeed(buffer.GetBuffer(), (int)buffer.Length, response.Content.Headers.ContentType?.CharSet);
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
