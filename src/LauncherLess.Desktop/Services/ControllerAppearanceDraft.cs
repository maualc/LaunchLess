using LauncherLess.Desktop.Presentation;

namespace LauncherLess.Desktop.Services;

internal sealed record ControllerAppearancePreferences(
    bool LinkPalette,
    string Surface,
    string Accent,
    string IconColor,
    string BackgroundMode,
    string HomeBackgroundMode,
    string BackgroundStyle,
    string BackgroundIntensity,
    string BackgroundParticles,
    string BackgroundShading,
    string LocalBackgroundPath,
    string LocalBackgroundZoom,
    string LocalBackgroundX,
    string LocalBackgroundY,
    bool AnimateBackground,
    bool ReducedMotion,
    bool EntryAnimation,
    string FocusStyle,
    string FocusColor,
    bool FocusTransition,
    string NavigationOrder)
{
    public const string NavigationOrderPreference = "controller.navigation.order";

    public IReadOnlyDictionary<string, string> ToPreferences() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["controller.appearance.linked"] = LinkPalette ? "true" : "false",
        ["controller.appearance.surface"] = Surface,
        ["controller.appearance.accent"] = Accent,
        ["controller.appearance.iconColor"] = IconColor,
        ["controller.background.mode"] = BackgroundMode,
        ["controller.background.homeMode"] = HomeBackgroundMode,
        [ConsoleAmbientBackground.PreferenceKey] = BackgroundStyle,
        ["controller.background.intensity"] = BackgroundIntensity,
        ["controller.background.particles"] = BackgroundParticles,
        ["controller.background.shading"] = BackgroundShading,
        ["controller.background.localImage"] = LocalBackgroundPath,
        ["controller.background.localZoom"] = LocalBackgroundZoom,
        ["controller.background.localX"] = LocalBackgroundX,
        ["controller.background.localY"] = LocalBackgroundY,
        ["controller.animateBackground"] = AnimateBackground ? "true" : "false",
        ["controller.reducedMotion"] = ReducedMotion ? "true" : "false",
        ["controller.entryAnimation"] = EntryAnimation ? "true" : "false",
        [ConsoleAccessibilitySettings.FocusStyleKey] = FocusStyle,
        [ConsoleAccessibilitySettings.FocusColorKey] = FocusColor,
        [ConsoleAccessibilitySettings.FocusTransitionKey] = FocusTransition ? "true" : "false",
        [NavigationOrderPreference] = NavigationOrder
    };
}

internal sealed class ControllerAppearanceDraft(ControllerAppearancePreferences original)
{
    public ControllerAppearancePreferences Original { get; } = original;
    public ControllerAppearancePreferences Current { get; private set; } = original;
    public bool IsDirty => Current != Original;

    public void Update(Func<ControllerAppearancePreferences, ControllerAppearancePreferences> change) =>
        Current = change(Current);

    public void Cancel() => Current = Original;
}
