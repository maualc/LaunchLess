namespace LaunchLess.Desktop.Models.Offers;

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
    OfferMoney? TargetPrice,
    OfferTrackedPresentation? Presentation = null);

public sealed record OfferTrackedPresentation(
    string? Url,
    string? ImageUrl,
    string? HeroImageUrl,
    string? CoverImageUrl,
    DateTimeOffset? ReleaseDate,
    OfferProductKind ProductKind);

public sealed record OfferPriceQuote(
    string GameId,
    string Store,
    OfferMoney Price,
    OfferMoney? RegularPrice,
    int DiscountPercent,
    string? Url,
    DateTimeOffset? EndsAtUtc,
    DateTimeOffset ObservedAtUtc,
    OfferHistoricalLow? HistoricalLow = null);

public sealed record QueuedOfferNotification(long RuleId, string DedupeKey, string Title, string Message);
