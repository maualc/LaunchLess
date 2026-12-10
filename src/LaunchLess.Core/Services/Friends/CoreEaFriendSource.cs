using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Short-lived EA web access token and account identity shared between
/// <see cref="CoreEaFriendSource"/> and <see cref="Achievements.CoreEaAchievementProvider"/>.
/// </summary>
public sealed record CoreEaWebAccess(string AccountId, string AccessToken, DateTimeOffset ExpiresAtUtc, string? PlayerPsd = null)
{
    public override string ToString() => $"CoreEaWebAccess {{ AccountId = {AccountId}, ExpiresAtUtc = {ExpiresAtUtc:O} }}";
}

/// <summary>
/// Cross-platform EA friend source reading EA Juno GraphQL with REST fallback.
/// </summary>
public sealed class CoreEaFriendSource(Func<CancellationToken, Task<CoreEaWebAccess?>> readAccess, HttpClient http) : ICoreFriendSource
{
    internal const string GraphQlUrl = "https://service-aggregation-layer.juno.ea.com/graphql";
    internal const string RestFriendsUrlTemplate = "https://friends.gs.ea.com/friends/2/users/{0}/friends";
    private const int PageSize = 100;
    private const int MaximumPages = 50;
    private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(12);

    private static readonly string[] FriendsQueries =
    [
        """
        query {
          me {
            friends {
              items {
                player {
                  pd
                  psd
                  displayName
                  uniqueName
                  avatar {
                    medium {
                      path
                    }
                  }
                }
              }
            }
          }
        }
        """,
        """
        query {
          me {
            friends(paging: { limit: 100 }) {
              items {
                player {
                  pd
                  displayName
                  uniqueName
                  avatar {
                    medium {
                      path
                    }
                  }
                }
              }
            }
          }
        }
        """,
        """
        query {
          me {
            friends {
              items {
                player {
                  pd
                  displayName
                }
              }
            }
          }
        }
        """
    ];

    private CoreEaWebAccess? _access;

