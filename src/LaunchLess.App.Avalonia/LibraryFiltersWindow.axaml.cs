using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record LibraryFilterSelection(LibraryFilterPreset? Preset, bool SaveNew);

internal sealed partial class LibraryFiltersWindow : Window
{
    private sealed record Choice(LibraryFilterPreset? Preset, int? MatchCount)
    {
        public override string ToString()
        {
            var baseName = Preset?.Name ?? "All games";
            var pin = Preset is { IsPinned: true } ? "📌 " : "";
            var count = MatchCount.HasValue ? $" ({MatchCount.Value})" : "";
            return $"{pin}{baseName}{count}";
        }
    }

    private sealed record StatusChoice(string? Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record LinuxPlayabilityChoice(LinuxPlayabilityFilterMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly LinuxPlayabilityChoice[] LinuxPlayabilityChoices =
    [
        new(LinuxPlayabilityFilterMode.Any, "Any"),
        new(LinuxPlayabilityFilterMode.PlayableOnLinux, "Playable on Linux (excludes confirmed incompatible)"),
        new(LinuxPlayabilityFilterMode.ConfirmedPlayableOnly, "Confirmed playable only (Native, Emulated, ProtonDB / Deck)"),
        new(LinuxPlayabilityFilterMode.NativeOrEmulatedOnly, "Linux Native / Emulated only"),
        new(LinuxPlayabilityFilterMode.UnsupportedOnly, "Unsupported on Linux only")
    ];

    private static readonly string[] StoreChoices =
        ["Any store", "Steam", "Epic", "GOG", "Itch", "Xbox", "EA", "Ubisoft", "BattleNet", "Amazon", "Rockstar", "Equipo", "Emulador"];

    private readonly ListBox _filters;
    private readonly string _search;
    private readonly LibraryStore? _store;
    private readonly LinuxPlayabilityService? _playability;
    private readonly List<LibraryFilterPreset> _presets;
    private IReadOnlyList<Game>? _games;
    private bool _syncingForm;

    public bool PresetsModified { get; private set; }
    public IReadOnlyList<LibraryFilterPreset> CustomPresets => _presets.Where(p => !p.IsBuiltIn).ToArray();

    public LibraryFiltersWindow(
        IEnumerable<LibraryFilterPreset> filters,
        LibraryFilterPreset? current,
        string search,
        LibraryStore? store = null,
        IReadOnlyList<Game>? games = null,
        LinuxPlayabilityService? playability = null)
    {
        AvaloniaXamlLoader.Load(this);
        _search = search;
        _store = store;
        _games = games;
        _playability = playability;
        _presets = filters.ToList();
        _filters = Find<ListBox>("PresetsList");

        var storeBox = Find<ComboBox>("StoreBox");
        storeBox.ItemsSource = StoreChoices;
        storeBox.SelectedIndex = 0;

        var statusChoices = new[] { new StatusChoice(null, "Any status") }
            .Concat(GameCompletionStatus.AllIds.Select(id => new StatusChoice(id, GameCompletionStatus.TranslateLabel(id))))
            .ToArray();
        var statusBox = Find<ComboBox>("StatusBox");
        statusBox.ItemsSource = statusChoices;
        statusBox.SelectedIndex = 0;

        var linuxBox = Find<ComboBox>("LinuxPlayabilityBox");
        linuxBox.ItemsSource = LinuxPlayabilityChoices;
        linuxBox.SelectedIndex = 0;

        RebuildList(current?.Id);

        Opened += async (_, _) =>
        {
            if (_games is null && _store is not null)
            {
                try
                {
                    _games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
                    RebuildList((_filters.SelectedItem as Choice)?.Preset?.Id);
                }
                catch
                {
                    // Ignore count loading errors.
                }
            }
            UpdateLiveMatchCount();
            _filters.Focus();
        };
    }

    private void RebuildList(string? selectId)
    {
        var choices = _presets
            .Select(p => new Choice(p, _games is not null ? CountMatchingGames(p, _games) : null))
            .Prepend(new Choice(null, _games?.Count))
            .ToArray();
        _filters.ItemsSource = choices;
        _filters.SelectedItem = choices.FirstOrDefault(c => c.Preset?.Id == selectId) ?? choices[0];
        SyncEditorFromSelection();
    }

    private void PresetSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_filters is null) return;
        SyncEditorFromSelection();
    }

