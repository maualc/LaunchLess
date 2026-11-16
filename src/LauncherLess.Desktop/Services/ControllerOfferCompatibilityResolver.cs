using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;

namespace LauncherLess.Desktop.Services;

public sealed record ControllerOfferEvidence(
    long? OwnedGameId,
    ControllerSupport Support,
    string? Description,
    bool IsUserOverride);

/// <summary>Resolves only exact store identities or explicit IsThereAnyDeal links; titles are never proof.</summary>
public static class ControllerOfferCompatibilityResolver
{
    public static ControllerOfferEvidence Resolve(
        GameOffer offer,
        IReadOnlyList<Game> games,
        IReadOnlyDictionary<string, long> manualLinks,
        IReadOnlyDictionary<string, string> preferences)
    {
        GameCopy[] matches = [];
        long? manualGameId = null;
        if (offer.Provider.Equals("IsThereAnyDeal", StringComparison.OrdinalIgnoreCase)
            && manualLinks.TryGetValue(offer.OfferId, out var gameId))
        {
            manualGameId = gameId;
            var linkedGame = games.FirstOrDefault(game => game.Id == gameId);
            if (linkedGame is not null)
                matches = MatchCopies(linkedGame, offer);
        }
        if (matches.Length == 0)
            matches = MatchExactCopies(games, offer);

        if (matches.Length != 1)
            return new(matches.Length == 0 ? manualGameId : null, ControllerSupport.Unknown,
                matches.Length > 1 ? "Hay varias copias y la tienda no identifica cuál activa." : null, false);

        var copy = matches[0];
        var support = VerifiedControllerCatalog.Resolve(copy, preferences);
        var overridden = preferences.TryGetValue(ControllerLibraryService.OverrideKey(copy), out var value)
            && Enum.TryParse<ControllerSupport>(value, out var parsed) && Enum.IsDefined(parsed);
        var owner = games.FirstOrDefault(game => game.Id == copy.GameId)?.Id ?? manualGameId;
        var evidence = support == ControllerSupport.Unknown ? null
            : overridden ? "Compatibilidad corregida en LauncherLess"
            : VerifiedControllerCatalog.Find(copy)?.Source ?? "Datos de mando de la tienda";
        return new(owner, support, evidence, overridden);
    }

    private static GameCopy[] MatchExactCopies(IReadOnlyList<Game> games, GameOffer offer)
    {
        var id = ProductId(offer);
        if (string.IsNullOrWhiteSpace(id)) return [];
        var stores = StoreAliases(offer.ActivationPlatform ?? offer.Store);
        if (stores.Count == 0) return [];
        return games.SelectMany(game => game.Copies)
            .Where(copy => stores.Contains(copy.Store) && string.Equals(copy.ExternalId, id, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
    }

    private static GameCopy[] MatchCopies(Game game, GameOffer offer)
    {
        var exact = MatchExactCopies([game], offer);
        if (exact.Length > 0) return exact;
        if (!string.IsNullOrWhiteSpace(offer.ActivationPlatform)) return [];
        return game.Copies.Count == 1 ? [game.Copies[0]] : [];
    }

    private static string? ProductId(GameOffer offer)
    {
        if (offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)) return null;
        var value = offer.StoreProductId;
        if (string.IsNullOrWhiteSpace(value) && offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)) value = offer.OfferId;
        if (string.IsNullOrWhiteSpace(value)) return null;
        var colon = value.LastIndexOf(':');
        if (colon >= 0) value = value[(colon + 1)..];
        var slash = value.LastIndexOf('/');
        if (slash >= 0) value = value[(slash + 1)..];
        return value.Trim();
    }

    private static HashSet<string> StoreAliases(string platform)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (platform.Contains("steam", StringComparison.OrdinalIgnoreCase)) result.Add("Steam");
        if (platform.Contains("epic", StringComparison.OrdinalIgnoreCase)) result.Add("Epic");
        if (platform.Contains("gog", StringComparison.OrdinalIgnoreCase)) result.Add("GOG");
        if (platform.Contains("humble", StringComparison.OrdinalIgnoreCase)) result.Add("Humble");
        if (platform.Contains("green man", StringComparison.OrdinalIgnoreCase) || platform.Contains("gmg", StringComparison.OrdinalIgnoreCase)) result.Add("Green Man Gaming");
        if (platform.Contains("xbox", StringComparison.OrdinalIgnoreCase) || platform.Contains("microsoft store", StringComparison.OrdinalIgnoreCase)) result.Add("Xbox");
        return result;
    }
}
