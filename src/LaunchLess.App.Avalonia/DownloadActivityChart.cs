using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LaunchLess.Desktop.Services.Downloads;

namespace LaunchLess.App.Avalonia;

internal sealed class DownloadActivityChart : Control
{
    private static readonly TimeSpan Duration = TimeSpan.FromMinutes(1);
    private readonly Queue<DownloadTelemetrySample> _samples = new();

    public void Add(DownloadTelemetrySample sample)
    {
        _samples.Enqueue(sample);
        while (_samples.TryPeek(out var oldest) && (sample.TimestampUtc - oldest.TimestampUtc > Duration || _samples.Count > 61))
            _samples.Dequeue();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var area = Bounds.Size.Deflate(new Thickness(2));
        if (area.Width <= 0 || area.Height <= 0 || _samples.Count == 0) return;
        var end = _samples.Last().TimestampUtc;
        var scale = Math.Max(1d, _samples.Max(sample =>
            Math.Max(sample.DownloadMiBPerSecond ?? 0, Math.Max(sample.ReadMiBPerSecond ?? 0, sample.WriteMiBPerSecond ?? 0))));
        var palette = AvaloniaAppearanceService.Current;
        var gridLine = new Pen(AvaloniaAppearanceService.Brush(palette, "LineBrush", "#343A46"));
        var downloadLine = new Pen(new SolidColorBrush(Color.Parse(palette.IsLight ? "#1D4ED8" : "#81A9FF")), 2);
        var readLine = new Pen(new SolidColorBrush(Color.Parse(palette.IsLight ? "#15803D" : "#8ED9B2")), 2);
        var writeLine = new Pen(new SolidColorBrush(Color.Parse(palette.IsLight ? "#B45309" : "#FFCA80")), 2);
        for (var index = 0; index <= 4; index++)
        {
            var y = 2 + area.Height * index / 4;
            context.DrawLine(gridLine, new Point(2, y), new Point(area.Width + 2, y));
        }
        DrawSeries(downloadLine, sample => sample.DownloadMiBPerSecond);
        DrawSeries(readLine, sample => sample.ReadMiBPerSecond);
        DrawSeries(writeLine, sample => sample.WriteMiBPerSecond);

        void DrawSeries(Pen line, Func<DownloadTelemetrySample, double?> select)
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
                var point = new Point(2 + area.Width * (1 - elapsed), 2 + area.Height * (1 - value / scale));
                if (previous is { } from) context.DrawLine(line, from, point);
                else context.DrawEllipse(line.Brush, null, point, 1.5, 1.5);
                previous = point;
            }
        }
    }
}
