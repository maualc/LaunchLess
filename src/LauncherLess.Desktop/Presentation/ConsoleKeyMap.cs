using System.Windows.Input;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Presentation;

// The keyboard keys that do what a console pad's buttons do, beyond the ones Console already handled itself
// (Esc: back, F10: quick menu, Ctrl+F: search, F11: leave). Arrow keys, Enter and Space keep working through WPF's focus handling.
internal static class ConsoleKeyMap
{
    // key: the real key (Key.System already replaced by SystemKey, which is what F10 and Alt combinations arrive as).
    public static ControllerAction? Translate(Key key, ModifierKeys modifiers)
    {
        if (modifiers.HasFlag(ModifierKeys.Alt) || modifiers.HasFlag(ModifierKeys.Control)) return null;
        var shift = modifiers.HasFlag(ModifierKeys.Shift);
        return key switch
        {
            Key.Back when !shift => ControllerAction.Back,
            Key.PageUp when !shift => ControllerAction.Previous,
            Key.PageDown when !shift => ControllerAction.Next,
            Key.Apps => ControllerAction.Context,
            Key.F10 when shift => ControllerAction.Context,
            _ => null
        };
    }

    // Backspace, PageUp and PageDown belong to a text box or a web page that has the focus.
    public static bool BelongsToFocusedSurface(Key key, bool textFocused, bool webSurface) =>
        key is Key.Back or Key.PageUp or Key.PageDown && (textFocused || webSurface);
}
