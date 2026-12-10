using System.Collections.ObjectModel;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.ViewModels;

public sealed record QuickFilterChipItem(
    string Id,
    string Label,
    int Count,
    bool IsActive,
    bool IsAll,
    bool IsCustom,
    LibraryFilterPreset? Preset)
{
    public string DisplayText => $"{Label} ({Count})";
}

public sealed partial class MainViewModel
{
    private LibraryFilterPreset? _activeQuickPreset;
    private IReadOnlyList<LibraryFilterPreset> _customSavedPresets = [];
    private HashSet<string> _hiddenSmartPresetIds = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string> _cachedControllerPreferences = new Dictionary<string, string>(StringComparer.Ordinal);
    private bool _cachedIncludePartialController = true;

    public ObservableCollection<QuickFilterChipItem> QuickFilterChips { get; } = new ResettableObservableCollection<QuickFilterChipItem>();

    public LibraryFilterPreset? ActiveQuickPreset => _activeQuickPreset;

    public bool HasActiveQuickPreset => _activeQuickPreset is not null;

    public IReadOnlyList<LibraryFilterPreset> CustomSavedPresets => _customSavedPresets;

    public async Task ReloadQuickFilterPresetsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var (custom, hiddenSmart, ctrlPrefs) = await Task.Run(async () =>
            {
                List<LibraryFilterPreset> loaded;
                try { loaded = await LibraryFilterPresetStore.LoadCustomAsync(_store, cancellationToken); }
                catch (InvalidOperationException) { loaded = []; }
                var hidden = await LibraryFilterPresetStore.LoadHiddenSmartPresetIdsAsync(_store, cancellationToken);
                var prefs = await _store.GetControllerPreferencesAsync();
                return (loaded, hidden, prefs);
            }, cancellationToken);

            _customSavedPresets = custom;
            _hiddenSmartPresetIds = hiddenSmart;
            _cachedControllerPreferences = ctrlPrefs;
            _cachedIncludePartialController = !string.Equals(ctrlPrefs.GetValueOrDefault("controller.partial"), "false", StringComparison.OrdinalIgnoreCase);

            if (_activeQuickPreset is not null && !_activeQuickPreset.IsBuiltIn)
                _activeQuickPreset = _customSavedPresets.FirstOrDefault(p => string.Equals(p.Id, _activeQuickPreset.Id, StringComparison.OrdinalIgnoreCase));

