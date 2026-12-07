using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace LaunchLess.Desktop.Services.Authentication;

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
    private const ulong SteamId64AccountBase = 76561197960265728UL;

    internal const string ReadCommunityIdentityScript =
        "(() => { const ssr = document.getElementById('valve-ssr-data'); const cfg = document.querySelector('#application_config'); if (!ssr && !cfg) return ''; return JSON.stringify({ ssr: ssr ? ssr.textContent || '' : '', userInfo: cfg ? cfg.getAttribute('data-userinfo') || '' : '' }); })()";

    public static SteamWebSessionParseResult Parse(
        string? userInfoJson,
        string? storeConfigJson,
        string profileId,
        string? steamLoginSecureCookieValue = null)
    {
        if (string.IsNullOrWhiteSpace(userInfoJson) || userInfoJson.Length > 16_384
            || (storeConfigJson is not null && storeConfigJson.Length > 16_384))
            return new(SteamWebSessionParseState.PageFormatChanged);

        var hasStoreConfig = !string.IsNullOrWhiteSpace(storeConfigJson);
        if (!hasStoreConfig && string.IsNullOrWhiteSpace(steamLoginSecureCookieValue))
            return new(SteamWebSessionParseState.PageFormatChanged);

        try
        {
            using var userInfo = JsonDocument.Parse(userInfoJson);
            var user = userInfo.RootElement;
            if (user.ValueKind != JsonValueKind.Object)
                return new(SteamWebSessionParseState.PageFormatChanged);

            JsonDocument? storeConfig = null;
            try
            {
                var config = default(JsonElement);
                if (hasStoreConfig)
                {
                    storeConfig = JsonDocument.Parse(storeConfigJson!);
                    config = storeConfig.RootElement;
                    if (config.ValueKind != JsonValueKind.Object)
                        return new(SteamWebSessionParseState.PageFormatChanged);
                }

                if (!user.TryGetProperty("logged_in", out var loggedIn) || loggedIn.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return new(SteamWebSessionParseState.PageFormatChanged);
                if (loggedIn.ValueKind == JsonValueKind.False)
                    return new(SteamWebSessionParseState.NotLoggedIn);

                var explicitSteamId = ReadScalar(user, "steamid");
                string accountId;
                if (explicitSteamId.Length > 0)
                {
                    accountId = explicitSteamId;
                }
                else
                {
                    accountId = TryReadSteamId64FromAccountId(user, out var derivedId)
                        ? derivedId
                        : TryParseSteamLoginSecure(steamLoginSecureCookieValue, out var cookieAccountId, out _)
                            ? cookieAccountId
                            : string.Empty;
                }

                if (!IsValidSteamId64(accountId))
                    return new(SteamWebSessionParseState.InvalidAccount);

                var token = hasStoreConfig ? ReadScalar(config, "webapi_token") : string.Empty;
                if (!IsValidAccessToken(token)
                    && TryExtractAccessTokenFromSteamLoginSecure(steamLoginSecureCookieValue, accountId, out var cookieToken))
                {
                    token = cookieToken;
                }
                if (!IsValidAccessToken(token))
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
            finally
            {
                storeConfig?.Dispose();
            }
        }
        catch (JsonException)
        {
            return new(SteamWebSessionParseState.PageFormatChanged);
        }
    }

    public static bool TryExtractAccessTokenFromSteamLoginSecure(string? cookieValue, string expectedAccountId, out string accessToken)
    {
        accessToken = string.Empty;
        if (!IsValidSteamId64(expectedAccountId)
            || !TryParseSteamLoginSecure(cookieValue, out var cookieAccountId, out var token)
            || !string.Equals(cookieAccountId, expectedAccountId, StringComparison.Ordinal)
            || !IsValidAccessToken(token))
            return false;

        accessToken = token;
        return true;
    }

    public static bool VerifyCommunityIdentityPayload(string? payloadJson, string? expectedAccountId)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) || !IsValidSteamId64(expectedAccountId)) return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("ssr", out var ssrElement) && ssrElement.ValueKind == JsonValueKind.String
                && MatchesUserObjectInJson(ssrElement.GetString(), "UserConfig", expectedAccountId!))
                return true;

            if (root.TryGetProperty("userInfo", out var userInfoElement) && userInfoElement.ValueKind == JsonValueKind.String
                && MatchesUserObjectInJson(userInfoElement.GetString(), null, expectedAccountId!))
                return true;

            return MatchesUserObject(root, "UserConfig", expectedAccountId!);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static async Task<string?> ReadStoreLoginSecureCookieAsync(CoreWebView2 core)
    {
        var cookies = await core.CookieManager.GetCookiesAsync("https://store.steampowered.com/");
        return cookies
            .Where(cookie => string.Equals(cookie.Name, "steamLoginSecure", StringComparison.OrdinalIgnoreCase)
                && cookie.IsSecure
                && IsSteamStoreCookieDomain(cookie.Domain)
                && TryParseSteamLoginSecure(cookie.Value, out _, out _))
            .OrderBy(cookie => string.Equals(cookie.Path, "/", StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(cookie => cookie.Domain.TrimStart('.').Equals("store.steampowered.com", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .Select(cookie => cookie.Value)
            .FirstOrDefault();
    }

    private static bool IsSteamStoreCookieDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return false;
        var host = domain.TrimStart('.');
        return host.Equals("store.steampowered.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("steampowered.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesUserObjectInJson(string? json, string? nestedProperty, string expectedAccountId)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return MatchesUserObject(doc.RootElement, nestedProperty, expectedAccountId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool MatchesUserObject(JsonElement root, string? nestedProperty, string expectedAccountId)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        var user = root;
        if (nestedProperty is not null && (!root.TryGetProperty(nestedProperty, out user) || user.ValueKind != JsonValueKind.Object))
            return false;
        if (!user.TryGetProperty("logged_in", out var loggedIn) || loggedIn.ValueKind != JsonValueKind.True)
            return false;

        var steamId = ReadScalar(user, "steamid");
        if (steamId.Length > 0)
            return string.Equals(steamId, expectedAccountId, StringComparison.Ordinal);

        return TryReadSteamId64FromAccountId(user, out var derivedId)
            && string.Equals(derivedId, expectedAccountId, StringComparison.Ordinal);
    }

    private static bool TryParseSteamLoginSecure(string? cookieValue, out string steamId64, out string accessToken)
    {
        steamId64 = string.Empty;
        accessToken = string.Empty;
        if (string.IsNullOrWhiteSpace(cookieValue) || cookieValue.Length > 8192 || cookieValue.Any(char.IsControl))
            return false;

        string separator;
        var separatorIndex = cookieValue.IndexOf("%7C%7C", StringComparison.OrdinalIgnoreCase);
        if (separatorIndex >= 0)
        {
            separator = "%7C%7C";
            if (cookieValue.IndexOf("%7C%7C", separatorIndex + separator.Length, StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
        }
        else
        {
            separatorIndex = cookieValue.IndexOf("||", StringComparison.Ordinal);
            if (separatorIndex < 0) return false;
            separator = "||";
            if (cookieValue.IndexOf("||", separatorIndex + separator.Length, StringComparison.Ordinal) >= 0)
                return false;
        }

        var rawSteamId = cookieValue[..separatorIndex];
        var rawToken = cookieValue[(separatorIndex + separator.Length)..];
        if (!IsValidSteamId64(rawSteamId) || string.IsNullOrWhiteSpace(rawToken))
            return false;

        string decodedToken;
        try { decodedToken = Uri.UnescapeDataString(rawToken); }
        catch (UriFormatException) { return false; }

        if (!IsValidAccessToken(decodedToken)) return false;
        steamId64 = rawSteamId;
        accessToken = decodedToken;
        return true;
    }

    private static bool TryReadSteamId64FromAccountId(JsonElement user, out string steamId64)
    {
        steamId64 = string.Empty;
        var rawAccountId = ReadScalar(user, "accountid");
        if (!uint.TryParse(rawAccountId, NumberStyles.None, CultureInfo.InvariantCulture, out var account32) || account32 == 0)
            return false;
        steamId64 = (SteamId64AccountBase + account32).ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static bool IsValidSteamId64(string? accountId) =>
        accountId is { Length: 17 }
        && ulong.TryParse(accountId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId)
        && numericId > 0;

    private static bool IsValidAccessToken(string? token) =>
        token is { Length: >= 16 and <= 4096 }
        && !token.Any(char.IsWhiteSpace)
        && !token.Any(char.IsControl);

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
