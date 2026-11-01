using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop.Presentation;

/// <summary>Native, resolution-independent versions of the approved 48-second backgrounds.</summary>
internal sealed class ConsoleAmbientBackground : FrameworkElement, IDisposable
{
    public const string PreferenceKey = "controller.background";
    public const string DefaultStyle = "black-waves";
    private const double Duration = 48;
    private const double Tau = Math.PI * 2;
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer;
    private readonly Particle[] _waveParticles = CreateParticles(146, 76139, false);
    private readonly Particle[] _stars = CreateParticles(238, 95231, true);
    private readonly Brush _blackBase = Linear("#121315", "#070809", "#020304");
    private readonly Brush _blueBase = Linear("#125E95", "#092F68", "#020C2C");
    private readonly Brush _starBase = Linear("#090909", "#030303", "#000000");
    private readonly Brush _silverGlow = Glow(Color.FromRgb(215, 218, 222));
    private readonly Brush _blueGlow = Glow(Color.FromRgb(109, 199, 255));
    private readonly Brush _whiteGlow = Glow(Colors.White);
    private readonly Brush _silverRibbon = Ribbon(false);
    private readonly Brush _blueRibbon = Ribbon(true);
    private readonly Pen _silverUpper = Pen(Color.FromArgb(19, 205, 211, 222), 1);
    private readonly Pen _silverLower = Pen(Color.FromArgb(11, 205, 211, 222), .7);
    private readonly Pen _blueUpper = Pen(Color.FromArgb(69, 117, 218, 255), 1.1);
    private readonly Pen _blueLower = Pen(Color.FromArgb(33, 117, 218, 255), 1.1);
    private readonly Pen _sparklePen = Pen(Colors.White, .65);
    private readonly Brush _silverDot = Solid(Color.FromRgb(210, 215, 224));
    private readonly Brush _blueDot = Solid(Color.FromRgb(109, 199, 255));
    private readonly Brush _whiteDot = Solid(Color.FromRgb(242, 242, 242));
    private readonly Brush _vignette = Vignette();
    private bool _playbackEnabled, _disposed;
    private string _styleId = DefaultStyle;
    private readonly Point[] _ribbonUpper = new Point[181];
    private readonly Point[] _ribbonLower = new Point[181];

    public string StyleId
    {
        get => _styleId;
        set { var style = NormalizeStyle(value); if (_styleId == style) return; _styleId = style; InvalidateVisual(); }
    }

    public static string NormalizeStyle(string? value) => value is "blue-waves" or "black-stars" ? value : DefaultStyle;

