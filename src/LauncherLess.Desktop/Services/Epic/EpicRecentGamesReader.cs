using System.Globalization;

namespace LauncherLess.Desktop.Services.Epic;

public sealed record EpicRecentGame(string Namespace, string CatalogItemId, string AppName, DateTimeOffset LastPlayedAtUtc);

public static class EpicRecentGamesReader
{
    private static readonly string[] ConfigFolders = ["WindowsEditor", "Windows"];

    public static IReadOnlyList<EpicRecentGame> Read(string accountId, string? localAppData = null)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return [];
        localAppData ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return [];

        var latest = new Dictionary<(string Namespace, string Catalog, string App), DateTimeOffset>();
        foreach (var folder in ConfigFolders)
        {
            var path = Path.Combine(localAppData, "EpicGamesLauncher", "Saved", "Config", folder, "GameUserSettings.ini");
            try { ReadFile(path, accountId, latest); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        return latest.Select(pair => new EpicRecentGame(pair.Key.Namespace, pair.Key.Catalog, pair.Key.App, pair.Value))
            .OrderByDescending(game => game.LastPlayedAtUtc)
            .ToArray();
    }

    private static void ReadFile(string path, string accountId, Dictionary<(string Namespace, string Catalog, string App), DateTimeOffset> latest)
    {
        if (!File.Exists(path)) return;
        var targetSection = accountId + "_Launcher";
        var inTargetSection = false;
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                inTargetSection = string.Equals(line[1..^1].Trim(), targetSection, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inTargetSection) continue;
            var equals = line.IndexOf('=');
            if (equals < 0 || !string.Equals(line[..equals].Trim(), "LastPlayedGame", StringComparison.OrdinalIgnoreCase)) continue;
            if (!TryParseValue(line[(equals + 1)..].Trim(), out var game)) continue;
            var key = (game.Namespace, game.CatalogItemId, game.AppName);
            if (!latest.TryGetValue(key, out var existing) || game.LastPlayedAtUtc > existing) latest[key] = game.LastPlayedAtUtc;
        }
    }

    private static bool TryParseValue(string value, out EpicRecentGame game)
    {
        game = null!;
        var separator = value.LastIndexOf(',');
        if (separator <= 0 || !DateTimeOffset.TryParse(value[(separator + 1)..].Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var playedAt)) return false;
        var identity = value[..separator].Trim().Split(':', 3, StringSplitOptions.TrimEntries);
        if (identity.Length != 3 || identity.Any(string.IsNullOrWhiteSpace) || playedAt > DateTimeOffset.UtcNow.AddMinutes(5)) return false;
        game = new EpicRecentGame(identity[0], identity[1], identity[2], playedAt.ToUniversalTime());
        return true;
    }
}
