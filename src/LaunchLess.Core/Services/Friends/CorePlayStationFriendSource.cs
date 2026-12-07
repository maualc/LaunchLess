using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Web;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>PlayStation Network sign-in constants for OAuth authorization.</summary>
public static class CorePlayStationAuthorization
{
    public const string ClientId = "09515159-7237-4370-9b40-3806e67c0891";
    public const string Scope = "psn:mobile.v2.core psn:clientapp";
    public const string RedirectUri = "com.scee.psxandroid.scecompcall://redirect";
    internal const string BasicAuthorization = "MDk1MTUxNTktNzIzNy00MzcwLTliNDAtMzgwNmU2N2MwODkxOnVjUGprYTV0bnRCMktxc1A=";
    public static readonly Uri AuthorizeEndpoint = new("https://ca.account.sony.com/api/authz/v3/oauth/authorize");
    public static readonly Uri TokenEndpoint = new("https://ca.account.sony.com/api/authz/v3/oauth/token");

    public static Uri LoginUri => new(AuthorizeEndpoint.AbsoluteUri + "?access_type=offline&client_id=" + ClientId
        + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri) + "&response_type=code&scope=" + Uri.EscapeDataString(Scope)
        + "&service_entity=urn:service-entity:psn&ui=pr&smcid=psapp&PlatformPrivacyWs1=minimal&elements_visibility=no_aclink&service_logo=ps");

    public static bool TryGetCode(Uri callback, out string code)
    {
        code = string.Empty;
        if (!callback.IsAbsoluteUri || !callback.AbsoluteUri.StartsWith(RedirectUri, StringComparison.OrdinalIgnoreCase))
            return false;
        var value = HttpUtility.ParseQueryString(callback.Query)["code"];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048) return false;
        code = value;
        return true;
    }
}

public sealed record CorePlayStationSession(
    string AccountId,
    string OnlineId,
    string AccessToken,
    DateTimeOffset ExpiresAtUtc,
    string RefreshToken,
    DateTimeOffset RefreshExpiresAtUtc)
{
    public override string ToString() => $"CorePlayStationSession {{ AccountId = {AccountId}, OnlineId = {OnlineId} }}";
}

/// <summary>
/// Cross-platform PlayStation Network friend source reading friends, profiles, and basic presences
/// using encrypted refresh tokens stored in <see cref="CoreFriendCredentialStore"/>.
/// </summary>
public sealed class CorePlayStationFriendSource(CoreFriendCredentialStore credentials, HttpClient http) : ICoreFriendSource
{
    private const string Users = "https://m.np.playstation.com/api/userProfile/v1/internal/users/";
    public const int BatchSize = 100;
    private CorePlayStationSession? _session;
    private DateTimeOffset _profilesReadAtUtc = DateTimeOffset.MinValue;

    public string Provider => CoreFriendProviders.PlayStation;
    public bool Experimental => true;

    public async Task<CorePlayStationSession> ConnectWithCodeAsync(string code, CancellationToken ct = default)
    {
        var session = await RequestTokensAsync(new Dictionary<string, string>
        {
            ["code"] = code,
            ["redirect_uri"] = CorePlayStationAuthorization.RedirectUri,
            ["grant_type"] = "authorization_code",
            ["token_format"] = "jwt"
        }, null, ct).ConfigureAwait(false);
        session = await IdentifyAsync(session, ct).ConfigureAwait(false);
        await SaveAsync(session, ct).ConfigureAwait(false);
        return _session = session;
    }

