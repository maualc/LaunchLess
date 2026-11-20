using LauncherLess.Desktop.Models.Epic;
using System.Globalization;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Epic;

public sealed record EpicFriendAccount(string AccountId, string DisplayName, string? AvatarUrl, DateTimeOffset? FriendSinceUtc);

public sealed record EpicFriendPresence(string AccountId, string Status, string? GameTitle, string? GameId, string? Activity);

// The friends of the Epic account. These services have no public documentation: they are the ones the Epic Games Launcher uses
// and answer the launcher's session, which LauncherLess already holds for the library.
public sealed partial class EpicApiClient
{
    public static readonly Uri FriendsService = new("https://friends-public-service-prod.ol.epicgames.com/");
    public static readonly Uri PresenceService = new("https://presence-public-service-prod.ol.epicgames.com/");
    public const int AccountLookupBatchSize = 100;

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
        using var request = Authorized(new Uri(PresenceService, "presence/api/v1/_/" + Uri.EscapeDataString(session.AccountId) + "/presence?circle=friends"), session);
        using var document = await SendJsonAsync(request, ct);
        return ParsePresence(document.RootElement);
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
        foreach (var circle in circles)
        {
            if (circle.ValueKind != JsonValueKind.Object || !circle.TryGetProperty("presences", out var list) || list.ValueKind != JsonValueKind.Array) continue;
            foreach (var presence in list.EnumerateArray())
            {
                var id = Text(presence, "accountId");
                if (!IsAccountId(id)) continue;
                var status = Text(presence, "status");
                string? title = null, gameId = null, activity = ActivityOf(presence);
                if (presence.TryGetProperty("perNs", out var namespaces) && namespaces.ValueKind == JsonValueKind.Array)
                    foreach (var space in namespaces.EnumerateArray())
                    {
                        if (status.Length == 0) status = Text(space, "status");
                        activity ??= ActivityOf(space);
                        if (space.TryGetProperty("conns", out var connections) && connections.ValueKind == JsonValueKind.Array)
                            foreach (var connection in connections.EnumerateArray())
                                if (connection.ValueKind == JsonValueKind.Object && connection.TryGetProperty("runningApp", out var app)
                                    && Text(app, "displayName") is { Length: > 0 } running)
                                    title ??= running;
                        var product = Text(space, "productId");
                        var ns = Text(space, "ns");
                        if (gameId is null && (product.Length > 0 || ns is { Length: > 0 } and not "_"))
                        {
                            gameId = Text(space, "appId") is { Length: > 0 } app2 ? app2 : product.Length > 0 ? product : ns;
                            title ??= ProductTitle(product.Length > 0 ? product : ns);
                        }
                    }
                presences.Add(new EpicFriendPresence(id, status, title, gameId, activity));
            }
        }
        return presences;
    }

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
        "fortnite" => "Fortnite",
        "rocketleague" or "sugar" => "Rocket League",
        "fallguys" or "fall-guys" => "Fall Guys",
        _ => null
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsAccountId(string? value) =>
        value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
}
