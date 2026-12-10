using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using System.Net.Http;

namespace LaunchLess.Desktop.Services.Offers;

public sealed class OffersCatalogService : IDisposable
{
    private static readonly TimeSpan AutomaticCadence = TimeSpan.FromHours(4);
    private static readonly TimeSpan ResumeWindow = TimeSpan.FromDays(7);
    private readonly OffersCacheStore _cache;
    private readonly IOfferApiKeyReader? _credentials;
    private readonly SourceRegistration[] _builtInSources;
    private volatile SourceRegistration[] _sources;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private bool _disposed;

    public OffersCatalogService(
        OffersCacheStore cache,
        IOfferApiKeyReader? credentials,
        IGameOffersProvider gamerPower,
        IGameOffersProvider isThereAnyDeal,
        IGameOffersProvider gog,
        IGameOffersProvider gmg,
        IGameOffersProvider humble,
        IGameOffersProvider steam,
        IGameOffersProvider epicStore,
        IGameOffersProvider epicPromotions,
        IGameOffersProvider? xboxStore = null,
        IGameOffersProvider? xboxGamePass = null,
        IGameOffersProvider? playStation = null,
        IGameOffersProvider? steamComingSoon = null)
    {
        _cache = cache;
        _credentials = credentials;
        _builtInSources = _sources =
        [
            new(gamerPower, "Promociones", null, TimeSpan.Zero, AlwaysRefresh: true),
            new(isThereAnyDeal, "Descuentos", null, AutomaticCadence, AlwaysRefresh: true),
            new(steam, "Steam", "steam", AutomaticCadence),
            new(epicStore, "Epic descuentos", "epic", AutomaticCadence),
            new(epicPromotions, "Epic gratis", "epic", AutomaticCadence),
            new(gog, "GOG", "gog", AutomaticCadence),
            new(gmg, "GMG", "gmg", TimeSpan.FromHours(24)),
            new(humble, "Humble", "humble", TimeSpan.FromHours(24)),
            .. xboxStore is null ? [] : new SourceRegistration[] { new(xboxStore, "Xbox", "xbox", AutomaticCadence) },
            .. xboxGamePass is null ? [] : new SourceRegistration[] { new(xboxGamePass, "PC Game Pass", "xbox", TimeSpan.FromHours(24)) },
            .. playStation is null ? [] : new SourceRegistration[] { new(playStation, "PlayStation", "playstation", TimeSpan.FromHours(12)) },
            .. steamComingSoon is null ? [] : new SourceRegistration[] { new(steamComingSoon, "Steam próximamente", "steam", TimeSpan.FromHours(12)) }
        ];
    }

    public event Action<OfferFeedSnapshot>? FeedUpdated;
    public event Action<OfferRefreshProgress>? RefreshProgressChanged;

    public void SetPluginProviders(IEnumerable<IGameOffersProvider> pluginProviders)
    {
        var extras = pluginProviders
            .Where(p => p.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .Select(p => new SourceRegistration(p, p.Provider, null, AutomaticCadence))
            .ToArray();
        _sources = extras.Length == 0 ? _builtInSources : [.. _builtInSources, .. extras];
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _cache.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<OfferFeedSnapshot> ReadCachedAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var stores = storeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.Run(async () =>
        {
            var snapshots = await _cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var partials = await _cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            return CreateSnapshot(country, stores, snapshots, partials, null, null, false);
        }, cancellationToken);
    }

    public Task<bool> HasMissingStoreSourceCacheAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var stores = storeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.Run(async () =>
        {
            var snapshots = await _cache.GetSnapshotMetadataAsync(cancellationToken).ConfigureAwait(false);
            var partials = await _cache.GetPartialSnapshotMetadataAsync(cancellationToken).ConfigureAwait(false);
            return _sources.Any(source =>
            {
                if (source.StoreId is not { } store || !stores.Contains(store)) return false;
                var scope = ScopeFor(source.Provider.Provider, country, stores);
                var hasComplete = snapshots.Any(snapshot => Matches(snapshot.Provider, source.Provider.Provider) && snapshot.ScopeId == scope);
                var hasPartial = partials.Any(snapshot => Matches(snapshot.Provider, source.Provider.Provider) && snapshot.ScopeId == scope);
                return !hasComplete || hasPartial;
            });
        }, cancellationToken);
    }

