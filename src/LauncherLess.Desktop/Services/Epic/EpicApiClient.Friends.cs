using LauncherLess.Desktop.Models.Epic;
using System.Globalization;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Epic;

public sealed record EpicFriendAccount(string AccountId, string DisplayName, string? AvatarUrl, DateTimeOffset? FriendSinceUtc);

public sealed record EpicFriendPresence(string AccountId, string Status, string? GameTitle, string? GameId, string? Activity, bool IsPlaying = false);

// The friends of the Epic account. These services have no public documentation: they are the ones the Epic Games Launcher uses
// and answer the launcher's session, which LauncherLess already holds for the library.
public sealed partial class EpicApiClient
{
    public static readonly Uri FriendsService = new("https://friends-public-service-prod.ol.epicgames.com/");
    public static readonly Uri PresenceService = new("https://presence-public-service-prod.ol.epicgames.com/");
    public const int AccountLookupBatchSize = 100;
    private readonly SemaphoreSlim _presenceGate = new(1, 1);
    private EpicSession? _presenceSession;

    public async Task<IReadOnlyList<EpicFriendAccount>> GetFriendsAsync(EpicSession session, CancellationToken ct = default)
    {
        using var request = Authorized(new Uri(FriendsService, "friends/api/v1/" + Uri.EscapeDataString(session.AccountId) + "/summary"), session);
        using var document = await SendJsonAsync(request, ct);
        return ParseFriendSummary(document.RootElement);
    }

    /// <summary>Display names (and a picture of a linked account, when Epic gives one) for up to 100 accounts per request.</summary>
    public async Task<IReadOnlyDictionary<string, (string Name, string? Avatar)>> GetAccountNamesAsync(EpicSession session,
        IReadOnlyCollection<string> accountIds, CancellationToken ct = default)
    {
        var names = new Dictionary<string, (string, string?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in accountIds.Where(IsAccountId).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(AccountLookupBatchSize))
        {
            var query = string.Join("&", batch.Select(id => "accountId=" + Uri.EscapeDataString(id)));
            using var request = Authorized(new Uri(_options.AccountService, "account/api/public/account?" + query), session);
            using var document = await SendJsonAsync(request, ct);
            foreach (var (id, name, avatar) in ParseAccounts(document.RootElement)) names[id] = (name, avatar);
        }
        return names;
    }

    public async Task<IReadOnlyList<EpicFriendPresence>> GetFriendPresenceAsync(EpicSession session, CancellationToken ct = default)
    {
        var cached = Volatile.Read(ref _presenceSession);
        if (cached is not null && string.Equals(cached.AccountId, session.AccountId, StringComparison.OrdinalIgnoreCase))
        {
            var presenceSession = cached.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1)
                ? cached
                : await GetOrCreatePresenceSessionAsync(session, expiredToken: cached.AccessToken, ct);
            try { return await ReadPresenceAsync(session.AccountId, presenceSession, ct); }
            catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
            {
                if (!ReferenceEquals(presenceSession, cached))
                {
                    InvalidatePresenceSession(presenceSession.AccessToken);
                    throw new EpicApiException(EpicFailure.Permission, error.Message);
                }
                var renewed = await GetOrCreatePresenceSessionAsync(session, expiredToken: cached.AccessToken, ct);
                try { return await ReadPresenceAsync(session.AccountId, renewed, ct); }
                catch (EpicApiException retryError) when (retryError.Failure == EpicFailure.Authentication)
                {
                    InvalidatePresenceSession(renewed.AccessToken);
                    throw new EpicApiException(EpicFailure.Permission, retryError.Message);
                }
            }
        }

