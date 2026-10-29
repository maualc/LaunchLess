namespace LauncherLess.Desktop.Services.Offers;

public enum OfferApiFailure
{
    Authentication,
    Permission,
    RateLimited,
    Service,
    Protocol
}

public sealed class OfferApiException(OfferApiFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public OfferApiFailure Failure { get; } = failure;
}
