using System.Globalization;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Offers;

namespace LaunchLess.App.Avalonia;

internal static class GameHoverPreviewPlacement
{
    public const double CardWidth = 448;
    public const double MediaHeight = 252;
    public const double Gap = 12;
    public const double Edge = 8;

    public static Point ComputePosition(
        Rect targetBounds,
        double cardHeight,
        double layerWidth,
        double layerHeight,
        double topReservedHeight)
    {
        var x = targetBounds.Right + Gap;
        if (x + CardWidth > layerWidth - Edge)
            x = targetBounds.Left - Gap - CardWidth;
        if (x < Edge)
            x = Math.Max(Edge, Math.Min(layerWidth - CardWidth - Edge, targetBounds.Left + (targetBounds.Width - CardWidth) / 2));

        var top = topReservedHeight + Edge;
        var y = targetBounds.Top + (targetBounds.Height - cardHeight) / 2;
        y = Math.Max(top, Math.Min(layerHeight - cardHeight - Edge, y));
        return new Point(x, y);
    }
}

/// <summary>
/// Floating preview card that opens beside a Desktop library cover after the pointer rests on it for two seconds
/// (matching Windows MainWindow.GameHoverPreview: 500ms preload, 2s open, 260ms close grace, 448x252 16:9 stage,
/// muted trailer + screenshots with arrows, dots, audio toggle, and MediaPolicy enforcement).
/// </summary>
public sealed partial class LibraryWindow
{
    private const double HoverCardWidth = GameHoverPreviewPlacement.CardWidth;
    private const double HoverMediaHeight = GameHoverPreviewPlacement.MediaHeight;

    private sealed record HoverShotItem(string SourceUrl, Bitmap Picture);

    private readonly DispatcherTimer _hoverPrepareTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _hoverOpenTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _hoverCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private readonly List<HoverShotItem> _hoverShots = [];

    private Canvas? _hoverLayer;
    private Border? _hoverCard;
    private Border? _hoverTrailerHost;
    private VideoSurface? _hoverTrailerVideo;
    private Image? _hoverPicture;
    private Image? _hoverBackdrop;
    private TextBlock? _hoverTitle;
    private TextBlock? _hoverCaption;
    private TextBlock? _hoverStatus;
    private StackPanel? _hoverDots;
    private Button? _hoverPrevious;
    private Button? _hoverNext;
    private Button? _hoverAudioButton;
    private global::Avalonia.Controls.Shapes.Path? _hoverAudioIcon;

    private Control? _hoverPendingTarget;
    private LibraryEntry? _hoverPendingEntry;
    private Control? _hoverTarget;
    private LibraryEntry? _hoverEntry;
    private CancellationTokenSource? _hoverCancellation;
    private TaskCompletionSource? _hoverReveal;
    private bool _hoverHasTrailer;
    private bool _hoverNavigated;
    private bool _hoverTrailerAudioEnabled;
    private int _hoverIndex;
    private bool _hoverInitialized;

