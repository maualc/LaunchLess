using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace LaunchLess.Desktop.Services;

public sealed record SteamFriendEntry(string SteamId, DateTimeOffset? FriendSinceUtc);

public sealed record SteamPlayerSummary(
    string SteamId,
    string PersonaName,
    string? AvatarUrl,
    string? ProfileUrl,
    int PersonaState,
    int Visibility,
    string? GameId,
    string? GameName,
    DateTimeOffset? LastLogOffUtc);

/// <summary>Steam refused the friend list: <see cref="PrivateList"/> when the list is not visible, otherwise the access itself.</summary>
public sealed class SteamFriendsAccessException(string message, bool privateList) : InvalidOperationException(message)
{
    public bool PrivateList { get; } = privateList;
}

// The friends of the connected Steam account. The web session reads them with its own access, which also shows a private list
// to its owner; the Web API key only sees a public list.
public sealed partial class SteamWebApiClient
{
    public const int PlayerSummaryBatchSize = 100;

    public async Task<IReadOnlyList<SteamFriendEntry>> GetFriendListAsync(string? accessToken, string? apiKey, string steamId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(apiKey))
            throw new SteamFriendsAccessException("Conecta Steam para ver tus amigos.", privateList: false);
        var credential = CredentialParameters(accessToken, apiKey);
        var parameters = new Dictionary<string, string>(credential) { ["steamid"] = steamId, ["relationship"] = "friend" };
        var (status, document) = await GetFriendJsonAsync(BuildUri("ISteamUser", "GetFriendList", 1, parameters), ct);
        using (document)
        {
            if (status == HttpStatusCode.OK && document is not null) return ParseFriendList(document);
        }
        // Steam's classic GetFriendList occasionally returns a transient 401 even for public lists;
        // confirm once before telling the user their friend list is private.
        if (string.IsNullOrWhiteSpace(accessToken) && status == HttpStatusCode.Unauthorized)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
            var (retryStatus, retryDocument) = await GetFriendJsonAsync(BuildUri("ISteamUser", "GetFriendList", 1, parameters), ct);
            using (retryDocument)
            {
                if (retryStatus == HttpStatusCode.OK && retryDocument is not null) return ParseFriendList(retryDocument);
                status = retryStatus;
            }
        }
        // The service interface answers the owner's own access where the classic one does not.
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            var serviceParameters = new Dictionary<string, string>(CredentialParameters(accessToken, null)) { ["steamid"] = steamId };
            var (serviceStatus, serviceDocument) = await GetFriendJsonAsync(BuildUri("IFriendsListService", "GetFriendsList", 1, serviceParameters), ct);
            using (serviceDocument)
            {
                if (serviceStatus == HttpStatusCode.OK && serviceDocument is not null) return ParseFriendsListService(serviceDocument);
                status = serviceStatus;
            }
        }
        if (status == HttpStatusCode.Unauthorized)
            throw string.IsNullOrWhiteSpace(accessToken)
                ? new SteamFriendsAccessException("Tu lista de amigos de Steam es privada. Hazla visible en la privacidad del perfil o conecta Steam con la sesión web.", privateList: true)
                : new SteamFriendsAccessException("Steam no permite leer la lista de amigos con esta sesión. Vuelve a conectar Steam.", privateList: false);
        if (status == HttpStatusCode.Forbidden)
            throw new SteamFriendsAccessException("Steam no permite leer la lista de amigos con esta conexión. Vuelve a conectar Steam.", privateList: false);
        if (status == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Steam limitó temporalmente las consultas.", null, HttpStatusCode.TooManyRequests);
        throw new HttpRequestException($"Steam respondió con el código HTTP {(int)status}.", null, status);
    }

    public async Task<IReadOnlyList<SteamPlayerSummary>> GetPlayerSummariesAsync(string? accessToken, string? apiKey, IReadOnlyCollection<string> steamIds, CancellationToken ct = default)
    {
        // the web session's access is refused by GetPlayerSummaries; the details Steam's own pages read take it
        if (!string.IsNullOrWhiteSpace(accessToken)) return await GetPlayerLinkDetailsAsync(accessToken, steamIds, ct);
        var summaries = new List<SteamPlayerSummary>();
        foreach (var batch in steamIds.Where(IsSteamId64).Distinct(StringComparer.Ordinal).Chunk(PlayerSummaryBatchSize))
        {
            var parameters = new Dictionary<string, string>(CredentialParameters(accessToken, apiKey)) { ["steamids"] = string.Join(',', batch) };
            var (status, document) = await GetFriendJsonAsync(BuildUri("ISteamUser", "GetPlayerSummaries", 2, parameters), ct);
            using (document)
            {
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new SteamFriendsAccessException("Steam no permite leer los perfiles de tus amigos con esta conexión.", privateList: false);
                if (status != HttpStatusCode.OK || document is null)
                    throw new HttpRequestException($"Steam respondió con el código HTTP {(int)status}.", null, status);
                summaries.AddRange(ParsePlayerSummaries(document));
            }
        }
        return summaries;
    }

    private async Task<IReadOnlyList<SteamPlayerSummary>> GetPlayerLinkDetailsAsync(string accessToken, IReadOnlyCollection<string> steamIds, CancellationToken ct)
    {
        var summaries = new List<SteamPlayerSummary>();
        foreach (var batch in steamIds.Where(IsSteamId64).Distinct(StringComparer.Ordinal).Chunk(PlayerSummaryBatchSize))
        {
            var parameters = new Dictionary<string, string>
            {
                ["access_token"] = accessToken, ["input_json"] = JsonSerializer.Serialize(new { steamids = batch })
            };
            var (status, document) = await GetFriendJsonAsync(BuildUri("IPlayerService", "GetPlayerLinkDetails", 1, parameters), ct);
            using (document)
            {
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new SteamFriendsAccessException("Steam no permite leer los perfiles de tus amigos con esta conexión.", privateList: false);
                if (status != HttpStatusCode.OK || document is null)
                    throw new HttpRequestException($"Steam respondió con el código HTTP {(int)status}.", null, status);
                summaries.AddRange(ParsePlayerLinkDetails(document));
            }
        }
        return summaries;
    }

    internal static IReadOnlyList<SteamPlayerSummary> ParsePlayerLinkDetails(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("response", out var response)
            || !response.TryGetProperty("accounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Steam no devolvió los perfiles de los amigos.");
        var summaries = new List<SteamPlayerSummary>();
        foreach (var account in accounts.EnumerateArray())
        {
            var open = account.TryGetProperty("public_data", out var publicData) && publicData.ValueKind == JsonValueKind.Object ? publicData : default;
            var own = account.TryGetProperty("private_data", out var privateData) && privateData.ValueKind == JsonValueKind.Object ? privateData : default;
            if (open.ValueKind != JsonValueKind.Object) continue;
            var id = ReadString(open, "steamid");
            if (!IsSteamId64(id)) continue;
            string? avatar = null;
            try
            {
                var digest = Convert.FromBase64String(ReadString(open, "sha_digest_avatar"));
                if (digest.Length == 20)
                    avatar = "https://avatars.steamstatic.com/" + (digest.All(value => value == 0)
                        ? "fef49e7fa7e1997310d705b2a6158ff8dc1cdfeb" : Convert.ToHexString(digest).ToLowerInvariant()) + "_full.jpg";
            }
            catch (FormatException) { }
            var vanity = ReadString(open, "profile_url");
            var profile = vanity.Length > 0 && vanity.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
                ? "https://steamcommunity.com/id/" + vanity + "/" : "https://steamcommunity.com/profiles/" + id + "/";
            var gameId = own.ValueKind == JsonValueKind.Object ? ReadString(own, "game_id") : "";
            var gameName = own.ValueKind == JsonValueKind.Object ? ReadString(own, "game_extra_info") : "";
            var lastSeen = own.ValueKind == JsonValueKind.Object ? Math.Max(ReadInt64(own, "last_seen_online"), ReadInt64(own, "last_logoff_time")) : 0;
            summaries.Add(new SteamPlayerSummary(id, ReadString(open, "persona_name"), avatar, profile,
                own.ValueKind == JsonValueKind.Object ? (int)ReadInt64(own, "persona_state") : 0,
                own.ValueKind == JsonValueKind.Object ? 3 : (int)ReadInt64(open, "visibility_state"),
                gameId is "" or "0" ? null : gameId, gameName.Length == 0 ? null : gameName,
                lastSeen > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastSeen) : null));
        }
        return summaries;
    }

    /// <summary>The store name of a Steam app (a friend's game named only by its id), or null.</summary>
    public async Task<string?> GetAppNameAsync(string appId, CancellationToken ct = default)
    {
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) return null;
        var uri = new Uri($"https://store.steampowered.com/api/appdetails?appids={id.ToString(CultureInfo.InvariantCulture)}&filters=basic&l={Uri.EscapeDataString(LocalizationService.SteamLanguage)}");
        var (status, document) = await GetFriendJsonAsync(uri, ct);
        using (document)
        {
            if (status != HttpStatusCode.OK || document is null) return null;
            return ParseAppName(document, appId);
        }
    }

    internal static string? ParseAppName(JsonDocument document, string appId) =>
        document.RootElement.TryGetProperty(appId, out var app) && app.ValueKind == JsonValueKind.Object
        && app.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
        && ReadString(data, "name") is { Length: > 0 } name ? name : null;

    internal async Task<int?> GetFriendPlaytimeAsync(string? accessToken, string? apiKey, string steamId, uint appId, CancellationToken ct)
    {
        if (!ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0) return null;
        var parameters = new Dictionary<string, string>(CredentialParameters(accessToken, apiKey))
        {
            ["input_json"] = JsonSerializer.Serialize(new
            {
                steamid = id,
                include_played_free_games = true,
                appids_filter = new[] { appId }
            })
        };
        var (status, document) = await GetFriendJsonAsync(BuildUri("IPlayerService", "GetOwnedGames", 1, parameters), ct);
        using (document)
            return status == HttpStatusCode.OK && document is not null ? ReadFriendPlaytime(document, appId) : null;
    }

    internal static int? ReadFriendPlaytime(JsonDocument document, uint appId)
    {
        if (!document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Array) return null;
        foreach (var game in games.EnumerateArray())
        {
            if (game.ValueKind == JsonValueKind.Object && game.TryGetProperty("appid", out var id)
                && id.ValueKind == JsonValueKind.Number && id.TryGetUInt32(out var value) && value == appId
                && game.TryGetProperty("playtime_forever", out var time) && time.ValueKind == JsonValueKind.Number
                && time.TryGetInt32(out var minutes) && minutes >= 0) return minutes;
        }
        return null;
    }

    internal async Task<IReadOnlyDictionary<uint, string>?> GetComparisonLibraryAsync(
        string? accessToken, string? apiKey, string steamId, bool ownLibrary, CancellationToken ct)
    {
        if (!IsSteamId64(steamId)) throw new InvalidOperationException("Invalid Steam ID for library comparison.");
        var parameters = CredentialParameters(accessToken, apiKey);
        parameters["input_json"] = JsonSerializer.Serialize(new
        {
            steamid = ulong.Parse(steamId, CultureInfo.InvariantCulture),
            include_appinfo = true,
            include_played_free_games = true
        });
        var (status, document) = await GetFriendJsonAsync(BuildUri("IPlayerService", "GetOwnedGames", 1, parameters), ct);
        using (document)
        {
            if (document is not null) return ParseComparisonLibrary(document);
            if (!ownLibrary && status == HttpStatusCode.Forbidden) return null;
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                throw new ProviderConnectionRequiredException(LocalizationService.TranslateKey("FriendsCompareLibraryReconnect"));
            throw new HttpRequestException($"Steam returned HTTP {(int)status} for the library comparison.", null, status);
        }
    }

    internal static IReadOnlyDictionary<uint, string>? ParseComparisonLibrary(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("response", out var response)
            || response.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam did not return a game library response.");

        if (!response.EnumerateObject().Any()) return null;
        var games = new Dictionary<uint, string>();
        var hasCount = response.TryGetProperty("game_count", out var count);
        if (!response.TryGetProperty("games", out var items))
        {
            if (hasCount && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var total) && total == 0)
                return games;
            throw new InvalidOperationException("Steam did not return a complete game library.");
        }
        if (items.ValueKind != JsonValueKind.Array || hasCount && (count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt32(out var declared) || declared != items.GetArrayLength()))
            throw new InvalidOperationException("Steam did not return a complete game library.");

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("appid", out var id)
                || id.ValueKind != JsonValueKind.Number || !id.TryGetUInt32(out var appId) || appId == 0)
                throw new InvalidOperationException("Steam returned incomplete game information.");
            games.TryAdd(appId, ReadString(item, "name").Trim());
        }
        return games;
    }

    /// <summary>How many achievements of a game a player has unlocked, out of how many; null when their profile hides them.</summary>
    public async Task<(int Unlocked, int Total)?> GetPlayerAchievementCountAsync(string? accessToken, string? apiKey, string steamId, uint appId, CancellationToken ct = default)
    {
        var parameters = new Dictionary<string, string>(CredentialParameters(accessToken, apiKey))
        {
            ["steamid"] = steamId, ["appid"] = appId.ToString(CultureInfo.InvariantCulture)
        };
        var (status, document) = await GetFriendJsonAsync(BuildUri("ISteamUserStats", "GetPlayerAchievements", 1, parameters), ct);
        using (document)
        {
            if (document is null)
            {
                if (status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) return null;
                throw new HttpRequestException($"Steam respondió con el código HTTP {(int)status}.", null, status);
            }
            return ParseAchievementCount(document);
        }
    }

    internal static (int Unlocked, int Total)? ParseAchievementCount(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("playerstats", out var stats) || stats.ValueKind != JsonValueKind.Object
            || !stats.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !stats.TryGetProperty("achievements", out var achievements) || achievements.ValueKind != JsonValueKind.Array) return null;
        var total = 0;
        var unlocked = 0;
        foreach (var achievement in achievements.EnumerateArray())
        {
            total++;
            if (ReadInt64(achievement, "achieved") == 1) unlocked++;
        }
        return total == 0 ? null : (unlocked, total);
    }

    internal static IReadOnlyList<SteamFriendEntry> ParseFriendList(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("friendslist", out var list) || list.ValueKind != JsonValueKind.Object)
        {
            // An account without friends answers an empty object.
            if (document.RootElement.ValueKind == JsonValueKind.Object && !document.RootElement.EnumerateObject().Any()) return [];
            throw new InvalidOperationException("Steam no devolvió una lista de amigos.");
        }
        if (!list.TryGetProperty("friends", out var friends) || friends.ValueKind != JsonValueKind.Array) return [];
        var entries = new List<SteamFriendEntry>();
        foreach (var friend in friends.EnumerateArray())
        {
            var id = ReadString(friend, "steamid");
            if (!IsSteamId64(id)) continue;
            if (friend.TryGetProperty("relationship", out var relationship) && relationship.ValueKind == JsonValueKind.String
                && !string.Equals(relationship.GetString(), "friend", StringComparison.OrdinalIgnoreCase)) continue;
            var since = ReadInt64(friend, "friend_since");
            entries.Add(new SteamFriendEntry(id, since > 0 ? DateTimeOffset.FromUnixTimeSeconds(since) : null));
        }
        return entries;
    }

    internal static IReadOnlyList<SteamFriendEntry> ParseFriendsListService(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam no devolvió una lista de amigos.");
        if (!response.TryGetProperty("friendslist", out var list) || list.ValueKind != JsonValueKind.Object
            || !list.TryGetProperty("friends", out var friends) || friends.ValueKind != JsonValueKind.Array) return [];
        var entries = new List<SteamFriendEntry>();
        foreach (var friend in friends.EnumerateArray())
        {
            var id = friend.TryGetProperty("ulfriendid", out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : ""
                : "";
            // 3 is a friend; requests and blocked users are left out
            if (!IsSteamId64(id) || ReadInt64(friend, "efriendrelationship") != 3) continue;
            entries.Add(new SteamFriendEntry(id, null));
        }
        return entries;
    }

    internal static IReadOnlyList<SteamPlayerSummary> ParsePlayerSummaries(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("response", out var response)
            || !response.TryGetProperty("players", out var players) || players.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Steam no devolvió los perfiles de los amigos.");
        var summaries = new List<SteamPlayerSummary>();
        foreach (var player in players.EnumerateArray())
        {
            var id = ReadString(player, "steamid");
            if (!IsSteamId64(id)) continue;
            var avatar = ReadString(player, "avatarfull");
            if (avatar.Length == 0) avatar = ReadString(player, "avatarmedium");
            var gameId = ReadString(player, "gameid");
            var gameName = ReadString(player, "gameextrainfo");
            var lastLogOff = ReadInt64(player, "lastlogoff");
            summaries.Add(new SteamPlayerSummary(id, ReadString(player, "personaname"), avatar.Length == 0 ? null : avatar,
                ReadString(player, "profileurl") is { Length: > 0 } profile ? profile : null,
                (int)ReadInt64(player, "personastate"), (int)ReadInt64(player, "communityvisibilitystate"),
                gameId.Length == 0 ? null : gameId, gameName.Length == 0 ? null : gameName,
                lastLogOff > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastLogOff) : null));
        }
        return summaries;
    }

    private static Dictionary<string, string> CredentialParameters(string? accessToken, string? apiKey) =>
        !string.IsNullOrWhiteSpace(accessToken)
            ? new Dictionary<string, string> { ["access_token"] = accessToken }
            : new Dictionary<string, string> { ["key"] = apiKey ?? "" };

    private async Task<(HttpStatusCode Status, JsonDocument? Document)> GetFriendJsonAsync(Uri uri, CancellationToken ct)
    {
        using var response = await GetResponseWithRetryAsync(uri, ct);
        if (response.IsSuccessStatusCode && response.Headers.TryGetValues("X-eresult", out var results)
            && results.FirstOrDefault() is { } result && result != "1")
            return (result is "5" or "15" or "63" or "65" ? HttpStatusCode.Unauthorized
                : result == "84" ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable, null);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024) return (HttpStatusCode.ServiceUnavailable, null);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try { return (HttpStatusCode.OK, await JsonDocument.ParseAsync(stream, cancellationToken: ct)); }
        catch (JsonException) { return (HttpStatusCode.ServiceUnavailable, null); }
    }

    private static bool IsSteamId64(string? value) =>
        value is { Length: 17 } && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;
}
