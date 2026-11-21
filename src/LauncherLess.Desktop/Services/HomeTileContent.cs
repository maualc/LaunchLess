using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services;

// What the panels at the left of Console's game rail (Activity, Surprise me, News) show, worked out from the library alone.
public enum HomeTileKind { Activity, Surprise, News, Friends }

public enum SurprisePool { Installed, NotPlayed, All }

public sealed record HomeActivitySummary(
    int GamesThisWeek,
    int GamesThisMonth,
    long TotalPlaytimeSeconds,
    int GamesPlayed,
    int GamesTotal,
    int InstalledCount,
    int NeverPlayedCount,
    IReadOnlyList<Game> MostPlayed,
    IReadOnlyList<Game> PlayedLast,
    IReadOnlyList<Game> PickUpAgain,
    IReadOnlyList<Game> StillWaiting)
{
    public const int RowLimit = 20;
    public const long PickUpAgainMinimumSeconds = 3600;

    public Game? TopGame => MostPlayed.FirstOrDefault();

    // A game counts as played when it has time on record or a last session. The time is the one the library already shows
    // for the game (store hours and Console sessions together); the rows keep to games the profile can see.
    public static bool HasBeenPlayed(Game game) => game.PlaytimeSeconds > 0 || game.LastPlayedAtUtc.HasValue;

    public static HomeActivitySummary Build(IEnumerable<Game> library, DateTimeOffset now, int resumeAfterDays)
    {
        var games = library.Where(game => !game.IsHidden).DistinctBy(game => game.Id).ToArray();
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var played = games.Where(game => game.PlaytimeSeconds > 0).ToArray();
        var most = played.OrderByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title, comparer)
            .Take(RowLimit).ToArray();
        var last = games.Where(game => game.LastPlayedAtUtc.HasValue)
            .OrderByDescending(game => game.LastPlayedAtUtc).ThenBy(game => game.Title, comparer)
            .Take(RowLimit).ToArray();
        var resumeBefore = now.AddDays(-Math.Max(1, resumeAfterDays));
        var again = games.Where(game => game.PlaytimeSeconds >= PickUpAgainMinimumSeconds
                && game.LastPlayedAtUtc is { } when && when < resumeBefore)
            .OrderByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title, comparer)
            .Take(RowLimit).ToArray();
        var waiting = games.Where(game => !HasBeenPlayed(game))
            .OrderByDescending(game => game.IsInstalled).ThenBy(game => game.Title, comparer)
            .Take(RowLimit).ToArray();
        return new HomeActivitySummary(
            games.Count(game => game.LastPlayedAtUtc is { } when && when > now.AddDays(-7)),
            games.Count(game => game.LastPlayedAtUtc is { } when && when > now.AddDays(-30)),
            games.Sum(game => Math.Max(0, game.PlaytimeSeconds)),
            played.Length,
            games.Length,
            games.Count(game => game.IsInstalled),
            games.Count(game => !HasBeenPlayed(game)),
            most, last, again, waiting);
    }

    // Share of all the time on record that one game holds, in whole percent (never above 100).
    public int ShareOfPlaytime(Game game) => TotalPlaytimeSeconds <= 0 ? 0
        : (int)Math.Min(100, Math.Round(100d * Math.Max(0, game.PlaytimeSeconds) / TotalPlaytimeSeconds));
}

public sealed record ActivityGenreRow(string Name, IReadOnlyList<Game> Games);

// The rows of Activity that group the library by genre: the genres with the most games first, each with its most played games first.
public static class ActivityGenres
{
    public const int MaximumRows = 6;
    public const int MinimumGames = 3;
    public const int RowLimit = 20;

