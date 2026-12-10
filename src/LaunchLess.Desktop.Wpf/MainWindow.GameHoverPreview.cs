using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop;

/// <summary>
/// The preview of a game that opens beside its cover after the pointer rests on it for two seconds: the trailer, muted, and then
/// the game's screenshots, with arrows to move between them. The trailer and the screenshots come from the same sources as in
/// Console (the Steam trailer, else the IGDB one on YouTube; the promotional screenshots, Epic's included), within the Media settings.
/// </summary>
public partial class MainWindow : ITrailerPreviewHost
{
    private const double HoverCardWidth = 448, HoverMediaHeight = 252, HoverGap = 12, HoverEdge = 8;
    private readonly DispatcherTimer _hoverPrepareTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _hoverOpenTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _hoverCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private readonly List<(GameMediaEntry Entry, ImageSource Picture)> _hoverShots = [];
    private Canvas? _hoverLayer;
    private Border? _hoverCard;
    private Border _hoverTrailerHost = null!;
    private Image _hoverPicture = null!, _hoverBackdrop = null!;
    private TextBlock _hoverTitle = null!, _hoverCaption = null!, _hoverStatus = null!;
    private StackPanel _hoverDots = null!;
    private Button _hoverPrevious = null!, _hoverNext = null!, _hoverAudioButton = null!;
    private bool _hoverTrailerAudioEnabled;
    private FrameworkElement? _hoverPendingTarget, _hoverTarget;
    private Game? _hoverPendingGame, _hoverGame;
    private CancellationTokenSource? _hoverCancellation;
    private TaskCompletionSource? _hoverReveal;
    private UIElement? _hoverTrailerSurface;
    private bool _hoverHasTrailer, _hoverNavigated, _hoverYouTube, _hoverSubscribed, _hoverRefreshArtworkOnClose;
    private int _hoverIndex;

