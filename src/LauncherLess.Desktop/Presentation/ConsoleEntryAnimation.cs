using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

/// <summary>A five-second controller line animation, transparent over the selected console background.</summary>
internal sealed class ConsoleEntryAnimation : FrameworkElement, IDisposable
{
    public const double Duration = 5;
    private const int OutlineSamples = 600;
    private static readonly PathGeometry Outline = PathGeometry.CreateFromGeometry(Geometry.Parse(
        "M 220,46 L 292,46 C 308,32 342,32 361,48 C 381,66 389,95 397,123 " +
        "L 423,213 C 433,251 407,268 384,247 L 326,191 C 316,182 307,180 294,180 " +
        "L 146,180 C 133,180 124,182 114,191 L 56,247 C 33,268 7,251 17,213 " +
        "L 43,123 C 51,95 59,66 79,48 C 98,32 132,32 148,46 Z"));
    private static readonly Point[] OutlinePoints = SampleOutline();
    private static readonly Brush Ink = FrozenBrush(Color.FromRgb(240, 243, 248));
    private static readonly Brush Muted = FrozenBrush(Color.FromRgb(151, 160, 175));
    private static readonly Brush Cap = FrozenBrush(Color.FromArgb(225, 10, 12, 16));
    private static readonly Pen Line = MakePen(Ink, 2.4);
    private static readonly Pen Detail = MakePen(Muted, 1.5);
    private readonly Stopwatch _clock = new();
    private bool _subscribed;
    private double _seconds;

    public event EventHandler? Completed;

    public ConsoleEntryAnimation()
    {
        IsHitTestVisible = false;
        Unloaded += (_, _) => Stop();
    }

    public void Play()
    {
        Stop();
        _seconds = 0;
        _clock.Restart();
        CompositionTarget.Rendering += Advance;
        _subscribed = true;
        InvalidateVisual();
    }

    public void Stop()
    {
        if (_subscribed) CompositionTarget.Rendering -= Advance;
        _subscribed = false;
        _clock.Stop();
    }

    private void Advance(object? sender, EventArgs e)
    {
        _seconds = Math.Min(Duration, _clock.Elapsed.TotalSeconds);
        InvalidateVisual();
        if (_seconds < Duration) return;
        Stop();
        Completed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnRender(DrawingContext dc) => DrawFrame(dc, _seconds);

    // Deterministic rendering also lets previews use exactly the native animation.
    internal void DrawFrame(DrawingContext dc, double seconds)
    {
        if (RenderSize.Width <= 0 || RenderSize.Height <= 0 || !double.IsFinite(seconds)) return;
        var t = Math.Clamp(seconds, 0, Duration);
        var opacity = Smooth(t / .18) * (1 - Smooth((t - 4.55) / .45));
        if (opacity <= 0) return;
        var scale = Math.Min(RenderSize.Width / 1280, RenderSize.Height / 720);
        dc.PushTransform(new TranslateTransform(RenderSize.Width / 2 - 220 * scale, RenderSize.Height / 2 - 145 * scale));
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.PushOpacity(opacity);

        DrawOutline(dc, Smooth((t - .08) / 1.5));
        dc.PushOpacity(Smooth((t - 1.1) / .65));
        // Shoulder seams, a quiet central indicator, and two menu buttons.
        dc.DrawGeometry(null, Detail, Geometry.Parse("M 72,66 Q 104,46 134,62 M 306,62 Q 336,46 368,66"));
        dc.DrawRoundedRectangle(null, Detail, new Rect(207,78,26,15), 7.5,7.5);
        dc.DrawLine(Detail, new Point(184,105), new Point(193,105));
        dc.DrawLine(Detail, new Point(247,102), new Point(256,102));
        dc.DrawLine(Detail, new Point(247,108), new Point(256,108));

        var orbit = Smooth((t - 2) / 1.12);
        var angle = orbit * Math.PI * 2;
        var excursion = 11 * Math.Sin(Math.PI * orbit);
        DrawStick(dc, new Point(112,106), new Vector(Math.Cos(angle) * excursion, Math.Sin(angle) * excursion));
        DrawStick(dc, new Point(278,155), new Vector());
        dc.DrawGeometry(null, Line, Geometry.Parse("M 150,139 L 164,139 L 164,151 L 176,151 L 176,165 L 164,165 L 164,177 L 150,177 L 150,165 L 138,165 L 138,151 L 150,151 Z"));

        DrawButton(dc, new Point(334,80), 0, 0);
        DrawButton(dc, new Point(311,103), 0, 0);
        DrawButton(dc, new Point(357,103), Press(t,3.82), t - 3.82);
        DrawButton(dc, new Point(334,126), Press(t,3.28), t - 3.28);
        dc.Pop();
        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private static void DrawStick(DrawingContext dc, Point center, Vector offset)
    {
        dc.DrawEllipse(null, Detail, center, 28,28);
        var cap = center + offset;
        dc.DrawEllipse(Cap, Line, cap, 18,18);
        dc.PushOpacity(.55);
        dc.DrawEllipse(null, Detail, cap, 12,12);
        dc.Pop();
    }

    private static void DrawButton(DrawingContext dc, Point center, double press, double elapsed)
    {
        var radius = 8.5 - press * 1.7;
        dc.DrawEllipse(null, Line, center, radius,radius);
        if (press > 0)
        {
            dc.PushOpacity(press);
            dc.DrawEllipse(Ink, null, center, radius - 3,radius - 3);
            dc.Pop();
        }
        if (elapsed <= .08 || elapsed >= .48) return;
        var progress = (elapsed - .08) / .4;
        dc.PushOpacity((1 - progress) * .65);
        dc.DrawEllipse(null, Detail, center, 12 + progress * 13,12 + progress * 13);
        dc.Pop();
    }

    private static void DrawOutline(DrawingContext dc, double progress)
    {
        if (progress <= 0) return;
        if (progress >= 1) { dc.DrawGeometry(null, Line, Outline); return; }
        var last = Math.Clamp((int)(progress * OutlineSamples), 1, OutlineSamples);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(OutlinePoints[0], false, false);
            for (var i = 1; i <= last; i++) path.LineTo(OutlinePoints[i], true, false);
        }
        dc.DrawGeometry(null, Line, geometry);
        dc.DrawEllipse(Ink, null, OutlinePoints[last], 3,3);
    }

    private static double Press(double t, double start) => Smooth((t - start) / .09) * (1 - Smooth((t - start - .18) / .16));
    private static double Smooth(double value) { var x = Math.Clamp(value,0,1); return x * x * (3 - 2 * x); }
    private static Point[] SampleOutline()
    {
        Outline.Freeze();
        var points = new Point[OutlineSamples + 1];
        for (var i = 0; i <= OutlineSamples; i++) Outline.GetPointAtFractionLength((double)i / OutlineSamples, out points[i], out _);
        return points;
    }
    private static SolidColorBrush FrozenBrush(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
    private static Pen MakePen(Brush brush, double width)
    {
        var pen = new Pen(brush,width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze(); return pen;
    }

    public void Dispose() => Stop();
}
