using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Five-second vector controller line animation matching Windows ConsoleEntryAnimation,
/// transparent over the selected console ambient backdrop.
/// </summary>
internal sealed class ConsoleEntryAnimationControl : Control, IDisposable
{
    public const double Duration = 4.2;
    private const int OutlineSamples = 420;

    private static readonly Geometry FullOutline = Geometry.Parse(
        "M 220,46 L 292,46 C 308,32 342,32 361,48 C 381,66 389,95 397,123 " +
        "L 423,213 C 433,251 407,268 384,247 L 326,191 C 316,182 307,180 294,180 " +
        "L 146,180 C 133,180 124,182 114,191 L 56,247 C 33,268 7,251 17,213 " +
        "L 43,123 C 51,95 59,66 79,48 C 98,32 132,32 148,46 Z");
    private static readonly Geometry ShoulderSeams = Geometry.Parse(
        "M 72,66 Q 104,46 134,62 M 306,62 Q 336,46 368,66");
    private static readonly Geometry DpadGeometry = Geometry.Parse(
        "M 162,131 L 176,131 L 176,143 L 188,143 L 188,157 L 176,157 L 176,169 L 162,169 L 162,157 L 150,157 L 150,143 L 162,143 Z");
    private static readonly Point[] OutlinePoints = SampleControllerOutline();

    private static readonly IBrush Ink = new SolidColorBrush(Color.FromRgb(240, 243, 248));
    private static readonly IBrush Muted = new SolidColorBrush(Color.FromRgb(151, 160, 175));
    private static readonly IBrush Cap = new SolidColorBrush(Color.FromArgb(225, 10, 12, 16));
    private static readonly IPen LinePen = new Pen(Ink, 2.4, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly IPen DetailPen = new Pen(Muted, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private double _seconds;
    private bool _running;

    public event EventHandler? Completed;

    public ConsoleEntryAnimationControl()
    {
        IsHitTestVisible = false;
        _timer.Tick += OnTick;
    }

    public void Play()
    {
        Stop();
        _seconds = 0;
        _running = true;
        _clock.Restart();
        _timer.Start();
        InvalidateVisual();
    }

    public void Stop()
    {
        _running = false;
        _timer.Stop();
        _clock.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_running) return;
        _seconds = Math.Min(Duration, _clock.Elapsed.TotalSeconds);
        InvalidateVisual();
        if (_seconds < Duration) return;
        Stop();
        Completed?.Invoke(this, EventArgs.Empty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        DrawFrame(context, _seconds);
    }

    internal void DrawFrame(DrawingContext dc, double seconds)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0 || !double.IsFinite(seconds)) return;

        // Remap 4.2s timeline smoothly onto Windows' 5.0s animation keyframe curve
        var t = Math.Clamp(seconds * (5.0 / Duration), 0, 5.0);
        var opacity = Smooth(t / 0.18) * (1 - Smooth((t - 4.55) / 0.45));
        if (opacity <= 0.001) return;

        var scale = Math.Min(width / 1280.0, height / 720.0) * 1.15;
        var tx = width / 2.0 - 220.0 * scale;
        var ty = height / 2.0 - 145.0 * scale;

        using var opacityState = dc.PushOpacity(opacity);
        using var translateState = dc.PushTransform(Matrix.CreateTranslation(tx, ty));
        using var scaleState = dc.PushTransform(Matrix.CreateScale(scale, scale));

        DrawOutline(dc, Smooth((t - 0.08) / 1.5));

        var detailOpacity = Smooth((t - 1.1) / 0.65);
        if (detailOpacity > 0.001)
        {
            using var detailState = dc.PushOpacity(detailOpacity);
            dc.DrawGeometry(null, DetailPen, ShoulderSeams);
            dc.DrawRectangle(null, DetailPen, new RoundedRect(new Rect(207, 78, 26, 15), 7.5));
            dc.DrawLine(DetailPen, new Point(184, 105), new Point(193, 105));
            dc.DrawLine(DetailPen, new Point(247, 102), new Point(256, 102));
            dc.DrawLine(DetailPen, new Point(247, 108), new Point(256, 108));

            var orbit = Smooth((t - 2.0) / 1.12);
            var angle = orbit * Math.PI * 2.0;
            var excursion = 11.0 * Math.Sin(Math.PI * orbit);
            DrawStick(dc, new Point(112, 106), new Vector(Math.Cos(angle) * excursion, Math.Sin(angle) * excursion));
            DrawStick(dc, new Point(270, 143), default);
            dc.DrawGeometry(null, LinePen, DpadGeometry);

            DrawButton(dc, new Point(334, 80), 0, 0);
            DrawButton(dc, new Point(311, 103), 0, 0);
            DrawButton(dc, new Point(357, 103), Press(t, 3.82), t - 3.82);
            DrawButton(dc, new Point(334, 126), Press(t, 3.28), t - 3.28);
        }
    }

