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
