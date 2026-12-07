using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop;

// A picture of a game shown large in the middle of the window, over a dimmed backdrop and without leaving the page.
// It grows out of the thumbnail that opened it and shrinks back into it; Left and Right move through the row.
public sealed partial class ControllerWindow
{
    // The stored file of a picture and a short description for assistive technology.
    internal sealed record ConsoleViewerPicture(string Path, string Description);

    private const string ScreenshotViewerTag = "console-screenshot-viewer";
    private const int ViewerEnterMilliseconds = 300;
    private const int ViewerExitMilliseconds = 240;
    private const int ViewerSwitchMilliseconds = 220;
    private const int ViewerPictureDecodeWidth = 2560;
    // The thumbnails of both rows keep the 350 : 197 proportions (Home draws them 10% larger): the viewer keeps them so a picture grows without distortion.
    private const double ViewerPictureAspect = 350d / 197d;
    private const double ViewerWindowShare = .74;

    private Grid? _viewerOverlay;
    private Border? _viewerBackdrop;
    private Border? _viewerFrame;
    private Grid? _viewerImages;
    private TextBlock? _viewerCounter;
    private TextBlock? _viewerCaption;
    private FrameworkElement? _viewerChrome;
    private readonly ScaleTransform _viewerScale = new(1, 1);
    private readonly TranslateTransform _viewerShift = new();
    private IReadOnlyList<ConsoleViewerPicture> _viewerPictures = [];
    private IReadOnlyList<FrameworkElement> _viewerCards = [];
    private FrameworkElement? _viewerHiddenCard;
    private int _viewerIndex;
    private int _viewerGeneration;
    private bool _viewerClosing;
    private Rect _viewerBox;

    // Opens the viewer from a thumbnail of a row (Home or the game page): the row's other thumbnails are the rest of the pictures.
    private bool OpenScreenshotFromCard(FrameworkElement card)
    {
        if (card.Tag is not ConsoleViewerPicture || card.Parent is not Panel row) return false;
        var cards = row.Children.OfType<FrameworkElement>().Where(item => item.Tag is ConsoleViewerPicture).ToList();
        var index = cards.IndexOf(card);
        return index >= 0 && OpenScreenshotViewer(cards.Select(item => (ConsoleViewerPicture)item.Tag).ToArray(), cards, index);
    }