    public Task<bool> HasPendingCatalogsAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var stores = storeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.Run(async () =>
        {
            var partials = await _cache.GetPartialSnapshotMetadataAsync(cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            return _sources.Where(source => IsEnabled(source, stores)).Any(source =>
            {
                var scope = ScopeFor(source.Provider.Provider, country, stores);
                return partials.Any(snapshot => Matches(snapshot.Provider, source.Provider.Provider)
                    && snapshot.ScopeId == scope && now - snapshot.FetchedAtUtc <= ResumeWindow);
            });
        }, cancellationToken);
    }

    public async Task<OfferRefreshResult> RefreshAsync(
        string countryCode,
        IReadOnlySet<string> storeIds,
        CancellationToken cancellationToken = default,
        bool forceRefresh = false)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var apiKey = _credentials is null ? null : await _credentials.GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
            var partialsBeforeFetch = await _cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var snapshotsBeforeFetch = await _cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var startedAt = DateTimeOffset.UtcNow;
            var enabledSources = _sources.Where(source => IsEnabled(source, storeIds)).ToArray();

            OfferPartialSnapshot? Previous(SourceRegistration source)
            {
                var partial = partialsBeforeFetch.FirstOrDefault(snapshot =>
                    Matches(snapshot.Provider, source.Provider.Provider)
                    && snapshot.ScopeId == ScopeFor(source.Provider.Provider, country, storeIds));
                return partial is not null && startedAt - partial.FetchedAtUtc <= ResumeWindow ? partial : null;
            }

            var hasPendingResume = enabledSources.Any(source => Previous(source) is not null);

            bool ShouldFetch(SourceRegistration source)
            {
                if (forceRefresh || Previous(source) is not null) return true;
                var cached = snapshotsBeforeFetch.FirstOrDefault(snapshot => Matches(snapshot.Provider, source.Provider.Provider)
                    && snapshot.ScopeId == ScopeFor(source.Provider.Provider, country, storeIds));
                // a source never read before (a new one, or a store just turned on) does not wait for another one's pending resume
                if (cached is null) return true;
                if (hasPendingResume) return false;
                if (source.AlwaysRefresh) return true;
                return startedAt - cached.FetchedAtUtc >= source.Freshness;
            }

            GameOffersRequest Request(SourceRegistration source)
            {
                IReadOnlySet<string> providerStores = source.StoreId is { } store
                    ? new HashSet<string>([store], StringComparer.OrdinalIgnoreCase)
                    : source.Provider.Provider == "IsThereAnyDeal" ? storeIds : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var previous = Previous(source);
                return new GameOffersRequest(country, providerStores, apiKey, 30, previous?.Cursor, previous?.Offers);
            }

