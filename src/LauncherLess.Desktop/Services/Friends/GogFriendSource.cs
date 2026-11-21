using LauncherLess.Desktop.Models.Friends;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LauncherLess.Desktop.Services.Friends;

/// <summary>The access gog.com gives its own pages: the account and a short-lived token.</summary>
public sealed record GogWebAccess(string UserId, string AccessToken, DateTimeOffset ExpiresAtUtc);

// GOG friends with the access of the saved GOG sign-in. Experimental: GOG documents none of these services (the friends list of
// GOG GALAXY's chat and the list of who is online), and they only tell who is online, not what they play.
public sealed class GogFriendSource(Func<CancellationToken, Task<GogWebAccess?>> readAccess, HttpClient http) : IFriendSource
{
    public const int PresenceBatchSize = 200;
    private GogWebAccess? _access;

    public string Provider => FriendProviders.Gog;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (_access is null || _access.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                try { _access = await readAccess(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (ProviderConnectionRequiredException) { return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateGogReconnect")); }
                catch (Exception) { return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable")); }
                if (_access is null) return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
            }
            try { return await ReadWithAsync(_access, mode, known, ct); }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized && attempt == 0) { _access = null; }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Forbidden)
            { return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission")); }
            catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException)
            { return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable")); }
        }
        return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateGogReconnect"));
    }

    private async Task<FriendSourceResult> ReadWithAsync(GogWebAccess access, FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        IReadOnlyList<FriendIdentity> friends = [];
        if (listIncluded)
        {
            using var list = await GetJsonAsync(new Uri($"https://chat.gog.com/users/{access.UserId}/friends"), access, ct);
            friends = ParseFriends(list.RootElement);
        }
        var ids = (listIncluded ? friends.Select(friend => friend.ExternalId) : known.Select(account => account.ExternalId)).ToArray();
        var online = new HashSet<string>(StringComparer.Ordinal);
        var statesRead = false;
        try
        {
            foreach (var batch in ids.Chunk(PresenceBatchSize))
            {
                using var statuses = await GetJsonAsync(new Uri("https://presence.gog.com/statuses?user_id=" + string.Join(',', batch)), access, ct);
                online.UnionWith(ParseOnline(statuses.RootElement));
            }
            statesRead = true;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException) { }
        var presence = ids.Select(id => new FriendPresence(Provider, id,
            !statesRead ? FriendAvailability.Unknown : online.Contains(id) ? FriendAvailability.Online : FriendAvailability.Offline,
            LastOnlineUtc: online.Contains(id) ? DateTimeOffset.UtcNow : null)).ToArray();
        return new FriendSourceResult(Provider, access.UserId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, GogWebAccess access, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"GOG respondió HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 4 * 1024 * 1024) throw new InvalidOperationException("La respuesta de GOG supera el tamaño previsto.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct);
    }

    public static GogWebAccess? ParseWebAccess(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("isLoggedIn", out var logged) || logged.ValueKind != JsonValueKind.True) return null;
        var id = Id(root, "userId");
        var token = Text(root, "accessToken");
        if (!IsUserId(id) || token.Length is 0 or > 4096) return null;
        var seconds = root.TryGetProperty("accessTokenExpires", out var expires) && expires.TryGetInt64(out var value) && value > 0 ? value : 600;
        return new GogWebAccess(id, token, DateTimeOffset.UtcNow.AddSeconds(Math.Min(seconds, 3600)));
    }

    internal static IReadOnlyList<FriendIdentity> ParseFriends(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("GOG no devolvió una lista de amigos.");
        var friends = new List<FriendIdentity>();
        foreach (var item in items.EnumerateArray())
        {
            var user = item.TryGetProperty("user", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : item;
            var id = Id(user, "user_id") is { Length: > 0 } userId ? userId : Id(user, "id");
            if (!IsUserId(id)) continue;
            var name = Text(user, "username");
            string? avatar = null;
            foreach (var holder in new[] { "images", "avatar" })
                if (avatar is null && user.TryGetProperty(holder, out var images) && images.ValueKind == JsonValueKind.Object)
                    foreach (var size in new[] { "medium_2x", "large", "medium" })
                        if (avatar is null && Https(Text(images, size)) is { } url) avatar = url;
            var since = long.TryParse(Id(item, "date_created"), NumberStyles.None, CultureInfo.InvariantCulture, out var created) && created > 0
                ? DateTimeOffset.FromUnixTimeSeconds(created) : (DateTimeOffset?)null;
            friends.Add(new FriendIdentity(FriendProviders.Gog, id, name.Length == 0 ? id : name, avatar,
                name.Length == 0 ? null : "https://www.gog.com/u/" + Uri.EscapeDataString(name), since));
        }
        return friends;
    }

    internal static IEnumerable<string> ParseOnline(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in items.EnumerateArray())
            if (Id(item, "user_id") is { Length: > 0 } id && IsUserId(id)) yield return id;
    }

    private static string? Https(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }

    private static string Text(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Id(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : ""
            : "";

    private static bool IsUserId(string value) => value.Length is > 0 and <= 24 && value.All(char.IsAsciiDigit);
}
