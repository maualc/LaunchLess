namespace LaunchLess.Desktop.Services.Storefronts;

internal static class StoreLogoAssets
{
    public static string? AssetFor(string? store) => store?.Trim().ToLowerInvariant() switch
    {
        "steam" => "steam",
        "epic" or "epic games" or "epic games store" => "epicgames",
        "gog" or "gog.com" => "gogdotcom",
        "ea" => "ea",
        "ubisoft" => "ubisoft",
        "rockstar" => "rockstargames",
        "battlenet" => "battledotnet",
        "xbox" or "microsoft store" or "pc game pass" => "xbox",
        "itch" or "itch.io" => "itchdotio",
        "playstation" or "playstation store" => "playstation",
        "humble" or "humble store" or "humble bundle" => "humblebundle",
        "green man gaming" or "gmg" => "greenmangaming",
        _ => null
    };
}
