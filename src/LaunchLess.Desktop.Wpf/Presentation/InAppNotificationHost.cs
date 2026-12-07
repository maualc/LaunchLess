using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

// The notifications of InAppNotificationCenter, drawn inside one window: a card at the top right that slides in from the right and
// leaves the same way. It never takes focus or input (hit testing is off), so a card can't take the controller's buttons. It shows
// only while its window can show it (canShow): a menu, a launch screen or another window in front keeps the card waiting.
internal sealed class InAppNotificationHost : Grid
{
    private const double SlideDistance = 40;
    private readonly InAppNotificationCenter _center;
    private readonly Func<bool> _canShow;
    private readonly Func<long, Game?> _findGame;
    private readonly Func<bool> _motion;
    private readonly Func<bool> _soundOn;
    private readonly Action<InAppNotificationKind> _playSound;
    private readonly Grid _slot = new() { Opacity = 0 };
    private readonly TranslateTransform _slide = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private InAppNotification? _shown;
    private FrameworkElement? _card;

    public InAppNotificationHost(InAppNotificationCenter center, double topOffset, Func<bool> canShow, Func<long, Game?> findGame,
        Func<bool> motion, Func<bool> soundOn, Action<InAppNotificationKind> playSound)
    {
        _center = center;
        _canShow = canShow;
        _findGame = findGame;
        _motion = motion;
        _soundOn = soundOn;
        _playSound = playSound;
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, topOffset, 24, 0);
        _slot.RenderTransform = _slide;
        _slot.HorizontalAlignment = HorizontalAlignment.Right;
        _slot.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetLiveSetting(_slot, AutomationLiveSetting.Polite);
        Children.Add(_slot);
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            _center.Changed += CenterChanged;
            Refresh();
            SyncTimer();
        };
        Unloaded += (_, _) =>
        {
            _center.Changed -= CenterChanged;
            _timer.Stop();
        };
    }

    private void CenterChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess())
        {
            Refresh();
            SyncTimer();
            return;
        }
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            Refresh();
            SyncTimer();
        }));
    }

    private void SyncTimer()
    {
        var active = IsLoaded && (_shown is not null || _center.Current is not null || _center.Pending > 0);
        if (active && !_timer.IsEnabled) _timer.Start();
        else if (!active && _timer.IsEnabled) _timer.Stop();
    }

    // Draws what the center holds while this window is the one that can show it, and clears it otherwise. The center itself moves
    // on from one place only (MainWindow's timer), so two windows never advance or requeue the same card.
    private void Refresh()
    {
        var current = _center.Current;
        if (current is not null && _canShow())
        {
            if (!ReferenceEquals(current, _shown)) Show(current);
            SyncTimer();
            return;
        }
        if (_shown is not null) Hide();
        SyncTimer();
    }

    private void Show(InAppNotification notification)
    {
        _shown = notification;
        _card = CreateCard(notification);
        IsHitTestVisible = notification.OnClick is not null;
        _slot.Children.Clear();
        _slot.Children.Add(_card);
        AutomationProperties.SetName(_slot, notification.Message is { Length: > 0 } message ? notification.Title + ". " + message : notification.Title);
        if (_motion())
        {
            _slide.BeginAnimation(TranslateTransform.XProperty, null);
            _slide.X = SlideDistance;
            _slide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(SlideDistance, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            _slot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        }
        else
        {
            _slide.X = 0;
            _slot.BeginAnimation(OpacityProperty, null);
            _slot.Opacity = 1;
        }
        if (_soundOn()) _playSound(notification.Kind);
    }

    private void Hide()
    {
        if (_shown is null) return;
        _shown = null;
        IsHitTestVisible = false;
        var leaving = _card;
        _card = null;
        if (leaving is null || !_motion())
        {
            _slot.BeginAnimation(OpacityProperty, null);
            _slot.Opacity = 0;
            _slot.Children.Clear();
            return;
        }
        var slide = new DoubleAnimation(0, SlideDistance, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        // a card that came up again meanwhile keeps its place: only the one that left is removed
        slide.Completed += (_, _) => { if (_card is null && _slot.Children.Contains(leaving)) _slot.Children.Clear(); };
        _slide.BeginAnimation(TranslateTransform.XProperty, slide);
        _slot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
    }

    private FrameworkElement CreateCard(InAppNotification notification) =>
        notification.Kind == InAppNotificationKind.Session ? SessionCard(notification) : NoticeCard(notification);

    // "Session ended": the game's art faint behind, its name, this session's time and its total, the logo on the right
    private FrameworkElement SessionCard(InAppNotification notification)
    {
        var game = notification.GameId is { } gameId ? _findGame(gameId) : null;
        var art = LoadLocal(game?.HeroArtworkCandidates.Concat(new string?[] { game.ArtworkSource }), 760);
        var logo = LoadLocal(game is null ? null : new[] { game.LogoSource }, 440);
        if (logo is BitmapSource) logo = GameLogoArtwork.CropTransparency(logo);

        var layers = new Grid();
        if (art is not null)
        {
            // A brush, not an Image: the picture's own size must never decide the card's size. As an Image, a portrait cover
            // (600 x 900) made the card as tall as the screen; as a brush it is cropped to whatever the text needs.
            var fill = new ImageBrush(art) { Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center };
            fill.Freeze();
            var picture = new Border
            {
                Background = fill, Opacity = .4, CornerRadius = new CornerRadius(11), IsHitTestVisible = false,
                OpacityMask = new LinearGradientBrush(new GradientStopCollection
                {
                    new(Color.FromArgb(0, 0, 0, 0), .2),
                    new(Colors.Black, .85)
                }, 0)
            };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.Fant);
            layers.Children.Add(picture);
        }

        var inside = new Grid { Margin = new Thickness(22, 14, 22, 14), VerticalAlignment = VerticalAlignment.Center };
        inside.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inside.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        var label = new TextBlock { Text = LocalizationService.TranslateKey("NotificationSessionEnded"), FontSize = 14, HorizontalAlignment = HorizontalAlignment.Left };
        label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var title = new TextBlock
        {
            Text = notification.Title, FontSize = 22, FontWeight = FontWeights.SemiBold, MaxWidth = 380, HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 8)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var figures = new WrapPanel { Orientation = Orientation.Horizontal };
        figures.Children.Add(Figure(LocalizationService.TranslateKey("NotificationThisSession"), Game.FormatDuration(notification.DurationSeconds ?? 0)));
        if (notification.TotalSeconds is { } total && total > 0)
            figures.Children.Add(Figure(LocalizationService.TranslateKey("NotificationTotal"), Game.FormatDuration(total)));
        text.Children.Add(label);
        text.Children.Add(title);
        text.Children.Add(figures);
        inside.Children.Add(text);
        if (logo is not null)
        {
            var logoImage = new Image
            {
                Source = logo, MaxWidth = 160, MaxHeight = 84, Stretch = Stretch.Uniform, Margin = new Thickness(18, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(logoImage, BitmapScalingMode.Fant);
            Grid.SetColumn(logoImage, 1);
            inside.Children.Add(logoImage);
        }
        layers.Children.Add(inside);
        return Frame(layers, 540, 660, new Thickness(0));
    }

    // a short line: a left bar in the accent colour (the error colour for a launch that did not happen), a title, a message
    private FrameworkElement NoticeCard(InAppNotification notification)
    {
        var bar = new Border { Width = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 14, 0) };
        bar.SetResourceReference(Border.BackgroundProperty, notification.Kind == InAppNotificationKind.Warning ? "ErrorBrush" : "AccentBrush");
        var title = new TextBlock { Text = notification.Title, FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(notification.Message))
        {
            var message = new TextBlock { Text = notification.Message, FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            message.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            text.Children.Add(message);
        }
        if (notification.OnClick is not null && !string.IsNullOrWhiteSpace(notification.ActionHint))
        {
            var hint = new TextBlock { Text = notification.ActionHint, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            text.Children.Add(hint);
        }
        var row = new DockPanel();
        DockPanel.SetDock(bar, Dock.Left);
        row.Children.Add(bar);
        row.Children.Add(text);
        var frame = Frame(row, 340, 520, new Thickness(16, 14, 18, 14));
        if (notification.OnClick is { } onClick)
        {
            frame.Cursor = System.Windows.Input.Cursors.Hand;
            frame.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _center.DismissCurrent();
                onClick();
            };
        }
        return frame;
    }

    private static Border Frame(UIElement content, double minWidth, double maxWidth, Thickness padding)
    {
        var frame = new Border
        {
            Child = content, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = padding,
            MinWidth = minWidth, MaxWidth = maxWidth, ClipToBounds = true,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = .35, Color = Colors.Black }
        };
        frame.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        frame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return frame;
    }

    private static FrameworkElement Figure(string label, string value)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 22, 0) };
        var name = new TextBlock { Text = label, FontSize = 15, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 8, 2) };
        name.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var amount = new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Bottom };
        amount.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        row.Children.Add(name);
        row.Children.Add(amount);
        return row;
    }

    // the first picture that is a file on this PC (web addresses are not fetched for a card); null when there is none
    private static ImageSource? LoadLocal(IEnumerable<string?>? paths, int decodeWidth)
    {
        var path = paths?.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate));
        if (path is null) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = decodeWidth;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
