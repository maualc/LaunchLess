namespace LauncherLess.Desktop.Services.Offers;

internal static class OfferUrlPolicy
{
    public static bool IsTrustedOfferUrl(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = uri.IdnHost;
        if (IsStoreDomain(host, "gog.com") || IsStoreDomain(host, "isthereanydeal.com")
            || IsStoreDomain(host, "gamerpower.com") || IsStoreDomain(host, "greenmangaming.com")
            || IsStoreDomain(host, "humblebundle.com") || IsStoreDomain(host, "steampowered.com")
            || IsStoreDomain(host, "epicgames.com") || IsStoreDomain(host, "xbox.com") || IsStoreDomain(host, "microsoft.com") || IsStoreDomain(host, "playstation.com")
            || host.Equals("itad.link", StringComparison.OrdinalIgnoreCase)) return true;

        if (host.Equals("greenmangaming.sjv.io", StringComparison.OrdinalIgnoreCase))
            return HasApprovedAffiliateDestination(uri, "greenmangaming.com");
        if (host.Equals("humblebundleinc.sjv.io", StringComparison.OrdinalIgnoreCase))
            return HasApprovedAffiliateDestination(uri, "humblebundle.com");

        return false;
    }

    public static bool IsTrustedStoreProductUrl(Uri uri, string storeId)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var storeDomain = storeId switch
        {
            "gmg" => "greenmangaming.com",
            "humble" => "humblebundle.com",
            _ => string.Empty
        };
        if (storeDomain.Length == 0) return false;

        if (IsStoreDomain(uri.IdnHost, storeDomain)) return true;
        var affiliateHost = storeId switch
        {
            "gmg" => "greenmangaming.sjv.io",
            "humble" => "humblebundleinc.sjv.io",
            _ => string.Empty
        };
        return uri.IdnHost.Equals(affiliateHost, StringComparison.OrdinalIgnoreCase)
            && HasApprovedAffiliateDestination(uri, storeDomain);
    }

    public static bool IsTrustedStoreImageUrl(Uri uri, string storeId)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        return storeId switch
        {
            "gmg" => IsStoreDomain(uri.IdnHost, "greenmangaming.com") || IsStoreDomain(uri.IdnHost, "gmgcdn.com"),
            "humble" => IsStoreDomain(uri.IdnHost, "humblebundle.com"),
            "steam" => IsStoreDomain(uri.IdnHost, "steamstatic.com") || IsStoreDomain(uri.IdnHost, "steamcontent.com"),
            "epic" => IsStoreDomain(uri.IdnHost, "epicgames.com"),
            _ => false
        };
    }

    public static bool IsTrustedOfferImageUrl(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        return IsStoreDomain(uri.IdnHost, "steamstatic.com")
            || IsStoreDomain(uri.IdnHost, "steamcontent.com")
            || IsStoreDomain(uri.IdnHost, "epicgames.com");
    }

    private static bool HasApprovedAffiliateDestination(Uri uri, string storeDomain)
    {
        var destination = ReadQueryParameter(uri, "u");
        return Uri.TryCreate(destination, UriKind.Absolute, out var target)
            && target.Scheme == Uri.UriSchemeHttps
            && target.Port == 443
            && string.IsNullOrEmpty(target.UserInfo)
            && IsStoreDomain(target.IdnHost, storeDomain);
    }

    private static string? ReadQueryParameter(Uri uri, string name)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var key = separator < 0 ? part : part[..separator];
            if (!Uri.UnescapeDataString(key).Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = separator < 0 ? string.Empty : part[(separator + 1)..];
            try { return Uri.UnescapeDataString(value.Replace("+", "%20", StringComparison.Ordinal)); }
            catch (UriFormatException) { return null; }
        }
        return null;
    }

    private static bool IsStoreDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
