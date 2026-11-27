using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Offers;

public sealed record PopularGameIdentity(
    string Title,
    string SteamAppId,
    int? ReviewRank,
    string ListSection,
    IReadOnlyList<string> Aliases);

public sealed record OfferEditorialSnapshot(
    IReadOnlyList<GameOffer> Featured,
    IReadOnlyList<GameOffer> PopularDiscounts,
    IReadOnlyList<GameOffer> HighestDiscounts,
    IReadOnlyList<GameOffer> TemporaryGiveaways);

public sealed class OfferPopularityCatalog
{
    private readonly PopularGameIdentity[] _games;
    private readonly Dictionary<string, PopularGameIdentity> _byAppId;
    private readonly Dictionary<string, PopularGameIdentity> _byTitle;

    public OfferPopularityCatalog(IEnumerable<PopularGameIdentity> games)
    {
        _games = games.ToArray();
        _byAppId = _games.Where(game => !string.IsNullOrWhiteSpace(game.SteamAppId))
            .GroupBy(game => game.SteamAppId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        _byTitle = new Dictionary<string, PopularGameIdentity>(StringComparer.Ordinal);
        foreach (var game in _games)
        {
            AddTitle(game.Title, game);
            foreach (var alias in game.Aliases) AddTitle(alias, game);
        }
    }

    public int Count => _games.Length;

    public static OfferPopularityCatalog LoadBuiltIn()
    {
        const string resourceName = "LauncherLess.Desktop.Data.OfferPopularity.json";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"No se encontró el recurso de popularidad {resourceName}.");
        var data = JsonSerializer.Deserialize<OfferPopularityDocument>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("El catálogo de popularidad no tiene un formato válido.");
        return new OfferPopularityCatalog(data.Games.Select(game => new PopularGameIdentity(
            game.Title, game.SteamAppId, game.ReviewRank, game.ListSection, game.Aliases ?? [])));
    }

    public PopularGameIdentity? Find(GameOffer offer)
    {
        if (offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase))
        {
            var productId = offer.StoreProductId ?? offer.OfferId;
            var separator = productId.IndexOf(':');
            if (separator >= 0) productId = productId[(separator + 1)..];
            if (_byAppId.TryGetValue(productId, out var byAppId)) return byAppId;
        }
        return _byTitle.TryGetValue(NormalizeTitle(offer.Title), out var byTitle) ? byTitle : null;
    }

    public static string NormalizeTitle(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var characters = decomposed.Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark);
        return new string(characters.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    private void AddTitle(string title, PopularGameIdentity game)
    {
        var key = NormalizeTitle(title);
        if (key.Length > 0) _byTitle.TryAdd(key, game);
    }
}

internal sealed class OfferPopularityDocument
{
    public OfferPopularityDocument() { }
    public int Version { get; set; }
    public string Source { get; set; } = string.Empty;
    public string SnapshotDate { get; set; } = string.Empty;
    public IReadOnlyList<OfferPopularityDocumentItem> Games { get; set; } = [];
}

internal sealed class OfferPopularityDocumentItem
{
    public OfferPopularityDocumentItem() { }
    public string Title { get; set; } = string.Empty;
    public string SteamAppId { get; set; } = string.Empty;
    public int? ReviewRank { get; set; }
    public string ListSection { get; set; } = string.Empty;
    public IReadOnlyList<string>? Aliases { get; set; }
}

public sealed class OfferEditorialSelector(OfferPopularityCatalog popularity)
{
    public const int HeroMinimumDiscount = 20;
    public const int FeaturedLimit = 6;
    private static readonly TimeSpan MaximumSourceAge = TimeSpan.FromHours(8);

