using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Epic;

namespace LauncherLess.Desktop.Services.Epic;

public sealed partial class EpicLibrarySyncService(EpicApiClient api, EpicSessionManager sessions, LibraryStore store, EpicInstalledGameScanner? scanner = null, EpicCatalogCache? cache = null) : IDisposable
{
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly EpicInstalledGameScanner _scanner = scanner ?? new();
    private readonly EpicCatalogCache _cache = cache ?? new(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "Media", "Epic"));
    public async Task<EpicSyncReport> SyncAsync(bool onlyInstalled, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!await _sync.WaitAsync(0, ct)) throw new InvalidOperationException("Ya hay una sincronización de Epic en curso.");
        try
        {
            var session = await sessions.GetValidAsync(ct: ct);
            var items = await api.GetLibraryAsync(session, progress, ct);
            var games = new List<EpicOwnedGame>(); var pending = 0; var excluded = 0;
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                if (!EpicApiClient.IsLibraryApplication(item)) { excluded++; continue; }
                progress?.Report($"Consultando catálogo de Epic · {games.Count + pending + excluded + 1} de {items.Count}…");
                try
                {
                    var catalog = await _cache.GetCatalogAsync(api, session, item, ct);
                    if (catalog is null) { pending++; continue; }
                    if (!EpicApiClient.IsPlayableCatalogItem(catalog)) { excluded++; continue; }
                    games.Add(new EpicOwnedGame(item, catalog.Title.Length > 0 ? catalog.Title : item.Title is { Length: > 0 } ? item.Title : item.AppName, catalog.ManagedBy, catalog));
                }
                catch (EpicApiException exception) when (exception.Failure is EpicFailure.Service or EpicFailure.Protocol) { pending++; }
            }
            progress?.Report("Comprobando instalaciones locales de Epic…");
            var installed = await Task.Run(() => _scanner.Scan(), ct);
            // Local discovery has no ownership semantics; the account snapshot below is atomic.
            var local = await store.UpsertInstalledGamesAsync(installed.Games, ct);
            progress?.Report("Guardando la biblioteca de Epic…");
            var report = await store.ApplyEpicSnapshotAsync(new EpicLibrarySnapshot(session.AccountId, items, games, installed, excluded, pending, onlyInstalled), ct);
            progress?.Report("Actualizando horas de Epic…");
            IReadOnlyDictionary<string,long>? times = null;
            try { times = await api.GetPlaytimeAsync(session, ct); }
            catch (EpicApiException) { }
            var media = new List<EpicMediaUpdate>();
            foreach (var game in games)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Actualizando imágenes de Epic · {media.Count + 1} de {games.Count}…");
                media.Add(await _cache.GetMediaAsync(game, ct));
            }
            var enrichment = await store.ApplyEpicEnrichmentAsync(session.AccountId, times, media, ct);
            return report with { Added = report.Added + local.AddedGames, Linked = report.Linked + local.LinkedCopies,
                PlaytimeUpdated = enrichment.PlaytimeUpdated, MediaUpdated = enrichment.MediaUpdated, EnrichmentPending = enrichment.Pending };
        }
        finally { _sync.Release(); }
    }
    public void Dispose() { if (cache is null) _cache.Dispose(); }
}
