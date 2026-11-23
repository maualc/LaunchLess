using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop.Services;

public enum ControllerNavigationRepeat
{
    None,
    Slow,
    Normal,
    Fast
}

public enum ConsoleFocusStyle
{
    Frame,
    Background
}

public enum ConsoleFocusColor
{
    White,
    Gray,
    Accent
}

/// <summary>Controller-mode presentation and accessibility preferences stored in the existing local preferences table.</summary>
public sealed record ConsoleAccessibilitySettings(
    int TextScale = 100,
    bool BoldText = false,
    bool HighContrast = false,
    bool StrongFocus = false,
    bool FocusCoverZoom = true,
    bool AnimateBackground = true,
    ControllerNavigationRepeat NavigationRepeat = ControllerNavigationRepeat.Normal,
    ConsoleFocusStyle FocusStyle = ConsoleFocusStyle.Frame,
    ConsoleFocusColor FocusColor = ConsoleFocusColor.Accent,
    bool EntryAnimation = true,
    bool FocusTransition = true)
{
    public const string TextScaleKey = "controller.textScale";
    public const string BoldTextKey = "controller.boldText";
    public const string HighContrastKey = "controller.highContrast";
    public const string StrongFocusKey = "controller.strongFocus";
    public const string FocusCoverZoomKey = "controller.focusCoverZoom";
    public const string AnimateBackgroundKey = "controller.animateBackground";
    public const string EntryAnimationKey = "controller.entryAnimation";
    public const string NavigationRepeatKey = "controller.navigationRepeat";
    public const string FocusStyleKey = "controller.focusStyle";
    public const string FocusColorKey = "controller.focusColor";
    public const string FocusTransitionKey = "controller.focusTransition";

    public static async Task<ConsoleAccessibilitySettings> LoadAsync(LibraryStore store)
    {
        var textScale = await store.GetPreferenceAsync(TextScaleKey);
        var repeat = await store.GetPreferenceAsync(NavigationRepeatKey);
        var focusStyle = await store.GetPreferenceAsync(FocusStyleKey);
        var focusColor = await store.GetPreferenceAsync(FocusColorKey);
        return new(
            ParseTextScale(textScale),
            await ReadBooleanAsync(store, BoldTextKey, false),
            await ReadBooleanAsync(store, HighContrastKey, false),
            await ReadBooleanAsync(store, StrongFocusKey, false),
            await ReadBooleanAsync(store, FocusCoverZoomKey, true),
            await ReadBooleanAsync(store, AnimateBackgroundKey, true),
            ParseRepeat(repeat),
            ParseFocusStyle(focusStyle),
            ParseFocusColor(focusColor),
            await ReadBooleanAsync(store, EntryAnimationKey, true),
            await ReadBooleanAsync(store, FocusTransitionKey, true));
    }

    public static int ParseTextScale(string? value) => value switch
    {
        "75" => 75,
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

    public static ConsoleFocusStyle ParseFocusStyle(string? value) => value switch
    {
        "background" => ConsoleFocusStyle.Background,
        _ => ConsoleFocusStyle.Frame
    };

    public static string FocusStyleValue(ConsoleFocusStyle value) => value switch
    {
        ConsoleFocusStyle.Background => "background",
        _ => "frame"
    };

    public static ConsoleFocusColor ParseFocusColor(string? value) => value switch
    {
        "white" => ConsoleFocusColor.White,
        "gray" => ConsoleFocusColor.Gray,
        "accent" => ConsoleFocusColor.Accent,
        _ => ConsoleFocusColor.Accent
    };

    public static string FocusColorValue(ConsoleFocusColor value) => value switch
    {
        ConsoleFocusColor.White => "white",
        ConsoleFocusColor.Gray => "gray",
        ConsoleFocusColor.Accent => "accent",
        _ => "white"
    };

    private static async Task<bool> ReadBooleanAsync(LibraryStore store, string key, bool defaultValue)
    {
        var value = await store.GetPreferenceAsync(key);
        return value is null ? defaultValue : value == "true";
    }
}