    private void InitializeGameHoverPreview()
    {
        _hoverPrepareTimer.Tick += HoverPrepareTimer_Tick;
        _hoverOpenTimer.Tick += HoverOpenTimer_Tick;
        _hoverCloseTimer.Tick += HoverCloseTimer_Tick;
        PreviewMouseWheel += (_, _) => CloseGameHoverPreview();
        PreviewMouseDown += (_, e) =>
        {
            if (_hoverCard?.IsMouseOver == true) return;
            CloseGameHoverPreview();
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _hoverCard is not null) { CloseGameHoverPreview(); e.Handled = true; } };
        Deactivated += (_, _) => CloseGameHoverPreview();
    }

    private void DisposeGameHoverPreview()
    {
        _hoverPrepareTimer.Tick -= HoverPrepareTimer_Tick;
        _hoverOpenTimer.Tick -= HoverOpenTimer_Tick;
        _hoverCloseTimer.Tick -= HoverCloseTimer_Tick;
        CloseGameHoverPreview();
    }

    internal void GameCover_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Game game } target) return;
        if (ReferenceEquals(_hoverPendingTarget, target) && _hoverPendingGame?.Id == game.Id) return;
        CancelPendingGameHover();
        if (_hoverCard is not null && ReferenceEquals(_hoverTarget, target) && _hoverGame?.Id == game.Id)
        {
            _hoverCloseTimer.Stop();
            return;
        }
        _hoverPendingTarget = target;
        _hoverPendingGame = game;
        _hoverPrepareTimer.Start();
        _hoverOpenTimer.Start();
    }

    internal void GameCover_MouseLeave(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(_hoverPendingTarget, sender)) CancelPendingGameHover();
        if (_hoverCard is not null && ReferenceEquals(_hoverTarget, sender)) _hoverCloseTimer.Start();
    }

    private bool CanOpenPendingGameHover() =>
        _hoverPendingTarget is { IsVisible: true, IsMouseOver: true, DataContext: Game game }
        && _hoverPendingGame?.Id == game.Id && IsActive && !_exitCancellation.IsCancellationRequested;

    private void HoverPrepareTimer_Tick(object? sender, EventArgs e)
    {
        _hoverPrepareTimer.Stop();
        if (CanOpenPendingGameHover())
            PrepareGameHoverPreview(_hoverPendingTarget!, _hoverPendingGame!);
        else
            CancelPendingGameHover();
    }

    private void HoverOpenTimer_Tick(object? sender, EventArgs e)
    {
        _hoverOpenTimer.Stop();
        _hoverPrepareTimer.Stop();
        if (!CanOpenPendingGameHover()) { CancelPendingGameHover(); return; }
        var target = _hoverPendingTarget!;
        var game = _hoverPendingGame!;
        _hoverPendingTarget = null;
        _hoverPendingGame = null;
        OpenGameHoverPreview(target, game);
    }

    private void HoverCloseTimer_Tick(object? sender, EventArgs e)
    {
        _hoverCloseTimer.Stop();
        if (_hoverCard is null || _hoverCard.IsMouseOver || _hoverTarget?.IsMouseOver == true) return;
        CloseGameHoverCard();
    }

    private void OpenGameHoverPreview(FrameworkElement target, Game game)
    {
        if (!ReferenceEquals(_hoverTarget, target) || _hoverGame?.Id != game.Id)
            PrepareGameHoverPreview(target, game);
        if (_hoverCard is not { } card) return;
        PlaceGameHoverCard(card, target);
        card.IsHitTestVisible = true;
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        _hoverReveal?.TrySetResult();
    }

    private void PrepareGameHoverPreview(FrameworkElement target, Game game)
    {
        StopDesktopMediaStageTrailer();
        CloseGameHoverCard();
        if (Content is not Grid root) return;
        if (_hoverLayer is null)
        {
            _hoverLayer = new Canvas();
            Grid.SetRowSpan(_hoverLayer, Math.Max(1, root.RowDefinitions.Count));
            Grid.SetColumnSpan(_hoverLayer, Math.Max(1, root.ColumnDefinitions.Count));
            Panel.SetZIndex(_hoverLayer, 900);
            root.Children.Add(_hoverLayer);
        }
        _hoverTarget = target;
        _hoverGame = game;
        _hoverShots.Clear();
        _hoverHasTrailer = _hoverNavigated = _hoverYouTube = _hoverTrailerAudioEnabled = false;
        _hoverIndex = 0;
        var card = _hoverCard = BuildGameHoverCard(game);
        card.Opacity = 0;
        card.IsHitTestVisible = false;
        _hoverLayer.Children.Add(card);
        PlaceGameHoverCard(card, target);
        ShowGameHoverItem();

        var cancellation = _hoverCancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        var reveal = _hoverReveal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_steamTrailerPlaybackService is { } playback && !_hoverSubscribed)
        {
            playback.PreviewVisibilityChanged += HoverTrailerVisibilityChanged;
            _hoverSubscribed = true;
        }
        var copy = game.SourceCopies.FirstOrDefault(item => item.Store == "Steam" && !item.IsRetired)
            ?? game.SourceCopies.FirstOrDefault(item => !item.IsRetired);
        _ = LoadGameHoverScreenshotsAsync(game, copy, cancellation.Token);
        _ = PlayGameHoverTrailerAsync(game, copy, reveal.Task, cancellation.Token);
    }

    private void CancelPendingGameHover()
    {
        _hoverPrepareTimer.Stop();
        _hoverOpenTimer.Stop();
        _hoverPendingTarget = null;
        _hoverPendingGame = null;
        if (_hoverReveal?.Task.IsCompleted == false) CloseGameHoverCard();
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
        if (_hoverSubscribed && _steamTrailerPlaybackService is { } playback)
            playback.PreviewVisibilityChanged -= HoverTrailerVisibilityChanged;
        _hoverSubscribed = false;
        var refreshArtwork = _hoverRefreshArtworkOnClose;
        _hoverRefreshArtworkOnClose = false;
        if (_hoverCard is null)
        {
            if (refreshArtwork) _ = RefreshHoverResolvedArtworkAsync();
            return;
        }
        _steamTrailerPlaybackService?.StopTrailerStream(previewOnly: true);
        if (_hoverYouTube) _youtubeTrailerEmbedService?.Stop();
        _hoverLayer?.Children.Remove(_hoverCard);
        _hoverCard = null;
        _hoverTarget = null;
        _hoverGame = null;
        _hoverTrailerSurface = null;
        _hoverShots.Clear();
        _hoverHasTrailer = _hoverYouTube = false;
        if (refreshArtwork) _ = RefreshHoverResolvedArtworkAsync();
    }

    private async Task NotifyHoverSteamArtworkResolvedAsync(Game game)
    {
        if (game.MediaSteamAppId is not null || game.HasSteamCopy || !game.CanUseSteamMediaFallback
            || _exitCancellation.IsCancellationRequested)
            return;
        try
        {
            var sources = await _store.GetMediaSourcesAsync(game.Id, _exitCancellation.Token);
            if (!sources.Any(source => source.Provider == "Steam") || _exitCancellation.IsCancellationRequested) return;
            if (_hoverCard is not null) _hoverRefreshArtworkOnClose = true;
            else await RefreshHoverResolvedArtworkAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("MainWindow.GameHoverPreview", "MainWindow.GameHoverPreview suppressed exception", diagnosticError); }
    }

    private async Task RefreshHoverResolvedArtworkAsync()
    {
        if (_exitCancellation.IsCancellationRequested) return;
        try { await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("MainWindow.GameHoverPreview", "MainWindow.GameHoverPreview suppressed exception", diagnosticError); }
    }

    void ITrailerPreviewHost.AttachTrailerBackground(UIElement surface)
    {
        if (_hoverCard is not null)
        {
            _hoverTrailerSurface = surface;
            _hoverTrailerHost.Child = surface;
            return;
        }
        if (_desktopMediaTrailerHost is { } stageHost && _desktopMediaStage is { IsLoaded: true })
        {
            _desktopMediaTrailerSurface = surface;
            stageHost.Child = surface;
        }
    }

    void ITrailerPreviewHost.DetachTrailerBackground(UIElement surface)
    {
        if (surface is FrameworkElement { Parent: Border host } && ReferenceEquals(host.Child, surface)) host.Child = null;
        if (ReferenceEquals(_hoverTrailerSurface, surface)) _hoverTrailerSurface = null;
        if (ReferenceEquals(_desktopMediaTrailerSurface, surface)) _desktopMediaTrailerSurface = null;
    }

    private void HoverTrailerVisibilityChanged(bool visible)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => HoverTrailerVisibilityChanged(visible))); return; }
        if (_hoverCard is null || _hoverYouTube) return;
        SetGameHoverTrailer(visible && _hoverTrailerSurface is not null);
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

    private async Task PlayGameHoverTrailerAsync(Game game, GameCopy? copy, Task reveal, CancellationToken token)
    {
        var playback = _steamTrailerPlaybackService;
        if (playback is null) return;
        try
        {
            var settings = await _viewModel.MediaPolicy.LoadAsync(token);
            if (token.IsCancellationRequested) return;
            var canStream = settings.Trailers.NetworkMode == MediaNetworkMode.OnSelection && settings.Trailers.AllowStreaming;
            var appId = copy?.Store == "Steam" ? copy.ExternalId : game.MediaSteamAppId;
            var canPlaySteam = canStream || (appId is not null && await playback.HasCachedTrailerAsync(game.Id, appId, token));
            if (token.IsCancellationRequested) return;
            var played = canPlaySteam && await playback.PlayAsync(game, copy, this, MediaRequestTrigger.Selection,
                preview: true, token, startPlayback: reveal);
            await NotifyHoverSteamArtworkResolvedAsync(game);
            if (!played && !token.IsCancellationRequested) await PlayGameHoverYouTubeTrailerAsync(game, copy, reveal, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception)
        {
            await NotifyHoverSteamArtworkResolvedAsync(game);
            if (!token.IsCancellationRequested) await PlayGameHoverYouTubeTrailerAsync(game, copy, reveal, token);
        }
    }

    private async Task PlayGameHoverYouTubeTrailerAsync(Game game, GameCopy? copy, Task reveal, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || _hoverCard is null) return;
            if (_steamTrailerPlaybackService is { } playback
                && await playback.PlayYouTubePreviewAsync(game, this, token, startPlayback: reveal)) return;

            var embed = _youtubeTrailerEmbedService;
            var gallery = _mediaGalleryService;
            if (embed is null || gallery is null || _hoverCard is null) return;
            if (!await embed.HasConsentAsync(token) || !embed.HasApiKey) return;
            var candidates = await gallery.GetIgdbTrailerCandidatesAsync(game.Id, copy?.Id, MediaRequestTrigger.Selection, token);
            if (token.IsCancellationRequested || candidates.Count == 0) return;
            var selected = await embed.FindEmbeddableCandidateAsync(candidates, token);
            if (selected is null) return;
            await reveal.WaitAsync(token);
            if (token.IsCancellationRequested || _hoverCard is null) return;
            _hoverYouTube = true;
            if (await embed.PlayAsync(selected, _hoverTrailerHost, autoplay: true, token, muted: true) && !token.IsCancellationRequested)
                SetGameHoverTrailer(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("MainWindow.GameHoverPreview", "MainWindow.GameHoverPreview suppressed exception", diagnosticError); }
    }

    private async Task LoadGameHoverScreenshotsAsync(Game game, GameCopy? copy, CancellationToken token)
    {
        var service = _mediaGalleryService;
        if (service is null) { ShowGameHoverItem(loaded: true); return; }
        var known = new HashSet<string>(StringComparer.Ordinal);
        async Task RenderAsync(MediaGalleryLoadResult result)
        {
            if (token.IsCancellationRequested) return;
            var official = result.Entries.Where(item => item.Asset.Kind == GameMediaKind.PromotionalScreenshot
                && MediaGalleryService.IsPromotionalProvider(item.Link.Provider)
                && item.Asset.Availability == MediaAvailability.LocalReady).ToList();
            var added = false;
            foreach (var entry in official)
            {
                if (!known.Add(entry.Asset.Id)) continue;
                try
                {
                    var thumbnail = await service.GetThumbnailPathAsync(entry.Asset, 900, token);
                    if (token.IsCancellationRequested) return;
                    if (LoadGalleryBitmap(thumbnail, 900) is not { } picture) continue;
                    _hoverShots.Add((entry, picture));
                    added = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
            }
            if (added) ShowGameHoverItem();
        }
        try
        {
            await RenderAsync(await service.GetCachedAsync(game.Id, token));
            if (token.IsCancellationRequested) return;
            var settings = await _viewModel.MediaPolicy.LoadAsync(token);
            if (!token.IsCancellationRequested && settings.Images.NetworkMode == MediaNetworkMode.OnSelection && settings.Images.AllowPersistentDownloads)
            {
                var result = await service.LoadAsync(game, copy, MediaRequestTrigger.Selection, token, RenderAsync,
                    includeEpicStore: true, preferSteam: true);
                if (!token.IsCancellationRequested && result.UpdatedArtworkGame is not null) _hoverRefreshArtworkOnClose = true;
                await RenderAsync(result);
                await NotifyHoverSteamArtworkResolvedAsync(game);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (MediaPolicyDeniedException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        if (!token.IsCancellationRequested) ShowGameHoverItem(loaded: true);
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
        _hoverTrailerHost.Visibility = onTrailer ? Visibility.Visible : Visibility.Hidden;
        _hoverAudioButton.Visibility = onTrailer ? Visibility.Visible : Visibility.Collapsed;
        if (!onTrailer && _hoverTrailerAudioEnabled)
        {
            if (_hoverYouTube) _youtubeTrailerEmbedService?.MutePreviewAudio(_hoverTrailerHost);
            else _steamTrailerPlaybackService?.SetPreviewAudioEnabled(false);
            _hoverTrailerAudioEnabled = false;
            UpdateHoverTrailerAudioButton();
        }
        var shot = onTrailer || _hoverShots.Count == 0 ? -1 : _hoverIndex - (_hoverHasTrailer ? 1 : 0);
        _hoverPicture.Source = shot >= 0 ? _hoverShots[shot].Picture : null;
        _hoverPicture.Visibility = shot >= 0 ? Visibility.Visible : Visibility.Hidden;
        _hoverPicture.Cursor = shot >= 0 ? Cursors.Hand : null;
        _hoverCaption.Text = onTrailer ? LocalizationService.TranslateKey("GameHoverTrailer")
            : shot >= 0 ? string.Format(LocalizationService.TranslateKey("GameHoverScreenshot"), shot + 1, _hoverShots.Count) : "";
        _hoverStatus.Text = count > 0 ? "" : LocalizationService.TranslateKey(loaded ? "GameHoverNoMedia" : "GameHoverLoading");
        _hoverStatus.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _hoverPrevious.Visibility = _hoverNext.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _hoverDots.Children.Clear();
        for (var index = 0; index < count && count > 1; index++)
        {
            var dot = new Rectangle { Width = index == _hoverIndex ? 18 : 8, Height = 4, RadiusX = 2, RadiusY = 2, Margin = new Thickness(2, 0, 2, 0) };
            dot.SetResourceReference(Shape.FillProperty, index == _hoverIndex ? "AccentBrush" : "LineBrush");
            _hoverDots.Children.Add(dot);
        }
    }

    private Border BuildGameHoverCard(Game game)
    {
        var card = new Border
        {
            Width = HoverCardWidth, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), ClipToBounds = true,
            SnapsToDevicePixels = true
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        card.MouseEnter += (_, _) => _hoverCloseTimer.Stop();
        card.MouseLeave += (_, _) => _hoverCloseTimer.Start();
        AutomationProperties.SetName(card, string.Format(LocalizationService.TranslateKey("GameHoverPreviewName"), game.Title));
        var layout = new StackPanel();
        card.Child = layout;

        var media = new Grid { Height = HoverMediaHeight, ClipToBounds = true, Background = Brushes.Black };
        _hoverBackdrop = new Image { Stretch = Stretch.UniformToFill, Opacity = .45, IsHitTestVisible = false };
        if (game.HeroArtworkSource is { } hero && LoadGalleryBitmap(hero, 900) is { } heroPicture) _hoverBackdrop.Source = heroPicture;
        media.Children.Add(_hoverBackdrop);
        _hoverStatus = new TextBlock { Foreground = Brushes.White, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 0, 20, 0), TextAlignment = TextAlignment.Center };
        media.Children.Add(_hoverStatus);
        _hoverPicture = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Hidden };
        _hoverPicture.MouseLeftButtonUp += (_, e) =>
        {
            var shot = _hoverIndex - (_hoverHasTrailer ? 1 : 0);
            if (shot < 0 || shot >= _hoverShots.Count || _hoverCard is not { } opener) return;
            e.Handled = true;
            var entries = _hoverShots.Select(item => item.Entry).ToArray();
            CloseGameHoverPreview();
            OpenDesktopGalleryViewer(entries, shot, opener);
        };
        media.Children.Add(_hoverPicture);
        _hoverTrailerHost = new Border { Visibility = Visibility.Hidden, Background = Brushes.Black };
        media.Children.Add(_hoverTrailerHost);
        _hoverPrevious = HoverArrow("M15,4 L7,12 L15,20", "GameHoverPrevious", HorizontalAlignment.Left, -1);
        _hoverNext = HoverArrow("M9,4 L17,12 L9,20", "GameHoverNext", HorizontalAlignment.Right, 1);
        media.Children.Add(_hoverPrevious);
        media.Children.Add(_hoverNext);
        _hoverAudioButton = new Button
        {
            Width = 36, Height = 36, Padding = new Thickness(0), Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.Hand, Visibility = Visibility.Collapsed,
            Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
                <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
                    <Border Background="Transparent">
                        <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
                    </Border>
                </ControlTemplate>
                """)
        };
        _hoverAudioButton.SetResourceReference(FocusVisualStyleProperty, "KeyboardFocus");
        _hoverAudioButton.Click += ToggleHoverTrailerAudio;
        UpdateHoverTrailerAudioButton();
        media.Children.Add(_hoverAudioButton);
        layout.Children.Add(media);

        var footer = new Grid { Margin = new Thickness(14, 10, 14, 12) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        _hoverTitle = new TextBlock { Text = game.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _hoverTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titles.Children.Add(_hoverTitle);
        _hoverCaption = new TextBlock { FontSize = 12, Margin = new Thickness(0, 3, 0, 0) };
        _hoverCaption.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titles.Children.Add(_hoverCaption);
        footer.Children.Add(titles);
        _hoverDots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        Grid.SetColumn(_hoverDots, 1);
        footer.Children.Add(_hoverDots);
        layout.Children.Add(footer);
        return card;
    }

    private async void ToggleHoverTrailerAudio(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_hoverCard is not { } card || !_hoverHasTrailer || _hoverIndex != 0) return;
        var enabled = !_hoverTrailerAudioEnabled;
        if (_hoverYouTube)
        {
            if (_youtubeTrailerEmbedService is not { } embed) return;
            var button = _hoverAudioButton;
            button.IsEnabled = false;
            try
            {
                if (enabled)
                {
                    if (!await embed.EnablePreviewAudioAsync(_hoverTrailerHost, _viewModel.Audio)) return;
                    if (!ReferenceEquals(_hoverCard, card)) return;
                }
                else embed.MutePreviewAudio(_hoverTrailerHost);
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("HoverPreview", "Failed to toggle hover trailer audio", error);
                return;
            }
            finally { button.IsEnabled = true; }
        }
        else _steamTrailerPlaybackService?.SetPreviewAudioEnabled(enabled);

        _hoverTrailerAudioEnabled = enabled;
        UpdateHoverTrailerAudioButton();
    }

    private void UpdateHoverTrailerAudioButton()
    {
        var icon = ControllerIcons.Create(_hoverTrailerAudioEnabled ? "Unmuted" : "Muted", 18);
        icon.Stroke = Brushes.White;
        _hoverAudioButton.Content = icon;
        var label = LocalizationService.Translate(_hoverTrailerAudioEnabled ? "Mute" : "Unmute");
        _hoverAudioButton.ToolTip = label;
        AutomationProperties.SetName(_hoverAudioButton, label);
    }

    private Button HoverArrow(string geometry, string labelKey, HorizontalAlignment side, int step)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry), Width = 14, Height = 14, Stretch = Stretch.Uniform, Stroke = Brushes.White, StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        var face = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), Child = icon
        };
        var button = new Button
        {
            Content = face, HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0),
            Cursor = Cursors.Hand, Focusable = false, ToolTip = LocalizationService.TranslateKey(labelKey),
            Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
                "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TargetType=\"Button\"><ContentPresenter /></ControlTemplate>")
        };
        AutomationProperties.SetName(button, LocalizationService.TranslateKey(labelKey));
        button.MouseEnter += (_, _) => face.Background = new SolidColorBrush(Color.FromArgb(210, 0, 0, 0));
        button.MouseLeave += (_, _) => face.Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        button.Click += (_, e) => { e.Handled = true; StepGameHoverItem(step); };
        return button;
    }

    // Beside the cover, on the side with room for it, and within the window.
    private void PlaceGameHoverCard(Border card, FrameworkElement target)
    {
        if (_hoverLayer is null) return;
        _hoverLayer.UpdateLayout();
        card.Measure(new Size(HoverCardWidth, double.PositiveInfinity));
        var height = card.DesiredSize.Height;
        Rect bounds;
        try { bounds = target.TransformToVisual(_hoverLayer).TransformBounds(new Rect(target.RenderSize)); }
        catch (InvalidOperationException) { return; }
        var width = _hoverLayer.ActualWidth;
        var x = bounds.Right + HoverGap;
        if (x + HoverCardWidth > width - HoverEdge) x = bounds.Left - HoverGap - HoverCardWidth;
        if (x < HoverEdge) x = Math.Max(HoverEdge, Math.Min(width - HoverCardWidth - HoverEdge, bounds.Left + (bounds.Width - HoverCardWidth) / 2));
        var top = Content is Grid { RowDefinitions.Count: > 0 } root ? root.RowDefinitions[0].ActualHeight + HoverEdge : HoverEdge;
        var y = bounds.Top + (bounds.Height - height) / 2;
        y = Math.Max(top, Math.Min(_hoverLayer.ActualHeight - height - HoverEdge, y));
        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
    }
}
