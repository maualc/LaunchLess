using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.Offers;
using System.Globalization;

namespace LaunchLess.Desktop.Services;

public sealed record ControllerStoreFeaturedRotationState(
    string LeaderProductKey,
    DateTimeOffset LastAdvancedAtUtc,
    int PairIndex);

public sealed record ControllerStoreFeaturedSelection(
    IReadOnlyList<ControllerStoreItem> Items,
    ControllerStoreFeaturedRotationState? RotationState);

/// <summary>Pure, deterministic projection of the already loaded offer feed for controller browsing.</summary>
public sealed class ControllerStoreCatalogService(OfferEditorialSelector editorial)
{
    private const int FeaturedPoolSize = 6;
    private static readonly TimeSpan FeaturedRotationInterval = TimeSpan.FromHours(48);

    public ControllerStoreSnapshot Create(
        IEnumerable<ControllerStoreItem> source,
        IReadOnlyDictionary<string, DateTimeOffset>? fetchedAtUtc,
        bool isPartial,
        bool isStale,
        string statusMessage,
        DateTimeOffset nowUtc)
    {
        var known = source.GroupBy(item => item.OfferKey, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
            .Where(item => !item.Offer.Store.Equals("Fanatical", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(item.Offer.ActivationPlatform, "Fanatical", StringComparison.OrdinalIgnoreCase)
                && !OfferDiscountPolicy.IsArtificiallyInflatedDiscount(item.Offer))
            .ToArray();
        var valid = known.Where(item => item.Offer.GetPromotionState(nowUtc) is not (OfferPromotionState.Ended or OfferPromotionState.Upcoming)).ToArray();
        // what has not started yet is not offered anywhere else: it only fills the Coming soon shelf, the soonest first
        // (the offers that start on a date, the soonest first; then the unreleased games, in the store's own order: the most wished-for first)
        var comingSoon = known.Select((item, index) => (Item: item, Index: item.Offer.ListRank ?? index))
            .Where(entry => entry.Item.Offer.GetPromotionState(nowUtc) == OfferPromotionState.Upcoming)
            .OrderBy(entry => entry.Item.Offer.IsComingSoon ? 1 : 0)
            .ThenBy(entry => entry.Item.Offer.IsComingSoon ? DateTimeOffset.MinValue : entry.Item.Offer.StartsAtUtc ?? DateTimeOffset.MaxValue)
            .ThenBy(entry => entry.Item.Offer.IsComingSoon ? entry.Index : 0)
            .ThenBy(entry => entry.Item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Item.Offer.StableKey, StringComparer.Ordinal).Select(entry => entry.Item).ToArray();
        var editorialSnapshot = editorial.Select(valid.Select(item => item.Offer), fetchedAtUtc, nowUtc);
        var byKey = valid.ToDictionary(item => item.OfferKey, StringComparer.OrdinalIgnoreCase);
        ControllerStoreItem[] Project(IEnumerable<GameOffer> offers) => offers
            .Select(offer => byKey.TryGetValue(offer.StableKey, out var item) ? item : null)
            .Where(item => item is not null).Cast<ControllerStoreItem>().ToArray();

        var featured = Project(editorialSnapshot.Featured.Take(5));
        var featuredProducts = featured.Select(item => item.ProductKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var popular = Project(editorialSnapshot.PopularDiscounts)
            .Where(item => !featuredProducts.Contains(item.ProductKey)).ToArray();
        var popularProducts = popular.Select(item => item.ProductKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var discounts = valid.Where(IsDiscount).GroupBy(item => item.ProductKey, StringComparer.OrdinalIgnoreCase)
            .Select(ChooseBestDiscount)
            .Where(item => !featuredProducts.Contains(item.ProductKey) && !popularProducts.Contains(item.ProductKey))
            .OrderByDescending(item => item.Offer.DiscountPercent)
            .ThenByDescending(item => editorial.Score(item.Offer))
            .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal)
            .ToArray();
        var giveawayKeys = editorialSnapshot.TemporaryGiveaways.Select(offer => offer.StableKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var giveaways = valid.Where(item => giveawayKeys.Contains(item.OfferKey))
            .OrderBy(item => item.Offer.EndsAtUtc).ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase).ToArray();
        var all = valid.OrderBy(item => item.Offer.IsTemporaryAccess)
            .ThenByDescending(item => editorial.Score(item.Offer))
            .ThenByDescending(item => item.Offer.DiscountPercent ?? 0)
            .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal).ToArray();
        return new(featured, popular, discounts, giveaways, all,
            all.Where(item => item.IsTracked).ToArray(), isPartial, isStale, statusMessage) { ComingSoon = comingSoon };
    }

    public static IReadOnlyList<ControllerStoreItem> Query(
        ControllerStoreSnapshot snapshot, ControllerStoreQuery query)
    {
        IEnumerable<ControllerStoreItem> items = query.Category switch
        {
            ControllerStoreCategory.Featured => snapshot.Featured,
            ControllerStoreCategory.Popular => snapshot.Popular,
            ControllerStoreCategory.Discounts => snapshot.Discounts,
            ControllerStoreCategory.Giveaways => snapshot.Giveaways,
            ControllerStoreCategory.ComingSoon => snapshot.ComingSoon,
            ControllerStoreCategory.Tracked => snapshot.Tracked,
            _ => snapshot.All
        };
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            items = items.Where(item => item.Offer.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || (item.Offer.Description?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || item.Offer.Store.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || item.Offer.StoreSection.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(query.Store))
            items = items.Where(item => item.Offer.StoreSection.Contains(query.Store, StringComparison.CurrentCultureIgnoreCase));
        items = query.Support switch
        {
            ControllerStoreSupportFilter.Supported => items.Where(item => item.ControllerSupport is ControllerSupport.Full or ControllerSupport.Partial),
            ControllerStoreSupportFilter.FullOnly => items.Where(item => item.ControllerSupport == ControllerSupport.Full),
            _ => items
        };
        var list = items.ToArray();
        if (query.Sort == ControllerStoreSort.PriceAscending)
        {
            var currencies = list.Where(item => item.Offer.CurrentPrice is not null)
                .Select(item => item.Offer.CurrentPrice!.Currency).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (currencies.Length > 1) return list;
        }
        return query.Sort switch
        {
            ControllerStoreSort.DiscountDescending => list.OrderByDescending(item => item.Offer.DiscountPercent ?? -1).ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase).ToArray(),
            ControllerStoreSort.Title => list.OrderBy(item => item.Offer.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal).ToArray(),
            ControllerStoreSort.PriceAscending => list.OrderBy(item => item.Offer.CurrentPrice?.Amount ?? decimal.MaxValue)
                .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase).ToArray(),
            _ => list
        };
    }

    public ControllerStoreItem? SelectBestBannerDiscount(
        ControllerStoreSnapshot snapshot, ControllerStoreQuery query)
    {
        return Query(snapshot, query with { Category = ControllerStoreCategory.All, Sort = ControllerStoreSort.Recommended })
            .Where(IsDiscount)
            .GroupBy(item => item.ProductKey, StringComparer.OrdinalIgnoreCase)
            .Select(ChooseBestDiscount)
            .OrderByDescending(item => item.Offer.DiscountPercent ?? 0)
            .ThenByDescending(item => editorial.Score(item.Offer))
            .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.Store, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public ControllerStoreFeaturedSelection SelectFeaturedOffers(
        ControllerStoreSnapshot snapshot,
        ControllerStoreQuery query,
        DateTimeOffset nowUtc,
        ControllerStoreFeaturedRotationState? rotationState)
    {
        var candidates = Query(snapshot, query with
            {
                Category = ControllerStoreCategory.All,
                Sort = ControllerStoreSort.Recommended
            })
            .Where(item => IsDiscount(item)
                && item.Offer.GetPromotionState(nowUtc) is not (OfferPromotionState.Ended or OfferPromotionState.Upcoming))
            .GroupBy(item => item.ProductKey, StringComparer.OrdinalIgnoreCase)
            .Select(ChooseBestDiscount)
            .OrderByDescending(item => editorial.Score(item.Offer))
            .ThenByDescending(item => item.Offer.DiscountPercent ?? 0)
            .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.Store, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ProductKey, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal)
            .Take(FeaturedPoolSize)
            .ToArray();

        if (candidates.Length == 0)
            return new([], rotationState);

        var now = nowUtc.ToUniversalTime();
        var leader = candidates[0].ProductKey;
        var pairCount = (candidates.Length + 1) / 2;
        var selectedRotation = rotationState;
        if (selectedRotation is null
            || !selectedRotation.LeaderProductKey.Equals(leader, StringComparison.OrdinalIgnoreCase)
            || selectedRotation.LastAdvancedAtUtc > now
            || selectedRotation.PairIndex < 0)
        {
            selectedRotation = new(leader, now, 0);
        }
        else
        {
            var pairIndex = selectedRotation.PairIndex % pairCount;
            var elapsed = now - selectedRotation.LastAdvancedAtUtc;
            var intervals = elapsed.Ticks / FeaturedRotationInterval.Ticks;
            var lastAdvanced = selectedRotation.LastAdvancedAtUtc;
            if (intervals > 0)
            {
                pairIndex = (int)((pairIndex + intervals % pairCount) % pairCount);
                lastAdvanced = lastAdvanced.AddTicks(intervals * FeaturedRotationInterval.Ticks);
            }
            selectedRotation = selectedRotation with { LastAdvancedAtUtc = lastAdvanced, PairIndex = pairIndex };
        }

        var firstIndex = selectedRotation.PairIndex * 2;
        var selected = candidates.Skip(firstIndex).Take(2).ToList();
        if (selected.Count == 1 && candidates.Length > 1)
            selected.Add(candidates[0]);

        return new(selected, selectedRotation);
    }

    private static bool IsDiscount(ControllerStoreItem item) => item.Offer.Kind == GameOfferKind.Discount
        && item.Offer.ProductKind == OfferProductKind.Game
        && item.Offer.DiscountPercent is > 0
        && item.Offer.CurrentPrice is { Amount: > 0 }
        && !OfferDiscountPolicy.IsArtificiallyInflatedDiscount(item.Offer);

    private static ControllerStoreItem ChooseBestDiscount(IEnumerable<ControllerStoreItem> source)
    {
        var items = source.OrderByDescending(item => item.Offer.DiscountPercent ?? 0).ToArray();
        var bestDiscount = items[0].Offer.DiscountPercent ?? 0;
        var tied = items.Where(item => (item.Offer.DiscountPercent ?? 0) == bestDiscount).ToArray();
        var currencies = tied.Select(item => item.Offer.CurrentPrice?.Currency ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return (currencies.Length == 1
                ? tied.OrderBy(item => item.Offer.CurrentPrice?.Amount ?? decimal.MaxValue)
                : tied.OrderBy(item => item.Offer.Store, StringComparer.OrdinalIgnoreCase))
            .ThenBy(item => item.Offer.Store, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal).First();
    }
}
