using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace LaunchLess.Core.Services.Steam;

internal sealed partial class CoreSteamCommunityFriendsClient(HttpClient? http = null)
{
    private const int MaximumPageBytes = 8 * 1024 * 1024;
    private static readonly Uri Community = new("https://steamcommunity.com");

    public async Task<IReadOnlyList<CoreSteamPlayerSummary>> ReadAsync(CoreSteamWebSession session, CancellationToken ct)
    {
        if (!CoreSteamCredentialStore.IsValidSteamId64(session.AccountId))
            throw new CoreSteamConnectionRequiredException("Steam did not provide a valid account ID.");

        var cookies = new CookieContainer();
        var hasLoginSecure = false;
        foreach (var cookie in session.CommunityCookies.Where(CoreSteamCommunityCookie.IsValid))
        {
            if (cookie.Name.Equals("steamLoginSecure", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.UnescapeDataString(cookie.Value).StartsWith(session.AccountId + "||", StringComparison.Ordinal))
                    continue;
                hasLoginSecure = true;
            }
            try { cookies.Add(Community, new Cookie(cookie.Name, cookie.Value, cookie.Path) { Secure = true }); }
            catch (CookieException) { }
        }
        if (!hasLoginSecure && !string.IsNullOrWhiteSpace(session.AuthorizationToken))
        {
            var token = session.AuthorizationToken.Trim();
            var value = token.Contains("||", StringComparison.Ordinal) || token.Contains("%7C%7C", StringComparison.OrdinalIgnoreCase)
                ? token
                : $"{session.AccountId}%7C%7C{Uri.EscapeDataString(token)}";
            try { cookies.Add(Community, new Cookie("steamLoginSecure", value, "/") { Secure = true }); }
            catch (CookieException) { }
        }

        using var owned = http is null ? new HttpClient(new HttpClientHandler
        {
            CookieContainer = cookies,
            MaxAutomaticRedirections = 3
        })
        {
            MaxResponseContentBufferSize = MaximumPageBytes,
            Timeout = TimeSpan.FromSeconds(15)
        } : null;
        using var response = await (http ?? owned!).GetAsync(
            new Uri(Community, $"/profiles/{session.AccountId}/friends/?l=english"), ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is { } finalUri
            && (finalUri.Scheme != Uri.UriSchemeHttps || finalUri.IdnHost != Community.IdnHost))
            throw new InvalidOperationException("Steam redirected away from Steam Community.");

        return Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), session.AccountId);
    }

    internal static IReadOnlyList<CoreSteamPlayerSummary> Parse(string html, string accountId)
    {
        var page = new HtmlDocument();
        page.LoadHtml(html);
        var profile = ProfileData().Match(html);
        if (!profile.Success)
            throw new CoreSteamConnectionRequiredException("Steam Community requires a new sign-in.");
        using var metadata = JsonDocument.Parse(profile.Groups[1].Value);
        if (!metadata.RootElement.TryGetProperty("steamid", out var owner)
            || owner.ValueKind != JsonValueKind.String || owner.GetString() != accountId)
            throw new CoreSteamConnectionRequiredException("Steam Community returned a different account.");

        var list = page.GetElementbyId("friends_list");
        var friendCount = FriendCount().Match(html);
        if (!friendCount.Success
            || !int.TryParse(friendCount.Groups[1].Value, CultureInfo.InvariantCulture, out var expectedCount))
            throw new InvalidOperationException("Steam Community did not return a complete friend list.");
        if (list is null)
        {
            if (expectedCount == 0) return [];
            throw new InvalidOperationException("Steam Community did not return a complete friend list.");
        }

        var friends = new Dictionary<string, CoreSteamPlayerSummary>(StringComparer.Ordinal);
        foreach (var row in list.Descendants("div").Where(node => node.HasClass("friend_block_v2")))
        {
            var id = row.GetAttributeValue("data-steamid", "");
            if (!CoreSteamCredentialStore.IsValidSteamId64(id)) continue;
            var content = row.Descendants("div").FirstOrDefault(node => node.HasClass("friend_block_content"));
            var name = string.Concat(content?.ChildNodes.TakeWhile(node => node.Name != "br")
                .Select(node => node.InnerText) ?? []);
            var game = HtmlEntity.DeEntitize(row.Descendants("span")
                .FirstOrDefault(node => node.HasClass("friend_game_link"))?.InnerText ?? "").Trim();
            var avatar = row.Descendants("img").FirstOrDefault()?.GetAttributeValue("src", "");
            friends.TryAdd(id, new CoreSteamPlayerSummary(
                id,
                HtmlEntity.DeEntitize(name).Trim(),
                Uri.TryCreate(avatar, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? avatar : null,
                new Uri(Community, $"/profiles/{id}/").AbsoluteUri,
                row.HasClass("online") || row.HasClass("in-game") ? 1 : 0,
                0,
                null,
                game.Length > 0 ? game : null,
                null));
        }

        if (friends.Count != expectedCount)
            throw new InvalidOperationException("Steam Community did not return a complete friend list.");
        return friends.Values.ToArray();
    }

    [GeneratedRegex(@"\bvar\s+g_rgProfileData\s*=\s*(\{[^\r\n]*\});", RegexOptions.CultureInvariant)]
    private static partial Regex ProfileData();

    [GeneratedRegex(@"\bvar\s+g_rgCounts\s*=\s*\{[^\r\n]*?""cFriends""\s*:\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex FriendCount();
}
