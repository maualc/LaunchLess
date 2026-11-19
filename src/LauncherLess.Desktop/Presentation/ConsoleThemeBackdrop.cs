using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

/// <summary>
/// Backgrounds generated from the colours of the active theme (gradient, dots, grid, diagonal lines and glow), drawn in the 1280x720 space of the ambient
/// background. They use no image, so every theme gets a matching background and nothing third-party is shipped.
/// </summary>
internal sealed class ConsoleThemeBackdrop
{
    public const string Gradient = "theme-gradient";
    public const string Dots = "theme-dots";
    public const string Grid = "theme-grid";
    public const string Lines = "theme-lines";
    public const string Glow = "theme-glow";
    public const double Width = 1280, Height = 720;

    private readonly Brush _base;
    private readonly Brush? _pattern;
    private readonly Brush _vignette;
    private readonly Brush _glow;
    private readonly Brush _cornerGlow;
    private readonly Brush? _middleGlow;

    public ConsoleThemeBackdrop(string style, Color canvas, Color raised, Color line, Color accent)
    {
        var top = Blend(canvas, raised, .55);
        var bottom = Blend(canvas, Colors.Black, .28);
        _base = Frozen(new LinearGradientBrush(top, bottom, new Point(.15, 0), new Point(.85, 1)));
        var patternColor = Blend(line, Colors.White, .3);
        _pattern = style switch { Dots => DotTile(patternColor), Grid => GridTile(patternColor), Lines => LineTile(patternColor), _ => null };
        _vignette = Frozen(new RadialGradientBrush
        {
            Center = new Point(.5, .46), GradientOrigin = new Point(.5, .46), RadiusX = .72, RadiusY = .9,
            GradientStops = [new(Color.FromArgb(0, bottom.R, bottom.G, bottom.B), .35), new(Color.FromArgb(215, bottom.R, bottom.G, bottom.B), 1)]
        });
        var strong = style == Glow;
        _glow = GlowBrush(accent, strong ? (byte)118 : (byte)80);
        _cornerGlow = GlowBrush(accent, strong ? (byte)92 : (byte)44);
        _middleGlow = strong ? GlowBrush(Blend(accent, raised, .35), 58) : null;
    }

    public static bool IsThemeStyle(string? style) => style is Gradient or Dots or Grid or Lines or Glow;

    public void Draw(DrawingContext dc, double phase, double intensity)
    {
        var all = new Rect(0, 0, Width, Height);
        dc.DrawRectangle(_base, null, all);
        dc.PushOpacity(.9 * intensity + .1);
        dc.DrawEllipse(_glow, null, new Point(Width * (.2 + .03 * Math.Cos(phase)), 40), 780, 560);
        dc.DrawEllipse(_cornerGlow, null, new Point(Width * (.88 - .02 * Math.Cos(phase)), Height + 30), 600, 420);
        if (_middleGlow is not null)
            dc.DrawEllipse(_middleGlow, null, new Point(Width * (.62 + .04 * Math.Sin(phase)), Height * (.42 + .03 * Math.Cos(phase))), 520, 330);
        dc.Pop();
        if (_pattern is not null) dc.DrawRectangle(_pattern, null, all);
        dc.DrawRectangle(_vignette, null, all);
    }

    private static Brush DotTile(Color line)
    {
        var dot = Color.FromArgb(210, line.R, line.G, line.B);
        var drawing = new GeometryDrawing(Frozen(new SolidColorBrush(dot)), null, new EllipseGeometry(new Point(16, 16), 1.7, 1.7));
        return Tile(drawing, 32);
    }

    private static Brush LineTile(Color line)
    {
        var pen = new Pen(Frozen(new SolidColorBrush(Color.FromArgb(70, line.R, line.G, line.B))), 1.2);
        pen.Freeze();
        var geometry = new GeometryGroup();
        // a stripe from corner to corner plus the two halves that continue it, so the tiles join into unbroken diagonals
        geometry.Children.Add(new LineGeometry(new Point(0, 28), new Point(28, 0)));
        geometry.Children.Add(new LineGeometry(new Point(-14, 14), new Point(14, -14)));
        geometry.Children.Add(new LineGeometry(new Point(14, 42), new Point(42, 14)));
        return Tile(new GeometryDrawing(null, pen, geometry), 28);
    }

    private static Brush GridTile(Color line)
    {
        var pen = new Pen(Frozen(new SolidColorBrush(Color.FromArgb(105, line.R, line.G, line.B))), 1);
        pen.Freeze();
        var geometry = new GeometryGroup();
        geometry.Children.Add(new LineGeometry(new Point(0, 0), new Point(48, 0)));
        geometry.Children.Add(new LineGeometry(new Point(0, 0), new Point(0, 48)));
        return Tile(new GeometryDrawing(null, pen, geometry), 48);
    }

    private static Brush Tile(Drawing drawing, double size)
    {
        drawing.Freeze();
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, size, size), Viewbox = new Rect(0, 0, size, size)
        };
        return Frozen(brush);
    }

    private static Brush GlowBrush(Color color, byte alpha)
    {
        var brush = new RadialGradientBrush
        {
            GradientStops = [new(Color.FromArgb(alpha, color.R, color.G, color.B), 0), new(Color.FromArgb(0, color.R, color.G, color.B), 1)]
        };
        return Frozen(brush);
    }

    private static Brush Frozen(Brush brush) { brush.Freeze(); return brush; }

    private static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount), (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));
}
