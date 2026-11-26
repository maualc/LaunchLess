using System.Text.Json;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Storefronts;

namespace LauncherLess.Desktop.Services;

public enum ControllerSupport { Unknown, Full, Partial, Unsupported }
public sealed record ControllerFilter(string Id, string Name, int Version = 1, string Search = "", string Provider = "", long? CollectionId = null, bool Favorites = false, bool Installed = false, bool Hidden = false, string Sort = "Title");

public sealed class ControllerLibraryService(LibraryStore store)
{
    public static IReadOnlyList<LocalizedOption> ProviderOptions(string? selected = null)
    {
        var options = new List<LocalizedOption> { new("", LocalizationService.Translate("Todas las tiendas")) };
        options.AddRange(ConnectionProviderRegistry.All.Select(provider => new LocalizedOption(provider.Id, LocalizationService.Translate(provider.Name))));
        options.Add(new("Equipo", LocalizationService.Translate("Este equipo")));
        options.Add(new("Emulador", LocalizationService.Translate("Emulador")));
        if (!string.IsNullOrEmpty(selected) && options.All(option => option.Id != selected))
            options.Add(new(selected, LocalizationService.Format("Proveedor desconocido: {0}", selected)));
        return options;
    }

    public static IReadOnlyList<LocalizedOption> SortOptions(string? selected = null)
    {
        var options = new List<LocalizedOption>
        {
            new("Title", LocalizationService.Translate("Orden alfabético")),
            new("Recent", LocalizationService.Translate("Jugados recientemente")),
            new("Playtime", LocalizationService.Translate("Tiempo jugado"))
        };
        if (!string.IsNullOrEmpty(selected) && options.All(option => option.Id != selected))
            options.Add(new(selected, LocalizationService.Format("Orden desconocido: {0}", selected)));
        return options;
    }
    public static string SupportKey(GameCopy copy) => "controller.support." + copy.Store + "." + copy.ExternalId;
    public static string OverrideKey(GameCopy copy) => "controller.override." + copy.Store + "." + copy.ExternalId;
    public async Task<ControllerSupport> SupportAsync(GameCopy copy)
    {
        return VerifiedControllerCatalog.Resolve(copy, await store.GetControllerPreferencesAsync());
    }
    public static bool Eligible(ControllerSupport support, bool partial) => support == ControllerSupport.Full || partial && support == ControllerSupport.Partial;
    public Task<IReadOnlyList<Game>> LoadAsync(bool partial, ControllerFilter filter, bool compatibleOnly = true) =>
        Task.Run(() => LoadCoreAsync(partial, filter, compatibleOnly, includeUnverifiedUserGames: false));

    internal Task<IReadOnlyList<Game>> LoadForConsoleAsync(bool partial, ControllerFilter filter, bool compatibleOnly) =>
        Task.Run(() => LoadCoreAsync(partial, filter, compatibleOnly, includeUnverifiedUserGames: true));

    private async Task<IReadOnlyList<Game>> LoadCoreAsync(bool partial, ControllerFilter filter, bool compatibleOnly,
        bool includeUnverifiedUserGames)
    {
        if (filter.Sort is not ("Title" or "Recent" or "Playtime"))
            throw new InvalidOperationException(LocalizationService.Format("Orden desconocido: {0}", filter.Sort));
        var games = await store.GetGamesAsync("", filter.Hidden ? "hidden" : "all", LibraryStore.AllCollectionsId);
        var availableCollections = filter.CollectionId.HasValue
            ? await store.GetSidebarCollectionsAsync() : Array.Empty<SidebarCollection>();
        var collection = filter.CollectionId is { } id ? availableCollections.FirstOrDefault(c => c.Id == id) : null;
        if (filter.CollectionId.HasValue && collection is null)
            throw new InvalidOperationException("La colección de este filtro ya no existe.");
        var result = new List<Game>();
        var preferences = await store.GetControllerPreferencesAsync();
        // Each game's own promotional picture is its background in Console; a failure here only costs that picture.
        IReadOnlyDictionary<long, string> promotional = new Dictionary<long, string>();
        try
        {
            await store.ForgetOutdatedEpicMediaAsync();
            promotional = await store.GetPromotionalBackgroundPathsAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
        foreach (var game in games)
        {
            var copies = new List<GameCopy>();
            var allowUnverifiedCopy = includeUnverifiedUserGames && game.IsUserAdded;
            var matchingCopies = 0;
            foreach (var copy in game.SourceCopies)
            {
                if (copy.IsRetired
                    || filter.Provider.Length > 0 && filter.Provider != copy.Store
                    || filter.Installed && !copy.IsInstalled) continue;
                matchingCopies++;
                var support = VerifiedControllerCatalog.Resolve(copy, preferences);
                if (Eligible(support, partial) || allowUnverifiedCopy && support == ControllerSupport.Unknown)
                    copies.Add(copy);
            }
            if ((compatibleOnly ? copies.Count == 0 : matchingCopies == 0)
                || filter.Favorites && !game.IsFavorite || collection is not null && !collection.GameIds.Contains(game.Id)
                || !game.Title.Contains(filter.Search, StringComparison.CurrentCultureIgnoreCase)) continue;
            result.Add(game with { AllCopies = game.SourceCopies, AvailableCopies = copies, PromotionalBackgroundPath = promotional.GetValueOrDefault(game.Id) });
        }
        var compatibleFirst = result.OrderByDescending(game => game.Copies.Count > 0);
        return (filter.Sort switch
        {
            "Recent" => compatibleFirst.ThenByDescending(game => game.LastPlayedAtUtc).ThenBy(game => game.Title),
            "Playtime" => compatibleFirst.ThenByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title),
            _ => compatibleFirst.ThenBy(game => game.Title)
        }).ToArray();
    }
    public async Task<List<ControllerFilter>> PresetsAsync()
    {
        try
        {
            var presets = (JsonSerializer.Deserialize<List<ControllerFilter>>(await store.GetPreferenceAsync("library.controllerPresets") ?? "[]") ?? [])
                .Where(p => p.Version == 1 && p.Id.Length <= 64 && p.Name.Length is > 0 and <= 80).Take(100).ToList();
            return presets;
        }
        catch (JsonException) { throw new InvalidOperationException("Los filtros guardados no se pueden leer. Restáuralos desde una copia de seguridad."); }
    }
    public Task SavePresetsAsync(List<ControllerFilter> presets) => store.SetPreferenceAsync("library.controllerPresets", JsonSerializer.Serialize(presets.Take(100)));
}
