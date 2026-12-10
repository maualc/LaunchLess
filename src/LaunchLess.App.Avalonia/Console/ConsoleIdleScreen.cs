using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Fullscreen Console idle screen with smooth crossfade and Ken Burns slow pan/zoom over library hero/cover
/// artwork and captures, live clock, active downloads/friends status pill, and instant wake on any input.
/// </summary>
public sealed class ConsoleIdleScreen : Border
{
    private const double SlideDurationSeconds = 11.0;
    private const double CrossfadeSeconds = 1.4;

    private readonly Image _slideLayerA;
    private readonly Image _slideLayerB;
    private readonly ScaleTransform _scaleA = new(1.0, 1.0);
    private readonly TranslateTransform _panA = new(0, 0);
    private readonly ScaleTransform _scaleB = new(1.0, 1.0);
    private readonly TranslateTransform _panB = new(0, 0);
    private readonly TextBlock _clockText;
    private readonly TextBlock _dateText;
    private readonly Border _statusPill;
    private readonly TextBlock _statusPillText;
    private readonly DispatcherTimer _animTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<string> _slides = [];
    private Bitmap? _bitmapA;
    private Bitmap? _bitmapB;
    private int _slideIndex;
    private bool _showingA = true;
    private double _elapsedOnSlide;
    private double _fadeProgress = 1.0;
    private double _panDirectionX = 1.0;
    private double _panDirectionY = -1.0;
    private Point? _lastPointerPos;

    public bool ReducedMotion { get; set; }
    public event Action? DismissRequested;