    public OfferEditorialSnapshot Select(
        IEnumerable<GameOffer> sourceOffers,
        IReadOnlyDictionary<string, DateTimeOffset>? sourceFetchedAtUtc,
        DateTimeOffset nowUtc)
    {
        var offers = sourceOffers.Where(offer => !IsUpcomingOrEnded(offer, nowUtc)).ToArray();

        var discounts = Collapse(offers.Where(IsCompleteGameDiscount)).ToArray();
        var freshDiscounts = Collapse(offers.Where(IsCompleteGameDiscount)
            .Where(offer => IsFresh(offer, sourceFetchedAtUtc, nowUtc))).ToArray();
        var famous = discounts.Where(item => item.Identity is not null)
            .OrderByDescending(item => Score(item.Identity!, item.Offer.DiscountPercent!.Value))
            .ThenByDescending(item => item.Offer.DiscountPercent)
            .ThenBy(item => item.Identity!.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.IdentityKey, StringComparer.Ordinal)
            .ToArray();
        var freshFamous = freshDiscounts.Where(item => item.Identity is not null)
            .OrderByDescending(item => Score(item.Identity!, item.Offer.DiscountPercent!.Value))
            .ThenByDescending(item => item.Offer.DiscountPercent)
            .ThenBy(item => item.Identity!.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.IdentityKey, StringComparer.Ordinal);
        var featuredRanked = freshFamous.Where(item => item.Offer.DiscountPercent >= HeroMinimumDiscount)
            .Take(FeaturedLimit)
            .ToArray();
        var featured = featuredRanked.Select(item => item.Offer).ToArray();
        var featuredKeys = featuredRanked.Select(item => item.IdentityKey).ToHashSet(StringComparer.Ordinal);

        var popularRanked = famous.Where(item => !featuredKeys.Contains(item.IdentityKey)).ToArray();
        var popular = popularRanked.Select(item => item.Offer).ToArray();
        var popularKeys = popularRanked.Select(item => item.IdentityKey).ToHashSet(StringComparer.Ordinal);
        var highestDiscount = discounts
            .Where(item => item.Offer.ProductKind == OfferProductKind.Game
                && !featuredKeys.Contains(item.IdentityKey)
                && !popularKeys.Contains(item.IdentityKey))
            .OrderByDescending(item => item.Offer.DiscountPercent)
            .ThenByDescending(item => item.Identity is null ? 0 : PopularityScore(item.Identity))
            .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.IdentityKey, StringComparer.Ordinal)
            .Select(item => item.Offer)
            .ToArray();

        var giveaways = Collapse(offers.Where(offer => IsTemporaryFreeGame(offer, nowUtc)))
            .OrderBy(item => item.Offer.EndsAtUtc)
            .ThenBy(item => item.Offer.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.IdentityKey, StringComparer.Ordinal)
            .Select(item => item.Offer)
            .ToArray();

        return new OfferEditorialSnapshot(featured, popular, highestDiscount, giveaways);