    public ConsoleAmbientBackground()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1000d / 30) };
        _timer.Tick += Tick;
        IsVisibleChanged += (_, _) => UpdatePlayback();
        Loaded += (_, _) => UpdatePlayback();
        Unloaded += (_, _) => StopPlayback();
    }

    public void SetPlaybackEnabled(bool enabled)
    {
        if (_playbackEnabled == enabled) return;
        _playbackEnabled = enabled;
        UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        if (_disposed) return;
        if (_playbackEnabled && IsVisible && IsLoaded) { _clock.Start(); _timer.Start(); }
        else StopPlayback();
        InvalidateVisual();
    }

    private void StopPlayback() { _timer.Stop(); _clock.Stop(); }
    private void Tick(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        DrawFrame(drawingContext, _clock.Elapsed.TotalSeconds);
    }

    // A periodic phase, rather than replaying a video, avoids decoder gaps at every loop boundary.
    internal void DrawFrame(DrawingContext dc, double seconds)
    {
        if (RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        seconds = ((seconds % Duration) + Duration) % Duration;
        var t = seconds / Duration * Tau;
        var blue = _styleId == "blue-waves";
        var stars = _styleId == "black-stars";
        dc.PushTransform(new ScaleTransform(RenderSize.Width / 1280, RenderSize.Height / 720));
        dc.DrawRectangle(stars ? _starBase : blue ? _blueBase : _blackBase, null, new Rect(0, 0, 1280, 720));
        if (!stars)
        {
            DrawGlow(dc, blue ? _blueGlow : _silverGlow, new Point(1280 * (.17 + .025 * Math.Cos(t)), 47), 794, 572, blue ? .24 : .15);
            DrawRibbons(dc, t, blue);
        }
        else DrawGlow(dc, _silverGlow, new Point(1280 * (.35 + .03 * Math.Cos(t)), 198), 640, 352, .012);
        var particles = stars ? _stars : _waveParticles;
        for (var i = 0; i < particles.Length; i++)
        {
            var p = particles[i];
            var x = (p.X + (stars ? .009 : .025) * Math.Sin((blue || stars ? 1 : p.Frequency) * t + p.Phase)) * 1280;
            var baseline = !blue && !stars && i >= 112 ? .52 + .13 * Math.Sin(p.X * 5.2 + p.Phase * .15) + (p.Y - .5) * .32 : p.Y;
            var y = (baseline + (stars ? .012 : .027) * Math.Cos(t + p.Phase)) * 720;
            var pulse = (1 + Math.Sin(t * p.Frequency + p.Phase)) / 2;
            var opacity = stars || blue ? p.Alpha * (.52 + .48 * Math.Pow(pulse, stars ? 4 : 2)) : p.Alpha * (.68 + .32 * Math.Sin(t * p.Frequency + p.Phase));
            var center = new Point(x, y);
            if (!stars && i >= (blue ? 117 : 112))
            {
                DrawGlow(dc, blue ? _blueGlow : _silverGlow, center, p.Radius * 3, p.Radius * 3, opacity * (blue ? .35 : 1));
                continue;
            }
            if (p.Bright)
            {
                DrawGlow(dc, _whiteGlow, center, p.Radius * 6, p.Radius * 6, opacity * .42);
                var flare = Math.Pow(pulse, 12);
                var length = 2.2 + flare * 6.5;
                dc.PushOpacity(opacity * (.25 + flare * .52));
                dc.DrawLine(_sparklePen, new Point(x - length, y), new Point(x + length, y));
                dc.DrawLine(_sparklePen, new Point(x, y - length * .85), new Point(x, y + length * .85));
                dc.Pop();
            }
            dc.PushOpacity(p.Bright ? Math.Min(.95, opacity * 1.7) : opacity);
            dc.DrawEllipse(stars ? _whiteDot : blue ? _blueDot : _silverDot, null, center, p.Radius, p.Radius);
            dc.Pop();
        }
        DrawMeteor(dc, seconds, 10.5, .82, .14, blue, stars);
        DrawMeteor(dc, seconds, 34.2, .60, .22, blue, stars);
        dc.DrawRectangle(_vignette, null, new Rect(0, 0, 1280, 720));
        dc.Pop();
    }

    private void DrawRibbons(DrawingContext dc, double t, bool blue)
    {
        for (var band = 0; band < 5; band++)
        {
            var upper = _ribbonUpper; var lower = _ribbonLower;
            for (var n = 0; n <= 180; n++)
            {
                var u = n / 180d; var phase = band * .62;
                var y = (.29 + .34 * Math.Sin(Math.PI * u) + .047 * Math.Sin(u * Tau + t + phase) + .023 * Math.Cos(u * Math.PI * 3 - t * 2 + phase) + band * .028) * 720;
                var thickness = (.035 + .055 * Math.Sin(Math.PI * u) + .018 * Math.Sin(t + phase + u * 3)) * 720;
                upper[n] = new Point(u * 1280, y); lower[n] = new Point(u * 1280, y + thickness);
            }
            var fill = new StreamGeometry();
            using (var context = fill.Open())
            {
                context.BeginFigure(upper[0], true, true);
                context.PolyLineTo(upper, true, false);
                context.LineTo(lower[^1], true, false);
                for (var n = 179; n >= 0; n--) context.LineTo(lower[n], true, false);
            }
            fill.Freeze();
            dc.DrawGeometry(blue ? _blueRibbon : _silverRibbon, null, fill);
            DrawEdge(dc, upper, blue ? _blueUpper : _silverUpper);
            DrawEdge(dc, lower, blue ? _blueLower : _silverLower);
        }
    }

    private static void DrawEdge(DrawingContext dc, Point[] points, Pen pen)
    {
        var line = new StreamGeometry();
        using (var context = line.Open()) { context.BeginFigure(points[0], false, false); context.PolyLineTo(points, true, false); }
        line.Freeze(); dc.DrawGeometry(null, pen, line);
    }

    private void DrawMeteor(DrawingContext dc, double seconds, double start, double x0, double y0, bool blue, bool stars)
    {
        var q = (seconds - start) / 1.7;
        if (q < 0 || q > 1) return;
        var head = new Point((x0 - q * .27) * 1280, (y0 + q * .16) * 720);
        var tail = new Point(head.X + 115, head.Y - 38);
        var color = blue ? Color.FromRgb(148, 222, 255) : Colors.White;
        var brush = new LinearGradientBrush(color, Color.FromArgb(0, color.R, color.G, color.B), head, tail) { MappingMode = BrushMappingMode.Absolute };
        dc.PushOpacity(Math.Sin(q * Math.PI) * (stars ? .52 : .30));
        dc.DrawLine(new Pen(brush, 1.15), head, tail);
        dc.Pop();
    }

    private static void DrawGlow(DrawingContext dc, Brush brush, Point center, double rx, double ry, double alpha)
    { dc.PushOpacity(alpha); dc.DrawEllipse(brush, null, center, rx, ry); dc.Pop(); }

    private static Brush Solid(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
    private static Pen Pen(Color color, double thickness) { var pen = new Pen(Solid(color), thickness); pen.Freeze(); return pen; }
    private static Brush Linear(string first, string middle, string last)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(first), 0));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(middle), .48));
        brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(last), 1));
        brush.Freeze(); return brush;
    }
    private static Brush Glow(Color color)
    {
        var brush = new RadialGradientBrush();
        brush.GradientStops.Add(new GradientStop(color, 0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(97, color.R, color.G, color.B), .25));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze(); return brush;
    }
    private static Brush Ribbon(bool blue)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 180), EndPoint = new Point(0, 648), MappingMode = BrushMappingMode.Absolute };
        brush.GradientStops.Add(new GradientStop(blue ? Color.FromArgb(18, 80, 183, 255) : Color.FromArgb(6, 160, 165, 174), 0));
        brush.GradientStops.Add(new GradientStop(blue ? Color.FromArgb(43, 100, 205, 255) : Color.FromArgb(19, 175, 181, 190), .43));
        brush.GradientStops.Add(new GradientStop(blue ? Color.FromArgb(23, 37, 115, 239) : Color.FromArgb(9, 94, 102, 115), .78));
        brush.GradientStops.Add(new GradientStop(blue ? Color.FromArgb(0, 44, 95, 219) : Color.FromArgb(0, 120, 128, 140), 1));
        brush.Freeze(); return brush;
    }
    private static Brush Vignette()
    {
        var brush = new RadialGradientBrush { Center = new Point(.5, .48), GradientOrigin = new Point(.5, .48), RadiusX = .7, RadiusY = 1.24 };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), .16));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(140, 0, 0, 0), 1));
        brush.Freeze(); return brush;
    }

    private static Particle[] CreateParticles(int count, uint seed, bool stars)
    {
        double Next() { seed = unchecked(seed * 1664525 + 1013904223); return seed / 4294967296d; }
        var result = new Particle[count];
        for (var i = 0; i < count; i++)
        {
            var x = Next(); var y = Next(); var phase = Next() * Tau;
            var radius = stars ? .25 + Next() + (i < 24 ? .45 : 0) : i < 112 ? .3 + Next() * .65 : 1.2 + Next() * 4.2;
            var alpha = stars ? .14 + Next() * .46 : i < 112 ? .10 + Next() * .30 : .035 + Next() * .12;
            result[i] = new(x, y, phase, radius, alpha, 1 + (int)(Next() * (stars ? 3 : 2)), stars && i < 24);
        }
        return result;
    }
    private readonly record struct Particle(double X, double Y, double Phase, double Radius, double Alpha, int Frequency, bool Bright);

    public void Dispose() { if (_disposed) return; _disposed = true; StopPlayback(); _timer.Tick -= Tick; }
}
