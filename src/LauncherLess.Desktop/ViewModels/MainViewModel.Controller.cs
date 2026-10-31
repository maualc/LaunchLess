using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim _controllerDiscovery = new(1, 1);
    public async Task<int> RefreshControllerCompatibilityAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !await _controllerDiscovery.WaitAsync(0, cancellationToken)) return 0;
        try
        {
            var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, cancellationToken);
            var preferences = await _store.GetControllerPreferencesAsync();
            var changed = 0;
            var copies = games.SelectMany(game => game.Copies.Select(copy => (Game: game, Copy: copy)))
                .Where(item => item.Copy.Store == "Steam" || item.Copy.Store == "Epic" && IsEpicConnected)
                .Where(item => !preferences.ContainsKey(ControllerLibraryService.OverrideKey(item.Copy)))
                .Where(item => !preferences.TryGetValue(ControllerLibraryService.SupportKey(item.Copy), out var support) || support == "Unknown")
                .Where(item => !preferences.TryGetValue("controller.discovery." + item.Copy.Store + "." + item.Copy.ExternalId, out var time)
                    || !DateTimeOffset.TryParse(time, out var attempt) || attempt < DateTimeOffset.UtcNow.AddHours(-6))
                .OrderByDescending(item => item.Copy.IsInstalled).ThenByDescending(item => item.Game.LastPlayedAtUtc).ToArray();
            await Parallel.ForEachAsync(copies, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken }, async (item, ct) =>
            {
                if (_disposed) return;
                await _store.SetPreferenceAsync("controller.discovery." + item.Copy.Store + "." + item.Copy.ExternalId, DateTimeOffset.UtcNow.ToString("O"), ct);
                try
                {
                    if (item.Copy.Store == "Steam")
                    {
                        await _steam.EnsureSteamStoreMetadataAsync(item.Game.Id, item.Copy.ExternalId, ct);
                    }
                    else if (item.Copy.ProviderNamespace is { } sandbox && item.Copy.CatalogItemId is { } catalog)
                    {
                        var session = await _epicSessions.GetValidAsync(ct: ct);
                        var metadata = await EpicApi.GetStoreMetadataAsync(session, new(sandbox, catalog, item.Copy.ArtifactId ?? item.Copy.ExternalId, "LIVE", item.Game.Title), ct);
                        if (metadata.ControllerSupport != ControllerSupport.Unknown)
                        {
                            await _store.SetPreferenceAsync(ControllerLibraryService.SupportKey(item.Copy), metadata.ControllerSupport.ToString(), ct);
                            await _store.SetPreferenceAsync("controller.source." + item.Copy.Store + "." + item.Copy.ExternalId, "Epic Store · " + sandbox, ct);
                        }
                    }
                    Interlocked.Increment(ref changed);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is Models.Epic.EpicApiException or System.Net.Http.HttpRequestException or TaskCanceledException or ObjectDisposedException) { }
            });
            return changed;
        }
        finally { _controllerDiscovery.Release(); }
    }
    private IReadOnlyList<Game>? _controllerPresetGames;
    private ControllerFilter? _controllerPreset;
    public async Task ApplyControllerPresetAsync(ControllerFilter? preset)
    {
        var games = preset is null ? null : await new ControllerLibraryService(_store).LoadAsync(await _store.GetPreferenceAsync("controller.partial") != "false", preset);
        _controllerPreset = preset; _controllerPresetGames = games;
        ResetLibraryFilters();
        if (preset is not null) _selectedSort = preset.Sort switch { "Recent" => "recent", "Playtime" => "playtime", _ => "alphabetical" };
        OnPropertyChanged(nameof(SelectedSort));
        ApplyLibraryFilters();
    }
}
