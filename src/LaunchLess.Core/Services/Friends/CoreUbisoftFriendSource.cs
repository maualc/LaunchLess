using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Cross-platform Ubisoft Connect web session shared between
/// <see cref="CoreUbisoftFriendSource"/> and <see cref="Achievements.CoreUbisoftAchievementProvider"/>.
/// </summary>
public sealed record CoreUbisoftWebSession(
    string UserId,
    string Name,
    string Ticket,
    string SessionId,
    string? RememberMeTicket = null,
    DateTimeOffset? ExpiresAtUtc = null)
{
    public override string ToString() => $"CoreUbisoftWebSession {{ UserId = {UserId}, Name = {Name} }}";
    public bool HasTicket => !string.IsNullOrWhiteSpace(Ticket) && !string.IsNullOrWhiteSpace(SessionId);
    public bool IsTicketFresh(DateTimeOffset nowUtc, TimeSpan margin) =>
        HasTicket && (ExpiresAtUtc is null || ExpiresAtUtc.Value > nowUtc + margin);
}

/// <summary>
/// Cross-platform Ubisoft Connect friend source reading UbiServices friends, profiles, and online statuses.
/// </summary>
public sealed class CoreUbisoftFriendSource(
    Func<CancellationToken, Task<CoreUbisoftWebSession?>> readSession,
    HttpClient http,
    Func<CoreUbisoftWebSession, CancellationToken, Task>? onSessionUpdated = null,
    Func<CancellationToken, Task>? onSessionInvalidated = null) : ICoreFriendSource
{
    internal const string SignInApplication = "b8fde481-327d-4031-85ce-7c10a202a700";
    internal const string DesktopClientApplication = "f68a4bb5-608a-4ff2-8123-be8ef797e0a6";
    internal static readonly string[] LibraryApplications =
    [
        DesktopClientApplication,
        "82b650c0-6cb3-40c0-9f41-25a53b62b206"
    ];

    internal const string FriendsV2Url = "https://public-ubiservices.ubi.com/v2/profiles/me/friends";
    internal const string FriendsV3Url = "https://public-ubiservices.ubi.com/v3/profiles/me/friends";
    internal const string MsrFriendsV2Url = "https://msr-public-ubiservices.ubi.com/v2/profiles/me/friends";
    internal const string ProfilesUrl = "https://public-ubiservices.ubi.com/v3/profiles?profileIds=";
    internal const string OnlineStatusesUrl = "https://public-ubiservices.ubi.com/v1/users/onlineStatuses?userIds=";
    internal const string SessionsUrl = "https://public-ubiservices.ubi.com/v3/profiles/sessions";

    internal static readonly string[] FriendsApplications =
    [
        "314d4fef-e568-454a-ae06-43e3bece12a6",
        "39baebad-39e5-4552-8c25-2c9b919064e2",
        "e06033f4-28a4-43fb-8313-6c2d882bc4a6",
        SignInApplication,
        .. LibraryApplications
    ];

    public const int BatchSize = 50;

    private sealed record ActiveSession(
        string UserId,
        string ApplicationId,
        string Ticket,
        string SessionId,
        DateTimeOffset ExpiresAtUtc,
        string? RememberMeTicket = null,
        string? DisplayName = null);

    private ActiveSession? _active;

    public string Provider => CoreFriendProviders.Ubisoft;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_active is null || _active.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                CoreUbisoftWebSession? web;
                try { web = await readSession(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (UnauthorizedAccessException)
                {
                    return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateUbisoftReconnect"));
                }
                catch (Exception)
                {
                    return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
                }

                if (web is null)
                    return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);

                try
                {
                    return await ReadWithWebSessionAsync(web, mode, known, ct).ConfigureAwait(false);
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized)
                {
                    _active = null;
                    if (attempt == 0 && onSessionInvalidated is not null)
                    {
                        await onSessionInvalidated(ct).ConfigureAwait(false);
                        continue;
                    }
                    return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateUbisoftReconnect"));
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
                {
                    return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission"));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
                {
                    return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
                }
            }

            try
            {
                return await ReadWithActiveAsync(_active, mode, known, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized && attempt == 0)
            {
                _active = null;
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized)
            {
                _active = null;
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateUbisoftReconnect"));
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
            }
        }

        return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateUbisoftReconnect"));
    }

    private async Task<FriendSourceResult> ReadWithWebSessionAsync(
        CoreUbisoftWebSession web,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        HttpRequestException? lastAuthFailure = null;
        var current = web;
        var hasUsableTicket = current.IsTicketFresh(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        foreach (var application in FriendsApplications)
        {
            if (hasUsableTicket)
            {
                var direct = new ActiveSession(current.UserId, application, current.Ticket, current.SessionId, current.ExpiresAtUtc ?? DateTimeOffset.UtcNow.AddHours(2), current.RememberMeTicket, current.Name);
                try
                {
                    var result = await ReadWithActiveAsync(direct, mode, known, ct).ConfigureAwait(false);
                    _active = direct;
                    return result;
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    lastAuthFailure = error;
                }

                if (await TryExchangeSessionAsync(application, "Ubi_v1 t=" + current.Ticket, null, current.UserId, ct).ConfigureAwait(false) is { } exchanged)
                {
                    try
                    {
                        var result = await ReadWithActiveAsync(exchanged, mode, known, ct).ConfigureAwait(false);
                        _active = exchanged;
                        return result;
                    }
                    catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        lastAuthFailure = error;
                    }
                }
            }

            if (current.RememberMeTicket is { Length: > 0 } remember
                && await TryExchangeSessionAsync(application, "rm_v1 t=" + remember, new { rememberMe = true }, current.UserId, ct).ConfigureAwait(false) is { } renewed)
            {
                current = current with
                {
                    UserId = renewed.UserId,
                    Name = renewed.DisplayName is { Length: > 0 } name ? name : current.Name,
                    Ticket = renewed.Ticket,
                    SessionId = renewed.SessionId,
                    RememberMeTicket = renewed.RememberMeTicket is { Length: > 0 } rotated ? rotated : remember,
                    ExpiresAtUtc = renewed.ExpiresAtUtc
                };
                hasUsableTicket = true;
                if (onSessionUpdated is not null)
                    await onSessionUpdated(current, ct).ConfigureAwait(false);
                try
                {
                    var result = await ReadWithActiveAsync(renewed, mode, known, ct).ConfigureAwait(false);
                    _active = renewed;
                    return result;
                }
                catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    lastAuthFailure = error;
                }
            }
        }

        throw lastAuthFailure ?? new HttpRequestException("Ubisoft did not authorize reading friends.", null, HttpStatusCode.Unauthorized);
    }

    private async Task<FriendSourceResult> ReadWithActiveAsync(
        ActiveSession session,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        var friends = new List<FriendIdentity>();
        var inlinePresence = new Dictionary<string, FriendPresence>(StringComparer.OrdinalIgnoreCase);

        if (listIncluded)
        {
            using var document = await GetFriendsDocumentAsync(session, ct).ConfigureAwait(false);
            var (parsed, embeddedPresence) = ParseFriends(document.RootElement);
            foreach (var state in embeddedPresence) inlinePresence[state.ExternalId] = state;

            var missingNames = parsed
                .Where(friend => string.IsNullOrWhiteSpace(friend.DisplayName) || friend.DisplayName == friend.ExternalId)
                .Select(friend => friend.ExternalId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var resolvedNames = missingNames.Length > 0
                ? await ReadProfileNamesAsync(session, missingNames, ct).ConfigureAwait(false)
                : [];

            foreach (var friend in parsed)
            {
                var name = resolvedNames.TryGetValue(friend.ExternalId, out var resolved) && resolved.Length > 0
                    ? resolved
                    : friend.DisplayName;
                friends.Add(friend with { DisplayName = name });
            }
        }

        var ids = (listIncluded ? friends.Select(friend => friend.ExternalId) : known.Select(account => account.ExternalId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var presence = await ReadPresenceAsync(session, ids, inlinePresence, ct).ConfigureAwait(false);
        return new FriendSourceResult(Provider, session.UserId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task<JsonDocument> GetFriendsDocumentAsync(ActiveSession session, CancellationToken ct)
    {
        HttpRequestException? lastFailure = null;
        foreach (var url in new[] { FriendsV2Url, FriendsV3Url, MsrFriendsV2Url })
        {
            try { return await GetJsonAsync(url, session, ct).ConfigureAwait(false); }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Gone or HttpStatusCode.Forbidden)
            {
                lastFailure = error;
            }
        }

        throw lastFailure ?? new HttpRequestException("Ubisoft did not allow reading the friend list.", null, HttpStatusCode.Forbidden);
    }

    private async Task<Dictionary<string, string>> ReadProfileNamesAsync(ActiveSession session, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var batch in ids.Chunk(BatchSize))
            {
                using var document = await GetJsonAsync(ProfilesUrl + Uri.EscapeDataString(string.Join(',', batch)), session, ct).ConfigureAwait(false);
                foreach (var (id, name) in ParseProfiles(document.RootElement))
                    names[id] = name;
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException) { }
        return names;
    }

    private async Task<IReadOnlyList<FriendPresence>> ReadPresenceAsync(
        ActiveSession session,
        IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, FriendPresence> inlinePresence,
        CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var states = new Dictionary<string, FriendPresence>(inlinePresence, StringComparer.OrdinalIgnoreCase);
        var statusesRead = false;
        try
        {
            foreach (var batch in ids.Chunk(BatchSize))
            {
                using var document = await GetJsonAsync(OnlineStatusesUrl + Uri.EscapeDataString(string.Join(',', batch)), session, ct).ConfigureAwait(false);
                foreach (var state in ParseOnlineStatuses(document.RootElement))
                    states[state.ExternalId] = state;
            }
            statusesRead = true;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException) { }

        return ids.Select(id => states.TryGetValue(id, out var state)
            ? state
            : new FriendPresence(Provider, id, statusesRead ? FriendAvailability.Offline : FriendAvailability.Unknown)).ToArray();
    }

    private async Task<ActiveSession?> TryExchangeSessionAsync(
        string application,
        string authorization,
        object? body,
        string expectedUserId,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SessionsUrl)
        {
            Content = new StringContent(body is null ? "{}" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        AddHeaders(request, application, authorization, null);
        try
        {
            using var document = await SendJsonAsync(request, ct).ConfigureAwait(false);
            var root = document.RootElement;
            var ticket = Text(root, "ticket");
            var sessionId = Text(root, "sessionId");
            if (ticket.Length == 0 || sessionId.Length == 0) return null;
            var userId = FirstNonEmpty(Text(root, "userId"), Text(root, "profileId"), expectedUserId);
            var remember = Text(root, "rememberMeTicket");
            var displayName = Text(root, "nameOnPlatform");
            var expires = DateTimeOffset.TryParse(Text(root, "expiration"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var exp)
                ? exp
                : DateTimeOffset.UtcNow.AddHours(2);
            return new ActiveSession(userId, application, ticket, sessionId, expires,
                remember.Length > 0 ? remember : null, displayName.Length > 0 ? displayName : null);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, ActiveSession session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddHeaders(request, session.ApplicationId, "Ubi_v1 t=" + session.Ticket, session.SessionId);
        return await SendJsonAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Ubisoft responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new InvalidOperationException("Ubisoft response exceeds maximum expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, ct).ConfigureAwait(false);
    }

    private static void AddHeaders(HttpRequestMessage request, string applicationId, string authorization, string? sessionId)
    {
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Add("Ubi-AppId", applicationId);
        if (!string.IsNullOrWhiteSpace(sessionId)) request.Headers.Add("Ubi-SessionId", sessionId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Origin", "https://connect.ubisoft.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://connect.ubisoft.com/");
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
    }

    internal static (IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence) ParseFriends(JsonElement root)
    {
        JsonElement list;
        if (root.ValueKind == JsonValueKind.Array) list = root;
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("friends", out var entries) && entries.ValueKind == JsonValueKind.Array) list = entries;
        else throw new InvalidOperationException("Ubisoft did not return a friend list.");

        var friends = new List<FriendIdentity>();
        var presence = new List<FriendPresence>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var state = FirstNonEmpty(Text(item, "state"), Text(item, "relation"));
            if (!IsAcceptedFriendState(state)) continue;

            var id = FirstNonEmpty(Text(item, "pid"), Text(item, "profileId"), Text(item, "userId"), Text(item, "id"));
            if (!IsValidId(id)) continue;

            var name = FirstNonEmpty(Text(item, "nameOnPlatform"), Text(item, "username"), Text(item, "displayName"));
            var avatar = Https(Text(item, "avatarUrl")) ?? AvatarUrlFor(id);
            DateTimeOffset? since = DateTimeOffset.TryParse(
                FirstNonEmpty(Text(item, "lastModified"), Text(item, "since"), Text(item, "createdAt")),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var modified)
                ? modified
                : null;
            friends.Add(new FriendIdentity(CoreFriendProviders.Ubisoft, id, name.Length == 0 ? id : name, avatar, FriendSinceUtc: since));

            if (item.TryGetProperty("onlineStatuses", out var embedded) && embedded.ValueKind == JsonValueKind.Array)
            {
                if (ParseStatusList(id, embedded) is { } embeddedState) presence.Add(embeddedState);
            }
        }

        return (friends, presence);
    }

    internal static IEnumerable<(string ProfileId, string Name)> ParseProfiles(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var profile in profiles.EnumerateArray())
        {
            var id = FirstNonEmpty(Text(profile, "profileId"), Text(profile, "userId"));
            var name = FirstNonEmpty(Text(profile, "nameOnPlatform"), Text(profile, "username"));
            if (IsValidId(id) && name.Length > 0) yield return (id, name);
        }
    }

    internal static IEnumerable<FriendPresence> ParseOnlineStatuses(JsonElement root)
    {
        JsonElement list;
        if (root.ValueKind == JsonValueKind.Array) list = root;
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("onlineStatuses", out var entries) && entries.ValueKind == JsonValueKind.Array) list = entries;
        else yield break;

        var grouped = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var id = FirstNonEmpty(Text(entry, "userId"), Text(entry, "profileId"));
            if (!IsValidId(id)) continue;
            if (!grouped.TryGetValue(id, out var bucket)) grouped[id] = bucket = [];
            bucket.Add(entry);
        }

        foreach (var (id, entries) in grouped)
        {
            var best = entries.Select(entry => ParseSingleOnlineStatus(id, entry))
                .OrderByDescending(state => state.Availability)
                .First();
            yield return best;
        }
    }

    private static FriendPresence? ParseStatusList(string id, JsonElement entries)
    {
        FriendPresence? best = null;
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var candidate = ParseSingleOnlineStatus(id, entry);
            if (best is null || candidate.Availability > best.Availability) best = candidate;
        }
        return best;
    }

    private static FriendPresence ParseSingleOnlineStatus(string id, JsonElement entry)
    {
        var raw = FirstNonEmpty(Text(entry, "onlineStatus"), Text(entry, "status")).Trim().ToLowerInvariant();
        var availability = raw switch
        {
            "" => FriendAvailability.Unknown,
            "offline" or "invisible" or "unavailable" => FriendAvailability.Offline,
            "away" or "idle" => FriendAvailability.Away,
            "dnd" or "busy" or "donotdisturb" or "do_not_disturb" => FriendAvailability.Busy,
            "ingame" or "playing" => FriendAvailability.Playing,
            _ => FriendAvailability.Online
        };

        string? gameTitle = null, gameId = null, detail = null, platform = null;
        if (Text(entry, "spaceId") is { Length: > 0 } directSpace)
            gameId = "uplay-space:" + directSpace;
        if (Text(entry, "applicationName") is { Length: > 0 } directApp && !IsUbisoftClientName(directApp))
            gameTitle = directApp;
        if (Text(entry, "richPresence") is { Length: > 0 } directDetail)
            detail = directDetail;
        if (Text(entry, "platformType") is { Length: > 0 } directPlatform)
            platform = MapPlatform(directPlatform);

        if (entry.TryGetProperty("connections", out var connections) && connections.ValueKind == JsonValueKind.Array)
        {
            foreach (var connection in connections.EnumerateArray())
            {
                if (connection.ValueKind != JsonValueKind.Object) continue;
                var space = Text(connection, "spaceId");
                var appName = FirstNonEmpty(Text(connection, "applicationName"), Text(connection, "name"));
                if (appName.Length > 0 && !IsUbisoftClientName(appName))
                {
                    gameTitle ??= appName;
                    if (space.Length > 0) gameId ??= "uplay-space:" + space;
                    detail ??= Text(connection, "richPresence") is { Length: > 0 } rich ? rich : null;
                }
                else if (space.Length > 0 && gameId is null && !IsUbisoftClientSpace(space))
                {
                    gameId = "uplay-space:" + space;
                }
                platform ??= MapPlatform(Text(connection, "platformType"));
            }
        }

        if (availability >= FriendAvailability.Away && (gameTitle is not null || gameId is not null))
            availability = FriendAvailability.Playing;

        DateTimeOffset? lastOnline = DateTimeOffset.TryParse(Text(entry, "lastModified"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var modified)
            ? modified
            : availability >= FriendAvailability.Away ? DateTimeOffset.UtcNow : null;

        return new FriendPresence(
            CoreFriendProviders.Ubisoft,
            id,
            availability,
            availability == FriendAvailability.Playing ? gameTitle : null,
            availability == FriendAvailability.Playing ? gameId : null,
            availability == FriendAvailability.Playing ? detail : null,
            lastOnline,
            platform);
    }

    internal static string AvatarUrlFor(string profileId) =>
        $"https://ubisoft-avatars.akamaized.net/{Uri.EscapeDataString(profileId)}/default_256_256.png";

    private static bool IsAcceptedFriendState(string state)
    {
        if (string.IsNullOrWhiteSpace(state)) return true;
        var normalized = state.Trim().ToLowerInvariant();
        return normalized is "friends" or "friend" or "accepted";
    }

    private static bool IsUbisoftClientName(string name) =>
        name.Equals("Ubisoft Connect", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Ubisoft Connect PC", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Uplay", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Uplay PC", StringComparison.OrdinalIgnoreCase);

    private static bool IsUbisoftClientSpace(string spaceId) =>
        spaceId.Equals("e17be87d-2996-4f3b-97c4-19bb2dae2933", StringComparison.OrdinalIgnoreCase);

    private static string? MapPlatform(string platform) => platform.Trim().ToLowerInvariant() switch
    {
        "uplay" or "pc" => "PC",
        "psn" or "ps4" or "ps5" => "PlayStation",
        "xbl" or "xbox" => "Xbox",
        "switch" => "Switch",
        _ => null
    };

    private static string? Https(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static string Text(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static bool IsValidId(string value) =>
        value.Length is > 0 and <= 64 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
}
