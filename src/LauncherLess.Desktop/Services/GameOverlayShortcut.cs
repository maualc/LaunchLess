using System.Globalization;
using System.Windows.Input;

namespace LauncherLess.Desktop.Services;

internal readonly record struct GameOverlayShortcut(ModifierKeys Modifiers, Key Key)
{
    internal const string EnabledPreference = "gameOverlay.enabled";
    internal const string ShortcutPreference = "gameOverlay.shortcut";
    internal static readonly GameOverlayShortcut Default = new(ModifierKeys.Control | ModifierKeys.Alt, Key.None);

    private const ModifierKeys SupportedModifiers = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;

    internal bool IsValid => (Modifiers & ~SupportedModifiers) == ModifierKeys.None && Modifiers != ModifierKeys.None
        && (Key == Key.None
            ? Modifiers is not (ModifierKeys.Control or ModifierKeys.Alt or ModifierKeys.Shift)
            : IsSupportedKey(Key) && (Key != Key.F4 || !Modifiers.HasFlag(ModifierKeys.Alt))
                && this != new GameOverlayShortcut(SupportedModifiers, Key.L));

    internal static bool IsSupportedKey(Key key) =>
        key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or >= Key.F1 and <= Key.F12;

    internal static bool IsModifier(Key key) => key is Key.LeftCtrl or Key.RightCtrl
        or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift;

    internal static GameOverlayShortcut Parse(string? value)
    {
        var parts = value?.Split(':');
        if (parts is [var modifiers, var key]
            && int.TryParse(modifiers, NumberStyles.None, CultureInfo.InvariantCulture, out var flags)
            && Enum.TryParse<Key>(key, out var parsedKey))
        {
            var shortcut = new GameOverlayShortcut((ModifierKeys)flags, parsedKey);
            if (shortcut.IsValid) return shortcut;
        }
        return Default;
    }

    internal string PreferenceValue => FormattableString.Invariant($"{(int)Modifiers}:{Key}");

    internal string DisplayText
    {
        get
        {
            var parts = new List<string>(4);
            if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add(LocalizationService.TranslateKey("GameOverlayShift"));
            if (Key != Key.None) parts.Add(Key is >= Key.D0 and <= Key.D9
                ? ((int)(Key - Key.D0)).ToString(CultureInfo.InvariantCulture) : Key.ToString());
            return string.Join(" + ", parts);
        }
    }
}

// Fire on release so Ctrl+Alt can coexist with shortcuts that extend it.
internal sealed class GameOverlayChord
{
    private bool _ready;
    private bool _matched;

    internal bool HasMatch => _matched;

    internal void Reset() => _ready = _matched = false;

    internal bool Update(bool released, bool matches, bool conflicting)
    {
        if (conflicting) Reset();
        if (!_ready)
        {
            _ready = released && !conflicting;
            return false;
        }
        if (matches)
        {
            _matched = true;
            return false;
        }
        if (!released || !_matched) return false;

        _matched = false;
        return true;
    }
}
