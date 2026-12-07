using System.Globalization;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

// One picture of the idle screen: a game's art and what its caption says. The texts are ready to show, in the language in use.
// Stores are the ones the game has a copy in (Steam, Epic...); Source is the game itself, to look for a title logo it lacks.
internal sealed record ConsoleIdleSlide(string Picture, string? Logo, string Title, IReadOnlyList<string> Stores, string Playtime,
    string? LastPlayed, Game? Source = null);

internal static class ConsoleIdleSlides
{
    public const int Maximum = 40;

    // The games of the library that have art on this PC, in a random order. Only files on disk count: the idle screen never
    // asks the network for a picture.
    public static IReadOnlyList<ConsoleIdleSlide> Build(IEnumerable<Game> games, Random random, int maximum = Maximum,
        Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var shuffled = games.Where(game => !game.IsHidden).ToArray();
        random.Shuffle(shuffled);
        var slides = new List<ConsoleIdleSlide>();
        foreach (var game in shuffled)
        {
            if (slides.Count >= maximum) break;
            if (PictureOf(game, exists) is not { } picture) continue;
            var logo = game.LogoSource is { } source && IsLocalFile(source, exists) ? source : null;
            var stores = game.SourceCopies.Where(copy => !copy.IsRetired).Select(copy => copy.Store).Distinct().ToArray();
            slides.Add(new ConsoleIdleSlide(picture, logo, game.Title, stores, PlaytimeOf(game),
                game.LastPlayedAtUtc?.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture), game));
        }
        return slides;
    }

    // The background chosen for the game, else a promotional picture stored for it (a 16:9 shot that fills the screen), else the
    // hero art of its stores, which is often a wide banner that looks coarse this large. The hero art is only looked for last: for
    // a Steam game it means searching Steam's own folders.
    private static string? PictureOf(Game game, Func<string, bool> exists)
    {
        if (IsLocalFile(game.MetadataBackgroundPath, exists)) return game.MetadataBackgroundPath;
        if (IsLocalFile(game.PromotionalBackgroundPath, exists)) return game.PromotionalBackgroundPath;
        if (game.HeroArtworkCandidates.FirstOrDefault(path => IsLocalFile(path, exists)) is { } hero) return hero;
        // Fallback for retro/emulated titles that only have local box art or cover artwork
        if (game.Copies.Any(c => c.Store == "Emulador" && !c.IsRetired))
        {
            if (IsLocalFile(game.CoverPath, exists)) return game.CoverPath;
            if (IsLocalFile(game.ArtworkSource, exists)) return game.ArtworkSource;
        }
        return null;
    }

    private static bool IsLocalFile(string? path, Func<string, bool> exists) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && exists(path);

    // Hours the store has not told yet stay that way; only a game with no time and no last session reads as not played.
    private static string PlaytimeOf(Game game)
    {
        var label = game.PlaytimeLabel;
        return game.PlaytimeSeconds == 0 && game.LastPlayedAtUtc is null && label == Game.FormatDuration(0)
            ? LocalizationService.TranslateKey("IdleScreenNotPlayed") : label;
    }
}
