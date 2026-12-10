using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Presents queued in-app notifications from <see cref="InAppNotificationCenter"/> inside an Avalonia window:
/// a themed top-right card that slides and fades in without stealing keyboard or gamepad focus.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class AvaloniaInAppNotificationHost : Grid
{
    private const double SlideDistance = 40;
    private readonly InAppNotificationCenter _center;
    private readonly Func<bool> _canShow;
    private readonly Func<long, Game?> _findGame;
    private readonly Func<bool> _motionEnabled;
    private readonly Func<bool> _soundEnabled;
    private readonly Action<InAppNotificationKind> _playSound;
    private readonly Grid _slot = new() { Opacity = 0, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
    private readonly TranslateTransform _slide = new(SlideDistance, 0);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<Bitmap> _ownedBitmaps = [];
    private DispatcherTimer? _hideCleanupTimer;
    private InAppNotification? _shown;
    private Control? _card;
    private bool _attached;

    public AvaloniaInAppNotificationHost(
        InAppNotificationCenter center,
        double topOffset,
        Func<bool> canShow,
        Func<long, Game?> findGame,
        Func<bool> motionEnabled,
        Func<bool> soundEnabled,
        Action<InAppNotificationKind> playSound)
    {
        _center = center;
        _canShow = canShow;
        _findGame = findGame;
        _motionEnabled = motionEnabled;
        _soundEnabled = soundEnabled;
        _playSound = playSound;

        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, topOffset, 24, 0);

        _slot.RenderTransform = _slide;
        _slot.IsHitTestVisible = false;
        AutomationProperties.SetLiveSetting(_slot, AutomationLiveSetting.Polite);
        Children.Add(_slot);

        _timer.Tick += (_, _) => Refresh();

        AttachedToVisualTree += (_, _) =>
        {
            if (_attached) return;
            _attached = true;
            _center.Changed += CenterChanged;
            Refresh();
            SyncTimer();
        };

        DetachedFromVisualTree += (_, _) =>
        {
            if (!_attached) return;
            _attached = false;
            _center.Changed -= CenterChanged;
            _timer.Stop();
            CancelPendingHideCleanup();
            _shown = null;
            _card = null;
            IsHitTestVisible = false;
            _slot.IsHitTestVisible = false;
            _slot.Transitions = null;
            _slide.Transitions = null;
            _slot.Opacity = 0;
            _slide.X = SlideDistance;
            _slot.Children.Clear();
            DisposeOwnedBitmaps();
        };
    }

    public void RefreshNow()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            Refresh();
            SyncTimer();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            Refresh();
            SyncTimer();
        });
    }

    private void CenterChanged()
    {
        if (!_attached) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            Refresh();
            SyncTimer();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_attached) return;
            Refresh();
            SyncTimer();
        });
    }

    private void SyncTimer()
    {
        var active = _attached && (_shown is not null || _center.Current is not null || _center.Pending > 0);
        if (active && !_timer.IsEnabled) _timer.Start();
        else if (!active && _timer.IsEnabled) _timer.Stop();
    }

    private void Refresh()
    {
        var current = _center.Current;
        if (current is not null && _canShow())
        {
            if (!ReferenceEquals(current, _shown))
                Show(current);
            SyncTimer();
            return;
        }
        if (_shown is not null)
            Hide();
        SyncTimer();
    }

    private void Show(InAppNotification notification)
    {
        CancelPendingHideCleanup();
        _shown = notification;

        var newBitmaps = new List<Bitmap>(2);
        var nextCard = CreateCard(notification, newBitmaps);
        var clickable = notification.OnClick is not null;

        _slot.Children.Clear();
        DisposeOwnedBitmaps();
        _ownedBitmaps.AddRange(newBitmaps);

        _card = nextCard;
        IsHitTestVisible = clickable;
        _slot.IsHitTestVisible = clickable;
        _slot.Children.Add(nextCard);
        AutomationProperties.SetName(
            _slot,
            notification.Message is { Length: > 0 } message
                ? notification.Title + ". " + message
                : notification.Title);

        if (_motionEnabled())
        {
            _slot.Transitions = null;
            _slide.Transitions = null;
            _slot.Opacity = 0;
            _slide.X = SlideDistance;

            _slot.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(160),
                    Easing = new CubicEaseOut()
                }
            };
            _slide.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = TranslateTransform.XProperty,
                    Duration = TimeSpan.FromMilliseconds(240),
                    Easing = new CubicEaseOut()
                }
            };

            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_shown, notification)) return;
                _slot.Opacity = 1;
                _slide.X = 0;
            }, DispatcherPriority.Render);
        }
        else
        {
            _slot.Transitions = null;
            _slide.Transitions = null;
            _slide.X = 0;
            _slot.Opacity = 1;
        }

        if (_soundEnabled())
            _playSound(notification.Kind);
    }

    private void Hide()
    {
        if (_shown is null) return;
        _shown = null;
        IsHitTestVisible = false;
        _slot.IsHitTestVisible = false;
        var leaving = _card;
        _card = null;
        CancelPendingHideCleanup();

        if (leaving is null || !_motionEnabled())
        {
            _slot.Transitions = null;
            _slide.Transitions = null;
            _slot.Opacity = 0;
            _slide.X = SlideDistance;
            _slot.Children.Clear();
            DisposeOwnedBitmaps();
            return;
        }

        _slot.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseIn()
            }
        };
        _slide.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseIn()
            }
        };

        _slot.Opacity = 0;
        _slide.X = SlideDistance;

        var cleanupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        cleanupTimer.Tick += (_, _) =>
        {
            cleanupTimer.Stop();
            if (ReferenceEquals(_hideCleanupTimer, cleanupTimer))
                _hideCleanupTimer = null;
            if (_card is null && _slot.Children.Contains(leaving))
            {
                _slot.Children.Clear();
                DisposeOwnedBitmaps();
            }
        };
        _hideCleanupTimer = cleanupTimer;
        cleanupTimer.Start();
    }

    private void CancelPendingHideCleanup()
    {
        if (_hideCleanupTimer is null) return;
        _hideCleanupTimer.Stop();
        _hideCleanupTimer = null;
    }

    private void DisposeOwnedBitmaps()
    {
        if (_ownedBitmaps.Count == 0) return;
        foreach (var bitmap in _ownedBitmaps)
        {
            try { bitmap.Dispose(); }
            catch { }
        }
        _ownedBitmaps.Clear();
    }

    private Control CreateCard(InAppNotification notification, List<Bitmap> ownedBitmaps) =>
        notification.Kind == InAppNotificationKind.Session
            ? SessionCard(notification, ownedBitmaps)
            : NoticeCard(notification);

    private Control SessionCard(InAppNotification notification, List<Bitmap> ownedBitmaps)
    {
        var game = notification.GameId is { } gameId ? _findGame(gameId) : null;
        var art = LoadLocal(game?.HeroArtworkCandidates.Concat([game.ArtworkSource]), 760, ownedBitmaps);
        var logo = LoadLocal(game is null ? null : [game.LogoSource], 440, ownedBitmaps);

        var layers = new Grid();
        if (art is not null)
        {
            var fill = new ImageBrush(art)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            var picture = new Border
            {
                Background = fill,
                Opacity = 0.4,
                CornerRadius = new CornerRadius(11),
                IsHitTestVisible = false,
                OpacityMask = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.2),
                        new GradientStop(Colors.Black, 0.85)
                    }
                }
            };
            RenderOptions.SetBitmapInterpolationMode(picture, BitmapInterpolationMode.HighQuality);
            layers.Children.Add(picture);
        }

        var inside = new Grid
        {
            Margin = new Thickness(22, 14, 22, 14),
            VerticalAlignment = VerticalAlignment.Center
        };
        inside.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        inside.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        var label = new TextBlock
        {
            Text = LocalizationService.TranslateKey("NotificationSessionEnded"),
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        label[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var title = new TextBlock
        {
            Text = notification.Title,
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            MaxWidth = 380,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 8)
        };
        title[!TextBlock.ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var figures = new WrapPanel { Orientation = Orientation.Horizontal };
        figures.Children.Add(Figure(
            LocalizationService.TranslateKey("NotificationThisSession"),
            Game.FormatDuration(notification.DurationSeconds ?? 0)));
        if (notification.TotalSeconds is { } total && total > 0)
        {
            figures.Children.Add(Figure(
                LocalizationService.TranslateKey("NotificationTotal"),
                Game.FormatDuration(total)));
        }

        text.Children.Add(label);
        text.Children.Add(title);
        text.Children.Add(figures);
        inside.Children.Add(text);

        if (logo is not null)
        {
            var logoImage = new Image
            {
                Source = logo,
                MaxWidth = 160,
                MaxHeight = 84,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(18, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapInterpolationMode(logoImage, BitmapInterpolationMode.HighQuality);
            Grid.SetColumn(logoImage, 1);
            inside.Children.Add(logoImage);
        }

        layers.Children.Add(inside);
        return Frame(layers, 540, 660, new Thickness(0), notification.OnClick);
    }

    private Control NoticeCard(InAppNotification notification)
    {
        var bar = new Border
        {
            Width = 4,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 0, 14, 0)
        };
        bar[!Border.BackgroundProperty] = this.GetResourceObservable(
            notification.Kind == InAppNotificationKind.Warning ? "ErrorBrush" : "AccentBrush").ToBinding();

        var title = new TextBlock
        {
            Text = notification.Title,
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        title[!TextBlock.ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(notification.Message))
        {
            var message = new TextBlock
            {
                Text = notification.Message,
                FontSize = 15,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            message[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            text.Children.Add(message);
        }

        if (notification.OnClick is not null && !string.IsNullOrWhiteSpace(notification.ActionHint))
        {
            var hint = new TextBlock
            {
                Text = notification.ActionHint,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            hint[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            text.Children.Add(hint);
        }

        var row = new DockPanel();
        DockPanel.SetDock(bar, Dock.Left);
        row.Children.Add(bar);
        row.Children.Add(text);

        return Frame(row, 340, 520, new Thickness(16, 14, 18, 14), notification.OnClick);
    }

    private Border Frame(Control content, double minWidth, double maxWidth, Thickness padding, Action? onClick)
    {
        var frame = new Border
        {
            Child = content,
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = padding,
            MinWidth = minWidth,
            MaxWidth = maxWidth,
            ClipToBounds = true,
            IsHitTestVisible = onClick is not null,
            BoxShadow = new BoxShadows(new BoxShadow
            {
                Blur = 18,
                OffsetY = 4,
                Color = Color.FromArgb(90, 0, 0, 0)
            })
        };
        frame[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        frame[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        if (onClick is not null)
        {
            frame.Cursor = new Cursor(StandardCursorType.Hand);
            frame.PointerReleased += (_, e) =>
            {
                if (e.InitialPressMouseButton is MouseButton.Right or MouseButton.Middle)
                    return;
                e.Handled = true;
                _center.DismissCurrent();
                onClick();
            };
        }

        return frame;
    }

    private Control Figure(string label, string value)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 22, 0)
        };
        var name = new TextBlock
        {
            Text = label,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 8, 2)
        };
        name[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var amount = new TextBlock
        {
            Text = value,
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        amount[!TextBlock.ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        row.Children.Add(name);
        row.Children.Add(amount);
        return row;
    }

    private static Bitmap? LoadLocal(IEnumerable<string?>? paths, int decodeWidth, List<Bitmap> ownedBitmaps)
    {
        var path = paths?.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate));
        if (path is null) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var bitmap = decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
            ownedBitmaps.Add(bitmap);
            return bitmap;
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
