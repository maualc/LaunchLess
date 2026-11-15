using LauncherLess.Desktop.Models.Offers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherLess.Desktop.Services.Offers;

public sealed record SimilarOffer(GameOffer Offer, int Score);

/// <summary>
/// Finds the offers of the catalog that resemble a game. Offers carry no genres, so the match rests on what they do
/// state: words of the title shared with the game (the same franchise), the genres of the game named in the offer's
/// title or description, and the game's developer or publisher named in them.
/// </summary>
public static class GameOfferSimilarity
{
    private const int MinimumScore = 3;
    private const int FranchiseWordScore = 4;
    private const int GenreScore = 3;
    private const int CompanyScore = 5;

    // A genre is a canonical key with the words that name it in the languages of the catalogs.
    private static readonly (string Key, string[] Terms)[] Genres =
    [
        ("action", ["action", "accion", "hack and slash", "beat em up"]),
        ("adventure", ["adventure", "aventura"]),
        ("rpg", ["rpg", "role playing", "roleplaying", "juego de rol", "jrpg", "action rpg"]),
        ("strategy", ["strategy", "estrategia", "tactical", "tactica", "4x", "real time strategy", "rts"]),
        ("simulation", ["simulation", "simulator", "simulacion", "simulador"]),
        ("sports", ["sport", "deporte", "football", "soccer", "futbol", "basketball", "baloncesto", "golf", "tennis"]),
        ("racing", ["racing", "carreras", "driving", "rally"]),
        ("shooter", ["shooter", "fps", "disparos", "tirador", "first person shooter"]),
        ("puzzle", ["puzzle", "rompecabezas", "logic"]),
        ("horror", ["horror", "terror", "survival horror"]),
        ("platformer", ["platformer", "platform", "plataformas"]),
        ("fighting", ["fighting", "lucha", "versus"]),
        ("survival", ["survival", "supervivencia", "crafting"]),
        ("open world", ["open world", "mundo abierto", "sandbox"]),
        ("roguelike", ["roguelike", "roguelite", "rogue like", "rogue lite"]),
        ("cooperative", ["co op", "coop", "cooperative", "cooperativo", "multiplayer", "multijugador"]),
        ("indie", ["indie", "independiente"]),
        ("casual", ["casual", "family", "familiar", "relaxing", "relajante"]),
        ("card", ["card game", "deckbuilder", "deck building", "cartas", "board game"]),
        ("rhythm", ["rhythm", "ritmo", "music game"]),
        ("builder", ["city builder", "builder", "management", "gestion", "tycoon"]),
        ("stealth", ["stealth", "sigilo"]),
        ("sci-fi", ["sci fi", "science fiction", "ciencia ficcion", "space", "espacio", "cyberpunk"]),
        ("fantasy", ["fantasy", "fantasia", "medieval"]),
        ("mmo", ["mmo", "massively multiplayer"])
    ];

    // One pattern per genre: its words, standing alone in the text.
    private static readonly Dictionary<string, Regex> GenreMatchers = Genres.ToDictionary(genre => genre.Key,
        genre => new Regex(@"(?<![a-z0-9])(?:" + string.Join("|", genre.Terms.Select(Regex.Escape)) + @")(?![a-z0-9])",
            RegexOptions.CultureInvariant), StringComparer.Ordinal);

    // Words that identify an edition or a format, not a franchise.
    private static readonly HashSet<string> NoiseWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "from", "game", "games", "edition", "deluxe", "complete", "remastered", "remaster",
        "definitive", "ultimate", "collection", "bundle", "pack", "season", "pass", "goty", "year", "standard",
        "premium", "gold", "digital", "version", "legacy", "anniversary", "directors", "cut", "special", "limited",
        "los", "las", "del", "una", "uno", "edicion", "juego", "completa", "coleccion", "online", "demo", "beta"
    };

    public static IReadOnlyList<SimilarOffer> Find(string gameTitle, IEnumerable<string> genres, IEnumerable<string> companies,
        IEnumerable<GameOffer> offers, IEnumerable<string> ownedTitles, DateTimeOffset nowUtc, int limit = 12)
    {
        var titleWords = SignificantWords(gameTitle);
        var gameKey = Squash(gameTitle);
        var wantedGenres = genres.SelectMany(GenreKeys).ToHashSet(StringComparer.Ordinal);
        var companyKeys = companies.Select(Normalize).Where(name => name.Length >= 4).Distinct(StringComparer.Ordinal).ToArray();
        var owned = ownedTitles.Select(Squash).Where(key => key.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (titleWords.Count == 0 && wantedGenres.Count == 0 && companyKeys.Length == 0) return [];

        var result = new List<SimilarOffer>();
        foreach (var offer in offers)
        {
            if (offer.ProductKind != OfferProductKind.Game
                || offer.GetPromotionState(nowUtc) is OfferPromotionState.Ended or OfferPromotionState.Upcoming
                || (offer.Kind == GameOfferKind.Discount && offer.DiscountPercent is not > 0)) continue;
            var offerKey = Squash(offer.Title);
            if (offerKey.Length == 0 || owned.Contains(offerKey)) continue;
            // the game itself in another edition is not a similar game
            if (gameKey.Length > 0 && (offerKey.StartsWith(gameKey, StringComparison.Ordinal)
                || gameKey.StartsWith(offerKey, StringComparison.Ordinal))) continue;

            var score = 0;
            var offerWords = SignificantWords(offer.Title);
            score += Math.Min(2, titleWords.Intersect(offerWords).Count()) * FranchiseWordScore;
            var text = Normalize(offer.Title + " " + offer.Description);
            var genreHits = wantedGenres.Count(key => GenreMatchers[key].IsMatch(text));
            score += Math.Min(3, genreHits) * GenreScore;
            if (companyKeys.Any(company => text.Contains(company, StringComparison.Ordinal))) score += CompanyScore;
            if (score >= MinimumScore) result.Add(new SimilarOffer(offer, score));
        }
        return result
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Offer.DiscountPercent ?? 0)
            .ThenBy(item => item.Offer.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Offer.StableKey, StringComparer.Ordinal)
            .DistinctBy(item => Squash(item.Offer.Title))
            .Take(limit)
            .ToArray();
    }

    /// <summary>Reads a stored metadata list: a JSON array, or values separated by commas, semicolons or lines.</summary>
    public static IReadOnlyList<string> ReadList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        string[] values;
        try { values = System.Text.Json.JsonSerializer.Deserialize<string[]>(raw) ?? []; }
        catch (System.Text.Json.JsonException) { values = raw.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); }
        return values.Select(value => value.Trim()).Where(value => value.Length > 0).ToArray();
    }

    internal static IEnumerable<string> GenreKeys(string genre)
    {
        var text = Normalize(genre);
        return Genres.Where(entry => GenreMatchers[entry.Key].IsMatch(text) || text == entry.Key).Select(entry => entry.Key);
    }

    private static HashSet<string> SignificantWords(string title) => Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Where(word => word.Length >= 4 && !NoiseWords.Contains(word) && !word.All(char.IsDigit))
        .ToHashSet(StringComparer.Ordinal);

    // lower case, no accents, letters and digits separated by single spaces
    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(decomposed.Length);
        var space = false;
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character))
            {
                if (space && result.Length > 0) result.Append(' ');
                result.Append(char.ToLowerInvariant(character));
                space = false;
            }
            else space = true;
        }
        return result.ToString();
    }

    private static string Squash(string? value) => Normalize(value).Replace(" ", "", StringComparison.Ordinal);
}
