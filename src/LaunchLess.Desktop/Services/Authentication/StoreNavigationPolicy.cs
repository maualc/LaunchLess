using LaunchLess.Desktop.Models.Authentication;

namespace LaunchLess.Desktop.Services.Authentication;

public static class StoreNavigationPolicy
{
    private static readonly IReadOnlyDictionary<string, HashSet<string>> FederatedHosts = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["EPIC"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "accounts.google.com", "appleid.apple.com", "www.facebook.com", "login.live.com",
            "login.microsoftonline.com", "id.sonyentertainmentnetwork.com", "accounts.nintendo.com"
        },
        ["GOG"] = new(StringComparer.OrdinalIgnoreCase) { "accounts.google.com", "www.facebook.com" },
        ["EA"] = new(StringComparer.OrdinalIgnoreCase) { "accounts.google.com", "www.facebook.com", "appleid.apple.com" },
        ["UBISOFT"] = new(StringComparer.OrdinalIgnoreCase) { "accounts.google.com", "www.facebook.com", "appleid.apple.com" },
        ["ROCKSTAR"] = new(StringComparer.OrdinalIgnoreCase) { "accounts.google.com", "login.live.com", "id.sonyentertainmentnetwork.com" },
        ["BATTLENET"] = new(StringComparer.OrdinalIgnoreCase) { "accounts.google.com", "www.facebook.com", "appleid.apple.com" }
    };

    public static StoreNavigationDecision Classify(
        string provider,
        Uri? destination,
        Func<Uri, bool>? isAuthorizationCallback = null)
    {
        if (destination is null || !destination.IsAbsoluteUri || destination.UserInfo.Length > 0)
            return StoreNavigationDecision.Reject;

        if (isAuthorizationCallback?.Invoke(destination) == true)
            return StoreNavigationDecision.CaptureAuthorization;

        if (destination.Scheme != Uri.UriSchemeHttps || !HasDefaultPort(destination))
            return StoreNavigationDecision.Reject;

        if (IsProviderHost(provider, destination.Host))
            return StoreNavigationDecision.AllowOfficialPage;

        return FederatedHosts.TryGetValue(provider, out var hosts) && hosts.Contains(destination.Host)
            ? StoreNavigationDecision.OpenVerifiedFederatedPopup
            : StoreNavigationDecision.Reject;
    }

    public static bool IsProviderHost(string provider, string host)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(host)) return false;
        // the sign-ins of the friends of Xbox (a Microsoft account) and PlayStation span several domains of their owners
        string[]? roots = provider.ToUpperInvariant() switch
        {
            "XBOX" => ["live.com", "microsoft.com", "microsoftonline.com", "xbox.com", "msauth.net", "msftauth.net"],
            "PLAYSTATION" => ["sony.com", "playstation.com", "sonyentertainmentnetwork.com"],
            // the sign-ins of the account libraries of EA, Ubisoft and Battle.net, and Rockstar friends
            "EA" => ["ea.com"],
            "UBISOFT" => ["ubisoft.com", "ubi.com"],
            "ROCKSTAR" => ["rockstargames.com"],
            "BATTLENET" => ["battle.net", "blizzard.com"],
            _ => null
        };
        if (roots is not null)
            return roots.Any(candidate => host.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith('.' + candidate, StringComparison.OrdinalIgnoreCase));
        var root = provider.ToUpperInvariant() switch
        {
            "EPIC" => "epicgames.com",
            "STEAM" => "steampowered.com",
            "GOG" => "gog.com",
            "AMAZON" => "amazon.com",
            _ => null
        };
        if (root is null) return false;
        return host.Equals(root, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith('.' + root, StringComparison.OrdinalIgnoreCase)
            || provider.Equals("Steam", StringComparison.OrdinalIgnoreCase)
                && (host.Equals("steamcommunity.com", StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasDefaultPort(Uri uri) => uri.IsDefaultPort || uri.Port == 443;
}
