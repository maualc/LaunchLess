using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private LibraryFilterPreset? _activeFilter;
    private LibraryFiltersWindow? _filterDialog;
    private HashSet<string> _installedSteamIds = new(StringComparer.Ordinal);
    private HashSet<long> _installedCopyIds = [];
    private IReadOnlyDictionary<long, HashSet<long>> _collectionsById = new Dictionary<long, HashSet<long>>();
    private IReadOnlyDictionary<string, string> _controllerPreferences = new Dictionary<string, string>();

    private LibraryEntry[] FilterLibraryEntries(string? search)
    {
        var console = Classes.Contains("console");
        var preset = _activeFilter is { } selected && selected.AppliesTo(console) ? selected : null;
        var candidates = _entries.Where(entry => string.IsNullOrEmpty(search)
            || entry.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (preset is null) return candidates.Where(entry => entry.Game?.IsHidden != true).ToArray();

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
                : _installedCopyIds.Contains(copy.Id) || copy.Store == "Steam" && _installedSteamIds.Contains(copy.ExternalId));
        return matches.FilteredGames.Select(game => entriesById[game.Id]).ToArray();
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
            var dialog = new LibraryFiltersWindow(options, _activeFilter, search.Text?.Trim() ?? "");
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
                Control<Button>("FiltersButton").Content = _activeFilter?.Name ?? "Filters";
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