    /// <summary>Completes a sign-in from the session cookie of sony.com (NPSSO), exchanged once and never persisted.</summary>
    public async Task<CorePlayStationSession> ConnectWithNpssoAsync(string npsso, CancellationToken ct = default)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var request = new HttpRequestMessage(HttpMethod.Get,
            CorePlayStationAuthorization.AuthorizeEndpoint.AbsoluteUri + "?access_type=offline&client_id="
            + CorePlayStationAuthorization.ClientId + "&redirect_uri=" + Uri.EscapeDataString(CorePlayStationAuthorization.RedirectUri)
            + "&response_type=code&scope=" + Uri.EscapeDataString(CorePlayStationAuthorization.Scope));
        request.Headers.TryAddWithoutValidation("Cookie", "npsso=" + npsso);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (response.Headers.Location is not { } location
            || !CorePlayStationAuthorization.TryGetCode(location.IsAbsoluteUri ? location : new Uri(CorePlayStationAuthorization.AuthorizeEndpoint, location), out var code))
        {
            throw new HttpRequestException("PlayStation did not authorize the session.", null, HttpStatusCode.Unauthorized);
        }
        return await ConnectWithCodeAsync(code, ct).ConfigureAwait(false);
    }

    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        _session = null;
        await credentials.RemoveAsync(Provider, ct).ConfigureAwait(false);
    }

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        try
        {
            var session = _session;
            if (session is null || session.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                var saved = await credentials.GetAsync(Provider, ct).ConfigureAwait(false);
                if (saved is null)
                {
                    _session = null;
                    return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
                }
                if (saved.RefreshExpiresAtUtc <= DateTimeOffset.UtcNow)
                    return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStatePlayStationReconnect"));

                session = await RequestTokensAsync(new Dictionary<string, string>
                {
                    ["refresh_token"] = saved.RefreshToken,
                    ["grant_type"] = "refresh_token",
                    ["token_format"] = "jwt",
                    ["scope"] = CorePlayStationAuthorization.Scope
                }, saved, ct).ConfigureAwait(false);
                await SaveAsync(session, CancellationToken.None).ConfigureAwait(false);
                _session = session;
            }
            return await ReadWithAsync(session, mode, known, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
        {
            _session = null;
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStatePlayStationReconnect"));
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.PrivateList, LocalizationService.TranslateKey("FriendsStatePlayStationPrivate"));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
        }
    }

    private async Task<FriendSourceResult> ReadWithAsync(
        CorePlayStationSession session,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        var friends = new List<FriendIdentity>();
        IReadOnlyList<string> ids;
        if (listIncluded)
        {
            var list = new List<string>();
            for (var offset = 0; offset < 5000;)
            {
                using var page = await GetJsonAsync(session, Users + "me/friends?limit=1000&offset=" + offset.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                var (accounts, next) = ParseFriendIds(page.RootElement);
                list.AddRange(accounts);
                if (next is not { } nextOffset || nextOffset <= offset || accounts.Count == 0) break;
                offset = nextOffset;
            }
            ids = list.Distinct(StringComparer.Ordinal).ToArray();
            var knownById = known.ToDictionary(account => account.ExternalId, StringComparer.Ordinal);
            var everyone = DateTimeOffset.UtcNow - _profilesReadAtUtc > TimeSpan.FromHours(6);
            var profiles = await ReadProfilesAsync(session, everyone ? ids : ids.Where(id => !knownById.ContainsKey(id)).ToArray(), ct).ConfigureAwait(false);
            if (everyone) _profilesReadAtUtc = DateTimeOffset.UtcNow;
            foreach (var id in ids)
            {
                if (profiles.TryGetValue(id, out var profile))
                    friends.Add(new FriendIdentity(Provider, id, profile.OnlineId, profile.Avatar, "https://profile.playstation.com/" + Uri.EscapeDataString(profile.OnlineId)));
                else if (knownById.TryGetValue(id, out var previous))
                    friends.Add(new FriendIdentity(Provider, id, previous.DisplayName, previous.AvatarUrl, previous.ProfileUrl));
            }
        }
        else
        {
            ids = known.Select(account => account.ExternalId).ToArray();
        }

        var presence = await ReadPresenceAsync(session, ids, ct).ConfigureAwait(false);
        return new FriendSourceResult(Provider, session.AccountId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task<Dictionary<string, (string OnlineId, string? Avatar)>> ReadProfilesAsync(
        CorePlayStationSession session,
        IReadOnlyList<string> ids,
        CancellationToken ct)
    {
        var profiles = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        foreach (var batch in ids.Chunk(BatchSize))
        {
            try
            {
                using var document = await GetJsonAsync(session, Users + "profiles?accountIds=" + string.Join(',', batch), ct).ConfigureAwait(false);
                var read = ParseProfiles(document.RootElement, batch);
                foreach (var (id, profile) in read) profiles[id] = profile;
                continue;
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed) { }

            foreach (var id in batch.Take(40))
            {
                using var document = await GetJsonAsync(session, Users + id + "/profiles", ct).ConfigureAwait(false);
                if (ParseProfile(document.RootElement) is { } profile) profiles[id] = profile;
            }
        }
        return profiles;
    }

    private async Task<IReadOnlyList<FriendPresence>> ReadPresenceAsync(
        CorePlayStationSession session,
        IReadOnlyList<string> ids,
        CancellationToken ct)
    {
        var states = new Dictionary<string, FriendPresence>(StringComparer.Ordinal);
        var read = false;
        try
        {
            foreach (var batch in ids.Chunk(BatchSize))
            {
                using var document = await GetJsonAsync(
                    session,
                    Users + "basicPresences?type=primary&platforms=PS4,PS5,MOBILE_APP,PSPC&withOwnGameTitleInfo=true&accountIds=" + string.Join(',', batch),
                    ct).ConfigureAwait(false);
                foreach (var state in ParsePresences(document.RootElement)) states[state.ExternalId] = state;
            }
            read = true;
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden) { }

        return ids.Select(id => states.TryGetValue(id, out var state)
            ? state
            : new FriendPresence(Provider, id, read ? FriendAvailability.Offline : FriendAvailability.Unknown)).ToArray();
    }

    internal static (IReadOnlyList<string> Accounts, int? Next) ParseFriendIds(JsonElement root)
    {
        if (!root.TryGetProperty("friends", out var friends) || friends.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("PlayStation did not return a friend list.");
        var ids = friends.EnumerateArray()
            .Select(id => id.ValueKind == JsonValueKind.String ? id.GetString() ?? string.Empty : id.GetRawText())
            .Where(IsAccountId)
            .ToArray();
        int? next = root.TryGetProperty("nextOffset", out var offset) && offset.TryGetInt32(out var value) ? value : null;
        return (ids, next);
    }

    internal static IEnumerable<(string Id, (string OnlineId, string? Avatar) Profile)> ParseProfiles(JsonElement root, IReadOnlyList<string> requested)
    {
        if (!root.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array) yield break;
        var index = 0;
        foreach (var item in profiles.EnumerateArray())
        {
            var id = Text(item, "accountId") is { Length: > 0 } own ? own : index < requested.Count ? requested[index] : string.Empty;
            index++;
            if (IsAccountId(id) && ParseProfile(item) is { } profile) yield return (id, profile);
        }
    }

    internal static (string OnlineId, string? Avatar)? ParseProfile(JsonElement item)
    {
        var onlineId = Text(item, "onlineId");
        if (onlineId.Length == 0) return null;
        string? avatar = null;
        var best = -1;
        if (item.TryGetProperty("avatars", out var avatars) && avatars.ValueKind == JsonValueKind.Array)
        {
            foreach (var picture in avatars.EnumerateArray())
            {
                var rank = Text(picture, "size") switch { "xl" => 4, "l" => 3, "m" => 2, "s" => 1, _ => 0 };
                if (rank > best && Uri.TryCreate(Text(picture, "url"), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
                {
                    avatar = url.AbsoluteUri;
                    best = rank;
                }
            }
        }
        return (onlineId, avatar);
    }

    internal static IEnumerable<FriendPresence> ParsePresences(JsonElement root)
    {
        var list = root.TryGetProperty("basicPresences", out var many) && many.ValueKind == JsonValueKind.Array
            ? many.EnumerateArray().ToArray()
            : root.TryGetProperty("basicPresence", out var one) && one.ValueKind == JsonValueKind.Object
                ? [one]
                : [];
        foreach (var item in list)
        {
            var id = Text(item, "accountId");
            if (!IsAccountId(id)) continue;
            yield return ParsePresence(item, id);
        }
    }

    internal static FriendPresence ParsePresence(JsonElement item, string id)
    {
        var platform = item.TryGetProperty("primaryPlatformInfo", out var primary) && primary.ValueKind == JsonValueKind.Object ? primary : default;
        var status = platform.ValueKind == JsonValueKind.Object ? Text(platform, "onlineStatus") : Text(item, "onlineStatus");
        var device = platform.ValueKind == JsonValueKind.Object ? Text(platform, "platform") : Text(item, "platform");
        var last = platform.ValueKind == JsonValueKind.Object ? Text(platform, "lastOnlineDate") : Text(item, "lastOnlineDate");
        DateTimeOffset? lastOnline = DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var seen) ? seen : null;
        var online = status.Equals("online", StringComparison.OrdinalIgnoreCase)
            || Text(item, "availability").Equals("availableToPlay", StringComparison.OrdinalIgnoreCase);
        if (!online)
            return new FriendPresence(CoreFriendProviders.PlayStation, id, FriendAvailability.Offline, LastOnlineUtc: lastOnline);

        string? game = null, gameId = null;
        if (item.TryGetProperty("gameTitleInfoList", out var games) && games.ValueKind == JsonValueKind.Array)
        {
            foreach (var title in games.EnumerateArray())
            {
                game = Text(title, "titleName") is { Length: > 0 } name ? name : null;
                gameId = Text(title, "npTitleId") is { Length: > 0 } npId ? npId : null;
                if (Text(title, "format") is { Length: > 0 } format) device = format;
                if (game is not null) break;
            }
        }

        return new FriendPresence(
            CoreFriendProviders.PlayStation,
            id,
            game is null ? FriendAvailability.Online : FriendAvailability.Playing,
            game,
            gameId,
            null,
            DateTimeOffset.UtcNow,
            device.ToUpperInvariant() switch { "PS5" => "PS5", "PS4" => "PS4", "PSPC" => "PC", _ => null });
    }

    private async Task<CorePlayStationSession> RequestTokensAsync(
        Dictionary<string, string> form,
        CoreFriendCredential? previous,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, CorePlayStationAuthorization.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", CorePlayStationAuthorization.BasicAuthorization);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"PlayStation responded with HTTP {(int)response.StatusCode}.", null,
                response.StatusCode is HttpStatusCode.BadRequest ? HttpStatusCode.Unauthorized : response.StatusCode);
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = document.RootElement;
        var access = Text(root, "access_token");
        var refresh = Text(root, "refresh_token");
        if (access.Length == 0 || refresh.Length == 0)
            throw new HttpRequestException("PlayStation did not return a session.", null, HttpStatusCode.Unauthorized);
        var expires = root.TryGetProperty("expires_in", out var seconds) && seconds.TryGetInt64(out var value) ? value : 3600;
        var refreshExpires = root.TryGetProperty("refresh_token_expires_in", out var refreshSeconds) && refreshSeconds.TryGetInt64(out var refreshValue)
            ? DateTimeOffset.UtcNow.AddSeconds(refreshValue)
            : DateTimeOffset.UtcNow.AddDays(60);
        var accountId = previous?.AccountId is { Length: > 0 } known ? known : AccountFromToken(Text(root, "id_token")) ?? AccountFromToken(access) ?? "me";
        return new CorePlayStationSession(accountId, previous?.DisplayName ?? string.Empty, access, DateTimeOffset.UtcNow.AddSeconds(expires), refresh, refreshExpires);
    }

    private async Task<CorePlayStationSession> IdentifyAsync(CorePlayStationSession session, CancellationToken ct)
    {
        try
        {
            using var document = await GetJsonAsync(session, Users + "me/profiles", ct).ConfigureAwait(false);
            return ParseProfile(document.RootElement) is { } profile ? session with { OnlineId = profile.OnlineId } : session;
        }
        catch (HttpRequestException) { return session; }
    }

    private Task SaveAsync(CorePlayStationSession session, CancellationToken ct) =>
        credentials.SaveAsync(Provider, new CoreFriendCredential
        {
            AccountId = session.AccountId,
            DisplayName = session.OnlineId,
            RefreshToken = session.RefreshToken,
            RefreshExpiresAtUtc = session.RefreshExpiresAtUtc
        }, ct);

    private async Task<JsonDocument> GetJsonAsync(CorePlayStationSession session, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
        request.Headers.AcceptLanguage.ParseAdd(LocalizationService.CurrentCode);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PlayStation responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new InvalidOperationException("PlayStation response exceeds maximum expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct).ConfigureAwait(false);
    }

    internal static string? AccountFromToken(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            foreach (var claim in new[] { "account_id", "sub" })
            {
                var value = document.RootElement.TryGetProperty(claim, out var field)
                    ? field.ValueKind == JsonValueKind.String ? field.GetString() : field.ValueKind == JsonValueKind.Number ? field.GetRawText() : null
                    : null;
                if (value is not null && IsAccountId(value)) return value;
            }
        }
        catch (Exception error) when (error is FormatException or JsonException) { }
        return null;
    }

    private static bool IsAccountId(string? value) =>
        value is { Length: > 0 and <= 24 } && value.All(char.IsAsciiDigit);

    private static string Text(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
