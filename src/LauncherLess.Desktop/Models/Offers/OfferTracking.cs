namespace LauncherLess.Desktop.Models.Offers;

public sealed record OfferTrackedProduct(
    string Provider,
    string ProductId,
    string Title,
    string Store,
    string CountryCode,
    string? CanonicalGameId,
    DateTimeOffset AddedAtUtc,
    bool IsWatched,
    bool NotificationsEnabled,
    OfferMoney? TargetPrice);

public sealed record OfferProductLink(
    long GameId,
    string Provider,
    string ProductId,
    string MatchMethod,
    DateTimeOffset ApprovedAtUtc);

public sealed record OfferPriceQuote(
    string GameId,
    string Store,
    OfferMoney Price,
    OfferMoney? RegularPrice,
    int DiscountPercent,
    string? Url,
    DateTimeOffset? EndsAtUtc,
    DateTimeOffset ObservedAtUtc);

public sealed record QueuedOfferNotification(long RuleId, string DedupeKey, string Title, string Message);
