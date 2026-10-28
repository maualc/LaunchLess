using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using System.Net.Http;

namespace LauncherLess.Desktop.Services.Achievements;

public interface IAchievementProvider
{
    string Provider { get; }
    bool CanHandle(GameCopy copy);
    Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct);
}

public sealed class SteamAchievementProvider(
    SteamIntegrationService steam,
    SteamCredentialStore credentials,
    Func<string> getSteamId) : IAchievementProvider
{
    public string Provider => "Steam";
    public bool CanHandle(GameCopy copy) => copy.Store == Provider;

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct)
    {
        var apiKey = await credentials.GetApiKeyAsync(ct);
        var steamId = getSteamId();
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(steamId))
            throw new InvalidOperationException("Conecta Steam desde Conexiones para cargar tus logros.");
        var snapshot = await steam.GetAchievementSnapshotAsync(copy, apiKey, steamId, ct);
        if (!string.Equals(getSteamId(), steamId, StringComparison.Ordinal))
            throw new InvalidOperationException("El perfil de Steam cambió durante la sincronización. No se guardaron esos datos.");
        return snapshot;
    }
}

public sealed class EpicAchievementProvider(EpicApiClient api, EpicSessionManager sessions) : IAchievementProvider
{
    public string Provider => "Epic";
    public bool CanHandle(GameCopy copy) => copy.Store == Provider;

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(copy.ProviderNamespace))
            throw new EpicApiException(EpicFailure.Protocol, "Esta copia de Epic aún no tiene un namespace de logros. Actualiza su catálogo y vuelve a intentarlo.");
        var session = await sessions.GetValidAsync(ct: ct);
        AchievementSyncSnapshot snapshot;
        try { snapshot = await api.GetAchievementSnapshotAsync(session, copy.ProviderNamespace, ct); }
        catch (EpicApiException exception) when (exception.Failure == EpicFailure.Authentication)
        {
            var renewed = await sessions.GetValidAsync(forceRenewal: true, ct: ct, rejectedAccessToken: session.AccessToken);
            if (renewed.AccountId != session.AccountId)
                throw new InvalidOperationException("La cuenta de Epic cambió durante la sincronización. Vuelve a intentarlo.");
            snapshot = await api.GetAchievementSnapshotAsync(renewed, copy.ProviderNamespace, ct);
        }
        var current = await sessions.GetValidAsync(ct: ct);
        if (current.AccountId != session.AccountId)
            throw new InvalidOperationException("La cuenta de Epic cambió durante la sincronización. No se guardaron esos datos.");
        return snapshot;
    }
}

public sealed class AchievementSyncService(LibraryStore store, IEnumerable<IAchievementProvider> providers, AchievementIconCache? iconCache = null)
{
    private readonly IAchievementProvider[] _providers = providers.ToArray();
    private readonly Dictionary<string, SemaphoreSlim> _providerLocks = new(StringComparer.Ordinal)
    {
        ["Steam"] = new SemaphoreSlim(1, 1),
        ["Epic"] = new SemaphoreSlim(1, 1)
    };