        try
        {
            var result = await ReadPresenceAsync(session.AccountId, session, ct);
            if (cached is not null) Interlocked.CompareExchange(ref _presenceSession, null, cached);
            return result;
        }
        catch (EpicApiException error) when (error.Failure == EpicFailure.Permission && HasPresenceClient)
        {
            var presenceSession = await GetOrCreatePresenceSessionAsync(session, expiredToken: null, ct);
            try { return await ReadPresenceAsync(session.AccountId, presenceSession, ct); }
            catch (EpicApiException presenceError) when (presenceError.Failure == EpicFailure.Authentication)
            {
                InvalidatePresenceSession(presenceSession.AccessToken);
                throw new EpicApiException(EpicFailure.Permission, presenceError.Message);
            }
        }
    }

    private bool HasPresenceClient =>
        !string.IsNullOrWhiteSpace(_options.PresenceClientId)
        && !string.IsNullOrWhiteSpace(_options.PresenceClientAuthorization);

    private async Task<IReadOnlyList<EpicFriendPresence>> ReadPresenceAsync(string accountId, EpicSession tokenSession, CancellationToken ct)
    {
        using var request = Authorized(new Uri(PresenceService, "presence/api/v1/_/" + Uri.EscapeDataString(accountId) + "/presence?circle=friends"), tokenSession);
        using var document = await SendJsonAsync(request, ct);
        return ParsePresence(document.RootElement);
    }

    private async Task<EpicSession> GetOrCreatePresenceSessionAsync(EpicSession session, string? expiredToken, CancellationToken ct)
    {
        await _presenceGate.WaitAsync(ct);
        try
        {
            var current = _presenceSession;
            if (current is not null
                && string.Equals(current.AccountId, session.AccountId, StringComparison.OrdinalIgnoreCase)
                && current.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1)
                && !string.Equals(current.AccessToken, expiredToken, StringComparison.Ordinal))
                return current;

            if (current is not null && string.Equals(current.AccessToken, expiredToken, StringComparison.Ordinal))
                _presenceSession = null;

            // `launcherAppClient2` has `presence:_:{accountId}` UPDATE only; exchange for `egs-desktop-windows` which has READ.
            var exchangePath = "account/api/oauth/exchange?consumingClientId=" + Uri.EscapeDataString(_options.PresenceClientId);
            using var exchangeRequest = Authorized(new Uri(_options.AccountService, exchangePath), session);
            using var exchangeDocument = await SendJsonAsync(exchangeRequest, ct);
            var code = Text(exchangeDocument.RootElement, "code");
            if (code.Length == 0)
                throw new EpicApiException(EpicFailure.Protocol, "Epic no devolvió un código de intercambio para consultar la presencia.");

            EpicSession presenceSession;
            try
            {
                presenceSession = await RequestSessionAsync(
                    new Dictionary<string, string>
                    {
                        ["grant_type"] = "exchange_code",
                        ["exchange_code"] = code,
                        ["token_type"] = "eg1"
                    },
                    ct,
                    clientAuthorization: _options.PresenceClientAuthorization,
                    requireRefreshToken: false);
            }
            catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
            {
                // Keep a presence-client rejection from invalidating the main launcher session.
                throw new EpicApiException(EpicFailure.Permission, error.Message);
            }

            if (!string.Equals(presenceSession.AccountId, session.AccountId, StringComparison.OrdinalIgnoreCase))
                throw new EpicApiException(EpicFailure.Permission, "Epic devolvió una sesión de presencia para otra cuenta.");

            _presenceSession = presenceSession;
            return presenceSession;
        }
        finally
        {
            _presenceGate.Release();
        }
    }

    private void InvalidatePresenceSession(string accessToken)
    {
        var current = Volatile.Read(ref _presenceSession);
        if (current is not null && string.Equals(current.AccessToken, accessToken, StringComparison.Ordinal))
            Interlocked.CompareExchange(ref _presenceSession, null, current);
    }

    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> GetFriendLastOnlineAsync(EpicSession session, CancellationToken ct = default)
    {
        using var request = Authorized(new Uri(PresenceService, "presence/api/v1/_/" + Uri.EscapeDataString(session.AccountId) + "/last-online"), session);
        using var document = await SendJsonAsync(request, ct);
        return ParseLastOnline(document.RootElement);
    }

    internal static IReadOnlyList<EpicFriendAccount> ParseFriendSummary(JsonElement root)
    {
        var friends = root.ValueKind == JsonValueKind.Array ? root
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("friends", out var list) && list.ValueKind == JsonValueKind.Array ? list
            : throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una lista de amigos incompatible.");
        var accounts = new List<EpicFriendAccount>();
        foreach (var friend in friends.EnumerateArray())
        {
            var id = Text(friend, "accountId");
            if (!IsAccountId(id)) continue;
            accounts.Add(new EpicFriendAccount(id, Text(friend, "alias"), null, ReadDate(friend, "created")));
        }
        return accounts;
    }

    internal static IEnumerable<(string Id, string Name, string? Avatar)> ParseAccounts(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) yield break;
        foreach (var account in root.EnumerateArray())
        {
            var id = Text(account, "id");
            if (!IsAccountId(id)) continue;
            var name = Text(account, "displayName");
            string? avatar = null;
            if (account.TryGetProperty("externalAuths", out var external) && external.ValueKind == JsonValueKind.Object)
                foreach (var linked in external.EnumerateObject())
                {
                    if (name.Length == 0) name = Text(linked.Value, "externalDisplayName");
                    if (avatar is null && Uri.TryCreate(Text(linked.Value, "avatar"), UriKind.Absolute, out var picture)
                        && picture.Scheme == Uri.UriSchemeHttps) avatar = picture.AbsoluteUri;
                }
            yield return (id, name, avatar);
        }
    }

    internal static IReadOnlyList<EpicFriendPresence> ParsePresence(JsonElement root)
    {
        var presences = new List<EpicFriendPresence>();
        var circles = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
        var foundFriendsCircle = false;
        foreach (var circle in circles)
        {
            if (circle.ValueKind != JsonValueKind.Object) continue;
            var circleName = Text(circle, "circle");
            if (circleName.Length > 0 && circleName != "friends") continue;
            if (!circle.TryGetProperty("presences", out var list) || list.ValueKind == JsonValueKind.Null)
            {
                if (circleName == "friends") foundFriendsCircle = true;
                continue;
            }
            if (list.ValueKind != JsonValueKind.Array) continue;
            foundFriendsCircle = true;
            foreach (var presence in list.EnumerateArray())
            {
                var id = Text(presence, "accountId");
                if (!IsAccountId(id)) continue;
                var status = Text(presence, "status");
                (string? Title, string? Id, string? Activity, int Rank) game = default;
                if (presence.TryGetProperty("perNs", out var namespaces) && namespaces.ValueKind == JsonValueKind.Array)
                    foreach (var space in namespaces.EnumerateArray())
                    {
                        var spaceStatus = Text(space, "status");
                        if (IsOffline(spaceStatus)) continue;
                        if (spaceStatus.Length > 0 && (status.Length == 0 || IsOffline(status))) status = spaceStatus;
                        var candidate = ReadGamePresence(space);
                        if (candidate.Rank > game.Rank) game = candidate;
                    }
                if (game.Rank > 0 && (status.Length == 0 || IsOffline(status))) status = "online";
                presences.Add(new EpicFriendPresence(id, status, game.Title, game.Id, game.Activity ?? ActivityOf(presence), game.Rank > 0));
            }
        }
        if (!foundFriendsCircle && circles.Length > 0)
            throw new EpicApiException(EpicFailure.Protocol, "Epic devolvió una lista de presencia incompatible.");
        return presences;
    }

    private static (string? Title, string? Id, string? Activity, int Rank) ReadGamePresence(JsonElement space)
    {
        var activity = ActivityOf(space);
        if (space.ValueKind != JsonValueKind.Object) return default;
        string? runningId = null;
        if (space.TryGetProperty("conns", out var connections) && connections.ValueKind == JsonValueKind.Array)
            foreach (var connection in connections.EnumerateArray())
            {
                if (connection.ValueKind != JsonValueKind.Object) continue;
                connection.TryGetProperty("runningApp", out var app);
                connection.TryGetProperty("props", out var properties);
                var name = NullIfEmpty(Text(app, "displayName")) ?? NullIfEmpty(Text(properties, "running_app_name"));
                var title = ReadGameTitle(name ?? "");
                var id = NullIfEmpty(Text(app, "id")) ?? NullIfEmpty(Text(properties, "running_app_id"));
                if (title is not null) return (title, id, activity, 3);
                if (name is null) runningId ??= id;
            }

        space.TryGetProperty("props", out var props);
        var product = Text(space, "productId");
        var ns = Text(space, "ns");
        var gameTitle = ReadGameTitle(Text(props, "EOS_ProductName")) ?? ReadGameTitle(Text(props, "X_NonEOS_ProductName"))
            ?? ProductTitle(product) ?? ProductTitle(ns);
        var playing = Text(props, "bIsPlaying");
        if (gameTitle is null && !playing.Equals("true", StringComparison.OrdinalIgnoreCase))
            return runningId is null ? default : (null, runningId, activity, 1);
        var gameId = IsAccountId(ns) ? ns : NullIfEmpty(Text(space, "appId")) ?? NullIfEmpty(product)
            ?? (ns == "_" ? null : NullIfEmpty(ns));
        return (gameTitle, gameId, activity, gameTitle is null ? 1 : 2);
    }

    private static bool IsOffline(string status) => status.Trim().ToLowerInvariant() is "offline" or "unavailable";

    private static string? ReadGameTitle(string name) => name.Trim().ToLowerInvariant() switch
    {
        "" or "epic games" or "epic games launcher" or "epicgameslauncher" or "launcher" => null,
        _ => name.Trim()
    };

    internal static IReadOnlyDictionary<string, DateTimeOffset> ParseLastOnline(JsonElement root)
    {
        var seen = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind != JsonValueKind.Object) return seen;
        foreach (var account in root.EnumerateObject())
        {
            if (!IsAccountId(account.Name) || account.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in account.Value.EnumerateArray())
                if (DateTimeOffset.TryParse(Text(entry, "last_online"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
                    && (!seen.TryGetValue(account.Name, out var previous) || when > previous))
                    seen[account.Name] = when;
        }
        return seen;
    }

    private static string? ActivityOf(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty("activity", out var activity)
            ? activity.ValueKind == JsonValueKind.String ? NullIfEmpty(activity.GetString())
            : activity.ValueKind == JsonValueKind.Object ? NullIfEmpty(Text(activity, "value"))
            : null
            : null;

    // Fortnite and the launcher name their products by an identifier; a readable name is better than none.
    private static string? ProductTitle(string product) => product.ToLowerInvariant() switch
    {
        "" => null,
        "fortnite" or "prod-fn" => "Fortnite",
        "rocketleague" or "sugar" => "Rocket League",
        "fallguys" or "fall-guys" => "Fall Guys",
        _ => null
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsAccountId(string? value) =>
        value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
}
