using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

// Routes the virtual pointer to native browser chrome without moving the Windows cursor.
internal sealed class VirtualPointer
{
    private FrameworkElement? _pressed;
    private bool _down;

    public bool Update(FrameworkElement surface, Point point, bool down)
    {
        var current = surface.InputHitTest(point) as DependencyObject;
        FrameworkElement? target = null;
        while (current is not null && current != surface)
        {
            if (current is ButtonBase or TextBox) { target = (FrameworkElement)current; break; }
            current = VisualTreeHelper.GetParent(current);
        }
        var handled = target is not null || _pressed is not null;
        if (down && !_down) { _pressed = target; target?.Focus(); }
        if (!down && _down)
        {
            if (_pressed is ButtonBase button && button == target && button.IsEnabled)
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            _pressed = null;
        }
        _down = down;
        return handled;
    }

    public void Reset() { _pressed = null; _down = false; }
}
