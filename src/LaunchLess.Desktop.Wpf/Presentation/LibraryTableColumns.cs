using System.Text.Json;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

public sealed record LibraryTableColumnSpec(
    string Id,
    string HeaderKey,
    string? SortKey,
    double DefaultWidth,
    double MinWidth,
    bool DefaultVisible,
    bool CanHide = true);

public sealed record LibraryTableColumnLayout(
    string Id,
    bool IsVisible,
    double Width,
    int Order);

/// <summary>
/// Configurable column catalog and preference serializer (library.table.columns.v1) for the virtualized Desktop Table view.
/// </summary>
public static class LibraryTableColumns
{
    public const string PreferenceKey = "library.table.columns.v1";

    public static readonly IReadOnlyList<LibraryTableColumnSpec> Catalog =
    [
        new("checkbox", "LibraryTableColSelect", null, 38, 34, true, CanHide: false),
        new("cover", "LibraryTableColCover", null, 46, 40, true, CanHide: true),
        new("title", "LibraryTableColTitle", "alphabetical", 270, 140, true, CanHide: false),
        new("stores", "LibraryTableColStores", "stores", 130, 80, true),
        new("installed", "LibraryTableColInstalled", "installed", 112, 80, true),
        new("status", "LibraryTableColStatus", "status", 128, 90, true),
        new("playtime", "LibraryTableColPlaytime", "playtime", 104, 72, true),
        new("lastPlayed", "LibraryTableColLastPlayed", "recent", 136, 95, true),
        new("hltb", "LibraryTableColHltb", "hltb", 96, 68, true),
        new("tags", "LibraryTableColTags", null, 155, 80, false),
        new("collections", "LibraryTableColCollections", null, 155, 80, false),
        new("favorite", "LibraryTableColFavorite", null, 84, 60, false),
        new("platform", "LibraryTableColPlatform", null, 110, 72, false),
        new("provenance", "LibraryTableColProvenance", null, 175, 110, false)
    ];

    public static IReadOnlyList<LibraryTableColumnLayout> CreateDefaults() =>
        Catalog.Select((spec, index) => new LibraryTableColumnLayout(spec.Id, spec.DefaultVisible, spec.DefaultWidth, index)).ToArray();

    public static LibraryTableColumnSpec? FindSpec(string id) =>
        Catalog.FirstOrDefault(spec => string.Equals(spec.Id, id, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<LibraryTableColumnLayout> Load(string? json)
    {
        var defaults = CreateDefaults();
        if (string.IsNullOrWhiteSpace(json)) return defaults;

        try
        {
            var saved = JsonSerializer.Deserialize<List<LibraryTableColumnLayout>>(json);
            if (saved is null || saved.Count == 0) return defaults;

            var byId = new Dictionary<string, LibraryTableColumnLayout>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in saved)
            {
                if (string.IsNullOrWhiteSpace(entry.Id)) continue;
                var spec = FindSpec(entry.Id);
                if (spec is null) continue;
                var width = double.IsFinite(entry.Width) ? Math.Clamp(entry.Width, spec.MinWidth, 900) : spec.DefaultWidth;
                var visible = !spec.CanHide || entry.IsVisible;
                byId[spec.Id] = new LibraryTableColumnLayout(spec.Id, visible, width, entry.Order);
            }

            var merged = new List<LibraryTableColumnLayout>(Catalog.Count);
            var nextOrder = byId.Count > 0 ? byId.Values.Max(c => c.Order) + 1 : 0;
            foreach (var spec in Catalog)
            {
                if (byId.TryGetValue(spec.Id, out var found))
                    merged.Add(found);
                else
                    merged.Add(new LibraryTableColumnLayout(spec.Id, spec.DefaultVisible, spec.DefaultWidth, nextOrder++));
            }

            return merged.OrderBy(c => c.Order).Select((c, i) => c with { Order = i }).ToArray();
        }
        catch (JsonException)
        {
            return defaults;
        }
    }

    public static string Serialize(IEnumerable<LibraryTableColumnLayout> layouts)
    {
        var normalized = layouts.OrderBy(item => item.Order).Select((item, index) => item with { Order = index }).ToArray();
        return JsonSerializer.Serialize(normalized);
    }

    public static string GetHeaderLabel(string columnId, string? activeSortKey = null, bool sortDescending = false)
    {
        var spec = FindSpec(columnId);
        if (spec is null) return columnId;
        var label = LocalizationService.TranslateKey(spec.HeaderKey);
        if (!string.IsNullOrEmpty(spec.SortKey) && string.Equals(spec.SortKey, activeSortKey, StringComparison.OrdinalIgnoreCase))
            label += sortDescending ? " ▼" : " ▲";
        return label;
    }
}
