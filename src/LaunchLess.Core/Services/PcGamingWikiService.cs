using HtmlAgilityPack;
using LaunchLess.Desktop.Models;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LaunchLess.Desktop.Services;

internal static class PcGamingWikiService
{
    private static readonly Uri Site = new("https://www.pcgamingwiki.com/");
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
        DefaultRequestHeaders = { UserAgent = { new("LaunchLess", "1.0"), new("(+https://github.com/maualc/LaunchLess)") } }
    };

    internal sealed record Details(Uri Article, IReadOnlyDictionary<GameMetadataField, string> Fields,
        IReadOnlyList<Detail> Technical, IReadOnlyDictionary<string, string> SavePaths)
    {
        internal string? GetSavePaths(string? store) =>
            store is not null && SavePaths.TryGetValue(GetSavePathStore(store), out var paths)
                ? paths : SavePaths.GetValueOrDefault("Windows");
    }
    internal sealed record Detail(string LabelKey, string Value, bool TranslateValue = false)
    {
        internal KeyValuePair<string, string> ToDisplay() => new(LocalizationService.TranslateKey(LabelKey),
            TranslateValue ? LocalizationService.TranslateKey(Value) : Value);
    }

    internal static string? GetLookupTitle(Game? game, GameCopy? copy)
    {
        if (game is null || copy is not null && copy.GameId != game.Id) return null;
        var sourceTitle = copy is { Store: not ("Equipo" or "Emulador"), IsRetired: false }
            ? NormalizeTitle(copy.SourceTitle) : null;
        return sourceTitle ?? NormalizeTitle(game.Title);
    }

    private static string? NormalizeTitle(string title)
    {
        var normalized = Regex.Replace(title.Replace("™", "").Replace("®", "").Replace("©", ""), @"\s+", " ").Trim();
        return normalized.Length is > 0 and <= 240 ? normalized : null;
    }

    internal static async Task<Details?> GetDetailsAsync(string title, CancellationToken ct)
    {
        using var result = await GetArticleAsync(title, ct).ConfigureAwait(false);
        if (!IsMissingArticle(result.RootElement)) return ReadArticle(result.RootElement);

        using var search = await GetJsonAsync("action=opensearch&format=json&limit=8&redirects=resolve&search=" +
            Uri.EscapeDataString(title), ct).ConfigureAwait(false);
        var entries = search.RootElement;
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() < 2 || entries[1].ValueKind != JsonValueKind.Array)
            return null;
        var matches = entries[1].EnumerateArray()
            .Select(entry => entry.GetString())
            .Where(candidate => string.Equals(title, candidate, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (matches is not [{ } exactTitle] || exactTitle == title) return null;

        using var exact = await GetArticleAsync(exactTitle, ct).ConfigureAwait(false);
        return ReadArticle(exact.RootElement);
    }

    private static Task<JsonDocument> GetArticleAsync(string title, CancellationToken ct) =>
        GetJsonAsync("action=parse&format=json&formatversion=2&prop=text&redirects=1&page=" + Uri.EscapeDataString(title), ct);

    private static async Task<JsonDocument> GetJsonAsync(string query, CancellationToken ct)
    {
        using var response = await Http.GetAsync(new Uri(Site, "w/api.php?" + query), ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static bool IsMissingArticle(JsonElement root) => root.TryGetProperty("error", out var error)
        && error.TryGetProperty("code", out var code) && code.GetString() == "missingtitle";

    private static Details? ReadArticle(JsonElement root)
    {
        if (root.TryGetProperty("error", out _))
        {
            if (IsMissingArticle(root)) return null;
            throw new HttpRequestException("PCGamingWiki could not return the requested article.");
        }
        if (!root.TryGetProperty("parse", out var page)
            || !page.TryGetProperty("title", out var name) || name.GetString() is not { Length: > 0 } canonicalTitle
            || !page.TryGetProperty("text", out var text) || text.GetString() is not { Length: > 0 } html) return null;

        return ParseDetails(canonicalTitle, html);
    }

    internal static Details? ParseDetails(string title, string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var infobox = document.GetElementbyId("infobox-game");
        if (infobox is null) return null;
        foreach (var reference in document.DocumentNode.Descendants("sup").Where(node => node.HasClass("reference")).ToArray())
            reference.Remove();

        var fields = ReadInfobox(infobox);
        var technical = new List<Detail>();
        AddVideo(technical, document.GetElementbyId("table-settings-video"));
        var languages = document.GetElementbyId("table-l10n");
        AddDetail(technical, "PcGamingWikiAudio", ReadLanguages(languages, "audio"));
        AddDetail(technical, "PcGamingWikiSubtitles", ReadLanguages(languages, "sub"));
        var savePaths = ReadSavePaths(document.GetElementbyId("Save_game_data_location"));

        if (fields.Count == 0 && technical.Count == 0 && savePaths.Count == 0) return null;
        var article = new Uri(Site, "wiki/" + Uri.EscapeDataString(title.Replace(' ', '_')));
        return new(article, fields, technical, savePaths);
    }

    private static Dictionary<GameMetadataField, string> ReadInfobox(HtmlNode infobox)
    {
        var fields = new Dictionary<GameMetadataField, string>();
        var developers = new List<string>();
        var publishers = new List<string>();
        var section = "";
        foreach (var row in infobox.Descendants("tr"))
        {
            if (row.ChildNodes.FirstOrDefault(node => node.HasClass("template-infobox-header")) is { } heading)
                section = ReadText(heading);

            var label = ReadText(row.ChildNodes.FirstOrDefault(node => node.HasClass("template-infobox-type")));
            var cell = row.ChildNodes.FirstOrDefault(node => node.HasClass("template-infobox-info"));
            var value = ReadText(cell);
            if (value.Length == 0) continue;
            if (section == "Developers") developers.Add(value);
            if (section == "Publishers") publishers.Add(value);
            if (label == "Genres")
                fields.TryAdd(GameMetadataField.Genres, string.Join("\n", value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)));
            if (section == "Release dates" && label == "Windows"
                && DateOnly.TryParseExact(value, ["MMMM d, yyyy", "d MMMM yyyy", "yyyy-MM-dd"],
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                fields.TryAdd(GameMetadataField.ReleaseDate, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (section == "Reception" && label == "Metacritic"
                && cell!.Descendants("a").Any(link => link.GetAttributeValue("href", "").Contains("platform=pc", StringComparison.OrdinalIgnoreCase))
                && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var score) && score is >= 0 and <= 100)
                fields.TryAdd(GameMetadataField.ProviderRating, value);
        }
        if (developers.Count > 0) fields.Add(GameMetadataField.Developers, string.Join("\n", developers.Distinct()));
        if (publishers.Count > 0) fields.Add(GameMetadataField.Publishers, string.Join("\n", publishers.Distinct()));
        return fields;
    }

    private static void AddVideo(List<Detail> details, HtmlNode? table)
    {
        foreach (var row in Rows(table))
        {
            var label = ReadText(row.Element("th")) switch
            {
                "Ultra-widescreen" => "PcGamingWikiUltrawide",
                "4K Ultra HD" => "PcGamingWiki4K",
                "High dynamic range display (HDR)" => "PcGamingWikiHdr",
                _ => null
            };
            if (label is null) continue;
            var cell = row.ChildNodes.FirstOrDefault(node => node.HasClass("table-settings-video-body-rating"));
            var status = SupportState(cell) switch
            {
                "true" or "always-on" => "PcGamingWikiNative",
                "false" => "PcGamingWikiUnavailable",
                "limited" => "PcGamingWikiLimited",
                "hackable" => "PcGamingWikiWorkaround",
                _ => null
            };
            if (status is not null) details.Add(new(label, status, TranslateValue: true));
        }
    }

    private static IEnumerable<string> ReadLanguages(HtmlNode? table, string mode) =>
        Rows(table).Where(row => SupportState(row.ChildNodes.FirstOrDefault(node => node.HasClass("table-l10n-body-rating-" + mode)))
            is "true" or "always-on").Select(row => ReadText(row.Element("th")));

    private static IReadOnlyDictionary<string, string> ReadSavePaths(HtmlNode? heading)
    {
        // Configuration and save locations share the same table ID. Restrict the lookup to the save section.
        var section = heading?.AncestorsAndSelf().FirstOrDefault(node => node.Name is "h2" or "h3" or "h4");
        if (section?.ParentNode?.HasClass("mw-heading") == true) section = section.ParentNode;
        for (var node = section?.NextSibling; node is not null; node = node.NextSibling)
        {
            if (node.Name is "h2" or "h3" or "h4" || node.HasClass("mw-heading")) break;
            var table = node.DescendantsAndSelf("table").FirstOrDefault(table => table.Id == "table-gamedata");
            if (table is null) continue;
            return Rows(table)
                .Select(row => (Store: GetSavePathStore(ReadText(row.Element("th"))),
                    Paths: row.Descendants("span").Where(span => span.HasClass("template-infotable-monospace"))))
                .SelectMany(row => row.Paths.Select(span => (row.Store, Path: ReadText(span))))
                .Where(entry => entry.Store.Length > 0 && entry.Path.Length > 0)
                .GroupBy(entry => entry.Store, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => string.Join("\n", group.Select(entry => entry.Path).Distinct()),
                    StringComparer.OrdinalIgnoreCase);
        }
        return new Dictionary<string, string>();
    }

    private static string GetSavePathStore(string label) => label switch
    {
        "Epic Games" or "Epic Games Store" or "Epic Games Launcher" => "Epic",
        "GOG.com" or "GOG Galaxy" => "GOG",
        "Amazon Games" or "Amazon Games App" => "Amazon",
        "EA app" or "Origin" => "EA",
        "Ubisoft Connect" or "Uplay" => "Ubisoft",
        "Battle.net" or "Blizzard Battle.net" => "BattleNet",
        "Rockstar Games Launcher" or "Rockstar Games Social Club" => "Rockstar",
        "Microsoft Store" or "Xbox app" or "PC Game Pass" => "Xbox",
        "itch.io" or "Itch" => "Itch",
        _ => label
    };

    private static IEnumerable<HtmlNode> Rows(HtmlNode? table) => table?.Descendants("tr") ?? [];

    private static string? SupportState(HtmlNode? cell) => cell?.Descendants()
        .SelectMany(node => node.GetClasses())
        .FirstOrDefault(name => name.StartsWith("tickcross-", StringComparison.Ordinal))?["tickcross-".Length..];

    private static string ReadText(HtmlNode? node) => node is null
        ? "" : Regex.Replace(HtmlEntity.DeEntitize(node.InnerText), @"\s+", " ").Trim();

    private static void AddDetail(List<Detail> details, string label, IEnumerable<string> values)
    {
        var items = values.Where(value => value.Length > 0).Distinct().ToArray();
        if (items.Length > 0) details.Add(new(label, string.Join(", ", items)));
    }
}
