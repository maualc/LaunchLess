using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LaunchLess.Desktop.Services.Downloads;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// 1:1 Windows DownloadActivityChart parity: 5-minute window, Y-axis numeric scale labels,
/// 5 horizontal gridlines, theme-bound solid/dashed/dotted series, and per-series visibility toggles.
/// </summary>
internal sealed class DownloadActivityChart : Control
{
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(5);
    private readonly Queue<DownloadTelemetrySample> _samples = new();

    public bool ShowDownload { get; set; } = true;
    public bool ShowRead { get; set; } = true;
    public bool ShowWrite { get; set; } = true;

    public double PeakDownloadMiBPerSecond => _samples.Count == 0
        ? 0
        : _samples.Max(s => s.DownloadMiBPerSecond ?? 0);

    public void Add(DownloadTelemetrySample sample)
    {
        _samples.Enqueue(sample);
        while (_samples.TryPeek(out var oldest) && (sample.TimestampUtc - oldest.TimestampUtc > Duration || _samples.Count > 305))
            _samples.Dequeue();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 40 || Bounds.Height <= 20) return;

        const double leftGutter = 42;
        const double padTop = 6;
        const double padRight = 6;
        const double padBottom = 6;
        var plotWidth = Math.Max(1, Bounds.Width - leftGutter - padRight);
        var plotHeight = Math.Max(1, Bounds.Height - padTop - padBottom);

        var maxValue = 1d;
        foreach (var s in _samples)
        {
            if (ShowDownload && s.DownloadMiBPerSecond is { } d && d > maxValue) maxValue = d;
            if (ShowRead && s.ReadMiBPerSecond is { } r && r > maxValue) maxValue = r;
            if (ShowWrite && s.WriteMiBPerSecond is { } w && w > maxValue) maxValue = w;
        }
        var scale = Math.Ceiling(maxValue * 1.15);
        if (scale < 1) scale = 1;

        var palette = AvaloniaAppearanceService.Current;
        var gridBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");
        var readBrush = AvaloniaAppearanceService.Brush(palette, "DownloadReadBrush", "#B3B3B3");
        var writeBrush = AvaloniaAppearanceService.Brush(palette, "DownloadWriteBrush", "#777777");

        var gridPen = new Pen(gridBrush, 1);
        var typeface = new Typeface(FontFamily.Default);

        // 5 horizontal gridlines + Y-axis labels
        for (var i = 0; i <= 4; i++)
        {
            var y = padTop + plotHeight * i / 4.0;
            context.DrawLine(gridPen, new Point(leftGutter, y), new Point(leftGutter + plotWidth, y));

            var labelValue = scale * (4 - i) / 4.0;
            var labelStr = labelValue >= 10 ? labelValue.ToString("0", CultureInfo.CurrentCulture) : labelValue.ToString("0.0", CultureInfo.CurrentCulture);
            var ft = new FormattedText(labelStr, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, mutedBrush);
            context.DrawText(ft, new Point(Math.Max(0, leftGutter - ft.Width - 6), Math.Clamp(y - ft.Height / 2, 0, Bounds.Height - ft.Height)));
        }

        if (_samples.Count == 0) return;
        var end = _samples.Last().TimestampUtc;

        var downloadPen = new Pen(accentBrush, 2.3, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var readPen = new Pen(readBrush, 1.7, new DashStyle([4, 2], 0), PenLineCap.Round, PenLineJoin.Round);
        var writePen = new Pen(writeBrush, 1.7, new DashStyle([1, 2], 0), PenLineCap.Round, PenLineJoin.Round);

        if (ShowWrite) DrawSeries(writePen, s => s.WriteMiBPerSecond);
        if (ShowRead) DrawSeries(readPen, s => s.ReadMiBPerSecond);
        if (ShowDownload) DrawSeries(downloadPen, s => s.DownloadMiBPerSecond);

        void DrawSeries(Pen pen, Func<DownloadTelemetrySample, double?> select)
        {
            Point? previous = null;
            foreach (var sample in _samples)
            {
                if (select(sample) is not { } value)
                {
                    previous = null;
                    continue;
                }
                var elapsed = Math.Clamp((end - sample.TimestampUtc).TotalSeconds / Duration.TotalSeconds, 0, 1);
                var x = leftGutter + plotWidth * (1 - elapsed);
                var y = padTop + plotHeight * (1 - Math.Clamp(value / scale, 0, 1));
                var point = new Point(x, y);
                if (previous is { } from) context.DrawLine(pen, from, point);
                else context.DrawEllipse(pen.Brush, null, point, 1.5, 1.5);
                previous = point;
            }
        }
    }
}
