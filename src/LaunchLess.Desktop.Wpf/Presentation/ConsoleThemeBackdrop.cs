using System.Windows;
using System.Windows.Media;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Resolution-independent backgrounds generated in code from the active colour theme's brushes
/// (canvas, surface, raised, line, accent). Works identically on dark and light themes.
/// </summary>
internal static class ConsoleThemeBackdrop
{
    public const string Gradient = "motif-gradient";
    public const string Dots = "motif-dots";
    public const string Grid = "motif-grid";
    public const string Diagonals = "motif-diagonals";
    public const string Waves = "motif-waves";
    public const string Glow = "motif-glow";

    public static IReadOnlyList<string> All { get; } =
    [
        Gradient,
        Dots,
        Grid,
        Diagonals,
        Waves,
        Glow
    ];

    public static bool IsGeneratedStyle(string? style) => style is Gradient or Dots or Grid or Diagonals or Waves or Glow;

    public static string ResourceKey(string style) => style switch
    {
        Gradient => "ConsoleBackdropThemeGradient",
        Dots => "ConsoleBackdropThemeDots",
        Grid => "ConsoleBackdropThemeGrid",
        Diagonals => "ConsoleBackdropThemeDiagonals",
        Waves => "ConsoleBackdropThemeWaves",
        Glow => "ConsoleBackdropThemeGlow",
        _ => "ConsoleBackdropThemeGradient"
    };

    public static void Draw(DrawingContext dc, Size size, string style, FrameworkElement resourceHost)
    {
        if (size.Width <= 0 || size.Height <= 0) return;

        var canvas = ResolveColor(resourceHost, "CanvasBrush", Color.FromRgb(16, 16, 16));
        var surface = ResolveColor(resourceHost, "SurfaceBrush", Color.FromRgb(29, 29, 29));
        var raised = ResolveColor(resourceHost, "RaisedBrush", Color.FromRgb(40, 40, 40));
        var line = ResolveColor(resourceHost, "LineBrush", Color.FromRgb(69, 69, 69));
        var accent = ResolveColor(resourceHost, "AccentBrush", Color.FromRgb(120, 183, 255));
        var isLight = resourceHost.TryFindResource("IsLightTheme") is true;

        var bounds = new Rect(0, 0, size.Width, size.Height);
        dc.PushTransform(new ScaleTransform(size.Width / 1280.0, size.Height / 720.0));
        var virtualBounds = new Rect(0, 0, 1280, 720);

        switch (style)
        {
            case Dots:
                DrawDots(dc, virtualBounds, canvas, surface, accent, line, isLight);
                break;
            case Grid:
                DrawGrid(dc, virtualBounds, canvas, surface, accent, line, isLight);
                break;
            case Diagonals:
                DrawDiagonals(dc, virtualBounds, canvas, surface, raised, accent, isLight);
                break;
            case Waves:
                DrawWaves(dc, virtualBounds, canvas, surface, raised, accent, isLight);
                break;
            case Glow:
                DrawGlow(dc, virtualBounds, canvas, surface, accent, isLight);
                break;
            default:
                DrawGradient(dc, virtualBounds, canvas, surface, accent, isLight);
                break;
        }

        dc.Pop();
        _ = bounds;
    }

    private static void DrawGradient(DrawingContext dc, Rect bounds, Color canvas, Color surface, Color accent, bool isLight)
    {
        var accentTint = Blend(canvas, accent, isLight ? 0.22 : 0.28);
        var mid = Blend(canvas, surface, 0.72);
        var gradient = new LinearGradientBrush(
            [
                new GradientStop(canvas, 0),
                new GradientStop(mid, 0.55),
                new GradientStop(accentTint, 1)
            ],
            new Point(0, 0.1),
            new Point(1, 0.95));
        gradient.Freeze();
        dc.DrawRectangle(gradient, null, bounds);

        var bloom = new RadialGradientBrush(
            [
                new GradientStop(WithAlpha(accent, isLight ? 44 : 52), 0),
                new GradientStop(WithAlpha(accent, 0), 1)
            ])
        {
            Center = new Point(0.82, 0.18),
            GradientOrigin = new Point(0.82, 0.18),
            RadiusX = 0.58,
            RadiusY = 0.65
        };
        bloom.Freeze();
        dc.DrawRectangle(bloom, null, bounds);
    }

    private static void DrawDots(DrawingContext dc, Rect bounds, Color canvas, Color surface, Color accent, Color line, bool isLight)
    {
        DrawGradient(dc, bounds, canvas, surface, accent, isLight);

        var dotBrush = Solid(WithAlpha(Blend(line, accent, 0.35), isLight ? 108 : 88));
        const double step = 36;
        for (var y = 18.0; y < 720; y += step)
        {
            for (var x = 18.0; x < 1280; x += step)
            {
                var dist = Math.Sqrt(Math.Pow((x - 980) / 720.0, 2) + Math.Pow((y - 220) / 480.0, 2));
                var radius = Math.Clamp(2.8 - dist * 1.1, 1.2, 2.8);
                dc.DrawEllipse(dotBrush, null, new Point(x, y), radius, radius);
            }
        }
    }