            var pending = enabledSources.Where(ShouldFetch)
                .Select(source => new PendingProvider(source, FetchSafeAsync(source.Provider, Request(source), cancellationToken)))
                .ToList();
            var totalSources = pending.Count;
            var loadedOffers = 0;
            RaiseRefreshProgress(new OfferRefreshProgress(0, totalSources, 0));
            var completed = new List<OfferProviderBatch>();
            var successfulProviders = 0;
            var hadFailures = false;
            while (pending.Count > 0)
            {
                var finishedTask = await Task.WhenAny(pending.Select(item => item.Task)).ConfigureAwait(false);
                var finished = pending.First(item => ReferenceEquals(item.Task, finishedTask));
                pending.Remove(finished);
                var result = await finishedTask.ConfigureAwait(false);
                completed.Add(result);
                loadedOffers += result.Offers.Count;
                RaiseRefreshProgress(new OfferRefreshProgress(completed.Count, totalSources, loadedOffers));
                var scope = ScopeFor(result.Provider, country, storeIds);
                var now = DateTimeOffset.UtcNow;
                if ((result.State is OfferProviderState.Ready or OfferProviderState.Empty) && result.IsComplete)
                {
                    await _cache.SaveCompleteSnapshotAsync(result.Provider, scope, result.ObservedAtUtc, result.Offers, cancellationToken).ConfigureAwait(false);
                    successfulProviders++;
                }
                else if (result.State == OfferProviderState.Ready && !result.IsComplete && result.NextCursor is { Length: > 0 })
                {
                    await _cache.SavePartialSnapshotAsync(result.Provider, scope, result.ObservedAtUtc, result.NextCursor, result.Offers, cancellationToken).ConfigureAwait(false);
                    hadFailures = true;
                }
                else if (result.State == OfferProviderState.RequiresConfiguration)
                {
                    await _cache.RecordAttemptAsync(result.Provider, scope, now, "RequiresConfiguration", cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    hadFailures = true;
                    await _cache.RecordAttemptAsync(result.Provider, scope, now,
                        result.IsComplete ? "Failed" : "Partial", result.ErrorCategory ?? result.State.ToString(), cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                var snapshots = await _cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
                var partials = await _cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
                RaiseFeedUpdated(CreateSnapshot(country, storeIds, snapshots, partials, completed.ToArray(), startedAt, hadFailures));
            }

            var finalSnapshots = await _cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var finalPartials = await _cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var feed = CreateSnapshot(country, storeIds, finalSnapshots, finalPartials, completed, startedAt, hadFailures);
            return new OfferRefreshResult(feed, successfulProviders, hadFailures);
        }
        finally { _refreshGate.Release(); }
    }

    public TimeSpan AutomaticRefreshCadence => AutomaticCadence;

    private async Task<OfferProviderBatch> FetchSafeAsync(IGameOffersProvider provider, GameOffersRequest request, CancellationToken cancellationToken)
    {
        try { return await provider.FetchAsync(request, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OfferApiException error)
        {
            return Failed(provider.Provider, error.Message, error.Failure.ToString());
        }
        catch (HttpRequestException error)
        {
            return Failed(provider.Provider, "No se pudo conectar con el proveedor de ofertas.", error.GetType().Name);
        }
        catch (Exception error)
        {
            return Failed(provider.Provider, "No se pudo actualizar el proveedor de ofertas.", error.GetType().Name);
        }
    }

    private OfferFeedSnapshot CreateSnapshot(
        string country,
        IReadOnlySet<string> storeIds,
        IReadOnlyList<OfferSnapshot> snapshots,
        IReadOnlyList<OfferPartialSnapshot> partialSnapshots,
        IReadOnlyList<OfferProviderBatch>? results,
        DateTimeOffset? attemptedAt,
        bool hadFailures)
    {
        var sources = _sources.Where(source => IsEnabled(source, storeIds)).Select(source =>
        {
            var scope = ScopeFor(source.Provider.Provider, country, storeIds);
            return new SourceState(source,
                snapshots.FirstOrDefault(item => Matches(item.Provider, source.Provider.Provider) && item.ScopeId == scope),
                partialSnapshots.FirstOrDefault(item => Matches(item.Provider, source.Provider.Provider) && item.ScopeId == scope),
                results?.FirstOrDefault(item => Matches(item.Provider, source.Provider.Provider)));
        }).ToArray();

        var offers = sources.SelectMany(source => (source.Cached?.Offers ?? [])
                .Concat(source.Partial?.Offers ?? []))
            .Where(item => !OfferDiscountPolicy.IsArtificiallyInflatedDiscount(item))
            .GroupBy(item => item.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.ObservedAtUtc).First())
            .OrderBy(item => item.IsTemporaryAccess)
            .ThenByDescending(item => item.Kind == GameOfferKind.Giveaway)
            .ThenByDescending(item => item.DiscountPercent ?? 0)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var fetchedAt = sources.SelectMany(source => new[] { source.Cached?.FetchedAtUtc, source.Partial?.FetchedAtUtc })
            .Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        DateTimeOffset? latest = fetchedAt.Length == 0 ? null : fetchedAt.Max();
        var stale = latest is { } fetched && DateTimeOffset.UtcNow - fetched > TimeSpan.FromHours(8);
        var messages = sources.Select(source => FormatSourceMessage(source.Registration.Label, source.Result,
            source.Cached, source.Partial, source.Registration.Provider.Provider)).ToList();
        if (attemptedAt is not null) messages.Add(LocalizationService.Translate("Consulta") + ": " + attemptedAt.Value.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture));
        if (stale) messages.Add(LocalizationService.Translate("Los resultados guardados pueden haber cambiado."));
        if (hadFailures) messages.Add(LocalizationService.Translate("Se conservaron los resultados anteriores; algunas fuentes necesitan otra actualización."));
        var hasPartial = sources.Any(source => source.Partial is not null
                || source.Result is { IsComplete: false, NextCursor: not null });
        var sourceSummaries = sources.Select(source => new OfferSourceSnapshot(
            source.Registration.Provider.Provider, source.Registration.Label, source.Registration.StoreId,
            source.Partial?.Offers.Count ?? source.Cached?.Offers.Count,
            new[] { source.Cached?.FetchedAtUtc, source.Partial?.FetchedAtUtc }.Max(),
            source.Result?.State, source.Partial is not null, source.Result?.Message)).ToArray();
        var sourceFetchedAt = sourceSummaries
            .Where(source => source.FetchedAtUtc.HasValue)
            .GroupBy(source => source.Provider, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(source => source.FetchedAtUtc!.Value), StringComparer.OrdinalIgnoreCase);
        return new OfferFeedSnapshot(offers, latest, stale, string.Join(" · ", messages), hasPartial, sourceFetchedAt, sourceSummaries, country);
    }

