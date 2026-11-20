using LauncherLess.Desktop.Models.Friends;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Friends;

/// <summary>Xbox network sign-in for the friends list: the Microsoft account of the Xbox app, its user token and the XSTS token.</summary>
public static class XboxAuthorization
{
    public const string ClientId = "000000004C12AE6F";
    public const string Scope = "service::user.auth.xboxlive.com::MBI_SSL";
    public static readonly Uri RedirectUri = new("https://login.live.com/oauth20_desktop.srf");

    public static Uri LoginUri => new("https://login.live.com/oauth20_authorize.srf?client_id=" + ClientId
        + "&response_type=code&scope=" + Uri.EscapeDataString(Scope) + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri.AbsoluteUri)
        + "&display=touch&prompt=select_account");

    public static bool TryGetCode(Uri callback, out string code)
    {
        code = "";
        if (!callback.IsAbsoluteUri || callback.Scheme != Uri.UriSchemeHttps
            || !callback.Host.Equals(RedirectUri.Host, StringComparison.OrdinalIgnoreCase)
            || !callback.AbsolutePath.Equals(RedirectUri.AbsolutePath, StringComparison.OrdinalIgnoreCase)) return false;
        var value = System.Web.HttpUtility.ParseQueryString(callback.Query)["code"];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) return false;
        code = value;
        return true;
    }
}

/// <summary>The tokens of an Xbox session: the Microsoft account's (renewed with its refresh token) and the XSTS one for the services.</summary>
public sealed record XboxSession(string Xuid, string Gamertag, string UserHash, string XstsToken, DateTimeOffset XstsExpiresAtUtc, string RefreshToken);

// Xbox friends: the people the account follows that follow it back, with their state and the title they play, from the
// Xbox network's people hub (the service the Xbox app uses). Experimental: the hub has no public documentation.
public sealed class XboxFriendSource(FriendCredentialStore credentials, HttpClient http) : IFriendSource
{
    private XboxSession? _session;

    public string Provider => FriendProviders.Xbox;
    public bool Experimental => true;

    /// <summary>Completes a sign-in: the code of the Microsoft account becomes a saved Xbox session.</summary>
    public async Task<XboxSession> ConnectAsync(string code, CancellationToken ct)
    {
        var tokens = await RequestMsaTokensAsync(new Dictionary<string, string>
        {
            ["client_id"] = XboxAuthorization.ClientId, ["code"] = code, ["grant_type"] = "authorization_code",
            ["redirect_uri"] = XboxAuthorization.RedirectUri.AbsoluteUri, ["scope"] = XboxAuthorization.Scope
        }, ct);
        var session = await AuthorizeAsync(tokens.Access, tokens.Refresh, ct);
        await credentials.SaveAsync(Provider, new FriendCredential { AccountId = session.Xuid, DisplayName = session.Gamertag, RefreshToken = session.RefreshToken }, ct);
        _session = session;
        return session;
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        _session = null;
        await credentials.RemoveAsync(Provider, ct);
    }