    public string Provider => CoreFriendProviders.EA;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_access is null || _access.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                try { _access = await readAccess(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (UnauthorizedAccessException)
                {
                    return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEaReconnect"));
                }
                catch (Exception)
                {
                    return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
                }

                if (_access is null)
                    return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
            }

            try
            {
                return await ReadWithAsync(_access, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized && attempt == 0)
            {
                _access = null;
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEaReconnect"));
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

        return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEaReconnect"));
    }

    private async Task<FriendSourceResult> ReadWithAsync(CoreEaWebAccess access, CancellationToken ct)
    {
        Exception? lastSchemaFailure = null;
        foreach (var query in FriendsQueries)
        {
            try
            {
                var (friends, presence) = await ReadGraphQlAsync(access, query, ct).ConfigureAwait(false);
                return new FriendSourceResult(Provider, access.AccountId, FriendListState.Complete, friends, presence, ListIncluded: true);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) { throw; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is InvalidOperationException or JsonException or HttpRequestException or OperationCanceledException)
            {
                lastSchemaFailure = error;
            }
        }

        try
        {
            var restUrl = new Uri(string.Format(CultureInfo.InvariantCulture, RestFriendsUrlTemplate, Uri.EscapeDataString(access.AccountId)));
            using var document = await GetJsonAsync(restUrl, access, ct).ConfigureAwait(false);
            var (friends, presence) = ParseRestFriends(document.RootElement);
            return new FriendSourceResult(Provider, access.AccountId, FriendListState.Complete, friends, presence, ListIncluded: true);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            throw lastSchemaFailure ?? error;
        }
    }

    private async Task<(IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence)> ReadGraphQlAsync(
        CoreEaWebAccess access,
        string query,
        CancellationToken ct)
    {
        var friends = new Dictionary<string, FriendIdentity>(StringComparer.Ordinal);
        var presence = new Dictionary<string, FriendPresence>(StringComparer.Ordinal);
        var paginated = query.Contains("$offset", StringComparison.Ordinal);
        var offset = 0;
        var seenOffsets = new HashSet<int>();

        for (var page = 0; page < MaximumPages; page++)
        {
            if (!seenOffsets.Add(offset)) break;
            object? variables = paginated ? new Dictionary<string, object?> { ["limit"] = PageSize, ["offset"] = offset } : null;
            using var document = await PostGraphQlAsync(access, query, variables, ct).ConfigureAwait(false);
            var parsed = ParseGraphQlPage(document.RootElement, access.AccountId);
            foreach (var friend in parsed.Friends) friends[friend.ExternalId] = friend;
            foreach (var state in parsed.Presence) presence[state.ExternalId] = state;

            if (!paginated || parsed.Friends.Count == 0) break;
            if (parsed.NextOffset is { } nextOffset && nextOffset > offset)
            {
                offset = nextOffset;
                continue;
            }
            if (parsed.TotalCount is { } total && friends.Count < total && parsed.Friends.Count >= PageSize)
            {
                offset += parsed.Friends.Count;
                continue;
            }
            break;
        }

        return (friends.Values.ToArray(), presence.Values.ToArray());
    }

    private async Task<JsonDocument> PostGraphQlAsync(CoreEaWebAccess access, string query, object? variables, CancellationToken ct)
    {
        object payload = variables is null ? new { query } : new { query, variables };
        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        var document = await SendJsonAsync(request, ct).ConfigureAwait(false);
        CheckGraphQlErrors(document);
        return document;
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CoreEaWebAccess access, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await SendJsonAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestTimeout.CancelAfter(PerRequestTimeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"EA responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 8 * 1024 * 1024)
            throw new InvalidOperationException("EA response exceeds maximum expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(requestTimeout.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 48 }, requestTimeout.Token).ConfigureAwait(false);
    }

    private static void CheckGraphQlErrors(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0)
            return;
        var unauthorized = errors.EnumerateArray().Any(error =>
            error.TryGetProperty("extensions", out var extensions) && Text(extensions, "code") is "UNAUTHENTICATED");
        var forbidden = errors.EnumerateArray().Any(error =>
            error.TryGetProperty("extensions", out var extensions) && Text(extensions, "code") is "FORBIDDEN");
        document.Dispose();
        if (unauthorized) throw new HttpRequestException("The EA session expired.", null, HttpStatusCode.Unauthorized);
        if (forbidden) throw new HttpRequestException("EA denied access to friends.", null, HttpStatusCode.Forbidden);
        throw new InvalidOperationException("EA returned an error while reading friends.");
    }

    internal static (IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence, int? TotalCount, int? NextOffset)
        ParseGraphQlPage(JsonElement root, string? expectedAccountId = null)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("me", out var me) || me.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("EA did not return the active account.");
        }

        var ownerId = Id(me, "pd");
        if (!string.IsNullOrWhiteSpace(expectedAccountId) && ownerId.Length > 0
            && !string.Equals(ownerId, expectedAccountId, StringComparison.OrdinalIgnoreCase))
        {
            throw new HttpRequestException("The EA session belongs to another account.", null, HttpStatusCode.Unauthorized);
        }

        if (!me.TryGetProperty("friends", out var friendsNode))
            throw new InvalidOperationException("EA did not return a friend list.");

        JsonElement list;
        int? totalCount = null;
        int? nextOffset = null;
        if (friendsNode.ValueKind == JsonValueKind.Array)
        {
            list = friendsNode;
        }
        else if (friendsNode.ValueKind == JsonValueKind.Object)
        {
            if (friendsNode.TryGetProperty("totalCount", out var total) && total.TryGetInt32(out var count) && count >= 0)
                totalCount = count;
            if (friendsNode.TryGetProperty("next", out var next))
            {
                if (next.ValueKind == JsonValueKind.Number && next.TryGetInt32(out var nextNum)) nextOffset = nextNum;
                else if (next.ValueKind == JsonValueKind.String && int.TryParse(next.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedNext)) nextOffset = parsedNext;
            }
            if (friendsNode.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array) list = items;
            else if (friendsNode.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array) list = nodes;
            else throw new InvalidOperationException("EA did not return friend entries.");
        }
        else
        {
            throw new InvalidOperationException("EA did not return a friend list.");
        }

        var friends = new List<FriendIdentity>();
        var presence = new List<FriendPresence>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var player = item.TryGetProperty("player", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : item;
            var id = FirstNonEmpty(Id(player, "pd"), Id(item, "pd"), Id(player, "psd"), Id(player, "id"), Id(item, "userId"), Id(item, "friendUserId"));
            if (!IsValidId(id)) continue;

            var name = FirstNonEmpty(Text(player, "displayName"), Text(player, "uniqueName"), Text(player, "nickname"), Text(item, "displayName"), Text(item, "eaId"), Text(item, "EAID"));
            var avatar = ParseAvatar(player) ?? ParseAvatar(item);
            friends.Add(new FriendIdentity(CoreFriendProviders.EA, id, name.Length == 0 ? id : name, avatar));
            presence.Add(ParsePresence(item, id));
        }

        return (friends, presence, totalCount, nextOffset);
    }

    internal static (IReadOnlyList<FriendIdentity> Friends, IReadOnlyList<FriendPresence> Presence) ParseRestFriends(JsonElement root)
    {
        JsonElement list;
        if (root.ValueKind == JsonValueKind.Array) list = root;
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("friends", out var entries) && entries.ValueKind == JsonValueKind.Array) list = entries;
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("entries", out var alt) && alt.ValueKind == JsonValueKind.Array) list = alt;
        else throw new InvalidOperationException("EA did not return a friend list.");

