using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Fullscreen launch transition scene displayed while preparing Proton/umu/wrappers/emulators and handing focus to a game.
/// </summary>
public sealed class GameLaunchScene : Border
{
    private readonly Image _heroBackdrop;
    private readonly Image _coverImage;
    private readonly Border _coverFrame;
    private readonly TextBlock _titleText;
    private readonly TextBlock _stageText;
    private readonly TextBlock _badgeText;
    private Bitmap? _coverBitmap;
    private Bitmap? _heroBitmap;

    public GameLaunchScene()
    {
        IsVisible = false;
        ClipToBounds = true;
        Background = new SolidColorBrush(Color.FromArgb(246, 12, 15, 22));

        _heroBackdrop = new Image { Stretch = Stretch.UniformToFill, Opacity = 0.28, IsHitTestVisible = false };
        var scrim = new Border
        {
            IsHitTestVisible = false,
            Background = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.45, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.45, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.75, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.75, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(145, 12, 16, 24), 0.0),
                    new GradientStop(Color.FromArgb(242, 10, 12, 18), 1.0)
                ]
            }
        };

        _coverImage = new Image { Width = 230, Height = 324, Stretch = Stretch.UniformToFill };
        _coverFrame = new Border
        {
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            BorderBrush = new SolidColorBrush(Color.FromArgb(140, 122, 162, 247)),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _coverImage
        };

        _badgeText = new TextBlock
        {
            Text = "LAUNCHING",
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            LetterSpacing = 1.8,
            Foreground = new SolidColorBrush(Color.Parse("#89B4FA")),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _titleText = new TextBlock
        {
            FontSize = 38,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        _stageText = new TextBlock
        {
            FontSize = 18,
            Foreground = new SolidColorBrush(Color.FromArgb(220, 196, 208, 228)),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };

        var content = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 16,
            MaxWidth = 720,
            Children =
            {
                _coverFrame,
                _badgeText,
                _titleText,
                _stageText,
                new ProgressBar { IsIndeterminate = true, Width = 340, Height = 6 }
            }
        };

        Child = new Grid { Children = { _heroBackdrop, scrim, content } };
    }

    public void ShowLaunching(string gameTitle, string stageDescription, string? coverPath = null) =>
        ShowLaunching(gameTitle, stageDescription, coverPath, heroPath: null, badge: null);

    public void ShowLaunching(string gameTitle, string stageDescription, string? coverPath, string? heroPath, string? badge)
    {
        _titleText.Text = gameTitle;
        _stageText.Text = stageDescription;
        _badgeText.Text = string.IsNullOrWhiteSpace(badge) ? "LAUNCHING" : badge.ToUpperInvariant();

        _coverImage.Source = null;
        _coverBitmap?.Dispose();
        _coverBitmap = null;
        if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
        {
            try
            {
                using var stream = File.OpenRead(coverPath);
                _coverBitmap = Bitmap.DecodeToWidth(stream, 360);
                _coverImage.Source = _coverBitmap;
            }
            catch { }
        }
        _coverFrame.IsVisible = _coverBitmap is not null;

        _heroBackdrop.Source = null;
        _heroBitmap?.Dispose();
        _heroBitmap = null;
        var backdropSource = !string.IsNullOrWhiteSpace(heroPath) && File.Exists(heroPath) ? heroPath : coverPath;
        if (!string.IsNullOrWhiteSpace(backdropSource) && File.Exists(backdropSource))
        {
            try
            {
                using var stream = File.OpenRead(backdropSource);
                _heroBitmap = Bitmap.DecodeToWidth(stream, 1280);
                _heroBackdrop.Source = _heroBitmap;
            }
            catch { }
        }

        IsVisible = true;
    }

    public void UpdateStage(string stageDescription) => _stageText.Text = stageDescription;
    public void Hide() => IsVisible = false;
}
