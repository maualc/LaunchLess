using System.Text.Json;
using System.Text.Json.Serialization;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public enum ControllerFilterMode
{
    Any = 0,
    CompatibleOnly = 1,
    VerifiedOnly = 2
}

public enum PlaytimeFilterMode
{
    Any = 0,
    NeverPlayed = 1,
    Played = 2
}

public enum FilterSurfaceScope
{
    Both = 0,
    DesktopOnly = 1,
    ConsoleOnly = 2
}

/// <summary>
/// Backward-compatible v2 library filter preset serialized under <c>library.controllerPresets</c>.
/// Reads v1 <see cref="ControllerFilter"/> payloads transparently and preserves unknown provider/sort/collection values.
/// </summary>
public sealed record LibraryFilterPreset(
    string Id,
    string Name,
    int Version = 2,
    string Search = "",
    string Provider = "",
    long? CollectionId = null,
    bool Favorites = false,
    bool Installed = false,
    bool Hidden = false,
    string Sort = "Title",
    IReadOnlyList<string>? Providers = null,
    IReadOnlyList<long>? CollectionIds = null,
    IReadOnlyList<string>? Tags = null,
    bool TagsMatchAll = false,
    IReadOnlyList<string>? CompletionStatuses = null,
    ControllerFilterMode ControllerMode = ControllerFilterMode.Any,
    PlaytimeFilterMode PlaytimeMode = PlaytimeFilterMode.Any,
    int? HltbMaxMinutes = null,
    int? HltbMinMinutes = null,
    bool IncludeWithoutHltb = false,
    bool SortDescending = false,
    bool IsPinned = true,
    FilterSurfaceScope Scope = FilterSurfaceScope.Both,
    LinuxPlayabilityFilterMode LinuxPlayability = LinuxPlayabilityFilterMode.Any)
{
    [JsonIgnore]
    public bool IsBuiltIn { get; init; }

    public IReadOnlyList<string> EffectiveProviders =>
        Providers is { Count: > 0 }
            ? Providers
            : (!string.IsNullOrWhiteSpace(Provider) ? [Provider] : []);

    public IReadOnlyList<long> EffectiveCollectionIds =>
        CollectionIds is { Count: > 0 }
            ? CollectionIds
            : (CollectionId.HasValue ? [CollectionId.Value] : []);

    public bool HasV2Extensions =>
        (Providers is { Count: > 0 })
        || (CollectionIds is { Count: > 0 })
        || (Tags is { Count: > 0 })
        || TagsMatchAll
        || (CompletionStatuses is { Count: > 0 })
        || ControllerMode != ControllerFilterMode.Any
        || PlaytimeMode != PlaytimeFilterMode.Any
        || HltbMaxMinutes.HasValue
        || HltbMinMinutes.HasValue
        || IncludeWithoutHltb
        || SortDescending
        || !IsPinned
        || Scope != FilterSurfaceScope.Both
        || LinuxPlayability != LinuxPlayabilityFilterMode.Any;

    public static LibraryFilterPreset FromV1(ControllerFilter filter) => new(
        filter.Id,
        filter.Name,
        Version: filter.Version,
        Search: filter.Search,
        Provider: filter.Provider,
        CollectionId: filter.CollectionId,
        Favorites: filter.Favorites,
        Installed: filter.Installed,
        Hidden: filter.Hidden,
        Sort: filter.Sort,
        IsPinned: true,
        Scope: FilterSurfaceScope.Both);

    public ControllerFilter ToV1() => new(
        Id,
        Name,
        Version: Version == 1 ? 1 : 1,
        Search: Search,
        Provider: !string.IsNullOrWhiteSpace(Provider) ? Provider : (Providers is { Count: > 0 } ? Providers[0] : ""),
        CollectionId: CollectionId ?? (CollectionIds is { Count: > 0 } ? CollectionIds[0] : null),
        Favorites: Favorites,
        Installed: Installed,
        Hidden: Hidden,
        Sort: Sort);

    public bool AppliesTo(bool isConsole) => Scope switch
    {
        FilterSurfaceScope.DesktopOnly => !isConsole,
        FilterSurfaceScope.ConsoleOnly => isConsole,
        _ => true
    };
}