        IEnumerable<RankedOffer> Collapse(IEnumerable<GameOffer> candidates)
        {
            var materialized = candidates.ToArray();
            var canonicalIdsByTitle = CanonicalIdsByExactTitle(materialized);
            return materialized
                .GroupBy(offer => GroupIdentity(offer, canonicalIdsByTitle), StringComparer.Ordinal)
                .Select(group =>
                {
                    var selected = ChooseOffer(group);
                    return new RankedOffer(selected, popularity.Find(selected), group.Key);
                });
        }
    }

    public double Score(GameOffer offer)
    {
        var identity = popularity.Find(offer);
        return identity is null || offer.DiscountPercent is not { } discount
            ? 0
            : Score(identity, discount);
    }

    private double Score(PopularGameIdentity game, int discountPercent) =>
        0.75 * PopularityScore(game) + 0.25 * Math.Clamp(discountPercent, 0, 100) / 100d;

    private static double PopularityScore(PopularGameIdentity game)
    {
        if (game.ReviewRank is >= 1 and <= 1000)
            return 1d - 0.6d * Math.Log10(game.ReviewRank.Value) / 3d;
        return game.ListSection == "similar_style_added" ? 0.4d : 0d;
    }

    private bool IsFresh(GameOffer offer, IReadOnlyDictionary<string, DateTimeOffset>? sources, DateTimeOffset nowUtc)
    {
        var fetchedAt = sources is not null && sources.TryGetValue(offer.Provider, out var sourceDate)
            ? sourceDate
            : offer.ObservedAtUtc;
        return fetchedAt <= nowUtc.AddMinutes(5) && nowUtc - fetchedAt <= MaximumSourceAge;
    }

    private static bool IsUpcomingOrEnded(GameOffer offer, DateTimeOffset nowUtc) =>
        offer.StartsAtUtc is { } starts && starts > nowUtc
        || offer.EndsAtUtc is { } ends && ends <= nowUtc;

    private static bool IsCompleteGameDiscount(GameOffer offer) =>
        offer.Kind == GameOfferKind.Discount
        && offer.ProductKind is OfferProductKind.Game or OfferProductKind.Bundle
        && offer.DiscountPercent is > 0 and <= 100
        && offer.CurrentPrice is { Amount: > 0 }
        && offer.OriginalPrice is { Amount: > 0 }
        && !OfferDiscountPolicy.IsArtificiallyInflatedDiscount(offer)
        && offer.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static bool IsTemporaryFreeGame(GameOffer offer, DateTimeOffset nowUtc) =>
        offer.Kind == GameOfferKind.Giveaway
        && offer.ProductKind == OfferProductKind.Game
        && offer.EffectivePromotionMode == OfferPromotionMode.TemporaryGiveaway
        && offer.CurrentPrice is { Amount: 0 }
        && offer.EndsAtUtc is { } ends && ends > nowUtc
        && (offer.StartsAtUtc is null || offer.StartsAtUtc <= nowUtc)
        && offer.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps;

    private static GameOffer ChooseOffer(IEnumerable<GameOffer> offers)
    {
        var candidates = offers.OrderByDescending(offer => offer.DiscountPercent ?? 0).ToArray();
        var bestDiscount = candidates.Max(offer => offer.DiscountPercent ?? 0);
        var tied = candidates.Where(offer => (offer.DiscountPercent ?? 0) == bestDiscount).ToArray();
        var currencies = tied.Select(offer => offer.CurrentPrice?.Currency ?? string.Empty)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var comparableCurrency = currencies.Length == 1;
        return (comparableCurrency
                ? tied.OrderBy(offer => offer.CurrentPrice?.Amount ?? decimal.MaxValue)
                : tied.OrderBy(offer => offer.Store, StringComparer.OrdinalIgnoreCase))
            .ThenBy(offer => offer.Store, StringComparer.OrdinalIgnoreCase)
            .ThenBy(offer => offer.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(offer => offer.OfferId, StringComparer.Ordinal)
            .First();
    }

    private IReadOnlyDictionary<string, string> CanonicalIdsByExactTitle(IEnumerable<GameOffer> offers)
    {
        return offers
            .Where(offer => !string.IsNullOrWhiteSpace(offer.CanonicalGameId))
            .GroupBy(offer => OfferPopularityCatalog.NormalizeTitle(offer.Title), StringComparer.Ordinal)
            .Select(group => new
            {
                Title = group.Key,
                Ids = group.Select(offer => offer.CanonicalGameId!.ToUpperInvariant())
                    .Distinct(StringComparer.Ordinal).ToArray()
            })
            .Where(group => group.Ids.Length == 1)
            .ToDictionary(group => group.Title, group => group.Ids[0], StringComparer.Ordinal);
    }

    private string GroupIdentity(GameOffer offer, IReadOnlyDictionary<string, string> canonicalIdsByTitle)
    {
        if (popularity.Find(offer) is { } game) return $"popular:{game.SteamAppId}";
        if (!string.IsNullOrWhiteSpace(offer.CanonicalGameId)) return $"canonical:{offer.CanonicalGameId.ToUpperInvariant()}";
        var titleKey = OfferPopularityCatalog.NormalizeTitle(offer.Title);
        return canonicalIdsByTitle.TryGetValue(titleKey, out var canonicalId)
            ? $"canonical:{canonicalId}"
            : $"title:{titleKey}";
    }

    private sealed record RankedOffer(GameOffer Offer, PopularGameIdentity? Identity, string IdentityKey);
}
