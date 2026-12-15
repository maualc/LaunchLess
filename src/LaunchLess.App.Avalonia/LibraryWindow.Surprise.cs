using Avalonia.Controls;
using Avalonia.Interactivity;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private SurprisePickerWindow? _surpriseDialog;

    private async void SurpriseFromProfile(SurpriseGameScope scope)
    {
        if (_session is not { } session || _closed) return;
        await RunLibraryOperationAsync(async () =>
        {
            var activity = scope == SurpriseGameScope.NoLocalSession
                ? await session.Store.GetLocalGameActivityAsync(_closing.Token) : null;
            if (_closed || _activeDesktopSection != "profile") return;
            var eligible = _entries.Where(entry => entry.Game?.IsHidden != true)
                .Where(entry => scope switch
                {
                    SurpriseGameScope.Installed => entry.CanPlay,
                    SurpriseGameScope.NoLocalSession => entry.GameId is not long id || !activity!.ContainsKey(id),
                    _ => true
                }).ToArray();
            if (eligible.Length == 0)
            {
                ShowToast(Loc.T("SurpriseEmpty", "No games match this selection."));
                return;
            }
            OpenGameDetailView(eligible[Random.Shared.Next(eligible.Length)]);
        });
    }

    private async void SurpriseClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _entries.Length == 0) return;
        await RunLibraryOperationAsync(async () =>
        {
            var hltb = new HowLongToBeatLibraryIndex(session.Store);
            await hltb.LoadAsync(_closing.Token);
            var activity = await session.Store.GetLocalGameActivityAsync(_closing.Token);
            if (_closed) return;

            var entries = _entries.ToDictionary(entry => entry.Game?.Id ?? CreateDiscoveredSteamGame(entry).Id);
            var allGames = entries.Values.Select(entry => entry.Game ?? CreateDiscoveredSteamGame(entry)).ToArray();
            var visibleKeys = _gamesView.Items.OfType<LibraryEntry>().Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
            var filteredGames = entries.Values
                .Where(entry => visibleKeys.Contains(entry.Key))
                .Select(entry => entry.Game ?? CreateDiscoveredSteamGame(entry))
                .ToArray();

            var dialog = new SurprisePickerWindow(allGames, filteredGames, id => entries.TryGetValue(id, out var item) && item.CanPlay, hltb, activity, session.Store);
            _surpriseDialog = dialog;
            _gamepadBaseline = true;
            SurprisePickerResult? result;
            try { result = await dialog.ShowDialog<SurprisePickerResult?>(this); }
            finally
            {
                _surpriseDialog = null;
                if (!_closed) _gamesView.Focus();
            }

            if (_closed || result is null || !entries.TryGetValue(result.Winner.Id, out var selected)) return;
            if (!_gamesView.Items.Contains(selected))
            {
                _activeFilter = null;
                Control<Button>("FiltersButton").Content = "Filters";
                Control<TextBox>("SearchBox").Text = "";
                FilterGames();
            }
            _gamesView.SelectedItem = selected;
            _gamesView.ScrollIntoView(selected);
            _gamesView.Focus();
            if (result.PlayNow && selected.CanPlay) PlayGame();
        });
    }
}