    private void SyncEditorFromSelection()
    {
        var preset = (_filters.SelectedItem as Choice)?.Preset;
        var isCustom = preset is not null && !preset.IsBuiltIn;
        var customIndex = isCustom ? _presets.FindIndex(p => p.Id == preset!.Id) : -1;
        var firstCustomIndex = _presets.FindIndex(p => !p.IsBuiltIn);

        Find<Button>("MoveUpButton").IsEnabled = isCustom && customIndex > firstCustomIndex && firstCustomIndex >= 0;
        Find<Button>("MoveDownButton").IsEnabled = isCustom && customIndex >= 0 && customIndex < _presets.Count - 1;
        Find<Button>("PinToggleButton").IsEnabled = isCustom;
        Find<Button>("RenameButton").IsEnabled = isCustom;
        Find<Button>("DeleteButton").IsEnabled = isCustom;
        Find<Button>("SaveChangesButton").IsEnabled = isCustom;

        _syncingForm = true;
        try
        {
            Find<TextBox>("NameBox").Text = isCustom ? preset!.Name : "";
            Find<TextBox>("QueryBox").Text = preset?.Search is { Length: > 0 } s ? s : _search;

            var storeVal = preset?.EffectiveProviders.FirstOrDefault() ?? "";
            var storeBox = Find<ComboBox>("StoreBox");
            storeBox.SelectedItem = StoreChoices.FirstOrDefault(x => x.Equals(storeVal, StringComparison.OrdinalIgnoreCase)) ?? StoreChoices[0];

            var statusVal = preset?.CompletionStatuses?.FirstOrDefault();
            var statusBox = Find<ComboBox>("StatusBox");
            if (statusBox.ItemsSource is IEnumerable<StatusChoice> statuses)
                statusBox.SelectedItem = statuses.FirstOrDefault(x => string.Equals(x.Value, statusVal, StringComparison.OrdinalIgnoreCase)) ?? statuses.First();

            Find<TextBox>("TagBox").Text = preset?.Tags is { Count: > 0 } tags ? string.Join(", ", tags) : "";
            Find<TextBox>("HltbMaxHoursBox").Text = preset?.HltbMaxMinutes is > 0
                ? (preset.HltbMaxMinutes.Value / 60d).ToString("0.##", CultureInfo.InvariantCulture)
                : "";
            var linuxMode = preset?.LinuxPlayability ?? LinuxPlayabilityFilterMode.Any;
            var linuxBox = Find<ComboBox>("LinuxPlayabilityBox");
            linuxBox.SelectedItem = LinuxPlayabilityChoices.FirstOrDefault(x => x.Mode == linuxMode) ?? LinuxPlayabilityChoices[0];
            Find<CheckBox>("InstalledCheck").IsChecked = preset?.Installed == true;
            Find<CheckBox>("FavoritesCheck").IsChecked = preset?.Favorites == true;
            Find<CheckBox>("PinnedCheck").IsChecked = preset?.IsPinned ?? true;
        }
        finally
        {
            _syncingForm = false;
        }

        UpdateLiveMatchCount();
    }

