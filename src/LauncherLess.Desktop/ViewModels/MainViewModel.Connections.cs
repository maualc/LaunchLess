using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public async Task RefreshConnectionCardsAsync(CancellationToken ct = default)
    {
        var steamLibrary = await _store.GetAccountLibrarySummaryAsync("Steam", ct);
        var epicLibrary = await _store.GetAccountLibrarySummaryAsync("Epic", ct);
        var gogLibrary = await _store.GetAccountLibrarySummaryAsync("GOG", ct);
        var steamConnected = IsSteamLibraryConnected && !SteamNeedsReconnect;
        var epicConnected = IsEpicConnected && !EpicNeedsReconnect;
        ConnectionCards.First(card => card.Provider == "Steam")
            .Update(steamConnected, SteamNeedsReconnect || !steamConnected && steamLibrary.IsActive, steamLibrary);
        ConnectionCards.First(card => card.Provider == "Epic")
            .Update(epicConnected, EpicNeedsReconnect || !epicConnected && epicLibrary.IsActive, epicLibrary);
        ConnectionCards.First(card => card.Provider == "GOG")
            .Update(_gogLibrarySessionVerified, _gogLibraryNeedsReconnect, gogLibrary);
    }
}
