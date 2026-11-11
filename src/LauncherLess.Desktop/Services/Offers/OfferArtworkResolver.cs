using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Services.Offers;

public static class OfferArtworkResolver
{
    public static IReadOnlyList<string> GetHeroSources(GameOffer offer, string? curatedSteamAppId = null)
    {
        var sources = new List<string>(3);
        var steamAppId = offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
            && string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(offer.StoreProductId, out _)
                ? offer.StoreProductId
                : curatedSteamAppId;

        // Steam's library hero is a high-resolution banner. A header.jpg is only 460 px wide,
        // so it is deliberately not enlarged across the featured panel.
        Add(GameArtworkResolver.ForSteamApp(steamAppId, "library_hero.jpg"));

        // Steam offers use the library hero above; other stores can provide their own wide art.
        if (!offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase))
            Add(offer.HeroImageUrl);

        // Some deal feeds put horizontal artwork in ImageUrl instead of exposing a banner field.
        // The image control checks its real dimensions before choosing the hero or cover slot.
        Add(offer.ImageUrl);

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

    public static IReadOnlyList<string> GetCoverSources(GameOffer offer, string? curatedSteamAppId = null)
    {
        var sources = new List<string>(4);

        if (offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
            && string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
            && uint.TryParse(offer.StoreProductId, out _))
        {
            Add(GameArtworkResolver.ForSteamApp(offer.StoreProductId, "library_600x900.jpg"));
        }

        Add(offer.ImageUrl);
        Add(offer.HeroImageUrl);

        if (!offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase))
            Add(GameArtworkResolver.ForSteamApp(curatedSteamAppId, "library_600x900.jpg"));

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
