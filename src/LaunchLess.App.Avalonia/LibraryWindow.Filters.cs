using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private enum LibrarySortField
    {
        Title,
        Playtime,
        LastPlayed,
        RecentlyAdded,
        ReleaseDate,
        Rating,
        HltbMain,
        Store,
        CompletionStatus,
        Installed
    }

    private enum LibraryGroupField
    {
        None,
        Store,
        CompletionStatus,
        Genre,
        Installed
    }

    private LibraryFilterPreset? _activeFilter;
    private LibraryFiltersWindow? _filterDialog;
    private HashSet<string> _installedSteamIds = new(StringComparer.Ordinal);
    private HashSet<long> _installedCopyIds = [];
    private IReadOnlyDictionary<long, HashSet<long>> _collectionsById = new Dictionary<long, HashSet<long>>();
    private IReadOnlyDictionary<string, string> _controllerPreferences = new Dictionary<string, string>();
    private IReadOnlyDictionary<long, GameMetadataSnapshot> _metadataSnapshots = new Dictionary<long, GameMetadataSnapshot>();
    private IReadOnlyDictionary<long, GameHowLongToBeat> _hltbByGameId = new Dictionary<long, GameHowLongToBeat>();
    private IReadOnlyDictionary<long, string> _preferredCopyByGameId = new Dictionary<long, string>();

    private string _quickFilter = "all";
    private LibrarySortField _sortField = LibrarySortField.Title;
    private bool _sortDescending;
    private LibraryGroupField _groupField = LibraryGroupField.None;
    private bool _initializingSortGroup;

    private void InitializeSortAndGroupControls()
    {
        _initializingSortGroup = true;
        try
        {
            if (this.FindControl<ComboBox>("SortByCombo") is { } sortCombo)
            {
                sortCombo.ItemsSource = new[]
                {
                    Loc.T("UiSortTitle", "Title"),
                    Loc.T("UiSortPlaytime", "Playtime"),
                    Loc.T("UiSortLastPlayed", "Last played"),
                    Loc.T("UiSortRecentlyAdded", "Recently added"),
                    Loc.T("UiSortReleaseDate", "Release date"),
                    Loc.T("UiSortRating", "Rating"),
                    Loc.T("UiSortHltbMain", "HLTB Main")
                };
                sortCombo.SelectedIndex = 0;
            }
            if (this.FindControl<ComboBox>("GroupByCombo") is { } groupCombo)
            {
                groupCombo.ItemsSource = new[]
                {
                    Loc.T("UiGroupNone", "No grouping"),
                    Loc.T("UiGroupStore", "Store"),
                    Loc.T("UiGroupCompletion", "Completion status"),
                    Loc.T("UiGroupGenre", "Genre"),
                    Loc.T("UiGroupInstalled", "Installed / Not installed")
                };
                groupCombo.SelectedIndex = 0;
            }
            UpdateSortDirectionUi();
            UpdateQuickFilterPillsUi();
        }
        finally
        {
            _initializingSortGroup = false;
        }
    }

    private void QuickFilterClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _quickFilter = tag;
        if (tag == "all") _sidebarFilter = "all";
        SyncHeaderCombosFromState();
        UpdateQuickFilterPillsUi();
        FilterGames();
    }

    private void ClearActivePresetClicked(object? sender, RoutedEventArgs e)
    {
        _activeFilter = null;
        Control<Button>("FiltersButton").Content = Loc.T("UiFilters", "Filters");
        SyncHeaderCombosFromState();
        UpdateQuickFilterPillsUi();
        FilterGames();
    }

    private void UpdateQuickFilterPillsUi()
    {
        var map = new (string ControlName, string Tag)[]
        {
            ("QuickFilterAll", "all"),
            ("QuickFilterInstalled", "installed"),
            ("QuickFilterLinuxPlayable", "linux-playable"),
            ("QuickFilterFavorites", "favorites"),
            ("QuickFilterUnplayed", "unplayed"),
            ("QuickFilterRecent", "recent"),
            ("QuickFilterEmulated", "emulated"),
            ("QuickFilterHidden", "hidden")
        };
        foreach (var (name, tag) in map)
        {
            if (this.FindControl<Button>(name) is { } btn)
                btn.Classes.Set("accent", string.Equals(_quickFilter, tag, StringComparison.Ordinal));
        }

        if (this.FindControl<Button>("ActivePresetPill") is { } presetPill)
        {
            var console = Classes.Contains("console");
            var active = _activeFilter is { } f && f.AppliesTo(console) ? f : null;
            presetPill.IsVisible = active is not null;
            if (active is not null)
                presetPill.Content = $"{active.Name} ×";
        }
    }

    private void SortOrGroupChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializingSortGroup || _gamesView is null) return;
        if (this.FindControl<ComboBox>("SortByCombo") is { } sortCombo && sortCombo.SelectedIndex >= 0)
        {
            _sortField = sortCombo.SelectedIndex switch
            {
                1 => LibrarySortField.Playtime,
                2 => LibrarySortField.LastPlayed,
                3 => LibrarySortField.RecentlyAdded,
                4 => LibrarySortField.ReleaseDate,
                5 => LibrarySortField.Rating,
                6 => LibrarySortField.HltbMain,
                _ => LibrarySortField.Title
            };
        }
        if (this.FindControl<ComboBox>("GroupByCombo") is { } groupCombo && groupCombo.SelectedIndex >= 0)
        {
            _groupField = groupCombo.SelectedIndex switch
            {
                1 => LibraryGroupField.Store,
                2 => LibraryGroupField.CompletionStatus,
                3 => LibraryGroupField.Genre,
                4 => LibraryGroupField.Installed,
                _ => LibraryGroupField.None
            };
        }
        FilterGames();
    }

    private void ToggleSortDirectionClicked(object? sender, RoutedEventArgs e)
    {
        _sortDescending = !_sortDescending;
        UpdateSortDirectionUi();
        FilterGames();
    }

    private void UpdateSortDirectionUi()
    {
        if (this.FindControl<Button>("SortDirectionButton") is { } btn)
            btn.Content = _sortDescending ? "↓" : "↑";
    }

    private LibraryEntry[] FilterLibraryEntries(string? search)
    {
        var console = Classes.Contains("console");
        var preset = _activeFilter is { } selected && selected.AppliesTo(console) ? selected : null;
        var candidates = _entries.Where(entry => string.IsNullOrEmpty(search)
            || entry.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)
            || entry.Source.Contains(search, StringComparison.CurrentCultureIgnoreCase)
            || (entry.Game?.Tags?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true)).ToArray();

        LibraryEntry[] filtered;
        if (preset is null)
        {
            filtered = _quickFilter == "hidden"
                ? candidates.Where(entry => entry.Game?.IsHidden == true).ToArray()
                : candidates.Where(entry => entry.Game?.IsHidden != true).ToArray();
        }
        else
        {
            var games = new Game[candidates.Length];
            var entriesById = new Dictionary<long, LibraryEntry>(candidates.Length);
            for (var index = 0; index < candidates.Length; index++)
            {
                var entry = candidates[index];
                var game = entry.Game ?? CreateDiscoveredSteamGame(entry);
                games[index] = game;
                entriesById.Add(game.Id, entry);
            }

            var matches = LibraryFilterEngine.EvaluateAll(games, [], preset, _collectionsById, _controllerPreferences,
                includePartialControllerSupport: _controllerPreferences.GetValueOrDefault("controller.partial") != "false", isConsole: console,
                installedOnPlatform: (game, copy) => copy is null ? entriesById[game.Id].CanPlay
                    : _installedCopyIds.Contains(copy.Id) || copy.Store == "Steam" && _installedSteamIds.Contains(copy.ExternalId),
                matchesLinuxPlayability: (game, mode) =>
                {
                    var entry = entriesById[game.Id];
                    return EvaluateLinuxPlayability(game, entry.SteamAppId ?? entry.SteamMediaId).MatchesFilter(mode);
                });
            filtered = matches.FilteredGames.Select(game => entriesById[game.Id]).ToArray();
        }

        filtered = ApplyQuickFilter(filtered);
        return filtered;
    }

    internal LinuxPlayabilityReport EvaluateLinuxPlayability(LibraryEntry entry)
    {
        var game = entry.Game ?? (entry.SteamAppId is not null ? CreateDiscoveredSteamGame(entry) : null);
        return EvaluateLinuxPlayability(game, entry.SteamAppId ?? entry.SteamMediaId);
    }

    internal LinuxPlayabilityReport EvaluateLinuxPlayability(Game? game, string? steamAppIdHint = null)
    {
        if (_coreServices?.LinuxPlayability is { } service)
            return service.Evaluate(game, steamAppIdHint);

        if (game is null)
            return new LinuxPlayabilityReport(LinuxPlayabilityStatus.Unknown, "Unverified (Linux)", "No compatibility data available yet.", "None");

        var copies = game.SourceCopies.Where(c => !c.IsRetired).ToArray();
        if (copies.Any(c => string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase))
            || string.Equals(game.Platform, "Emulador", StringComparison.OrdinalIgnoreCase))
        {
            return new LinuxPlayabilityReport(LinuxPlayabilityStatus.Native, "Emulated (Linux)", "Runs via configured Linux emulator.", "Local");
        }
        if (copies.Length > 0 && copies.All(c => string.Equals(c.Store, "Xbox", StringComparison.OrdinalIgnoreCase)))
        {
            return new LinuxPlayabilityReport(LinuxPlayabilityStatus.Unsupported, "Unsupported (Xbox PC)", "Microsoft Store / Xbox PC games are not supported natively on Linux.", "Store");
        }
        return new LinuxPlayabilityReport(LinuxPlayabilityStatus.Unknown, "Unverified (Linux)", "No compatibility reports cached yet. Most single-player games work via Proton.", "None");
    }

    private LibraryEntry[] ApplyQuickFilter(LibraryEntry[] entries)
    {
        var recentCutoff = DateTimeOffset.UtcNow.AddDays(-30);
        return _quickFilter switch
        {
            "installed" => entries.Where(e => e.CanPlay).ToArray(),
            "linux-playable" => entries.Where(e => EvaluateLinuxPlayability(e).MatchesFilter(LinuxPlayabilityFilterMode.PlayableOnLinux)).ToArray(),
            "favorites" => entries.Where(e => e.Game?.IsFavorite == true).ToArray(),
            "unplayed" => entries.Where(e => (e.Game?.PlaytimeSeconds ?? 0) == 0 && e.Game?.LastPlayedAtUtc is null).ToArray(),
            "recent" => entries.Where(e => e.Game?.LastPlayedAtUtc is { } played && played >= recentCutoff).ToArray(),
            "emulated" => entries.Where(e => e.LocalCopy?.Store == "Emulador" || e.Game?.SourceCopies.Any(c => c.Store == "Emulador") == true).ToArray(),
            "hidden" => entries.Where(e => e.Game?.IsHidden == true).ToArray(),
            _ => entries
        };
    }

    private LibraryEntry[] SortEntries(LibraryEntry[] entries)
    {
        IEnumerable<LibraryEntry> ordered = _sortField switch
        {
            LibrarySortField.Playtime => _sortDescending
                ? entries.OrderByDescending(e => e.Game?.PlaytimeSeconds ?? 0).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => e.Game?.PlaytimeSeconds ?? 0).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.LastPlayed => _sortDescending
                ? entries.OrderByDescending(e => e.Game?.LastPlayedAtUtc ?? DateTimeOffset.MinValue).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => e.Game?.LastPlayedAtUtc ?? DateTimeOffset.MaxValue).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.RecentlyAdded => _sortDescending
                ? entries.OrderByDescending(GetEntryAddedTicks).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(GetEntryAddedTicks).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.ReleaseDate => _sortDescending
                ? entries.OrderByDescending(GetEntryReleaseDateSortKey).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(GetEntryReleaseDateSortKey).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.Rating => _sortDescending
                ? entries.OrderByDescending(GetEntryEffectiveRating).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(GetEntryEffectiveRating).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.HltbMain => _sortDescending
                ? entries.OrderByDescending(GetEntryHltbMainMinutes).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => GetEntryHltbMainMinutes(e) == 0 ? int.MaxValue : GetEntryHltbMainMinutes(e)).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.Store => _sortDescending
                ? entries.OrderByDescending(e => e.Source, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => e.Source, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.CompletionStatus => _sortDescending
                ? entries.OrderByDescending(e => e.Game?.CompletionStatusLabel ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => e.Game?.CompletionStatusLabel ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            LibrarySortField.Installed => _sortDescending
                ? entries.OrderByDescending(e => e.CanPlay).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => e.CanPlay).ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => _sortDescending
                ? entries.OrderByDescending(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                : entries.OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
        };
        return ordered.ToArray();
    }

    private string GetGroupKey(LibraryEntry entry) => _groupField switch
    {
        LibraryGroupField.Store => string.IsNullOrWhiteSpace(entry.Source) ? "Other" : entry.Source,
        LibraryGroupField.CompletionStatus => entry.Game is { HasCompletionStatus: true } g ? g.CompletionStatusLabel : GameCompletionStatus.TranslateLabel(GameCompletionStatus.None),
        LibraryGroupField.Genre => GetPrimaryGenre(entry),
        LibraryGroupField.Installed => entry.CanPlay ? Loc.T("UiInstalled", "Installed") : "Not installed",
        _ => ""
    };

    private string GetPrimaryGenre(LibraryEntry entry)
    {
        if (entry.GameId is { } gid && _metadataSnapshots.TryGetValue(gid, out var snap))
        {
            var raw = snap.GetDisplayValue(GameMetadataField.Genres);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var first = raw.Split([',', '·', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(first)) return first;
            }
        }
        return "Uncategorized";
    }

    private long GetEntryAddedTicks(LibraryEntry entry)
    {
        var copyDate = entry.Game?.SourceCopies.Select(c => c.GameAddedAtUtc).Where(d => d.HasValue).Max();
        if (copyDate.HasValue) return copyDate.Value.UtcTicks;
        return entry.GameId ?? 0;
    }

    private string GetEntryReleaseDateSortKey(LibraryEntry entry)
    {
        if (entry.GameId is { } gid && _metadataSnapshots.TryGetValue(gid, out var snap))
        {
            var raw = snap.GetValue(GameMetadataField.ReleaseDate);
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }
        return _sortDescending ? "0000-00-00" : "9999-99-99";
    }

    private double GetEntryEffectiveRating(LibraryEntry entry)
    {
        if (entry.GameId is { } gid && _metadataSnapshots.TryGetValue(gid, out var snap))
        {
            if (double.TryParse(snap.GetValue(GameMetadataField.UserRating), NumberStyles.Float, CultureInfo.InvariantCulture, out var user))
                return user;
            if (double.TryParse(snap.GetValue(GameMetadataField.ProviderRating), NumberStyles.Float, CultureInfo.InvariantCulture, out var ext))
                return ext;
        }
        return -1;
    }

    private int GetEntryHltbMainMinutes(LibraryEntry entry)
    {
        if (entry.GameId is { } gid && _hltbByGameId.TryGetValue(gid, out var hltb) && hltb.MainStoryMinutes is > 0)
            return hltb.MainStoryMinutes.Value;
        return entry.Game?.HltbMainMinutes ?? 0;
    }

    private static Game CreateDiscoveredSteamGame(LibraryEntry entry)
    {
        var appId = entry.SteamAppId!;
        var id = -long.Parse(appId, NumberStyles.None, CultureInfo.InvariantCulture);
        return new(id, entry.Title, "Steam", "", "", "", null, "", false, false, 0, null, "",
            [new(0, id, "Steam", appId, "", "", "", 0, null, InstallState: "Installed")]);
    }

    private async void FiltersClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var custom = await LibraryFilterPresetStore.LoadCustomAsync(session.Store, ct);
            var hidden = await LibraryFilterPresetStore.LoadHiddenSmartPresetIdsAsync(session.Store, ct);
            if (_closed) return;
            var console = Classes.Contains("console");
            var options = LibraryFilterPresetStore.CreateDefaultSmartPresets().Where(preset => !hidden.Contains(preset.Id))
                .Concat(custom).Where(preset => preset.AppliesTo(console));
            var search = Control<TextBox>("SearchBox");
            var currentGames = _entries.Select(entry => entry.Game ?? CreateDiscoveredSteamGame(entry)).ToArray();
            var dialog = new LibraryFiltersWindow(
                options,
                _activeFilter,
                search.Text?.Trim() ?? "",
                store: session.Store,
                games: currentGames,
                playability: _coreServices?.LinuxPlayability);
            _filterDialog = dialog;
            _gamepadBaseline = true;
            try
            {
                if (await dialog.ShowDialog<LibraryFilterSelection?>(this) is not { } result || _closed) return;
                if (result.SaveNew && result.Preset is { } saved)
                {
                    if (custom.Count >= 100) throw new InvalidOperationException("The library already has 100 saved filters.");
                    await LibraryFilterPresetStore.SaveCustomAsync(session.Store, custom.Append(saved), ct);
                    search.Text = "";
                }
                _activeFilter = result.Preset;
                Control<Button>("FiltersButton").Content = _activeFilter?.Name ?? Loc.T("UiFilters", "Filters");
                UpdateQuickFilterPillsUi();
                FilterGames();
            }
            finally { _filterDialog = null; if (!_closed) _gamesView.Focus(); }
        });
    }

    private async void FavoriteClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library || _gamesView.SelectedItem is not LibraryEntry { Game: { } game }) return;
        await RunLibraryOperationAsync(async () =>
        {
            await library.Store.SetFavoriteAsync(game.Id, !game.IsFavorite, _closing.Token);
            await RefreshLibraryAsync();
        });
    }
}