/// <summary>
/// Reads and writes v1/v2 saved library presets under <c>library.controllerPresets</c>
/// plus built-in smart quick-filter chips.
/// </summary>
public static class LibraryFilterPresetStore
{
    public const string PreferenceKey = "library.controllerPresets";
    public const string HiddenSmartPresetsKey = "library.hiddenSmartPresets";
    public const string DesktopLastPresetKey = "desktop.library.lastPreset";
    public const string ConsoleLastPresetKey = "controller.lastPreset";

    public const string SmartInstalledId = "smart:installed";
    public const string SmartPlanToPlayId = "smart:backlog";
    public const string SmartInstalledControllerBacklogId = "smart:installed-controller-backlog";
    public const string SmartShortHltbId = "smart:short-hltb";
    public const string SmartFavoritesId = "smart:favorites";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static IReadOnlyList<LibraryFilterPreset> CreateDefaultSmartPresets() =>
    [
        new LibraryFilterPreset(
            SmartInstalledId,
            LocalizationService.TranslateKey("QuickFilterInstalled"),
            Installed: true,
            IsPinned: true) { IsBuiltIn = true },
        new LibraryFilterPreset(
            SmartPlanToPlayId,
            LocalizationService.TranslateKey("QuickFilterPlanToPlay"),
            CompletionStatuses: [GameCompletionStatus.PlanToPlay],
            IsPinned: true) { IsBuiltIn = true },
        new LibraryFilterPreset(
            SmartInstalledControllerBacklogId,
            LocalizationService.TranslateKey("QuickFilterInstalledControllerBacklog"),
            Installed: true,
            CompletionStatuses: [GameCompletionStatus.PlanToPlay],
            ControllerMode: ControllerFilterMode.CompatibleOnly,
            IsPinned: true) { IsBuiltIn = true },
        new LibraryFilterPreset(
            SmartShortHltbId,
            LocalizationService.TranslateKey("QuickFilterShortHltb"),
            HltbMaxMinutes: 300,
            IncludeWithoutHltb: false,
            IsPinned: true) { IsBuiltIn = true },
        new LibraryFilterPreset(
            SmartFavoritesId,
            LocalizationService.TranslateKey("QuickFilterFavorites"),
            Favorites: true,
            IsPinned: true) { IsBuiltIn = true }
    ];

    public static List<LibraryFilterPreset> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var raw = JsonSerializer.Deserialize<List<LibraryFilterPreset>>(json, JsonOptions) ?? [];
            return raw
                .Where(p => p.Version is 1 or 2 && !string.IsNullOrWhiteSpace(p.Id) && p.Id.Length <= 64 && !string.IsNullOrWhiteSpace(p.Name) && p.Name.Length <= 80)
                .Take(100)
                .ToList();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Los filtros guardados no se pueden leer. Restáuralos desde una copia de seguridad.");
        }
    }

    public static string Serialize(IEnumerable<LibraryFilterPreset> presets)
    {
        var list = presets.Where(p => !p.IsBuiltIn).Take(100).ToList();
        return JsonSerializer.Serialize(list);
    }

    public static async Task<List<LibraryFilterPreset>> LoadCustomAsync(LibraryStore store, CancellationToken ct = default)
    {
        var json = await store.GetPreferenceAsync(PreferenceKey, ct);
        return Deserialize(json);
    }

    public static Task SaveCustomAsync(LibraryStore store, IEnumerable<LibraryFilterPreset> presets, CancellationToken ct = default) =>
        store.SetPreferenceAsync(PreferenceKey, Serialize(presets), ct);

    public static async Task<HashSet<string>> LoadHiddenSmartPresetIdsAsync(LibraryStore store, CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(HiddenSmartPresetsKey, ct);
        if (string.IsNullOrWhiteSpace(raw)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static Task SaveHiddenSmartPresetIdsAsync(LibraryStore store, IEnumerable<string> hiddenIds, CancellationToken ct = default) =>
        store.SetPreferenceAsync(HiddenSmartPresetsKey, string.Join(",", hiddenIds.Distinct(StringComparer.OrdinalIgnoreCase)), ct);
}
