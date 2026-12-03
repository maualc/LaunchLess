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
        PlayConsoleSound(UiSound.Navigate);
        return true;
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

    private FrameworkElement RenderConsolePresetChipBar()
    {
        if (!_consolePresetsLoaded) _ = EnsureConsolePresetsLoadedAsync();

        var pinned = GetConsolePinnedPresets();
        var hltbMap = _vm.HltbIndex?.CachedEstimateCount > 0 ? _vm.HltbIndex.BuildMainMinutesMap() : null;
        var eval = LibraryFilterEngine.EvaluateAll(
            _games,
            pinned,
            activePreset: null,
            collectionMembershipsById: _consoleCollectionsById,
            controllerPreferences: _consoleControllerPreferences,
            includePartialControllerSupport: _partial,
            isConsole: true,
            consoleCompatibleOnly: _libraryCompatibleOnly,
            hltbMainMinutesByGame: hltbMap);

        var bar = new DockPanel { Margin = new Thickness(0, 6, 0, 8), LastChildFill = true };
        var ltHint = CreateConsoleChipHint("LT");
        DockPanel.SetDock(ltHint, Dock.Left);
        bar.Children.Add(ltHint);

        var rtHint = CreateConsoleChipHint("RT");
        DockPanel.SetDock(rtHint, Dock.Right);
        bar.Children.Add(rtHint);

        var strip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        strip.Children.Add(CreateConsolePresetChip(
            LocalizationService.Translate("Todos"),
            eval.AllVisibleCount,
            isActive: _activeConsolePreset is null,
            onClick: () => ApplyConsolePresetInMemory(null)));

        foreach (var preset in pinned)
        {
            var captured = preset;
            var isActive = _activeConsolePreset is not null && string.Equals(_activeConsolePreset.Id, preset.Id, StringComparison.OrdinalIgnoreCase);
            strip.Children.Add(CreateConsolePresetChip(
                preset.Name,
                eval.CountsByPresetId.GetValueOrDefault(preset.Id),
                isActive,
                onClick: () => ApplyConsolePresetInMemory(captured)));
        }

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = strip
        };
        bar.Children.Add(scroll);
        return bar;
    }

    private Button CreateConsolePresetChip(string label, int count, bool isActive, Action onClick)
    {
        var btn = RawButton($"{label} ({count})", onClick);
        btn.FontSize = 14;
        btn.Padding = new Thickness(12, 5, 12, 5);
        btn.Margin = new Thickness(0, 0, 8, 0);
        btn.MinHeight = 32;
        btn.Focusable = false;
        btn.IsTabStop = false;
        if (isActive)
        {
            btn.SetResourceReference(BackgroundProperty, "AccentBrush");
            btn.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            btn.SetResourceReference(BorderBrushProperty, "AccentBrush");
        }
        else
        {
            btn.SetResourceReference(BackgroundProperty, "SurfaceBrush");
            btn.SetResourceReference(ForegroundProperty, "TextBrush");
            btn.SetResourceReference(BorderBrushProperty, "LineBrush");
        }
        return btn;
    }

    private Border CreateConsoleChipHint(string label)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        border.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var text = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold };
        text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        border.Child = text;
        return border;
    }
}
