using System.Globalization;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;

namespace LaunchLess.Core.Services.Offers;

public sealed record CoreOfferPriceWatchResult(
    int CheckedGames,
    int NotificationsQueued,
    string StatusMessage,
    IReadOnlyList<QueuedOfferNotification>? TriggeredNotifications = null);

/// <summary>
/// Cross-platform offer target-price evaluator backed by <see cref="LibraryStore"/>,
/// <see cref="OffersCacheStore"/>, <see cref="IOfferApiKeyReader"/>, and <see cref="IsThereAnyDealOffersProvider"/>.
/// Optionally publishes triggered alerts to <see cref="InAppNotificationCenter"/> and a caller callback.
/// </summary>
public sealed class CoreOfferPriceWatchService(
    LibraryStore library,
    OffersCacheStore cache,
    IOfferApiKeyReader apiKeyReader,
    IsThereAnyDealOffersProvider provider,
    InAppNotificationCenter? notifications = null,
    Action<QueuedOfferNotification>? onAlertTriggered = null,
    bool ownsProvider = false) : IDisposable
{
    private const int MaximumPriceGames = 2000;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private bool _disposed;

    public async Task<CoreOfferPriceWatchResult> CheckAsync(
        string countryCode,
        IReadOnlySet<string> storeIds,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(storeIds);

        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var country = IsThereAnyDealOffersProvider.NormalizeCountry(countryCode);
            var rules = (await library.GetOfferWatchRulesAsync(ct).ConfigureAwait(false))
                .Where(rule => rule.Provider == "IsThereAnyDeal"
                    && rule.NotificationsEnabled
                    && rule.TargetPrice is not null
                    && rule.CountryCode.Equals(country, StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(rule.ProductId, out _))
                .ToArray();

            if (rules.Length == 0)
                return new CoreOfferPriceWatchResult(0, 0, "No hay alertas de precio activas.", []);

            var apiKey = await apiKeyReader.GetApiKeyAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey))
                return new CoreOfferPriceWatchResult(0, 0, "Configura la clave ITAD para revisar alertas de precio.", []);

            var shops = await provider.GetSupportedShopsAsync(country, storeIds, ct).ConfigureAwait(false);
            if (shops.Count == 0)
                return new CoreOfferPriceWatchResult(0, 0, "No hay tiendas seleccionadas compatibles con las alertas de precio.", []);

            var ruleGroups = rules.GroupBy(rule => rule.ProductId, StringComparer.OrdinalIgnoreCase).ToArray();
            var gameIds = ruleGroups
                .Select(group => group.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaximumPriceGames + 1)
                .ToArray();
            if (gameIds.Length > MaximumPriceGames)
                throw new InvalidOperationException($"El seguimiento supera el límite de {MaximumPriceGames} juegos por actualización.");

            var triggered = 0;
            var checkedGames = 0;
            foreach (var batch in gameIds.Chunk(200))
            {
                ct.ThrowIfCancellationRequested();
                var quotes = await provider.FetchPricesAsync(country, shops, batch, apiKey, ct).ConfigureAwait(false);
                var quotesByGame = quotes
                    .GroupBy(quote => quote.GameId, StringComparer.OrdinalIgnoreCase)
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
                        var title = SanitizeNotificationText($"Ha bajado {rule.Title}", 120);
                        var message = SanitizeNotificationText(
                            $"{quote.Price.ToDisplayString()} en {quote.Store}; tu objetivo era {target.ToDisplayString()}.",
                            500);
                        if (await cache.ObservePriceAndQueueNotificationAsync(rule.Id, quote.Price, target, now, title, message, ct).ConfigureAwait(false))
                            triggered++;
                    }
                }
            }

            IReadOnlyList<QueuedOfferNotification> emitted = [];
            if (triggered > 0 && (notifications is not null || onAlertTriggered is not null))
                emitted = await EmitPendingNotificationsAsync(ct).ConfigureAwait(false);

            var status = triggered == 0
                ? $"Se revisaron {checkedGames} juegos con alertas; el primer precio solo fija la referencia."
                : $"Se activaron {triggered} alertas de precio.";
            return new CoreOfferPriceWatchResult(checkedGames, triggered, status, emitted);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public async Task<IReadOnlyList<QueuedOfferNotification>> GetPendingNotificationsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await cache.GetUndeliveredNotificationsAsync(cancellationToken: ct).ConfigureAwait(false);
    }

    public Task MarkNotificationDeliveredAsync(QueuedOfferNotification notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return cache.MarkNotificationDeliveredAsync(notification.RuleId, notification.DedupeKey, DateTimeOffset.UtcNow, ct);
    }

    /// <summary>
    /// Reads undelivered price-alert notifications, emits them to <see cref="InAppNotificationCenter"/>
    /// and any registered callback when <see cref="NotificationPreferences.PriceAlerts"/> is enabled,
    /// and marks them delivered in <see cref="OffersCacheStore"/>.
    /// </summary>
    public async Task<IReadOnlyList<QueuedOfferNotification>> EmitPendingNotificationsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var pending = await cache.GetUndeliveredNotificationsAsync(cancellationToken: ct).ConfigureAwait(false);
        if (pending.Count == 0) return [];

        var pref = await library.GetPreferenceAsync(NotificationPreferences.PriceAlerts, ct).ConfigureAwait(false);
        var alertsEnabled = NotificationPreferences.IsOn(pref);
        var now = DateTimeOffset.UtcNow;

        foreach (var item in pending)
        {
            if (alertsEnabled)
            {
                notifications?.Enqueue(new InAppNotification(
                    $"offer-price:{item.RuleId}:{item.DedupeKey}",
                    InAppNotificationKind.Notice,
                    item.Title,
                    item.Message), now);
                onAlertTriggered?.Invoke(item);
            }
            await cache.MarkNotificationDeliveredAsync(item.RuleId, item.DedupeKey, now, ct).ConfigureAwait(false);
        }

        return alertsEnabled ? pending : [];
    }

    private static string SanitizeNotificationText(string value, int maxLength)
    {
        var clean = new string(value.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return clean.Length > maxLength ? clean[..maxLength] : clean;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _checkGate.Dispose();
        if (ownsProvider) provider.Dispose();
    }
}