    public async Task<AchievementSyncSummary> SyncAsync(GameCopy copy, CancellationToken ct = default, bool forceRefresh = true)
    {
        var provider = _providers.SingleOrDefault(item => item.CanHandle(copy));
        if (provider is null) throw new InvalidOperationException("El origen seleccionado no tiene un conector de logros.");
        if (!forceRefresh && await store.IsAchievementProgressFreshAsync(copy, TimeSpan.FromHours(24), ct))
        {
            await CacheIconsAsync(copy, ct);
            return new(0, 0, 0, true, true, "Cached");
        }
        var gate = _providerLocks[provider.Provider];
        await gate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && await store.IsAchievementProgressFreshAsync(copy, TimeSpan.FromHours(24), ct))
            {
                await CacheIconsAsync(copy, ct);
                return new(0, 0, 0, true, true, "Cached");
            }
            AchievementSyncSnapshot snapshot;
            AchievementSyncSummary summary;
            try
            {
                snapshot = await provider.ReadAsync(copy, ct);
                summary = await store.SaveAchievementSnapshotAsync(snapshot, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                await store.RecordAchievementSyncFailureAsync(copy, Classify(exception), CancellationToken.None);
                throw;
            }
            if (summary.CatalogComplete) await CacheIconsAsync(copy, ct);
            return summary;
        }
        finally { gate.Release(); }
    }

    private async Task CacheIconsAsync(GameCopy copy, CancellationToken ct)
    {
        if (iconCache is null) return;
        var view = await store.GetAchievementViewAsync(copy.Id, ct);
        await iconCache.CacheAsync(view.Achievements, ct);
    }

    private static string Classify(Exception exception) => exception switch
    {
        EpicApiException { Failure: EpicFailure.Authentication } => "Autenticación",
        EpicApiException { Failure: EpicFailure.Permission } => "Permisos",
        EpicApiException { Failure: EpicFailure.RateLimited } => "Límite temporal",
        EpicApiException { Failure: EpicFailure.Service } => "Servicio no disponible",
        EpicApiException { Failure: EpicFailure.Storage } => "Almacenamiento",
        EpicApiException { Failure: EpicFailure.Protocol } => "Respuesta incompatible",
        HttpRequestException or IOException => "Red",
        InvalidOperationException or System.Text.Json.JsonException or FormatException => "Respuesta incompatible",
        _ => "Error"
    };

    public async Task<AchievementBatchSummary> SyncAllAsync(IEnumerable<GameCopy> copies,
        IProgress<AchievementSyncQueueProgress>? progress = null, CancellationToken ct = default)
    {
        var candidates = copies.Where(copy => _providers.Any(provider => provider.CanHandle(copy)))
            .GroupBy(copy => (copy.Store, Scope: copy.Store == "Steam" ? copy.ExternalId : copy.ProviderNamespace ?? ""))
            .Select(group => group.First()).ToArray();
        var finished = 0; var updated = 0; var cached = 0; var unsupported = 0; var notExposed = 0; var failed = 0;
        var runIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var interrupted = false;
        try
        {
            foreach (var group in candidates.GroupBy(copy => copy.Store, StringComparer.Ordinal))
            {
                var runId = await store.BeginAchievementSyncRunAsync(group.Key, group, ct);
                if (runId is not null) runIds[group.Key] = runId;
            }
            await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (copy, token) =>
                {
                    string outcome;
                    try
                    {
                        var result = await SyncAsync(copy, token, forceRefresh: false);
                        var itemStatus = result.Status switch
                        {
                            "Cached" => "Cached",
                            "Unsupported" => "Unsupported",
                            "NotExposed" => "NotExposed",
                            "Private" or "PrivateOrUnavailable" or "AuthenticationRequired" => "NotExposed",
                            "Current" => "Current",
                            _ => "Partial"
                        };
                        if (runIds.TryGetValue(copy.Store, out var runId))
                            await store.RecordAchievementSyncRunItemAsync(runId, copy, itemStatus, ct: CancellationToken.None);
                        switch (result.Status)
                        {
                            case "Cached": Interlocked.Increment(ref cached); outcome = "caché reciente"; break;
                            case "Unsupported": Interlocked.Increment(ref unsupported); outcome = "sin logros"; break;
                            case "NotExposed": Interlocked.Increment(ref notExposed); outcome = "progreso no expuesto"; break;
                            case "PrivateOrUnavailable": Interlocked.Increment(ref notExposed); outcome = "perfil privado o progreso no disponible"; break;
                            case "Private": Interlocked.Increment(ref notExposed); outcome = "detalles de juegos privados"; break;
                            case "AuthenticationRequired": Interlocked.Increment(ref notExposed); outcome = "requiere volver a conectar"; break;
                            default: Interlocked.Increment(ref updated); outcome = result.ProgressComplete ? "sincronizado" : "parcial"; break;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        if (runIds.TryGetValue(copy.Store, out var runId))
                            await store.RecordAchievementSyncRunItemAsync(runId, copy, "Canceled", ct: CancellationToken.None);
                        throw;
                    }
                    catch (Exception exception)
                    {
                        Interlocked.Increment(ref failed); outcome = "error; caché conservada";
                        if (runIds.TryGetValue(copy.Store, out var runId))
                            await store.RecordAchievementSyncRunItemAsync(runId, copy, "Failed", Classify(exception), CancellationToken.None);
                    }
                    var current = Interlocked.Increment(ref finished);
                    progress?.Report(new(current, candidates.Length, $"{copy.Store} · {copy.ExternalId}", outcome));
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            interrupted = true;
            throw;
        }
        finally
        {
            foreach (var runId in runIds.Values)
                await store.FinishAchievementSyncRunAsync(runId, interrupted ? "Interrupted" : failed > 0 ? "CompletedWithErrors" : "Completed", CancellationToken.None);
        }
        return new(candidates.Length, updated, cached, unsupported, notExposed, failed);
    }
}
