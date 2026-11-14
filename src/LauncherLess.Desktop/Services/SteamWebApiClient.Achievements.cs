using LauncherLess.Desktop.Models.Achievements;
using System.Globalization;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed partial class SteamWebApiClient
{
    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(string apiKey, string steamId, uint appId, CancellationToken ct = default)
    {
        var locale = LocalizationService.CurrentCode;
        var language = LocalizationService.SteamLanguage;
        var schemaUri = BuildUri("ISteamUserStats", "GetSchemaForGame", 2, new Dictionary<string, string>
        {
            ["key"] = apiKey, ["appid"] = appId.ToString(CultureInfo.InvariantCulture), ["l"] = language
        });
        var playerUri = BuildUri("ISteamUserStats", "GetPlayerAchievements", 1, new Dictionary<string, string>
        {
            ["key"] = apiKey, ["steamid"] = steamId, ["appid"] = appId.ToString(CultureInfo.InvariantCulture), ["l"] = language
        });
        using var schema = await GetJsonAsync(schemaUri, ct);
        if (!schema.RootElement.TryGetProperty("game", out var game) || game.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam devolvió una respuesta de catálogo de logros incompatible.");

        var definitions = new List<AchievementDefinition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var definitionsJson = default(JsonElement);
        var hasStats = game.TryGetProperty("availableGameStats", out var stats)
            && stats.ValueKind == JsonValueKind.Object;
        var hasDefinitionArray = hasStats
            && stats.TryGetProperty("achievements", out definitionsJson)
            && definitionsJson.ValueKind == JsonValueKind.Array;
        if (hasDefinitionArray)
        {
            foreach (var item in definitionsJson.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Steam devolvió una definición de logro incompatible.");
                var id = ReadString(item, "name");
                if (id.Length == 0 || !names.Add(id)) throw new InvalidOperationException("Steam devolvió identificadores de logro vacíos o repetidos.");
                var isSecret = ReadInt64(item, "hidden") == 1;
                var display = ReadString(item, "displayName");
                var description = ReadString(item, "description");
                definitions.Add(new AchievementDefinition(id, null,
                    isSecret ? "Logro secreto" : display, display,
                    isSecret ? "Desbloquea este logro para revelar su descripción." : description,
                    description, PublicIcon(item, "icongray"), PublicIcon(item, "icon"), isSecret, true));
            }
        }

        var catalogComplete = hasDefinitionArray || hasStats && !stats.TryGetProperty("achievements", out _);
        var catalogStatus = hasDefinitionArray ? (definitions.Count == 0 ? "Unsupported" : "Supported") : "Unsupported";
        var catalog = new AchievementCatalogSnapshot("Steam", appId.ToString(CultureInfo.InvariantCulture), locale,
            definitions, catalogComplete, DateTimeOffset.UtcNow, catalogStatus);

        if (catalogComplete && definitions.Count == 0)
            return new AchievementSyncSnapshot(catalog,
                new AchievementProgressSnapshot("Steam", appId.ToString(CultureInfo.InvariantCulture), new("Steam", steamId, steamId),
                    [], [], false, "Unsupported", DateTimeOffset.UtcNow));

        using var player = await GetJsonAsync(playerUri, ct, allowUnavailablePlayerStats: true);

        if (!player.RootElement.TryGetProperty("playerstats", out var playerStats) || playerStats.ValueKind != JsonValueKind.Object
            || !playerStats.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
        {
            var error = player.RootElement.TryGetProperty("playerstats", out var unavailableStats)
                && unavailableStats.ValueKind == JsonValueKind.Object ? ReadString(unavailableStats, "error") : "";
            var privateProfile = error.Contains("not public", StringComparison.OrdinalIgnoreCase)
                || error.Contains("private", StringComparison.OrdinalIgnoreCase);
            return new AchievementSyncSnapshot(catalog,
                new AchievementProgressSnapshot("Steam", appId.ToString(CultureInfo.InvariantCulture),
                    new("Steam", steamId, steamId), [], [], false, privateProfile ? "Private" : catalogStatus == "Unsupported" ? "Unsupported" : "PrivateOrUnavailable", DateTimeOffset.UtcNow));
        }
        var returnedId = ReadString(playerStats, "steamID");
        if (returnedId.Length > 0 && !string.Equals(returnedId, steamId, StringComparison.Ordinal))
            throw new InvalidOperationException("Steam devolvió el progreso de otro perfil.");
        if (!playerStats.TryGetProperty("achievements", out var playerItems) || playerItems.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Steam omitió la lista de progreso. Se conservan los logros guardados.");

        var playerStates = new Dictionary<string, AchievementPlayerState>(StringComparer.Ordinal);
        foreach (var item in playerItems.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Steam devolvió un estado de logro incompatible.");
            var id = ReadString(item, "apiname");
            if (id.Length == 0 || !playerStates.TryAdd(id, new AchievementPlayerState(id, null,
                    ReadInt64(item, "achieved") == 1 ? AchievementState.Unlocked : AchievementState.Locked,
                    null, null, ReadUnlockDate(item))))
                throw new InvalidOperationException("Steam devolvió estados de logro repetidos o sin identidad.");
        }

        var progressComplete = catalogComplete && definitions.Count > 0 && definitions.All(definition => playerStates.ContainsKey(definition.ExternalId));
        var states = progressComplete ? definitions.Select(definition => playerStates[definition.ExternalId]).ToArray() : [];
        var snapshot = new AchievementSyncSnapshot(catalog,
            new AchievementProgressSnapshot("Steam", appId.ToString(CultureInfo.InvariantCulture), new("Steam", steamId, steamId),
                states, [], progressComplete, progressComplete ? "Current" : catalogStatus == "Unsupported" ? "Unsupported" : "Partial", DateTimeOffset.UtcNow));
        return await Achievements.SteamAchievementRarity.EnrichAsync(snapshot, appId, ct, _httpClient);
    }

    private static string? PublicIcon(JsonElement item, string name)
    {
        var value = ReadString(item, name);
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? value : null;
    }

    private static DateTimeOffset? ReadUnlockDate(JsonElement achievement)
    {
        var seconds = ReadInt64(achievement, "unlocktime");
        if (seconds <= 0) return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