        var friends = new List<FriendIdentity>();
        var presence = new List<FriendPresence>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var friendType = Text(item, "friendType");
            if (friendType.Length > 0 && !friendType.Equals("FRIEND", StringComparison.OrdinalIgnoreCase)) continue;
            var id = FirstNonEmpty(Id(item, "friendUserId"), Id(item, "userId"), Id(item, "pd"), Id(item, "id"));
            if (!IsValidId(id)) continue;
            var name = FirstNonEmpty(Text(item, "displayName"), Text(item, "eaId"), Text(item, "EAID"), Text(item, "personaName"), Text(item, "nickName"));
            var avatar = ParseAvatar(item);
            DateTimeOffset? since = TryParseTimestamp(item, "dateTime") ?? TryParseTimestamp(item, "timestamp");
            friends.Add(new FriendIdentity(CoreFriendProviders.EA, id, name.Length == 0 ? id : name, avatar, FriendSinceUtc: since));
            presence.Add(ParsePresence(item, id));
        }

        return (friends, presence);
    }

    internal static FriendPresence ParsePresence(JsonElement item, string id)
    {
        if (!item.TryGetProperty("presence", out var p) || p.ValueKind != JsonValueKind.Object)
            return new FriendPresence(CoreFriendProviders.EA, id, FriendAvailability.Unknown);

        var raw = FirstNonEmpty(Text(p, "availability"), Text(p, "basic"), Text(p, "status")).Trim().ToUpperInvariant();
        var gameTitle = FirstNonEmpty(Text(p, "gameTitle"), Text(p, "title"));
        var slug = FirstNonEmpty(Text(p, "gameSlug"), Text(p, "baseGameSlug"));
        var offerId = Text(p, "offerId");
        var gameId = slug.Length > 0 ? "ea-game:" + slug : offerId.Length > 0 ? offerId : null;
        var detail = Text(p, "richPresence") is { Length: > 0 } rich ? rich : null;
        var platform = Text(p, "platform") is { Length: > 0 } plat ? plat : null;

        var availability = raw switch
        {
            "" => gameTitle.Length > 0 ? FriendAvailability.Playing : FriendAvailability.Unknown,
            "OFFLINE" or "UNAVAILABLE" or "INVISIBLE" => FriendAvailability.Offline,
            "AWAY" or "XA" or "IDLE" => FriendAvailability.Away,
            "BUSY" or "DND" or "DO_NOT_DISTURB" => FriendAvailability.Busy,
            "INGAME" or "IN_GAME" or "PLAYING" => FriendAvailability.Playing,
            _ => FriendAvailability.Online
        };
        if (availability >= FriendAvailability.Away && gameTitle.Length > 0)
            availability = FriendAvailability.Playing;

        return new FriendPresence(
            CoreFriendProviders.EA,
            id,
            availability,
            availability == FriendAvailability.Playing && gameTitle.Length > 0 ? gameTitle : null,
            availability == FriendAvailability.Playing ? gameId : null,
            availability == FriendAvailability.Playing ? detail : null,
            availability >= FriendAvailability.Away ? DateTimeOffset.UtcNow : null,
            platform);
    }

    private static string? ParseAvatar(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        if (Https(Text(node, "avatarUrl")) is { } direct) return direct;
        if (node.TryGetProperty("avatar", out var avatar) && avatar.ValueKind == JsonValueKind.Object)
        {
            foreach (var size in new[] { "large", "medium", "small" })
            {
                if (avatar.TryGetProperty(size, out var sized) && sized.ValueKind == JsonValueKind.Object
                    && Https(Text(sized, "path")) is { } path)
                {
                    return path;
                }
            }
            if (Https(Text(avatar, "link")) is { } link) return link;
            if (Https(Text(avatar, "url")) is { } url) return url;
        }
        return null;
    }

    private static DateTimeOffset? TryParseTimestamp(JsonElement node, string property)
    {
        if (!node.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds) && seconds > 0)
            return seconds > 10_000_000_000L ? DateTimeOffset.FromUnixTimeMilliseconds(seconds) : DateTimeOffset.FromUnixTimeSeconds(seconds);
        if (value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return parsed;
        return null;
    }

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

    private static string Id(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number
                ? value.GetRawText()
                : value.ValueKind == JsonValueKind.String
                    ? value.GetString()?.Trim() ?? string.Empty
                    : string.Empty
            : string.Empty;

    private static bool IsValidId(string value) =>
        value.Length is > 0 and <= 64 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');
}
