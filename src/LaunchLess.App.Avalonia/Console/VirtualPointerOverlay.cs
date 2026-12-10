using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Stick-driven virtual pointer overlay for Console Mode forms, auth pages, embedded CEF storefronts/Steam Chat,
/// and game options, supporting visual hit-testing, hover/move forwarding, scroll, and click dispatch onto both
/// Avalonia controls and <see cref="LinuxWebViewControl"/> with zero airspace issues.
/// </summary>
public sealed class VirtualPointerOverlay : Canvas
{
    private readonly global::Avalonia.Controls.Shapes.Path _arrow;
    private Point _position = new(320, 220);

    public VirtualPointerOverlay()
    {
        IsHitTestVisible = false;
        IsVisible = false;
        // Exact Windows ControllerWindow browser/stores arrow cursor (white fill, crisp black outline)
        _arrow = new global::Avalonia.Controls.Shapes.Path
        {
            Width = 22,
            Height = 27,
            Stretch = Stretch.Fill,
            Data = Geometry.Parse("M2,1 L2,23 L8,17 L12,26 L16,24 L12,15 L21,15 Z"),
            Fill = Brushes.White,
            Stroke = Brushes.Black,
            StrokeThickness = 2,
            StrokeJoin = PenLineJoin.Round
        };
        Children.Add(_arrow);
        UpdateVisual();
    }

    public Point PointerPosition => _position;
    public LinuxWebViewControl? LastFocusedWebView { get; private set; }

    public void ShowCentered(Size viewport)
    {
        var w = Math.Max(64, viewport.Width);
        var h = Math.Max(64, viewport.Height);
        if (!IsVisible || _position.X <= 8 || _position.Y <= 8 || _position.X >= w - 8 || _position.Y >= h - 8)
            _position = new Point(w / 2.0, h / 2.0);
        IsVisible = true;
        UpdateVisual();
    }

    public void MoveBy(double dx, double dy, Size viewport, InputElement? root = null)
    {
        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001) return;
        IsVisible = true;
        var maxW = Math.Max(64, viewport.Width);
        var maxH = Math.Max(64, viewport.Height);
        _position = new Point(
            Math.Clamp(_position.X + dx, 8, maxW - 8),
            Math.Clamp(_position.Y + dy, 8, maxH - 8));
        UpdateVisual();

        if (root is not null)
            ForwardHoverToWebView(root);
    }

    public void MoveBy(double dx, double dy, Size viewport) => MoveBy(dx, dy, viewport, root: null);

    public bool TryClickUnderPointer(InputElement root) => TryClickUnderPointer(root, CefMouseButton.Left);

    public bool TryClickUnderPointer(InputElement root, CefMouseButton mouseButton)
    {
        if (!IsVisible) return false;
        var hit = root.InputHitTest(_position) as Visual;
        while (hit is not null)
        {
            switch (hit)
            {
                case LinuxWebViewControl webView when webView.IsVisible && webView.IsEnabled:
                    if (root.TranslatePoint(_position, webView) is { } localPos)
                    {
                        LastFocusedWebView = webView;
                        webView.Focus();
                        webView.InjectVirtualClick(localPos.X, localPos.Y, mouseButton);
                        return true;
                    }
                    break;
                case CheckBox check when check.IsEnabled:
                    check.IsChecked = check.IsChecked != true;
                    check.Focus();
                    return true;
                case ToggleButton toggle when toggle.IsEnabled:
                    toggle.IsChecked = toggle.IsChecked != true;
                    toggle.Focus();
                    return true;
                case Button button when button.IsEnabled:
                    button.Focus();
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return true;
                case ComboBox combo when combo.IsEnabled:
                    combo.Focus();
                    combo.IsDropDownOpen = !combo.IsDropDownOpen;
                    return true;
                case ListBoxItem item when item.IsEnabled:
                    item.IsSelected = true;
                    item.Focus();
                    return true;
                case TextBox textBox when textBox.IsEnabled:
                    textBox.Focus();
                    if (textBox.Tag is Action openOsk)
                        openOsk();
                    return true;
            }
            hit = hit.GetVisualParent();
        }
        return false;
    }

    public bool TryScrollUnderPointer(InputElement root, int deltaX, int deltaY)
    {
        if (!IsVisible) return false;
        var hit = root.InputHitTest(_position) as Visual;
        while (hit is not null)
        {
            if (hit is LinuxWebViewControl webView && webView.IsVisible && webView.IsEnabled)
            {
                if (root.TranslatePoint(_position, webView) is { } localPos)
                {
                    webView.InjectVirtualScroll(localPos.X, localPos.Y, deltaX, deltaY);
                    return true;
                }
            }
            else if (hit is ScrollViewer scroll)
            {
                var nextY = Math.Max(0, scroll.Offset.Y - deltaY * 0.6);
                var nextX = Math.Max(0, scroll.Offset.X - deltaX * 0.6);
                scroll.Offset = new Vector(nextX, nextY);
                return true;
            }
            hit = hit.GetVisualParent();
        }
        return false;
    }

    public LinuxWebViewControl? FindWebViewUnderPointer(InputElement root)
    {
        if (!IsVisible) return null;
        var hit = root.InputHitTest(_position) as Visual;
        while (hit is not null)
        {
            if (hit is LinuxWebViewControl webView && webView.IsVisible)
                return webView;
            hit = hit.GetVisualParent();
        }
        return null;
    }

    public void Hide() => IsVisible = false;

    private void ForwardHoverToWebView(InputElement root)
    {
        var hit = root.InputHitTest(_position) as Visual;
        while (hit is not null)
        {
            if (hit is LinuxWebViewControl webView && webView.IsVisible && webView.IsEnabled)
            {
                if (root.TranslatePoint(_position, webView) is { } localPos)
                {
                    LastFocusedWebView = webView;
                    webView.InjectVirtualPointerMove(localPos.X, localPos.Y);
                }
                return;
            }
            hit = hit.GetVisualParent();
        }
    }

    private void UpdateVisual()
    {
        SetLeft(_arrow, _position.X - 2);
        SetTop(_arrow, _position.Y - 1);
    }
}
