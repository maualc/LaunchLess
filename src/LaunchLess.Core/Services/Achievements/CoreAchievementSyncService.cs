using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Cross-platform achievement synchronization service supporting Steam (Web API + Community HTML/XML + global rarity),
/// Epic, GOG, RetroAchievements, and runtime plugin achievement providers, with <see cref="AchievementIconCache"/> badge caching.
/// </summary>
public sealed class CoreAchievementSyncService : IDisposable
{
    private readonly LibraryStore _store;
    private readonly AchievementIconCache? _iconCache;
    private readonly ICoreAchievementProvider[] _providers;
    private readonly ICoreAchievementTargetProvider[] _builtInTargetProviders;
    private volatile ICoreAchievementTargetProvider[] _targetProviders;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _providerLocks = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _globalConcurrency = new(2, 2);

    public CoreAchievementSyncService(
        LibraryStore store,
        IEnumerable<ICoreAchievementProvider> providers,
        AchievementIconCache? iconCache = null,
        IEnumerable<ICoreAchievementTargetProvider>? targetProviders = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _iconCache = iconCache;
        _providers = (providers ?? []).ToArray();
        _builtInTargetProviders = _targetProviders = (targetProviders ?? []).ToArray();
    }

    public IReadOnlyList<string> AvailableProviders => _providers
        .Select(p => p.Provider)
        .Concat(_targetProviders.Select(p => p.Provider))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    public bool IsProviderAvailable(string provider) =>
        _providers.Any(p => string.Equals(p.Provider, provider, StringComparison.Ordinal))
        || _targetProviders.Any(p => string.Equals(p.Provider, provider, StringComparison.Ordinal));

