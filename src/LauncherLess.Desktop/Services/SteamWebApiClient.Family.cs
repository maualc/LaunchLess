using LauncherLess.Desktop.Models;
using System.Globalization;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public sealed partial class SteamWebApiClient
{
    private async Task<IReadOnlyList<SteamOwnedGame>> IncludeFamilyGamesAsync(
        IReadOnlyList<SteamOwnedGame> owned, string accessToken, string steamId, CancellationToken ct)
    {
        // FamilyGroups requires the signed-in user's token, not a developer Web API key.
        using var membership = await GetJsonAsync(BuildUri("IFamilyGroupsService", "GetFamilyGroupForUser", 1,
            new Dictionary<string, string> { ["access_token"] = accessToken, ["steamid"] = steamId }), ct, webSession: true);
        var member = RequireFamilyResponse(membership);
        if (member.TryGetProperty("is_not_member_of_any_group", out var absent) && absent.ValueKind == JsonValueKind.True)
            return owned;
        if (!member.TryGetProperty("family_groupid", out var group)
            || !ulong.TryParse(group.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var groupId) || groupId == 0)
            throw IncompleteFamilyLibrary();

        using var library = await GetJsonAsync(BuildUri("IFamilyGroupsService", "GetSharedLibraryApps", 1,
            new Dictionary<string, string>
            {
                ["access_token"] = accessToken, ["family_groupid"] = groupId.ToString(CultureInfo.InvariantCulture),
                ["steamid"] = steamId, ["include_own"] = "true", ["include_excluded"] = "false",
                ["include_non_games"] = "false", ["language"] = StoreLanguage(LocalizationService.ProviderCulture.TwoLetterISOLanguageName)
            }), ct, webSession: true);
        var response = RequireFamilyResponse(library);
        // Steam omits repeated protobuf fields for an empty family library.
        if (!response.TryGetProperty("apps", out var apps)) return owned;
        if (apps.ValueKind != JsonValueKind.Array)
            throw IncompleteFamilyLibrary();

        var merged = owned.ToDictionary(game => game.AppId);
        foreach (var app in apps.EnumerateArray())
        {
            if (app.ValueKind != JsonValueKind.Object) throw IncompleteFamilyLibrary();
            if (app.TryGetProperty("exclude_reason", out var reason)
                && (reason.ValueKind != JsonValueKind.Number || !reason.TryGetInt32(out var exclusion) || exclusion != 0)) continue;
            var appId = ReadUInt32(app, "appid");
            var name = ReadString(app, "name");
            if (appId == 0 || string.IsNullOrWhiteSpace(name)) throw IncompleteFamilyLibrary();
            // GetOwnedGames remains authoritative for personally owned games and their playtime.
            if (merged.ContainsKey(appId)) continue;
            var seconds = (long)ReadUInt32(app, "rt_playtime") * 60;
            var lastPlayed = ReadUInt32(app, "rt_last_played");
            var icon = ReadString(app, "img_icon_hash");
            var owners = app.TryGetProperty("owner_steamids", out var ownerIds) && ownerIds.ValueKind == JsonValueKind.Array
                ? ownerIds.EnumerateArray().Select(owner => owner.ToString()).Where(owner => owner.Length == 17
                    && ulong.TryParse(owner, NumberStyles.None, CultureInfo.InvariantCulture, out _)).Distinct().ToArray()
                : [];
            merged.Add(appId, new SteamOwnedGame(appId, name, seconds,
                lastPlayed == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(lastPlayed),
                icon.Length == 0 ? null : $"https://media.steampowered.com/steamcommunity/public/images/apps/{appId}/{Uri.EscapeDataString(icon)}.jpg",
                IsFamilyShared: !owners.Contains(steamId, StringComparer.Ordinal), OwnerSteamIds: owners));
        }
        return merged.Values.ToArray();
    }

    private async Task<IReadOnlyList<SteamOwnedGame>> ApplyParentalSettingsAsync(
        IReadOnlyList<SteamOwnedGame> games, string accessToken, string steamId, CancellationToken ct)
    {
        using var document = await GetJsonAsync(BuildUri("IParentalService", "GetParentalSettings", 1,
            new Dictionary<string, string> { ["access_token"] = accessToken, ["steamid"] = steamId }), ct, webSession: true);
        var response = RequireFamilyResponse(document);
        if (!response.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            throw IncompleteFamilyLibrary();
        if (!settings.TryGetProperty("is_enabled", out var enabled) || enabled.ValueKind == JsonValueKind.False) return games;
        if (enabled.ValueKind != JsonValueKind.True) throw IncompleteFamilyLibrary();
        var allowByDefault = ReadUInt32(settings, "applist_base_id") != 1;
        var permissions = new Dictionary<uint, bool>();
        foreach (var field in new[] { "applist_base", "applist_custom" })
        {
            if (!settings.TryGetProperty(field, out var apps)) continue;
            if (apps.ValueKind != JsonValueKind.Array) throw IncompleteFamilyLibrary();
            foreach (var app in apps.EnumerateArray())
            {
                var id = ReadUInt32(app, "appid");
                if (id == 0) throw IncompleteFamilyLibrary();
                if (app.TryGetProperty("is_allowed", out var allowed) && allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw IncompleteFamilyLibrary();
                permissions[id] = allowed.ValueKind == JsonValueKind.True;
            }
        }
        return games.Where(game => permissions.GetValueOrDefault(game.AppId, allowByDefault)).ToArray();
    }

    private static JsonElement RequireFamilyResponse(JsonDocument document)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            throw IncompleteFamilyLibrary();
        return response;
    }

    private static InvalidOperationException IncompleteFamilyLibrary() =>
        new("Steam devolvió una biblioteca familiar incompleta. Los datos guardados se conservan; vuelve a sincronizar más tarde.");
}
