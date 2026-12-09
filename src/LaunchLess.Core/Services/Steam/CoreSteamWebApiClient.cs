using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Steam;

public sealed record CoreSteamFriendEntry(string SteamId, DateTimeOffset? FriendSinceUtc);

public sealed record CoreSteamPlayerSummary(
    string SteamId,
    string PersonaName,
    string? AvatarUrl,
    string? ProfileUrl,
    int PersonaState,
    int Visibility,
    string? GameId,
    string? GameName,
    DateTimeOffset? LastLogOffUtc);

public sealed record CoreSteamFamilyGroupInfo(bool IsMember, ulong FamilyGroupId);

public sealed record CoreSteamParentalSettings(
    bool IsEnabled,
    bool AllowByDefault,
    IReadOnlyDictionary<uint, bool> AppPermissions)
{
    public bool IsAppAllowed(uint appId) =>
        !IsEnabled || AppPermissions.GetValueOrDefault(appId, AllowByDefault);
}

public sealed record CoreSteamScreenshot(int Id, string ThumbnailUrl, string FullUrl);

public sealed record CoreSteamStoreAppDetails(
    uint AppId,
    string Name,
    string Type,
    string? DescriptionHtml,
    string DescriptionPlainText,
    string? ShortDescription,
    string? ReleaseDate,
    IReadOnlyList<string> Genres,
    IReadOnlyList<string> Developers,
    IReadOnlyList<string> Publishers,
    IReadOnlyList<CoreSteamScreenshot> Screenshots,
    int? MetacriticScore,
    ControllerSupport ControllerSupport,
    string Locale,
    string? HeaderImageUrl)
{
    public SteamStoreMetadata ToSteamStoreMetadata()
    {
        var fields = new Dictionary<GameMetadataField, string?>();
        if (!string.IsNullOrWhiteSpace(DescriptionPlainText))
            fields[GameMetadataField.Description] = DescriptionPlainText;
        if (!string.IsNullOrWhiteSpace(ReleaseDate))
            fields[GameMetadataField.ReleaseDate] = ReleaseDate;
        if (Genres.Count > 0)
            fields[GameMetadataField.Genres] = string.Join(Environment.NewLine, Genres);
        if (Developers.Count > 0)
            fields[GameMetadataField.Developers] = string.Join(Environment.NewLine, Developers);
        if (Publishers.Count > 0)
            fields[GameMetadataField.Publishers] = string.Join(Environment.NewLine, Publishers);
        if (MetacriticScore is >= 0 and <= 100)
            fields[GameMetadataField.ProviderRating] = MetacriticScore.Value.ToString(CultureInfo.InvariantCulture);

        return new SteamStoreMetadata(AppId, fields, ControllerSupport, Locale, DescriptionHtml);
    }
}

public sealed record CoreSteamSchemaAchievement(
    string ApiName,
    string DisplayName,
    string Description,
    bool IsSecret,
    string? IconUrl,
    string? IconGrayUrl);

public sealed record CoreSteamPlayerAchievementState(
    string ApiName,
    bool IsUnlocked,
    DateTimeOffset? UnlockedAtUtc);

public sealed record CoreSteamPlayerAchievementsResult(
    bool Success,
    bool IsPrivateProfile,
    string? Error,
    IReadOnlyList<CoreSteamPlayerAchievementState> Achievements);

/// <summary>
/// Cross-platform Steam Web API and Steam Store API client supporting owned library, playtime,
/// Family Sharing, Parental Controls, player summaries, achievements, rarity, friends, and store details.
/// </summary>
public sealed class CoreSteamWebApiClient : IDisposable
{
    public const int PlayerSummaryBatchSize = 100;
    public const int FriendPlaytimeBatchSize = 50;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly SteamStoreAppSearchService _storeAppSearch;

