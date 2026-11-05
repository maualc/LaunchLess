using LauncherLess.Desktop.Models.Authentication;

namespace LauncherLess.Desktop.Services.Authentication;

public static class StoreNavigationPolicy
{
    private static readonly IReadOnlyDictionary<string, HashSet<string>> FederatedHosts = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
    {
        ["EPIC"] = new(StringComparer.OrdinalIgnoreCase)
        {
            "accounts.google.com", "appleid.apple.com", "www.facebook.com", "login.live.com",
            "login.microsoftonline.com", "id.sonyentertainmentnetwork.com", "accounts.nintendo.com"
        },
        ["GOG"] = new(StringComparer.OrdinalIgnoreCase) { "accounts.google.com", "www.facebook.com" }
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
