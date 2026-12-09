using System.Collections.Concurrent;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Epic;

namespace LaunchLess.Desktop.Services.Epic;

public sealed class EpicLibraryConnection(EpicApiClient api, EpicSessionManager sessions, LibraryStore library)
{
    public async Task<EpicSyncReport> ConnectAsync(string code, IProgress<string>? progress, CancellationToken ct)
    {
        var result = await new EpicAuthenticationService(api).AuthenticateAsync(code, progress, ct).ConfigureAwait(false);
        await sessions.SaveAsync(result.Session, ct).ConfigureAwait(false);
        return await StoreLibraryAsync(result.Session, result.Items, progress, ct).ConfigureAwait(false);
    }

    public async Task<EpicSyncReport> SyncAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var session = await sessions.GetValidAsync(ct: ct).ConfigureAwait(false);
        try
        {
            var items = await api.GetLibraryAsync(session, progress, ct).ConfigureAwait(false);
            return await StoreLibraryAsync(session, items, progress, ct).ConfigureAwait(false);
        }
        catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
        {
            session = await sessions.GetValidAsync(forceRenewal: true, ct: ct, rejectedAccessToken: session.AccessToken).ConfigureAwait(false);
            var items = await api.GetLibraryAsync(session, progress, ct).ConfigureAwait(false);
            return await StoreLibraryAsync(session, items, progress, ct).ConfigureAwait(false);
        }
    }

    public Task DisconnectAsync(CancellationToken ct) => sessions.DisconnectAsync(ct);

    private async Task<EpicSyncReport> StoreLibraryAsync(EpicSession session, IReadOnlyList<EpicLibraryItem> items,
        IProgress<string>? progress, CancellationToken ct)
    {
        var mediaRoot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(library.DatabasePath))!, "Media", "Epic");
        using var cache = new EpicCatalogCache(mediaRoot);
        var eligible = items.Where(EpicApiClient.IsLibraryApplication).ToArray();
        var games = new ConcurrentBag<EpicOwnedGame>();
        var excluded = items.Count - eligible.Length;
        var pending = 0;
        var completed = 0;
        await Parallel.ForEachAsync(eligible, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (item, token) =>
            {
                try
                {
                    var catalog = await cache.GetCatalogAsync(api, session, item, token).ConfigureAwait(false);
                    if (catalog is null) Interlocked.Increment(ref pending);
                    else if (!EpicApiClient.IsPlayableCatalogItem(catalog)) Interlocked.Increment(ref excluded);
                    else games.Add(new EpicOwnedGame(item, catalog.Title.Length > 0 ? catalog.Title : item.Title ?? item.AppName,
                        catalog.ManagedBy, catalog));
                }
                catch (EpicApiException error) when (error.Failure is EpicFailure.Protocol or EpicFailure.RateLimited or EpicFailure.Service)
                {
                    Interlocked.Increment(ref pending);
                }
                progress?.Report($"Epic catalog {Interlocked.Increment(ref completed)} / {eligible.Length}");
            }).ConfigureAwait(false);

        var visibleGames = games.ToArray();
        var snapshot = new EpicLibrarySnapshot(session.AccountId, items, visibleGames, new EpicInstalledScan([], false), excluded, pending);
        var report = await library.ApplyEpicSnapshotAsync(snapshot, ct).ConfigureAwait(false);
        var metadata = await library.ApplyEpicCatalogMetadataAsync(session.AccountId, visibleGames, ct).ConfigureAwait(false);

        IReadOnlyDictionary<string, long>? playtimes = null;
        try
        {
            progress?.Report("Reading Epic playtime…");
            playtimes = await api.GetPlaytimeAsync(session, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (EpicApiException) { }

        // Download and persist Epic covers/backgrounds locally (matching Windows EpicLibrarySyncService)
        // so covers render from disk with zero network latency or flickering.
        var mediaBag = new ConcurrentBag<EpicMediaUpdate>();
        var mediaTargets = visibleGames.Where(g => g.Catalog is { Images.Count: > 0 }).ToArray();
        var mediaCompleted = 0;
        await Parallel.ForEachAsync(mediaTargets, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (game, token) =>
            {
                var update = await cache.GetMediaAsync(game, token).ConfigureAwait(false);
                if (update.CoverUrl is not null || update.BackgroundUrl is not null
                    || update.CoverPath is not null || update.BackgroundPath is not null)
                {
                    mediaBag.Add(update);
                }
                progress?.Report($"Epic artwork {Interlocked.Increment(ref mediaCompleted)} / {mediaTargets.Length}");
            }).ConfigureAwait(false);
        var mediaUpdates = mediaBag.ToArray();

        if (playtimes is not null || mediaUpdates.Length > 0)
        {
            try
            {
                var enrichment = await library.ApplyEpicEnrichmentAsync(session.AccountId, playtimes, mediaUpdates, ct).ConfigureAwait(false);
                return report with
                {
                    MetadataUpdated = metadata,
                    PlaytimeUpdated = enrichment.PlaytimeUpdated,
                    MediaUpdated = enrichment.MediaUpdated,
                    EnrichmentPending = enrichment.Pending,
                    PlaytimeUnavailable = enrichment.PlaytimeUnavailable
                };
            }
            catch (EpicApiException) { }
        }

        return report with { MetadataUpdated = metadata };
    }
}
