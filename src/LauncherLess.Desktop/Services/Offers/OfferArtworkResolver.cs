using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Services.Offers;

public static class OfferArtworkResolver
{
    public static IReadOnlyList<string> GetCoverSources(GameOffer offer)
    {
        var sources = new List<string>(3);

        if (offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
            && string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(offer.StoreProductId, out _))
        {
            Add(GameArtworkResolver.ForSteamApp(offer.StoreProductId, "library_600x900.jpg"));
        }

        Add(offer.ImageUrl);
        Add(offer.HeroImageUrl);
        return sources;

        void Add(string? source)
        {
            if (!string.IsNullOrWhiteSpace(source)
                && !sources.Contains(source, StringComparer.OrdinalIgnoreCase))
            {
                sources.Add(source);
            }
        }
    }
}