public static class CoreOfferTargetPriceParser
{
    private const NumberStyles AllowedPriceStyles =
        NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    public static bool TryParse(
        string text,
        OfferMoney currencyReference,
        CultureInfo culture,
        out OfferMoney? target,
        out string errorMessage)
    {
        ArgumentNullException.ThrowIfNull(currencyReference);
        ArgumentNullException.ThrowIfNull(culture);

        target = null;
        errorMessage = "";
        var trimmed = (text ?? string.Empty).Trim();
        if (!decimal.TryParse(trimmed, AllowedPriceStyles, culture, out var amount)
            && !decimal.TryParse(trimmed, AllowedPriceStyles, CultureInfo.InvariantCulture, out amount))
        {
            errorMessage = "Escribe un precio válido con los decimales de esta moneda.";
            return false;
        }
        if (amount < 0)
        {
            errorMessage = "El precio objetivo no puede ser negativo.";
            return false;
        }

        var scale = currencyReference.FractionDigits switch
        {
            0 => 1m,
            1 => 10m,
            2 => 100m,
            3 => 1000m,
            _ => 0m
        };
        if (scale == 0)
        {
            errorMessage = "La moneda no tiene una precisión compatible.";
            return false;
        }
        if (amount > long.MaxValue / scale)
        {
            errorMessage = "Ese precio supera el importe máximo admitido para esta moneda.";
            return false;
        }

        var minorUnits = amount * scale;
        if (minorUnits != decimal.Truncate(minorUnits))
        {
            errorMessage = "Ese precio tiene más decimales de los permitidos para esta moneda.";
            return false;
        }

        target = new OfferMoney(decimal.ToInt64(minorUnits), currencyReference.Currency, currencyReference.FractionDigits);
        return true;
    }
}
