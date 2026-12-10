using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using System.Net.Http;

namespace LaunchLess.Desktop.Services.Achievements;

public interface IAchievementProvider
{
    string Provider { get; }
    bool CanHandle(GameCopy copy);
    Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct);
}

public sealed class SteamAchievementProvider(
    SteamIntegrationService steam,
    SteamCredentialStore credentials,
    SteamWebSessionStore webSessions,
    SteamCommunityAchievementClient community,
    Func<string> getSteamId) : IAchievementProvider
{
    public string Provider => "Steam";
    public bool CanHandle(GameCopy copy) => copy.Store == Provider;

    public async Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct)
    {
        var appId = uint.TryParse(copy.ExternalId, out var parsedAppId) ? parsedAppId : 0;
        if (appId == 0) throw new InvalidOperationException("La copia seleccionada no tiene un AppID de Steam válido.");

        var activeMethod = await webSessions.GetActiveMethodAsync(ct);
        var webSession = await webSessions.GetAsync(ct);
        var steamId = getSteamId();
        string? apiKey;
        try { apiKey = await credentials.GetApiKeyAsync(ct); }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
        { apiKey = null; }

        var webSessionCanRead = webSession?.AchievementsAvailable == true;
        var activeWebMatches = webSession is not null && (string.IsNullOrWhiteSpace(steamId)
            || string.Equals(steamId, webSession.AccountId, StringComparison.Ordinal));
        if (string.Equals(activeMethod, "web", StringComparison.OrdinalIgnoreCase))
        {
            if (webSession is null)
                throw new InvalidOperationException("La sesión web de Steam necesita reconexión. Vuelve a conectar Steam desde la página oficial.");
            if (!string.IsNullOrWhiteSpace(apiKey) && string.Equals(steamId, webSession.AccountId, StringComparison.Ordinal))
            {
                AchievementSyncSnapshot? apiSnapshot = null;
                try
                {
                    apiSnapshot = await steam.GetAchievementSnapshotAsync(copy, apiKey, webSession.AccountId, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception exception) when (webSessionCanRead
                    && exception is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or FormatException) { }
                if (apiSnapshot is not null)
                {
                    await EnsureSameSteamSession(webSessions, webSession, activeMethod, ct);
                    return apiSnapshot;
                }
            }
            if (webSessionCanRead)
            {
                var communitySnapshot = await community.GetAchievementSnapshotAsync(webSession, appId, ct);
                await EnsureSameSteamSession(webSessions, webSession, activeMethod, ct);
                return communitySnapshot;
            }
            throw new InvalidOperationException("La sesión web permite sincronizar biblioteca y horas, pero no tiene una sesión válida de Steam Community para logros. Vuelve a conectar Steam o configura la clave API.");
        }

        if (!string.IsNullOrWhiteSpace(apiKey) && !string.IsNullOrWhiteSpace(steamId))
        {
            try
            {
                var apiSnapshot = await steam.GetAchievementSnapshotAsync(copy, apiKey, steamId, ct);
                if (!string.Equals(getSteamId(), steamId, StringComparison.Ordinal))
                    throw new InvalidOperationException("El perfil de Steam cambió durante la sincronización. No se guardaron esos datos.");
                return apiSnapshot;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception exception) when (webSessionCanRead && activeWebMatches
                && string.Equals(webSession!.AccountId, steamId, StringComparison.Ordinal)
                && exception is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or FormatException)
            {
                var communitySnapshot = await community.GetAchievementSnapshotAsync(webSession!, appId, ct);
                await EnsureSameSteamSession(webSessions, webSession!, activeMethod, ct);
                return communitySnapshot;
            }
        }

        if (webSessionCanRead && activeWebMatches)
        {
            var communitySnapshot = await community.GetAchievementSnapshotAsync(webSession!, appId, ct);
            await EnsureSameSteamSession(webSessions, webSession!, activeMethod, ct);
            return communitySnapshot;
        }
        throw new InvalidOperationException("Conecta Steam desde Conexiones para cargar tus logros.");
    }

    private static async Task EnsureSameSteamSession(SteamWebSessionStore store, SteamWebSessionCandidate expected,
        string? expectedMethod, CancellationToken ct)
    {
        var current = await store.GetAsync(ct);
        var currentMethod = await store.GetActiveMethodAsync(ct);
        if (current is null || !string.Equals(current.AccountId, expected.AccountId, StringComparison.Ordinal)
            || !string.Equals(current.ProfileId, expected.ProfileId, StringComparison.Ordinal)
            || !string.Equals(currentMethod, expectedMethod, StringComparison.Ordinal))
            throw new InvalidOperationException("La cuenta de Steam cambió durante la sincronización. No se guardaron esos datos.");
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

public sealed class AchievementSyncService
{
    private readonly LibraryStore store;
    private readonly AchievementIconCache? iconCache;
    private readonly IAchievementProvider[] _providers;
    private readonly IAchievementTargetProvider[] _builtInTargetProviders;
    private volatile IAchievementTargetProvider[] _targetProviders;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _providerLocks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _globalConcurrency = new(2, 2);
    public AchievementProviderRegistry Registry { get; }

    public AchievementSyncService(LibraryStore store, IEnumerable<IAchievementProvider> providers,
        AchievementIconCache? iconCache = null, IEnumerable<IAchievementTargetProvider>? targetProviders = null)
    {
        this.store = store;
        this.iconCache = iconCache;
        _providers = providers.ToArray();
        _builtInTargetProviders = _targetProviders = (targetProviders ?? []).ToArray();
        Registry = new(_providers, _targetProviders);
    }

    public void SetPluginProviders(IEnumerable<IAchievementTargetProvider> pluginProviders)
    {
        var extras = pluginProviders
            .Where(p => p.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _targetProviders = extras.Length == 0 ? _builtInTargetProviders : [.. _builtInTargetProviders, .. extras];
    }

    public async Task<AchievementSyncSummary> SyncAsync(GameCopy copy, CancellationToken ct = default, bool forceRefresh = true)
    {
        if (!forceRefresh && AchievementProviderRegistry.SupportsStoreAchievements(copy.Store))
            forceRefresh = await store.GetPreferenceAsync(CatalogLanguageKey(copy), ct) != LocalizationService.CurrentCode;
        var provider = _providers.SingleOrDefault(item => item.CanHandle(copy));
        if (provider is null) throw new InvalidOperationException("El origen seleccionado no tiene un conector de logros.");
        if (_targetProviders.Any(item => item.Provider == provider.Provider))
        {
            var target = await store.GetAchievementTargetForCopyAsync(copy, ct);
            var context = await store.GetAchievementSyncContextAsync(target, locale: LocalizationService.CurrentCode, ct: ct);
            context = context with { LegacyCopy = copy };
            var result = await SyncAsync(context, ct, forceRefresh);
            if (result.CatalogComplete) await CacheIconsAsync(copy, ct);
            return result;
        }
        if (!forceRefresh && await store.IsAchievementProgressFreshAsync(copy, TimeSpan.FromHours(24), ct))
        {
            await CacheIconsAsync(copy, ct);
            return new(0, 0, 0, true, true, "Cached");
        }
        var gate = _providerLocks.GetOrAdd(provider.Provider, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await _globalConcurrency.WaitAsync(ct);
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
                var target = await store.GetAchievementTargetForCopyAsync(copy, ct);
                var context = await store.GetAchievementSyncContextAsync(target, locale: LocalizationService.CurrentCode, ct: ct);
                snapshot = await provider.ReadAsync(copy, ct);
                if (snapshot.Progress.Account.ExternalAccountId != context.Account.ExternalAccountId)
                    throw new AchievementProviderException(AchievementSyncFailureKind.Authentication,
                        "El proveedor devolvió otra cuenta que la conexión activa.");
                snapshot = snapshot with { Target = target, ExpectedConnectionRevision = context.ConnectionRevision };
                summary = await store.SaveAchievementSnapshotAsync(snapshot, ct);
                await MarkCatalogLanguageAsync(snapshot, summary, ct);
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
            finally { _globalConcurrency.Release(); }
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
        AchievementProviderException { Kind: AchievementSyncFailureKind.Authentication } => "Autenticación",
        AchievementProviderException { Kind: AchievementSyncFailureKind.Permission } => "Permisos",
        AchievementProviderException { Kind: AchievementSyncFailureKind.RateLimited } => "Límite temporal",
        AchievementProviderException { Kind: AchievementSyncFailureKind.ServiceUnavailable } => "Servicio no disponible",
        AchievementProviderException { Kind: AchievementSyncFailureKind.Storage } => "Almacenamiento",
        AchievementProviderException { Kind: AchievementSyncFailureKind.Association } => "Asociación pendiente",
        AchievementProviderException { Kind: AchievementSyncFailureKind.Protocol } => "Respuesta incompatible",
        HttpRequestException or IOException => "Red",
        InvalidOperationException or System.Text.Json.JsonException or FormatException => "Respuesta incompatible",
        _ => "Error"
    };

    public async Task<AchievementSyncSummary> SyncAsync(AchievementSyncContext context,
        CancellationToken ct = default, bool forceRefresh = true)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.Locale))
            context = context with { Locale = LocalizationService.CurrentCode };
        if (context.Target.Provider != context.Account.Provider || !AchievementMode.IsValid(context.Mode))
            throw new InvalidOperationException("El contexto de sincronización no coincide con la cuenta o modalidad activa.");
        var provider = _targetProviders.SingleOrDefault(item => item.Provider == context.Target.Provider)
            ?? throw new InvalidOperationException("La fuente de logros seleccionada aún no tiene un adaptador habilitado.");
        if (!forceRefresh && await store.IsAchievementProgressFreshAsync(context, TimeSpan.FromHours(24), ct))
            return new(0, 0, 0, true, true, "Cached");

        var gate = _providerLocks.GetOrAdd($"{provider.Provider}\0{context.Account.ExternalAccountId}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await _globalConcurrency.WaitAsync(ct);
            try
            {
                if (!forceRefresh && await store.IsAchievementProgressFreshAsync(context, TimeSpan.FromHours(24), ct))
                    return new(0, 0, 0, true, true, "Cached");
                try
                {
                    var catalog = await ReadWithRetryAsync(() => provider.ReadCatalogAsync(context, ct), ct);
                    if (catalog.Provider != provider.Provider || catalog.ScopeId != context.Target.ScopeId)
                        throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                            "El catálogo recibido pertenece a otro título o conjunto.");
                    var progress = await ReadWithRetryAsync(() => provider.ReadProgressAsync(context, catalog, ct), ct);
                    if (progress.Provider != provider.Provider || progress.ScopeId != context.Target.ScopeId
                        || progress.Account.ExternalAccountId != context.Account.ExternalAccountId || progress.Mode != context.Mode)
                        throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                            "El progreso recibido no coincide con la cuenta, el título o la modalidad seleccionados.");
                    var snapshot = new AchievementSyncSnapshot(catalog, progress, context.Target, context.ConnectionRevision);
                    var summary = await store.SaveAchievementSnapshotAsync(snapshot, ct);
                    await MarkCatalogLanguageAsync(snapshot, summary, ct);
                    if (string.Equals(context.Target.Provider, "RetroAchievements", StringComparison.Ordinal))
                    {
                        try
                        {
                            var backlogSync = new LaunchLess.Desktop.Services.Emulation.RetroAchievementsBacklogSyncService(store);
                            await backlogSync.ApplyIfEnabledForCopyIdAsync(context.Target.GameId, context.Target.GameCopyId, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            AppDiagnosticsLog.Warning("RetroAchievementsBacklogSync", "Auto-backlog update skipped after RA sync.", ex);
                        }
                    }
                    return summary;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    await store.RecordAchievementSyncFailureAsync(context, Classify(exception), CancellationToken.None);
                    throw;
                }
            }
            finally { _globalConcurrency.Release(); }
        }
        finally { gate.Release(); }
    }

    private static string CatalogLanguageKey(GameCopy copy) =>
        $"achievement.localized.{copy.Store}.{copy.ProviderNamespace ?? copy.ExternalId}";

    private Task MarkCatalogLanguageAsync(AchievementSyncSnapshot snapshot, AchievementSyncSummary summary, CancellationToken ct) =>
        summary.CatalogComplete || snapshot.Progress.Status == "Unsupported"
            ? store.SetPreferenceAsync($"achievement.localized.{snapshot.Catalog.Provider}.{snapshot.Catalog.ScopeId}", snapshot.Catalog.Locale, ct)
            : Task.CompletedTask;

    public async Task<AchievementCopyView> RefreshCatalogLanguageAsync(GameCopy copy, AchievementCopyView cached, CancellationToken ct)
    {
        if (!cached.IsConnected || cached.Achievements.Count == 0 || !AchievementProviderRegistry.SupportsStoreAchievements(copy.Store)) return cached;
        // Older Community imports could be tagged English while containing account-language text.
        // A marker written only after a localized sync also repairs those catalogs once.
        if (await store.GetPreferenceAsync(CatalogLanguageKey(copy), ct) == LocalizationService.CurrentCode) return cached;
        try
        {
            await SyncAsync(copy, ct, forceRefresh: true);
            return await store.GetAchievementViewAsync(copy.Id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return cached with { Status = LocalizationService.Translate("No se pudo actualizar el idioma de los logros. Se muestran los datos guardados.") };
        }
    }

    private static async Task<T> ReadWithRetryAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        const int maximumAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try { return await read(); }
            catch (AchievementProviderException exception) when (attempt < maximumAttempts
                && exception.Kind is AchievementSyncFailureKind.RateLimited or AchievementSyncFailureKind.ServiceUnavailable or AchievementSyncFailureKind.Network)
            {
                var delay = exception.RetryAfter ?? TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1)));
                if (delay > TimeSpan.FromSeconds(30)) throw;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            }
            catch (Exception exception) when (attempt < maximumAttempts && exception is (HttpRequestException or IOException))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1))), ct);
            }
        }
    }

    public async Task<AchievementBatchSummary> SyncAllTitlesAsync(string providerId, string mode,
        IProgress<AchievementSyncQueueProgress>? progress = null, CancellationToken ct = default, bool forceRefresh = false)
    {
        if (!AchievementMode.IsValid(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var discovery = _targetProviders.OfType<IAchievementTitleDiscoverySource>()
            .SingleOrDefault(item => item.Provider == providerId)
            ?? throw new InvalidOperationException($"{providerId} todavía no permite descubrir títulos de historial.");
        var identity = _targetProviders.OfType<IAchievementIdentityService>()
            .SingleOrDefault(item => item.Provider == providerId)
            ?? throw new InvalidOperationException($"{providerId} todavía no permite validar una cuenta.");
        var account = await identity.ValidateIdentityAsync(ct);
        var discovered = await discovery.DiscoverTitlesAsync(account, ct);
        IEnumerable<AchievementTarget> combined = discovered;
        if (providerId == "RetroAchievements")
        {
            var romBound = await store.GetBoundRetroAchievementsTargetsAsync(ct);
            combined = discovered.Concat(romBound);
        }
        var targets = combined
            .Where(target => target.Provider == providerId && !string.IsNullOrWhiteSpace(target.ScopeId))
            .DistinctBy(target => (target.ExternalTitleId, target.ScopeId))
            .ToArray();
        var finished = 0; var updated = 0; var cached = 0; var unsupported = 0; var notExposed = 0; var failed = 0;
        AchievementSyncFailureKind? failureKind = null;
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = "sincronizado";
            try
            {
                var context = await store.GetAchievementSyncContextAsync(target, mode, LocalizationService.CurrentCode, ct: ct);
                var result = await SyncAsync(context, ct, forceRefresh);
                switch (result.Status)
                {
                    case "Cached": cached++; outcome = "caché reciente"; break;
                    case "Unsupported": unsupported++; outcome = "sin logros"; break;
                    case "NotExposed": notExposed++; outcome = "progreso no expuesto"; break;
                    case "Private" or "PrivateOrUnavailable" or "AuthenticationRequired": notExposed++; outcome = "progreso no disponible"; break;
                    default: updated++; outcome = result.ProgressComplete ? "sincronizado" : "parcial"; break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { failed++; failureKind ??= BatchFailureKind(error); outcome = "error; datos previos conservados"; }
            finished++;
            progress?.Report(new(finished, targets.Length, $"{providerId} · {target.Title ?? target.ExternalTitleId}", outcome));
        }
        return new(targets.Length, updated, cached, unsupported, notExposed, failed, failureKind);
    }

    public async Task<AchievementSyncSummary> SyncBoundEmulatorCopyAsync(GameCopy copy, string mode,
        CancellationToken ct = default, bool forceRefresh = true)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (!AchievementMode.IsValid(mode) || mode == AchievementMode.Default)
            mode = AchievementMode.Softcore;
        var target = await store.GetRetroAchievementsTargetForCopyAsync(copy.Id, ct)
            ?? throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                "Esta ROM aún no está vinculada a ningún juego de RetroAchievements.");
        var context = await store.GetAchievementSyncContextAsync(target, mode, LocalizationService.CurrentCode, ct: ct);
        return await SyncAsync(context, ct, forceRefresh);
    }

    public async Task<AchievementBatchSummary> SyncAllAsync(IEnumerable<GameCopy> copies,
        IProgress<AchievementSyncQueueProgress>? progress = null, CancellationToken ct = default, bool forceRefresh = false)
    {
        var candidates = copies.Where(copy => _providers.Any(provider => provider.CanHandle(copy)))
            .GroupBy(copy => (copy.Store, Scope: copy.ProviderNamespace ?? copy.ExternalId))
            .Select(group => group.First()).ToArray();
        var finished = 0; var updated = 0; var cached = 0; var unsupported = 0; var notExposed = 0; var failed = 0;
        var runIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var interrupted = false;
        var firstFailureKind = 0;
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
                        var result = await SyncAsync(copy, token, forceRefresh: forceRefresh);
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
                        Interlocked.CompareExchange(ref firstFailureKind, (int)BatchFailureKind(exception) + 1, 0);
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
        return new(candidates.Length, updated, cached, unsupported, notExposed, failed,
            firstFailureKind == 0 ? null : (AchievementSyncFailureKind)(firstFailureKind - 1));
    }

    private static AchievementSyncFailureKind BatchFailureKind(Exception error) => SyncFailureClassifier.Classify(error) switch
    {
        SyncFailureCategory.Authentication => AchievementSyncFailureKind.Authentication,
        SyncFailureCategory.Permission => AchievementSyncFailureKind.Permission,
        SyncFailureCategory.RateLimited => AchievementSyncFailureKind.RateLimited,
        SyncFailureCategory.Service => AchievementSyncFailureKind.ServiceUnavailable,
        SyncFailureCategory.Offline or SyncFailureCategory.Timeout => AchievementSyncFailureKind.Network,
        SyncFailureCategory.Storage => AchievementSyncFailureKind.Storage,
        _ => AchievementSyncFailureKind.Protocol
    };
}
