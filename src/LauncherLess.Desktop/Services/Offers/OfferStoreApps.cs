using LauncherLess.Desktop.Models.Offers;
using Microsoft.Win32;
using System.Globalization;

namespace LauncherLess.Desktop.Services.Offers;

// The desktop application of the store an offer is from, for the stores that have one. Steam, the Epic launcher and GOG Galaxy
// register an address scheme with Windows and, given the address of an offer, open its page inside themselves.
internal static class OfferStoreApps
{
    public static string NormalizeStore(string store) => store.Trim().ToLowerInvariant() switch
    {
        "gog.com" or "gog" => "GOG",
        "epic" or "epic games" or "epic games store" => "Epic",
        "steam" => "Steam",
        _ => store.Trim()
    };

    // The name of the application for the stores that have one.
    public static string? AppName(string store) => NormalizeStore(store) switch
    {
        "Steam" => "Steam",
        "Epic" => "Epic Games",
        "GOG" => "GOG Galaxy",
        _ => null
    };

    // The address that opens the offer in the application of its store, or null for a store without one (Humble, Green Man
    // Gaming) and for an offer whose page is not the store's own (a giveaway listed by a third party).
    public static string? ResolveAddress(GameOffer offer)
    {
        var page = Uri.TryCreate(offer.Url, UriKind.Absolute, out var parsed) && OfferUrlPolicy.IsTrustedOfferUrl(parsed) ? parsed : null;
        switch (NormalizeStore(offer.Store))
        {
            case "Steam":
                if (string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
                    && uint.TryParse(offer.StoreProductId, NumberStyles.None, CultureInfo.InvariantCulture, out var app) && app > 0)
                    return "steam://store/" + app.ToString(CultureInfo.InvariantCulture);
                return page is not null && IsDomain(page.IdnHost, "steampowered.com") ? "steam://openurl/" + page.AbsoluteUri : null;
            case "Epic":
                return page is not null && IsDomain(page.IdnHost, "epicgames.com") && EpicProductSlug(page) is { } slug
                    ? "com.epicgames.launcher://store/p/" + Uri.EscapeDataString(slug) : null;
            case "GOG":
                return page is not null && IsDomain(page.IdnHost, "gog.com")
                    ? "goggalaxy://openStoreUrl/" + Uri.EscapeDataString(page.AbsoluteUri) : null;
            default:
                return null;
        }
    }

    // Whether the application has registered the scheme of the address, which is what installing it does.
    public static bool IsInstalled(string address)
    {
        var separator = address.IndexOf(':');
        if (separator <= 0) return false;
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(address[..separator]);
            return key?.GetValue("URL Protocol") is not null;
        }
        catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    // store.epicgames.com/<locale>/p/<slug> (or /product/<slug>)
    private static string? EpicProductSlug(Uri page)
    {
        var segments = page.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length - 1; index++)
            if (segments[index] is "p" or "product") return segments[index + 1];
        return null;
    }

    private static bool IsDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