            RefreshQuickFilterChips();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("MainViewModel.SavedFilters", "Could not load saved filter presets", ex);
        }
    }

    public IReadOnlyList<LibraryFilterPreset> GetDesktopPinnedPresets()
    {
        var list = new List<LibraryFilterPreset>(12);
        foreach (var smart in LibraryFilterPresetStore.CreateDefaultSmartPresets())
        {
            if (!_hiddenSmartPresetIds.Contains(smart.Id) && smart.AppliesTo(isConsole: false))
                list.Add(smart);
        }
        foreach (var custom in _customSavedPresets)
        {
            if (custom.IsPinned && custom.AppliesTo(isConsole: false))
                list.Add(custom);
        }
        return list;
    }

    public void RefreshQuickFilterChips()
    {
        var pinned = GetDesktopPinnedPresets();
        var colById = BuildCollectionMembershipById();
        var hltbMap = HltbIndex?.CachedEstimateCount > 0 ? HltbIndex.BuildMainMinutesMap() : null;
        var eval = LibraryFilterEngine.EvaluateAll(
            _libraryGames,
            pinned,
            activePreset: null,
            collectionMembershipsById: colById,
            controllerPreferences: _cachedControllerPreferences,
            includePartialControllerSupport: _cachedIncludePartialController,
            isConsole: false,
            consoleCompatibleOnly: false,
            hltbMainMinutesByGame: hltbMap);

        var items = new List<QuickFilterChipItem>(pinned.Count + 1)
        {
            new(
                "__all__",
                LocalizationService.Translate("Todos"),
                eval.AllVisibleCount,
                IsActive: _activeQuickPreset is null && SelectedFilter == AllFilterId && SelectedCollection == LibraryStore.AllCollectionsId && string.IsNullOrWhiteSpace(SearchText),
                IsAll: true,
                IsCustom: false,
                Preset: null)
        };

        foreach (var preset in pinned)
        {
            var count = eval.CountsByPresetId.GetValueOrDefault(preset.Id);
            var active = _activeQuickPreset is not null && string.Equals(_activeQuickPreset.Id, preset.Id, StringComparison.OrdinalIgnoreCase);
            items.Add(new QuickFilterChipItem(preset.Id, preset.Name, count, active, IsAll: false, IsCustom: !preset.IsBuiltIn, Preset: preset));
        }

        Replace(QuickFilterChips, items);
        OnPropertyChanged(nameof(ActiveQuickPreset));
        OnPropertyChanged(nameof(HasActiveQuickPreset));
    }

    public async Task ApplyQuickFilterPresetAsync(LibraryFilterPreset? preset, CancellationToken cancellationToken = default)
    {
        _activeQuickPreset = preset;
        _controllerPreset = preset?.ToV1();
        if (preset is null)
        {
            _controllerPresetGames = null;
            ResetLibraryFilters();
            ApplyLibraryFilters();
            RefreshQuickFilterChips();
            await SaveSettingAsync(LibraryFilterPresetStore.DesktopLastPresetKey, "");
            return;
        }

        if (_cachedControllerPreferences.Count == 0 && preset.ControllerMode != ControllerFilterMode.Any)
        {
            _cachedControllerPreferences = await Task.Run(() => _store.GetControllerPreferencesAsync(), cancellationToken);
            _cachedIncludePartialController = !string.Equals(_cachedControllerPreferences.GetValueOrDefault("controller.partial"), "false", StringComparison.OrdinalIgnoreCase);
        }

        var colById = BuildCollectionMembershipById();
        var hltbMap = HltbIndex?.CachedEstimateCount > 0 ? HltbIndex.BuildMainMinutesMap() : null;
        var evaluated = LibraryFilterEngine.EvaluateAll(
            _libraryGames,
            [],
            activePreset: preset,
            collectionMembershipsById: colById,
            controllerPreferences: _cachedControllerPreferences,
            includePartialControllerSupport: _cachedIncludePartialController,
            isConsole: false,
            consoleCompatibleOnly: false,
            hltbMainMinutesByGame: hltbMap);

        _controllerPresetGames = evaluated.FilteredGames;
        ResetLibraryFilters();
        _selectedSort = preset.Sort switch
        {
            "Recent" or "recent" => "recent",
            "Playtime" or "playtime" => "playtime",
            "Hltb" or "hltb" => "hltb",
            _ => "alphabetical"
        };
        _sortDescending = preset.Sort is "Recent" or "Playtime" ? !preset.SortDescending : preset.SortDescending;
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(ActiveSortKey));
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(ActiveQuickPreset));
        OnPropertyChanged(nameof(HasActiveQuickPreset));
        ApplyLibraryFilters();
        RefreshQuickFilterChips();
        await SaveSettingAsync(LibraryFilterPresetStore.DesktopLastPresetKey, preset.Id);
    }

    public LibraryFilterPreset BuildPresetFromCurrentDesktopView(string name, bool isPinned = true)
    {
        var provider = SelectedCollection switch
        {
            SteamSourceFilter => "Steam",
            EpicSourceFilter => "Epic",
            GogSourceFilter => "GOG",
            EaSourceFilter => "EA",
            UbisoftSourceFilter => "Ubisoft",
            RockstarSourceFilter => "Rockstar",
            AmazonSourceFilter => "Amazon",
            BattleNetSourceFilter => "BattleNet",
            XboxSourceFilter => "Xbox",
            ItchSourceFilter => "Itch",
            _ => ""
        };
        long? collectionId = null;
        if (string.IsNullOrEmpty(provider) && SelectedCollection != LibraryStore.AllCollectionsId)
            collectionId = _sidebarCollections.FirstOrDefault(c => string.Equals(c.Name, SelectedCollection, StringComparison.OrdinalIgnoreCase))?.Id;

        IReadOnlyList<string>? statuses = SelectedFilter.StartsWith(CompletionStatusFilterPrefix, StringComparison.Ordinal)
            ? [SelectedFilter[CompletionStatusFilterPrefix.Length..]]
            : null;

        var sort = _selectedSort switch
        {
            "recent" => "Recent",
            "playtime" => "Playtime",
            "hltb" => "Hltb",
            _ => "Title"
        };

        return new LibraryFilterPreset(
            Guid.NewGuid().ToString("N"),
            name.Trim(),
            Version: 2,
            Search: SearchText.Trim(),
            Provider: provider,
            CollectionId: collectionId,
            Favorites: SelectedFilter == FavoritesFilterId,
            Installed: SelectedFilter == InstalledFilterId,
            Hidden: SelectedFilter == HiddenFilterId,
            Sort: sort,
            CompletionStatuses: statuses,
            SortDescending: _selectedSort is "recent" or "playtime" ? !_sortDescending : _sortDescending,
            IsPinned: isPinned,
            Scope: FilterSurfaceScope.Both);
    }

    public async Task<LibraryFilterPreset> SaveCurrentViewAsQuickPresetAsync(string name, bool pin = true, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (trimmed.Length is < 1 or > 80)
            throw new InvalidOperationException(LocalizationService.Translate("Usa un nombre de 1 a 80 caracteres."));

        var preset = BuildPresetFromCurrentDesktopView(trimmed, pin);
        var updated = _customSavedPresets.ToList();
        updated.Add(preset);
        await LibraryFilterPresetStore.SaveCustomAsync(_store, updated, cancellationToken);
        await ReloadQuickFilterPresetsAsync(cancellationToken);
        await ApplyQuickFilterPresetAsync(preset, cancellationToken);
        return preset;
    }

    public int EvaluatePresetMatchCount(LibraryFilterPreset preset)
    {
        var hltbMap = HltbIndex?.CachedEstimateCount > 0 ? HltbIndex.BuildMainMinutesMap() : null;
        var eval = LibraryFilterEngine.EvaluateAll(
            _libraryGames,
            [preset],
            activePreset: null,
            collectionMembershipsById: BuildCollectionMembershipById(),
            controllerPreferences: _cachedControllerPreferences,
            includePartialControllerSupport: _cachedIncludePartialController,
            isConsole: false,
            consoleCompatibleOnly: false,
            hltbMainMinutesByGame: hltbMap);
        return eval.CountsByPresetId.GetValueOrDefault(preset.Id);
    }

    private IReadOnlyDictionary<long, HashSet<long>> BuildCollectionMembershipById()
    {
        var map = new Dictionary<long, HashSet<long>>(_sidebarCollections.Count);
        foreach (var col in _sidebarCollections)
        {
            if (col.GameIds is HashSet<long> hs) map[col.Id] = hs;
            else map[col.Id] = [.. col.GameIds];
        }
        return map;
    }
}
