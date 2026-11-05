using LauncherLess.Desktop.Services.Authentication;

namespace LauncherLess.Desktop.Services.Storefronts;

public sealed record StorefrontDefinition(string Id, string Name, Uri Home, Uri Login)
{
    public static IReadOnlyList<StorefrontDefinition> All { get; } =
    [
        new("Steam", "Steam", new("https://store.steampowered.com/"), new("https://store.steampowered.com/login/")),
        new("Epic", "Epic Games", new("https://store.epicgames.com/"), Epic.EpicAuthenticationService.IntegratedLoginUri),
        new("GOG", "GOG", new("https://www.gog.com/"), new("https://www.gog.com/account/")),
        new("Amazon", "Amazon Games", new("https://gaming.amazon.com/"), new("https://www.amazon.com/ap/signin"))
    ];

    public static StorefrontDefinition Get(string id) => All.FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Tienda no compatible.", nameof(id));

    public bool Owns(Uri uri) => IsWebUri(uri) && StoreNavigationPolicy.IsProviderHost(Id, uri.IdnHost);

    public static bool IsWebUri(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true }
        && uri.UserInfo.Length == 0 && uri.AbsoluteUri.Length <= 16_384;
}

public static class StorefrontNavigationService
{
    // Resolve the actual destination, never the offer's claimed provider or an affiliate query parameter.
    public static StorefrontDefinition? Resolve(Uri uri) => StorefrontDefinition.All.FirstOrDefault(s => s.Owns(uri));
}
