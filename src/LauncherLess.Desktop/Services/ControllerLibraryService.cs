using System.Text.Json;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services;

public enum ControllerSupport { Unknown, Full, Partial, Unsupported }
public sealed record ControllerFilter(string Id, string Name, int Version = 1, string Search = "", string Provider = "", long? CollectionId = null, bool Favorites = false, bool Installed = false, bool Hidden = false, string Sort = "Title");

public sealed class ControllerLibraryService(LibraryStore store)
{
    public static string SupportKey(GameCopy copy) => "controller.support." + copy.Store + "." + copy.ExternalId;
    public static string OverrideKey(GameCopy copy) => "controller.override." + copy.Store + "." + copy.ExternalId;
    public async Task<ControllerSupport> SupportAsync(GameCopy copy)
    {
        return VerifiedControllerCatalog.Resolve(copy, await store.GetControllerPreferencesAsync());
    }
    public static bool Eligible(ControllerSupport support, bool partial) => support == ControllerSupport.Full || partial && support == ControllerSupport.Partial;
    public Task<IReadOnlyList<Game>> LoadAsync(bool partial, ControllerFilter filter) =>
        Task.Run(() => LoadCoreAsync(partial, filter));

    private async Task<IReadOnlyList<Game>> LoadCoreAsync(bool partial, ControllerFilter filter)
    {
        var games = await store.GetGamesAsync("", filter.Hidden ? "hidden" : "all", LibraryStore.AllCollectionsId);
        var collection = filter.CollectionId is { } id ? (await store.GetSidebarCollectionsAsync()).FirstOrDefault(c => c.Id == id) : null;
        if (filter.CollectionId.HasValue && collection is null) throw new InvalidOperationException("La colección de este filtro se ha eliminado. Edita o elimina el filtro.");
        var result = new List<Game>();
        var preferences = await store.GetControllerPreferencesAsync();
        foreach (var game in games)
        {
            var copies = new List<GameCopy>();
            foreach (var copy in game.Copies)
            {
                var support = VerifiedControllerCatalog.Resolve(copy, preferences);
                if (Eligible(support, partial) && (filter.Provider.Length == 0 || filter.Provider == copy.Store) && (!filter.Installed || copy.IsInstalled)) copies.Add(copy);
            }
            if (copies.Count == 0 || filter.Favorites && !game.IsFavorite || collection is not null && !collection.GameIds.Contains(game.Id)
                || !game.Title.Contains(filter.Search, StringComparison.CurrentCultureIgnoreCase)) continue;
            result.Add(game with { AvailableCopies = copies });
        }
        return (filter.Sort switch { "Recent" => result.OrderByDescending(g => g.LastPlayedAtUtc).ThenBy(g => g.Title), "Playtime" => result.OrderByDescending(g => g.PlaytimeSeconds).ThenBy(g => g.Title), _ => result.OrderBy(g => g.Title) }).ToArray();
    }
    public async Task<List<ControllerFilter>> PresetsAsync()
    {
        try { return (JsonSerializer.Deserialize<List<ControllerFilter>>(await store.GetPreferenceAsync("library.controllerPresets") ?? "[]") ?? []).Where(p => p.Version == 1 && p.Id.Length <= 64 && p.Name.Length is > 0 and <= 80).Take(100).ToList(); }
        catch (JsonException) { throw new InvalidOperationException("Los filtros guardados no se pueden leer. Restáuralos desde una copia de seguridad."); }
    }
    public Task SavePresetsAsync(List<ControllerFilter> presets) => store.SetPreferenceAsync("library.controllerPresets", JsonSerializer.Serialize(presets.Take(100)));
}
