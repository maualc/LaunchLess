using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Offers;
using System.Net.Http;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class OffersCatalogService(
    OffersCacheStore cache,
    IsThereAnyDealCredentialStore credentials,
    GamerPowerOffersProvider gamerPower,
    IsThereAnyDealOffersProvider isThereAnyDeal,
    GogOffersProvider gog,
    PartnerCatalogOffersProvider gmg,
    PartnerCatalogOffersProvider humble) : IDisposable
{
    private static readonly TimeSpan AutomaticCadence = TimeSpan.FromHours(4);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private bool _disposed;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await cache.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<OfferFeedSnapshot> ReadCachedAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        var snapshots = await cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        var partials = await cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        return CreateSnapshot(country, storeIds, snapshots, partials, null, null, false);
    }

    public async Task<OfferRefreshResult> RefreshAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var apiKey = await credentials.GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
            var scopes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["GamerPower"] = ScopeFor("GamerPower", country, storeIds),
                ["IsThereAnyDeal"] = ScopeFor("IsThereAnyDeal", country, storeIds),
                ["GogCatalog"] = ScopeFor("GogCatalog", country, storeIds),
                ["GmgCatalog"] = ScopeFor("GmgCatalog", country, storeIds),
                ["HumbleCatalog"] = ScopeFor("HumbleCatalog", country, storeIds)
            };
            var partialsBeforeFetch = await cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var snapshotsBeforeFetch = await cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var startedAt = DateTimeOffset.UtcNow;
            bool ShouldFetchCatalog(string provider, TimeSpan freshness)
            {
                if (forceRefresh || partialsBeforeFetch.Any(snapshot =>
                        snapshot.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase) && snapshot.ScopeId == scopes[provider])) return true;
                var cached = snapshotsBeforeFetch.FirstOrDefault(snapshot => snapshot.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                    && snapshot.ScopeId == scopes[provider]);
                return cached is null || startedAt - cached.FetchedAtUtc >= freshness;
            }
            OfferPartialSnapshot? Previous(string provider) => partialsBeforeFetch.FirstOrDefault(snapshot =>
                snapshot.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase) && snapshot.ScopeId == scopes[provider]);
            GameOffersRequest Request(string provider, IReadOnlySet<string> providerStores) => new(
                country, providerStores, apiKey, 30, Previous(provider)?.Cursor, Previous(provider)?.Offers);

            var tasks = new List<Task<OfferProviderBatch>>
            {
                FetchSafeAsync(gamerPower, Request("GamerPower", storeIds), cancellationToken)
            };
            if (storeIds.Count > 0)
                tasks.Add(FetchSafeAsync(isThereAnyDeal, Request("IsThereAnyDeal", storeIds), cancellationToken));
            if (storeIds.Contains("gog") && ShouldFetchCatalog("GogCatalog", TimeSpan.FromHours(4)))
                tasks.Add(FetchSafeAsync(gog, Request("GogCatalog", new HashSet<string>(["gog"], StringComparer.OrdinalIgnoreCase)), cancellationToken));
            if (storeIds.Contains("gmg") && ShouldFetchCatalog("GmgCatalog", TimeSpan.FromHours(24)))
                tasks.Add(FetchSafeAsync(gmg, Request("GmgCatalog", new HashSet<string>(["gmg"], StringComparer.OrdinalIgnoreCase)), cancellationToken));
            if (storeIds.Contains("humble") && ShouldFetchCatalog("HumbleCatalog", TimeSpan.FromHours(24)))
                tasks.Add(FetchSafeAsync(humble, Request("HumbleCatalog", new HashSet<string>(["humble"], StringComparer.OrdinalIgnoreCase)), cancellationToken));
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var successfulProviders = 0;
            var hadFailures = false;

            foreach (var result in results)
            {
                var scope = scopes[result.Provider];
                if ((result.State is OfferProviderState.Ready or OfferProviderState.Empty) && result.IsComplete)
                {
                    await cache.SaveCompleteSnapshotAsync(result.Provider, scope, result.ObservedAtUtc, result.Offers, cancellationToken).ConfigureAwait(false);
                    successfulProviders++;
                }
                else if (result.State == OfferProviderState.Ready && !result.IsComplete && result.NextCursor is { Length: > 0 })
                {
                    await cache.SavePartialSnapshotAsync(result.Provider, scope, result.ObservedAtUtc, result.NextCursor, result.Offers, cancellationToken).ConfigureAwait(false);
                    hadFailures = true;
                }
                else if (result.State == OfferProviderState.RequiresConfiguration)
                {
                    await cache.RecordAttemptAsync(result.Provider, scope, now, "RequiresConfiguration", cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    hadFailures = true;
                    await cache.RecordAttemptAsync(result.Provider, scope, now,
                        result.IsComplete ? "Failed" : "Partial", result.ErrorCategory ?? result.State.ToString(), cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }

            var snapshots = await cache.GetSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var partialSnapshots = await cache.GetPartialSnapshotsAsync(cancellationToken).ConfigureAwait(false);
            var feed = CreateSnapshot(country, storeIds, snapshots, partialSnapshots, results, now, hadFailures);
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
            return new OfferProviderBatch(provider.Provider, OfferProviderState.Failed, false, [], DateTimeOffset.UtcNow,
                error.Message, error.Failure.ToString());
        }
        catch (HttpRequestException error)
        {
            return new OfferProviderBatch(provider.Provider, OfferProviderState.Failed, false, [], DateTimeOffset.UtcNow,
                "No se pudo conectar con el proveedor de ofertas.", error.GetType().Name);
        }
        catch (Exception error)
        {
            return new OfferProviderBatch(provider.Provider, OfferProviderState.Failed, false, [], DateTimeOffset.UtcNow,
                "No se pudo actualizar el proveedor de ofertas.", error.GetType().Name);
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
        var gamerPowerScope = ScopeFor("GamerPower", country, storeIds);
        var itadScope = ScopeFor("IsThereAnyDeal", country, storeIds);
        var gogScope = ScopeFor("GogCatalog", country, storeIds);
        var gmgScope = ScopeFor("GmgCatalog", country, storeIds);
        var humbleScope = ScopeFor("HumbleCatalog", country, storeIds);
        var free = snapshots.FirstOrDefault(item => item.Provider == "GamerPower" && item.ScopeId == gamerPowerScope);
        var deals = snapshots.FirstOrDefault(item => item.Provider == "IsThereAnyDeal" && item.ScopeId == itadScope);
        var gog = storeIds.Contains("gog") ? snapshots.FirstOrDefault(item => item.Provider == "GogCatalog" && item.ScopeId == gogScope) : null;
        var gmg = storeIds.Contains("gmg") ? snapshots.FirstOrDefault(item => item.Provider == "GmgCatalog" && item.ScopeId == gmgScope) : null;
        var humble = storeIds.Contains("humble") ? snapshots.FirstOrDefault(item => item.Provider == "HumbleCatalog" && item.ScopeId == humbleScope) : null;
        var freePartial = partialSnapshots.FirstOrDefault(item => item.Provider == "GamerPower" && item.ScopeId == gamerPowerScope);
        var dealsPartial = partialSnapshots.FirstOrDefault(item => item.Provider == "IsThereAnyDeal" && item.ScopeId == itadScope);
        var gogPartial = storeIds.Contains("gog") ? partialSnapshots.FirstOrDefault(item => item.Provider == "GogCatalog" && item.ScopeId == gogScope) : null;
        var gmgPartial = storeIds.Contains("gmg") ? partialSnapshots.FirstOrDefault(item => item.Provider == "GmgCatalog" && item.ScopeId == gmgScope) : null;
        var humblePartial = storeIds.Contains("humble") ? partialSnapshots.FirstOrDefault(item => item.Provider == "HumbleCatalog" && item.ScopeId == humbleScope) : null;
        var offers = (free?.Offers ?? [])
            .Concat(freePartial?.Offers ?? [])
            .Concat(deals?.Offers ?? [])
            .Concat(dealsPartial?.Offers ?? [])
            .Concat(gog?.Offers ?? [])
            .Concat(gogPartial?.Offers ?? [])
            .Concat(gmg?.Offers ?? [])
            .Concat(gmgPartial?.Offers ?? [])
            .Concat(humble?.Offers ?? [])
            .Concat(humblePartial?.Offers ?? [])
            .GroupBy(item => item.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.ObservedAtUtc).First())
            .OrderByDescending(item => item.Kind == GameOfferKind.Giveaway)
            .ThenByDescending(item => item.DiscountPercent ?? 0)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var fetchedAt = new[] { free?.FetchedAtUtc, freePartial?.FetchedAtUtc, deals?.FetchedAtUtc, dealsPartial?.FetchedAtUtc,
                gog?.FetchedAtUtc, gogPartial?.FetchedAtUtc, gmg?.FetchedAtUtc, gmgPartial?.FetchedAtUtc, humble?.FetchedAtUtc, humblePartial?.FetchedAtUtc }
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .ToArray();
        DateTimeOffset? latest = fetchedAt.Length == 0 ? null : fetchedAt.Max();
        var stale = latest is { } fetched && DateTimeOffset.UtcNow - fetched > TimeSpan.FromHours(8);
        var messages = new List<string>();
        var freeResult = results?.FirstOrDefault(item => item.Provider == "GamerPower");
        var dealsResult = results?.FirstOrDefault(item => item.Provider == "IsThereAnyDeal");
        var gogResult = results?.FirstOrDefault(item => item.Provider == "GogCatalog");
        var gmgResult = results?.FirstOrDefault(item => item.Provider == "GmgCatalog");
        var humbleResult = results?.FirstOrDefault(item => item.Provider == "HumbleCatalog");
        messages.Add(FormatSourceMessage("Promociones", freeResult, free, freePartial, "GamerPower"));
        messages.Add(FormatSourceMessage("Descuentos", dealsResult, deals, dealsPartial, "IsThereAnyDeal"));
        if (storeIds.Contains("gog")) messages.Add(FormatSourceMessage("GOG", gogResult, gog, gogPartial, "GogCatalog"));
        if (storeIds.Contains("gmg")) messages.Add(FormatSourceMessage("GMG", gmgResult, gmg, gmgPartial, "GmgCatalog"));
        if (storeIds.Contains("humble")) messages.Add(FormatSourceMessage("Humble", humbleResult, humble, humblePartial, "HumbleCatalog"));
        if (attemptedAt is not null) messages.Add($"Consulta: {attemptedAt.Value.ToLocalTime():t}");
        if (stale) messages.Add("Los resultados guardados pueden haber cambiado.");
        if (hadFailures) messages.Add("Se conservaron los resultados anteriores; algunas fuentes continúan en segundo plano al actualizar.");
        var hasPartial = freePartial is not null || dealsPartial is not null || gogPartial is not null || gmgPartial is not null || humblePartial is not null
            || results?.Any(result => !result.IsComplete && result.NextCursor is not null) == true;
        return new OfferFeedSnapshot(offers, latest, stale, string.Join(" · ", messages), hasPartial);
    }

    private static string FormatSourceMessage(
        string label, OfferProviderBatch? result, OfferSnapshot? cached, OfferPartialSnapshot? partial, string provider)
    {
        if (result is not null)
        {
            if (result.State == OfferProviderState.RequiresConfiguration) return $"{label}: configura la clave de ITAD en Ajustes";
            if (result.State == OfferProviderState.Failed) return $"{label}: {result.Message}";
            if (!result.IsComplete) return $"{label}: {result.Message}";
            return $"{label}: {result.Offers.Count} disponibles";
        }
        if (partial is not null)
            return $"{label}: {partial.Offers.Count} guardados · continúa desde la página siguiente · {partial.FetchedAtUtc.ToLocalTime():g}";
        if (cached is not null) return $"{label}: {cached.Offers.Count} guardados · {cached.FetchedAtUtc.ToLocalTime():g}";
        return provider switch
        {
            "IsThereAnyDeal" => "Descuentos: añade tu clave en Ajustes",
            "GogCatalog" => "GOG: aún no se han actualizado",
            "GmgCatalog" => "GMG: aún no se han actualizado",
            "HumbleCatalog" => "Humble: aún no se han actualizado",
            _ => "Promociones: aún no se han actualizado"
        };
    }

    public static string ScopeFor(string provider, string country, IReadOnlySet<string> stores) => provider switch
    {
        "GamerPower" => $"giveaways:pc:game:{country}",
        "IsThereAnyDeal" => $"deals:{country}:{string.Join(',', stores.Select(store => store.Trim().ToLowerInvariant()).OrderBy(store => store, StringComparer.Ordinal))}",
        "GogCatalog" => $"gog-catalog:{country}",
        "GmgCatalog" => $"gmg-catalog:{country}",
        "HumbleCatalog" => $"humble-catalog:{country}",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(OffersCatalogService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshGate.Dispose();
        gamerPower.Dispose();
        isThereAnyDeal.Dispose();
        gog.Dispose();
        gmg.Dispose();
        humble.Dispose();
    }
}

public sealed record OfferFeedSnapshot(
    IReadOnlyList<GameOffer> Offers,
    DateTimeOffset? LastUpdatedAtUtc,
    bool IsStale,
    string StatusMessage,
    bool IsPartial = false);

public sealed record OfferRefreshResult(OfferFeedSnapshot Feed, int SuccessfulProviders, bool HadFailures);
