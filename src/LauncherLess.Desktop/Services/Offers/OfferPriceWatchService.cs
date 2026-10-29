using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Offers;

namespace LauncherLess.Desktop.Services.Offers;

public sealed class OfferPriceWatchService(
    LibraryStore library,
    OffersCacheStore cache,
    IsThereAnyDealCredentialStore credentials,
    IsThereAnyDealOffersProvider provider) : IDisposable
{
    private const int MaximumPriceGames = 2000;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private bool _disposed;

    public async Task<OfferPriceWatchResult> CheckAsync(
        string countryCode, IReadOnlySet<string> storeIds, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _checkGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
            var rules = (await library.GetOfferWatchRulesAsync(cancellationToken).ConfigureAwait(false))
                .Where(rule => rule.Provider == "IsThereAnyDeal"
                    && rule.NotificationsEnabled
                    && rule.TargetPrice is not null
                    && rule.CountryCode.Equals(country, StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(rule.ProductId, out _))
                .ToArray();
            if (rules.Length == 0) return new OfferPriceWatchResult(0, 0, "No hay alertas de precio activas.");

            var apiKey = await credentials.GetApiKeyAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey)) return new OfferPriceWatchResult(0, 0, "Configura la clave ITAD para revisar alertas de precio.");
            var shops = await provider.GetSupportedShopsAsync(country, storeIds, cancellationToken).ConfigureAwait(false);
            if (shops.Count == 0) return new OfferPriceWatchResult(0, 0, "No hay tiendas seleccionadas compatibles con las alertas de precio.");

            var ruleGroups = rules.GroupBy(rule => rule.ProductId, StringComparer.OrdinalIgnoreCase).ToArray();
            var gameIds = ruleGroups.Select(group => group.Key).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumPriceGames + 1).ToArray();
            if (gameIds.Length > MaximumPriceGames)
                throw new InvalidOperationException($"El seguimiento supera el límite de {MaximumPriceGames} juegos por actualización.");

            var triggered = 0;
            var checkedGames = 0;
            foreach (var batch in gameIds.Chunk(200))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var quotes = await provider.FetchPricesAsync(country, shops, batch, apiKey, cancellationToken).ConfigureAwait(false);
                var quotesByGame = quotes.GroupBy(quote => quote.GameId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
                foreach (var gameId in batch)
                {
                    if (!quotesByGame.TryGetValue(gameId, out var gameQuotes)) continue;
                    checkedGames++;
                    var relatedRules = ruleGroups.First(group => group.Key.Equals(gameId, StringComparison.OrdinalIgnoreCase));
                    foreach (var rule in relatedRules)
                    {
                        var target = rule.TargetPrice!;
                        var quote = gameQuotes
                            .Where(item => item.Price.Currency == target.Currency && item.Price.FractionDigits == target.FractionDigits)
                            .OrderBy(item => item.Price.MinorUnits)
                            .ThenBy(item => item.Store, StringComparer.CurrentCultureIgnoreCase)
                            .FirstOrDefault();
                        if (quote is null) continue;
                        var now = quote.ObservedAtUtc;
                        var title = $"Ha bajado {rule.Title}";
                        var message = $"{quote.Price.ToDisplayString()} en {quote.Store}; tu objetivo era {target.ToDisplayString()}.";
                        if (await cache.ObservePriceAndQueueNotificationAsync(rule.Id, quote.Price, target, now, title, message, cancellationToken).ConfigureAwait(false))
                            triggered++;
                    }
                }
            }

            return new OfferPriceWatchResult(checkedGames, triggered, triggered == 0
                ? $"Se revisaron {checkedGames} juegos con alertas; el primer precio solo fija la referencia."
                : $"Se activaron {triggered} alertas de precio.");
        }
        finally { _checkGate.Release(); }
    }

    public async Task<IReadOnlyList<QueuedOfferNotification>> GetPendingNotificationsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await cache.GetUndeliveredNotificationsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public Task MarkNotificationDeliveredAsync(QueuedOfferNotification notification, CancellationToken cancellationToken = default) =>
        cache.MarkNotificationDeliveredAsync(notification.RuleId, notification.DedupeKey, DateTimeOffset.UtcNow, cancellationToken);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        provider.Dispose();
    }
}

public sealed record OfferPriceWatchResult(int CheckedGames, int NotificationsQueued, string StatusMessage);
