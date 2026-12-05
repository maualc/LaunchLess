using System.Globalization;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services;

public enum CommandPaletteEntryKind
{
    Game = 0,
    Action = 1
}

public sealed record CommandPaletteAction(
    string Id,
    string Title,
    string Subtitle,
    string Keywords,
    string Category,
    Action Execute);

public sealed record CommandPaletteResult(
    CommandPaletteEntryKind Kind,
    string Id,
    string Title,
    string Subtitle,
    string Badge,
    int Score,
    Game? Game = null,
    CommandPaletteAction? Action = null);

public static class CommandPaletteService
{
    public const int DefaultMaxResults = 18;

    public static IReadOnlyList<CommandPaletteResult> Search(
        string? query,
        IEnumerable<Game> games,
        IEnumerable<CommandPaletteAction> actions,
        int maxResults = DefaultMaxResults,
        Func<Game, bool>? installedOnPlatform = null)
    {
        installedOnPlatform ??= static game => game.IsInstalled;
        var normalized = Normalize(query);
        var tokens = string.IsNullOrEmpty(normalized)
            ? []
            : normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var results = new List<CommandPaletteResult>(maxResults * 2);

        if (tokens.Length == 0)
        {
            // Empty query: show recently played installed games first, then quick actions.
            var recentGames = games
                .Where(g => !g.IsHidden)
                .OrderByDescending(installedOnPlatform)
                .ThenByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue)
                .ThenByDescending(g => g.IsFavorite)
                .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                .Take(Math.Max(6, maxResults / 2));

            var rank = 1000;
            foreach (var game in recentGames)
                results.Add(ToGameResult(game, rank--, installedOnPlatform(game)));

            var actionRank = 500;
            foreach (var action in actions)
                results.Add(ToActionResult(action, actionRank--));

            return results.Take(maxResults).ToArray();
        }

        foreach (var game in games)
        {
            if (game.IsHidden) continue;
            var title = Normalize(game.Title);
            var sources = Normalize(game.SourcesLabel);
            var tags = Normalize(game.Tags);

            var score = ScoreMatch(normalized, tokens, title, sources, tags);
            if (score <= 0) continue;

            var installed = installedOnPlatform(game);
            if (installed) score += 40;
            if (game.IsFavorite) score += 15;
            if (game.LastPlayedAtUtc is not null) score += 10;

            results.Add(ToGameResult(game, score, installed));
        }

        foreach (var action in actions)
        {
            var title = Normalize(action.Title);
            var subtitle = Normalize(action.Subtitle);
            var keywords = Normalize(action.Keywords);

            var score = ScoreMatch(normalized, tokens, title, keywords, subtitle);
            if (score <= 0) continue;

            // Prefix match on action title gets a slight boost so ">console" or "sync" surfaces cleanly.
            if (title.StartsWith(normalized, StringComparison.Ordinal)) score += 35;

            results.Add(ToActionResult(action, score));
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Kind)
            .ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(maxResults)
            .ToArray();
    }

    private static CommandPaletteResult ToGameResult(Game game, int score, bool installed)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(game.SourcesLabel)) parts.Add(game.SourcesLabel);
        if (game.PlaytimeSeconds > 0) parts.Add(game.PlaytimeLabel);
        var subtitle = parts.Count > 0 ? string.Join(" · ", parts) : game.Platform;
        var badge = installed
            ? LocalizationService.TranslateKey("CommandPaletteBadgePlay")
            : LocalizationService.TranslateKey("CommandPaletteBadgeOpen");
        return new CommandPaletteResult(
            CommandPaletteEntryKind.Game,
            $"game:{game.Id}",
            game.Title,
            subtitle,
            badge,
            score,
            Game: game);
    }

    private static CommandPaletteResult ToActionResult(CommandPaletteAction action, int score) =>
        new(
            CommandPaletteEntryKind.Action,
            $"action:{action.Id}",
            action.Title,
            action.Subtitle,
            action.Category,
            score,
            Action: action);

    private static int ScoreMatch(string fullQuery, string[] tokens, string primary, string secondary, string tertiary)
    {
        if (string.IsNullOrEmpty(primary) && string.IsNullOrEmpty(secondary) && string.IsNullOrEmpty(tertiary))
            return 0;

        var combined = $"{primary} {secondary} {tertiary}";
        foreach (var token in tokens)
        {
            if (!combined.Contains(token, StringComparison.Ordinal))
                return 0;
        }

        var score = 0;
        if (primary == fullQuery) score += 500;
        else if (primary.StartsWith(fullQuery, StringComparison.Ordinal)) score += 360;
        else if (ContainsWordPrefix(primary, fullQuery)) score += 280;
        else if (primary.Contains(fullQuery, StringComparison.Ordinal)) score += 210;

        foreach (var token in tokens)
        {
            if (primary.StartsWith(token, StringComparison.Ordinal)) score += 90;
            else if (ContainsWordPrefix(primary, token)) score += 70;
            else if (primary.Contains(token, StringComparison.Ordinal)) score += 50;
            else if (secondary.Contains(token, StringComparison.Ordinal)) score += 25;
            else if (tertiary.Contains(token, StringComparison.Ordinal)) score += 15;
        }

        return score;
    }

    private static bool ContainsWordPrefix(string text, string query)
    {
        var idx = text.IndexOf(query, StringComparison.Ordinal);
        while (idx >= 0)
        {
            if (idx == 0 || !char.IsLetterOrDigit(text[idx - 1])) return true;
            idx = text.IndexOf(query, idx + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var decomposed = value.Trim().Normalize(System.Text.NormalizationForm.FormD);
        var buffer = new char[decomposed.Length];
        var len = 0;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            buffer[len++] = char.ToLowerInvariant(ch);
        }
        return new string(buffer, 0, len);
    }
}
