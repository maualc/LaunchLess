namespace LaunchLess.Desktop.Services;

public enum LaunchWindowBehavior
{
    Minimize = 0,
    HideToTray = 1,
    KeepOpen = 2
}

public static class LaunchWindowBehaviorPolicy
{
    public const string PreferenceKey = "launch.windowBehavior";
    public const string DefaultPreferenceValue = "minimize";

    public static LaunchWindowBehavior Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "tray" or "hidetotray" => LaunchWindowBehavior.HideToTray,
        "none" or "keepopen" => LaunchWindowBehavior.KeepOpen,
        _ => LaunchWindowBehavior.Minimize
    };

    public static string ToPreferenceValue(LaunchWindowBehavior behavior) => behavior switch
    {
        LaunchWindowBehavior.HideToTray => "tray",
        LaunchWindowBehavior.KeepOpen => "none",
        _ => DefaultPreferenceValue
    };
}
