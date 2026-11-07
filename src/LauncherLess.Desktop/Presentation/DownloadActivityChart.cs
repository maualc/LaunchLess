using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Downloads;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace LauncherLess.Desktop.Presentation;

public sealed class DownloadActivityChart : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(nameof(Samples),
        typeof(IEnumerable<DownloadTelemetrySample>), typeof(DownloadActivityChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, SamplesChanged));
    public static readonly DependencyProperty ShowDownloadProperty = DependencyProperty.Register(nameof(ShowDownload),
        typeof(bool), typeof(DownloadActivityChart), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowReadProperty = DependencyProperty.Register(nameof(ShowRead),
        typeof(bool), typeof(DownloadActivityChart), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowWriteProperty = DependencyProperty.Register(nameof(ShowWrite),
        typeof(bool), typeof(DownloadActivityChart), new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<DownloadTelemetrySample>? Samples { get => (IEnumerable<DownloadTelemetrySample>?)GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }
    public bool ShowDownload { get => (bool)GetValue(ShowDownloadProperty); set => SetValue(ShowDownloadProperty, value); }
    public bool ShowRead { get => (bool)GetValue(ShowReadProperty); set => SetValue(ShowReadProperty, value); }
    public bool ShowWrite { get => (bool)GetValue(ShowWriteProperty); set => SetValue(ShowWriteProperty, value); }

    static DownloadActivityChart() => DefaultStyleKeyProperty.OverrideMetadata(typeof(DownloadActivityChart),
        new FrameworkPropertyMetadata(typeof(DownloadActivityChart)));

    public DownloadActivityChart()
    {
        Focusable = false;
        MinHeight = 118;
        Height = 136;
        SnapsToDevicePixels = true;
        MouseMove += Chart_MouseMove;
        MouseLeave += (_, _) => ToolTip = null;
    }

    private static void SamplesChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        if (source is not DownloadActivityChart chart) return;
        if (args.OldValue is INotifyCollectionChanged oldCollection) oldCollection.CollectionChanged -= chart.Samples_CollectionChanged;
        if (args.NewValue is INotifyCollectionChanged newCollection) newCollection.CollectionChanged += chart.Samples_CollectionChanged;
        chart.InvalidateVisual();
    }

    private void Samples_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var windowEnd = DateTimeOffset.UtcNow;
        var windowStart = windowEnd - TimeSpan.FromMinutes(5);
        var samples = Samples?.Where(sample => sample.TimestampUtc >= windowStart && sample.TimestampUtc <= windowEnd).ToArray() ?? [];
        var plot = new Rect(36, 8, Math.Max(0, ActualWidth - 43), Math.Max(0, ActualHeight - 18));
        if (plot.Width <= 0 || plot.Height <= 0) return;

        var maximum = samples.SelectMany(sample => new[] { sample.DownloadMiBPerSecond, sample.ReadMiBPerSecond, sample.WriteMiBPerSecond })
            .Where(value => value is double rate && double.IsFinite(rate)).Select(value => value!.Value).DefaultIfEmpty(0).Max();
        var scale = NiceMaximum(maximum);
        var gridBrush = ResourceBrush("LineBrush", Color.FromArgb(45, 128, 128, 128));
        var labelBrush = ResourceBrush("MutedBrush", Color.FromRgb(179, 179, 179));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (var tick = 0; tick <= 4; tick++)
        {
            var y = plot.Bottom - plot.Height * tick / 4d;
            dc.DrawLine(new Pen(gridBrush, 1), new Point(plot.Left, y), new Point(plot.Right, y));
            var label = new FormattedText((scale * tick / 4d).ToString("0.#", CultureInfo.CurrentCulture), CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 9, labelBrush, dpi);
            dc.DrawText(label, new Point(0, y - label.Height / 2));
        }

        if (samples.Length < 2) return;
        if (ShowDownload) DrawSeries(dc, samples, plot, windowStart, scale, sample => sample.DownloadMiBPerSecond, SeriesBrush(0), 2.3, null);
        if (ShowRead) DrawSeries(dc, samples, plot, windowStart, scale, sample => sample.ReadMiBPerSecond, SeriesBrush(1), 1.7, new DashStyle([4, 2], 0));
        if (ShowWrite) DrawSeries(dc, samples, plot, windowStart, scale, sample => sample.WriteMiBPerSecond, SeriesBrush(2), 1.7, new DashStyle([1, 2], 0));
    }

    private static void DrawSeries(DrawingContext dc, DownloadTelemetrySample[] samples, Rect plot, DateTimeOffset windowStart, double scale,
        Func<DownloadTelemetrySample, double?> selector, Brush brush, double thickness, DashStyle? dash)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var activeSegment = false;
            DateTimeOffset? previousTimestamp = null;
            for (var index = 0; index < samples.Length; index++)
            {
                if (previousTimestamp is DateTimeOffset previous && samples[index].TimestampUtc - previous > TimeSpan.FromMilliseconds(1800))
                    activeSegment = false;
                var value = selector(samples[index]);
                previousTimestamp = samples[index].TimestampUtc;
                if (value is not double rate || !double.IsFinite(rate)) { activeSegment = false; continue; }
                var elapsed = (samples[index].TimestampUtc - windowStart).TotalSeconds;
                var x = plot.Left + plot.Width * Math.Clamp(elapsed / 300d, 0, 1);
                var y = plot.Bottom - plot.Height * Math.Clamp(rate / scale, 0, 1);
                if (!activeSegment) { context.BeginFigure(new Point(x, y), false, false); activeSegment = true; }
                else context.LineTo(new Point(x, y), true, false);
            }
        }
        geometry.Freeze();
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round, DashStyle = dash };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geometry);
    }

    private void Chart_MouseMove(object sender, MouseEventArgs e)
    {
        var windowEnd = DateTimeOffset.UtcNow;
        var windowStart = windowEnd - TimeSpan.FromMinutes(5);
        var samples = Samples?.Where(sample => sample.TimestampUtc >= windowStart && sample.TimestampUtc <= windowEnd).ToArray() ?? [];
        if (samples.Length == 0 || ActualWidth <= 0) { ToolTip = null; return; }
        const double left = 36;
        var width = Math.Max(1, ActualWidth - 43);
        var target = windowStart + TimeSpan.FromSeconds(Math.Clamp((e.GetPosition(this).X - left) / width, 0, 1) * 300d);
        var sample = samples.MinBy(candidate => Math.Abs((candidate.TimestampUtc - target).Ticks))!;
        string Value(double? value) => value is double rate ? $"{rate:0.##} MiB/s" : LocalizationService.Translate("No data");
        ToolTip = LocalizationService.Format("{0}\nDownload: {1}\nRead: {2}\nWrite: {3}", sample.TimestampUtc.ToLocalTime().ToString("t", CultureInfo.CurrentCulture),
            Value(sample.DownloadMiBPerSecond), Value(sample.ReadMiBPerSecond), Value(sample.WriteMiBPerSecond));
    }

    private Brush SeriesBrush(int index) => ResourceBrush(index switch { 0 => "AccentBrush", 1 => "DownloadReadBrush", _ => "DownloadWriteBrush" },
        index switch { 0 => Color.FromRgb(230, 230, 230), 1 => Color.FromRgb(179, 179, 179), _ => Color.FromRgb(119, 119, 119) });

    private Brush ResourceBrush(string key, Color fallback) => TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    private static double NiceMaximum(double maximum)
    {
        if (!double.IsFinite(maximum) || maximum <= 0) return 1;
        var power = Math.Pow(10, Math.Floor(Math.Log10(maximum)));
        var fraction = maximum / power;
        var nice = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10;
        return nice * power;
    }
}
