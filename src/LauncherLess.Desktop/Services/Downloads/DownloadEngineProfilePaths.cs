namespace LauncherLess.Desktop.Services.Downloads;

internal static class DownloadEngineProfilePaths
{
    // LEGENDARY_CONFIG_PATH is the configuration directory itself, not its parent.
    // Session seeding, engine execution and profile persistence must use this path.
    internal static string LegendaryDirectory(string profileRoot) => Path.Combine(profileRoot, "legendary");
    internal static string LegendarySession(string profileRoot) => Path.Combine(LegendaryDirectory(profileRoot), "user.json");
}
