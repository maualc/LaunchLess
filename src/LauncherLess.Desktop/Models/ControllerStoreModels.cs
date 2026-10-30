using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Models;

public enum ControllerStoreCategory { Featured, Popular, Discounts, Giveaways, All, Tracked }
public enum ControllerStoreSupportFilter { Any, Supported, FullOnly }
public enum ControllerStoreSort { Recommended, DiscountDescending, Title, PriceAscending }
public enum ControllerStoreRoute { Browse, Detail }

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
    string StatusMessage);
