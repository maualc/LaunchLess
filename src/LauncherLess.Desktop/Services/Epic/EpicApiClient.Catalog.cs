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
        if (!json.RootElement.TryGetProperty(item.CatalogItemId, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        var categories = value.TryGetProperty("categories", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(c => Text(c, "path")).Where(c => c.Length > 0).ToArray() : [];
        string? managedBy = null;
        if (value.TryGetProperty("customAttributes", out var attributes))
        {
            if (attributes.TryGetProperty("ThirdPartyManagedApp", out var managed)) managedBy = Text(managed, "value");
            if (attributes.TryGetProperty("partnerLinkType", out var partner) && Text(partner, "value") == "ubisoft") managedBy = "Ubisoft Connect";
        }
        var images = value.TryGetProperty("keyImages", out var imageList) && imageList.ValueKind == JsonValueKind.Array
            ? imageList.EnumerateArray().Select(i => new EpicImage(Text(i, "type"), Text(i, "url"))).Where(i => Uri.TryCreate(i.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https").ToArray() : [];
        return new EpicCatalogItem(Text(value, "title"), categories, value.TryGetProperty("mainGameItem", out var main) && main.ValueKind == JsonValueKind.Object, managedBy, images);
    }

    public static bool IsLibraryApplication(EpicLibraryItem item) => item.AppName.Length > 0 && item.Namespace.Length > 0 && item.CatalogItemId.Length > 0 && item.Namespace != "ue" && item.SandboxType != "PRIVATE";

    public static bool IsPlayableCatalogItem(EpicCatalogItem item) => item.Categories.Contains("applications", StringComparer.Ordinal)
        && !item.Categories.Any(c => c is "digitalextras" or "plugins" or "plugins/engine" or "mods")
        && (!item.IsAddon || item.Categories.Contains("addons/launchable", StringComparer.Ordinal));
}
