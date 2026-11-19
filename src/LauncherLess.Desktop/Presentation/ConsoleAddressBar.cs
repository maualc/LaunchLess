using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LauncherLess.Desktop.Presentation;

/// <summary>
/// An address bar that is selected like any other control while moving through the toolbar, and only takes typing once it
/// is pressed (Enter, Space, the pad's confirm or a click). It goes back to selection mode when it loses the focus.
/// </summary>
internal sealed class ConsoleAddressBar
{
    private readonly TextBox _box;
    private bool _active = true;

    public ConsoleAddressBar(TextBox box)
    {
        _box = box;
        box.IsReadOnly = true;
        box.IsReadOnlyCaretVisible = false;
        box.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!_active || IsEditing || !box.IsEnabled) return;
            box.Focus(); BeginEditing(); e.Handled = true;
        };
        box.PreviewKeyDown += (_, e) =>
        {
            if (!_active || IsEditing) return;
            if (e.Key is Key.Enter or Key.Space) { BeginEditing(); e.Handled = true; return; }
            // Not typing yet: the arrows leave the bar like they leave a button, instead of moving a caret.
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                box.MoveFocus(new TraversalRequest(e.Key switch
                {
                    Key.Left => FocusNavigationDirection.Left,
                    Key.Right => FocusNavigationDirection.Right,
                    Key.Up => FocusNavigationDirection.Up,
                    _ => FocusNavigationDirection.Down
                }));
                e.Handled = true;
            }
        };
        box.LostKeyboardFocus += (_, _) => EndEditing();
    }

    public bool IsEditing { get; private set; }

    /// <summary>Off: a plain text box that types as soon as it has the focus (the desktop store view).</summary>
    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value; IsEditing = false;
            _box.IsReadOnly = value;
            _box.IsReadOnlyCaretVisible = !value;
        }
    }

    /// <summary>Raised when typing starts, so the screen can open its on-screen keyboard.</summary>
    public event Action? EditingStarted;

    public void BeginEditing()
    {
        if (!_active || IsEditing) return;
        if (!_box.IsKeyboardFocused) _box.Focus();
        IsEditing = true;
        _box.IsReadOnly = false;
        _box.IsReadOnlyCaretVisible = true;
        _box.SelectAll();
        EditingStarted?.Invoke();
    }

    public void EndEditing()
    {
        if (!_active || !IsEditing) return;
        IsEditing = false;
        _box.IsReadOnly = true;
        _box.IsReadOnlyCaretVisible = false;
        _box.Select(0, 0);
    }
}
