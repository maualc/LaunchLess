using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop.Services;

public enum ControllerNavigationRepeat
{
    None,
    Slow,
    Normal,
    Fast
}

/// <summary>Controller-mode presentation and accessibility preferences stored in the existing local preferences table.</summary>
public sealed record ConsoleAccessibilitySettings(
    int TextScale = 100,
    bool BoldText = false,
    bool HighContrast = false,
    bool StrongFocus = false,
    bool FocusCoverZoom = true,
    bool AnimateBackground = true,
    ControllerNavigationRepeat NavigationRepeat = ControllerNavigationRepeat.Normal)
{
    public const string TextScaleKey = "controller.textScale";
    public const string BoldTextKey = "controller.boldText";
    public const string HighContrastKey = "controller.highContrast";
    public const string StrongFocusKey = "controller.strongFocus";
    public const string FocusCoverZoomKey = "controller.focusCoverZoom";
    public const string AnimateBackgroundKey = "controller.animateBackground";
    public const string NavigationRepeatKey = "controller.navigationRepeat";

    public static async Task<ConsoleAccessibilitySettings> LoadAsync(LibraryStore store)
    {
        var textScale = await store.GetPreferenceAsync(TextScaleKey);
        var repeat = await store.GetPreferenceAsync(NavigationRepeatKey);
        return new(
            ParseTextScale(textScale),
            await ReadBooleanAsync(store, BoldTextKey, false),
            await ReadBooleanAsync(store, HighContrastKey, false),
            await ReadBooleanAsync(store, StrongFocusKey, false),
            await ReadBooleanAsync(store, FocusCoverZoomKey, true),
            await ReadBooleanAsync(store, AnimateBackgroundKey, true),
            ParseRepeat(repeat));
    }

    public static int ParseTextScale(string? value) => value switch
    {
        "125" => 125,
        "150" => 150,
        _ => 100
    };

    public static ControllerNavigationRepeat ParseRepeat(string? value) => value switch
    {
        "none" => ControllerNavigationRepeat.None,
        "slow" => ControllerNavigationRepeat.Slow,
        "fast" => ControllerNavigationRepeat.Fast,
        _ => ControllerNavigationRepeat.Normal
    };

    public static string RepeatValue(ControllerNavigationRepeat value) => value switch
    {
        ControllerNavigationRepeat.None => "none",
        ControllerNavigationRepeat.Slow => "slow",
        ControllerNavigationRepeat.Fast => "fast",
        _ => "normal"
    };

    private static async Task<bool> ReadBooleanAsync(LibraryStore store, string key, bool defaultValue)
    {
        var value = await store.GetPreferenceAsync(key);
        return value is null ? defaultValue : value == "true";
    }
}
