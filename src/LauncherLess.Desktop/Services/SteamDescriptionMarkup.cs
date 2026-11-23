using HtmlAgilityPack;
using System.Net;
using System.Text;

namespace LauncherLess.Desktop.Services;

internal static class SteamDescriptionMarkup
{
    private static readonly string[] CdnHosts =
    [
        "shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", "shared.cloudflare.steamstatic.com",
        "cdn.akamai.steamstatic.com", "cdn.fastly.steamstatic.com", "cdn.cloudflare.steamstatic.com",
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
            AppendImage(output, Asset(node.GetAttributeValue("src", "")), node.GetAttributeValue("alt", ""));
            return;
        }
        if (name == "video")
        {
            var poster = Asset(node.GetAttributeValue("poster", ""));
            var source = videos ? node.Elements("source").Select(item => Asset(item.GetAttributeValue("src", "")))
                .FirstOrDefault(value => value is not null) ?? Asset(node.GetAttributeValue("src", "")) : null;
            if (source is null) AppendImage(output, poster, "");
            else output.Append("<video controls muted playsinline preload='none' src='").Append(WebUtility.HtmlEncode(source))
                .Append("' poster='").Append(WebUtility.HtmlEncode(poster ?? "")).Append("'></video>");
            return;
        }

        var keep = name is "p" or "div" or "ul" or "ol" or "li" or "strong" or "b" or "em" or "i" or "u"
            or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "blockquote" or "pre";
        if (keep) output.Append('<').Append(name).Append('>');
        foreach (var child in node.ChildNodes) Append(child, output, videos, depth + 1);
        if (keep) output.Append("</").Append(name).Append('>');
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
