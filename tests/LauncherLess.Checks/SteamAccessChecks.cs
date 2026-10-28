using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using System.IO;
using System.Net.Http;
using System.Text.Json;

internal static partial class Program
{
    private static async Task<int> RunSteamAchievementsLiveAsync()
    {
        var store = new LibraryStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db"));
        var credentials = new SteamCredentialStore(store);
        var key = await credentials.GetApiKeyAsync(); var id = await credentials.GetSteamIdAsync();
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(id)) { Console.WriteLine("SteamCredentialsMissing"); return 2; }
        using var api = new SteamWebApiClient();
        var observations = new List<object>(); var complete = 0; var privateProfile = false;
        var owned = await api.GetOwnedGamesAsync(key, id);
        foreach (var game in owned.OrderByDescending(game => game.PlaytimeSeconds).Take(10))
        {
            var snapshot = await api.GetAchievementSnapshotAsync(key, id, game.AppId);
            if (snapshot.Progress.IsComplete) complete++;
            observations.Add(new { game.AppId, Definitions = snapshot.Catalog.Definitions.Count, snapshot.Progress.IsComplete,
                snapshot.Progress.Status, Unlocked = snapshot.Progress.States.Count(state => state.State == "Unlocked") });
            if (snapshot.Progress.Status == "Private") { privateProfile = true; break; }
        }
        var report = new { AtUtc = DateTimeOffset.UtcNow, OwnedGames = owned.Count, Complete = complete, Private = privateProfile, Observations = observations };
        Directory.CreateDirectory("artifacts");
        await File.WriteAllTextAsync("artifacts/steam-achievement-validation.json", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(report));
        return complete > 0 ? 0 : 2;
    }

    private static async Task<int> RunSteamAccessAsync()
    {
        var store = new LibraryStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db"));
        var credentials = new SteamCredentialStore(store);
        var key = await credentials.GetApiKeyAsync(); var id = await credentials.GetSteamIdAsync();
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(id)) { Console.WriteLine("SteamCredentialsMissing"); return 2; }
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var observations = new List<object>();
        foreach (var operation in new[]
        {
            (Name: "Profile", Path: "ISteamUser/GetPlayerSummaries/v2/", Parameters: $"steamids={Uri.EscapeDataString(id)}"),
            (Name: "Library", Path: "IPlayerService/GetOwnedGames/v1/", Parameters: $"steamid={Uri.EscapeDataString(id)}&include_appinfo=true"),
            (Name: "Schema", Path: "ISteamUserStats/GetSchemaForGame/v2/", Parameters: "appid=620&l=spanish"),
            (Name: "Player", Path: "ISteamUserStats/GetPlayerAchievements/v1/", Parameters: $"appid=730&steamid={Uri.EscapeDataString(id)}&l=spanish"),
            (Name: "UserStats", Path: "ISteamUserStats/GetUserStatsForGame/v2/", Parameters: $"appid=730&steamid={Uri.EscapeDataString(id)}"),
            (Name: "Schema220700", Path: "ISteamUserStats/GetSchemaForGame/v2/", Parameters: "appid=220700"),
            (Name: "Schema582660", Path: "ISteamUserStats/GetSchemaForGame/v2/", Parameters: "appid=582660"),
            (Name: "Schema1961460", Path: "ISteamUserStats/GetSchemaForGame/v2/", Parameters: "appid=1961460"),
            (Name: "Player220700", Path: "ISteamUserStats/GetPlayerAchievements/v1/", Parameters: $"appid=220700&steamid={Uri.EscapeDataString(id)}"),
            (Name: "Player582660", Path: "ISteamUserStats/GetPlayerAchievements/v1/", Parameters: $"appid=582660&steamid={Uri.EscapeDataString(id)}"),
            (Name: "Player1961460", Path: "ISteamUserStats/GetPlayerAchievements/v1/", Parameters: $"appid=1961460&steamid={Uri.EscapeDataString(id)}")
        })
        {
            try
            {
                using var response = await http.GetAsync($"https://api.steampowered.com/{operation.Path}?key={Uri.EscapeDataString(key)}&{operation.Parameters}");
                var body = await response.Content.ReadAsStringAsync();
                var keyRejected = body.Contains("key", StringComparison.OrdinalIgnoreCase) && body.Contains("verify", StringComparison.OrdinalIgnoreCase);
                var json = false;
                int? libraryCount = null; int? profileVisibility = null; string? statsFailure = null;
                int? definitions = null; bool? playerSuccess = null; bool? playerListPresent = null;
                try
                {
                    using var parsed = JsonDocument.Parse(body); json = true;
                    var root = parsed.RootElement;
                    if (root.TryGetProperty("game", out var schemaGame) && schemaGame.TryGetProperty("availableGameStats", out var schemaStats))
                        definitions = schemaStats.TryGetProperty("achievements", out var schemaDefinitions) ? schemaDefinitions.GetArrayLength() : 0;
                    if (root.TryGetProperty("playerstats", out var player))
                    {
                        playerSuccess = player.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
                        playerListPresent = player.TryGetProperty("achievements", out var list) && list.ValueKind == JsonValueKind.Array;
                    }
                    if (root.TryGetProperty("response", out var content))
                    {
                        if (content.TryGetProperty("game_count", out var count)) libraryCount = count.GetInt32();
                        if (content.TryGetProperty("players", out var players) && players.GetArrayLength() > 0
                            && players[0].TryGetProperty("communityvisibilitystate", out var visibility)) profileVisibility = visibility.GetInt32();
                    }
                    if (root.TryGetProperty("playerstats", out var stats) && stats.TryGetProperty("error", out var error))
                    {
                        var message = error.GetString() ?? "";
                        statsFailure = message.Contains("private", StringComparison.OrdinalIgnoreCase) || message.Contains("not public", StringComparison.OrdinalIgnoreCase)
                            ? "PrivateProfile" : message.Contains("no stats", StringComparison.OrdinalIgnoreCase) ? "StatsUnavailable"
                            : message.Contains("SteamID", StringComparison.OrdinalIgnoreCase) ? "SteamIdRejected" : "UnclassifiedStatsFailure";
                    }
                }
                catch (JsonException) { }
                observations.Add(new { operation.Name, HttpStatus = (int)response.StatusCode, Json = json, KeyRejected = keyRejected,
                    LibraryCount = libraryCount, ProfileVisibility = profileVisibility, StatsFailure = statsFailure,
                    Definitions = definitions, PlayerSuccess = playerSuccess, PlayerListPresent = playerListPresent });
            }
            catch (Exception exception) { observations.Add(new { operation.Name, Failure = exception.GetType().Name }); }
        }
        var report = new { AtUtc = DateTimeOffset.UtcNow, Operations = observations };
        Directory.CreateDirectory("artifacts");
        await File.WriteAllTextAsync("artifacts/steam-access-validation.json", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }
}
