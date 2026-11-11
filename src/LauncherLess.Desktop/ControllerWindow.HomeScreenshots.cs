using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private readonly ScrollViewer _homeScreenshots = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Margin = new Thickness(22, 4, 0, 0),
        CanContentScroll = false,
        PanningMode = PanningMode.HorizontalOnly,
        Visibility = Visibility.Collapsed
    };
    private sealed class HomeScreenshotShimmer(Border card, TranslateTransform translation, int index)
    {
        public Border Card { get; } = card;
        public TranslateTransform Translation { get; } = translation;
        public int Index { get; } = index;
        public bool IsAnimating { get; set; }
    }

    private readonly List<FrameworkElement> _homeScreenshotCards = [];
    private readonly List<HomeScreenshotShimmer> _homeScreenshotShimmers = [];
    private readonly HashSet<string> _homeScreenshotAnimatedAssetIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _homeScreenshotsCancellation;
    private bool _homeScreenshotInputBound;
    private Button? _homeTrailerAudioButton;
    private bool _homeTrailerPreviewVisible;
    private bool _homeTrailerAudioEnabled;

    private UIElement CreateHomeScreenshotsPanel()
    {
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var controls = new Grid { Margin = new Thickness(22, 0, 22, 0) };
        var button = Button(_homeTrailerAudioEnabled ? "Mute" : "Unmute", ToggleHomeTrailerAudio);
        button.Tag = "home-trailer-audio";
        button.Width = 48;
        button.MinWidth = 48;
        button.MinHeight = 48;
        button.Padding = new Thickness(8);
        button.Margin = new Thickness(0);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Background = Brushes.Transparent;
        button.Visibility = _homeTrailerPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        _homeTrailerAudioButton = button;
        UpdateHomeTrailerAudioButton();
        controls.Children.Add(button);
        panel.Children.Add(controls);

        if (_homeScreenshots.Parent is Panel previousPanel)
            previousPanel.Children.Remove(_homeScreenshots);
        Grid.SetRow(_homeScreenshots, 1);
        panel.Children.Add(_homeScreenshots);
        return panel;
    }

    private void HomeTrailerPreviewVisibilityChanged(bool visible)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => HomeTrailerPreviewVisibilityChanged(visible)));
            return;
        }

        _homeTrailerPreviewVisible = visible && _screen == "Inicio" && _detail is null;
        if (!visible) _homeTrailerAudioEnabled = false;
        if (_homeTrailerAudioButton is not { } button) return;
        button.Visibility = _homeTrailerPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateHomeTrailerAudioButton();
    }

    private void ToggleHomeTrailerAudio()
    {
        if (!_homeTrailerPreviewVisible) return;
        _homeTrailerAudioEnabled = !_homeTrailerAudioEnabled;
        _steamTrailerPlayback?.SetPreviewAudioEnabled(_homeTrailerAudioEnabled);
        UpdateHomeTrailerAudioButton();
    }

    private void UpdateHomeTrailerAudioButton()
    {
        if (_homeTrailerAudioButton is not { } button) return;
        var icon = ControllerIcons.Create(_homeTrailerAudioEnabled ? "Unmuted" : "Muted", 24);
        icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        button.Content = icon;
        var label = LocalizationService.Translate(_homeTrailerAudioEnabled ? "Mute" : "Unmute");
        AutomationProperties.SetName(button, label);
    }

    private void BindHomeScreenshotInput()
    {
        if (_homeScreenshotInputBound) return;
        _homeScreenshotInputBound = true;
        _homeScreenshots.PreviewMouseWheel += HomeScreenshots_PreviewMouseWheel;
        _homeScreenshots.ScrollChanged += (_, _) => UpdateHomeScreenshotShimmers();
        _homeScreenshots.SizeChanged += (_, _) => UpdateHomeScreenshotShimmers();
    }

    private void HomeScreenshots_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_homeScreenshots.ScrollableWidth <= 0) return;
        _homeScreenshots.ScrollToHorizontalOffset(Math.Clamp(
            _homeScreenshots.HorizontalOffset - e.Delta, 0, _homeScreenshots.ScrollableWidth));
        e.Handled = true;
    }

    private bool MoveHomeScreenshotFocus(FrameworkElement? focused, bool forward)
    {
        if (_screen != "Inicio" || _detail is not null || focused is null) return false;
        var index = _homeScreenshotCards.IndexOf(focused);
        if (index < 0) return false;
        var nextIndex = index + (forward ? 1 : -1);
        if (nextIndex < 0 || nextIndex >= _homeScreenshotCards.Count) return false;
        var next = _homeScreenshotCards[nextIndex];
        if (!next.Focus()) return false;
        BringConsoleFocusIntoView(next);
        return true;
    }

    private bool ReturnHomeScreenshotFocusToActions(FrameworkElement? focused)
    {
        if (_screen != "Inicio" || _detail is not null || focused is null
            || !_homeScreenshotCards.Contains(focused)) return false;

        var target = _homePrimaryActionButton is { IsEnabled: true, IsVisible: true } primary
            ? primary
            : _homeAchievementButton is { IsEnabled: true, IsVisible: true } achievement
                ? achievement
                : _focusedGame is { } gameId
                    ? _covers.FirstOrDefault(cover => cover.Tag is long id && id == gameId && cover.IsVisible)
                    : null;
        if (target is null || !target.Focus()) return false;
        BringConsoleFocusIntoView(target);
        return true;
    }

    private void ClearHomeScreenshotShimmers()
    {
        foreach (var shimmer in _homeScreenshotShimmers)
        {
            shimmer.Translation.BeginAnimation(TranslateTransform.XProperty, null);
            shimmer.Translation.X = 0;
            shimmer.IsAnimating = false;
        }
        _homeScreenshotShimmers.Clear();
    }

    private void UpdateHomeScreenshotShimmers()
    {
        foreach (var shimmer in _homeScreenshotShimmers)
        {
            var visible = MotionEnabled && shimmer.Card.IsLoaded && shimmer.Card.IsVisible
                && _homeScreenshots.Visibility == Visibility.Visible && _homeScreenshots.ActualWidth > 0
                && IsHomeScreenshotInViewport(shimmer.Card);
            if (visible && !shimmer.IsAnimating)
            {
                var animation = new DoubleAnimation(-112, shimmer.Card.ActualWidth, TimeSpan.FromMilliseconds(1300))
                {
                    BeginTime = TimeSpan.FromMilliseconds(shimmer.Index * 90),
                    RepeatBehavior = RepeatBehavior.Forever
                };
                shimmer.Translation.BeginAnimation(TranslateTransform.XProperty, animation);
                shimmer.IsAnimating = true;
            }
            else if (!visible && shimmer.IsAnimating)
            {
                shimmer.Translation.BeginAnimation(TranslateTransform.XProperty, null);
                shimmer.Translation.X = 0;
                shimmer.IsAnimating = false;
            }
        }
    }

    private bool IsHomeScreenshotInViewport(FrameworkElement card)
    {
        try
        {
            var bounds = card.TransformToAncestor(_homeScreenshots).TransformBounds(new Rect(card.RenderSize));
            return bounds.IntersectsWith(new Rect(0, 0, _homeScreenshots.ViewportWidth, _homeScreenshots.ViewportHeight));
        }
        catch (InvalidOperationException) { return false; }
    }

    private void CancelHomeScreenshots()
    {
        var previous = _homeScreenshotsCancellation;
        _homeScreenshotsCancellation = null;
        previous?.Cancel();
        ClearHomeScreenshotShimmers();
        _homeScreenshotCards.Clear();
        _homeScreenshotAnimatedAssetIds.Clear();
        _homeScreenshots.Content = null;
        _homeScreenshots.ScrollToHorizontalOffset(0);
        _homeScreenshots.Visibility = Visibility.Collapsed;
    }

    private void ScheduleHomeScreenshots(Game game)
    {
        BindHomeScreenshotInput();
        CancelHomeScreenshots();
        if (_mediaGalleryService is null || !game.Copies.Any(copy => copy.Store == "Steam" && !copy.IsRetired)) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        _homeScreenshotsCancellation = cancellation;
        _ = LoadHomeScreenshotsAsync(game, cancellation);
    }

    private async Task LoadHomeScreenshotsAsync(Game game, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var service = _mediaGalleryService!;
        MediaGalleryLoadResult? cached = null;
        bool Current() => !token.IsCancellationRequested && !_closed && _screen == "Inicio"
            && _detail is null && _previewGame?.Id == game.Id && ReferenceEquals(_homeScreenshotsCancellation, cancellation);
        try
        {
            await Task.Delay(450, token);
            cached = await service.GetCachedAsync(game.Id, token);
            if (!Current()) return;
            var settings = await _vm.MediaPolicy.LoadAsync(token);
            if (!Current()) return;
            var canLoad = settings.Images.NetworkMode == MediaNetworkMode.OnSelection
                && settings.Images.AllowPersistentDownloads;
            await RenderHomeScreenshotsAsync(cached, service, Current, token, showLoadingPlaceholders: canLoad);

            if (canLoad)
            {
                var copy = game.Copies.First(item => item.Store == "Steam" && !item.IsRetired);
                var loaded = await service.LoadAsync(game, copy, MediaRequestTrigger.Selection, token);
                if (Current()) await RenderHomeScreenshotsAsync(loaded, service, Current, token, showLoadingPlaceholders: false);
            }
            else if (_homeScreenshots.Visibility != Visibility.Visible)
            {
                _homeScreenshots.Content = new TextBlock { Text = LocalizationService.Translate("MediaGalleryNetworkRestricted"),
                    TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, Opacity = .75, MaxWidth = 600 };
                _homeScreenshots.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException)
        {
            if (Current() && cached is not null)
                await RenderHomeScreenshotsAsync(cached, service, Current, token, showLoadingPlaceholders: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (Current() && cached is not null)
                await RenderHomeScreenshotsAsync(cached, service, Current, token, showLoadingPlaceholders: false);
        }
        finally
        {
            if (ReferenceEquals(_homeScreenshotsCancellation, cancellation)) _homeScreenshotsCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task RenderHomeScreenshotsAsync(MediaGalleryLoadResult result, MediaGalleryService service,
        Func<bool> current, CancellationToken token, bool showLoadingPlaceholders)
    {
        var previousFocus = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
        var previousFocusIndex = previousFocus is null ? -1 : _homeScreenshotCards.IndexOf(previousFocus);
        var previousOffset = _homeScreenshots.HorizontalOffset;
        ClearHomeScreenshotShimmers();
        _homeScreenshotCards.Clear();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
        KeyboardNavigation.SetTabNavigation(row, KeyboardNavigationMode.Continue);
        KeyboardNavigation.SetDirectionalNavigation(row, KeyboardNavigationMode.Continue);
        var imageIndex = 0;
        foreach (var entry in result.Entries.Where(item => item.Asset.Kind == GameMediaKind.PromotionalScreenshot
                     && item.Link.Provider == "Steam" && item.Asset.Availability == MediaAvailability.LocalReady))
        {
            try
            {
                var thumbnail = await service.GetThumbnailPathAsync(entry.Asset, 600, token);
                if (!current()) return;
                if (ResolveArtwork(thumbnail, 600) is not { } imageSource) continue;
                var image = new Image { Source = imageSource, Stretch = Stretch.Uniform, IsHitTestVisible = false };
                imageIndex++;
                var card = new Border
                {
                    Width = 350, Height = 197, Margin = new Thickness(0, 0, 16, 0),
                    CornerRadius = new CornerRadius(4), ClipToBounds = true,
                    Focusable = true, Child = image
                };
                KeyboardNavigation.SetIsTabStop(card, true);
                AutomationProperties.SetName(card, "Steam · " + _previewGame?.Title);
                card.PreviewMouseDown += (_, _) => { card.Focus(); BringConsoleFocusIntoView(card); };
                card.GotKeyboardFocus += (_, _) => BringConsoleFocusIntoView(card);
                if (_homeScreenshotAnimatedAssetIds.Add(entry.Asset.Id))
                    AnimateHomeScreenshotEntrance(image, imageIndex - 1);
                _homeScreenshotCards.Add(card);
                row.Children.Add(card);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        }
        if (!current()) return;
        if (showLoadingPlaceholders)
            for (var index = row.Children.Count; index < 6; index++) row.Children.Add(CreateHomeScreenshotLoadingCard(index));
        _homeScreenshots.Content = row;
        _homeScreenshots.Visibility = row.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _homeScreenshots.ScrollToHorizontalOffset(previousOffset);
        _ = _homeScreenshots.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateHomeScreenshotShimmers));
        if (previousFocusIndex >= 0 && _homeScreenshotCards.Count > 0)
        {
            var nextFocus = _homeScreenshotCards[Math.Min(previousFocusIndex, _homeScreenshotCards.Count - 1)];
            _ = _homeScreenshots.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!current() || !nextFocus.IsVisible) return;
                nextFocus.Focus();
                BringConsoleFocusIntoView(nextFocus);
            }));
        }
    }

    private Border CreateHomeScreenshotLoadingCard(int index)
    {
        var translation = new TranslateTransform(-112, 0);
        var glint = new Rectangle
        {
            Width = 112, HorizontalAlignment = HorizontalAlignment.Left,
            Fill = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 255, 255, 255), 0),
                new(Color.FromArgb(50, 255, 255, 255), .5),
                new(Color.FromArgb(0, 255, 255, 255), 1)
            }, new Point(0, 0), new Point(1, 0)),
            RenderTransform = translation,
            IsHitTestVisible = false
        };
        var surface = new Grid { ClipToBounds = true };
        surface.Children.Add(glint);
        var card = new Border
        {
            Width = 350, Height = 197, Margin = new Thickness(0, 0, 16, 0),
            Background = new SolidColorBrush(Color.FromArgb(70, 12, 15, 21)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
            ClipToBounds = true, Child = surface, IsHitTestVisible = false
        };
        var shimmer = new HomeScreenshotShimmer(card, translation, index);
        _homeScreenshotShimmers.Add(shimmer);
        card.Opacity = MotionEnabled ? 0 : 1;
        card.Loaded += (_, _) =>
        {
            if (MotionEnabled && IsHomeScreenshotInViewport(card))
            {
                var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                fade.Completed += (_, _) => { card.BeginAnimation(UIElement.OpacityProperty, null); card.Opacity = 1; };
                card.BeginAnimation(UIElement.OpacityProperty, fade);
            }
            else card.Opacity = 1;
            UpdateHomeScreenshotShimmers();
        };
        return card;
    }

    private void AnimateHomeScreenshotEntrance(Image image, int index)
    {
        if (!MotionEnabled) return;
        var shift = new TranslateTransform(0, 14);
        image.RenderTransform = shift;
        image.Opacity = 0;
        image.Loaded += (_, _) =>
        {
            if (!MotionEnabled) { image.Opacity = 1; shift.Y = 0; return; }
            var duration = TimeSpan.FromMilliseconds(380);
            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new DoubleAnimation(0, 1, duration)
            {
                BeginTime = TimeSpan.FromMilliseconds(Math.Min(index, 5) * 50), EasingFunction = easing
            };
            var rise = new DoubleAnimation(14, 0, duration)
            {
                BeginTime = TimeSpan.FromMilliseconds(Math.Min(index, 5) * 50), EasingFunction = easing
            };
            fade.Completed += (_, _) => { image.BeginAnimation(UIElement.OpacityProperty, null); image.Opacity = 1; };
            rise.Completed += (_, _) => { shift.BeginAnimation(TranslateTransform.YProperty, null); shift.Y = 0; };
            image.BeginAnimation(UIElement.OpacityProperty, fade);
            shift.BeginAnimation(TranslateTransform.YProperty, rise);
        };
    }
}
