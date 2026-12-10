using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>Rockstar Games sign-in constants for web session bearer cookies.</summary>
public static class CoreRockstarAuthorization
{
    public static readonly Uri LoginUri = new("https://signin.rockstargames.com/signin/user-form?cid=rsg&returnUrl=%2F");
    public const string BearerCookieName = "BearerToken";
    public static readonly string[] CookieOrigins =
    [
        "https://www.rockstargames.com/",
        "https://signin.rockstargames.com/",
        "https://socialclub.rockstargames.com/"
    ];

    public static bool IsValidBearerToken(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length is >= 32 and <= 8192
        && value.All(ch => ch > 0x20 && ch < 0x7F);
}

/// <summary>
/// Cross-platform Rockstar Games friend source reading SCAPI friends using a protected bearer token
/// from <see cref="CoreFriendCredentialStore"/> or a storefront web capture session.
/// </summary>
public sealed class CoreRockstarFriendSource(
    CoreFriendCredentialStore credentials,
    HttpClient http,
    Func<bool, CancellationToken, Task<string?>>? readConnectionsBearerToken = null) : ICoreFriendSource
{
    internal const string FriendsUrlTemplate = "https://scapi.rockstargames.com/friends/getFriendsFiltered?onlineService=sc&nickname=&pageIndex={0}&pageSize={1}";
    internal const string ProfileUrl = "https://scapi.rockstargames.com/profile/getprofile";
    internal const string AvatarBaseUrl = "https://a.rsg.sc/";
    public const int PageSize = 30;
    private const int MaximumPages = 50;

    private string? _cachedToken;
    private string? _cachedAccountId;
    private DateTimeOffset _cachedExpiresAtUtc;

    public string Provider => CoreFriendProviders.Rockstar;
    public bool Experimental => true;

    public async Task<CoreFriendCredential> ConnectWithBearerTokenAsync(string bearerToken, CancellationToken ct = default)
    {
        if (!CoreRockstarAuthorization.IsValidBearerToken(bearerToken))
            throw new HttpRequestException("Rockstar Games did not return a valid session.", null, HttpStatusCode.Unauthorized);

        var (accountId, displayName, expiresAt) = ParseJwtMetadata(bearerToken);
        using (var firstPage = await GetJsonAsync(BuildFriendsUrl(0), bearerToken, ct).ConfigureAwait(false))
        {
            _ = ParseFriendsPage(firstPage.RootElement);
        }

        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(displayName))
        {
            try
            {
                using var profile = await GetJsonAsync(ProfileUrl, bearerToken, ct).ConfigureAwait(false);
                var (profileId, profileName) = ParseOwnProfile(profile.RootElement);
                if (string.IsNullOrWhiteSpace(accountId) && profileId.Length > 0) accountId = profileId;
                if (string.IsNullOrWhiteSpace(displayName) && profileName.Length > 0) displayName = profileName;
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException) { }
        }

        var credential = new CoreFriendCredential
        {
            AccountId = string.IsNullOrWhiteSpace(accountId) ? "me" : accountId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Rockstar Games" : displayName,
            RefreshToken = bearerToken,
            RefreshExpiresAtUtc = expiresAt ?? DateTimeOffset.UtcNow.AddDays(14)
        };
        await credentials.SaveAsync(Provider, credential, ct).ConfigureAwait(false);
        _cachedToken = bearerToken;
        _cachedAccountId = credential.AccountId;
        _cachedExpiresAtUtc = credential.RefreshExpiresAtUtc;
        return credential;
    }

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        _cachedToken = null;
        _cachedAccountId = null;
        _cachedExpiresAtUtc = default;
        return credentials.RemoveAsync(Provider, ct);
    }

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        try
        {
            var saved = await credentials.GetAsync(Provider, ct).ConfigureAwait(false);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (bearerToken, ownerId) = await ResolveTokenAsync(saved, forceRefresh: attempt > 0, ct).ConfigureAwait(false);
                if (bearerToken is null)
                {
                    return saved is not null
                        ? FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateRockstarReconnect"))
                        : FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
                }

                try
                {
                    return await ReadFriendsWithTokenAsync(bearerToken, ownerId, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized && attempt == 0 && readConnectionsBearerToken is not null)
                {
                    _cachedToken = null;
                    _cachedExpiresAtUtc = default;
                }
            }

            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateRockstarReconnect"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (UnauthorizedAccessException)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateRockstarReconnect"));
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateRockstarReconnect"));
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission"));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
        }
    }

    private async Task<(string? Token, string? OwnerId)> ResolveTokenAsync(CoreFriendCredential? saved, bool forceRefresh, CancellationToken ct)
    {
        var margin = DateTimeOffset.UtcNow.AddMinutes(1);
        var ownerId = saved is not null && !string.IsNullOrWhiteSpace(saved.AccountId) ? saved.AccountId : _cachedAccountId;

        if (!forceRefresh && _cachedToken is not null && _cachedExpiresAtUtc > margin)
            return (_cachedToken, ownerId);

        if (!forceRefresh && saved is not null && saved.RefreshExpiresAtUtc > margin)
        {
            _cachedToken = saved.RefreshToken;
            _cachedAccountId = ownerId;
            _cachedExpiresAtUtc = saved.RefreshExpiresAtUtc;
            return (saved.RefreshToken, ownerId);
        }

        if (readConnectionsBearerToken is not null)
        {
            var renewed = await readConnectionsBearerToken(forceRefresh, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(renewed))
            {
                var (jwtAccountId, jwtName, jwtExpires) = ParseJwtMetadata(renewed);
                if (!string.IsNullOrWhiteSpace(jwtAccountId)) ownerId = jwtAccountId;
                _cachedToken = renewed;
                _cachedAccountId = ownerId;
                _cachedExpiresAtUtc = jwtExpires ?? DateTimeOffset.UtcNow.AddMinutes(5);
                if (saved is not null)
                {
                    await credentials.SaveAsync(Provider, new CoreFriendCredential
                    {
                        AccountId = string.IsNullOrWhiteSpace(ownerId) ? saved.AccountId : ownerId,
                        DisplayName = string.IsNullOrWhiteSpace(jwtName) ? saved.DisplayName : jwtName,
                        RefreshToken = renewed,
                        RefreshExpiresAtUtc = _cachedExpiresAtUtc
                    }, ct).ConfigureAwait(false);
                }
                return (renewed, ownerId);
            }
        }

        return (null, ownerId);
    }

    private async Task<FriendSourceResult> ReadFriendsWithTokenAsync(string bearerToken, string? ownerId, CancellationToken ct)
    {
        var friends = new Dictionary<string, FriendIdentity>(StringComparer.Ordinal);
        var presence = new Dictionary<string, FriendPresence>(StringComparer.Ordinal);
        var totalFriends = 0;

        for (var page = 0; page < MaximumPages; page++)
        {
            using var document = await GetJsonAsync(BuildFriendsUrl(page), bearerToken, ct).ConfigureAwait(false);
            var parsed = ParseFriendsPage(document.RootElement);
            totalFriends = Math.Max(totalFriends, parsed.TotalFriends);
            foreach (var friend in parsed.Friends) friends[friend.ExternalId] = friend;
            foreach (var state in parsed.Presence) presence[state.ExternalId] = state;

            if (parsed.Friends.Count < PageSize || (totalFriends > 0 && friends.Count >= totalFriends))
                break;
        }

        return new FriendSourceResult(
            Provider,
            string.IsNullOrWhiteSpace(ownerId) ? "me" : ownerId,
            FriendListState.Complete,
            friends.Values.ToArray(),
            presence.Values.ToArray(),
            ListIncluded: true);
    }

    private static string BuildFriendsUrl(int pageIndex) =>
        string.Format(CultureInfo.InvariantCulture, FriendsUrlTemplate, pageIndex, PageSize);

    private async Task<JsonDocument> GetJsonAsync(string url, string bearerToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-AMC", "true");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.rockstargames.com/");
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Rockstar Games responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new InvalidOperationException("Rockstar Games response exceeds maximum expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct).ConfigureAwait(false);
    }

    internal static (IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence, int TotalFriends) ParseFriendsPage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Rockstar Games did not return a friend list.");

        if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.False)
            throw new HttpRequestException("Rockstar Games rejected the friends request.", null, HttpStatusCode.Unauthorized);

        JsonElement container = root;
        if (root.TryGetProperty("rockstarAccountList", out var accountList) && accountList.ValueKind == JsonValueKind.Object)
            container = accountList;

        if (!container.TryGetProperty("rockstarAccounts", out var accounts) || accounts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Rockstar Games did not return the friend accounts list.");

        var total = 0;
        if (container.TryGetProperty("totalFriends", out var tf) && tf.TryGetInt32(out var totalFriends) && totalFriends >= 0) total = totalFriends;
        else if (container.TryGetProperty("totalCount", out var tc) && tc.TryGetInt32(out var totalCount) && totalCount >= 0) total = totalCount;

        var friends = new List<FriendIdentity>();
        var presence = new List<FriendPresence>();
        foreach (var account in accounts.EnumerateArray())
        {
            if (account.ValueKind != JsonValueKind.Object) continue;
            var id = FirstNonEmpty(Id(account, "rockstarId"), Id(account, "id"));
            if (!IsValidId(id)) continue;

            var name = FirstNonEmpty(Text(account, "name"), Text(account, "nickname"), Text(account, "displayName"));
            var avatar = ResolveAvatar(FirstNonEmpty(Text(account, "avatarUrl"), Text(account, "avatar")));
            friends.Add(new FriendIdentity(CoreFriendProviders.Rockstar, id, name.Length == 0 ? id : name, avatar));
            presence.Add(ParsePresence(account, id));
        }

        return (friends, presence, total);
    }

    internal static FriendPresence ParsePresence(JsonElement account, string id)
    {
        var gameTitle = FirstNonEmpty(Text(account, "currentGame"), Text(account, "playingTitle"), Text(account, "gameTitle"));
        if (account.TryGetProperty("isOnline", out var onlineFlag) && onlineFlag.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            if (onlineFlag.ValueKind == JsonValueKind.False)
                return new FriendPresence(CoreFriendProviders.Rockstar, id, FriendAvailability.Offline);
            return new FriendPresence(
                CoreFriendProviders.Rockstar,
                id,
                gameTitle.Length > 0 ? FriendAvailability.Playing : FriendAvailability.Online,
                gameTitle.Length > 0 ? gameTitle : null,
                LastOnlineUtc: DateTimeOffset.UtcNow);
        }

        if (gameTitle.Length > 0)
            return new FriendPresence(CoreFriendProviders.Rockstar, id, FriendAvailability.Playing, gameTitle, LastOnlineUtc: DateTimeOffset.UtcNow);

        return new FriendPresence(CoreFriendProviders.Rockstar, id, FriendAvailability.Unknown);
    }

    internal static (string AccountId, string DisplayName) ParseOwnProfile(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return (string.Empty, string.Empty);
        if (root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in accounts.EnumerateArray())
            {
                if (entry.TryGetProperty("rockstarAccount", out var rockstar) && rockstar.ValueKind == JsonValueKind.Object)
                {
                    var id = FirstNonEmpty(Id(rockstar, "rockstarId"), Id(rockstar, "id"));
                    var name = FirstNonEmpty(Text(rockstar, "name"), Text(rockstar, "nickname"));
                    if (id.Length > 0 || name.Length > 0) return (id, name);
                }
            }
        }
        return (FirstNonEmpty(Id(root, "rockstarId"), Id(root, "id")), FirstNonEmpty(Text(root, "name"), Text(root, "nickname")));
    }

    internal static (string? AccountId, string? DisplayName, DateTimeOffset? ExpiresAtUtc) ParseJwtMetadata(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2) return (null, null, null);
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            var root = document.RootElement;
            var accountId = FirstNonEmpty(
                Id(root, "rockstarId"),
                Id(root, "sc.rid"),
                Id(root, "rid"),
                Id(root, "sub"),
                Id(root, "nameid"),
                Id(root, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"));
            var name = FirstNonEmpty(
                Text(root, "nickname"),
                Text(root, "sc.nickname"),
                Text(root, "name"),
                Text(root, "unique_name"),
                Text(root, "preferred_username"),
                Text(root, "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name"));
            DateTimeOffset? expiresAt = root.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds) && seconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;
            return (accountId.Length > 0 ? accountId : null, name.Length > 0 ? name : null, expiresAt);
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            return (null, null, null);
        }
    }

    internal static string? ResolveAvatar(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("//", StringComparison.Ordinal)) raw = "https:" + raw;
        else if (!raw.Contains("://", StringComparison.Ordinal)) raw = AvatarBaseUrl + raw.TrimStart('/');
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static string Text(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string Id(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number
                ? value.GetRawText()
                : value.ValueKind == JsonValueKind.String
                    ? value.GetString()?.Trim() ?? string.Empty
                    : string.Empty
            : string.Empty;

    private static bool IsValidId(string value) =>
        value.Length is > 0 and <= 32 && value.All(char.IsAsciiDigit);
}
