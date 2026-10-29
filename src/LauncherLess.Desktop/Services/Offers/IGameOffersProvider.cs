using LauncherLess.Desktop.Models.Offers;

namespace LauncherLess.Desktop.Services.Offers;

public interface IGameOffersProvider
{
    string Provider { get; }
    Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default);
}
