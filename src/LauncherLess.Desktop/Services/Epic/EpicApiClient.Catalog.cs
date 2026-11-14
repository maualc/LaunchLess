using LauncherLess.Desktop.Models.Epic;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Epic;

public sealed partial class EpicApiClient
{
    public async Task<EpicCatalogItem?> GetCatalogAsync(EpicSession session, EpicLibraryItem item, CancellationToken ct = default)
    {
        var uri = new Uri(_options.CatalogService, $"catalog/api/shared/namespace/{Uri.EscapeDataString(item.Namespace)}/bulk/items?id={Uri.EscapeDataString(item.CatalogItemId)}&country=ES&locale={Uri.EscapeDataString(LocalizationService.CurrentCode)}&includeMainGameDetails=true");
        using var request = Authorized(uri, session);
        using var json = await SendJsonAsync(request, ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new EpicApiException(EpicFailure.Protocol,"Epic devolvió un catálogo incompatible.");
        if (!json.RootElement.TryGetProperty(item.CatalogItemId, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        var categories = Property(value, "categories") is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Select(c => Text(c, "path")).Where(c => c.Length > 0).ToArray() : [];
        string? managedBy = null;
        var attributes = Property(value, "customAttributes");
        if (attributes is { } customAttributes && customAttributes.ValueKind == JsonValueKind.Object)
        {
            if (customAttributes.TryGetProperty("ThirdPartyManagedApp", out var managed)) managedBy = Text(managed, "value");
            if (customAttributes.TryGetProperty("partnerLinkType", out var partner) && Text(partner, "value") == "ubisoft") managedBy = "Ubisoft Connect";
        }
        var images = Property(value, "keyImages") is { ValueKind: JsonValueKind.Array } imageList
            ? imageList.EnumerateArray().Where(i=>i.ValueKind==JsonValueKind.Object).Select(i => new EpicImage(Text(i, "type"), Text(i, "url"), Number(i,"width"), Number(i,"height"))).Where(i => Uri.TryCreate(i.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https").ToArray() : [];
        var title = Text(value, "title");
        var description = FirstUsefulDescription(title,
            CatalogText(value, "shortDescription"), CatalogText(attributes, "shortDescription"),
            CatalogText(value, "longDescription"), CatalogText(attributes, "longDescription"),
            CatalogText(value, "description"), CatalogText(attributes, "description"));
        var releaseDate = CatalogDate(CatalogText(value, "releaseDate", "pcReleaseDate", "originalReleaseDate")
            ?? CatalogText(attributes, "releaseDate", "pcReleaseDate", "originalReleaseDate")
            ?? CatalogText(value, "effectiveDate"));
        var genres = ReadGenres(value, categories, attributes);
        var developer = CatalogText(value, "developerDisplayName")
            ?? CatalogText(attributes, "developerDisplayName", "developerName")
            ?? CatalogText(value, "developer", "developers")
            ?? CatalogText(attributes, "developer");
        var publisher = CatalogText(value, "publisherDisplayName")
            ?? CatalogText(attributes, "publisherDisplayName", "publisherName")
            ?? CatalogText(value, "publisher", "publishers")
            ?? CatalogText(attributes, "publisher");
        return new EpicCatalogItem(title, categories,
            Property(value, "mainGameItem") is { ValueKind: JsonValueKind.Object }, managedBy, images,
            description, releaseDate, genres, developer, publisher);
    }

    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    private static string? CatalogText(JsonElement? element, params string[] names)
    {
        if (!element.HasValue || element.Value.ValueKind != JsonValueKind.Object) return null;
        var value = element.Value;
        foreach (var name in names)
        {
            var property = Property(value, name);
            if (property is null) continue;
            var text = TextValue(property.Value);
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        return null;
    }

    private static string? TextValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Object => new[] { "value", "name", "displayName", "localizedValue" }
            .Select(name => Property(element, name)).FirstOrDefault(property => property is not null) is { } nested
            ? TextValue(nested) : null,
        JsonValueKind.Array => string.Join("; ", element.EnumerateArray().Select(TextValue).Where(value => !string.IsNullOrWhiteSpace(value))),
        _ => null
    };

    private static string? CleanDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = Regex.Replace(value, "(?is)<(script|style)\\b[^>]*>.*?</\\1>", " ");
        text = Regex.Replace(text, "(?s)<[^>]*>", " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, "[\\t \\u00a0]+", " ");
        text = Regex.Replace(text, " *\\r?\\n *", Environment.NewLine).Trim();
        if (text.Length > 20_000) text = text[..20_000].TrimEnd();
        return text.Length == 0 ? null : text;
    }

    private static string? CatalogDate(string? value)
    {
        if (!DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var date)
            || date.Year < 1975 || date.Year > 2200) return null;
        return date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static IReadOnlyList<string>? ReadGenres(JsonElement value, IReadOnlyList<string> categories, JsonElement? attributes)
    {
        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var category in categories)
        {
            var parts = category.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length > 1 && (parts[0].Equals("genre", StringComparison.OrdinalIgnoreCase)
                || parts[0].Equals("genres", StringComparison.OrdinalIgnoreCase)))
                AddGenre(genres, parts[^1]);
        }
        if (Property(value, "tags") is { ValueKind: JsonValueKind.Array } tags)
        {
            foreach (var tag in tags.EnumerateArray())
            {
                var group = CatalogText(tag, "groupName", "group", "namespace");
                if (group?.Contains("genre", StringComparison.OrdinalIgnoreCase) == true)
                    AddGenre(genres, CatalogText(tag, "name", "value") ?? "");
            }
        }
        var customGenres = CatalogText(attributes, "genres", "genreNames", "genre");
        if (!string.IsNullOrWhiteSpace(customGenres))
            foreach (var genre in customGenres.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) AddGenre(genres, genre);
        return genres.Count == 0 ? null : genres.OrderBy(genre => genre, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void AddGenre(HashSet<string> genres, string value)
    {
        var genre = value.Trim().Replace('-', ' ').Replace('_', ' ');
        if (genre.Length > 0 && genre.Length <= 120) genres.Add(genre);
    }

    public static bool IsLibraryApplication(EpicLibraryItem item) => item.AppName.Length > 0 && item.Namespace.Length > 0 && item.CatalogItemId.Length > 0 && item.Namespace != "ue" && item.SandboxType != "PRIVATE";

    public static bool IsPlayableCatalogItem(EpicCatalogItem item) => item.Categories.Contains("applications", StringComparer.Ordinal)
        && !item.Categories.Any(c => c is "digitalextras" or "plugins" or "plugins/engine" or "mods")
        && (!item.IsAddon || item.Categories.Contains("addons/launchable", StringComparer.Ordinal));

    private static int Number(JsonElement value, string name) => value.TryGetProperty(name, out var number) && number.ValueKind==JsonValueKind.Number && number.TryGetInt32(out var result) ? result : 0;

    public async Task<IReadOnlyDictionary<string,long>> GetPlaytimeAsync(EpicSession session, CancellationToken ct = default)
    {
        using var request = Authorized(new Uri(_options.LibraryService, $"library/api/public/playtime/account/{Uri.EscapeDataString(session.AccountId)}/all"), session);
        using var json = await SendJsonAsync(request, ct);
        if (json.RootElement.ValueKind != JsonValueKind.Array) throw new EpicApiException(EpicFailure.Protocol, "Epic no devolvió contadores de tiempo válidos. Se conservan los anteriores.");
        var result = new Dictionary<string,long>(StringComparer.Ordinal);
        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new EpicApiException(EpicFailure.Protocol,"Epic devolvió un contador incompatible.");
            var artifact = Text(item, "artifactId");
            var account = Text(item, "accountId");
            if (artifact.Length == 0 || !item.TryGetProperty("totalTime", out var counter) || counter.ValueKind!=JsonValueKind.Number || !counter.TryGetInt64(out var seconds) || seconds < 0 || (account.Length > 0 && account != session.AccountId))
                throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió un contador incompatible. Se conservan las horas anteriores.");
            if (result.TryGetValue(artifact, out var old) && old != seconds) throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió contadores contradictorios. Se conservan las horas anteriores.");
            result[artifact] = seconds;
        }
        return result;
    }
}