    private static void DrawGrid(DrawingContext dc, Rect bounds, Color canvas, Color surface, Color accent, Color line, bool isLight)
    {
        DrawGradient(dc, bounds, canvas, surface, accent, isLight);

        var minorPen = new Pen(Solid(WithAlpha(line, isLight ? 74 : 52)), 1);
        minorPen.Freeze();
        var majorPen = new Pen(Solid(WithAlpha(Blend(line, accent, 0.4), isLight ? 105 : 80)), 1.25);
        majorPen.Freeze();

        const int cell = 48;
        for (var x = 0; x <= 1280; x += cell)
            dc.DrawLine(x % (cell * 4) == 0 ? majorPen : minorPen, new Point(x, 0), new Point(x, 720));
        for (var y = 0; y <= 720; y += cell)
            dc.DrawLine(y % (cell * 4) == 0 ? majorPen : minorPen, new Point(0, y), new Point(1280, y));
    }

    private static void DrawDiagonals(DrawingContext dc, Rect bounds, Color canvas, Color surface, Color raised, Color accent, bool isLight)
    {
        var baseFill = new LinearGradientBrush(canvas, Blend(canvas, surface, 0.85), new Point(0, 0), new Point(1, 1));
        baseFill.Freeze();
        dc.DrawRectangle(baseFill, null, bounds);

        var bandA = Solid(WithAlpha(Blend(raised, accent, 0.24), isLight ? 90 : 72));
        var bandB = Solid(WithAlpha(accent, isLight ? 38 : 42));
        const double stripeWidth = 110;
        const double slant = 320;
        for (var i = -2; i < 12; i++)
        {
            var x0 = i * (stripeWidth * 1.55);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(x0 + slant, 0), true, true);
                ctx.LineTo(new Point(x0 + slant + stripeWidth, 0), false, false);
                ctx.LineTo(new Point(x0 + stripeWidth, 720), false, false);
                ctx.LineTo(new Point(x0, 720), false, false);
            }
            geo.Freeze();
            dc.DrawGeometry(i % 3 == 0 ? bandB : bandA, null, geo);
        }
    }

    private static void DrawWaves(DrawingContext dc, Rect bounds, Color canvas, Color surface, Color raised, Color accent, bool isLight)
    {
        DrawGradient(dc, bounds, canvas, surface, accent, isLight);

        for (var band = 0; band < 4; band++)
        {
            var yBase = 340 + band * 88;
            var amp = 38 + band * 12;
            var phase = band * 1.15;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(0, 720), true, true);
                for (var step = 0; step <= 48; step++)
                {
                    var u = step / 48.0;
                    var y = yBase + Math.Sin(u * Math.PI * 2.2 + phase) * amp + Math.Cos(u * Math.PI * 1.3 - phase) * (amp * 0.45);
                    ctx.LineTo(new Point(u * 1280, y), true, false);
                }
                ctx.LineTo(new Point(1280, 720), false, false);
            }
            geo.Freeze();
            var tint = band == 3 ? accent : Blend(raised, accent, 0.16 * (band + 1));
            var alpha = (byte)(isLight ? 44 + band * 14 : 38 + band * 15);
            dc.DrawGeometry(Solid(WithAlpha(tint, alpha)), null, geo);
        }
    }

    private static void DrawGlow(DrawingContext dc, Rect bounds, Color canvas, Color surface, Color accent, bool isLight)
    {
        var baseFill = new LinearGradientBrush(canvas, surface, new Point(0, 0), new Point(0.5, 1));
        baseFill.Freeze();
        dc.DrawRectangle(baseFill, null, bounds);

        var primaryGlow = new RadialGradientBrush(
            [
                new GradientStop(WithAlpha(accent, isLight ? 92 : 112), 0),
                new GradientStop(WithAlpha(accent, isLight ? 34 : 44), 0.45),
                new GradientStop(WithAlpha(accent, 0), 1)
            ])
        {
            Center = new Point(0.74, 0.34),
            GradientOrigin = new Point(0.74, 0.34),
            RadiusX = 0.56,
            RadiusY = 0.68
        };
        primaryGlow.Freeze();
        dc.DrawRectangle(primaryGlow, null, bounds);

        var secondaryGlow = new RadialGradientBrush(
            [
                new GradientStop(WithAlpha(Blend(surface, accent, 0.55), isLight ? 68 : 74), 0),
                new GradientStop(WithAlpha(accent, 0), 1)
            ])
        {
            Center = new Point(0.18, 0.82),
            GradientOrigin = new Point(0.18, 0.82),
            RadiusX = 0.48,
            RadiusY = 0.55
        };
        secondaryGlow.Freeze();
        dc.DrawRectangle(secondaryGlow, null, bounds);
    }

    private static Color ResolveColor(FrameworkElement host, string key, Color fallback) =>
        host.TryFindResource(key) is SolidColorBrush brush ? brush.Color : fallback;

    private static Color Blend(Color a, Color b, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static Color WithAlpha(Color c, int alpha) => Color.FromArgb((byte)Math.Clamp(alpha, 0, 255), c.R, c.G, c.B);

    private static SolidColorBrush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
