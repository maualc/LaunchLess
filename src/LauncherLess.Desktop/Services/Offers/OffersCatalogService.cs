using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Offers;
using System.Net.Http;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class OffersCatalogService(
    OffersCacheStore cache,
    IsThereAnyDealCredentialStore credentials,
    GamerPowerOffersProvider gamerPower,
    IsThereAnyDealOffersProvider isThereAnyDeal) : IDisposable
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
        return CreateSnapshot(country, storeIds, snapshots, null, null, false);
    }

    public async Task<OfferRefreshResult> RefreshAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var request = new GameOffersRequest(country, storeIds, await credentials.GetApiKeyAsync(cancellationToken).ConfigureAwait(false));
            var freeTask = FetchSafeAsync(gamerPower, request, cancellationToken);
            var discountTask = FetchSafeAsync(isThereAnyDeal, request, cancellationToken);
            var results = await Task.WhenAll(freeTask, discountTask).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var successfulProviders = 0;
            var hadFailures = false;

            foreach (var result in results)
            {
                var scope = ScopeFor(result.Provider, country, storeIds);
                if ((result.State is OfferProviderState.Ready or OfferProviderState.Empty) && result.IsComplete)
                {
                    await cache.SaveCompleteSnapshotAsync(result.Provider, scope, result.ObservedAtUtc, result.Offers, cancellationToken).ConfigureAwait(false);
                    successfulProviders++;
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
            var feed = CreateSnapshot(country, storeIds, snapshots, results, now, hadFailures);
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
        IReadOnlyList<OfferProviderBatch>? results,
        DateTimeOffset? attemptedAt,
        bool hadFailures)
    {
        var gamerPowerScope = ScopeFor("GamerPower", country, storeIds);
        var itadScope = ScopeFor("IsThereAnyDeal", country, storeIds);
        var free = snapshots.FirstOrDefault(item => item.Provider == "GamerPower" && item.ScopeId == gamerPowerScope);
        var deals = snapshots.FirstOrDefault(item => item.Provider == "IsThereAnyDeal" && item.ScopeId == itadScope);
        var offers = (free?.Offers ?? [])
            .Concat(deals?.Offers ?? [])
            .GroupBy(item => item.StableKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.ObservedAtUtc).First())
            .OrderByDescending(item => item.Kind == GameOfferKind.Giveaway)
            .ThenByDescending(item => item.DiscountPercent ?? 0)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var fetchedAt = new[] { free?.FetchedAtUtc, deals?.FetchedAtUtc }
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .ToArray();
        DateTimeOffset? latest = fetchedAt.Length == 0 ? null : fetchedAt.Max();
        var stale = latest is { } fetched && DateTimeOffset.UtcNow - fetched > TimeSpan.FromHours(8);
        var messages = new List<string>();
        var freeResult = results?.FirstOrDefault(item => item.Provider == "GamerPower");
        var dealsResult = results?.FirstOrDefault(item => item.Provider == "IsThereAnyDeal");
        messages.Add(FormatSourceMessage("Promociones", freeResult, free, "GamerPower"));
        messages.Add(FormatSourceMessage("Descuentos", dealsResult, deals, "IsThereAnyDeal"));
        if (attemptedAt is not null) messages.Add($"Consulta: {attemptedAt.Value.ToLocalTime():t}");
        if (stale) messages.Add("Los resultados guardados pueden haber cambiado.");
        if (hadFailures) messages.Add("Los datos completos anteriores se conservan.");
        return new OfferFeedSnapshot(offers, latest, stale, string.Join(" · ", messages));
    }

    private static string FormatSourceMessage(string label, OfferProviderBatch? result, OfferSnapshot? cached, string provider)
    {
        if (result is not null)
        {
            if (result.State == OfferProviderState.RequiresConfiguration) return $"{label}: configura la clave de ITAD en Ajustes";
            if (result.State == OfferProviderState.Failed) return $"{label}: {result.Message}";
            if (!result.IsComplete) return $"{label}: consulta parcial; se conserva la caché anterior";
            return $"{label}: {result.Offers.Count} disponibles";
        }
        if (cached is not null) return $"{label}: {cached.Offers.Count} guardados · {cached.FetchedAtUtc.ToLocalTime():g}";
        return provider == "IsThereAnyDeal" ? "Descuentos: añade tu clave en Ajustes" : "Promociones: aún no se han actualizado";
    }

    public static string ScopeFor(string provider, string country, IReadOnlySet<string> stores) => provider switch
    {
        "GamerPower" => $"giveaways:pc:game:{country}",
        "IsThereAnyDeal" => $"deals:{country}:{string.Join(',', stores.Select(store => store.Trim().ToLowerInvariant()).OrderBy(store => store, StringComparer.Ordinal))}",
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
    }
}

public sealed record OfferFeedSnapshot(
    IReadOnlyList<GameOffer> Offers,
    DateTimeOffset? LastUpdatedAtUtc,
    bool IsStale,
    string StatusMessage);

public sealed record OfferRefreshResult(OfferFeedSnapshot Feed, int SuccessfulProviders, bool HadFailures);