    public ConsoleIdleScreen()
    {
        IsVisible = false;
        ClipToBounds = true;
        Background = new SolidColorBrush(Color.FromArgb(250, 10, 12, 18));

        _slideLayerA = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0.52,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new TransformGroup { Children = { _scaleA, _panA } }
        };
        _slideLayerB = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = new TransformGroup { Children = { _scaleB, _panB } }
        };

        var scrim = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(100, 8, 10, 16), 0.0),
                    new GradientStop(Color.FromArgb(80, 8, 10, 16), 0.45),
                    new GradientStop(Color.FromArgb(225, 8, 10, 16), 1.0)
                ]
            }
        };

        _clockText = new TextBlock { FontSize = 78, FontWeight = FontWeight.Light, Foreground = Brushes.White };
        _dateText = new TextBlock { FontSize = 22, Foreground = new SolidColorBrush(Color.FromArgb(220, 220, 228, 240)) };

        _statusPillText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#DCE8FF"))
        };
        _statusPill = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(999),
            Background = new SolidColorBrush(Color.FromArgb(190, 22, 28, 42)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(120, 120, 175, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 8),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 42, 48, 0),
            Child = _statusPillText
        };

        var hint = new TextBlock
        {
            Text = Loc.T("UiIdleWakeHint", "Press any button, key, or move to return to LaunchLess"),
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.FromArgb(185, 200, 212, 230)),
            Margin = new Thickness(0, 12, 0, 0)
        };

        var overlay = new Grid();
        overlay.Children.Add(_slideLayerA);
        overlay.Children.Add(_slideLayerB);
        overlay.Children.Add(scrim);
        overlay.Children.Add(_statusPill);
        overlay.Children.Add(new Border
        {
            Padding = new Thickness(56),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new StackPanel { Spacing = 4, Children = { _clockText, _dateText, hint } }
        });
        Child = overlay;

        PointerPressed += (_, _) => Dismiss();
        PointerMoved += (_, e) =>
        {
            var pos = e.GetPosition(this);
            if (_lastPointerPos is { } prev && (Math.Abs(pos.X - prev.X) > 24 || Math.Abs(pos.Y - prev.Y) > 24))
                Dismiss();
            else if (_lastPointerPos is null)
                _lastPointerPos = pos;
        };

        _clockTimer.Tick += (_, _) => UpdateClock();
        _animTimer.Tick += (_, _) => AnimationTick();
    }

    public void Activate(IReadOnlyList<string> slideImagePaths) => Activate(slideImagePaths, null);

    public void Activate(IReadOnlyList<string> slideImagePaths, string? statusPillText)
    {
        _slides = slideImagePaths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _slideIndex = 0;
        _elapsedOnSlide = 0;
        _fadeProgress = 1.0;
        _showingA = true;
        _lastPointerPos = null;
        UpdateStatusPill(statusPillText);
        IsVisible = true;
        UpdateClock();
        LoadInitialSlide();
        _clockTimer.Start();
        _animTimer.Start();
    }

    public void UpdateStatusPill(string? statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText))
        {
            _statusPill.IsVisible = false;
            _statusPillText.Text = "";
        }
        else
        {
            _statusPillText.Text = statusText;
            _statusPill.IsVisible = true;
        }
    }

    public void Dismiss()
    {
        if (!IsVisible) return;
        _animTimer.Stop();
        _clockTimer.Stop();
        IsVisible = false;
        _lastPointerPos = null;
        DismissRequested?.Invoke();
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        _clockText.Text = now.ToString("HH:mm");
        _dateText.Text = now.ToString("dddd, dd MMMM");
    }

    private void AnimationTick()
    {
        if (!IsVisible) return;
        const double dt = 0.033;
        _elapsedOnSlide += dt;

        // Crossfade between layers
        if (_fadeProgress < 1.0)
        {
            _fadeProgress = ReducedMotion ? 1.0 : Math.Min(1.0, _fadeProgress + dt / CrossfadeSeconds);
            const double targetAlpha = 0.56;
            if (_showingA)
            {
                _slideLayerA.Opacity = targetAlpha * _fadeProgress;
                _slideLayerB.Opacity = targetAlpha * (1.0 - _fadeProgress);
            }
            else
            {
                _slideLayerB.Opacity = targetAlpha * _fadeProgress;
                _slideLayerA.Opacity = targetAlpha * (1.0 - _fadeProgress);
            }
        }

        // Gentle Ken Burns pan & zoom on the active slide
        if (!ReducedMotion && _slides.Count > 0)
        {
            var t = Math.Clamp(_elapsedOnSlide / SlideDurationSeconds, 0.0, 1.0);
            var scale = 1.02 + 0.08 * t;
            var dx = _panDirectionX * 26.0 * (t - 0.5);
            var dy = _panDirectionY * 14.0 * (t - 0.5);
            if (_showingA)
            {
                _scaleA.ScaleX = _scaleA.ScaleY = scale;
                _panA.X = dx;
                _panA.Y = dy;
            }
            else
            {
                _scaleB.ScaleX = _scaleB.ScaleY = scale;
                _panB.X = dx;
                _panB.Y = dy;
            }
        }

        if (_slides.Count > 1 && _elapsedOnSlide >= SlideDurationSeconds)
        {
            _elapsedOnSlide = 0;
            _slideIndex = (_slideIndex + 1) % _slides.Count;
            _showingA = !_showingA;
            _fadeProgress = 0.0;
            _panDirectionX = (_slideIndex % 2 == 0) ? 1.0 : -1.0;
            _panDirectionY = (_slideIndex % 3 == 0) ? -1.0 : 1.0;
            LoadSlideIntoLayer(_showingA);
        }
    }

    private void LoadInitialSlide()
    {
        _slideLayerA.Opacity = 0.56;
        _slideLayerB.Opacity = 0;
        _scaleA.ScaleX = _scaleA.ScaleY = 1.02;
        _panA.X = _panA.Y = 0;
        LoadSlideIntoLayer(targetA: true);
    }

    private void LoadSlideIntoLayer(bool targetA)
    {
        if (_slides.Count == 0)
        {
            _slideLayerA.Source = null;
            _slideLayerB.Source = null;
            return;
        }
        Bitmap? decoded = null;
        try
        {
            using var stream = File.OpenRead(_slides[_slideIndex]);
            decoded = Bitmap.DecodeToWidth(stream, 1440);
        }
        catch { decoded = null; }

        if (targetA)
        {
            var old = _bitmapA;
            _bitmapA = decoded;
            _slideLayerA.Source = decoded;
            old?.Dispose();
        }
        else
        {
            var old = _bitmapB;
            _bitmapB = decoded;
            _slideLayerB.Source = decoded;
            old?.Dispose();
        }
    }
}
