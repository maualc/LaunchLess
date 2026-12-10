using HtmlAgilityPack;
using System.Net;
using System.Text;

namespace LaunchLess.Desktop.Services;

public static class SteamDescriptionMarkup
{
    private static readonly string[] CdnHosts =
    [
        "shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", "shared.cloudflare.steamstatic.com",
        "shared.steamstatic.com",
        "cdn.akamai.steamstatic.com", "cdn.fastly.steamstatic.com", "cdn.cloudflare.steamstatic.com",
        "cdn.steamstatic.com",
        "clan.akamai.steamstatic.com", "clan.fastly.steamstatic.com", "clan.cloudflare.steamstatic.com",
        "steamcdn-a.akamaihd.net", "media.steampowered.com"
    ];

    public static string Build(string html, bool videos)
    {
        if (string.IsNullOrWhiteSpace(html) || html.Length > 150_000) return string.Empty;
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var result = new StringBuilder();
        foreach (var node in doc.DocumentNode.ChildNodes) Append(node, result, videos, 0);
        return result.ToString();
    }

    private static void Append(HtmlNode node, StringBuilder output, bool videos, int depth)
    {
        if (depth > 30) return;
        if (node.NodeType == HtmlNodeType.Text)
        {
            output.Append(WebUtility.HtmlEncode(HtmlEntity.DeEntitize(node.InnerText)));
            return;
        }
        if (node.NodeType != HtmlNodeType.Element) return;

        var name = node.Name;
        if (name is "script" or "style" or "iframe" or "object" or "embed" or "svg" or "noscript") return;
        if (name is "br" or "hr") { output.Append('<').Append(name).Append('>'); return; }
        if (name == "img")
        {
            var source = Asset(node.GetAttributeValue("src", "")) ?? Asset(node.GetAttributeValue("data-src", ""));
            AppendImage(output, source, node.GetAttributeValue("alt", ""));
            return;
        }
        if (name == "video")
        {
            var poster = Asset(node.GetAttributeValue("poster", ""));
            var sources = videos
                ? node.Descendants("source").Select(item => Asset(item.GetAttributeValue("src", "")))
                    .Concat([Asset(node.GetAttributeValue("src", ""))])
                    .Where(value => value is not null)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
                : [];
            if (sources.Length == 0) AppendImage(output, poster, "");
            else
            {
                output.Append("<video autoplay muted loop playsinline disablepictureinpicture disableremoteplayback preload='auto'");
                if (poster is not null)
                    output.Append(" poster='").Append(WebUtility.HtmlEncode(poster)).Append('\'');
                if (node.GetAttributeValue("width", 0) is > 0 and <= 4096 and var width
                    && node.GetAttributeValue("height", 0) is > 0 and <= 4096 and var height)
                {
                    output.Append(" width='").Append(width).Append("' height='").Append(height).Append('\'');
                }
                output.Append('>');
                foreach (var source in sources)
                    output.Append("<source src='").Append(WebUtility.HtmlEncode(source!)).Append("'>");
                output.Append("</video>");
            }
            return;
        }

        var strike = name == "span" && node.GetClasses().Any(cls => string.Equals(cls, "bb_strike", StringComparison.OrdinalIgnoreCase));
        var tag = strike ? "s" : name;
        var keep = strike || name is "p" or "div" or "ul" or "ol" or "li" or "strong" or "b" or "em" or "i" or "u" or "s" or "del"
            or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote" or "pre";
        if (keep) output.Append('<').Append(tag).Append('>');
        foreach (var child in node.ChildNodes) Append(child, output, videos, depth + 1);
        if (keep) output.Append("</").Append(tag).Append('>');
    }

    private static void AppendImage(StringBuilder output, string? source, string alt)
    {
        if (source is null) return;
        output.Append("<img decoding='async' src='").Append(WebUtility.HtmlEncode(source))
            .Append("' alt='").Append(WebUtility.HtmlEncode(HtmlEntity.DeEntitize(alt))).Append("'>");
    }

    public static string? Asset(string value)
    {
        value = HtmlEntity.DeEntitize(value).Trim()
            .Replace("%CDN_HOST_MEDIA_SSL%", "steamcdn-a.akamaihd.net", StringComparison.Ordinal);
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            && uri.IsDefaultPort && uri.UserInfo.Length == 0
            && CdnHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase) ? uri.AbsoluteUri : null;
    }

    public static string ContentSources => string.Join(' ', CdnHosts.Select(host => "https://" + host));
}
