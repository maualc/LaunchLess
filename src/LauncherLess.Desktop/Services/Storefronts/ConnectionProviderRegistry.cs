namespace LauncherLess.Desktop.Services.Storefronts;

// This registry describes connection cards, not verified account capabilities.
public sealed record ConnectionProviderDefinition(string Id, string Name, string LogoAsset, bool ConnectionAvailable);

public static class ConnectionProviderRegistry
{
    public static IReadOnlyList<ConnectionProviderDefinition> All { get; } = Array.AsReadOnly<ConnectionProviderDefinition>(
    [
        new("Steam", "Steam", "steam", true),
        new("Epic", "Epic Games", "epicgames", true),
        new("GOG", "GOG", "gogdotcom", true),
        new("EA", "EA", "ea", false),
        new("Ubisoft", "Ubisoft Connect", "ubisoft", false),
        new("Rockstar", "Rockstar Games", "rockstargames", false),
        new("Amazon", "Amazon Games", "amazon", false)
    ]);
}
