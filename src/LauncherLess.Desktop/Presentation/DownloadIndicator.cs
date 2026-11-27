using LauncherLess.Desktop.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop.Presentation;

/// <summary>Download feedback shared by library covers and navigation.</summary>
public sealed class DownloadIndicator : FrameworkElement
{
    private static readonly Geometry Arrow = FrozenGeometry("M16,7 V18 M12,14 L16,18 L20,14");
    private static readonly Geometry Tray = FrozenGeometry("M9,20 V24 H23 V20");
    public static readonly DependencyProperty JobsProperty = DependencyProperty.Register(nameof(Jobs), typeof(ObservableCollection<DownloadJob>), typeof(DownloadIndicator), new PropertyMetadata(null, Changed));
    public static readonly DependencyProperty GameIdProperty = DependencyProperty.Register(nameof(GameId), typeof(long), typeof(DownloadIndicator), new PropertyMetadata(0L, Changed));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(DownloadIndicator), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyPropertyKey HasJobPropertyKey = DependencyProperty.RegisterReadOnly(nameof(HasJob), typeof(bool), typeof(DownloadIndicator), new PropertyMetadata(false));
    public static readonly DependencyProperty HasJobProperty = HasJobPropertyKey.DependencyProperty;
    private static readonly DependencyProperty PhaseProperty = DependencyProperty.Register("Phase", typeof(double), typeof(DownloadIndicator), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    private readonly HashSet<DownloadJob> _observed = [];
    private ObservableCollection<DownloadJob>? _collection;
    private DownloadJob? _job;
    private Window? _hostWindow;
    private bool _animating;

    public ObservableCollection<DownloadJob>? Jobs { get => (ObservableCollection<DownloadJob>?)GetValue(JobsProperty); set => SetValue(JobsProperty, value); }
    public long GameId { get => (long)GetValue(GameIdProperty); set => SetValue(GameIdProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public bool HasJob => (bool)GetValue(HasJobProperty);

    public DownloadIndicator()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) => { AttachHostWindow(); Observe(); };
        Unloaded += (_, _) => { DetachHostWindow(); Detach(); SetAnimation(false); };
        IsVisibleChanged += (_, _) => Refresh();
    }

    private void AttachHostWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_hostWindow, window)) return;
        DetachHostWindow();
        if (window is null) return;
        _hostWindow = window;
        window.StateChanged += HostWindow_StateChanged;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is not { } window) return;
        window.StateChanged -= HostWindow_StateChanged;
        _hostWindow = null;
    }

    private void HostWindow_StateChanged(object? sender, EventArgs e) => Refresh();

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((DownloadIndicator)d).Observe();

    private void Detach()
    {
        if (_collection is not null) CollectionChangedEventManager.RemoveHandler(_collection, CollectionChanged);
        foreach (var job in _observed) PropertyChangedEventManager.RemoveHandler(job, JobChanged, "");
        _observed.Clear();
        _collection = null;
    }

    private void Observe()
    {
        Detach();
        if (!IsLoaded) return;
        _collection = Jobs;
        if (_collection is not null)
        {
            CollectionChangedEventManager.AddHandler(_collection, CollectionChanged);
            foreach (var job in _collection.Where(job => GameId == 0 || job.GameId == GameId))
                if (_observed.Add(job)) PropertyChangedEventManager.AddHandler(job, JobChanged, "");
        }
        Refresh();
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Observe();
    private void JobChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Dispatcher.CheckAccess()) Refresh();
        else Dispatcher.BeginInvoke(new Action(Refresh));
    }

    private void Refresh()
    {
        _job = _observed.FirstOrDefault(job => job.State == "Downloading")
            ?? _observed.FirstOrDefault(job => job.State == "Paused");
        SetValue(HasJobPropertyKey, _job is not null);
        var window = _hostWindow ?? Window.GetWindow(this);
        var windowDrawable = window is null || window.IsVisible && window.WindowState != WindowState.Minimized;
        SetAnimation(IsLoaded && IsVisible && windowDrawable && _job?.State == "Downloading" && SystemParameters.ClientAreaAnimation);
        InvalidateVisual();
    }

    private void SetAnimation(bool active)
    {
        if (_animating == active) return;
        _animating = active;
        BeginAnimation(PhaseProperty, active ? new DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.25)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var scale = Math.Min(ActualWidth, ActualHeight) / 32;
        if (scale <= 0) return;
        dc.PushTransform(new TranslateTransform((ActualWidth - 32 * scale) / 2, (ActualHeight - 32 * scale) / 2));
        dc.PushTransform(new ScaleTransform(scale, scale));
        var pen = new Pen(Stroke, 1.7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        var phase = (double)GetValue(PhaseProperty);
        // The active glyph reserves room for its progress ring. At rest, use that
        // space for the glyph itself so it matches the other navigation icons.
        if (_job is null)
            dc.PushTransform(new MatrixTransform(new Matrix(1.45, 0, 0, 1.45, -7.2, -7.2)));
        if (_job is not null)
        {
            dc.PushOpacity(.25);
            dc.DrawEllipse(null, pen, new Point(16, 16), 14, 14);
            dc.Pop();
            var unknown = _job.State == "Downloading" && _job.IsProgressIndeterminate;
            var progress = double.IsFinite(_job.DisplayProgressPercent) ? Math.Clamp(_job.DisplayProgressPercent / 100, 0, 1) : 0;
            DrawArc(dc, pen, unknown ? phase * 360 : 0, unknown ? 90 : progress * 359.99);
        }
        dc.DrawGeometry(null, pen, Tray);
        dc.PushClip(new RectangleGeometry(new Rect(8, 5, 16, 15)));
        if (_animating)
        {
            DrawArrow(dc, pen, phase * 15);
            DrawArrow(dc, pen, phase * 15 - 15);
        }
        else DrawArrow(dc, pen, 0);
        dc.Pop();
        if (_job is null) dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    private static void DrawArrow(DrawingContext dc, Pen pen, double offset)
    {
        dc.PushTransform(new TranslateTransform(0, offset));
        dc.DrawGeometry(null, pen, Arrow);
        dc.Pop();
    }

    private static void DrawArc(DrawingContext dc, Pen pen, double start, double sweep)
    {
        if (sweep <= 0) return;
        Point At(double angle) { var radians = (angle - 90) * Math.PI / 180; return new Point(16 + 14 * Math.Cos(radians), 16 + 14 * Math.Sin(radians)); }
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(At(start), false, false);
            context.ArcTo(At(start + sweep), new Size(14, 14), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, pen, geometry);
    }

    private static Geometry FrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}
