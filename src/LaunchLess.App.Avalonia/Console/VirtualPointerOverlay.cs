using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Stick-driven virtual pointer overlay for Console Mode forms, auth pages, and game options,
/// supporting visual hit-testing and click dispatch onto interactive Avalonia controls.
/// </summary>
public sealed class VirtualPointerOverlay : Canvas
{
    private readonly Ellipse _ring;
    private readonly Ellipse _dot;
    private Point _position = new(320, 220);

    public VirtualPointerOverlay()
    {
        IsHitTestVisible = false;
        IsVisible = false;
        _ring = new Ellipse
        {
            Width = 26,
            Height = 26,
            Stroke = Brushes.White,
            StrokeThickness = 2.5,
            Fill = new SolidColorBrush(Color.FromArgb(60, 129, 169, 255))
        };
        _dot = new Ellipse { Width = 6, Height = 6, Fill = Brushes.White };
        Children.Add(_ring);
        Children.Add(_dot);
        UpdateVisual();
    }

    public Point PointerPosition => _position;

    public void MoveBy(double dx, double dy, Size viewport)
    {
        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001) return;
        IsVisible = true;
        var maxW = Math.Max(64, viewport.Width);
        var maxH = Math.Max(64, viewport.Height);
        _position = new Point(
            Math.Clamp(_position.X + dx, 8, maxW - 8),
            Math.Clamp(_position.Y + dy, 8, maxH - 8));
        UpdateVisual();
    }

    public bool TryClickUnderPointer(InputElement root)
    {
        if (!IsVisible) return false;
        var hit = root.InputHitTest(_position) as Visual;
        while (hit is not null)
        {
            switch (hit)
            {
                case CheckBox check when check.IsEnabled:
                    check.IsChecked = check.IsChecked != true;
                    check.Focus();
                    return true;
                case Button button when button.IsEnabled:
                    button.Focus();
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return true;
                case ListBoxItem item when item.IsEnabled:
                    item.IsSelected = true;
                    item.Focus();
                    return true;
                case TextBox textBox when textBox.IsEnabled:
                    textBox.Focus();
                    return true;
            }
            hit = hit.GetVisualParent();
        }
        return false;
    }

    public void Hide() => IsVisible = false;

    private void UpdateVisual()
    {
        SetLeft(_ring, _position.X - 13);
        SetTop(_ring, _position.Y - 13);
        SetLeft(_dot, _position.X - 3);
        SetTop(_dot, _position.Y - 3);
    }
}