    private static string FormatSourceMessage(
        string label, OfferProviderBatch? result, OfferSnapshot? cached, OfferPartialSnapshot? partial, string provider)
    {
        if (result is not null)
        {
            if (result.State == OfferProviderState.RequiresConfiguration)
                return $"{label}: {LocalizationService.Translate("añade tu clave en Ajustes")}";
            if (result.State == OfferProviderState.Failed) return $"{label}: {LocalizationService.Translate(result.Message)}";
            if (!result.IsComplete) return $"{label}: {LocalizationService.Translate(result.Message)}";
            return $"{label}: {result.Offers.Count} {LocalizationService.Translate("disponibles")}";
        }
        if (partial is not null)
            return $"{label}: {partial.Offers.Count} {LocalizationService.Translate("guardados")} · {LocalizationService.Translate("continúa desde la página siguiente")} · {partial.FetchedAtUtc.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}";
        if (cached is not null) return $"{label}: {cached.Offers.Count} {LocalizationService.Translate("guardados")} · {cached.FetchedAtUtc.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}";
        return provider switch
        {
            "IsThereAnyDeal" => $"{LocalizationService.Translate("Descuentos")}: {LocalizationService.Translate("añade tu clave en Ajustes")}",
            "GogCatalog" => NotUpdated("GOG"),
            "GmgCatalog" => NotUpdated("GMG"),
            "HumbleCatalog" => NotUpdated("Humble"),
            "SteamStore" => NotUpdated("Steam"),
            "EpicStore" => NotUpdated($"Epic Games Store · {LocalizationService.Translate("Descuentos")}"),
            "EpicPromotions" => NotUpdated($"Epic Games Store · {LocalizationService.Translate("Gratis")}"),
            "XboxStore" => NotUpdated("Xbox"),
            "XboxGamePass" => NotUpdated("PC Game Pass"),
            "PlayStationStore" => NotUpdated("PlayStation"),
            "SteamComingSoon" => NotUpdated($"Steam · {LocalizationService.Translate("Próximamente")}"),
            _ => NotUpdated(LocalizationService.Translate("Promociones"))
        };

        static string NotUpdated(string label) => $"{label}: {LocalizationService.Translate("aún no se han actualizado")}";
    }

