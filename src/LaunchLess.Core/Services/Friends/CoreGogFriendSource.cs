using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Cross-platform GOG friend source reading friend identities from <c>chat.gog.com</c>
/// and online status batches from <c>presence.gog.com</c>.
/// </summary>
public sealed class CoreGogFriendSource(Func<CancellationToken, Task<CoreGogWebAccess?>> readAccess, HttpClient http) : ICoreFriendSource
{
    public const int PresenceBatchSize = 200;
    private CoreGogWebAccess? _access;

    public string Provider => CoreFriendProviders.Gog;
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
                    return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateGogReconnect"));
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
                return await ReadWithAsync(_access, mode, known, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _access = null;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission"));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
            }
        }

        return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateGogReconnect"));
    }

    private async Task<FriendSourceResult> ReadWithAsync(
        CoreGogWebAccess access,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        IReadOnlyList<FriendIdentity> friends = [];
        if (listIncluded)
        {
            using var list = await GetJsonAsync(new Uri($"https://chat.gog.com/users/{Uri.EscapeDataString(access.UserId)}/friends"), access, ct).ConfigureAwait(false);
            friends = ParseFriends(list.RootElement);
        }

        var ids = (listIncluded ? friends.Select(f => f.ExternalId) : known.Select(a => a.ExternalId)).ToArray();
        var online = new HashSet<string>(StringComparer.Ordinal);
        var statesRead = false;
        try
        {
            foreach (var batch in ids.Chunk(PresenceBatchSize))
            {
                using var statuses = await GetJsonAsync(new Uri("https://presence.gog.com/statuses?user_id=" + string.Join(',', batch)), access, ct).ConfigureAwait(false);
                online.UnionWith(ParseOnline(statuses.RootElement));
            }
            statesRead = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { }

        var presence = ids.Select(id => new FriendPresence(
            Provider,
            id,
            !statesRead ? FriendAvailability.Unknown : online.Contains(id) ? FriendAvailability.Online : FriendAvailability.Offline,
            LastOnlineUtc: online.Contains(id) ? DateTimeOffset.UtcNow : null)).ToArray();

        return new FriendSourceResult(Provider, access.UserId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CoreGogWebAccess access, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GOG responded with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > 4 * 1024 * 1024)
            throw new InvalidOperationException("GOG response exceeds expected size.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct).ConfigureAwait(false);
    }

    internal static IReadOnlyList<FriendIdentity> ParseFriends(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("GOG did not return a friend list.");
        }

        var friends = new List<FriendIdentity>();
        foreach (var item in items.EnumerateArray())
        {
            var user = item.TryGetProperty("user", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : item;
            var id = CoreGogWebAccess.ReadId(user, "user_id") is { Length: > 0 } userId ? userId : CoreGogWebAccess.ReadId(user, "id");
            if (!CoreGogWebAccess.IsValidUserId(id))
                continue;

            var name = CoreGogWebAccess.ReadText(user, "username");
            string? avatar = null;
            foreach (var holder in new[] { "images", "avatar" })
            {
                if (avatar is null && user.TryGetProperty(holder, out var images) && images.ValueKind == JsonValueKind.Object)
                {
                    foreach (var size in new[] { "medium_2x", "large", "medium" })
                    {
                        if (avatar is null && Https(CoreGogWebAccess.ReadText(images, size)) is { } url)
                            avatar = url;
                    }
                }
            }

            var since = long.TryParse(CoreGogWebAccess.ReadId(item, "date_created"), NumberStyles.None, CultureInfo.InvariantCulture, out var created) && created > 0
                ? DateTimeOffset.FromUnixTimeSeconds(created)
                : (DateTimeOffset?)null;

            friends.Add(new FriendIdentity(
                CoreFriendProviders.Gog,
                id,
                name.Length == 0 ? id : name,
                avatar,
                name.Length == 0 ? null : "https://www.gog.com/u/" + Uri.EscapeDataString(name),
                since));
        }

        return friends;
    }

    internal static IEnumerable<string> ParseOnline(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var item in items.EnumerateArray())
        {
            var id = CoreGogWebAccess.ReadId(item, "user_id");
            if (id.Length > 0 && CoreGogWebAccess.IsValidUserId(id))
                yield return id;
        }
    }

    private static string? Https(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal))
            value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
    }
}
