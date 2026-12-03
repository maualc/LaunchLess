using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Presentation;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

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

    // Home draws its pictures 10% larger than the 350 x 197 ones of the game page, with the same proportions.
    private const double HomeScreenshotCardWidth = 350 * 1.1;
    private const double HomeScreenshotCardHeight = 197 * 1.1;

    private readonly List<FrameworkElement> _homeScreenshotCards = [];
    private readonly Dictionary<string, Border> _homeScreenshotCardsByAsset = new(StringComparer.Ordinal);
    private readonly List<HomeScreenshotShimmer> _homeScreenshotShimmers = [];
    private readonly HashSet<string> _homeScreenshotAnimatedAssetIds = new(StringComparer.Ordinal);
    private CancellationTokenSource? _homeScreenshotsCancellation;
    private bool _homeScreenshotInputBound;
    private Button? _homeTrailerAudioButton;
    private bool _homeTrailerPreviewVisible;
    private bool _homeTrailerAudioEnabled;

    private UIElement CreateHomeScreenshotsPanel()
    {
        var panel = new Grid { RenderTransform = _homeLowerShift };
        var button = Button(_homeTrailerAudioEnabled ? "Mute" : "Unmute", ToggleHomeTrailerAudio);
        button.Tag = "home-trailer-audio";
        button.Width = 48;
        button.MinWidth = 48;
        button.MinHeight = 48;
        button.Padding = new Thickness(8);
        button.Margin = new Thickness(0, 0, 22, 0);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.VerticalAlignment = VerticalAlignment.Top;
        button.RenderTransform = new TranslateTransform(0, -48);
        button.Background = Brushes.Transparent;
        button.Visibility = _homeTrailerPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        _homeTrailerAudioButton = button;
        UpdateHomeTrailerAudioButton();

        if (_homeScreenshots.Parent is Panel previousPanel)
            previousPanel.Children.Remove(_homeScreenshots);
        Grid.SetRow(_homeScreenshots, 0);
        Grid.SetColumn(_homeScreenshots, 0);
        panel.Children.Add(_homeScreenshots);
        Grid.SetRow(button, 0);
        Grid.SetColumn(button, 0);
        panel.Children.Add(button);
        return panel;
    }

    // The page ends above the footer, which cuts the row of pictures on a hard edge. The last stretch of the page dissolves
    // into the background instead, over a height that follows the window like the rest of the Console layout.
    private double _homeBottomFadeViewport = double.NaN;
    private double HomeBottomFadeHeight => Math.Clamp(Height * .065, 44, 96);

    private void UpdateHomeBottomFade()
    {
        var viewport = _bodyScroll.ActualHeight;
        var fade = HomeBottomFadeHeight;
        if (_closed || _screen != "Inicio" || _detail is not null || !double.IsFinite(viewport) || viewport < fade * 3)
        {
            _homeBottomFadeViewport = double.NaN;
            if (_bodyScroll.OpacityMask is not null) _bodyScroll.OpacityMask = null;
            if (_body.Margin.Bottom != 0) _body.Margin = default;
            return;
        }
        if (Math.Abs(viewport - _homeBottomFadeViewport) < .01 && _bodyScroll.OpacityMask is not null) return;
        _homeBottomFadeViewport = viewport;
        // the page ends with an empty stretch as tall as the dissolve, so its last element can scroll clear of it
        _body.Margin = new Thickness(0, 0, 0, fade);
        // Absolute coordinates pin the dissolve to the foot of the page. Relative ones spread it over the bounds of what is
        // drawn, which shrink when the page glides up, and the dissolve would travel with the content.
        var mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, viewport - fade),
            EndPoint = new Point(0, viewport)
        };
        // an ease-in/ease-out curve, so the dissolve does not end on a visible line
        foreach (var progress in new[] { 0d, .25, .5, .75, 1 })
        {
            var alpha = 1 - progress * progress * (3 - 2 * progress);
            mask.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 255), 0, 0, 0), progress));
        }
        mask.Freeze();
        _bodyScroll.OpacityMask = mask;
    }

    private void HomeTrailerPreviewVisibilityChanged(bool visible)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => HomeTrailerPreviewVisibilityChanged(visible)));
            return;
        }

        // on the page of a game the trailer takes the place of the title instead of the Home controls
        if (_detail is not null) NoteGameTrailerReady(visible);
        if (OfferDetailActive) NoteStoreTrailerVisible(visible);
        _homeTrailerPreviewVisible = visible && _screen == "Inicio" && _detail is null;
        if (!visible) _homeTrailerAudioEnabled = false;
        UpdateControllerHints(HintsForBrowser);
        if (_homeTrailerAudioButton is not { } button) return;
        button.Visibility = _homeTrailerPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateHomeTrailerAudioButton();
    }

    private bool CanToggleHomeTrailerAudio => _homeTrailerPreviewVisible && _screen == "Inicio" && _detail is null
        && _modal is null && !_searchOpen && _loadingScreen is null && _launchOverlay is null
        && _entryOverlay is null && !_consoleProfileSigningIn;

    private void ToggleHomeTrailerAudio()
    {
        if (!CanToggleHomeTrailerAudio) return;
        _homeTrailerAudioEnabled = !_homeTrailerAudioEnabled;
        _steamTrailerPlayback?.SetPreviewAudioEnabled(_homeTrailerAudioEnabled);
        UpdateHomeTrailerAudioButton();
        UpdateControllerHints(HintsForBrowser);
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
        _homeScreenshots.IsVisibleChanged += (_, _) => UpdateHomeScreenshotShimmers();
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
        var nextIndex = Math.Clamp(index + (forward ? 1 : -1), 0, _homeScreenshotCards.Count - 1);
        var next = _homeScreenshotCards[nextIndex];
        if (!next.Focus()) return false;
        BringConsoleFocusIntoView(next);
        return true;
    }

    private bool ReturnHomeScreenshotFocusToActions(FrameworkElement? focused)
    {
        if (_screen != "Inicio" || _detail is not null || focused is null
            || !_homeScreenshotCards.Contains(focused)) return false;

        var target = _homeAchievementButton is { IsEnabled: true, IsVisible: true } achievement
            ? achievement
            : _homePrimaryActionButton is { IsEnabled: true, IsVisible: true } primary
                ? primary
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
        var windowDrawable = !_closed && IsVisible && IsActive && WindowState != WindowState.Minimized;
        foreach (var shimmer in _homeScreenshotShimmers)
        {
            var visible = windowDrawable && MotionEnabled && shimmer.Card.IsLoaded && shimmer.Card.IsVisible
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

    // The picture each game's background uses this session; the library also carries the one stored on disk (Game.PromotionalBackgroundPath).
    private readonly Dictionary<long, string> _homePromotionalBackgrounds = [];

    // A game without a dedicated hero uses one of the pictures of its own row, enlarged, as its background
    // (Game.HeroArtworkCandidates decides whether the picture applies).
    private void UseHomePromotionalBackground(string path)
    {
        if (_closed || _homePreviewGame is not { } preview
            || string.Equals(preview.PromotionalBackgroundPath, path, StringComparison.OrdinalIgnoreCase)) return;
        _homePromotionalBackgrounds[preview.Id] = path;
        var enriched = preview with { PromotionalBackgroundPath = path };
        _homePreviewGame = enriched;
        if (ShowingHome && _focusedHomeTile is null) ApplyPreviewArtwork(enriched, force: false);
        else _homePreviewBackground = null;
    }

    private void CancelHomeScreenshots()
    {
        var previous = _homeScreenshotsCancellation;
        _homeScreenshotsCancellation = null;
        previous?.Cancel();
        ClearHomeScreenshotShimmers();
        _homeScreenshotCards.Clear();
        _homeScreenshotAnimatedAssetIds.Clear();
        _homeScreenshotCardsByAsset.Clear();
        _homeScreenshots.Content = null;
        _homeScreenshots.ScrollToHorizontalOffset(0);
        _homeScreenshots.Visibility = Visibility.Collapsed;
    }

    private void ScheduleHomeScreenshots(Game game, bool preserveContent = false)
    {
        if (_loadingScreen is not null || _entryOverlay is not null) return;
        BindHomeScreenshotInput();
        if (preserveContent) _homeScreenshotsCancellation?.Cancel();
        else CancelHomeScreenshots();
        if (_mediaGalleryService is null) return;
        if (_homeScreenshots.Content is null)
        {
            var loading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
            for (var index = 0; index < 6; index++) loading.Children.Add(CreateHomeScreenshotLoadingCard(index));
            _homeScreenshots.Content = loading;
            _homeScreenshots.Visibility = Visibility.Visible;
        }
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        _homeScreenshotsCancellation = cancellation;
        _ = LoadHomeScreenshotsAsync(game, cancellation);
    }

    private async Task LoadHomeScreenshotsAsync(Game game, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var service = _mediaGalleryService!;
        MediaGalleryLoadResult? cached = null;
        bool Current() => !token.IsCancellationRequested && !_closed
            && _homePreviewGame?.Id == game.Id && ReferenceEquals(_homeScreenshotsCancellation, cancellation);
        var logoUpdated = false;
        var artworkApplied = false;
        void ApplyStoreArtwork(MediaGalleryLoadResult result)
        {
            if (artworkApplied || result.UpdatedArtworkGame is not { } updated) return;
            artworkApplied = true;
            ApplyResolvedConsoleArtwork(updated, fromHome: true);
        }
        void ShowLogo(string? logoSource)
        {
            if (ResolveArtwork(logoSource, 700) is { } logo && _homeInfo.Children.Count > 0 && _homeInfo.Children[0] is Grid titleSlot)
            {
                var fallbackTitle = titleSlot.Children.OfType<TextBlock>().FirstOrDefault();
                var previousLogos = titleSlot.Children.OfType<Image>().ToArray();
                var logoImage = new Image { Stretch = Stretch.Uniform, Height = Math.Max(1, titleSlot.Height - 8),
                    MaxWidth = titleSlot.MaxWidth, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
                titleSlot.Children.Add(logoImage);
                void Show(bool animate)
                {
                    foreach (var previous in previousLogos) titleSlot.Children.Remove(previous);
                    logoImage.Source = PrepareHomeLogo(logoSource!, logo);
                    if (fallbackTitle is not null) fallbackTitle.Visibility = Visibility.Collapsed;
                    if (animate) AnimateHomeGameLogo(logoImage);
                }
                if (logo is System.Windows.Media.Imaging.BitmapImage { IsDownloading: true } downloading)
                    downloading.DownloadCompleted += (_, _) =>
                    {
                        if (_closed || _homePreviewGame?.Id != game.Id || !ReferenceEquals(titleSlot.Parent, _homeInfo)) return;
                        if (logo is not System.Windows.Media.Imaging.BitmapSource bitmap || bitmap.PixelWidth <= 1 || bitmap.PixelHeight <= 1) return;
                        Show(animate: true);
                    };
                else if (logo.Width > 1) Show(animate: false);
            }
        }
        async Task UpdateLogoAsync()
        {
            if (game.IsUserAdded || logoUpdated || !Current()) return;
            var sources = await _store.GetMediaSourcesAsync(game.Id, token);
            if (Current() && sources.FirstOrDefault(source => source.Provider == "Steam") is { } steamSource)
            {
                logoUpdated = true;
                var enriched = (_homePreviewGame ?? game) with { MediaSteamAppId = steamSource.ExternalProductId };
                _homePreviewGame = enriched;
                if (ShowingHome && _focusedHomeTile is null) _previewGame = enriched;
                _homeMediaSteamIds[game.Id] = steamSource.ExternalProductId;
                ShowLogo(enriched.LogoSource);
            }
        }
        async Task UpdateManualGameArtworkAsync(GameCopy? copy)
        {
            var enriched = await LoadConsoleUserAddedSteamArtworkAsync(game, copy, token);
            if (!Current() || ReferenceEquals(enriched, game)) return;
            enriched = ApplyResolvedConsoleArtwork(enriched, fromHome: true);
            if (enriched.MediaSteamAppId is { } appId) _homeMediaSteamIds[game.Id] = appId;
            var logoSource = GetPreviewLogoSource(enriched);
            if (logoSource != GetPreviewLogoSource(game)) ShowLogo(logoSource);
        }
        async Task PublishAsync(MediaGalleryLoadResult partial)
        {
            if (!Current()) return;
            ApplyStoreArtwork(partial);
            await UpdateLogoAsync();
            if (Current() && partial.Entries.Count > 0)
                await RenderHomeScreenshotsAsync(partial, service, Current, token, showLoadingPlaceholders: true);
        }
        try
        {
            cached = await service.GetCachedAsync(game.Id, token);
            if (!Current()) return;
            var settings = await _vm.MediaPolicy.LoadAsync(token);
            if (!Current()) return;
            var canLoad = settings.Images.NetworkMode == MediaNetworkMode.OnSelection
                && settings.Images.AllowPersistentDownloads;
            await UpdateLogoAsync();
            await RenderHomeScreenshotsAsync(cached, service, Current, token, showLoadingPlaceholders: canLoad && !cached.Entries.Any(entry => entry.Asset.Availability == MediaAvailability.LocalReady));

            if (canLoad)
            {
                await Task.Delay(HomePreviewDelayMilliseconds, token);
                var copy = game.SourceCopies.FirstOrDefault(item => item.Store == "Steam" && !item.IsRetired)
                    ?? game.SourceCopies.FirstOrDefault(item => !item.IsRetired);
                var artworkTask = MediaGalleryService.NeedsUserAddedSteamArtwork(game)
                    ? UpdateManualGameArtworkAsync(copy) : Task.CompletedTask;
                var screenshotsTask = service.LoadAsync(game, copy, MediaRequestTrigger.Selection, token, PublishAsync, includeEpicStore: true);
                await Task.WhenAll(artworkTask, screenshotsTask);
                var loaded = await screenshotsTask;
                if (Current())
                {
                    ApplyStoreArtwork(loaded);
                    await RenderHomeScreenshotsAsync(loaded, service, Current, token, showLoadingPlaceholders: false);
                    await UpdateLogoAsync();
                }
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
            if (Current())
                await RenderHomeScreenshotsAsync(await service.GetCachedAsync(game.Id, token), service, Current, token, showLoadingPlaceholders: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (Current())
                await RenderHomeScreenshotsAsync(await service.GetCachedAsync(game.Id, token), service, Current, token, showLoadingPlaceholders: false);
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
        var official = result.Entries.Where(item => item.Asset.Kind == GameMediaKind.PromotionalScreenshot
            && MediaGalleryService.IsPromotionalProvider(item.Link.Provider)
            && item.Asset.Availability == MediaAvailability.LocalReady).ToList();
        // The gallery lists the newest download first, which turns a provider's ranking upside down. A game whose background comes
        // from this row shows the pictures in the provider's own order, so its first picture is that background.
        var backgroundFollowsRow = _homePreviewGame is { BackgroundFollowsPromotionalPictures: true };
        if (backgroundFollowsRow)
            official = [.. official.OrderByDescending(item => item.Link.IsPinned).ThenBy(item => item.Link.SortOrder).ThenBy(item => item.Link.Id)];

        if (!showLoadingPlaceholders && _homeScreenshotShimmers.Count == 0
            && _homeScreenshots.Content is StackPanel existingRow
            && _homeScreenshotCards.Count == official.Count && official.Count > 0
            && official.All(entry => _homeScreenshotCardsByAsset.ContainsKey(entry.Asset.Id))
            && official.Select(entry => (FrameworkElement)_homeScreenshotCardsByAsset[entry.Asset.Id]).SequenceEqual(_homeScreenshotCards)
            && existingRow.Children.Count == official.Count)
        {
            if (backgroundFollowsRow && official.FirstOrDefault()?.Asset.LocalPath is { } unchangedBackground)
                UseHomePromotionalBackground(unchangedBackground);
            _homeScreenshots.Visibility = Visibility.Visible;
            return;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6) };
        KeyboardNavigation.SetTabNavigation(row, KeyboardNavigationMode.Continue);
        KeyboardNavigation.SetDirectionalNavigation(row, KeyboardNavigationMode.Continue);
        var imageIndex = 0;
        var preparedCards = new List<Border>();
        foreach (var entry in official)
        {
            try
            {
                if (_homeScreenshotCardsByAsset.TryGetValue(entry.Asset.Id, out var existingCard))
                {
                    imageIndex++;
                    preparedCards.Add(existingCard);
                    continue;
                }
                var thumbnail = await service.GetThumbnailPathAsync(entry.Asset, 600, token);
                if (!current()) return;
                if (ResolveArtwork(thumbnail, 600) is not { } imageSource) continue;
                var image = new Image { Source = imageSource, Stretch = Stretch.Uniform, IsHitTestVisible = false };
                imageIndex++;
                var card = new Border
                {
                    Width = HomeScreenshotCardWidth, Height = HomeScreenshotCardHeight, Margin = new Thickness(0, 0, 16, 0),
                    CornerRadius = new CornerRadius(4), ClipToBounds = true,
                    Focusable = true, FocusVisualStyle = null, Child = image
                };
                KeyboardNavigation.SetIsTabStop(card, true);
                var description = entry.Link.Provider + " · " + _homePreviewGame?.Title;
                AutomationProperties.SetName(card, description);
                card.Tag = new ConsoleViewerPicture(entry.Asset.LocalPath ?? thumbnail, description);
                card.PreviewMouseDown += (_, _) => { card.Focus(); BringConsoleFocusIntoView(card); };
                card.MouseLeftButtonUp += (_, e) => { if (OpenScreenshotFromCard(card)) e.Handled = true; };
                card.GotKeyboardFocus += (_, _) => BringConsoleFocusIntoView(card);
                AnimateHomeScreenshotEntrance(image, imageIndex - 1);
                _homeScreenshotCardsByAsset[entry.Asset.Id] = card;
                preparedCards.Add(card);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        }
        if (!current()) return;
        var previousFocusIndex = System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused
            ? _homeScreenshotCards.IndexOf(focused) : -1;
        var previousOffset = _homeScreenshots.HorizontalOffset;
        ClearHomeScreenshotShimmers();
        _homeScreenshotCards.Clear();
        if (backgroundFollowsRow && official.FirstOrDefault()?.Asset.LocalPath is { } backgroundPath) UseHomePromotionalBackground(backgroundPath);
        _preservingHomeScreenshotFocus = previousFocusIndex >= 0 && preparedCards.Count > 0;
        try
        {
            foreach (var card in preparedCards)
            {
                if (card.Parent is Panel previousParent) previousParent.Children.Remove(card);
                row.Children.Add(card);
                _homeScreenshotCards.Add(card);
            }
            if (showLoadingPlaceholders)
                for (var index = row.Children.Count; index < 6; index++) row.Children.Add(CreateHomeScreenshotLoadingCard(index));
            _homeScreenshots.Content = row;
            _homeScreenshots.Visibility = row.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _homeScreenshots.ScrollToHorizontalOffset(previousOffset);
            _ = _homeScreenshots.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateHomeScreenshotShimmers));
            if (previousFocusIndex >= 0 && _homeScreenshotCards.Count > 0)
            {
                var nextFocus = _homeScreenshotCards[Math.Min(previousFocusIndex, _homeScreenshotCards.Count - 1)];
                _homeScreenshots.UpdateLayout();
                _preservingHomeScreenshotFocus = false;
                if (nextFocus.IsVisible && nextFocus.Focus())
                {
                    BringConsoleFocusIntoView(nextFocus);
                    return;
                }
                _preservingHomeScreenshotFocus = true;
                _ = _homeScreenshots.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    _preservingHomeScreenshotFocus = false;
                    if (!current() || !ShowingHome || _modal is not null || !nextFocus.IsVisible
                        || System.Windows.Input.Keyboard.FocusedElement is { } newFocus && !ReferenceEquals(newFocus, this)) return;
                    nextFocus.Focus();
                    BringConsoleFocusIntoView(nextFocus);
                }));
                return;
            }
        }
        finally
        {
            if (previousFocusIndex < 0 || _homeScreenshotCards.Count == 0)
                _preservingHomeScreenshotFocus = false;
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
            Width = HomeScreenshotCardWidth, Height = HomeScreenshotCardHeight, Margin = new Thickness(0, 0, 16, 0),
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
        void Start()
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
        }
        if (image.IsLoaded) Start();
        else
        {
            RoutedEventHandler? loaded = null;
            loaded = (_, _) => { image.Loaded -= loaded; Start(); };
            image.Loaded += loaded;
        }
    }
}
