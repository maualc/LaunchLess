using LauncherLess.Desktop.Models.Epic;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Epic;

public sealed partial class EpicApiClient
{
    public async Task<EpicCatalogItem?> GetCatalogAsync(EpicSession session, EpicLibraryItem item, CancellationToken ct = default)
    {
        var uri = new Uri(_options.CatalogService, $"catalog/api/shared/namespace/{Uri.EscapeDataString(item.Namespace)}/bulk/items?id={Uri.EscapeDataString(item.CatalogItemId)}&country=ES&locale=es-ES&includeMainGameDetails=true");
        using var request = Authorized(uri, session);
        using var json = await SendJsonAsync(request, ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new EpicApiException(EpicFailure.Protocol,"Epic devolvió un catálogo incompatible.");
        if (!json.RootElement.TryGetProperty(item.CatalogItemId, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        var categories = value.TryGetProperty("categories", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(c => Text(c, "path")).Where(c => c.Length > 0).ToArray() : [];
        string? managedBy = null;
        if (value.TryGetProperty("customAttributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
        {
            if (attributes.TryGetProperty("ThirdPartyManagedApp", out var managed)) managedBy = Text(managed, "value");
            if (attributes.TryGetProperty("partnerLinkType", out var partner) && Text(partner, "value") == "ubisoft") managedBy = "Ubisoft Connect";
        }
        var images = value.TryGetProperty("keyImages", out var imageList) && imageList.ValueKind == JsonValueKind.Array
            ? imageList.EnumerateArray().Where(i=>i.ValueKind==JsonValueKind.Object).Select(i => new EpicImage(Text(i, "type"), Text(i, "url"), Number(i,"width"), Number(i,"height"))).Where(i => Uri.TryCreate(i.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https").ToArray() : [];
        return new EpicCatalogItem(Text(value, "title"), categories, value.TryGetProperty("mainGameItem", out var main) && main.ValueKind == JsonValueKind.Object, managedBy, images);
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