    public void SetPluginProviders(IEnumerable<ICoreAchievementTargetProvider> pluginProviders)
    {
        var extras = (pluginProviders ?? [])
            .Where(p => p.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _targetProviders = extras.Length == 0 ? _builtInTargetProviders : [.. _builtInTargetProviders, .. extras];
    }

    public async Task<AchievementSyncSummary> SyncAsync(GameCopy copy, CancellationToken ct = default, bool forceRefresh = true)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (!forceRefresh && CoreAchievementProviders.SupportsStoreAchievements(copy.Store))
            forceRefresh = await _store.GetPreferenceAsync(CatalogLanguageKey(copy), ct).ConfigureAwait(false) != LocalizationService.CurrentCode;

        var provider = _providers.SingleOrDefault(item => item.CanHandle(copy))
            ?? throw new InvalidOperationException($"No achievement provider is registered for '{copy.Store}'.");

        if (_targetProviders.Any(item => string.Equals(item.Provider, provider.Provider, StringComparison.Ordinal)))
        {
            var target = await _store.GetAchievementTargetForCopyAsync(copy, ct).ConfigureAwait(false);
            var context = await _store.GetAchievementSyncContextAsync(target, locale: LocalizationService.CurrentCode, ct: ct).ConfigureAwait(false);
            context = context with { LegacyCopy = copy };
            var result = await SyncAsync(context, ct, forceRefresh).ConfigureAwait(false);
            if (result.CatalogComplete)
                await CacheIconsAsync(copy, ct).ConfigureAwait(false);
            return result;
        }

        if (!forceRefresh && await _store.IsAchievementProgressFreshAsync(copy, TimeSpan.FromHours(24), ct).ConfigureAwait(false))
        {
            await CacheIconsAsync(copy, ct).ConfigureAwait(false);
            return new AchievementSyncSummary(0, 0, 0, true, true, "Cached");
        }

        var gate = _providerLocks.GetOrAdd(provider.Provider, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _globalConcurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!forceRefresh && await _store.IsAchievementProgressFreshAsync(copy, TimeSpan.FromHours(24), ct).ConfigureAwait(false))
                {
                    await CacheIconsAsync(copy, ct).ConfigureAwait(false);
                    return new AchievementSyncSummary(0, 0, 0, true, true, "Cached");
                }

                AchievementSyncSnapshot snapshot;
                AchievementSyncSummary summary;
                try
                {
                    var target = await _store.GetAchievementTargetForCopyAsync(copy, ct).ConfigureAwait(false);
                    var context = await _store.GetAchievementSyncContextAsync(target, locale: LocalizationService.CurrentCode, ct: ct).ConfigureAwait(false);
                    snapshot = await ReadWithRetryAsync(() => provider.ReadAsync(copy, ct), ct).ConfigureAwait(false);
                    if (!string.Equals(snapshot.Progress.Account.ExternalAccountId, context.Account.ExternalAccountId, StringComparison.Ordinal))
                        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Authentication,
                            "The provider returned a different account than the active connection.");

                    snapshot = snapshot with { Target = target, ExpectedConnectionRevision = context.ConnectionRevision };
                    summary = await _store.SaveAchievementSnapshotAsync(snapshot, ct).ConfigureAwait(false);
                    await MarkCatalogLanguageAsync(snapshot, summary, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await _store.RecordAchievementSyncFailureAsync(copy, Classify(ex), CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                if (summary.CatalogComplete)
                    await CacheIconsAsync(copy, ct).ConfigureAwait(false);
                return summary;
            }
            finally
            {
                _globalConcurrency.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AchievementSyncSummary> SyncAsync(
        AchievementSyncContext context,
        CancellationToken ct = default,
        bool forceRefresh = true)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.Locale))
            context = context with { Locale = LocalizationService.CurrentCode };
        if (context.Target.Provider != context.Account.Provider || !AchievementMode.IsValid(context.Mode))
            throw new InvalidOperationException("Sync context does not match the active account or mode.");

        var provider = _targetProviders.SingleOrDefault(item => string.Equals(item.Provider, context.Target.Provider, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Achievement target provider '{context.Target.Provider}' is not registered.");

        if (!forceRefresh && await _store.IsAchievementProgressFreshAsync(context, TimeSpan.FromHours(24), ct).ConfigureAwait(false))
            return new AchievementSyncSummary(0, 0, 0, true, true, "Cached");

        var gate = _providerLocks.GetOrAdd($"{provider.Provider}\0{context.Account.ExternalAccountId}", static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _globalConcurrency.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!forceRefresh && await _store.IsAchievementProgressFreshAsync(context, TimeSpan.FromHours(24), ct).ConfigureAwait(false))
                    return new AchievementSyncSummary(0, 0, 0, true, true, "Cached");

                try
                {
                    var catalog = await ReadWithRetryAsync(() => provider.ReadCatalogAsync(context, ct), ct).ConfigureAwait(false);
                    if (catalog.Provider != provider.Provider || catalog.ScopeId != context.Target.ScopeId)
                        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                            "Received catalog belongs to a different title or scope.");

                    var progress = await ReadWithRetryAsync(() => provider.ReadProgressAsync(context, catalog, ct), ct).ConfigureAwait(false);
                    if (progress.Provider != provider.Provider
                        || progress.ScopeId != context.Target.ScopeId
                        || progress.Account.ExternalAccountId != context.Account.ExternalAccountId
                        || progress.Mode != context.Mode)
                    {
                        throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                            "Received progress does not match the active account, title, or mode.");
                    }

                    var snapshot = new AchievementSyncSnapshot(catalog, progress, context.Target, context.ConnectionRevision);
                    var summary = await _store.SaveAchievementSnapshotAsync(snapshot, ct).ConfigureAwait(false);
                    await MarkCatalogLanguageAsync(snapshot, summary, ct).ConfigureAwait(false);

                    if (summary.CatalogComplete && _iconCache is not null)
                    {
                        var view = await _store.GetAchievementTitleViewAsync(
                            context.Target.Provider,
                            context.Target.ExternalTitleId,
                            context.Target.PlatformVariant,
                            context.Mode,
                            ct).ConfigureAwait(false);
                        await _iconCache.CacheAsync(view.Achievements, ct).ConfigureAwait(false);
                    }

                    if (string.Equals(context.Target.Provider, "RetroAchievements", StringComparison.Ordinal))
                    {
                        try
                        {
                            var backlogSync = new RetroAchievementsBacklogSyncService(_store);
                            await backlogSync.ApplyIfEnabledForCopyIdAsync(context.Target.GameId, context.Target.GameCopyId, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            AppDiagnosticsLog.Warning("CoreAchievementSyncService", "Auto-backlog update skipped after RA sync.", ex);
                        }
                    }

                    return summary;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    await _store.RecordAchievementSyncFailureAsync(context, Classify(ex), CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
            }
            finally
            {
                _globalConcurrency.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AchievementSyncSummary> SyncBoundEmulatorCopyAsync(
        GameCopy copy,
        string mode,
        CancellationToken ct = default,
        bool forceRefresh = true)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (!AchievementMode.IsValid(mode) || mode == AchievementMode.Default)
            mode = AchievementMode.Softcore;

        var target = await _store.GetRetroAchievementsTargetForCopyAsync(copy.Id, ct).ConfigureAwait(false)
            ?? throw new CoreAchievementProviderException(AchievementSyncFailureKind.Association,
                "This ROM is not yet linked to a RetroAchievements game.");
        var context = await _store.GetAchievementSyncContextAsync(target, mode, LocalizationService.CurrentCode, ct: ct).ConfigureAwait(false);
        return await SyncAsync(context, ct, forceRefresh).ConfigureAwait(false);
    }

    public async Task<AchievementBatchSummary> SyncAllTitlesAsync(
        string providerId,
        string mode,
        IProgress<AchievementSyncQueueProgress>? progress = null,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (!AchievementMode.IsValid(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        var discovery = _targetProviders.OfType<ICoreAchievementTitleDiscoverySource>()
            .SingleOrDefault(item => string.Equals(item.Provider, providerId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{providerId} does not support title history discovery.");
        var identity = _targetProviders.OfType<ICoreAchievementIdentityService>()
            .SingleOrDefault(item => string.Equals(item.Provider, providerId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{providerId} does not support account identity validation.");

        var account = await identity.ValidateIdentityAsync(ct).ConfigureAwait(false);
        var discovered = await discovery.DiscoverTitlesAsync(account, ct).ConfigureAwait(false);
        IEnumerable<AchievementTarget> combined = discovered;
        if (string.Equals(providerId, "RetroAchievements", StringComparison.Ordinal))
        {
            var romBound = await _store.GetBoundRetroAchievementsTargetsAsync(ct).ConfigureAwait(false);
            combined = discovered.Concat(romBound);
        }

        var targets = combined
            .Where(t => t.Provider == providerId && !string.IsNullOrWhiteSpace(t.ScopeId))
            .DistinctBy(t => (t.ExternalTitleId, t.ScopeId))
            .ToArray();

        var finished = 0;
        var updated = 0;
        var cached = 0;
        var unsupported = 0;
        var notExposed = 0;
        var failed = 0;
        AchievementSyncFailureKind? failureKind = null;

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = "synced";
            try
            {
                var context = await _store.GetAchievementSyncContextAsync(target, mode, LocalizationService.CurrentCode, ct: ct).ConfigureAwait(false);
                var result = await SyncAsync(context, ct, forceRefresh).ConfigureAwait(false);
                switch (result.Status)
                {
                    case "Cached": cached++; outcome = "recent cache"; break;
                    case "Unsupported": unsupported++; outcome = "no achievements"; break;
                    case "NotExposed": notExposed++; outcome = "progress not exposed"; break;
                    case "Private" or "PrivateOrUnavailable" or "AuthenticationRequired": notExposed++; outcome = "progress unavailable"; break;
                    default: updated++; outcome = result.ProgressComplete ? "synced" : "partial"; break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                failureKind ??= ClassifyFailureKind(ex);
                outcome = "error; cached data kept";
            }

            finished++;
            progress?.Report(new AchievementSyncQueueProgress(finished, targets.Length, $"{providerId} · {target.Title ?? target.ExternalTitleId}", outcome));
        }

        return new AchievementBatchSummary(targets.Length, updated, cached, unsupported, notExposed, failed, failureKind);
    }

    public async Task<AchievementBatchSummary> SyncAllAsync(
        IEnumerable<GameCopy> copies,
        IProgress<AchievementSyncQueueProgress>? progress = null,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        var candidates = copies
            .Where(copy => _providers.Any(provider => provider.CanHandle(copy)))
            .GroupBy(copy => (copy.Store, Scope: copy.ProviderNamespace ?? copy.ExternalId))
            .Select(group => group.First())
            .ToArray();

        var finished = 0;
        var updated = 0;
        var cached = 0;
        var unsupported = 0;
        var notExposed = 0;
        var failed = 0;
        var runIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var interrupted = false;
        var firstFailureKind = 0;

        try
        {
            foreach (var group in candidates.GroupBy(copy => copy.Store, StringComparer.Ordinal))
            {
                var runId = await _store.BeginAchievementSyncRunAsync(group.Key, group, ct).ConfigureAwait(false);
                if (runId is not null)
                    runIds[group.Key] = runId;
            }

            await Parallel.ForEachAsync(
                candidates,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (copy, token) =>
                {
                    string outcome;
                    try
                    {
                        var result = await SyncAsync(copy, token, forceRefresh).ConfigureAwait(false);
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
                            await _store.RecordAchievementSyncRunItemAsync(runId, copy, itemStatus, ct: CancellationToken.None).ConfigureAwait(false);

                        switch (result.Status)
                        {
                            case "Cached": Interlocked.Increment(ref cached); outcome = "recent cache"; break;
                            case "Unsupported": Interlocked.Increment(ref unsupported); outcome = "no achievements"; break;
                            case "NotExposed" or "Private" or "PrivateOrUnavailable" or "AuthenticationRequired":
                                Interlocked.Increment(ref notExposed); outcome = "progress unavailable"; break;
                            default:
                                Interlocked.Increment(ref updated); outcome = result.ProgressComplete ? "synced" : "partial"; break;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        if (runIds.TryGetValue(copy.Store, out var runId))
                            await _store.RecordAchievementSyncRunItemAsync(runId, copy, "Canceled", ct: CancellationToken.None).ConfigureAwait(false);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref firstFailureKind, (int)ClassifyFailureKind(ex) + 1, 0);
                        Interlocked.Increment(ref failed);
                        outcome = "error; cache preserved";
                        if (runIds.TryGetValue(copy.Store, out var runId))
                            await _store.RecordAchievementSyncRunItemAsync(runId, copy, "Failed", Classify(ex), CancellationToken.None).ConfigureAwait(false);
                    }

                    var current = Interlocked.Increment(ref finished);
                    progress?.Report(new AchievementSyncQueueProgress(current, candidates.Length, $"{copy.Store} · {copy.ExternalId}", outcome));
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            interrupted = true;
            throw;
        }
        finally
        {
            foreach (var runId in runIds.Values)
            {
                var finalState = interrupted ? "Interrupted" : failed > 0 ? "CompletedWithErrors" : "Completed";
                await _store.FinishAchievementSyncRunAsync(runId, finalState, CancellationToken.None).ConfigureAwait(false);
            }
        }

        // Opportunistically backfill missing Steam global rarities when Steam copies were synced.
        if (!interrupted && candidates.Any(c => string.Equals(c.Store, "Steam", StringComparison.Ordinal)))
        {
            try { await BackfillSteamRarityAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("CoreAchievementSyncService", "Steam rarity backfill skipped.", ex);
            }
        }

        return new AchievementBatchSummary(
            candidates.Length,
            updated,
            cached,
            unsupported,
            notExposed,
            failed,
            firstFailureKind == 0 ? null : (AchievementSyncFailureKind)(firstFailureKind - 1));
    }

    public async Task<AchievementCopyView> RefreshCatalogLanguageAsync(
        GameCopy copy,
        AchievementCopyView cached,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(cached);
        if (!cached.IsConnected || cached.Achievements.Count == 0 || !CoreAchievementProviders.SupportsStoreAchievements(copy.Store))
            return cached;
        if (await _store.GetPreferenceAsync(CatalogLanguageKey(copy), ct).ConfigureAwait(false) == LocalizationService.CurrentCode)
            return cached;

        try
        {
            await SyncAsync(copy, ct, forceRefresh: true).ConfigureAwait(false);
            return await _store.GetAchievementViewAsync(copy.Id, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return cached with { Status = LocalizationService.Translate("No se pudo actualizar el idioma de los logros. Se muestran los datos guardados.") };
        }
    }

    public Task<(int Updated, int Pending)> BackfillSteamRarityAsync(
        CancellationToken ct = default,
        IReadOnlySet<uint>? appIds = null) =>
        CoreSteamAchievementRarity.BackfillAsync(_store, ct, appIds: appIds);

    private async Task CacheIconsAsync(GameCopy copy, CancellationToken ct)
    {
        if (_iconCache is null)
            return;
        var view = await _store.GetAchievementViewAsync(copy.Id, ct).ConfigureAwait(false);
        await _iconCache.CacheAsync(view.Achievements, ct).ConfigureAwait(false);
    }

    private static string CatalogLanguageKey(GameCopy copy) =>
        $"achievement.localized.{copy.Store}.{copy.ProviderNamespace ?? copy.ExternalId}";

    private Task MarkCatalogLanguageAsync(AchievementSyncSnapshot snapshot, AchievementSyncSummary summary, CancellationToken ct) =>
        summary.CatalogComplete || snapshot.Progress.Status == "Unsupported"
            ? _store.SetPreferenceAsync($"achievement.localized.{snapshot.Catalog.Provider}.{snapshot.Catalog.ScopeId}", snapshot.Catalog.Locale, ct)
            : Task.CompletedTask;

    private static async Task<T> ReadWithRetryAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (CoreAchievementProviderException ex) when (attempt < maxAttempts
                && ex.Kind is AchievementSyncFailureKind.RateLimited or AchievementSyncFailureKind.ServiceUnavailable or AchievementSyncFailureKind.Network)
            {
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1)));
                if (delay > TimeSpan.FromSeconds(30))
                    throw;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is HttpRequestException or IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1))), ct).ConfigureAwait(false);
            }
        }
    }

    private static string Classify(Exception ex) => ClassifyFailureKind(ex) switch
    {
        AchievementSyncFailureKind.Authentication => "Autenticación",
        AchievementSyncFailureKind.Permission => "Permisos",
        AchievementSyncFailureKind.RateLimited => "Límite temporal",
        AchievementSyncFailureKind.ServiceUnavailable => "Servicio no disponible",
        AchievementSyncFailureKind.Network => "Red",
        AchievementSyncFailureKind.Storage => "Almacenamiento",
        AchievementSyncFailureKind.Association => "Asociación pendiente",
        AchievementSyncFailureKind.Protocol => "Respuesta incompatible",
        _ => "Error"
    };

    private static AchievementSyncFailureKind ClassifyFailureKind(Exception ex) => ex switch
    {
        CoreAchievementProviderException providerEx => providerEx.Kind,
        CoreSteamConnectionRequiredException => AchievementSyncFailureKind.Authentication,
        EpicApiException { Failure: EpicFailure.Authentication } => AchievementSyncFailureKind.Authentication,
        EpicApiException { Failure: EpicFailure.Permission } => AchievementSyncFailureKind.Permission,
        EpicApiException { Failure: EpicFailure.RateLimited } => AchievementSyncFailureKind.RateLimited,
        EpicApiException { Failure: EpicFailure.Service } => AchievementSyncFailureKind.ServiceUnavailable,
        EpicApiException { Failure: EpicFailure.Storage } => AchievementSyncFailureKind.Storage,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => AchievementSyncFailureKind.Authentication,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => AchievementSyncFailureKind.Permission,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => AchievementSyncFailureKind.RateLimited,
        HttpRequestException => AchievementSyncFailureKind.ServiceUnavailable,
        IOException => AchievementSyncFailureKind.Network,
        SqliteException => AchievementSyncFailureKind.Storage,
        InvalidOperationException or JsonException or FormatException => AchievementSyncFailureKind.Protocol,
        _ => AchievementSyncFailureKind.Unknown
    };

    public void Dispose()
    {
        _globalConcurrency.Dispose();
        foreach (var gate in _providerLocks.Values)
            gate.Dispose();
    }
}
