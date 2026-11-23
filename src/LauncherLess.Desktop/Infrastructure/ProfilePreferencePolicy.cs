namespace LauncherLess.Desktop.Infrastructure;

internal static class ProfilePreferencePolicy
{
    private static readonly HashSet<string> SharedControllerPreferences = new(StringComparer.Ordinal)
    {
        "controller.startup", "controller.monitor", "controller.labels"
    };

    public static bool IsProfilePreference(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith("profiles.", StringComparison.Ordinal)) return false;
        if (key.StartsWith("library.", StringComparison.Ordinal)
            || key.StartsWith("profile.", StringComparison.Ordinal)
            || key.StartsWith("appearance.", StringComparison.Ordinal)
            || key.StartsWith("gameDetails.", StringComparison.Ordinal)
            || key.StartsWith("accessibility.", StringComparison.Ordinal)
            || key.StartsWith("desktop.accessibility.", StringComparison.Ordinal)
            || key.StartsWith("audio.", StringComparison.Ordinal)
            || key.StartsWith("notifications.", StringComparison.Ordinal)
            || key.StartsWith("controller.achievements.copy.", StringComparison.Ordinal)) return true;

        if (SharedControllerPreferences.Contains(key)) return false;
        if (key.StartsWith("controller.appearance.", StringComparison.Ordinal)
            || key.StartsWith("controller.background.", StringComparison.Ordinal)) return true;
        if (key.StartsWith("controller.home.", StringComparison.Ordinal)
            || key.StartsWith("controller.navigation.", StringComparison.Ordinal)) return true;

        return key is "controller.animateBackground" or "controller.boldText" or "controller.entryAnimation"
            or "controller.focusColor" or "controller.focusCoverZoom" or "controller.focusStyle"
            or "controller.focusTransition" or "controller.highContrast" or "controller.lastPreset"
            or "controller.library.compatibleOnly" or "controller.library.gridSize"
            or "controller.navigationRepeat" or "controller.partial" or "controller.reducedMotion"
            or "controller.strongFocus" or "controller.textScale" or "controller.offersFeaturedRotation.v1";
    }
}
