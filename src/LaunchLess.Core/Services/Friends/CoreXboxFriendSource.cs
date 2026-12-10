using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Saved friend-provider sign-in (Xbox, PlayStation, Rockstar) stored encrypted via <see cref="ISecretProtector"/>.
/// </summary>
public sealed class CoreFriendCredential
{
    public string AccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTimeOffset RefreshExpiresAtUtc { get; set; } = DateTimeOffset.MaxValue;

    public override string ToString() =>
        $"CoreFriendCredential {{ AccountId = {AccountId}, DisplayName = {DisplayName} }}";
}

/// <summary>
/// Cross-platform encrypted credential store for friend-only platform sign-ins (Xbox, PlayStation, Rockstar).
/// </summary>
public sealed class CoreFriendCredentialStore(LibraryStore store, ISecretProtector protector)
{
    private static string Key(string provider) => "friends." + provider.ToLowerInvariant() + ".protected.v1";
    private static string EntropyScope(string provider) => "Friends/" + provider + "/v1";

    public async Task SaveAsync(string provider, CoreFriendCredential credential, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var plain = JsonSerializer.SerializeToUtf8Bytes(credential);
        byte[] encrypted;
        try { encrypted = await protector.ProtectAsync(plain, EntropyScope(provider), ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        try { await store.SetPreferenceAsync(Key(provider), Convert.ToBase64String(encrypted), ct).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }

    public async Task<CoreFriendCredential?> GetAsync(string provider, CancellationToken ct = default)
    {
        var value = await store.GetPreferenceAsync(Key(provider), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(value)) return null;
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(value); }
        catch (FormatException) { return null; }

        byte[] plain;
        try { plain = await protector.UnprotectAsync(encrypted, EntropyScope(provider), ct).ConfigureAwait(false); }
        catch (Exception error) when (error is CryptographicException or FormatException) { return null; }
        finally { CryptographicOperations.ZeroMemory(encrypted); }

        try
        {
            var credential = JsonSerializer.Deserialize<CoreFriendCredential>(plain);
            return credential is { RefreshToken.Length: > 0 } ? credential : null;
        }
        catch (JsonException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public Task RemoveAsync(string provider, CancellationToken ct = default) =>
        store.DeletePreferencesAsync([Key(provider)], ct);
}

/// <summary>Xbox network sign-in constants for OAuth authorization.</summary>
public static class CoreXboxAuthorization
{
    public const string ClientId = "000000004C12AE6F";
    public const string Scope = "service::user.auth.xboxlive.com::MBI_SSL";
    public static readonly Uri RedirectUri = new("https://login.live.com/oauth20_desktop.srf");

    public static Uri LoginUri => new("https://login.live.com/oauth20_authorize.srf?client_id=" + ClientId
        + "&response_type=code&scope=" + Uri.EscapeDataString(Scope) + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri.AbsoluteUri)
        + "&display=touch&prompt=select_account");

    public static bool TryGetCode(Uri callback, out string code)
    {
        code = string.Empty;
        if (!callback.IsAbsoluteUri || callback.Scheme != Uri.UriSchemeHttps
            || !callback.Host.Equals(RedirectUri.Host, StringComparison.OrdinalIgnoreCase)
            || !callback.AbsolutePath.Equals(RedirectUri.AbsolutePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var value = HttpUtility.ParseQueryString(callback.Query)["code"];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) return false;
        code = value;
        return true;
    }
}

/// <summary>
/// Cross-platform Xbox Live session carrying XUID, Gamertag, UserHash, and XSTS token.
/// Shared between <see cref="CoreXboxFriendSource"/> and <see cref="Achievements.CoreXboxAchievementProvider"/>.
/// </summary>
public sealed record CoreXboxSession(
    string Xuid,
    string Gamertag,
    string UserHash,
    string XstsToken,
    DateTimeOffset XstsExpiresAtUtc,
    string RefreshToken = "")
{
    public override string ToString() => $"CoreXboxSession {{ Xuid = {Xuid}, Gamertag = {Gamertag} }}";
}

/// <summary>
/// Cross-platform Xbox Live friend source reading people hub social graph and presence details.
/// Supports either a shared session delegate (e.g., from <c>LinuxXboxAccountClient</c>) or its own
/// <see cref="CoreFriendCredentialStore"/> refresh flow.
/// </summary>
public sealed class CoreXboxFriendSource : ICoreFriendSource
{
    internal const string PeopleHubUrl = "https://peoplehub.xboxlive.com/users/me/people/social/decoration/detail,preferredColor,presenceDetail";

    private readonly CoreFriendCredentialStore? _credentials;
    private readonly Func<CancellationToken, Task<CoreXboxSession?>>? _readSession;
    private readonly Func<CancellationToken, Task>? _invalidateSession;
    private readonly HttpClient _http;
    private CoreXboxSession? _session;

    public CoreXboxFriendSource(
        Func<CancellationToken, Task<CoreXboxSession?>> readSession,
        HttpClient http,
        Func<CancellationToken, Task>? invalidateSession = null)
    {
        _readSession = readSession ?? throw new ArgumentNullException(nameof(readSession));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _invalidateSession = invalidateSession;
    }

    public CoreXboxFriendSource(CoreFriendCredentialStore credentials, HttpClient http)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public string Provider => CoreFriendProviders.Xbox;
    public bool Experimental => true;

    /// <summary>Completes a Microsoft OAuth sign-in and saves the refresh token into <see cref="CoreFriendCredentialStore"/>.</summary>
    public async Task<CoreXboxSession> ConnectAsync(string code, CancellationToken ct = default)
    {
        if (_credentials is null)
            throw new InvalidOperationException("ConnectAsync requires a CoreFriendCredentialStore.");

        var tokens = await RequestMsaTokensAsync(new Dictionary<string, string>
        {
            ["client_id"] = CoreXboxAuthorization.ClientId,
            ["code"] = code,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = CoreXboxAuthorization.RedirectUri.AbsoluteUri,
            ["scope"] = CoreXboxAuthorization.Scope
        }, ct).ConfigureAwait(false);
        var session = await AuthorizeAsync(tokens.Access, tokens.Refresh, ct).ConfigureAwait(false);
        await _credentials.SaveAsync(Provider, new CoreFriendCredential
        {
            AccountId = session.Xuid,
            DisplayName = session.Gamertag,
            RefreshToken = session.RefreshToken
        }, ct).ConfigureAwait(false);
        _session = session;
        return session;
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        _session = null;
        if (_credentials is not null)
            await _credentials.RemoveAsync(Provider, ct).ConfigureAwait(false);
    }

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            CoreXboxSession? session;
            try
            {
                session = await ResolveSessionAsync(forceRefresh: attempt > 0, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (UnauthorizedAccessException)
            {
                _session = null;
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateXboxReconnect"));
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            {
                _session = null;
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateXboxReconnect"));
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission"));
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
            }

            if (session is null)
            {
                _session = null;
                return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
            }

            try
            {
                using var document = await GetPeopleAsync(session, ct).ConfigureAwait(false);
                var (friends, presence) = ParsePeople(document.RootElement);
                return new FriendSourceResult(Provider, session.Xuid, FriendListState.Complete, friends, presence, ListIncluded: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized && attempt == 0)
            {
                _session = null;
                if (_invalidateSession is not null)
                    await _invalidateSession(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            {
                _session = null;
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateXboxReconnect"));
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission"));
            }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
            }
        }

        return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateXboxReconnect"));
    }

    private async Task<CoreXboxSession?> ResolveSessionAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && _session is not null && _session.XstsExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
            return _session;

        if (_readSession is not null)
        {
            _session = await _readSession(ct).ConfigureAwait(false);
            return _session;
        }

        if (_credentials is null)
            return null;

        var saved = await _credentials.GetAsync(Provider, ct).ConfigureAwait(false);
        if (saved is null)
            return null;

        var tokens = await RequestMsaTokensAsync(new Dictionary<string, string>
        {
            ["client_id"] = CoreXboxAuthorization.ClientId,
            ["refresh_token"] = saved.RefreshToken,
            ["grant_type"] = "refresh_token",
            ["redirect_uri"] = CoreXboxAuthorization.RedirectUri.AbsoluteUri,
            ["scope"] = CoreXboxAuthorization.Scope
        }, ct).ConfigureAwait(false);
        var session = await AuthorizeAsync(tokens.Access, tokens.Refresh, ct).ConfigureAwait(false);
        _session = session;
        if (!string.Equals(session.RefreshToken, saved.RefreshToken, StringComparison.Ordinal))
        {
            await _credentials.SaveAsync(Provider, new CoreFriendCredential
            {
                AccountId = session.Xuid,
                DisplayName = session.Gamertag,
                RefreshToken = session.RefreshToken
            }, CancellationToken.None).ConfigureAwait(false);
        }

        return session;
    }

    private async Task<(string Access, string Refresh)> RequestMsaTokensAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://login.live.com/oauth20_token.srf")
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var document = await SendJsonAsync(request, ct).ConfigureAwait(false);
        var root = document.RootElement;
        var access = Text(root, "access_token");
        var refresh = Text(root, "refresh_token");
        if (access.Length == 0 || refresh.Length == 0)
            throw new HttpRequestException("Microsoft did not return an Xbox session.", null, HttpStatusCode.Unauthorized);
        return (access, refresh);
    }

    private async Task<CoreXboxSession> AuthorizeAsync(string msaAccess, string refresh, CancellationToken ct)
    {
        using var user = new HttpRequestMessage(HttpMethod.Post, "https://user.auth.xboxlive.com/user/authenticate")
        {
            Content = Json(new
            {
                RelyingParty = "http://auth.xboxlive.com",
                TokenType = "JWT",
                Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "t=" + msaAccess }
            })
        };
        user.Headers.Add("x-xbl-contract-version", "1");
        string userToken;
        using (var userDocument = await SendJsonAsync(user, ct).ConfigureAwait(false))
            userToken = Text(userDocument.RootElement, "Token");
        if (userToken.Length == 0)
            throw new HttpRequestException("Xbox did not return a user token.", null, HttpStatusCode.Unauthorized);

        using var xsts = new HttpRequestMessage(HttpMethod.Post, "https://xsts.auth.xboxlive.com/xsts/authorize")
        {
            Content = Json(new
            {
                RelyingParty = "http://xboxlive.com",
                TokenType = "JWT",
                Properties = new { SandboxId = "RETAIL", UserTokens = new[] { userToken } }
            })
        };
        xsts.Headers.Add("x-xbl-contract-version", "1");
        using var xstsDocument = await SendJsonAsync(xsts, ct).ConfigureAwait(false);
        return ParseXsts(xstsDocument.RootElement, refresh);
    }

    internal static CoreXboxSession ParseXsts(JsonElement root, string refresh)
    {
        var token = Text(root, "Token");
        var claims = root.GetProperty("DisplayClaims").GetProperty("xui")[0];
        var uhs = Text(claims, "uhs");
        var xuid = Text(claims, "xid");
        if (token.Length == 0 || uhs.Length == 0)
            throw new HttpRequestException("Xbox did not authorize the session.", null, HttpStatusCode.Unauthorized);
        var notAfter = DateTimeOffset.TryParse(Text(root, "NotAfter"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry)
            ? expiry
            : DateTimeOffset.UtcNow.AddHours(4);
        return new CoreXboxSession(xuid.Length == 0 ? "me" : xuid, Text(claims, "gtg"), uhs, token, notAfter, refresh);
    }

    private async Task<JsonDocument> GetPeopleAsync(CoreXboxSession session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, PeopleHubUrl);
        request.Headers.Add("x-xbl-contract-version", "5");
        request.Headers.TryAddWithoutValidation("Authorization", $"XBL3.0 x={session.UserHash};{session.XstsToken}");
        request.Headers.AcceptLanguage.ParseAdd(LocalizationService.CurrentCode);
        return await SendJsonAsync(request, ct).ConfigureAwait(false);
    }

    internal static (IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence) ParsePeople(JsonElement root)
    {
        if (!root.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Xbox did not return a friend list.");

        var friends = new List<FriendIdentity>();
        var states = new List<FriendPresence>();
        foreach (var person in people.EnumerateArray())
        {
            var xuid = Text(person, "xuid");
            if (xuid.Length is 0 or > 24 || !xuid.All(char.IsAsciiDigit)) continue;

            var gamertag = new[] { Text(person, "modernGamertag"), Text(person, "gamertag"), Text(person, "displayName") }
                .FirstOrDefault(name => name.Length > 0) ?? xuid;
            var picture = Text(person, "displayPicRaw");
            var avatar = Uri.TryCreate(picture, UriKind.Absolute, out var pictureUri) && pictureUri.Scheme == Uri.UriSchemeHttps
                ? pictureUri.AbsoluteUri + (pictureUri.Query.Contains("w=", StringComparison.OrdinalIgnoreCase) ? "" : (pictureUri.Query.Length > 0 ? "&" : "?") + "w=208&h=208")
                : null;
            friends.Add(new FriendIdentity(
                CoreFriendProviders.Xbox,
                xuid,
                gamertag,
                avatar,
                "https://www.xbox.com/play/user/" + Uri.EscapeDataString(gamertag)));
            states.Add(ParsePresence(person, xuid));
        }

        return (friends, states);
    }

    private static FriendPresence ParsePresence(JsonElement person, string xuid)
    {
        var online = Text(person, "presenceState").Equals("Online", StringComparison.OrdinalIgnoreCase);
        DateTimeOffset? lastSeen = DateTimeOffset.TryParse(
            Text(person, "lastSeenDateTimeUtc"),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var seen)
            ? seen
            : null;
        if (!online)
            return new FriendPresence(CoreFriendProviders.Xbox, xuid, FriendAvailability.Offline, LastOnlineUtc: lastSeen);

        string? game = null, gameId = null, detail = null, device = null;
        if (person.TryGetProperty("presenceDetails", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in details.EnumerateArray())
            {
                device ??= Text(entry, "Device");
                var isGame = entry.TryGetProperty("IsGame", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (!isGame || game is not null) continue;
                game = Text(entry, "PresenceText") is { Length: > 0 } text ? text : null;
                gameId = Text(entry, "TitleId") is { Length: > 0 } title ? title : null;
                detail = Text(entry, "RichPresenceText") is { Length: > 0 } rich ? rich : null;
                device = Text(entry, "Device") is { Length: > 0 } own ? own : device;
            }
        }

        return new FriendPresence(
            CoreFriendProviders.Xbox,
            xuid,
            game is null ? FriendAvailability.Online : FriendAvailability.Playing,
            game,
            gameId,
            detail,
            DateTimeOffset.UtcNow,
            DeviceName(device));
    }

    private static string? DeviceName(string? device) => device switch
    {
        "Scarlett" => "Xbox Series X|S",
        "XboxOne" or "Durango" => "Xbox One",
        "WindowsOneCore" or "PC" or "Win32" => "PC",
        "Android" or "iOS" => null,
        null or "" => null,
        _ => null
    };

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Xbox responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new InvalidOperationException("Xbox response exceeds maximum expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct).ConfigureAwait(false);
    }

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static string Text(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
