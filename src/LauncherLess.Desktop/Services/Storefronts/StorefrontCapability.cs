namespace LauncherLess.Desktop.Services.Storefronts;

[Flags]
public enum StorefrontCapability
{
    None = 0,
    AccountIdentity = 1 << 0,
    AccountLibrary = 1 << 1,
    LocalInstallDiscovery = 1 << 2,
    LocalPlaytime = 1 << 3,
    RemotePlaytime = 1 << 4,
    Achievements = 1 << 5,
    ClientManagedInstall = 1 << 6,
    ClientManagedUpdate = 1 << 7,
    ClientManagedUninstall = 1 << 8,
    LauncherLessManagedInstall = 1 << 9,
    LocalLaunch = 1 << 10
}

public static class StorefrontCapabilityExtensions
{
    public static bool Has(this StorefrontCapability capabilities, StorefrontCapability capability) =>
        (capabilities & capability) == capability;
}