    public async Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        var session = _session;
        try
        {
            if (session is null || session.XstsExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(5))
            {
                var saved = await credentials.GetAsync(Provider, ct);
                if (saved is null) { _session = null; return FriendSourceResult.Failed(Provider, FriendListState.NotConnected); }
                var tokens = await RequestMsaTokensAsync(new Dictionary<string, string>
                {
                    ["client_id"] = XboxAuthorization.ClientId, ["refresh_token"] = saved.RefreshToken, ["grant_type"] = "refresh_token",
                    ["redirect_uri"] = XboxAuthorization.RedirectUri.AbsoluteUri, ["scope"] = XboxAuthorization.Scope
                }, ct);
                session = _session = await AuthorizeAsync(tokens.Access, tokens.Refresh, ct);
                // a renewed refresh token replaces the saved one
                if (session.RefreshToken != saved.RefreshToken)
                    await credentials.SaveAsync(Provider, new FriendCredential { AccountId = session.Xuid, DisplayName = session.Gamertag, RefreshToken = session.RefreshToken }, CancellationToken.None);
            }
            using var document = await GetPeopleAsync(session, ct);
            var (friends, presence) = ParsePeople(document.RootElement);
            return new FriendSourceResult(Provider, session.Xuid, FriendListState.Complete, friends, presence, ListIncluded: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            _session = null;
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateXboxReconnect"));
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
        { return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission")); }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException)
        { return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable")); }
    }

    private async Task<(string Access, string Refresh)> RequestMsaTokensAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://login.live.com/oauth20_token.srf") { Content = new FormUrlEncodedContent(form) };
        using var document = await SendJsonAsync(request, ct);
        var root = document.RootElement;
        var access = Text(root, "access_token");
        var refresh = Text(root, "refresh_token");
        if (access.Length == 0 || refresh.Length == 0) throw new HttpRequestException("Microsoft no devolvió una sesión.", null, HttpStatusCode.Unauthorized);
        return (access, refresh);
    }

    private async Task<XboxSession> AuthorizeAsync(string msaAccess, string refresh, CancellationToken ct)
    {
        using var user = new HttpRequestMessage(HttpMethod.Post, "https://user.auth.xboxlive.com/user/authenticate")
        {
            Content = Json(new
            {
                RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT",
                Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "t=" + msaAccess }
            })
        };
        user.Headers.Add("x-xbl-contract-version", "1");
        string userToken;
        using (var userDocument = await SendJsonAsync(user, ct)) userToken = Text(userDocument.RootElement, "Token");
        if (userToken.Length == 0) throw new HttpRequestException("Xbox no devolvió el token de usuario.", null, HttpStatusCode.Unauthorized);
        using var xsts = new HttpRequestMessage(HttpMethod.Post, "https://xsts.auth.xboxlive.com/xsts/authorize")
        {
            Content = Json(new { RelyingParty = "http://xboxlive.com", TokenType = "JWT", Properties = new { SandboxId = "RETAIL", UserTokens = new[] { userToken } } })
        };
        xsts.Headers.Add("x-xbl-contract-version", "1");
        using var xstsDocument = await SendJsonAsync(xsts, ct);
        return ParseXsts(xstsDocument.RootElement, refresh);
    }

    internal static XboxSession ParseXsts(JsonElement root, string refresh)
    {
        var token = Text(root, "Token");
        var claims = root.GetProperty("DisplayClaims").GetProperty("xui")[0];
        var uhs = Text(claims, "uhs");
        var xuid = Text(claims, "xid");
        if (token.Length == 0 || uhs.Length == 0) throw new HttpRequestException("Xbox no autorizó la sesión.", null, HttpStatusCode.Unauthorized);
        var notAfter = DateTimeOffset.TryParse(Text(root, "NotAfter"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry)
            ? expiry : DateTimeOffset.UtcNow.AddHours(4);
        return new XboxSession(xuid.Length == 0 ? "me" : xuid, Text(claims, "gtg"), uhs, token, notAfter, refresh);
    }

    private async Task<JsonDocument> GetPeopleAsync(XboxSession session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://peoplehub.xboxlive.com/users/me/people/social/decoration/detail,preferredColor,presenceDetail");
        request.Headers.Add("x-xbl-contract-version", "5");
        request.Headers.TryAddWithoutValidation("Authorization", $"XBL3.0 x={session.UserHash};{session.XstsToken}");
        request.Headers.AcceptLanguage.ParseAdd(LocalizationService.CurrentCode);
        return await SendJsonAsync(request, ct);
    }

    internal static (IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence) ParsePeople(JsonElement root)
    {
        if (!root.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Xbox no devolvió una lista de amigos.");
        var friends = new List<FriendIdentity>();
        var states = new List<FriendPresence>();
        foreach (var person in people.EnumerateArray())
        {
            var xuid = Text(person, "xuid");
            // the people the account follows, as the Xbox app lists its friends
            if (xuid.Length is 0 or > 24 || !xuid.All(char.IsAsciiDigit)) continue;
            var gamertag = new[] { Text(person, "modernGamertag"), Text(person, "gamertag"), Text(person, "displayName") }.FirstOrDefault(name => name.Length > 0) ?? xuid;
            var picture = Text(person, "displayPicRaw");
            var avatar = Uri.TryCreate(picture, UriKind.Absolute, out var pictureUri) && pictureUri.Scheme == Uri.UriSchemeHttps
                ? pictureUri.AbsoluteUri + (pictureUri.Query.Contains("w=", StringComparison.OrdinalIgnoreCase) ? "" : (pictureUri.Query.Length > 0 ? "&" : "?") + "w=208&h=208")
                : null;
            friends.Add(new FriendIdentity(FriendProviders.Xbox, xuid, gamertag, avatar, "https://www.xbox.com/play/user/" + Uri.EscapeDataString(gamertag)));
            states.Add(ParsePresence(person, xuid));
        }
        return (friends, states);
    }

    private static FriendPresence ParsePresence(JsonElement person, string xuid)
    {
        var online = Text(person, "presenceState").Equals("Online", StringComparison.OrdinalIgnoreCase);
        DateTimeOffset? lastSeen = DateTimeOffset.TryParse(Text(person, "lastSeenDateTimeUtc"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var seen) ? seen : null;
        if (!online) return new FriendPresence(FriendProviders.Xbox, xuid, FriendAvailability.Offline, LastOnlineUtc: lastSeen);
        string? game = null, gameId = null, detail = null, device = null;
        if (person.TryGetProperty("presenceDetails", out var details) && details.ValueKind == JsonValueKind.Array)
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
        return new FriendPresence(FriendProviders.Xbox, xuid, game is null ? FriendAvailability.Online : FriendAvailability.Playing, game, gameId,
            detail, DateTimeOffset.UtcNow, DeviceName(device));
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
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Xbox respondió HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024) throw new InvalidOperationException("La respuesta de Xbox supera el tamaño previsto.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct);
    }

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static string Text(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