    private bool OpenScreenshotViewer(IReadOnlyList<ConsoleViewerPicture> pictures, IReadOnlyList<FrameworkElement> cards, int index)
    {
        if (_closed || _modal is not null || _viewerOverlay is not null || pictures.Count == 0
            || cards.Count != pictures.Count || _root.ActualWidth < 320 || _root.ActualHeight < 240) return false;
        CancelConsoleAchievementPreparation();
        index = Math.Clamp(index, 0, pictures.Count - 1);
        _viewerPictures = pictures;
        _viewerCards = cards;
        _viewerIndex = index;
        _viewerClosing = false;
        var generation = ++_viewerGeneration;

        var rootWidth = _root.ActualWidth;
        var rootHeight = _root.ActualHeight;
        var boxWidth = Math.Min(rootWidth * ViewerWindowShare, rootHeight * ViewerWindowShare * ViewerPictureAspect);
        var boxHeight = boxWidth / ViewerPictureAspect;
        _viewerBox = new Rect((rootWidth - boxWidth) / 2, (rootHeight - boxHeight) / 2, boxWidth, boxHeight);

        var overlay = new Grid { Tag = ScreenshotViewerTag, Focusable = true, FocusVisualStyle = null };
        AutomationProperties.SetName(overlay, LocalizationService.TranslateKey("ScreenshotViewerName"));
        var backdrop = new Border { Background = new SolidColorBrush(Color.FromArgb(214, 0, 0, 0)), Opacity = 0 };
        overlay.Children.Add(backdrop);

        _viewerImages = new Grid();
        // The frame only carries the transform: it has no surface of its own, so at the thumbnail's size it looks like the thumbnail.
        var frame = new Border
        {
            Width = boxWidth, Height = boxHeight, CornerRadius = new CornerRadius(4), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(_viewerBox.Left, _viewerBox.Top, 0, 0),
            RenderTransformOrigin = new Point(.5, .5), Child = _viewerImages
        };
        _viewerScale.ScaleX = _viewerScale.ScaleY = 1;
        _viewerShift.X = _viewerShift.Y = 0;
        frame.RenderTransform = new TransformGroup { Children = { _viewerScale, _viewerShift } };
        overlay.Children.Add(frame);

        // Everything but the picture fades in a little after it has started growing.
        var chrome = new Grid { Opacity = 0, IsHitTestVisible = true };
        _viewerCounter = new TextBlock
        {
            FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(_viewerBox.Left, _viewerBox.Bottom + 14, 0, 0)
        };
        _viewerCaption = new TextBlock
        {
            FontSize = 16, Foreground = Brushes.White, Opacity = .75, TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            MaxWidth = Math.Max(120, boxWidth - 120), Margin = new Thickness(0, _viewerBox.Bottom + 15, _viewerBox.Left, 0)
        };
        chrome.Children.Add(_viewerCounter);
        chrome.Children.Add(_viewerCaption);
        if (pictures.Count > 1)
        {
            chrome.Children.Add(CreateViewerArrow("‹", -1, _viewerBox.Left - 84, rootHeight / 2 - 28));
            chrome.Children.Add(CreateViewerArrow("›", 1, _viewerBox.Right + 28, rootHeight / 2 - 28));
        }
        var hints = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 22)
        };
        if (pictures.Count > 1) hints.Children.Add(CreateTextActionHint("‹ ›", LocalizationService.TranslateKey("ScreenshotViewerChange")));
        if (CreateHintElement(new ConsoleHint(ConsoleControl.Back, LocalizationService.Translate("Volver"))) is { } backHint) hints.Children.Add(backHint);
        chrome.Children.Add(hints);
        overlay.Children.Add(chrome);
        _viewerBackdrop = backdrop; _viewerFrame = frame; _viewerChrome = chrome;

        overlay.MouseLeftButtonUp += (_, e) => { CloseScreenshotViewer(); e.Handled = true; };
        overlay.PreviewMouseWheel += (_, e) => { MoveViewerPicture(e.Delta < 0 ? 1 : -1); e.Handled = true; };

        // The first picture starts as the thumbnail that is already decoded; the stored file replaces it when it is ready.
        var origin = cards[index];
        var originRect = ViewerCardBounds(origin);
        var first = CreateViewerImage(index);
        _viewerImages.Children.Add(first);
        UpdateViewerChrome();
        HideViewerCard(origin);

        _viewerOverlay = overlay;
        _modal = overlay;
        _shell.IsEnabled = false;
        _root.Children.Add(overlay);
        overlay.Focus();
        // The window already takes the keys while nothing has focus; this only keeps the focus off the disabled page.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && ReferenceEquals(_viewerOverlay, overlay) && !overlay.IsKeyboardFocusWithin) overlay.Focus();
        }));
        AnimateViewerEntrance(frame, backdrop, chrome, originRect);
        _ = LoadViewerPictureAsync(first, pictures[index].Path, generation);
        return true;
    }

    private Border CreateViewerArrow(string glyph, int direction, double left, double top)
    {
        var arrow = new Border
        {
            Width = 56, Height = 56, CornerRadius = new CornerRadius(28), Cursor = Cursors.Hand,
            Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(Math.Max(8, left), top, 0, 0),
            Child = new TextBlock
            {
                Text = glyph, FontSize = 40, Foreground = Brushes.White, FontWeight = FontWeights.Light,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -6, 0, 0)
            }
        };
        arrow.MouseLeftButtonUp += (_, e) => { MoveViewerPicture(direction); e.Handled = true; };
        return arrow;
    }

    private Rect? ViewerCardBounds(FrameworkElement? card)
    {
        if (card is not { IsVisible: true, ActualWidth: > 1, ActualHeight: > 1 } || !card.IsDescendantOf(_root)) return null;
        try { return card.TransformToAncestor(_root).TransformBounds(new Rect(card.RenderSize)); }
        catch (InvalidOperationException) { return null; }
    }

    private void HideViewerCard(FrameworkElement card)
    {
        RestoreViewerCard();
        _viewerHiddenCard = card;
        card.Opacity = 0;
    }

    private void RestoreViewerCard()
    {
        if (_viewerHiddenCard is not { } hidden) return;
        _viewerHiddenCard = null;
        hidden.BeginAnimation(UIElement.OpacityProperty, null);
        hidden.Opacity = 1;
    }

    private Image CreateViewerImage(int index)
    {
        var image = new Image { Stretch = Stretch.Uniform, RenderTransform = new TranslateTransform() };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        if (_viewerCards[index] is Border { Child: Image { Source: { } thumbnail } }) image.Source = thumbnail;
        else if (Descendants(_viewerCards[index]).OfType<Image>().FirstOrDefault(item => item.Source is not null) is { Source: { } cardPicture }) image.Source = cardPicture;
        AutomationProperties.SetName(image, _viewerPictures[index].Description);
        return image;
    }

    private void UpdateViewerChrome()
    {
        if (_viewerCounter is not null) _viewerCounter.Text = $"{_viewerIndex + 1} / {_viewerPictures.Count}";
        if (_viewerCaption is not null) _viewerCaption.Text = _viewerPictures[_viewerIndex].Description;
    }

    private async Task LoadViewerPictureAsync(Image target, string path, int generation)
    {
        ImageSource? full;
        try
        {
            full = await Task.Run<ImageSource?>(() =>
            {
                if (!File.Exists(path)) return null;
                var uri = new Uri(System.IO.Path.GetFullPath(path), UriKind.Absolute);
                var decoder = BitmapDecoder.Create(uri, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                if (decoder.Frames[0].PixelWidth > ViewerPictureDecodeWidth) bitmap.DecodePixelWidth = ViewerPictureDecodeWidth;
                bitmap.UriSource = uri;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or InvalidOperationException or ArgumentException or FileFormatException) { return; }
        if (full is null || _closed || generation != _viewerGeneration || _viewerOverlay is null
            || !ReferenceEquals(target.Parent, _viewerImages)) return;
        target.Source = full;
    }

    private void AnimateViewerEntrance(Border frame, Border backdrop, FrameworkElement chrome, Rect? originRect)
    {
        if (!MotionEnabled)
        {
            backdrop.Opacity = 1;
            chrome.Opacity = 1;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var enter = TimeSpan.FromMilliseconds(ViewerEnterMilliseconds);
        backdrop.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ViewerEnterMilliseconds - 60))
            { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        chrome.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            { BeginTime = TimeSpan.FromMilliseconds(140), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        if (originRect is { } from)
        {
            var center = new Point(_viewerBox.Left + _viewerBox.Width / 2, _viewerBox.Top + _viewerBox.Height / 2);
            AnimateViewerFrame(from.Width / _viewerBox.Width, from.Height / _viewerBox.Height,
                from.Left + from.Width / 2 - center.X, from.Top + from.Height / 2 - center.Y, 1, 1, 0, 0, enter, ease, null);
        }
        else
        {
            frame.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, enter) { EasingFunction = ease });
            AnimateViewerFrame(.92, .92, 0, 0, 1, 1, 0, 0, enter, ease, null);
        }
    }

    private void AnimateViewerFrame(double fromScaleX, double fromScaleY, double fromX, double fromY,
        double toScaleX, double toScaleY, double toX, double toY, TimeSpan duration, IEasingFunction ease, Action? completed)
    {
        DoubleAnimation Create(double from, double to) => new(from, to, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        _viewerScale.ScaleX = toScaleX; _viewerScale.ScaleY = toScaleY;
        _viewerShift.X = toX; _viewerShift.Y = toY;
        _viewerScale.BeginAnimation(ScaleTransform.ScaleXProperty, Create(fromScaleX, toScaleX));
        _viewerShift.BeginAnimation(TranslateTransform.XProperty, Create(fromX, toX));
        _viewerShift.BeginAnimation(TranslateTransform.YProperty, Create(fromY, toY));
        var scaleY = Create(fromScaleY, toScaleY);
        if (completed is not null) scaleY.Completed += (_, _) => completed();
        _viewerScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }

    private void MoveViewerPicture(int delta)
    {
        if (_viewerOverlay is null || _viewerClosing || _viewerImages is not { } host) return;
        var index = _viewerIndex + delta;
        if (index < 0 || index >= _viewerPictures.Count) return;
        var generation = ++_viewerGeneration;
        _viewerIndex = index;
        HideViewerCard(_viewerCards[index]);
        var outgoing = host.Children.OfType<Image>().ToArray();
        var incoming = CreateViewerImage(index);
        host.Children.Add(incoming);
        UpdateViewerChrome();
        _ = LoadViewerPictureAsync(incoming, _viewerPictures[index].Path, generation);
        if (!MotionEnabled)
        {
            foreach (var old in outgoing) host.Children.Remove(old);
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(ViewerSwitchMilliseconds);
        const double travel = 44;
        incoming.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        ((TranslateTransform)incoming.RenderTransform).BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(delta * travel, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        foreach (var old in outgoing)
        {
            var fade = new DoubleAnimation(old.Opacity, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
            fade.Completed += (_, _) => host.Children.Remove(old);
            old.Opacity = 0;
            old.BeginAnimation(UIElement.OpacityProperty, fade);
            ((TranslateTransform)old.RenderTransform).BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, -delta * travel, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
        }
    }

    private void CloseScreenshotViewer(bool immediate = false)
    {
        if (_viewerOverlay is not { } overlay || (_viewerClosing && !immediate)) return;
        _viewerClosing = true;
        var card = _viewerCards.Count > _viewerIndex ? _viewerCards[_viewerIndex] : null;
        // The row may have to scroll to show the picture's own thumbnail before the frame can shrink into it.
        if (!immediate && card is { IsVisible: true } && card.IsDescendantOf(_root))
        {
            try { card.BringIntoView(); _root.UpdateLayout(); }
            catch (InvalidOperationException) { }
        }
        var target = immediate ? null : ViewerCardBounds(card);

        void Finish(bool restoreShellAndFocus)
        {
            if (_viewerOverlay != overlay) return;
            _root.Children.Remove(overlay);
            if (ReferenceEquals(_modal, overlay)) _modal = null;
            if (restoreShellAndFocus && _modal is null && _modalStack.Count == 0) _shell.IsEnabled = true;
            _viewerOverlay = null; _viewerFrame = null; _viewerBackdrop = null; _viewerImages = null;
            _viewerCounter = null; _viewerCaption = null; _viewerChrome = null;
            _viewerPictures = []; _viewerCards = [];
            _viewerClosing = false;
            ++_viewerGeneration;
            RestoreViewerCard();
            if (!restoreShellAndFocus || _modal is not null || _modalStack.Count > 0) return;
            ScheduleConsoleAchievementPreparation();
            if (card is { IsVisible: true, IsEnabled: true } && card.IsDescendantOf(_root) && card.Focus()) BringConsoleFocusIntoView(card);
            else RestoreScreenFocusFallback();
        }

        if (immediate || !MotionEnabled || _viewerFrame is not { } frame || _viewerBackdrop is not { } backdrop || _viewerChrome is not { } chrome)
        {
            Finish(!immediate);
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var leave = TimeSpan.FromMilliseconds(ViewerExitMilliseconds);
        chrome.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(chrome.Opacity, 0, TimeSpan.FromMilliseconds(110))
            { FillBehavior = FillBehavior.HoldEnd });
        var fadeBackdrop = new DoubleAnimation(backdrop.Opacity, 0, leave) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.HoldEnd };
        backdrop.BeginAnimation(UIElement.OpacityProperty, fadeBackdrop);
        var scaleX = _viewerScale.ScaleX; var scaleY = _viewerScale.ScaleY;
        var x = _viewerShift.X; var y = _viewerShift.Y;
        if (target is { } to)
        {
            var center = new Point(_viewerBox.Left + _viewerBox.Width / 2, _viewerBox.Top + _viewerBox.Height / 2);
            AnimateViewerFrame(scaleX, scaleY, x, y, to.Width / _viewerBox.Width, to.Height / _viewerBox.Height,
                to.Left + to.Width / 2 - center.X, to.Top + to.Height / 2 - center.Y, leave, ease, () => Finish(true));
        }
        else
        {
            frame.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(frame.Opacity, 0, leave) { FillBehavior = FillBehavior.HoldEnd });
            AnimateViewerFrame(scaleX, scaleY, x, y, .92, .92, x, y, leave, ease, () => Finish(true));
        }
    }

    private void HandleScreenshotViewerInput(ControllerAction action)
    {
        switch (action)
        {
            case ControllerAction.Left or ControllerAction.Previous:
                MoveViewerPicture(-1);
                break;
            case ControllerAction.Right or ControllerAction.Next:
                MoveViewerPicture(1);
                break;
            case ControllerAction.Confirm or ControllerAction.Back or ControllerAction.Context
                or ControllerAction.Menu or ControllerAction.Search:
                CloseScreenshotViewer();
                break;
        }
    }

    // The physical keyboard drives the same actions; every other key is swallowed so the page below keeps its focus.
    private bool HandleScreenshotViewerKey(KeyEventArgs e)
    {
        if (_modal?.Tag is not ScreenshotViewerTag) return false;
        switch (e.Key)
        {
            case Key.Left or Key.PageUp: HandleScreenshotViewerInput(ControllerAction.Left); break;
            case Key.Right or Key.PageDown: HandleScreenshotViewerInput(ControllerAction.Right); break;
            case Key.Escape or Key.Return or Key.Space or Key.Back: HandleScreenshotViewerInput(ControllerAction.Back); break;
            case Key.F11: return false;
        }
        e.Handled = true;
        return true;
    }
}