    public static IReadOnlyList<ActivityGenreRow> Build(IEnumerable<Game> library, IReadOnlyDictionary<long, IReadOnlyList<string>> genresByGame)
    {
        var groups = new Dictionary<string, (string Name, List<Game> Games)>(StringComparer.Ordinal);
        foreach (var game in library.Where(game => !game.IsHidden).DistinctBy(game => game.Id))
        {
            if (!genresByGame.TryGetValue(game.Id, out var names)) continue;
            foreach (var name in names)
            {
                var key = name.Trim().ToLowerInvariant();
                if (key.Length == 0) continue;
                if (!groups.TryGetValue(key, out var group)) groups[key] = group = (name.Trim(), []);
                if (!group.Games.Contains(game)) group.Games.Add(game);
            }
        }
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        return groups.Values.Where(group => group.Games.Count >= MinimumGames)
            .OrderByDescending(group => group.Games.Count).ThenBy(group => group.Name, comparer)
            .Take(MaximumRows)
            .Select(group => new ActivityGenreRow(group.Name, group.Games
                .OrderByDescending(game => game.PlaytimeSeconds).ThenBy(game => game.Title, comparer).Take(RowLimit).ToArray()))
            .ToArray();
    }
}

public static class SurprisePoolSelector
{
    public static IReadOnlyList<Game> Candidates(IEnumerable<Game> library, SurprisePool pool,
        IReadOnlyDictionary<long, LocalGameActivity>? localActivity = null)
    {
        var games = library.Where(game => !game.IsHidden).DistinctBy(game => game.Id).OrderBy(game => game.Id);
        return pool switch
        {
            SurprisePool.Installed => games.Where(game => game.IsInstalled).ToArray(),
            SurprisePool.NotPlayed => games.Where(game => !HomeActivitySummary.HasBeenPlayed(game)
                && localActivity?.ContainsKey(game.Id) != true).ToArray(),
            _ => games.ToArray()
        };
    }

    // The pool Console starts on: the installed games when there are any, otherwise the whole library.
    public static SurprisePool DefaultPool(IEnumerable<Game> library) =>
        library.Any(game => !game.IsHidden && game.IsInstalled) ? SurprisePool.Installed : SurprisePool.All;

    public static SurprisePool Parse(string? value) => value switch
    {
        "notplayed" => SurprisePool.NotPlayed,
        "all" => SurprisePool.All,
        _ => SurprisePool.Installed
    };

    public static string Serialize(SurprisePool pool) => pool switch
    {
        SurprisePool.NotPlayed => "notplayed",
        SurprisePool.All => "all",
        _ => "installed"
    };

    // A few different games, picked at random (used for the ideas under the Surprise me panel and for the spin).
    public static IReadOnlyList<Game> Pick(IReadOnlyList<Game> candidates, int count, Random? random = null)
    {
        random ??= Random.Shared;
        var pool = candidates.ToList();
        var picked = new List<Game>(Math.Min(count, pool.Count));
        while (picked.Count < count && pool.Count > 0)
        {
            var index = random.Next(pool.Count);
            picked.Add(pool[index]);
            pool.RemoveAt(index);
        }
        return picked;
    }
}

// The numbers and the headlines the News panel shows, from the articles last read.
public static class NewsDigest
{
    // Newest first, and with several sources no one of them fills more than half of the picks.
    public static IReadOnlyList<NewsArticle> Pick(IReadOnlyList<NewsArticle> articles, int count)
    {
        var sources = articles.Select(article => article.FeedTitle).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var perSource = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<NewsArticle>(count);
        foreach (var article in articles)
        {
            perSource.TryGetValue(article.FeedTitle, out var taken);
            if (sources > 1 && taken >= Math.Max(1, count / 2)) continue;
            perSource[article.FeedTitle] = taken + 1;
            picked.Add(article);
            if (picked.Count == count) break;
        }
        return picked;
    }

    public static int CountSince(IEnumerable<NewsArticle> articles, DateTimeOffset now, TimeSpan window) =>
        articles.Count(article => article.PublishedAtUtc is { } published && now - published < window && published <= now.AddMinutes(5));

    public static DateTimeOffset? Newest(IEnumerable<NewsArticle> articles) =>
        articles.Where(article => article.PublishedAtUtc.HasValue).Select(article => article.PublishedAtUtc).Max();

    // The sources with the most articles first, for the tabs of the News page.
    public static IReadOnlyList<string> Sources(IEnumerable<NewsArticle> articles, int limit) =>
        articles.GroupBy(article => article.FeedTitle, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => group.Key).Take(limit).ToArray();
}
