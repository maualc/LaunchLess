using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private IReadOnlyList<LibraryFilterPreset> _consoleCustomPresets = [];
    private HashSet<string> _consoleHiddenSmartPresetIds = new(StringComparer.OrdinalIgnoreCase);
    private LibraryFilterPreset? _activeConsolePreset;
    private IReadOnlyDictionary<string, string> _consoleControllerPreferences = new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<long, HashSet<long>> _consoleCollectionsById = new Dictionary<long, HashSet<long>>();
    private bool _consolePresetsLoaded;

    internal LibraryFilterPreset? ActiveConsolePreset => _activeConsolePreset;

    private IReadOnlyList<LibraryFilterPreset> GetConsolePinnedPresets()
    {
        var list = new List<LibraryFilterPreset>(10);
        foreach (var smart in LibraryFilterPresetStore.CreateDefaultSmartPresets())
        {
            if (!_consoleHiddenSmartPresetIds.Contains(smart.Id) && smart.AppliesTo(isConsole: true))
                list.Add(smart);
        }
        foreach (var custom in _consoleCustomPresets)
        {
            if (custom.IsPinned && custom.AppliesTo(isConsole: true))
                list.Add(custom);
        }
        return list;
    }

    private async Task EnsureConsolePresetsLoadedAsync()
    {
        if (_consolePresetsLoaded) return;
        _consolePresetsLoaded = true;
        try
        {
            var (custom, hiddenSmart, ctrlPrefs, cols) = await Task.Run(async () =>
            {
                List<LibraryFilterPreset> loaded;
                try { loaded = await LibraryFilterPresetStore.LoadCustomAsync(_store); }
                catch (InvalidOperationException) { loaded = []; }
                var hidden = await LibraryFilterPresetStore.LoadHiddenSmartPresetIdsAsync(_store);
                var prefs = await _store.GetControllerPreferencesAsync();
                var sidebarCols = await _store.GetSidebarCollectionsAsync();
                return (loaded, hidden, prefs, sidebarCols);
            });
            if (_closed) return;
            _consoleCustomPresets = custom;
            _consoleHiddenSmartPresetIds = hiddenSmart;
            _consoleControllerPreferences = ctrlPrefs;
            _consoleCollectionsById = cols.ToDictionary(
                c => c.Id,
                c => c.GameIds is HashSet<long> hs ? hs : new HashSet<long>(c.GameIds));
            if (_screen == "Biblioteca" && _detail is null && _modal is null)
                Render();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("ControllerWindow.SavedFilters", "Could not load Console saved presets", ex);
        }
    }

    private void InvalidateConsolePresetsCache()
    {
        _consolePresetsLoaded = false;
        _ = EnsureConsolePresetsLoadedAsync();
    }

    internal bool CycleConsoleLibraryPreset(int delta)
    {
        if (_screen != "Biblioteca" || _detail is not null || _modal is not null || _searchOpen || _achievementPage)
            return false;

        var pinned = GetConsolePinnedPresets();
        // Cycle list: [null ("All"), pinned[0], pinned[1], ...]
        var total = pinned.Count + 1;
        if (total <= 1) return false;

        var currentIdx = 0;
        if (_activeConsolePreset is not null)
        {
            for (var i = 0; i < pinned.Count; i++)
            {
                if (string.Equals(pinned[i].Id, _activeConsolePreset.Id, StringComparison.OrdinalIgnoreCase))
                {
                    currentIdx = i + 1;
                    break;
                }
            }
        }

        var nextIdx = (currentIdx + (delta >= 0 ? 1 : total - 1)) % total;
        var nextPreset = nextIdx == 0 ? null : pinned[nextIdx - 1];
        ApplyConsolePresetInMemory(nextPreset);
        _notice.Text = nextPreset?.Name ?? LocalizationService.Translate("Todos");
        PlayConsoleSound(UiSound.Navigate);
        return true;
    }

    private void AddConsoleQuickPresetsToFilterPopup(StackPanel panel, ref Button? selectedOption)
    {
        if (!_consolePresetsLoaded) _ = EnsureConsolePresetsLoadedAsync();
        var pinnedPresets = GetConsolePinnedPresets();
        var hltbMap = _vm.HltbIndex?.CachedEstimateCount > 0 ? _vm.HltbIndex.BuildMainMinutesMap() : null;
        var eval = LibraryFilterEngine.EvaluateAll(
            _games,
            pinnedPresets,
            activePreset: null,
            collectionMembershipsById: _consoleCollectionsById,
            controllerPreferences: _consoleControllerPreferences,
            includePartialControllerSupport: _partial,
            isConsole: true,
            consoleCompatibleOnly: _libraryCompatibleOnly,
            hltbMainMinutesByGame: hltbMap);

        var header = Text(LocalizationService.TranslateKey("ConsoleQuickViewsSectionTitle"), 20);
        header.Margin = new Thickness(4, 14, 0, 8);
        header.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(header);

        void AddPresetRow(string tag, string label, int count, LibraryFilterPreset? preset, bool isActive, ref Button? selected)
        {
            var text = $"{label} ({count})" + (isActive ? "  ✓" : "");
            var option = Button(text, () =>
            {
                Dismiss();
                ApplyConsolePresetInMemory(preset);
            }, translate: false);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(option, UsesModernConsolePresentation);
            option.MinHeight = 56;
            option.Margin = new Thickness(0, 0, 0, 6);
            option.Tag = tag;
            System.Windows.Automation.AutomationProperties.SetName(option, $"{label} ({count})");
            if (isActive && _activeConsolePreset is not null) selected = option;
            panel.Children.Add(option);
        }

        AddPresetRow("library-quick-preset:all", LocalizationService.Translate("Todos"), eval.AllVisibleCount, null, _activeConsolePreset is null, ref selectedOption);
        foreach (var preset in pinnedPresets)
        {
            var captured = preset;
            var isActive = _activeConsolePreset is not null
                && string.Equals(_activeConsolePreset.Id, preset.Id, StringComparison.OrdinalIgnoreCase);
            AddPresetRow("library-quick-preset:" + preset.Id, preset.Name, eval.CountsByPresetId.GetValueOrDefault(preset.Id), captured, isActive, ref selectedOption);
        }
    }

    internal void ApplyConsolePresetInMemory(LibraryFilterPreset? preset)
    {
        _activeConsolePreset = preset;
        _filter = preset is null ? new ControllerFilter("current", "Biblioteca") : preset.ToV1();
        _page = 0;
        _focusedGame = null;
        Render();
    }

    private List<Game> GetConsoleLibraryGames()
    {
        if (_activeConsolePreset is not null)
        {
            var hltbMap = _vm.HltbIndex?.CachedEstimateCount > 0 ? _vm.HltbIndex.BuildMainMinutesMap() : null;
            var eval = LibraryFilterEngine.EvaluateAll(
                _games,
                [],
                activePreset: _activeConsolePreset,
                collectionMembershipsById: _consoleCollectionsById,
                controllerPreferences: _consoleControllerPreferences,
                includePartialControllerSupport: _partial,
                isConsole: true,
                consoleCompatibleOnly: _libraryCompatibleOnly,
                hltbMainMinutesByGame: hltbMap);
            return eval.FilteredGames.ToList();
        }

        return OrderConsoleLibraryGames(_games);
    }

    private List<Game> OrderConsoleLibraryGames(IEnumerable<Game> source)
    {
        var list = source as IReadOnlyList<Game> ?? source.ToList();
        if (_activeConsolePreset is not null)
            return LibraryFilterEngine.SortGames(list, _activeConsolePreset.Sort, _activeConsolePreset.SortDescending).ToList();

        if (_filter.Id != "current" || !string.Equals(_filter.Sort, "Title", StringComparison.Ordinal))
            return LibraryFilterEngine.SortGames(list, _filter.Sort, descending: false).ToList();

        return list.OrderByDescending(game => game.PlaytimeSeconds)
            .ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
