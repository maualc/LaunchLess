using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

// One scene per launch attempt: progress changes must not restart the artwork or its motion.
internal sealed class GameLaunchScene : Grid
{
    private readonly Image _art = new CenteredCropImage { Stretch = Stretch.UniformToFill, RenderTransformOrigin = new Point(.5, .5) };
    private readonly Image _logo = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _title;
    private readonly TextBlock _status = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _detail = new() { FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16) };
    private readonly Border _recovery;
    private readonly Button _return;
    private readonly bool _motion;
    private readonly ScaleTransform _zoom = new(1, 1);
    private readonly FileImageConverter _images = new();
    private readonly List<Action> _detachDownloads = [];
    private bool _disposed;

    public GameLaunchScene(Game? game, string title, bool motion, Action dismiss, Action returnToGame)
    {
        Background = Brushes.Black;
        ClipToBounds = true;
        Focusable = true;
        FocusVisualStyle = null;
        _motion = motion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(this, title);
        AutomationProperties.SetHelpText(this, LocalizationService.TranslateKey("GameLaunchScreenTitle"));
        Children.Add(_art);
        _art.RenderTransform = _zoom;
        RenderOptions.SetBitmapScalingMode(_art, BitmapScalingMode.HighQuality);
        Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(72, 0, 0, 0)), IsHitTestVisible = false });

        _title = new TextBlock
        {
            Text = title, FontSize = 64, FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
        };
        var identity = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(_title);
        identity.Children.Add(_logo);
        Children.Add(identity);
        SizeChanged += (_, _) =>
        {
            identity.Width = Math.Min(980, ActualWidth * .58);
            identity.MaxHeight = ActualHeight * .38;
            _title.FontSize = Math.Clamp(ActualWidth / 22, 28, 76);
        };

        var copy = new StackPanel();
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        copy.Children.Add(_status);
        copy.Children.Add(_detail);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        _return = new Button { Content = LocalizationService.TranslateKey("GameLaunchReturnToGame"), MinHeight = 42, Margin = new Thickness(6) };
        _return.SetResourceReference(StyleProperty, "PrimaryButton");
        _return.Click += (_, _) => returnToGame();
        actions.Children.Add(_return);
        var close = new Button { Content = LocalizationService.TranslateKey("GameLaunchDismiss"), MinHeight = 42, Margin = new Thickness(6) };
        close.SetResourceReference(StyleProperty, "SecondaryButton");
        close.Click += (_, _) => dismiss();
        actions.Children.Add(close);
        copy.Children.Add(actions);
        _recovery = new Border
        {
            Child = copy, Padding = new Thickness(24), Margin = new Thickness(24), MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed
        };
        _recovery.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        Children.Add(_recovery);
        Loaded += (_, _) => StartMotion();
        Unloaded += (_, _) => Dispose();
        if (game is not null)
        {
            LoadFirst(_art, game.HeroArtworkCandidates.Concat(new[] { game.ArtworkSource }).OfType<string>(), 1600, () => { });
            LoadFirst(_logo, new[] { game.LogoSource }.OfType<string>(), 1000, () => _title.Visibility = Visibility.Collapsed);
        }
    }

    private void LoadFirst(Image target, IEnumerable<string> paths, int width, Action ready)
    {
        var candidates = new Queue<string>(paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct());
        void Next()
        {
            if (_disposed) return;
            while (candidates.TryDequeue(out var path))
            {
                if (_images.Convert(path, typeof(ImageSource), width, CultureInfo.InvariantCulture) is not BitmapImage bitmap) continue;
                if (!bitmap.IsDownloading)
                {
                    if (bitmap.PixelWidth <= 0) continue;
                    target.Source = ReferenceEquals(target, _logo) ? GameLogoArtwork.CropTransparency(bitmap) : bitmap;
                    ready();
                    return;
                }
                EventHandler? completed = null;
                EventHandler<ExceptionEventArgs>? failed = null;
                Action detach = () => { bitmap.DownloadCompleted -= completed; bitmap.DownloadFailed -= failed; };
                completed = (_, _) =>
                {
                    detach();
                    if (_disposed) return;
                    target.Source = ReferenceEquals(target, _logo) ? GameLogoArtwork.CropTransparency(bitmap) : bitmap;
                    ready();
                };
                failed = (_, _) => { detach(); Next(); };
                bitmap.DownloadCompleted += completed;
                bitmap.DownloadFailed += failed;
                _detachDownloads.Add(detach);
                return;
            }
        }
        Next();
    }

    public void Update(GameLaunchSnapshot snapshot, bool canReturn, string? focusRecovery = null, bool showStatus = false)
    {
        var show = showStatus || focusRecovery is not null
            || snapshot.State is GameLaunchState.Failed or GameLaunchState.TimedOut or GameLaunchState.WaitingForAccount;
        var wasVisible = _recovery.Visibility == Visibility.Visible;
        _recovery.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _return.Visibility = canReturn ? Visibility.Visible : Visibility.Collapsed;
        _status.Text = LocalizationService.TranslateKey(snapshot.State switch
        {
            GameLaunchState.Failed => "GameLaunchFailed",
            GameLaunchState.TimedOut => "GameLaunchTimedOut",
            GameLaunchState.WaitingForAccount => "GameLaunchWaitingForAccountTitle",
            GameLaunchState.Running or GameLaunchState.WindowAvailable => "GameLaunchRunning",
            _ => "GameLaunchScreenTitle"
        });
        _detail.Text = focusRecovery ?? snapshot.Detail ?? "";
        AutomationProperties.SetItemStatus(this, snapshot.State.ToString());
        if (show && !wasVisible) _recovery.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void StartMotion()
    {
        if (!_motion || _disposed) return;
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)) { FillBehavior = FillBehavior.Stop });
        var drift = new DoubleAnimation(1.02, 1.10, TimeSpan.FromSeconds(20)) { EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut } };
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty, drift);
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty, drift);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var detach in _detachDownloads) detach();
        _detachDownloads.Clear();
        BeginAnimation(OpacityProperty, null);
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }
}
