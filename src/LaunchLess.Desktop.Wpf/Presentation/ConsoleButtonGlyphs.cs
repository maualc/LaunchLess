using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

// The controls Console names in its hints. Each one is drawn as the button of the device in use: an Xbox or PlayStation button,
// a keyboard key or a mouse button.
internal enum ConsoleControl
{
    Confirm, Back, Context, Search, Previous, Next, Menu, View,
    LeftTrigger, RightTrigger, LeftStickClick, RightStickClick, RightStick, TrailerAudio
}

internal sealed record ConsoleHint(ConsoleControl Control, string Label);

internal static class ConsoleButtonGlyphs
{
    private const string MenuLines = "M2,5 H22 M2,12 H22 M2,19 H22";
    private const string ViewSquares = "M3,8 H16 V21 H3 Z M8,3 H21 V16";
    private const string MouseBody = "M12,2 C16,2 18,4 18,8 V16 C18,20 16,22 12,22 C8,22 6,20 6,16 V8 C6,4 8,2 12,2 Z M12,2 V10 M6,10 H18";
    private const string MouseLeftButton = "M12,2 C8,2 6,4 6,8 V10 H12 Z";
    private const string WheelArrows = "M12,3 L8,8 H16 Z M12,21 L8,16 H16 Z";

    public static ControllerAction? ToAction(ConsoleControl control) => control switch
    {
        ConsoleControl.Confirm => ControllerAction.Confirm,
        ConsoleControl.Back => ControllerAction.Back,
        ConsoleControl.Context => ControllerAction.Context,
        ConsoleControl.Search => ControllerAction.Search,
        ConsoleControl.Previous => ControllerAction.Previous,
        ConsoleControl.Next => ControllerAction.Next,
        ConsoleControl.Menu => ControllerAction.Menu,
        ConsoleControl.View => ControllerAction.View,
        ConsoleControl.LeftTrigger => ControllerAction.LeftTrigger,
        ConsoleControl.RightTrigger => ControllerAction.RightTrigger,
        ConsoleControl.LeftStickClick => ControllerAction.LeftStickClick,
        ConsoleControl.RightStickClick or ConsoleControl.TrailerAudio => ControllerAction.RightStickClick,
        _ => null
    };

    // The text that names the control: the letter or the shape for a face button, the label of a shoulder, a key or a mouse button.
    // Null when the device has no equivalent, so the hint is left out.
    public static string? Label(ConsoleControl control, ConsoleInputMode mode, ControllerFamily family) => mode switch
    {
        ConsoleInputMode.Gamepad => family == ControllerFamily.PlayStation ? PlayStationLabel(control) : XboxLabel(control),
        ConsoleInputMode.Keyboard => KeyLabel(control),
        _ => MouseLabel(control)
    };

    private static string? XboxLabel(ConsoleControl control) => control switch
    {
        ConsoleControl.Confirm => "A", ConsoleControl.Back => "B", ConsoleControl.Context => "X", ConsoleControl.Search => "Y",
        ConsoleControl.Previous => "LB", ConsoleControl.Next => "RB", ConsoleControl.LeftTrigger => "LT", ConsoleControl.RightTrigger => "RT",
        ConsoleControl.LeftStickClick => "LS", ConsoleControl.RightStickClick or ConsoleControl.TrailerAudio or ConsoleControl.RightStick => "RS",
        ConsoleControl.Menu => "Menu", ConsoleControl.View => "View", _ => null
    };

    private static string? PlayStationLabel(ConsoleControl control) => control switch
    {
        ConsoleControl.Confirm => "✕", ConsoleControl.Back => "○", ConsoleControl.Context => "□", ConsoleControl.Search => "△",
        ConsoleControl.Previous => "L1", ConsoleControl.Next => "R1", ConsoleControl.LeftTrigger => "L2", ConsoleControl.RightTrigger => "R2",
        ConsoleControl.LeftStickClick => "L3", ConsoleControl.RightStickClick or ConsoleControl.TrailerAudio => "R3", ConsoleControl.RightStick => "RS",
        ConsoleControl.Menu => "Options", ConsoleControl.View => "Create", _ => null
    };

    private static string? KeyLabel(ConsoleControl control) => control switch
    {
        ConsoleControl.Confirm => LocalizationService.TranslateKey("ConsoleKeyEnter"),
        ConsoleControl.Back => "Esc",
        ConsoleControl.Context => LocalizationService.TranslateKey("ConsoleKeyShiftF10"),
        ConsoleControl.Search => "Ctrl+F",
        ConsoleControl.Previous => LocalizationService.TranslateKey("ConsoleKeyPageUp"),
        ConsoleControl.Next => LocalizationService.TranslateKey("ConsoleKeyPageDown"),
        ConsoleControl.Menu => "F10",
        ConsoleControl.LeftTrigger => "Ctrl+Shift+Tab",
        ConsoleControl.RightTrigger => "Ctrl+Tab",
        ConsoleControl.TrailerAudio => "M",
        _ => null
    };

