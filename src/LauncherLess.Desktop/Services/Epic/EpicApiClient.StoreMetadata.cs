using LauncherLess.Desktop.Models.Epic;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Epic;

public sealed partial class EpicApiClient
{
    private const string StoreMetadataQuery = """
        query LauncherLessStoreMetadata($sandboxId: String!, $locale: String!) {
          Product {
            sandbox(sandboxId: $sandboxId) {
              configuration(locale: $locale) {
                ... on StoreConfiguration {
                  shortDescription
                  developerDisplayName
                  publisherDisplayName
                  pcReleaseDate
                  effectiveDate
                  tags(locale: $locale) { name groupName }
                }
              }
            }
          }
        }
        """;

    public async Task<EpicStoreMetadata> GetStoreMetadataAsync(EpicSession session, EpicLibraryItem item, CancellationToken ct = default)
    {
        using var json = await SendGraphQlAsync(session, StoreMetadataQuery,
            new { sandboxId = item.Namespace, locale = LocalizationService.CurrentCode }, ct,
            "Epic no permitió leer los metadatos de tienda. Se conservarán los datos anteriores.");
        var data = TryProperty(json.RootElement, "data");
        if (data.ValueKind != JsonValueKind.Object)
            throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una ficha de tienda incompleta. Se conservarán los datos anteriores.");
        var product = TryPath(data, "Product", "sandbox", "configuration");

        var description = FirstUsefulDescription(item.Title, CatalogText(product, "shortDescription"));
        var releaseDate = CatalogDate(CatalogText(product, "pcReleaseDate", "effectiveDate"))
            ?? CatalogDate(CatalogText(product, "effectiveDate"));
        var developer = CatalogText(product, "developerDisplayName");
        var publisher = CatalogText(product, "publisherDisplayName");
        var genres = ReadGenres(product, [], null);

        return new EpicStoreMetadata(description, releaseDate, genres,
            CleanOptional(developer), CleanOptional(publisher), ReadControllerSupport(product));
    }

    public static ControllerSupport ReadControllerSupport(JsonElement product)
    {
        var tags = TryProperty(product, "tags");
        if (tags.ValueKind != JsonValueKind.Array) return ControllerSupport.Unknown;
        var names = tags.EnumerateArray().Select(tag => CatalogText(tag, "name")?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Contains("Partial Controller Support")) return ControllerSupport.Partial;
        if (new[] { "Controller Support", "Full Controller Support", "Compatibilidad con mando", "Compatible con mando", "Compatibilidad con mandos", "Compatibilidad total con mando" }
            .Any(names.Contains)) return ControllerSupport.Full;
        return ControllerSupport.Unknown;
    }

    private static JsonElement TryProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return default;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return default;
    }

    private static JsonElement TryPath(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            element = TryProperty(element, name);
            if (element.ValueKind == JsonValueKind.Undefined) return default;
        }
        return element;
    }

    private static string? FirstUsefulDescription(string? title, params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            var cleaned = CleanDescription(candidate);
            if (string.IsNullOrWhiteSpace(cleaned) || string.Equals(cleaned, title?.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            return cleaned;
        }
        return null;
    }

    private static string? CleanOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
