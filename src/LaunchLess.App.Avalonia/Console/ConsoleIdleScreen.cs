using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Fullscreen Console idle screen showing live clock and ambient slideshow of captures/wallpapers.
/// Any controller, keyboard, or pointer input dismisses it cleanly.
/// </summary>
public sealed class ConsoleIdleScreen : Border
{
    private readonly Image _slideImage;
    private readonly TextBlock _clockText;
    private readonly TextBlock _dateText;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<string> _slides = [];
    private int _slideIndex;
    private int _secondsOnSlide;

    public event Action? DismissRequested;

    public ConsoleIdleScreen()
    {
        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(245, 12, 14, 18));
        _slideImage = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.45 };
        _clockText = new TextBlock { FontSize = 72, FontWeight = FontWeight.Light, Foreground = Brushes.White };
        _dateText = new TextBlock { FontSize = 20, Foreground = new SolidColorBrush(Color.FromArgb(210, 220, 228, 240)) };
        var hint = new TextBlock
        {
            Text = "Press any button or key to return to LaunchLess",
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.FromArgb(180, 200, 210, 225)),
            Margin = new Thickness(0, 12, 0, 0)
        };

        var overlay = new Grid();
        overlay.Children.Add(_slideImage);
        overlay.Children.Add(new Border
        {
            Padding = new Thickness(56),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new StackPanel { Spacing = 4, Children = { _clockText, _dateText, hint } }
        });
        Child = overlay;

        PointerPressed += (_, _) => Dismiss();
        _timer.Tick += (_, _) => Tick();
    }

    public void Activate(IReadOnlyList<string> slideImagePaths)
    {
        _slides = slideImagePaths.Where(File.Exists).ToArray();
        _slideIndex = 0;
        _secondsOnSlide = 0;
        IsVisible = true;
        UpdateClock();
        LoadCurrentSlide();
        _timer.Start();
    }

    public void Dismiss()
    {
        if (!IsVisible) return;
        _timer.Stop();
        IsVisible = false;
        DismissRequested?.Invoke();
    }

    private void Tick()
    {
        UpdateClock();
        if (_slides.Count > 1 && ++_secondsOnSlide >= 12)
        {
            _secondsOnSlide = 0;
            _slideIndex = (_slideIndex + 1) % _slides.Count;
            LoadCurrentSlide();
        }
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        _clockText.Text = now.ToString("HH:mm");
        _dateText.Text = now.ToString("dddd, dd MMMM");
    }

    private void LoadCurrentSlide()
    {
        if (_slides.Count == 0) { _slideImage.Source = null; return; }
        try
        {
            using var stream = File.OpenRead(_slides[_slideIndex]);
            _slideImage.Source = Bitmap.DecodeToWidth(stream, 1280);
        }
        catch { _slideImage.Source = null; }
    }
}