    private static string? MouseLabel(ConsoleControl control) => control switch
    {
        ConsoleControl.Confirm => LocalizationService.TranslateKey("ConsoleKeyClick"),
        ConsoleControl.Back => "←",
        ConsoleControl.Context => "⋯",
        ConsoleControl.Search => "⌕",
        ConsoleControl.Previous => "‹",
        ConsoleControl.Next => "›",
        ConsoleControl.Menu => "☰",
        ConsoleControl.RightStick => LocalizationService.TranslateKey("ConsoleKeyWheel"),
        _ => null
    };

    public static FrameworkElement? Create(ConsoleControl control, ConsoleInputMode mode, ControllerFamily family, double size = 24)
    {
        var label = Label(control, mode, family);
        if (label is null) return null;
        return mode switch
        {
            ConsoleInputMode.Gamepad => Gamepad(control, label, family, size),
            ConsoleInputMode.Keyboard => Keycap(label, size),
            _ => Mouse(control, label, size)
        };
    }

    private static FrameworkElement Gamepad(ConsoleControl control, string label, ControllerFamily family, double size)
    {
        var playStation = family == ControllerFamily.PlayStation;
        if (control is ConsoleControl.Confirm or ConsoleControl.Back or ConsoleControl.Context or ConsoleControl.Search)
        {
            if (playStation)
            {
                var shape = ControllerIcons.CreateFaceButton(control switch
                {
                    ConsoleControl.Confirm => "Cross", ConsoleControl.Back => "Circle", ConsoleControl.Context => "Square", _ => "Triangle"
                }, size * .82);
                shape.Margin = new Thickness(size * .09);
                return shape;
            }
            var faceText = new TextBlock { Text = label, FontSize = size * .62, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            faceText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            return Ring(faceText, size);
        }
        if (control == ConsoleControl.Menu && !playStation) return Ring(Symbol(MenuLines, size * .5), size);
        if (control == ConsoleControl.View && !playStation) return Ring(Symbol(ViewSquares, size * .5), size);
        return Pill(label, size, rounded: true);
    }

    public static FrameworkElement Keycap(string label, double size = 24) => Pill(label, size, rounded: false);

    private static FrameworkElement Mouse(ConsoleControl control, string label, double size)
    {
        if (control == ConsoleControl.Confirm)
        {
            var canvas = new Canvas { Width = 24, Height = 24 };
            var leftClick = new System.Windows.Shapes.Path { Data = Geometry.Parse(MouseLeftButton) };
            leftClick.SetResourceReference(Shape.FillProperty, "TextBrush");
            canvas.Children.Add(leftClick);
            var mouseBody = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(MouseBody),
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            mouseBody.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            canvas.Children.Add(mouseBody);
            return new Viewbox { Width = size, Height = size, Stretch = Stretch.Uniform, Child = canvas };
        }
        if (control == ConsoleControl.RightStick)
        {
            var wheel = new Grid { Width = size, Height = size };
            wheel.Children.Add(Symbol(MouseBody, size));
            var arrows = new System.Windows.Shapes.Path { Data = Geometry.Parse(WheelArrows), Stretch = Stretch.Uniform, Margin = new Thickness(size * .3, size * .1, size * .3, size * .55) };
            arrows.SetResourceReference(Shape.FillProperty, "TextBrush");
            wheel.Children.Add(arrows);
            return wheel;
        }
        if (control == ConsoleControl.Search) return Ring(Symbol("M16,9 A7,7 0 1 1 2,9 A7,7 0 1 1 16,9 M14,14 L22,22", size * .5), size);
        if (control == ConsoleControl.Menu) return Ring(Symbol(MenuLines, size * .5), size);
        var mouseLabel = new TextBlock { Text = label, FontSize = size * .7, FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, size * .08) };
        mouseLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return Ring(mouseLabel, size);
    }

    private static Border Ring(UIElement content, double size)
    {
        var border = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), BorderThickness = new Thickness(1.8),
            Child = content
        };
        border.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
        return border;
    }

    private static Border Pill(string text, double size, bool rounded)
    {
        var caption = new TextBlock { Text = text, FontSize = size * .5, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var border = new Border
        {
            MinWidth = size, Height = size * .88, Padding = new Thickness(size * .26, 0, size * .26, 0),
            CornerRadius = new CornerRadius(rounded ? size * .44 : 5), BorderThickness = new Thickness(1.6),
            Child = caption
        };
        border.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
        return border;
    }

    private static System.Windows.Shapes.Path Symbol(string data, double size)
    {
        var path = new System.Windows.Shapes.Path
        {
            Width = size, Height = size, Stretch = Stretch.Uniform, StrokeThickness = 1.8,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Data = Geometry.Parse(data)
        };
        path.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        return path;
    }
}
