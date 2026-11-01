using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Epic;
using System.Collections.Concurrent;

namespace LauncherLess.Desktop.Services.Epic;

public sealed partial class EpicLibrarySyncService(EpicApiClient api, EpicSessionManager sessions, LibraryStore store, IEpicInstalledGameScanner? scanner = null, EpicCatalogCache? cache = null) : IDisposable
{
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly IEpicInstalledGameScanner _scanner = scanner ?? new EpicInstalledGameScanner();
    private readonly EpicCatalogCache _cache = cache ?? new(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "Media", "Epic"));
    private readonly EpicDiagnosticLog _log = new(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "Logs", "epic.log"));
    public bool LastInventoryCommitted { get; private set; }
    public async Task<EpicSyncReport> SyncAsync(bool onlyInstalled, IProgress<string>? progress = null, CancellationToken ct = default,
        IReadOnlyList<EpicLibraryItem>? validatedLibrarySnapshot = null)
    {
        if (!await _sync.WaitAsync(0, ct)) throw new InvalidOperationException("Ya hay una sincronización de Epic en curso.");
        var operation=Guid.NewGuid().ToString("N");
        LastInventoryCommitted=false;
        _cache.ResetStoreMetadataDiagnostics();
        _log.Write(operation,EpicDiagnosticStage.Started);
        try
        {
            var session = await sessions.GetValidAsync(ct: ct);
            _log.Write(operation,EpicDiagnosticStage.SessionReady);
            async Task<T> AuthorizedAsync<T>(Func<EpicSession,Task<T>> action)
            {
                var used=session;
                try { return await action(used); }
                catch(EpicApiException exception) when(exception.Failure==EpicFailure.Authentication)
                {
                    var renewed=await sessions.GetValidAsync(true,ct,used.AccessToken);
                    session=renewed;
                    return await action(renewed);
                }
            }
            var items = validatedLibrarySnapshot ?? await AuthorizedAsync(s=>api.GetLibraryAsync(s, progress, ct));
            _log.Write(operation,EpicDiagnosticStage.LibraryRead);
            var games = new ConcurrentBag<EpicOwnedGame>(); var pending = 0; var excluded = 0; var completed=0;
            await Parallel.ForEachAsync(items,new ParallelOptions { MaxDegreeOfParallelism=3,CancellationToken=ct },async(item,token)=>
            {
                if (!EpicApiClient.IsLibraryApplication(item)) { Interlocked.Increment(ref excluded); Interlocked.Increment(ref completed); return; }
                try
                {
                    var catalog = await AuthorizedAsync(s=>_cache.GetCatalogAsync(api,s,item,token));
                    if (catalog is null) Interlocked.Increment(ref pending);
                    else if (!EpicApiClient.IsPlayableCatalogItem(catalog)) Interlocked.Increment(ref excluded);
                    else games.Add(new EpicOwnedGame(item, catalog.Title.Length > 0 ? catalog.Title : item.Title is { Length: > 0 } ? item.Title : item.AppName, catalog.ManagedBy, catalog));
                }
                catch (EpicApiException exception) when (exception.Failure is EpicFailure.Service or EpicFailure.Protocol or EpicFailure.RateLimited) { Interlocked.Increment(ref pending); }
                progress?.Report($"Consultando catálogo de Epic · {Interlocked.Increment(ref completed)} de {items.Count} ({(items.Count == 0 ? 100 : 10 + Volatile.Read(ref completed) * 60 / items.Count)}%)…");
            });
            _log.Write(operation,EpicDiagnosticStage.CatalogRead);
            foreach (var failure in _cache.StoreMetadataFailureCategories)
                _log.Write(operation,EpicDiagnosticStage.StoreMetadataUnavailable,failure);
            progress?.Report("Comprobando instalaciones locales de Epic… (70%)");
            var installed = await Task.Run(() => _scanner.Scan(), ct);
            _log.Write(operation,EpicDiagnosticStage.InstallationsScanned);
            // Local discovery has no ownership semantics; the account snapshot below is atomic.
            var local = await store.UpsertInstalledGamesAsync(installed.Games, ct);
            progress?.Report("Guardando la biblioteca de Epic… (75%)");
            var report = await store.ApplyEpicSnapshotAsync(new EpicLibrarySnapshot(session.AccountId, items, games.ToArray(), installed, excluded, pending, onlyInstalled), ct);
            LastInventoryCommitted=true;
            _log.Write(operation,EpicDiagnosticStage.InventoryStored);
            progress?.Report("Importando metadatos de Epic… (80%)");
            var metadataUpdated = await store.ApplyEpicCatalogMetadataAsync(session.AccountId, games.ToArray(), ct);
            _log.Write(operation,EpicDiagnosticStage.StoreMetadataImported);
            progress?.Report("Actualizando horas de Epic… (85%)");
            IReadOnlyDictionary<string,long>? times = null;
            try { times = await AuthorizedAsync(s=>api.GetPlaytimeAsync(s, ct)); }
            catch (EpicApiException) { }
            var media = new ConcurrentBag<EpicMediaUpdate>();
            var mediaGames=games.Where(g=>!onlyInstalled || installed.Games.Any(i=>i.ExternalId==g.Item.AppName)).ToArray();
            var mediaCompleted=0;
            await Parallel.ForEachAsync(mediaGames,new ParallelOptions{MaxDegreeOfParallelism=3,CancellationToken=ct},async(game,token)=>
            {
                media.Add(await _cache.GetMediaAsync(game, token));
                progress?.Report($"Actualizando imágenes de Epic · {Interlocked.Increment(ref mediaCompleted)} de {mediaGames.Length} ({(mediaGames.Length == 0 ? 100 : 85 + Volatile.Read(ref mediaCompleted) * 15 / mediaGames.Length)}%)…");
            });
            var enrichment = await store.ApplyEpicEnrichmentAsync(session.AccountId, times, media.ToArray(), ct);
            _log.Write(operation,EpicDiagnosticStage.Completed);
            return report with { Added = report.Added + local.AddedGames, Linked = report.Linked + local.LinkedCopies,
                PlaytimeUpdated = enrichment.PlaytimeUpdated, MediaUpdated = enrichment.MediaUpdated, EnrichmentPending = enrichment.Pending,
                PlaytimeUnavailable=enrichment.PlaytimeUnavailable, MetadataUpdated=metadataUpdated };
        }
        catch(OperationCanceledException) { _log.Write(operation,EpicDiagnosticStage.Cancelled); throw; }
        catch(EpicApiException exception) { exception.OperationId=operation; _log.Write(operation,EpicDiagnosticStage.Failed,exception.Failure); throw; }
        catch(Exception exception) when(exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { _log.Write(operation,EpicDiagnosticStage.Failed,EpicFailure.Storage); throw new EpicApiException(EpicFailure.Storage,"No se pudieron actualizar los datos de Epic. Comprueba el acceso al archivo de biblioteca y vuelve a intentarlo."){OperationId=operation}; }
        finally { _sync.Release(); }
    }
    public void Dispose() { if (cache is null) _cache.Dispose(); }
}
