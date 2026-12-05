using LaunchLess.Desktop.Services.Authentication;

namespace LaunchLess.Desktop.Services.Storefronts;

public sealed record StorefrontDefinition(string Id, string Name, Uri Home, Uri Login)
{
    public static IReadOnlyList<StorefrontDefinition> All { get; } =
    [
        new("Steam", "Steam", new("https://store.steampowered.com/"), new("https://store.steampowered.com/login/")),
        new("Epic", "Epic Games", new("https://store.epicgames.com/"), Epic.EpicAuthenticationService.IntegratedLoginUri),
        new("GOG", "GOG", new("https://www.gog.com/"), new("https://www.gog.com/account/")),
        new("PlayStation", "PlayStation Store", new("https://store.playstation.com/"), new("https://store.playstation.com/")),
        new("Xbox", "Xbox", new("https://www.xbox.com/games/browse"), new("https://www.xbox.com/games/browse")),
        new("Amazon", "Amazon Games", new("https://gaming.amazon.com/"), new("https://www.amazon.com/ap/signin"))
    ];

    internal static IReadOnlyList<StorefrontDefinition> DesktopOnly { get; } =
    [
        DesktopStore("Ubisoft", "Ubisoft Store", "https://store.ubisoft.com/"),
        DesktopStore("BattleNet", "Battle.net", "https://shop.battle.net/"),
        DesktopStore("Rockstar", "Rockstar Store", "https://store.rockstargames.com/view-all-games"),
        DesktopStore("EA", "EA", "https://www.ea.com/games")
    ];

    private static StorefrontDefinition DesktopStore(string id, string name, string url)
    {
        var home = new Uri(url);
        return new(id, name, home, home);
    }

    public static StorefrontDefinition Get(string id) => Find(id)
        ?? throw new ArgumentException("Tienda no compatible.", nameof(id));

    internal static StorefrontDefinition? Find(string id) =>
        All.Concat(DesktopOnly).FirstOrDefault(store => store.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public bool Owns(Uri uri) => IsWebUri(uri) && (Id switch
    {
        "PlayStation" => uri.IdnHost == Home.IdnHost,
        "Xbox" => uri.IdnHost is "xbox.com" or "www.xbox.com",
        "Ubisoft" or "BattleNet" or "Rockstar" or "EA" => uri.IdnHost == Home.IdnHost,
        _ => StoreNavigationPolicy.IsProviderHost(Id, uri.IdnHost)
    });

    public static bool IsWebUri(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true }
        && uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= 16_384;
}

public static class StorefrontNavigationService
{
    // Resolve the actual destination, never the offer's claimed provider or an affiliate query parameter.
    public static StorefrontDefinition? Resolve(Uri uri) => StorefrontDefinition.All.FirstOrDefault(s => s.Owns(uri));
}
