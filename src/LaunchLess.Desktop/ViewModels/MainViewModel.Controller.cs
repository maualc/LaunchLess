using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using System.Collections.Concurrent;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim _controllerDiscovery = new(1, 1);
    public async Task<int> RefreshControllerCompatibilityAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !await _controllerDiscovery.WaitAsync(0, cancellationToken)) return 0;
        try
        {
            var (games, preferences) = await Task.Run(async () =>
            {
                var loadedGames = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, cancellationToken);
                var loadedPreferences = await _store.GetControllerPreferencesAsync();
                return (loadedGames, loadedPreferences);
            }, cancellationToken);
            var changed = 0;
            var storefrontIds = LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.All
                .Select(provider => provider.Id).ToHashSet(StringComparer.Ordinal);
            var steamAppLookups = new ConcurrentDictionary<string, Lazy<Task<uint?>>>(StringComparer.OrdinalIgnoreCase);
            var copies = games.SelectMany(game => game.Copies.Select(copy => (Game: game, Copy: copy)))
                .Where(item => !item.Copy.IsRetired && storefrontIds.Contains(item.Copy.Store))
                .Where(item => !preferences.ContainsKey(ControllerLibraryService.OverrideKey(item.Copy)))
                .Where(item => !preferences.TryGetValue(ControllerLibraryService.SupportKey(item.Copy), out var support) || support == "Unknown")
                .Where(item => !preferences.TryGetValue("controller.discovery.v2." + item.Copy.Store + "." + item.Copy.ExternalId, out var time)
                    || !DateTimeOffset.TryParse(time, out var attempt) || attempt < DateTimeOffset.UtcNow.AddHours(-6))
                .OrderByDescending(item => item.Copy.IsInstalled).ThenByDescending(item => item.Game.LastPlayedAtUtc).ToArray();
            await Parallel.ForEachAsync(copies, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken }, async (item, ct) =>
            {
                if (_disposed) return;
                await _store.SetPreferenceAsync("controller.discovery.v2." + item.Copy.Store + "." + item.Copy.ExternalId, DateTimeOffset.UtcNow.ToString("O"), ct);
                try
                {
                    if (item.Copy.Store == "Steam")
                    {
                        await _steam.EnsureSteamStoreMetadataAsync(item.Game.Id, item.Copy.ExternalId, ct);
                        Interlocked.Increment(ref changed);
                        return;
                    }

                    if (item.Copy.Store == "Epic" && IsEpicConnected
                        && item.Copy.ProviderNamespace is { } sandbox && item.Copy.CatalogItemId is { } catalog)
                    {
                        try
                        {
                            var session = await _epicSessions.GetValidAsync(ct: ct);
                            var epicMetadata = await EpicApi.GetStoreMetadataAsync(session,
                                new(sandbox, catalog, item.Copy.ArtifactId ?? item.Copy.ExternalId, "LIVE", item.Game.Title), ct);
                            if (epicMetadata.ControllerSupport != ControllerSupport.Unknown)
                            {
                                await _store.SetPreferenceAsync(ControllerLibraryService.SupportKey(item.Copy), epicMetadata.ControllerSupport.ToString(), ct);
                                await _store.SetPreferenceAsync("controller.source." + item.Copy.Store + "." + item.Copy.ExternalId, "Epic Store · " + sandbox, ct);
                                Interlocked.Increment(ref changed);
                                return;
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainViewModel.Controller", "MainViewModel.Controller suppressed exception", diagnosticError); }
                    }

                    var title = string.IsNullOrWhiteSpace(item.Copy.SourceTitle) ? item.Game.Title : item.Copy.SourceTitle;
                    var lookup = steamAppLookups.GetOrAdd(title, value => new Lazy<Task<uint?>>(
                        () => _steam.FindExactAppIdByTitleAsync(value, ct), LazyThreadSafetyMode.ExecutionAndPublication));
                    var steamAppId = await lookup.Value;
                    if (steamAppId is { } matchedAppId)
                    {
                        var steamMetadata = await _steam.GetStoreMetadataAsync(matchedAppId, ct);
                        if (steamMetadata?.ControllerSupport is ControllerSupport.Full or ControllerSupport.Partial)
                        {
                            await _store.SetPreferenceAsync(ControllerLibraryService.SupportKey(item.Copy),
                                steamMetadata.ControllerSupport.ToString(), ct);
                            await _store.SetPreferenceAsync("controller.source." + item.Copy.Store + "." + item.Copy.ExternalId,
                                $"Steam Store · coincidencia exacta · {matchedAppId}", ct);
                        }
                    }
                    Interlocked.Increment(ref changed);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainViewModel.Controller", "MainViewModel.Controller suppressed exception", diagnosticError); }
            });
            return changed;
        }
        finally { _controllerDiscovery.Release(); }
    }
    private IReadOnlyList<Game>? _controllerPresetGames;
    private ControllerFilter? _controllerPreset;
    public async Task ApplyControllerPresetAsync(ControllerFilter? preset)
    {
        // Desktop must NOT force compatibleOnly=true when applying a saved filter unless the preset explicitly requests it.
        var games = preset is null
            ? null
            : await new ControllerLibraryService(_store).LoadAsync(
                await _store.GetPreferenceAsync("controller.partial") != "false",
                preset,
                compatibleOnly: false);
        _controllerPreset = preset;
        _activeQuickPreset = preset is null ? null : LibraryFilterPreset.FromV1(preset);
        _controllerPresetGames = games;
        ResetLibraryFilters();
        if (preset is not null)
        {
            _selectedSort = preset.Sort switch { "Recent" => "recent", "Playtime" => "playtime", _ => "alphabetical" };
            _sortDescending = _selectedSort is "recent" or "playtime";
        }
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(ActiveSortKey));
        OnPropertyChanged(nameof(SortDescending));
        OnPropertyChanged(nameof(ActiveQuickPreset));
        ApplyLibraryFilters();
        RefreshQuickFilterChips();
    }
}