    private LibraryFilterPreset BuildPresetFromForm(string id, string name)
    {
        var query = Find<TextBox>("QueryBox").Text?.Trim() ?? "";
        var storeSel = Find<ComboBox>("StoreBox").SelectedItem as string;
        var provider = string.IsNullOrWhiteSpace(storeSel) || storeSel == StoreChoices[0] ? "" : storeSel;
        var statusSel = (Find<ComboBox>("StatusBox").SelectedItem as StatusChoice)?.Value;
        var tags = (Find<TextBox>("TagBox").Text ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        int? hltbMaxMinutes = null;
        var hltbText = Find<TextBox>("HltbMaxHoursBox").Text?.Trim();
        if (!string.IsNullOrWhiteSpace(hltbText)
            && double.TryParse(hltbText, NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)
            && hours > 0)
        {
            hltbMaxMinutes = (int)Math.Round(hours * 60d);
        }

        var linuxPlayability = (Find<ComboBox>("LinuxPlayabilityBox").SelectedItem as LinuxPlayabilityChoice)?.Mode
            ?? LinuxPlayabilityFilterMode.Any;

        return new LibraryFilterPreset(
            Id: id,
            Name: name,
            Version: 2,
            Search: query,
            Provider: provider,
            Favorites: Find<CheckBox>("FavoritesCheck").IsChecked == true,
            Installed: Find<CheckBox>("InstalledCheck").IsChecked == true,
            Providers: provider.Length > 0 ? [provider] : null,
            Tags: tags.Length > 0 ? tags : null,
            CompletionStatuses: !string.IsNullOrWhiteSpace(statusSel) ? [statusSel] : null,
            HltbMaxMinutes: hltbMaxMinutes,
            IsPinned: Find<CheckBox>("PinnedCheck").IsChecked == true,
            LinuxPlayability: linuxPlayability)
        {
            IsBuiltIn = false
        };
    }

    private void CriteriaChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_syncingForm) UpdateLiveMatchCount();
    }

    private void CriteriaSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_syncingForm) UpdateLiveMatchCount();
    }

    private void CriteriaCheckChanged(object? sender, RoutedEventArgs e)
    {
        if (!_syncingForm) UpdateLiveMatchCount();
    }

    private void UpdateLiveMatchCount()
    {
        var label = this.FindControl<TextBlock>("LiveMatchCountText");
        if (label is null) return;
        if (_games is null)
        {
            label.Text = "";
            return;
        }
        var draft = BuildPresetFromForm("preview", "Preview");
        var count = CountMatchingGames(draft, _games);
        label.Text = $"{count} matching game(s)";
    }

    private int CountMatchingGames(LibraryFilterPreset? preset, IReadOnlyList<Game> games)
    {
        if (preset is null) return games.Count;
        var count = 0;
        var providers = preset.EffectiveProviders;
        var tags = preset.Tags;
        var statuses = preset.CompletionStatuses;

        foreach (var game in games)
        {
            if (game.IsHidden && !preset.Hidden) continue;
            if (preset.Favorites && !game.IsFavorite) continue;
            if (preset.Installed && !game.SourceCopies.Any(c => !c.IsRetired && (c.InstallState == "Installed" || !string.IsNullOrWhiteSpace(c.LaunchTarget))))
                continue;
            if (preset.LinuxPlayability != LinuxPlayabilityFilterMode.Any
                && _playability is not null
                && !_playability.Evaluate(game).MatchesFilter(preset.LinuxPlayability))
                continue;

            if (!string.IsNullOrWhiteSpace(preset.Search))
            {
                var q = preset.Search.Trim();
                if (!game.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                    && !game.Tags.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                    && !game.Platform.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                    continue;
            }

            if (providers.Count > 0)
            {
                var matchesStore = game.SourceCopies.Any(c => !c.IsRetired && providers.Contains(c.Store, StringComparer.OrdinalIgnoreCase))
                    || providers.Contains(game.Platform, StringComparer.OrdinalIgnoreCase);
                if (!matchesStore) continue;
            }

            if (statuses is { Count: > 0 })
            {
                var norm = GameCompletionStatus.Normalize(game.CompletionStatus);
                if (!statuses.Contains(norm, StringComparer.OrdinalIgnoreCase)) continue;
            }

            if (tags is { Count: > 0 })
            {
                var gameTags = game.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var matched = preset.TagsMatchAll
                    ? tags.All(t => gameTags.Contains(t, StringComparer.OrdinalIgnoreCase))
                    : tags.Any(t => gameTags.Contains(t, StringComparer.OrdinalIgnoreCase));
                if (!matched) continue;
            }

            if (preset.HltbMaxMinutes is > 0)
            {
                var mins = game.HltbMainMinutes ?? 0;
                if (mins <= 0)
                {
                    if (!preset.IncludeWithoutHltb) continue;
                }
                else if (mins > preset.HltbMaxMinutes.Value)
                {
                    continue;
                }
            }

            count++;
        }
        return count;
    }

    private async Task PersistCustomPresetsAsync()
    {
        PresetsModified = true;
        if (_store is not null)
            await LibraryFilterPresetStore.SaveCustomAsync(_store, CustomPresets);
    }

    private async void MoveUpClicked(object? sender, RoutedEventArgs e)
    {
        if ((_filters.SelectedItem as Choice)?.Preset is not { IsBuiltIn: false } preset) return;
        var idx = _presets.FindIndex(p => p.Id == preset.Id);
        var firstCustom = _presets.FindIndex(p => !p.IsBuiltIn);
        if (idx <= firstCustom || firstCustom < 0) return;
        (_presets[idx - 1], _presets[idx]) = (_presets[idx], _presets[idx - 1]);
        await PersistCustomPresetsAsync();
        RebuildList(preset.Id);
        Find<TextBlock>("StatusText").Text = $"Moved '{preset.Name}' up.";
    }

    private async void MoveDownClicked(object? sender, RoutedEventArgs e)
    {
        if ((_filters.SelectedItem as Choice)?.Preset is not { IsBuiltIn: false } preset) return;
        var idx = _presets.FindIndex(p => p.Id == preset.Id);
        if (idx < 0 || idx >= _presets.Count - 1) return;
        (_presets[idx + 1], _presets[idx]) = (_presets[idx], _presets[idx + 1]);
        await PersistCustomPresetsAsync();
        RebuildList(preset.Id);
        Find<TextBlock>("StatusText").Text = $"Moved '{preset.Name}' down.";
    }

    private async void PinToggleClicked(object? sender, RoutedEventArgs e)
    {
        if ((_filters.SelectedItem as Choice)?.Preset is not { IsBuiltIn: false } preset) return;
        var idx = _presets.FindIndex(p => p.Id == preset.Id);
        if (idx < 0) return;
        var updated = preset with { IsPinned = !preset.IsPinned };
        _presets[idx] = updated;
        await PersistCustomPresetsAsync();
        RebuildList(updated.Id);
        Find<TextBlock>("StatusText").Text = updated.IsPinned
            ? $"Pinned '{updated.Name}' to Quick Filters."
            : $"Unpinned '{updated.Name}' from Quick Filters.";
    }

    private async void RenameClicked(object? sender, RoutedEventArgs e)
    {
        if ((_filters.SelectedItem as Choice)?.Preset is not { IsBuiltIn: false } preset) return;
        var nameBox = Find<TextBox>("NameBox");
        var newName = nameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            Find<TextBlock>("StatusText").Text = "Enter a new name in the Filter name box first.";
            nameBox.Focus();
            return;
        }
        var idx = _presets.FindIndex(p => p.Id == preset.Id);
        if (idx < 0) return;
        var updated = preset with { Name = newName };
        _presets[idx] = updated;
        await PersistCustomPresetsAsync();
        RebuildList(updated.Id);
        Find<TextBlock>("StatusText").Text = $"Renamed filter to '{newName}'.";
    }

    private async void DeleteClicked(object? sender, RoutedEventArgs e)
    {
        if ((_filters.SelectedItem as Choice)?.Preset is not { IsBuiltIn: false } preset) return;
        _presets.RemoveAll(p => p.Id == preset.Id);
        await PersistCustomPresetsAsync();
        RebuildList(null);
        Find<TextBlock>("StatusText").Text = $"Deleted filter '{preset.Name}'.";
    }

    private async void SaveChangesClicked(object? sender, RoutedEventArgs e)
    {
        if ((_filters.SelectedItem as Choice)?.Preset is not { IsBuiltIn: false } preset) return;
        var nameBox = Find<TextBox>("NameBox");
        var name = nameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            Find<TextBlock>("StatusText").Text = "Enter a name for the filter.";
            nameBox.Focus();
            return;
        }
        var idx = _presets.FindIndex(p => p.Id == preset.Id);
        if (idx < 0) return;
        var updated = BuildPresetFromForm(preset.Id, name);
        _presets[idx] = updated;
        await PersistCustomPresetsAsync();
        RebuildList(updated.Id);
        Find<TextBlock>("StatusText").Text = $"Updated filter '{updated.Name}'.";
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down:
                _filters.SelectedIndex = Math.Clamp(_filters.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _filters.ItemCount - 1);
                _filters.ScrollIntoView(_filters.SelectedIndex);
                break;
            case GamepadNavigationAction.Play: ApplyClicked(null, new()); break;
            case GamepadNavigationAction.Back: Close(); break;
        }
    }

    private void ApplyClicked(object? sender, RoutedEventArgs e) =>
        Close(new LibraryFilterSelection((_filters.SelectedItem as Choice)?.Preset, SaveNew: false));

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        var nameBox = Find<TextBox>("NameBox");
        var name = nameBox.Text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            Find<TextBlock>("StatusText").Text = "Enter a name for the filter.";
            nameBox.Focus();
            return;
        }
        var preset = BuildPresetFromForm(Guid.NewGuid().ToString("N"), name);
        Close(new LibraryFilterSelection(preset, SaveNew: true));
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