    private static void DrawStick(DrawingContext dc, Point center, Vector offset)
    {
        dc.DrawEllipse(null, DetailPen, center, 28, 28);
        var cap = center + offset;
        dc.DrawEllipse(Cap, LinePen, cap, 18, 18);
        using (dc.PushOpacity(0.55))
            dc.DrawEllipse(null, DetailPen, cap, 12, 12);
    }

    private static void DrawButton(DrawingContext dc, Point center, double press, double elapsed)
    {
        var radius = 8.5 - press * 1.7;
        dc.DrawEllipse(null, LinePen, center, radius, radius);
        if (press > 0.001)
        {
            using (dc.PushOpacity(press))
                dc.DrawEllipse(Ink, null, center, Math.Max(1, radius - 3), Math.Max(1, radius - 3));
        }
        if (elapsed <= 0.08 || elapsed >= 0.48) return;
        var progress = (elapsed - 0.08) / 0.4;
        using (dc.PushOpacity((1 - progress) * 0.65))
            dc.DrawEllipse(null, DetailPen, center, 12 + progress * 13, 12 + progress * 13);
    }

    private static void DrawOutline(DrawingContext dc, double progress)
    {
        if (progress <= 0.001) return;
        if (progress >= 0.999)
        {
            dc.DrawGeometry(null, LinePen, FullOutline);
            return;
        }
        var last = Math.Clamp((int)(progress * (OutlinePoints.Length - 1)), 1, OutlinePoints.Length - 1);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(OutlinePoints[0], isFilled: false);
            for (var i = 1; i <= last; i++)
                ctx.LineTo(OutlinePoints[i]);
            ctx.EndFigure(isClosed: false);
        }
        dc.DrawGeometry(null, LinePen, geometry);
        dc.DrawEllipse(Ink, null, OutlinePoints[last], 3.2, 3.2);
    }

    private static Point[] SampleControllerOutline()
    {
        // Piecewise polyline + cubic Bezier sampling matching Windows ConsoleEntryAnimation Outline path
        var raw = new List<Point>(OutlineSamples + 16);
        void Line(Point a, Point b, int steps)
        {
            for (var i = 0; i < steps; i++)
            {
                var u = (double)i / steps;
                raw.Add(new Point(a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u));
            }
        }
        void Cubic(Point p0, Point p1, Point p2, Point p3, int steps)
        {
            for (var i = 0; i < steps; i++)
            {
                var u = (double)i / steps;
                var inv = 1 - u;
                var x = inv * inv * inv * p0.X + 3 * inv * inv * u * p1.X + 3 * inv * u * u * p2.X + u * u * u * p3.X;
                var y = inv * inv * inv * p0.Y + 3 * inv * inv * u * p1.Y + 3 * inv * u * u * p2.Y + u * u * u * p3.Y;
                raw.Add(new Point(x, y));
            }
        }

        Line(new(220, 46), new(292, 46), 30);
        Cubic(new(292, 46), new(308, 32), new(342, 32), new(361, 48), 32);
        Cubic(new(361, 48), new(381, 66), new(389, 95), new(397, 123), 32);
        Line(new(397, 123), new(423, 213), 34);
        Cubic(new(423, 213), new(433, 251), new(407, 268), new(384, 247), 28);
        Line(new(384, 247), new(326, 191), 30);
        Cubic(new(326, 191), new(316, 182), new(307, 180), new(294, 180), 18);
        Line(new(294, 180), new(146, 180), 46);
        Cubic(new(146, 180), new(133, 180), new(124, 182), new(114, 191), 18);
        Line(new(114, 191), new(56, 247), 30);
        Cubic(new(56, 247), new(33, 268), new(7, 251), new(17, 213), 28);
        Line(new(17, 213), new(43, 123), 34);
        Cubic(new(43, 123), new(51, 95), new(59, 66), new(79, 48), 32);
        Cubic(new(79, 48), new(98, 32), new(132, 32), new(148, 46), 32);
        Line(new(148, 46), new(220, 46), 30);
        raw.Add(new(220, 46));
        return raw.ToArray();
    }

    private static double Press(double t, double start) =>
        Smooth((t - start) / 0.09) * (1 - Smooth((t - start - 0.18) / 0.16));

    private static double Smooth(double value)
    {
        var x = Math.Clamp(value, 0, 1);
        return x * x * (3 - 2 * x);
    }

    public void Dispose() => Stop();
}