    private void InitializeGameHoverPreview()
    {
        if (_hoverInitialized) return;
        _hoverInitialized = true;

        _hoverPrepareTimer.Tick += HoverPrepareTimer_Tick;
        _hoverOpenTimer.Tick += HoverOpenTimer_Tick;
        _hoverCloseTimer.Tick += HoverCloseTimer_Tick;

        AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => CloseGameHoverPreview(), RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerPressedEvent, (_, _) =>
        {
            if (_hoverCard?.IsPointerOver == true) return;
            CloseGameHoverPreview();
        }, RoutingStrategies.Tunnel);
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && _hoverCard is not null)
            {
                CloseGameHoverPreview();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => CloseGameHoverPreview();
    }

    private void DisposeGameHoverPreview()
    {
        if (_hoverInitialized)
        {
            _hoverPrepareTimer.Tick -= HoverPrepareTimer_Tick;
            _hoverOpenTimer.Tick -= HoverOpenTimer_Tick;
            _hoverCloseTimer.Tick -= HoverCloseTimer_Tick;
        }
        CloseGameHoverPreview();
    }

    private void OnGameCoverPointerEntered(Control target, LibraryEntry entry)
    {
        if (_closed || _showingGameDetail || Classes.Contains("console") || _activeConsoleShell is not null)
            return;
        if (ReferenceEquals(_hoverPendingTarget, target) && string.Equals(_hoverPendingEntry?.Key, entry.Key, StringComparison.Ordinal))
            return;

        CancelPendingGameHover();
        if (_hoverCard is not null
            && ReferenceEquals(_hoverTarget, target)
            && string.Equals(_hoverEntry?.Key, entry.Key, StringComparison.Ordinal))
        {
            _hoverCloseTimer.Stop();
            return;
        }

        _hoverPendingTarget = target;
        _hoverPendingEntry = entry;
        _hoverPrepareTimer.Start();
        _hoverOpenTimer.Start();
    }

    private void OnGameCoverPointerExited(Control target)
    {
        if (ReferenceEquals(_hoverPendingTarget, target))
            CancelPendingGameHover();
        if (_hoverCard is not null && ReferenceEquals(_hoverTarget, target))
            _hoverCloseTimer.Start();
    }

    private bool CanOpenPendingGameHover() =>
        !_closed
        && !_showingGameDetail
        && IsActive
        && !Classes.Contains("console")
        && _activeConsoleShell is null
        && _hoverPendingTarget is { IsVisible: true, IsPointerOver: true }
        && _hoverPendingEntry is not null;

    private void HoverPrepareTimer_Tick(object? sender, EventArgs e)
    {
        _hoverPrepareTimer.Stop();
        if (CanOpenPendingGameHover())
            PrepareGameHoverPreview(_hoverPendingTarget!, _hoverPendingEntry!);
        else
            CancelPendingGameHover();
    }

    private void HoverOpenTimer_Tick(object? sender, EventArgs e)
    {
        _hoverOpenTimer.Stop();
        _hoverPrepareTimer.Stop();
        if (!CanOpenPendingGameHover())
        {
            CancelPendingGameHover();
            return;
        }

        var target = _hoverPendingTarget!;
        var entry = _hoverPendingEntry!;
        _hoverPendingTarget = null;
        _hoverPendingEntry = null;
        OpenGameHoverPreview(target, entry);
    }

    private void HoverCloseTimer_Tick(object? sender, EventArgs e)
    {
        _hoverCloseTimer.Stop();
        if (_hoverCard is null || _hoverCard.IsPointerOver || _hoverTarget?.IsPointerOver == true)
            return;
        CloseGameHoverCard();
    }

    private void OpenGameHoverPreview(Control target, LibraryEntry entry)
    {
        if (!ReferenceEquals(_hoverTarget, target) || !string.Equals(_hoverEntry?.Key, entry.Key, StringComparison.Ordinal))
            PrepareGameHoverPreview(target, entry);
        if (_hoverCard is not { } card) return;
        PlaceGameHoverCard(card, target);
        card.IsHitTestVisible = true;
        card.Opacity = 1;
        _hoverReveal?.TrySetResult();
    }

    private void PrepareGameHoverPreview(Control target, LibraryEntry entry)
    {
        CloseGameHoverCard();
        if (Content is not Grid root) return;

        if (_hoverLayer is null)
        {
            _hoverLayer = new Canvas
            {
                Background = null,
                ZIndex = 900
            };
            Grid.SetRowSpan(_hoverLayer, Math.Max(1, root.RowDefinitions.Count));
            Grid.SetColumnSpan(_hoverLayer, Math.Max(1, root.ColumnDefinitions.Count));
            root.Children.Add(_hoverLayer);
        }

        _hoverTarget = target;
        _hoverEntry = entry;
        _hoverShots.Clear();
        _hoverHasTrailer = false;
        _hoverNavigated = false;
        _hoverTrailerAudioEnabled = false;
        _hoverIndex = 0;

        var card = _hoverCard = BuildGameHoverCard(entry);
        card.Opacity = 0;
        card.IsHitTestVisible = false;
        _hoverLayer.Children.Add(card);
        PlaceGameHoverCard(card, target);
        ShowGameHoverItem();

        var cancellation = _hoverCancellation = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var reveal = _hoverReveal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var copy = entry.Game?.SourceCopies.FirstOrDefault(c => c.Store == "Steam" && !c.IsRetired)
            ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired);

        _ = LoadGameHoverScreenshotsAsync(entry, copy, cancellation.Token);
        _ = PlayGameHoverTrailerAsync(entry, copy, reveal.Task, cancellation.Token);
    }

    private void CancelPendingGameHover()
    {
        _hoverPrepareTimer.Stop();
        _hoverOpenTimer.Stop();
        _hoverPendingTarget = null;
        _hoverPendingEntry = null;
        if (_hoverReveal?.Task.IsCompleted == false)
            CloseGameHoverCard();
    }

    private void CloseGameHoverPreview()
    {
        CancelPendingGameHover();
        CloseGameHoverCard();
    }

    private void CloseGameHoverCard()
    {
        _hoverCloseTimer.Stop();
        _hoverReveal = null;

        var cancellation = _hoverCancellation;
        _hoverCancellation = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        cancellation?.Dispose();

        DisposeHoverTrailerVideo();

        if (_hoverCard is not null)
        {
            _hoverLayer?.Children.Remove(_hoverCard);
            _hoverCard = null;
        }

        _hoverTarget = null;
        _hoverEntry = null;
        _hoverTrailerHost = null;
        _hoverPicture = null;
        _hoverBackdrop = null;
        _hoverTitle = null;
        _hoverCaption = null;
        _hoverStatus = null;
        _hoverDots = null;
        _hoverPrevious = null;
        _hoverNext = null;
        _hoverAudioButton = null;
        _hoverAudioIcon = null;
        _hoverShots.Clear();
        _hoverHasTrailer = false;
        _hoverNavigated = false;
        _hoverTrailerAudioEnabled = false;
    }

    private void DisposeHoverTrailerVideo()
    {
        if (_hoverTrailerVideo is { } video)
        {
            _hoverTrailerVideo = null;
            try { video.SetSource(null); } catch { }
        }
        if (_hoverTrailerHost is not null)
            _hoverTrailerHost.Child = null;
    }

    // The trailer is the first item while it plays; the screenshot on screen stays on screen when it comes or goes.
    private void SetGameHoverTrailer(bool available)
    {
        if (available == _hoverHasTrailer) return;
        _hoverHasTrailer = available;
        if (available) _hoverIndex = _hoverNavigated ? _hoverIndex + 1 : 0;
        else _hoverIndex = Math.Max(0, _hoverIndex - 1);
        ShowGameHoverItem();
    }

    private async Task PlayGameHoverTrailerAsync(
        LibraryEntry entry,
        GameCopy? copy,
        Task reveal,
        CancellationToken token)
    {
        if (_session is not { } session) return;
        try
        {
            var settings = await new MediaPolicyService(session.Store).LoadAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            var canStream = settings.Trailers.NetworkMode == MediaNetworkMode.OnSelection
                && settings.Trailers.AllowStreaming;
            if (!canStream) return;

            var steamId = ResolveDetailSteamAppId(entry);
            uint appId = 0;
            if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out appId) || appId == 0)
            {
                if (entry.Game is { } gResolve && _coreServices?.MediaGallery is { } mgResolve)
                {
                    var foundId = await mgResolve.ResolveSteamAppIdAsync(gResolve, token).ConfigureAwait(false);
                    if (uint.TryParse(foundId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                        appId = parsed;
                }
            }

            if (appId == 0 || token.IsCancellationRequested) return;

            using var trailerProvider = new SteamStoreTrailerProvider();
            var trailers = await trailerProvider.FindPlayableTrailersForAppAsync(appId, token).ConfigureAwait(false);
            var first = trailers.FirstOrDefault();
            if (first is null || token.IsCancellationRequested) return;

            await reveal.WaitAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || _closed || _hoverCard is null || _hoverTrailerHost is null)
                    return;

                DisposeHoverTrailerVideo();
                var surface = new VideoSurface { MuteAndLoop = true };
                surface.SetMuted(true);
                surface.SetVolume(0);
                surface.FirstFrameRendered += () => Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || !ReferenceEquals(_hoverTrailerVideo, surface)) return;
                    SetGameHoverTrailer(true);
                });
                surface.PlaybackFailed += _ => Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || !ReferenceEquals(_hoverTrailerVideo, surface)) return;
                    SetGameHoverTrailer(false);
                    DisposeHoverTrailerVideo();
                });

                _hoverTrailerVideo = surface;
                _hoverTrailerHost.Child = surface;
                surface.SetSource(first.PlayableUri.AbsoluteUri);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch { }
    }

    private async Task LoadGameHoverScreenshotsAsync(
        LibraryEntry entry,
        GameCopy? copy,
        CancellationToken token)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task AddScreenshotUrlAsync(string? src)
        {
            if (string.IsNullOrWhiteSpace(src) || token.IsCancellationRequested || !known.Add(src)) return;
            var bmp = await AvaloniaArtworkCache.LoadBitmapAsync([src], 900, token).ConfigureAwait(false);
            if (bmp is null || token.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || _hoverCard is null) return;
                _hoverShots.Add(new HoverShotItem(src, bmp));
                ShowGameHoverItem();
            });
        }

        try
        {
            var allowOnlineImages = true;
            if (_session is { } session)
            {
                var settings = await new MediaPolicyService(session.Store).LoadAsync(token).ConfigureAwait(false);
                allowOnlineImages = settings.Images.NetworkMode == MediaNetworkMode.OnSelection
                    && (settings.Images.AllowPersistentDownloads || settings.Images.AllowStreaming);
            }
            if (token.IsCancellationRequested) return;

            if (entry.Game is { } g && _coreServices?.MediaGallery is { } gallery)
            {
                try
                {
                    var shots = await gallery.LoadScreenshotsAsync(g, copy, token).ConfigureAwait(false);
                    foreach (var shot in shots.Take(8))
                    {
                        if (token.IsCancellationRequested) return;
                        var localReady = !string.IsNullOrWhiteSpace(shot.Asset.LocalPath) && File.Exists(shot.Asset.LocalPath);
                        if (!localReady && !allowOnlineImages) continue;
                        var src = localReady ? shot.Asset.LocalPath : shot.Asset.SourceUri?.AbsoluteUri;
                        await AddScreenshotUrlAsync(src).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (MediaPolicyDeniedException) { }
                catch { }
            }

            if (known.Count == 0 && allowOnlineImages && !token.IsCancellationRequested)
            {
                var steamId = ResolveDetailSteamAppId(entry);
                if (!uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var shotAppId) || shotAppId == 0)
                {
                    if (entry.Game is { } gResolve && _coreServices?.MediaGallery is { } mgResolve)
                    {
                        var foundId = await mgResolve.ResolveSteamAppIdAsync(gResolve, token).ConfigureAwait(false);
                        uint.TryParse(foundId, NumberStyles.None, CultureInfo.InvariantCulture, out shotAppId);
                    }
                }

                if (shotAppId > 0 && !token.IsCancellationRequested)
                {
                    try
                    {
                        using var search = new SteamStoreAppSearchService();
                        var mediaMatch = await search.GetFeaturedOfferMediaAsync(shotAppId, "US", token).ConfigureAwait(false);
                        if (mediaMatch?.StoreScreenshotUrls is { Count: > 0 } urls)
                        {
                            foreach (var url in urls.Take(8))
                            {
                                if (token.IsCancellationRequested) return;
                                await AddScreenshotUrlAsync(url).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch { }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch { }

        if (!token.IsCancellationRequested)
            Dispatcher.UIThread.Post(() => ShowGameHoverItem(loaded: true));
    }

    private int GameHoverItemCount => (_hoverHasTrailer ? 1 : 0) + _hoverShots.Count;

    private void StepGameHoverItem(int step)
    {
        var count = GameHoverItemCount;
        if (count < 2) return;
        _hoverNavigated = true;
        _hoverIndex = (_hoverIndex + step + count) % count;
        ShowGameHoverItem();
    }

    private void ShowGameHoverItem(bool loaded = false)
    {
        if (_hoverCard is null) return;
        var count = GameHoverItemCount;
        _hoverIndex = count == 0 ? 0 : Math.Clamp(_hoverIndex, 0, count - 1);
        var onTrailer = _hoverHasTrailer && _hoverIndex == 0;

        if (_hoverTrailerHost is not null) _hoverTrailerHost.IsVisible = onTrailer;
        if (_hoverAudioButton is not null) _hoverAudioButton.IsVisible = onTrailer;

        if (!onTrailer && _hoverTrailerAudioEnabled)
        {
            _hoverTrailerAudioEnabled = false;
            _hoverTrailerVideo?.SetMuted(true);
            _hoverTrailerVideo?.SetVolume(0);
            UpdateHoverTrailerAudioButton();
        }

        var shot = onTrailer || _hoverShots.Count == 0 ? -1 : _hoverIndex - (_hoverHasTrailer ? 1 : 0);
        if (_hoverPicture is not null)
        {
            _hoverPicture.Source = shot >= 0 ? _hoverShots[shot].Picture : null;
            _hoverPicture.IsVisible = shot >= 0;
            _hoverPicture.Cursor = shot >= 0 ? new Cursor(StandardCursorType.Hand) : null;
        }

        if (_hoverCaption is not null)
        {
            _hoverCaption.Text = onTrailer
                ? LocalizationService.TranslateKey("GameHoverTrailer")
                : shot >= 0
                    ? string.Format(CultureInfo.CurrentCulture, LocalizationService.TranslateKey("GameHoverScreenshot"), shot + 1, _hoverShots.Count)
                    : "";
        }

        if (_hoverStatus is not null)
        {
            _hoverStatus.Text = count > 0
                ? ""
                : LocalizationService.TranslateKey(loaded ? "GameHoverNoMedia" : "GameHoverLoading");
            _hoverStatus.IsVisible = count == 0;
        }

        if (_hoverPrevious is not null) _hoverPrevious.IsVisible = count > 1;
        if (_hoverNext is not null) _hoverNext.IsVisible = count > 1;

        if (_hoverDots is not null)
        {
            _hoverDots.Children.Clear();
            var palette = AvaloniaAppearanceService.Current;
            var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");
            var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
            for (var index = 0; index < count && count > 1; index++)
            {
                _hoverDots.Children.Add(new Border
                {
                    Width = index == _hoverIndex ? 18 : 8,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(2, 0),
                    Background = index == _hoverIndex ? accentBrush : lineBrush
                });
            }
        }
    }

    private Border BuildGameHoverCard(LibraryEntry entry)
    {
        var palette = AvaloniaAppearanceService.Current;
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1D1D1D");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");

        var card = new Border
        {
            Width = HoverCardWidth,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            ClipToBounds = true,
            BoxShadow = BoxShadows.Parse("0 10 28 0 #99000000"),
            Transitions =
            [
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(140),
                    Easing = new CubicEaseOut()
                }
            ]
        };
        card.PointerEntered += (_, _) => _hoverCloseTimer.Stop();
        card.PointerExited += (_, _) => _hoverCloseTimer.Start();

        var layout = new StackPanel();
        card.Child = layout;

        var media = new Grid
        {
            Height = HoverMediaHeight,
            ClipToBounds = true,
            Background = Brushes.Black
        };

        _hoverBackdrop = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0.45,
            IsHitTestVisible = false
        };
        var heroCandidates = AvaloniaArtworkCache.GetHeroCandidates(entry.Game, entry.SteamAppId);
        if (heroCandidates.Count > 0)
            AvaloniaArtworkCache.LoadIntoImage(_hoverBackdrop, heroCandidates, 900, null, _closing.Token);
        media.Children.Add(_hoverBackdrop);

        _hoverStatus = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(20, 0),
            TextAlignment = TextAlignment.Center
        };
        media.Children.Add(_hoverStatus);

        _hoverPicture = new Image
        {
            Stretch = Stretch.UniformToFill,
            IsVisible = false
        };
        _hoverPicture.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_hoverPicture).Properties.IsLeftButtonPressed) return;
            var shot = _hoverIndex - (_hoverHasTrailer ? 1 : 0);
            if (shot < 0 || shot >= _hoverShots.Count) return;
            e.Handled = true;
            var url = _hoverShots[shot].SourceUrl;
            CloseGameHoverPreview();
            OpenDesktopScreenshotLightbox(url);
        };
        media.Children.Add(_hoverPicture);

        _hoverTrailerHost = new Border
        {
            IsVisible = false,
            Background = Brushes.Black
        };
        media.Children.Add(_hoverTrailerHost);

        _hoverPrevious = BuildHoverArrowButton("M15,4 L7,12 L15,20", "GameHoverPrevious", HorizontalAlignment.Left, -1);
        _hoverNext = BuildHoverArrowButton("M9,4 L17,12 L9,20", "GameHoverNext", HorizontalAlignment.Right, 1);
        media.Children.Add(_hoverPrevious);
        media.Children.Add(_hoverNext);

        _hoverAudioIcon = new global::Avalonia.Controls.Shapes.Path
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(0),
            Stretch = Stretch.Uniform,
            Stroke = Brushes.White,
            StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _hoverAudioButton = new Button
        {
            Width = 36,
            Height = 36,
            MinWidth = 36,
            MinHeight = 36,
            Padding = new Thickness(0),
            Margin = new Thickness(8),
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            IsVisible = false,
            Content = _hoverAudioIcon
        };
        _hoverAudioButton.Click += (_, e) =>
        {
            e.Handled = true;
            ToggleHoverTrailerAudio();
        };
        UpdateHoverTrailerAudioButton();
        media.Children.Add(_hoverAudioButton);
        layout.Children.Add(media);

        var footer = new Grid
        {
            Margin = new Thickness(14, 10, 14, 12),
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        var titles = new StackPanel();
        _hoverTitle = new TextBlock
        {
            Text = entry.Title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titles.Children.Add(_hoverTitle);
        _hoverCaption = new TextBlock
        {
            FontSize = 12,
            Foreground = mutedBrush,
            Margin = new Thickness(0, 3, 0, 0)
        };
        titles.Children.Add(_hoverCaption);
        footer.Children.Add(titles);

        _hoverDots = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(_hoverDots, 1);
        footer.Children.Add(_hoverDots);

        layout.Children.Add(footer);
        return card;
    }

    private void ToggleHoverTrailerAudio()
    {
        if (_hoverCard is null || !_hoverHasTrailer || _hoverIndex != 0) return;
        _hoverTrailerAudioEnabled = !_hoverTrailerAudioEnabled;
        _hoverTrailerVideo?.SetMuted(!_hoverTrailerAudioEnabled);
        _hoverTrailerVideo?.SetVolume(_hoverTrailerAudioEnabled ? 45 : 0);
        UpdateHoverTrailerAudioButton();
    }

    private void UpdateHoverTrailerAudioButton()
    {
        if (_hoverAudioIcon is not null)
        {
            _hoverAudioIcon.Data = Geometry.Parse(_hoverTrailerAudioEnabled
                ? "M3,9 H7 L12,5 V19 L7,15 H3 Z M15.5,8.5 A4.5,4.5 0 0 1 15.5,15.5 M18.5,6 A8,8 0 0 1 18.5,18"
                : "M3,9 H7 L12,5 V19 L7,15 H3 Z M16,9 L21,15 M21,9 L16,15");
        }
        if (_hoverAudioButton is not null)
        {
            var label = LocalizationService.Translate(_hoverTrailerAudioEnabled ? "Mute" : "Unmute");
            ToolTip.SetTip(_hoverAudioButton, label);
        }
    }

    private Button BuildHoverArrowButton(string geometry, string labelKey, HorizontalAlignment side, int step)
    {
        var icon = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = 14,
            Height = 14,
            Margin = new Thickness(0),
            Stretch = Stretch.Uniform,
            Stroke = Brushes.White,
            StrokeThickness = 2,
            StrokeJoin = PenLineJoin.Round,
            StrokeLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var button = new Button
        {
            Width = 34,
            Height = 34,
            MinWidth = 34,
            MinHeight = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            HorizontalAlignment = side,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = false,
            Content = icon
        };
        ToolTip.SetTip(button, LocalizationService.TranslateKey(labelKey));
        button.PointerEntered += (_, _) => button.Background = new SolidColorBrush(Color.FromArgb(210, 0, 0, 0));
        button.PointerExited += (_, _) => button.Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        button.Click += (_, e) =>
        {
            e.Handled = true;
            StepGameHoverItem(step);
        };
        return button;
    }

    private void PlaceGameHoverCard(Border card, Control target)
    {
        if (_hoverLayer is null) return;
        card.Measure(new Size(HoverCardWidth, double.PositiveInfinity));
        var cardHeight = card.DesiredSize.Height > 0 ? card.DesiredSize.Height : HoverMediaHeight + 62;
        var origin = target.TranslatePoint(new Point(0, 0), _hoverLayer);
        if (origin is null) return;

        var bounds = new Rect(origin.Value, target.Bounds.Size);
        var layerWidth = _hoverLayer.Bounds.Width > 0 ? _hoverLayer.Bounds.Width : Bounds.Width;
        var layerHeight = _hoverLayer.Bounds.Height > 0 ? _hoverLayer.Bounds.Height : Bounds.Height;
        var headerHeight = this.FindControl<Border>("LibraryHeader")?.Bounds.Height ?? 52;

        var pos = GameHoverPreviewPlacement.ComputePosition(bounds, cardHeight, layerWidth, layerHeight, headerHeight);
        Canvas.SetLeft(card, pos.X);
        Canvas.SetTop(card, pos.Y);
    }
}
