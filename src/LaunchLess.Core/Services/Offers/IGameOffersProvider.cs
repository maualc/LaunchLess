using LaunchLess.Desktop.Models.Offers;

namespace LaunchLess.Desktop.Services.Offers;

public interface IOfferApiKeyReader
{
    Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default);
}

public interface IGameOffersProvider
{
    string Provider { get; }
    Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default);
}