    public CoreSteamWebApiClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _ownsClient = httpClient is null;
        _storeAppSearch = new SteamStoreAppSearchService(httpClient);
    }

    // ---- Library, Family Sharing & Parental Controls ----

    public async Task<IReadOnlyList<SteamOwnedGame>> GetOwnedGamesAsync(
        string apiKey,
        string steamId,
        CancellationToken ct = default)
    {
        CoreSteamIntegrationService.ValidateCredentials(apiKey, steamId);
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
        using var document = await GetJsonAsync(uri, ct).ConfigureAwait(false);
        return ParseOwnedGames(document, requireCompleteResponse: true);
    }

    public async Task<IReadOnlyList<SteamOwnedGame>> GetOwnedGamesWithAccessTokenAsync(
        string accessToken,
        string steamId,
        CancellationToken ct = default)
    {
        ValidateSteamIdAndAccessToken(accessToken, steamId);
        var input = JsonSerializer.Serialize(new
        {
            steamid = ulong.Parse(steamId, CultureInfo.InvariantCulture),
            include_appinfo = true,
            include_played_free_games = true
        });
        var uri = BuildUri("IPlayerService", "GetOwnedGames", 1, new Dictionary<string, string>
        {
            ["access_token"] = accessToken,
            ["input_json"] = input
        });
        using var document = await GetJsonAsync(uri, ct, webSession: true).ConfigureAwait(false);
        var owned = ParseOwnedGames(document, requireCompleteResponse: true);
        var merged = await IncludeFamilyGamesAsync(owned, accessToken, steamId, ct).ConfigureAwait(false);
        var parental = await GetParentalSettingsAsync(accessToken, steamId, ct).ConfigureAwait(false);
        return parental.IsEnabled
            ? merged.Where(game => parental.IsAppAllowed(game.AppId)).ToArray()
            : merged;
    }

    public async Task<CoreSteamFamilyGroupInfo> GetFamilyGroupForUserAsync(
        string accessToken,
        string steamId,
        CancellationToken ct = default)
    {
        ValidateSteamIdAndAccessToken(accessToken, steamId);
        using var membership = await GetJsonAsync(
            BuildUri("IFamilyGroupsService", "GetFamilyGroupForUser", 1, new Dictionary<string, string>
            {
                ["access_token"] = accessToken,
                ["steamid"] = steamId
            }),
            ct,
            webSession: true).ConfigureAwait(false);

        var member = RequireFamilyResponse(membership);
        if (member.TryGetProperty("is_not_member_of_any_group", out var absent) && absent.ValueKind == JsonValueKind.True)
            return new CoreSteamFamilyGroupInfo(IsMember: false, FamilyGroupId: 0);

        if (!member.TryGetProperty("family_groupid", out var group)
            || !ulong.TryParse(group.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var groupId)
            || groupId == 0)
        {
            throw IncompleteFamilyLibrary();
        }

        return new CoreSteamFamilyGroupInfo(IsMember: true, FamilyGroupId: groupId);
    }

    public async Task<IReadOnlyList<SteamOwnedGame>> GetSharedLibraryAppsAsync(
        string accessToken,
        ulong familyGroupId,
        string steamId,
        CancellationToken ct = default)
    {
        ValidateSteamIdAndAccessToken(accessToken, steamId);
        if (familyGroupId == 0)
            return [];

        using var library = await GetJsonAsync(
            BuildUri("IFamilyGroupsService", "GetSharedLibraryApps", 1, new Dictionary<string, string>
            {
                ["access_token"] = accessToken,
                ["family_groupid"] = familyGroupId.ToString(CultureInfo.InvariantCulture),
                ["steamid"] = steamId,
                ["include_own"] = "true",
                ["include_excluded"] = "false",
                ["include_non_games"] = "false",
                ["language"] = LocalizationService.SteamLanguage
            }),
            ct,
            webSession: true).ConfigureAwait(false);

        var response = RequireFamilyResponse(library);
        if (!response.TryGetProperty("apps", out var apps))
            return [];
        if (apps.ValueKind != JsonValueKind.Array)
            throw IncompleteFamilyLibrary();

        var result = new List<SteamOwnedGame>();
        foreach (var app in apps.EnumerateArray())
        {
            if (app.ValueKind != JsonValueKind.Object)
                throw IncompleteFamilyLibrary();
            if (app.TryGetProperty("exclude_reason", out var reason)
                && (reason.ValueKind != JsonValueKind.Number || !reason.TryGetInt32(out var exclusion) || exclusion != 0))
            {
                continue;
            }

            var appId = ReadUInt32(app, "appid");
            var name = ReadString(app, "name");
            if (appId == 0 || string.IsNullOrWhiteSpace(name))
                throw IncompleteFamilyLibrary();

            var seconds = (long)ReadUInt32(app, "rt_playtime") * 60;
            var lastPlayed = ReadUInt32(app, "rt_last_played");
            var icon = ReadString(app, "img_icon_hash");
            var owners = app.TryGetProperty("owner_steamids", out var ownerIds) && ownerIds.ValueKind == JsonValueKind.Array
                ? ownerIds.EnumerateArray()
                    .Select(owner => owner.ToString())
                    .Where(CoreSteamCredentialStore.IsValidSteamId64)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
                : [];

            result.Add(new SteamOwnedGame(
                appId,
                name,
                seconds,
                lastPlayed == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(lastPlayed),
                icon.Length == 0 ? null : $"https://media.steampowered.com/steamcommunity/public/images/apps/{appId}/{Uri.EscapeDataString(icon)}.jpg",
                IsFamilyShared: !owners.Contains(steamId, StringComparer.Ordinal),
                OwnerSteamIds: owners));
        }

        return result;
    }

    public async Task<CoreSteamParentalSettings> GetParentalSettingsAsync(
        string accessToken,
        string steamId,
        CancellationToken ct = default)
    {
        ValidateSteamIdAndAccessToken(accessToken, steamId);
        using var document = await GetJsonAsync(
            BuildUri("IParentalService", "GetParentalSettings", 1, new Dictionary<string, string>
            {
                ["access_token"] = accessToken,
                ["steamid"] = steamId
            }),
            ct,
            webSession: true).ConfigureAwait(false);

        var response = RequireFamilyResponse(document);
        if (!response.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            throw IncompleteFamilyLibrary();

        if (!settings.TryGetProperty("is_enabled", out var enabled) || enabled.ValueKind == JsonValueKind.False)
            return new CoreSteamParentalSettings(false, true, new Dictionary<uint, bool>());
        if (enabled.ValueKind != JsonValueKind.True)
            throw IncompleteFamilyLibrary();

        var allowByDefault = ReadUInt32(settings, "applist_base_id") != 1;
        var permissions = new Dictionary<uint, bool>();
        foreach (var field in new[] { "applist_base", "applist_custom" })
        {
            if (!settings.TryGetProperty(field, out var apps))
                continue;
            if (apps.ValueKind != JsonValueKind.Array)
                throw IncompleteFamilyLibrary();

            foreach (var app in apps.EnumerateArray())
            {
                var id = ReadUInt32(app, "appid");
                if (id == 0)
                    throw IncompleteFamilyLibrary();
                if (app.TryGetProperty("is_allowed", out var allowed) && allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw IncompleteFamilyLibrary();
                permissions[id] = allowed.ValueKind == JsonValueKind.True;
            }
        }

        return new CoreSteamParentalSettings(true, allowByDefault, permissions);
    }

    private async Task<IReadOnlyList<SteamOwnedGame>> IncludeFamilyGamesAsync(
        IReadOnlyList<SteamOwnedGame> owned,
        string accessToken,
        string steamId,
        CancellationToken ct)
    {
        var group = await GetFamilyGroupForUserAsync(accessToken, steamId, ct).ConfigureAwait(false);
        if (!group.IsMember || group.FamilyGroupId == 0)
            return owned;

        var shared = await GetSharedLibraryAppsAsync(accessToken, group.FamilyGroupId, steamId, ct).ConfigureAwait(false);
        if (shared.Count == 0)
            return owned;

        var merged = owned.ToDictionary(game => game.AppId);
        foreach (var game in shared)
        {
            // GetOwnedGames remains authoritative for personally owned games and playtime.
            merged.TryAdd(game.AppId, game);
        }

        return merged.Values.ToArray();
    }

    // ---- Achievements & Global Rarity ----

    public async Task<(IReadOnlyList<CoreSteamSchemaAchievement> Achievements, bool CatalogComplete)> GetSchemaForGameAsync(
        string apiKey,
        uint appId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Steam Web API key is required.", nameof(apiKey));
        if (appId == 0)
            throw new ArgumentOutOfRangeException(nameof(appId));

        var schemaUri = BuildUri("ISteamUserStats", "GetSchemaForGame", 2, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture),
            ["l"] = LocalizationService.SteamLanguage
        });

        using var schema = await GetJsonAsync(schemaUri, ct).ConfigureAwait(false);
        if (!schema.RootElement.TryGetProperty("game", out var game) || game.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam returned an incompatible achievement schema response.");

        var hasStats = game.TryGetProperty("availableGameStats", out var stats) && stats.ValueKind == JsonValueKind.Object;
        JsonElement definitionsJson = default;
        var hasDefinitions = hasStats
            && stats.TryGetProperty("achievements", out definitionsJson)
            && definitionsJson.ValueKind == JsonValueKind.Array;

        var definitions = new List<CoreSteamSchemaAchievement>();
        if (hasDefinitions)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in definitionsJson.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Steam returned an incompatible achievement definition.");
                var id = ReadString(item, "name");
                if (id.Length == 0 || !seen.Add(id))
                    throw new InvalidOperationException("Steam returned empty or duplicate achievement identifiers.");

                definitions.Add(new CoreSteamSchemaAchievement(
                    id,
                    ReadString(item, "displayName"),
                    ReadString(item, "description"),
                    ReadInt64(item, "hidden") == 1,
                    PublicIcon(item, "icon"),
                    PublicIcon(item, "icongray")));
            }
        }

        var complete = hasDefinitions || (hasStats && !stats.TryGetProperty("achievements", out _));
        return (definitions, complete);
    }

    public async Task<CoreSteamPlayerAchievementsResult> GetPlayerAchievementsAsync(
        string apiKey,
        string steamId,
        uint appId,
        CancellationToken ct = default)
    {
        CoreSteamIntegrationService.ValidateCredentials(apiKey, steamId);
        if (appId == 0)
            throw new ArgumentOutOfRangeException(nameof(appId));

        var playerUri = BuildUri("ISteamUserStats", "GetPlayerAchievements", 1, new Dictionary<string, string>
        {
            ["key"] = apiKey,
            ["steamid"] = steamId,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture),
            ["l"] = LocalizationService.SteamLanguage
        });

        using var player = await GetJsonAsync(playerUri, ct, allowUnavailablePlayerStats: true).ConfigureAwait(false);
        if (!player.RootElement.TryGetProperty("playerstats", out var playerStats)
            || playerStats.ValueKind != JsonValueKind.Object
            || !playerStats.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True)
        {
            var error = player.RootElement.TryGetProperty("playerstats", out var unavailableStats)
                && unavailableStats.ValueKind == JsonValueKind.Object
                ? ReadString(unavailableStats, "error")
                : string.Empty;
            var isPrivate = error.Contains("not public", StringComparison.OrdinalIgnoreCase)
                || error.Contains("private", StringComparison.OrdinalIgnoreCase);
            return new CoreSteamPlayerAchievementsResult(false, isPrivate, error, []);
        }

        var returnedId = ReadString(playerStats, "steamID");
        if (returnedId.Length > 0 && !string.Equals(returnedId, steamId, StringComparison.Ordinal))
            throw new InvalidOperationException("Steam returned achievement progress for a different profile.");

        if (!playerStats.TryGetProperty("achievements", out var playerItems) || playerItems.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Steam omitted the achievement progress list. Saved achievements are kept.");

        var states = new List<CoreSteamPlayerAchievementState>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in playerItems.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Steam returned an incompatible achievement state.");
            var id = ReadString(item, "apiname");
            if (id.Length == 0 || !seen.Add(id))
                throw new InvalidOperationException("Steam returned duplicate or unnamed achievement states.");

            var unlocked = ReadInt64(item, "achieved") == 1;
            states.Add(new CoreSteamPlayerAchievementState(id, unlocked, unlocked ? ReadUnlockDate(item) : null));
        }

        return new CoreSteamPlayerAchievementsResult(true, false, null, states);
    }

    public Task<IReadOnlyDictionary<string, double>> GetGlobalAchievementPercentagesForAppAsync(
        uint appId,
        CancellationToken ct = default) =>
        CoreSteamAchievementRarity.GetGlobalPercentagesAsync(appId, ct, _httpClient);

    public async Task<AchievementSyncSnapshot> GetAchievementSnapshotAsync(
        string apiKey,
        string steamId,
        uint appId,
        CancellationToken ct = default)
    {
        var locale = LocalizationService.CurrentCode;
        var (schemaItems, catalogComplete) = await GetSchemaForGameAsync(apiKey, appId, ct).ConfigureAwait(false);
        var definitions = schemaItems.Select(item => new AchievementDefinition(
            item.ApiName,
            null,
            item.IsSecret ? "Logro secreto" : item.DisplayName,
            item.DisplayName,
            item.IsSecret ? "Desbloquea este logro para revelar su descripción." : item.Description,
            item.Description,
            item.IconGrayUrl,
            item.IconUrl,
            item.IsSecret,
            true)).ToArray();

        var scope = appId.ToString(CultureInfo.InvariantCulture);
        var catalogStatus = definitions.Length > 0 ? "Supported" : "Unsupported";
        var catalog = new AchievementCatalogSnapshot("Steam", scope, locale, definitions, catalogComplete, DateTimeOffset.UtcNow, catalogStatus);

        if (catalogComplete && definitions.Length == 0)
        {
            return new AchievementSyncSnapshot(
                catalog,
                new AchievementProgressSnapshot("Steam", scope, new("Steam", steamId, steamId), [], [], false, "Unsupported", DateTimeOffset.UtcNow));
        }

        var playerResult = await GetPlayerAchievementsAsync(apiKey, steamId, appId, ct).ConfigureAwait(false);
        if (!playerResult.Success)
        {
            var status = playerResult.IsPrivateProfile
                ? "Private"
                : catalogStatus == "Unsupported" ? "Unsupported" : "PrivateOrUnavailable";
            return new AchievementSyncSnapshot(
                catalog,
                new AchievementProgressSnapshot("Steam", scope, new("Steam", steamId, steamId), [], [], false, status, DateTimeOffset.UtcNow));
        }

        var stateMap = playerResult.Achievements.ToDictionary(
            a => a.ApiName,
            a => new AchievementPlayerState(
                a.ApiName,
                null,
                a.IsUnlocked ? AchievementState.Unlocked : AchievementState.Locked,
                null,
                null,
                a.UnlockedAtUtc),
            StringComparer.Ordinal);

        var progressComplete = catalogComplete && definitions.Length > 0 && definitions.All(d => stateMap.ContainsKey(d.ExternalId));
        var states = progressComplete ? definitions.Select(d => stateMap[d.ExternalId]).ToArray() : [];
        var snapshot = new AchievementSyncSnapshot(
            catalog,
            new AchievementProgressSnapshot(
                "Steam",
                scope,
                new("Steam", steamId, steamId),
                states,
                [],
                progressComplete,
                progressComplete ? "Current" : catalogStatus == "Unsupported" ? "Unsupported" : "Partial",
                DateTimeOffset.UtcNow));

        return await CoreSteamAchievementRarity.EnrichAsync(snapshot, appId, ct, _httpClient).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SteamAchievementDefinition>> GetAchievementsAsync(
        string apiKey,
        string steamId,
        uint appId,
        CancellationToken ct = default)
    {
        var (schemaItems, _) = await GetSchemaForGameAsync(apiKey, appId, ct).ConfigureAwait(false);
        if (schemaItems.Count == 0)
            return [];

        var playerResult = await GetPlayerAchievementsAsync(apiKey, steamId, appId, ct).ConfigureAwait(false);
        if (!playerResult.Success)
            throw new InvalidOperationException("Steam has not published achievements for this game on the selected profile.");

        var unlocked = playerResult.Achievements.ToDictionary(a => a.ApiName, StringComparer.Ordinal);
        return schemaItems.Select(item =>
        {
            var hasState = unlocked.TryGetValue(item.ApiName, out var state);
            var isUnlocked = hasState && state!.IsUnlocked;
            var unlockedAt = hasState ? state!.UnlockedAtUtc : null;
            var visibleName = item.IsSecret && !isUnlocked ? "Logro secreto" : item.DisplayName;
            var description = item.IsSecret && !isUnlocked ? "Desbloquea este logro para revelar su descripción." : item.Description;
            var icon = isUnlocked ? item.IconUrl : item.IconGrayUrl;

            return new SteamAchievementDefinition(
                item.ApiName,
                string.IsNullOrWhiteSpace(visibleName) ? "Logro" : visibleName,
                description,
                icon,
                isUnlocked,
                unlockedAt,
                item.IsSecret);
        }).ToArray();
    }

    public async Task<(int Unlocked, int Total)?> GetPlayerAchievementCountAsync(
        string? accessToken,
        string? apiKey,
        string steamId,
        uint appId,
        CancellationToken ct = default)
    {
        var parameters = new Dictionary<string, string>(CredentialParameters(accessToken, apiKey))
        {
            ["steamid"] = steamId,
            ["appid"] = appId.ToString(CultureInfo.InvariantCulture)
        };
        var (status, document) = await GetFriendJsonAsync(BuildUri("ISteamUserStats", "GetPlayerAchievements", 1, parameters), ct).ConfigureAwait(false);
        using (document)
        {
            if (document is null)
            {
                if (status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
                    return null;
                throw new HttpRequestException($"Steam responded with HTTP {(int)status}.", null, status);
            }
            return ParseAchievementCount(document);
        }
    }

    // ---- Friends & Player Summaries ----

    public async Task<IReadOnlyList<CoreSteamFriendEntry>> GetFriendListAsync(
        string? accessToken,
        string? apiKey,
        string steamId,
        CancellationToken ct = default)
    {
        var webSession = !string.IsNullOrWhiteSpace(accessToken);
        if (!webSession && string.IsNullOrWhiteSpace(apiKey))
            throw new CoreSteamConnectionRequiredException("Connect Steam to view your friends.");

        var credential = CredentialParameters(accessToken, apiKey);
        var parameters = new Dictionary<string, string>(credential)
        {
            ["steamid"] = steamId,
            ["relationship"] = "friend"
        };

        var (status, document) = await GetFriendJsonAsync(BuildUri("ISteamUser", "GetFriendList", 1, parameters), ct).ConfigureAwait(false);
        using (document)
        {
            if (status == HttpStatusCode.OK && document is not null)
            {
                if (!webSession || (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("friendslist", out var list)
                    && list.ValueKind == JsonValueKind.Object
                    && list.TryGetProperty("friends", out var friends) && friends.ValueKind == JsonValueKind.Array))
                    return ParseFriendList(document);
            }
        }

        if (!webSession && status == HttpStatusCode.Unauthorized)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false);
            var (retryStatus, retryDoc) = await GetFriendJsonAsync(BuildUri("ISteamUser", "GetFriendList", 1, parameters), ct).ConfigureAwait(false);
            using (retryDoc)
            {
                if (retryStatus == HttpStatusCode.OK && retryDoc is not null)
                    return ParseFriendList(retryDoc);
                status = retryStatus;
            }
        }

        if (webSession)
        {
            var serviceParameters = new Dictionary<string, string>(CredentialParameters(accessToken, null))
            {
                ["steamid"] = steamId
            };
            var (serviceStatus, serviceDoc) = await GetFriendJsonAsync(BuildUri("IFriendsListService", "GetFriendsList", 1, serviceParameters), ct).ConfigureAwait(false);
            using (serviceDoc)
            {
                if (serviceStatus == HttpStatusCode.OK && serviceDoc is not null)
                    return ParseFriendsListService(serviceDoc);
                status = serviceStatus;
            }
        }

        if (status == HttpStatusCode.Forbidden || (webSession && status == HttpStatusCode.Unauthorized))
            throw new CoreSteamConnectionRequiredException("Steam refused access to the friend list with this connection. Reconnect Steam.");
        if (status == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException("Steam temporarily rate-limited friend requests.", null, HttpStatusCode.TooManyRequests);
        throw new HttpRequestException($"Steam responded with HTTP {(int)status}.", null, status);
    }

    public async Task<IReadOnlyList<CoreSteamPlayerSummary>> GetPlayerSummariesAsync(
        string? accessToken,
        string? apiKey,
        IReadOnlyCollection<string> steamIds,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(accessToken))
            return await GetPlayerLinkDetailsAsync(accessToken, steamIds, ct).ConfigureAwait(false);

        var summaries = new List<CoreSteamPlayerSummary>();
        foreach (var batch in steamIds.Where(CoreSteamCredentialStore.IsValidSteamId64).Distinct(StringComparer.Ordinal).Chunk(PlayerSummaryBatchSize))
        {
            var parameters = new Dictionary<string, string>(CredentialParameters(accessToken, apiKey))
            {
                ["steamids"] = string.Join(',', batch)
            };
            var (status, document) = await GetFriendJsonAsync(BuildUri("ISteamUser", "GetPlayerSummaries", 2, parameters), ct).ConfigureAwait(false);
            using (document)
            {
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new CoreSteamConnectionRequiredException("Steam refused access to friend profiles with this connection.");
                if (status != HttpStatusCode.OK || document is null)
                    throw new HttpRequestException($"Steam responded with HTTP {(int)status}.", null, status);
                summaries.AddRange(ParsePlayerSummaries(document));
            }
        }

        return summaries;
    }

    public async Task<int?> GetFriendPlaytimeAsync(
        string? accessToken,
        string? apiKey,
        string steamId,
        uint appId,
        CancellationToken ct = default)
    {
        if (appId == 0)
            return null;
        var map = await GetFriendPlaytimeAsync(accessToken, apiKey, steamId, [appId], ct).ConfigureAwait(false);
        return map.TryGetValue(appId, out var minutes) ? minutes : null;
    }

    /// <summary>
    /// Batched friend playtime lookup returning total minutes played per AppID.
    /// </summary>
    public async Task<IReadOnlyDictionary<uint, int>> GetFriendPlaytimeAsync(
        string? accessToken,
        string? apiKey,
        string steamId,
        IReadOnlyCollection<uint> appIds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<uint, int>();
        if (!ulong.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId) || numericId == 0)
            return result;

        var validAppIds = appIds.Where(id => id > 0).Distinct().ToArray();
        if (validAppIds.Length == 0)
            return result;

        foreach (var batch in validAppIds.Chunk(FriendPlaytimeBatchSize))
        {
            var parameters = new Dictionary<string, string>(CredentialParameters(accessToken, apiKey))
            {
                ["input_json"] = JsonSerializer.Serialize(new
                {
                    steamid = numericId,
                    include_played_free_games = true,
                    appids_filter = batch
                })
            };
            var (status, document) = await GetFriendJsonAsync(BuildUri("IPlayerService", "GetOwnedGames", 1, parameters), ct).ConfigureAwait(false);
            using (document)
            {
                if (status != HttpStatusCode.OK || document is null)
                    continue;
                if (!document.RootElement.TryGetProperty("response", out var response)
                    || response.ValueKind != JsonValueKind.Object
                    || !response.TryGetProperty("games", out var games)
                    || games.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var game in games.EnumerateArray())
                {
                    if (game.ValueKind != JsonValueKind.Object)
                        continue;
                    if (game.TryGetProperty("appid", out var idEl)
                        && idEl.ValueKind == JsonValueKind.Number
                        && idEl.TryGetUInt32(out var appId)
                        && appId > 0
                        && game.TryGetProperty("playtime_forever", out var timeEl)
                        && timeEl.ValueKind == JsonValueKind.Number
                        && timeEl.TryGetInt32(out var minutes)
                        && minutes >= 0)
                    {
                        result[appId] = minutes;
                    }
                }
            }
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<uint, string>?> GetComparisonLibraryAsync(
        string? accessToken,
        string? apiKey,
        string steamId,
        bool ownLibrary,
        CancellationToken ct = default)
    {
        if (!CoreSteamCredentialStore.IsValidSteamId64(steamId))
            throw new InvalidOperationException("Invalid Steam ID for library comparison.");

        var parameters = CredentialParameters(accessToken, apiKey);
        parameters["input_json"] = JsonSerializer.Serialize(new
        {
            steamid = ulong.Parse(steamId, CultureInfo.InvariantCulture),
            include_appinfo = true,
            include_played_free_games = true
        });

        var (status, document) = await GetFriendJsonAsync(BuildUri("IPlayerService", "GetOwnedGames", 1, parameters), ct).ConfigureAwait(false);
        using (document)
        {
            if (document is not null)
                return ParseComparisonLibrary(document);
            if (!ownLibrary && status == HttpStatusCode.Forbidden)
                return null;
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
                throw new CoreSteamConnectionRequiredException(LocalizationService.TranslateKey("FriendsCompareLibraryReconnect"));
            throw new HttpRequestException($"Steam returned HTTP {(int)status} for the library comparison.", null, status);
        }
    }

    // ---- Store Metadata & Search ----

    public async Task<string?> GetAppNameAsync(string appId, CancellationToken ct = default)
    {
        if (!uint.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
            return null;

        var uri = new Uri($"https://store.steampowered.com/api/appdetails?appids={id.ToString(CultureInfo.InvariantCulture)}&filters=basic&l={Uri.EscapeDataString(LocalizationService.SteamLanguage)}");
        var (status, document) = await GetFriendJsonAsync(uri, ct).ConfigureAwait(false);
        using (document)
        {
            if (status != HttpStatusCode.OK || document is null)
                return null;
            return document.RootElement.TryGetProperty(appId, out var app)
                && app.ValueKind == JsonValueKind.Object
                && app.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && ReadString(data, "name") is { Length: > 0 } name
                ? name
                : null;
        }
    }

    public async Task<CoreSteamStoreAppDetails?> GetStoreAppDetailsAsync(uint appId, CancellationToken ct = default)
    {
        if (appId == 0)
            throw new ArgumentOutOfRangeException(nameof(appId));

        var locale = LocalizationService.CurrentCode;
        var country = LocalizationService.ProviderRegion.TwoLetterISORegionName;
        var language = LocalizationService.SteamLanguage;
        var uri = new Uri($"https://store.steampowered.com/api/appdetails?appids={appId.ToString(CultureInfo.InvariantCulture)}&cc={Uri.EscapeDataString(country)}&l={Uri.EscapeDataString(language)}");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var document = await GetJsonAsync(uri, timeout.Token).ConfigureAwait(false);

        var key = appId.ToString(CultureInfo.InvariantCulture);
        if (!document.RootElement.TryGetProperty(key, out var result) || result.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam did not return store details for this game.");
        if (!result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = ReadString(data, "type");
        if (!string.Equals(type, "game", StringComparison.OrdinalIgnoreCase))
            return null;

        var name = ReadString(data, "name");
        var descriptionHtml = ReadString(data, "about_the_game");
        if (string.IsNullOrWhiteSpace(descriptionHtml))
            descriptionHtml = ReadString(data, "detailed_description");
        var shortDescription = ReadString(data, "short_description");
        var description = MetadataValueCodec.HtmlToPlainText(descriptionHtml);
        if (description.Length == 0)
            description = MetadataValueCodec.HtmlToPlainText(shortDescription);
        if (description.Length > 20_000)
            description = description[..20_000].TrimEnd();

        var releaseDate = ReadReleaseDate(data);
        var genres = ReadNameArray(data, "genres", "description");
        var developers = ReadStringArray(data, "developers");
        var publishers = ReadStringArray(data, "publishers");
        var screenshots = ReadScreenshots(data);

        int? metacriticScore = null;
        if (data.TryGetProperty("metacritic", out var metacritic)
            && metacritic.ValueKind == JsonValueKind.Object
            && metacritic.TryGetProperty("score", out var score)
            && score.TryGetInt32(out var rating)
            && rating is >= 0 and <= 100)
        {
            metacriticScore = rating;
        }

        var support = ControllerSupport.Unknown;
        if (data.TryGetProperty("categories", out var categories) && categories.ValueKind == JsonValueKind.Array)
        {
            var ids = categories.EnumerateArray()
                .Where(c => c.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out _))
                .Select(c => c.GetProperty("id").GetInt32())
                .ToArray();
            support = ids.Contains(28) ? ControllerSupport.Full : ids.Contains(18) ? ControllerSupport.Partial : ControllerSupport.Unknown;
        }

        var headerImage = PublicIcon(data, "header_image");
        return new CoreSteamStoreAppDetails(
            appId,
            name,
            type,
            string.IsNullOrWhiteSpace(descriptionHtml) ? null : descriptionHtml,
            description,
            string.IsNullOrWhiteSpace(shortDescription) ? null : shortDescription,
            releaseDate,
            genres,
            developers,
            publishers,
            screenshots,
            metacriticScore,
            support,
            locale,
            headerImage);
    }

    public async Task<SteamStoreMetadata?> GetStoreMetadataAsync(uint appId, CancellationToken ct = default)
    {
        var details = await GetStoreAppDetailsAsync(appId, ct).ConfigureAwait(false);
        return details?.ToSteamStoreMetadata();
    }

    public Task<uint?> FindExactAppIdByTitleAsync(string title, CancellationToken ct = default) =>
        _storeAppSearch.FindExactAppIdByTitleAsync(title, ct);

    public Task<uint?> FindAppIdByTitlesAsync(IEnumerable<string> titles, CancellationToken ct = default) =>
        _storeAppSearch.FindAppIdByTitlesAsync(titles, ct);

    // ---- Internal HTTP & Parsing ----

    private async Task<IReadOnlyList<CoreSteamPlayerSummary>> GetPlayerLinkDetailsAsync(
        string accessToken,
        IReadOnlyCollection<string> steamIds,
        CancellationToken ct)
    {
        var summaries = new List<CoreSteamPlayerSummary>();
        foreach (var batch in steamIds.Where(CoreSteamCredentialStore.IsValidSteamId64).Distinct(StringComparer.Ordinal).Chunk(PlayerSummaryBatchSize))
        {
            var parameters = new Dictionary<string, string>
            {
                ["access_token"] = accessToken,
                ["input_json"] = JsonSerializer.Serialize(new { steamids = batch })
            };
            var (status, document) = await GetFriendJsonAsync(BuildUri("IPlayerService", "GetPlayerLinkDetails", 1, parameters), ct).ConfigureAwait(false);
            using (document)
            {
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new CoreSteamConnectionRequiredException("Steam refused access to friend profiles with this connection.");
                if (status != HttpStatusCode.OK || document is null)
                    throw new HttpRequestException($"Steam responded with HTTP {(int)status}.", null, status);
                summaries.AddRange(ParsePlayerLinkDetails(document));
            }
        }

        return summaries;
    }

    private async Task<JsonDocument> GetJsonAsync(
        Uri uri,
        CancellationToken ct,
        bool allowUnavailablePlayerStats = false,
        bool webSession = false)
    {
        using var response = await GetResponseWithRetryAsync(uri, ct).ConfigureAwait(false);

        if (response.IsSuccessStatusCode
            && response.Headers.TryGetValues("X-eresult", out var results)
            && results.FirstOrDefault() is { } result
            && result != "1")
        {
            if (result is "5" or "15" or "63" or "65")
                throw new CoreSteamConnectionRequiredException("Steam rejected the active session. Reconnect Steam from Connections.");
            if (result == "84")
                throw new HttpRequestException("Steam temporarily rate-limited requests.", null, HttpStatusCode.TooManyRequests);
            throw new InvalidOperationException("Steam could not complete the request. Saved data is preserved.");
        }

        if (!response.IsSuccessStatusCode)
        {
            if (allowUnavailablePlayerStats && response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
            {
                try
                {
                    await using var errorStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var unavailable = await JsonDocument.ParseAsync(errorStream, cancellationToken: ct).ConfigureAwait(false);
                    if (unavailable.RootElement.ValueKind == JsonValueKind.Object
                        && unavailable.RootElement.TryGetProperty("playerstats", out var stats)
                        && stats.ValueKind == JsonValueKind.Object
                        && stats.TryGetProperty("success", out var success)
                        && success.ValueKind == JsonValueKind.False)
                    {
                        return unavailable;
                    }
                    unavailable.Dispose();
                }
                catch (JsonException) { }
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (webSession)
                    throw new CoreSteamConnectionRequiredException("The Steam web session expired or can no longer read the library. Reconnect Steam.");
                throw new CoreSteamConnectionRequiredException($"Steam refused access (HTTP {(int)response.StatusCode}). Check the Steam Web API key and profile privacy.");
            }
            if (webSession && response.StatusCode == HttpStatusCode.BadRequest)
                throw new CoreSteamConnectionRequiredException("Steam no longer accepts this web session. Reconnect Steam; saved library data is preserved.");
            throw new HttpRequestException($"Steam responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try
        {
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Steam returned a response that LaunchLess could not parse.");
        }
    }

    private async Task<(HttpStatusCode Status, JsonDocument? Document)> GetFriendJsonAsync(Uri uri, CancellationToken ct)
    {
        using var response = await GetResponseWithRetryAsync(uri, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode
            && response.Headers.TryGetValues("X-eresult", out var results)
            && results.FirstOrDefault() is { } result
            && result != "1")
        {
            return (result is "5" or "15" or "63" or "65"
                ? HttpStatusCode.Unauthorized
                : result == "84" ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable, null);
        }

        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, null);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            return (HttpStatusCode.ServiceUnavailable, null);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try
        {
            return (HttpStatusCode.OK, await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            return (HttpStatusCode.ServiceUnavailable, null);
        }
    }

    private async Task<HttpResponseMessage> GetResponseWithRetryAsync(Uri uri, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (attempt >= 2 || (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500))
                return response;

            var delay = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } retryAt ? retryAt - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(2 << attempt));
            if (delay > TimeSpan.FromSeconds(30))
                return response;

            response.Dispose();
            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, ct).ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<SteamOwnedGame> ParseOwnedGames(JsonDocument document, bool requireCompleteResponse)
    {
        if (!document.RootElement.TryGetProperty("response", out var response))
        {
            throw new InvalidOperationException(requireCompleteResponse
                ? "Steam did not return a complete library response. Check profile privacy and reconnect Steam."
                : "Steam did not return a game library. Verify profile privacy and Web API key.");
        }

        if (!response.TryGetProperty("games", out var games) || games.ValueKind != JsonValueKind.Array)
        {
            if (!response.TryGetProperty("games", out _)
                && response.TryGetProperty("game_count", out var emptyCount)
                && emptyCount.ValueKind == JsonValueKind.Number
                && emptyCount.TryGetInt32(out var count)
                && count == 0)
            {
                return [];
            }

            if (requireCompleteResponse)
                throw new InvalidOperationException("Steam returned an incomplete library. Saved games are preserved.");
            return [];
        }

        if (requireCompleteResponse
            && (!response.TryGetProperty("game_count", out var gameCount)
                || !gameCount.TryGetInt32(out var declaredCount)
                || declaredCount < 0
                || declaredCount != games.GetArrayLength()))
        {
            throw new InvalidOperationException("Steam returned an incomplete game count. Saved data is preserved.");
        }

        var result = new List<SteamOwnedGame>();
        foreach (var item in games.EnumerateArray())
        {
            var appId = ReadUInt32(item, "appid");
            var name = ReadString(item, "name");
            if (appId == 0 || string.IsNullOrWhiteSpace(name))
            {
                if (requireCompleteResponse)
                    throw new InvalidOperationException("Steam returned an incomplete game entry. Saved library is preserved.");
                continue;
            }

            var playtimeMinutes = ReadInt64(item, "playtime_forever");
            if (requireCompleteResponse
                && (!item.TryGetProperty("playtime_forever", out var playtime)
                    || playtime.ValueKind != JsonValueKind.Number
                    || !playtime.TryGetInt64(out playtimeMinutes)
                    || playtimeMinutes < 0
                    || playtimeMinutes > long.MaxValue / 60))
            {
                throw new InvalidOperationException("Steam omitted playtime values. Saved library is preserved.");
            }

            var lastPlayedSeconds = ReadInt64(item, "rtime_last_played");
            var iconHash = ReadString(item, "img_icon_url");
            DateTimeOffset? lastPlayed = lastPlayedSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(lastPlayedSeconds)
                : null;

            result.Add(new SteamOwnedGame(
                appId,
                name,
                Math.Max(0, playtimeMinutes) * 60,
                lastPlayed,
                string.IsNullOrWhiteSpace(iconHash)
                    ? null
                    : $"https://media.steampowered.com/steamcommunity/public/images/apps/{appId}/{Uri.EscapeDataString(iconHash)}.jpg"));
        }

        return result;
    }

    internal static IReadOnlyList<CoreSteamFriendEntry> ParseFriendList(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("friendslist", out var list) || list.ValueKind != JsonValueKind.Object)
        {
            if (document.RootElement.ValueKind == JsonValueKind.Object && !document.RootElement.EnumerateObject().Any())
                return [];
            throw new InvalidOperationException("Steam did not return a friend list.");
        }
        if (!list.TryGetProperty("friends", out var friends) || friends.ValueKind != JsonValueKind.Array)
            return [];

        var entries = new List<CoreSteamFriendEntry>();
        foreach (var friend in friends.EnumerateArray())
        {
            var id = ReadString(friend, "steamid");
            if (!CoreSteamCredentialStore.IsValidSteamId64(id))
                continue;
            if (friend.TryGetProperty("relationship", out var rel)
                && rel.ValueKind == JsonValueKind.String
                && !string.Equals(rel.GetString(), "friend", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var since = ReadInt64(friend, "friend_since");
            entries.Add(new CoreSteamFriendEntry(id, since > 0 ? DateTimeOffset.FromUnixTimeSeconds(since) : null));
        }
        return entries;
    }

    internal static IReadOnlyList<CoreSteamFriendEntry> ParseFriendsListService(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Steam did not return a friend list.");
        if (!response.TryGetProperty("friendslist", out var list) || list.ValueKind != JsonValueKind.Object
            || !list.TryGetProperty("friends", out var friends) || friends.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Steam did not return a complete friend list.");
        }

        var entries = new List<CoreSteamFriendEntry>();
        foreach (var friend in friends.EnumerateArray())
        {
            var id = friend.TryGetProperty("ulfriendid", out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : ""
                : "";
            if (!CoreSteamCredentialStore.IsValidSteamId64(id) || ReadInt64(friend, "efriendrelationship") != 3)
                continue;
            entries.Add(new CoreSteamFriendEntry(id, null));
        }
        return entries;
    }

    internal static IReadOnlyList<CoreSteamPlayerSummary> ParsePlayerSummaries(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("response", out var response)
            || !response.TryGetProperty("players", out var players)
            || players.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Steam did not return player summaries.");
        }

        var summaries = new List<CoreSteamPlayerSummary>();
        foreach (var player in players.EnumerateArray())
        {
            var id = ReadString(player, "steamid");
            if (!CoreSteamCredentialStore.IsValidSteamId64(id))
                continue;
            var avatar = ReadString(player, "avatarfull");
            if (avatar.Length == 0)
                avatar = ReadString(player, "avatarmedium");
            var gameId = ReadString(player, "gameid");
            var gameName = ReadString(player, "gameextrainfo");
            var lastLogOff = ReadInt64(player, "lastlogoff");
            summaries.Add(new CoreSteamPlayerSummary(
                id,
                ReadString(player, "personaname"),
                avatar.Length == 0 ? null : avatar,
                ReadString(player, "profileurl") is { Length: > 0 } profile ? profile : null,
                (int)ReadInt64(player, "personastate"),
                (int)ReadInt64(player, "communityvisibilitystate"),
                gameId.Length == 0 ? null : gameId,
                gameName.Length == 0 ? null : gameName,
                lastLogOff > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastLogOff) : null));
        }
        return summaries;
    }

    internal static IReadOnlyList<CoreSteamPlayerSummary> ParsePlayerLinkDetails(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("response", out var response)
            || !response.TryGetProperty("accounts", out var accounts)
            || accounts.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Steam did not return friend profile details.");
        }

        var summaries = new List<CoreSteamPlayerSummary>();
        foreach (var account in accounts.EnumerateArray())
        {
            var open = account.TryGetProperty("public_data", out var publicData) && publicData.ValueKind == JsonValueKind.Object ? publicData : default;
            var own = account.TryGetProperty("private_data", out var privateData) && privateData.ValueKind == JsonValueKind.Object ? privateData : default;
            if (open.ValueKind != JsonValueKind.Object)
                continue;

            var id = ReadString(open, "steamid");
            if (!CoreSteamCredentialStore.IsValidSteamId64(id))
                continue;

            string? avatar = null;
            try
            {
                var digest = Convert.FromBase64String(ReadString(open, "sha_digest_avatar"));
                if (digest.Length == 20)
                {
                    avatar = "https://avatars.steamstatic.com/"
                        + (digest.All(v => v == 0) ? "fef49e7fa7e1997310d705b2a6158ff8dc1cdfeb" : Convert.ToHexString(digest).ToLowerInvariant())
                        + "_full.jpg";
                }
            }
            catch (FormatException) { }

            var vanity = ReadString(open, "profile_url");
            var profile = vanity.Length > 0 && vanity.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                ? "https://steamcommunity.com/id/" + vanity + "/"
                : "https://steamcommunity.com/profiles/" + id + "/";

            var gameId = own.ValueKind == JsonValueKind.Object ? ReadString(own, "game_id") : "";
            var gameName = own.ValueKind == JsonValueKind.Object ? ReadString(own, "game_extra_info") : "";
            var lastSeen = own.ValueKind == JsonValueKind.Object
                ? Math.Max(ReadInt64(own, "last_seen_online"), ReadInt64(own, "last_logoff_time"))
                : 0;

            summaries.Add(new CoreSteamPlayerSummary(
                id,
                ReadString(open, "persona_name"),
                avatar,
                profile,
                own.ValueKind == JsonValueKind.Object ? (int)ReadInt64(own, "persona_state") : 0,
                own.ValueKind == JsonValueKind.Object ? 3 : (int)ReadInt64(open, "visibility_state"),
                gameId is "" or "0" ? null : gameId,
                gameName.Length == 0 ? null : gameName,
                lastSeen > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastSeen) : null));
        }

        return summaries;
    }

    internal static IReadOnlyDictionary<uint, string>? ParseComparisonLibrary(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("response", out var response)
            || response.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Steam did not return a game library response.");
        }

        if (!response.EnumerateObject().Any())
            return null;

        var games = new Dictionary<uint, string>();
        var hasCount = response.TryGetProperty("game_count", out var count);
        if (!response.TryGetProperty("games", out var items))
        {
            if (hasCount && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var total) && total == 0)
                return games;
            throw new InvalidOperationException("Steam did not return a complete game library.");
        }

        if (items.ValueKind != JsonValueKind.Array
            || (hasCount && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var declared) || declared != items.GetArrayLength())))
        {
            throw new InvalidOperationException("Steam did not return a complete game library.");
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("appid", out var idEl)
                || idEl.ValueKind != JsonValueKind.Number
                || !idEl.TryGetUInt32(out var appId)
                || appId == 0)
            {
                throw new InvalidOperationException("Steam returned incomplete game information.");
            }
            games.TryAdd(appId, ReadString(item, "name").Trim());
        }

        return games;
    }

    internal static (int Unlocked, int Total)? ParseAchievementCount(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("playerstats", out var stats) || stats.ValueKind != JsonValueKind.Object
            || !stats.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !stats.TryGetProperty("achievements", out var achievements) || achievements.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var total = 0;
        var unlocked = 0;
        foreach (var item in achievements.EnumerateArray())
        {
            total++;
            if (ReadInt64(item, "achieved") == 1)
                unlocked++;
        }

        return total == 0 ? null : (unlocked, total);
    }

    private static CoreSteamScreenshot[] ReadScreenshots(JsonElement data)
    {
        if (!data.TryGetProperty("screenshots", out var items) || items.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<CoreSteamScreenshot>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var full = PublicIcon(item, "path_full");
            var thumb = PublicIcon(item, "path_thumbnail") ?? full;
            if (full is null || thumb is null)
                continue;
            var id = (int)ReadInt64(item, "id");
            list.Add(new CoreSteamScreenshot(id, thumb, full));
            if (list.Count >= 40)
                break;
        }
        return list.ToArray();
    }

    private static string? ReadReleaseDate(JsonElement data)
    {
        if (!data.TryGetProperty("release_date", out var release) || release.ValueKind != JsonValueKind.Object)
            return null;
        var value = ReadString(release, "date").Trim();
        if (value.Length == 0)
            return null;
        foreach (var culture in new[] { CultureInfo.CurrentUICulture, CultureInfo.GetCultureInfo("en-US"), CultureInfo.InvariantCulture })
        {
            if (DateTime.TryParse(value, culture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
                return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static string[] ReadNameArray(JsonElement data, string property, string nameProperty)
    {
        if (!data.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array)
            return [];
        return values.EnumerateArray()
            .Select(v => ReadString(v, nameProperty))
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();
    }

    private static string[] ReadStringArray(JsonElement data, string property)
    {
        if (!data.TryGetProperty(property, out var values) || values.ValueKind != JsonValueKind.Array)
            return [];
        return values.EnumerateArray()
            .Where(v => v.ValueKind == JsonValueKind.String)
            .Select(v => (v.GetString() ?? string.Empty).Trim())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToArray();
    }

    private static void ValidateSteamIdAndAccessToken(string accessToken, string steamId)
    {
        if (!CoreSteamCredentialStore.IsValidSteamId64(steamId))
            throw new InvalidOperationException("Steam returned an invalid SteamID64. Sign in again.");
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096
            || accessToken.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new InvalidOperationException("The Steam web session token format is invalid. Reconnect Steam.");
        }
    }

    private static JsonElement RequireFamilyResponse(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("response", out var response)
            || response.ValueKind != JsonValueKind.Object)
        {
            throw IncompleteFamilyLibrary();
        }
        return response;
    }

    private static InvalidOperationException IncompleteFamilyLibrary() =>
        new("Steam returned an incomplete Family library response. Saved data is preserved.");

    private static Dictionary<string, string> CredentialParameters(string? accessToken, string? apiKey) =>
        !string.IsNullOrWhiteSpace(accessToken)
            ? new Dictionary<string, string> { ["access_token"] = accessToken }
            : new Dictionary<string, string> { ["key"] = apiKey ?? string.Empty };

    private static Uri BuildUri(string service, string method, int version, IReadOnlyDictionary<string, string> parameters)
    {
        var query = string.Join("&", parameters.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        return new Uri($"https://api.steampowered.com/{service}/{method}/v{version}/?{query}");
    }

    private static string? PublicIcon(JsonElement item, string name)
    {
        var value = ReadString(item, name);
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? value : null;
    }

    private static DateTimeOffset? ReadUnlockDate(JsonElement achievement)
    {
        var seconds = ReadInt64(achievement, "unlocktime");
        if (seconds <= 0)
            return null;
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return null; }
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
        _storeAppSearch.Dispose();
        if (_ownsClient)
            _httpClient.Dispose();
    }
}
