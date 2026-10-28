using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed partial class SteamWebApiClient(HttpClient? httpClient = null) : IDisposable
{
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private readonly bool _ownsClient = httpClient is null;

    public async Task<IReadOnlyList<SteamOwnedGame>> GetOwnedGamesAsync(
        string apiKey,
        string steamId,
        CancellationToken cancellationToken = default)
    {
        var input = JsonSerializer.Serialize(new
        {
            steamid = ulong.Parse(steamId, CultureInfo.InvariantCulture),
            include_appinfo = true,
            include_played_free_games = true
        });
        var uri = BuildUri("IPlayerService", "GetOwnedGames", 1, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["input_json"] = input
        });
        using var document = await GetJsonAsync(uri, cancellationToken);
        if (!document.RootElement.TryGetProperty("response", out var response))
        {
            throw new InvalidOperationException("Steam no devolvió una biblioteca. Comprueba que el perfil permite ver los detalles de los juegos y que la clave API es correcta.");
        }

        if (!response.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<SteamOwnedGame>();
        foreach (var item in games.EnumerateArray())
        {
            var appId = ReadUInt32(item, "appid");
            var name = ReadString(item, "name");
            if (appId == 0 || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var lastPlayedSeconds = ReadInt64(item, "rtime_last_played");
            var iconHash = ReadString(item, "img_icon_url");
            DateTimeOffset? lastPlayed = lastPlayedSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(lastPlayedSeconds)
                : null;
            result.Add(new SteamOwnedGame(
                appId,
                name,
                Math.Max(0, ReadInt64(item, "playtime_forever")) * 60,
                lastPlayed,
                string.IsNullOrWhiteSpace(iconHash)
                    ? null
                    : $"https://media.steampowered.com/steamcommunity/public/images/apps/{appId}/{Uri.EscapeDataString(iconHash)}.jpg"));
        }

        return result;
    }

    public async Task<IReadOnlyList<SteamAchievementDefinition>> GetAchievementsAsync(
        string apiKey,
        string steamId,
        uint appId,
        CancellationToken cancellationToken = default)
    {
        var schemaUri = BuildUri("ISteamUserStats", "GetSchemaForGame", 2, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture),
            ["l"] = "spanish"
        });
        var playerUri = BuildUri("ISteamUserStats", "GetPlayerAchievements", 1, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["steamid"] = steamId,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture),
            ["l"] = "spanish"
        });

        using var schemaDocument = await GetJsonAsync(schemaUri, cancellationToken);
        using var playerDocument = await GetJsonAsync(playerUri, cancellationToken);
        if (!schemaDocument.RootElement.TryGetProperty("game", out var game)
            || !game.TryGetProperty("availableGameStats", out var stats)
            || !stats.TryGetProperty("achievements", out var definitions)
            || definitions.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        if (!playerDocument.RootElement.TryGetProperty("playerstats", out var playerStats)
            || !playerStats.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True)
        {
            throw new InvalidOperationException("Steam no ha publicado los logros de este juego para el perfil indicado. Comprueba su privacidad y que el juego tenga logros compatibles.");
        }

        var unlocked = new Dictionary<string, (bool IsUnlocked, DateTimeOffset? UnlockedAt)>(StringComparer.Ordinal);
        if (playerStats.TryGetProperty("achievements", out var playerAchievements)
            && playerAchievements.ValueKind == JsonValueKind.Array)
        {
            foreach (var achievement in playerAchievements.EnumerateArray())
            {
                var apiName = ReadString(achievement, "apiname");
                if (apiName.Length == 0)
                {
                    continue;
                }

                var isUnlocked = ReadInt64(achievement, "achieved") == 1;
                var unlockedAt = ReadInt64(achievement, "unlocktime");
                unlocked[apiName] = (isUnlocked, isUnlocked && unlockedAt > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(unlockedAt)
                    : null);
            }
        }

        return definitions.EnumerateArray()
            .Select(definition =>
            {
                var apiName = ReadString(definition, "name");
                var isSecret = ReadInt64(definition, "hidden") == 1;
                var hasPlayerState = unlocked.TryGetValue(apiName, out var playerState);
                var isUnlocked = hasPlayerState && playerState.IsUnlocked;
                var unlockedAt = hasPlayerState ? playerState.UnlockedAt : null;
                var visibleName = isSecret && !isUnlocked
                    ? "Logro secreto"
                    : ReadString(definition, "displayName");
                var description = isSecret && !isUnlocked
                    ? "Desbloquea este logro para revelar su descripción."
                    : ReadString(definition, "description");
                var icon = ReadString(definition, isUnlocked ? "icon" : "icongray");

                return new SteamAchievementDefinition(
                    apiName,
                    visibleName.Length == 0 ? "Logro" : visibleName,
                    description,
                    string.IsNullOrWhiteSpace(icon) ? null : icon,
                    isUnlocked,
                    unlockedAt,
                    isSecret);
            })
            .ToArray();
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken cancellationToken, bool allowUnavailablePlayerStats = false)
    {
        using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Steam uses 400/403 for unavailable per-game statistics as well as access failures.
            // Accept only the documented playerstats failure shape, never an HTML key rejection.
            if (allowUnavailablePlayerStats && response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Forbidden)
            {
                try
                {
                    await using var errorStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    var unavailable = await JsonDocument.ParseAsync(errorStream, cancellationToken: cancellationToken);
                    if (unavailable.RootElement.ValueKind == JsonValueKind.Object
                        && unavailable.RootElement.TryGetProperty("playerstats", out var stats)
                        && stats.ValueKind == JsonValueKind.Object
                        && stats.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
                        return unavailable;
                    unavailable.Dispose();
                }
                catch (JsonException) { }
            }
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                throw new InvalidOperationException("Steam rechazó el acceso (HTTP 403). Revisa la clave Web API y los permisos del perfil desde Conexiones antes de volver a sincronizar.");
            throw new InvalidOperationException($"Steam respondió con el código HTTP {(int)response.StatusCode}. Vuelve a intentarlo más tarde.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        try
        {
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Steam devolvió una respuesta que LauncherLess no pudo interpretar.");
        }
    }

    private static Uri BuildUri(string service, string method, int version, IReadOnlyDictionary<string, string> parameters)
    {
        var query = string.Join("&", parameters.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return new Uri($"https://api.steampowered.com/{service}/{method}/v{version}/?{query}");
    }

    private static string ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long ReadInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result)
            ? result
            : 0;

    private static uint ReadUInt32(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetUInt32(out var result)
            ? result
            : 0;

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
