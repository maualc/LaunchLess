namespace LaunchLess.Desktop.Services.Storefronts;

public sealed record ConnectionProviderDefinition(string Id, string Name, string LogoAsset, StorefrontCapability Capabilities)
{
    public bool ConnectionAvailable => Capabilities.Has(StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary);
    public bool CanOpenClient => Capabilities.Has(StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate);
}

public static class ConnectionProviderRegistry
{
    public static IReadOnlyList<ConnectionProviderDefinition> All { get; } = Array.AsReadOnly<ConnectionProviderDefinition>(
    [
        new("Steam", "Steam", "steam", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.RemotePlaytime | StorefrontCapability.Achievements | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("Epic", "Epic Games", "epicgames", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.RemotePlaytime | StorefrontCapability.Achievements | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("GOG", "GOG", "gogdotcom", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.RemotePlaytime | StorefrontCapability.Achievements | StorefrontCapability.LaunchLessManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("BattleNet", "Battle.net", "battledotnet", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("Xbox", "Xbox", "xbox", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.RemotePlaytime | StorefrontCapability.Achievements | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("EA", "EA", "ea", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.RemotePlaytime | StorefrontCapability.Achievements | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("Ubisoft", "Ubisoft Connect", "ubisoft", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.RemotePlaytime | StorefrontCapability.Achievements | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("Rockstar", "Rockstar Games", "rockstargames", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch),
        new("Amazon", "Amazon Games", "amazon", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LaunchLessManagedInstall | StorefrontCapability.LocalLaunch),
        new("Itch", "itch.io", "itchdotio", StorefrontCapability.AccountIdentity | StorefrontCapability.AccountLibrary | StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.LocalPlaytime | StorefrontCapability.ClientManagedInstall | StorefrontCapability.ClientManagedUpdate | StorefrontCapability.ClientManagedUninstall | StorefrontCapability.LocalLaunch)
    ]);

    public static ConnectionProviderDefinition? Find(string id) =>
        All.FirstOrDefault(provider => provider.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
