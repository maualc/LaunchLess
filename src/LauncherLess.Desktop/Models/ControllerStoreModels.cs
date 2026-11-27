using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Models;

public enum ControllerStoreCategory { Featured, Popular, Discounts, Giveaways, All, Tracked, ComingSoon }
public enum ControllerStoreSupportFilter { Any, Supported, FullOnly }
public enum ControllerStoreSort { Recommended, DiscountDescending, Title, PriceAscending }
public enum ControllerStoreRoute { Browse, Detail, Wishlist }

public sealed record ControllerStoreItem(
    GameOffer Offer,
    string OfferKey,
    string ProductKey,
    bool IsTracked,
    long? OwnedGameId,
    ControllerSupport ControllerSupport,
    string? SupportEvidence);

public sealed record ControllerStoreQuery(
    ControllerStoreCategory Category = ControllerStoreCategory.Featured,
    string Search = "",
    string? Store = null,
    ControllerStoreSort Sort = ControllerStoreSort.Recommended,
    ControllerStoreSupportFilter Support = ControllerStoreSupportFilter.Any);

public sealed record ControllerStoreSnapshot(
    IReadOnlyList<ControllerStoreItem> Featured,
    IReadOnlyList<ControllerStoreItem> Popular,
    IReadOnlyList<ControllerStoreItem> Discounts,
    IReadOnlyList<ControllerStoreItem> Giveaways,
    IReadOnlyList<ControllerStoreItem> All,
    IReadOnlyList<ControllerStoreItem> Tracked,
    bool IsPartial,
    bool IsStale,
    string StatusMessage)
{
    /// <summary>Offers that have not started yet (the free games announced for next week, for instance), the soonest first.</summary>
    public IReadOnlyList<ControllerStoreItem> ComingSoon { get; init; } = [];

    /// <summary>An offer of the catalogue or of the Coming soon shelf, by its key.</summary>
    public ControllerStoreItem? Find(string offerKey) =>
        All.Concat(ComingSoon).FirstOrDefault(item => item.OfferKey.Equals(offerKey, StringComparison.OrdinalIgnoreCase));
}
