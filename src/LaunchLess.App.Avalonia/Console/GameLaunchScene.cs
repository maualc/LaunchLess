using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Fullscreen launch transition scene displayed while preparing Proton/umu/wrappers and handing focus to a game.
/// </summary>
public sealed class GameLaunchScene : Border
{
    private readonly Image _coverImage;
    private readonly TextBlock _titleText;
    private readonly TextBlock _stageText;

    public GameLaunchScene()
    {
        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(242, 14, 16, 22));
        _coverImage = new Image { Width = 220, Height = 310, Stretch = Stretch.UniformToFill };
        _titleText = new TextBlock { FontSize = 36, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        _stageText = new TextBlock { FontSize = 18, Foreground = new SolidColorBrush(Color.FromArgb(210, 185, 198, 220)), TextAlignment = TextAlignment.Center };

        Child = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 18,
            MaxWidth = 680,
            Children =
            {
                new Border { CornerRadius = new CornerRadius(12), ClipToBounds = true, Child = _coverImage, HorizontalAlignment = HorizontalAlignment.Center },
                _titleText,
                _stageText,
                new ProgressBar { IsIndeterminate = true, Width = 320, Height = 6 }
            }
        };
    }

    public void ShowLaunching(string gameTitle, string stageDescription, string? coverPath = null)
    {
        _titleText.Text = gameTitle;
        _stageText.Text = stageDescription;
        _coverImage.Source = null;
        if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
        {
            try
            {
                using var stream = File.OpenRead(coverPath);
                _coverImage.Source = Bitmap.DecodeToWidth(stream, 320);
            }
            catch { }
        }
        IsVisible = true;
    }

    public void UpdateStage(string stageDescription) => _stageText.Text = stageDescription;
    public void Hide() => IsVisible = false;
}
