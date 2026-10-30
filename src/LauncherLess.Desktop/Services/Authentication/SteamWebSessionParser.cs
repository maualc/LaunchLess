using System.Text.Json;

namespace LauncherLess.Desktop.Services.Authentication;

public enum SteamWebSessionParseState
{
    NotLoggedIn,
    LoggedInWithToken,
    PageFormatChanged,
    InvalidAccount,
    InvalidToken
}

public sealed class SteamWebSessionCandidate
{
    internal SteamWebSessionCandidate(string accountId, string displayName, string token, string profileId,
        IReadOnlyList<SteamCommunityCookie>? communityCookies = null)
    {
        AccountId = accountId;
        DisplayName = displayName;
        AuthorizationToken = token;
        ProfileId = profileId;
        CommunityCookies = communityCookies?.ToArray() ?? [];
    }

    public string AccountId { get; }
    public string DisplayName { get; }
    public string ProfileId { get; }
    public string AuthorizationToken { get; }
    public IReadOnlyList<SteamCommunityCookie> CommunityCookies { get; }
    public bool AchievementsAvailable => CommunityCookies.Any(cookie =>
        string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)
        && SteamCommunityCookie.IsValid(cookie));

    internal SteamWebSessionCandidate WithCommunityCookies(IReadOnlyList<SteamCommunityCookie> cookies) =>
        new(AccountId, DisplayName, AuthorizationToken, ProfileId, cookies);
}

/// <summary>
/// A Steam Community cookie captured only from Steam's own authenticated browser page.
/// The object intentionally does not override ToString so its secret value is never formatted accidentally.
/// </summary>
public sealed class SteamCommunityCookie
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
    public bool IsSecure { get; set; } = true;
    public bool IsHttpOnly { get; set; }

    public static bool IsValid(SteamCommunityCookie? cookie)
    {
        if (cookie is null || string.IsNullOrWhiteSpace(cookie.Name) || string.IsNullOrEmpty(cookie.Value)
            || string.IsNullOrWhiteSpace(cookie.Domain) || string.IsNullOrWhiteSpace(cookie.Path)
            || cookie.Name.Length > 128 || cookie.Value.Length > 8192
            || cookie.Name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            || cookie.Value.Any(char.IsControl)
            || cookie.Path.Length > 512 || !cookie.Path.StartsWith("/", StringComparison.Ordinal)
            || cookie.Domain.TrimStart('.').Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase) is false)
            return false;
        return true;
    }
}

public sealed class SteamWebSessionParseResult(SteamWebSessionParseState state, SteamWebSessionCandidate? candidate = null)
{
    public SteamWebSessionParseState State { get; } = state;
    public SteamWebSessionCandidate? Candidate { get; } = candidate;
}

public static class SteamWebSessionParser
{
    public static SteamWebSessionParseResult Parse(string? userInfoJson, string? storeConfigJson, string profileId)
    {
        if (string.IsNullOrWhiteSpace(userInfoJson) || string.IsNullOrWhiteSpace(storeConfigJson)
            || userInfoJson.Length > 16_384 || storeConfigJson.Length > 16_384)
            return new(SteamWebSessionParseState.PageFormatChanged);

        try
        {
            using var userInfo = JsonDocument.Parse(userInfoJson);
            using var storeConfig = JsonDocument.Parse(storeConfigJson);
            var user = userInfo.RootElement;
            var config = storeConfig.RootElement;
            if (user.ValueKind != JsonValueKind.Object || config.ValueKind != JsonValueKind.Object)
                return new(SteamWebSessionParseState.PageFormatChanged);
            if (!user.TryGetProperty("logged_in", out var loggedIn) || loggedIn.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new(SteamWebSessionParseState.PageFormatChanged);
            if (loggedIn.ValueKind == JsonValueKind.False)
                return new(SteamWebSessionParseState.NotLoggedIn);

            var accountId = ReadScalar(user, "steamid");
            if (accountId.Length != 17 || !ulong.TryParse(accountId, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var numericId) || numericId == 0)
                return new(SteamWebSessionParseState.InvalidAccount);
            var token = ReadScalar(config, "webapi_token");
            if (token.Length is < 16 or > 4096 || token.Any(char.IsWhiteSpace) || token.Any(char.IsControl))
                return new(SteamWebSessionParseState.InvalidToken);
            if (string.IsNullOrWhiteSpace(profileId) || profileId.Length > 64
                || profileId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
                return new(SteamWebSessionParseState.InvalidAccount);

            var displayName = ReadScalar(user, "account_name");
            if (displayName.Length == 0) displayName = ReadScalar(user, "persona_name");
            if (displayName.Length > 100) displayName = displayName[..100];
            return new(SteamWebSessionParseState.LoggedInWithToken,
                new SteamWebSessionCandidate(accountId, displayName, token, profileId));
        }
        catch (JsonException)
        {
            return new(SteamWebSessionParseState.PageFormatChanged);
        }
    }

    private static string ReadScalar(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var result)) return string.Empty;
        return result.ValueKind switch
        {
            JsonValueKind.String => result.GetString() ?? string.Empty,
            JsonValueKind.Number => result.GetRawText(),
            _ => string.Empty
        };
    }
}