    private static bool IsEnabled(SourceRegistration source, IReadOnlySet<string> stores) => source.StoreId is { } store
        ? stores.Contains(store)
        : source.Provider.Provider == "IsThereAnyDeal" ? stores.Count > 0 : true;

    public static string ScopeFor(string provider, string country, IReadOnlySet<string> stores) => provider switch
    {
        "GamerPower" => $"giveaways:pc:game:v2:{country}",
        "IsThereAnyDeal" => $"deals:{country}:{string.Join(',', stores.Select(store => store.Trim().ToLowerInvariant()).OrderBy(store => store, StringComparer.Ordinal))}",
        "GogCatalog" => $"gog-catalog:{country}",
        "GmgCatalog" => $"gmg-catalog:{country}",
        "HumbleCatalog" => $"humble-catalog:{country}",
        "SteamStore" => $"steam-store:v1:{country}",
        "EpicStore" => $"epic-store:v1:{country}",
        "EpicPromotions" => $"epic-promotions:v2:{country}",
        "XboxStore" => $"xbox-store:v1:{country}",
        "XboxGamePass" => $"xbox-gamepass:v1:{country}",
        "PlayStationStore" => $"playstation-store:v1:{country}",
        "SteamComingSoon" => $"steam-coming-soon:v2:{country}",
        _ when provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase) => $"plugin:{provider.ToLowerInvariant()}:{country}",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static bool Matches(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static OfferProviderBatch Failed(string provider, string message, string category) =>
        new(provider, OfferProviderState.Failed, false, [], DateTimeOffset.UtcNow, message, category);

    private void RaiseFeedUpdated(OfferFeedSnapshot feed)
    {
        var handlers = FeedUpdated;
        if (handlers is null) return;
        foreach (Action<OfferFeedSnapshot> handler in handlers.GetInvocationList())
        {
            try { handler(feed); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("OffersCatalogService", "OffersCatalogService suppressed exception", diagnosticError); }
        }
    }

    private void RaiseRefreshProgress(OfferRefreshProgress progress)
    {
        var handlers = RefreshProgressChanged;
        if (handlers is null) return;
        foreach (Action<OfferRefreshProgress> handler in handlers.GetInvocationList())
        {
            try { handler(progress); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("OffersCatalogService", "OffersCatalogService suppressed exception", diagnosticError); }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(OffersCatalogService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshGate.Dispose();
        foreach (var disposable in _sources.Select(source => source.Provider).OfType<IDisposable>().Distinct()) disposable.Dispose();
    }

    private sealed record SourceRegistration(
        IGameOffersProvider Provider, string Label, string? StoreId, TimeSpan Freshness, bool AlwaysRefresh = false);
    private sealed record PendingProvider(SourceRegistration Source, Task<OfferProviderBatch> Task);
    private sealed record SourceState(SourceRegistration Registration, OfferSnapshot? Cached,
        OfferPartialSnapshot? Partial, OfferProviderBatch? Result);
}

public sealed record OfferSourceSnapshot(
    string Provider, string Label, string? StoreId, int? Count, DateTimeOffset? FetchedAtUtc,
    OfferProviderState? State, bool IsPartial, string? Message);

public sealed record OfferFeedSnapshot(
    IReadOnlyList<GameOffer> Offers,
    DateTimeOffset? LastUpdatedAtUtc,
    bool IsStale,
    string StatusMessage,
    bool IsPartial = false,
    IReadOnlyDictionary<string, DateTimeOffset>? SourceFetchedAtUtc = null,
    IReadOnlyList<OfferSourceSnapshot>? Sources = null,
    string? CountryCode = null);

public sealed record OfferRefreshProgress(int CompletedSources, int TotalSources, int LoadedOffers);

public sealed record OfferRefreshResult(OfferFeedSnapshot Feed, int SuccessfulProviders, bool HadFailures);
