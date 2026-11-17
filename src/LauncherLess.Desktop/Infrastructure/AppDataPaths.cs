namespace LauncherLess.Desktop.Infrastructure;

/// <summary>
/// Where LauncherLess keeps its files. Everything a profile owns (its library, store sign-ins, caches and web sessions) lives in
/// the data folder of that profile; only the profile list, the machine settings and the logs live in the application folder.
/// </summary>
internal static class AppDataPaths
{
    public static string ApplicationRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");

    private static string? _profileDataRoot;

    /// <summary>The data folder of the profile whose session is open. It changes when another profile's session opens.</summary>
    public static string ProfileDataRoot
    {
        get => _profileDataRoot ?? ApplicationRoot;
        set => _profileDataRoot = Path.GetFullPath(value);
    }

    /// <summary>The browser sessions (cookies and sign-ins) of the stores, which belong to the open profile.</summary>
    public static string WebProfilesRoot => Path.Combine(ProfileDataRoot, "WebProfiles");

    public static string LogsRoot => Path.Combine(ApplicationRoot, "Logs");
}
