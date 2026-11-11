using System.Text.Json;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop.Services;

internal static class ControllerHomeLayoutService
{
    public const string PinnedGamesPreference = "controller.home.pinnedGames";
    private const int MaximumPinnedGames = 256;
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 4 };

    public static IReadOnlyList<string> ReadPinnedGameIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            var ids = JsonSerializer.Deserialize<string[]>(value, JsonOptions) ?? [];
            return ids.Where(IsStableId).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumPinnedGames).ToArray();
        }
        catch (JsonException) { return []; }
    }

    public static string SerializePinnedGameIds(IEnumerable<string> ids) =>
        JsonSerializer.Serialize(ids.Where(IsStableId).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumPinnedGames));

    public static IReadOnlyList<Game> OrderForHome(IEnumerable<Game> recentGames, string? pinnedValue, int limit = 11)
    {
        var games = recentGames.ToArray();
        var byId = games.Where(game => IsStableId(game.StableId))
            .GroupBy(game => game.StableId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var pinned = ReadPinnedGameIds(pinnedValue);
        var result = new List<Game>(Math.Min(games.Length, Math.Max(0, limit)));
        foreach (var id in pinned)
            if (byId.TryGetValue(id, out var game)) result.Add(game);
        result.AddRange(games.Where(game => !IsPinned(game.StableId, pinned)));
        return result.Take(Math.Max(0, limit)).ToArray();
    }

    public static IReadOnlyList<string> TogglePinned(IReadOnlyList<string> current, string stableId)
    {
        if (!IsStableId(stableId)) return current;
        var result = current.ToList();
        var index = result.FindIndex(id => string.Equals(id, stableId, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) result.RemoveAt(index);
        else if (result.Count < MaximumPinnedGames) result.Add(stableId);
        return result;
    }

    public static IReadOnlyList<string> MovePinned(IReadOnlyList<string> current, string stableId, int direction)
    {
        var result = current.ToList();
        var index = result.FindIndex(id => string.Equals(id, stableId, StringComparison.OrdinalIgnoreCase));
        var target = index + Math.Sign(direction);
        if (index < 0 || target < 0 || target >= result.Count) return result;
        (result[index], result[target]) = (result[target], result[index]);
        return result;
    }

    private static bool IsPinned(string? stableId, IReadOnlyList<string> ids) => stableId is not null
        && ids.Contains(stableId, StringComparer.OrdinalIgnoreCase);

    private static bool IsStableId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
}

internal static class ControllerNavigationOrder
{
    public static IReadOnlyList<string> Normalize(string? value, IReadOnlyList<string> available)
    {
        var result = new List<string>(available.Count);
        if (!string.IsNullOrWhiteSpace(value))
        {
            try
            {
                foreach (var screen in JsonSerializer.Deserialize<string[]>(value) ?? [])
                    if (available.Contains(screen, StringComparer.Ordinal) && !result.Contains(screen, StringComparer.Ordinal)) result.Add(screen);
            }
            catch (JsonException) { }
        }
        result.AddRange(available.Where(screen => !result.Contains(screen, StringComparer.Ordinal)));
        return result;
    }

    public static IReadOnlyList<string> Move(IReadOnlyList<string> current, string screen, int direction)
    {
        var result = current.ToList();
        var index = result.FindIndex(value => value == screen);
        var target = index + Math.Sign(direction);
        if (index < 0 || target < 0 || target >= result.Count) return result;
        (result[index], result[target]) = (result[target], result[index]);
        return result;
    }

    public static string Serialize(IEnumerable<string> screens) => JsonSerializer.Serialize(screens);
}
