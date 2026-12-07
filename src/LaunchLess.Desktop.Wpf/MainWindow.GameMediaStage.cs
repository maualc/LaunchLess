using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private readonly List<(GameMediaEntry Entry, ImageSource Picture)> _desktopMediaShots = [];
    private Border? _desktopMediaStage;
    private Border? _desktopMediaTrailerHost;
    private Image? _desktopMediaPicture;
    private Image? _desktopMediaBackdrop;
    private TextBlock? _desktopMediaStatus;
    private StackPanel? _desktopMediaDots;
    private Button? _desktopMediaPrev;
    private Button? _desktopMediaNext;
    private Button? _desktopMediaAudioButton;
    private CancellationTokenSource? _desktopMediaCancellation;
    private UIElement? _desktopMediaTrailerSurface;
    private long? _desktopMediaGameId;
    private bool _desktopMediaHasTrailer;
    private bool _desktopMediaNavigated;
    private bool _desktopMediaYouTube;
    private bool _desktopMediaSubscribed;
    private bool _desktopMediaAudioEnabled;
    private bool _desktopMediaLoaded;
    private int _desktopMediaIndex;

    private void DesktopMediaStage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border stage || ReferenceEquals(_desktopMediaStage, stage)) return;
        _desktopMediaStage = stage;
        _desktopMediaBackdrop = FindMediaGalleryControl<Image>("DesktopMediaBackdrop");
        _desktopMediaStatus = FindMediaGalleryControl<TextBlock>("DesktopMediaStageStatus");
        _desktopMediaPicture = FindMediaGalleryControl<Image>("DesktopMediaPicture");
        _desktopMediaTrailerHost = FindMediaGalleryControl<Border>("DesktopMediaTrailerHost");
        _desktopMediaPrev = FindMediaGalleryControl<Button>("DesktopMediaPrevButton");
        _desktopMediaNext = FindMediaGalleryControl<Button>("DesktopMediaNextButton");
        _desktopMediaAudioButton = FindMediaGalleryControl<Button>("DesktopMediaAudioButton");
        _desktopMediaDots = FindMediaGalleryControl<StackPanel>("DesktopMediaDots");
        stage.IsVisibleChanged += DesktopMediaStage_IsVisibleChanged;
        _viewModel.PropertyChanged += DesktopMediaStage_PropertyChanged;
        _viewModel.MediaPolicy.Changed += DesktopMediaStage_PolicyChanged;
        UpdateDesktopMediaStageHeight(stage.ActualWidth);
        UpdateDesktopMediaAudioButton();
        QueueDesktopMediaStageRefresh();
    }

    private void DesktopMediaStage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(_desktopMediaStage, sender)) return;
        _desktopMediaStage.IsVisibleChanged -= DesktopMediaStage_IsVisibleChanged;
        _viewModel.PropertyChanged -= DesktopMediaStage_PropertyChanged;
        _viewModel.MediaPolicy.Changed -= DesktopMediaStage_PolicyChanged;
        StopDesktopMediaStageTrailer();
        _desktopMediaShots.Clear();
        _desktopMediaStage = null;
        _desktopMediaBackdrop = null;
        _desktopMediaStatus = null;
        _desktopMediaPicture = null;
        _desktopMediaTrailerHost = null;
        _desktopMediaPrev = null;
        _desktopMediaNext = null;
        _desktopMediaAudioButton = null;
        _desktopMediaDots = null;
        _desktopMediaGameId = null;
    }

    private void DesktopMediaStage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not Border stage || !stage.IsVisible || !IsVisible || WindowState == WindowState.Minimized)
            StopDesktopMediaStageTrailer();
        else
            QueueDesktopMediaStageRefresh();
    }

    private void DesktopMediaStage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Border stage && e.WidthChanged)
            UpdateDesktopMediaStageHeight(e.NewSize.Width, stage);
    }

    private void UpdateDesktopMediaStageHeight(double width, Border? stage = null)
    {
        var target = stage ?? _desktopMediaStage;
        if (target is null || !double.IsFinite(width) || width < 60) return;
        var height = Math.Clamp(Math.Round(width * 9d / 16d), 150d, 340d);
        if (Math.Abs(target.Height - height) > 1d)
            target.Height = height;
    }

    private void DesktopMediaStage_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsLibraryHome))
        {
            if (_viewModel.IsLibraryHome) StopDesktopMediaStageTrailer();
            else QueueDesktopMediaStageRefresh();
            return;
        }
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameCopy)
            or nameof(MainViewModel.SelectedGameMetadata) or nameof(MainViewModel.SelectedGameSteamAppId))
            QueueDesktopMediaStageRefresh();
    }

    private void DesktopMediaStage_PolicyChanged(MediaSettingsSnapshot _) => QueueDesktopMediaStageRefresh();

    private void QueueDesktopMediaStageRefresh() => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
    {
        if (_desktopMediaStage is { IsLoaded: true }) RefreshDesktopMediaStage();
    }));

    private void ClearDesktopMediaStageScreenshots()
    {
        _desktopMediaShots.Clear();
        _desktopMediaLoaded = false;
        if (_desktopMediaStage is not null) ShowDesktopMediaStageItem();
    }

    private void UpdateDesktopMediaStageScreenshots(long gameId, IReadOnlyList<GameMediaEntry> entries, IReadOnlyList<BitmapSource> thumbnails, bool loaded)
    {
        if (_viewModel.SelectedGame?.Id != gameId || _desktopMediaStage is null) return;
        _desktopMediaShots.Clear();
        var count = Math.Min(entries.Count, thumbnails.Count);
        for (var index = 0; index < count; index++)
            _desktopMediaShots.Add((entries[index], thumbnails[index]));
        _desktopMediaLoaded = loaded;
        ShowDesktopMediaStageItem();
        if (count > 0)
            _ = UpgradeDesktopMediaStageThumbnailsAsync(gameId, entries.ToArray(), _desktopMediaCancellation?.Token ?? _exitCancellation.Token);
    }

    private async Task UpgradeDesktopMediaStageThumbnailsAsync(long gameId, GameMediaEntry[] entries, CancellationToken token)
    {
        var service = _mediaGalleryService;
        if (service is null) return;
        for (var index = 0; index < entries.Length; index++)
        {
            if (token.IsCancellationRequested || _viewModel.SelectedGame?.Id != gameId || _desktopMediaStage is null) return;
            try
            {
                var path = await service.GetThumbnailPathAsync(entries[index].Asset, 900, token);
                if (token.IsCancellationRequested || _viewModel.SelectedGame?.Id != gameId) return;
                if (LoadGalleryBitmap(path, 900) is not { } picture) continue;
                var slot = _desktopMediaShots.FindIndex(item => item.Entry.Asset.Id == entries[index].Asset.Id);
                if (slot >= 0)
                {
                    _desktopMediaShots[slot] = (entries[index], picture);
                    if (_desktopMediaPicture is not null && !_desktopMediaHasTrailer && _desktopMediaIndex == slot
                        || _desktopMediaHasTrailer && _desktopMediaIndex - 1 == slot)
                        ShowDesktopMediaStageItem();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        }
    }

    private void RefreshDesktopMediaStage()
    {
        StopDesktopMediaStageTrailer();
        if (_desktopMediaStage is not { IsLoaded: true, IsVisible: true } || !IsVisible || WindowState == WindowState.Minimized
            || _viewModel.SelectedGame is not { } game
            || _viewModel.IsLibraryHome || _viewModel.SelectedPageIndex != 0 || _controllerWindow is not null)
        {
            _desktopMediaGameId = null;
            return;
        }

        var changedGame = _desktopMediaGameId != game.Id;
        _desktopMediaGameId = game.Id;
        if (changedGame)
        {
            _desktopMediaNavigated = false;
            _desktopMediaIndex = 0;
            _desktopMediaLoaded = _desktopGalleryEntries.Count > 0;
            if (_desktopMediaShots.Count == 0 && _desktopGalleryEntries.Count > 0)
            {
                foreach (var entry in _desktopGalleryEntries)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Asset.LocalPath) && LoadGalleryBitmap(entry.Asset.LocalPath, 600) is { } pic)
                        _desktopMediaShots.Add((entry, pic));
                }
            }
        }

        if (_desktopMediaBackdrop is not null)
        {
            _desktopMediaBackdrop.Source = game.HeroArtworkSource is { } hero && LoadGalleryBitmap(hero, 900) is { } heroPicture
                ? heroPicture
                : null;
        }

        ShowDesktopMediaStageItem();

        if (_hoverCard is not null) return;

        var cancellation = _desktopMediaCancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        if (_steamTrailerPlaybackService is { } playback && !_desktopMediaSubscribed)
        {
            playback.PreviewVisibilityChanged += DesktopMediaTrailerVisibilityChanged;
            _desktopMediaSubscribed = true;
        }
        var copy = _viewModel.SelectedGameCopy
            ?? game.SourceCopies.FirstOrDefault(item => item.Store == "Steam" && !item.IsRetired)
            ?? game.SourceCopies.FirstOrDefault(item => !item.IsRetired);
        _ = PlayDesktopMediaStageTrailerAsync(game, copy, cancellation.Token);
    }

    private void StopDesktopMediaStageTrailer()
    {
        var cancellation = _desktopMediaCancellation;
        _desktopMediaCancellation = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        cancellation?.Dispose();
        if (_desktopMediaSubscribed && _steamTrailerPlaybackService is { } playback)
            playback.PreviewVisibilityChanged -= DesktopMediaTrailerVisibilityChanged;
        _desktopMediaSubscribed = false;
        if (_desktopMediaTrailerSurface is not null || _desktopMediaHasTrailer)
        {
            if (_hoverCard is null)
                _steamTrailerPlaybackService?.StopTrailerStream(previewOnly: true);
            if (_desktopMediaYouTube)
                _youtubeTrailerEmbedService?.Stop();
        }
        if (_desktopMediaTrailerHost is not null && _desktopMediaTrailerSurface is not null
            && ReferenceEquals(_desktopMediaTrailerHost.Child, _desktopMediaTrailerSurface))
        {
            if (_desktopMediaTrailerSurface is MediaElement localSnap)
            {
                try { localSnap.Stop(); localSnap.Close(); } catch { }
            }
            _desktopMediaTrailerHost.Child = null;
        }
        _desktopMediaTrailerSurface = null;
        _desktopMediaHasTrailer = false;
        _desktopMediaYouTube = false;
        _desktopMediaAudioEnabled = false;
        UpdateDesktopMediaAudioButton();
        if (_desktopMediaStage is not null) ShowDesktopMediaStageItem();
    }

    private void DesktopMediaTrailerVisibilityChanged(bool visible)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => DesktopMediaTrailerVisibilityChanged(visible)));
            return;
        }
        if (_hoverCard is not null || _desktopMediaStage is null || _desktopMediaYouTube) return;
        SetDesktopMediaStageTrailer(visible && _desktopMediaTrailerSurface is not null);
    }

    private void SetDesktopMediaStageTrailer(bool available)
    {
        if (available == _desktopMediaHasTrailer) return;
        _desktopMediaHasTrailer = available;
        if (available) _desktopMediaIndex = _desktopMediaNavigated ? _desktopMediaIndex + 1 : 0;
        else _desktopMediaIndex = Math.Max(0, _desktopMediaIndex - 1);
        ShowDesktopMediaStageItem();
    }

    private async Task PlayDesktopMediaStageTrailerAsync(Game game, GameCopy? copy, CancellationToken token)
    {
        var playback = _steamTrailerPlaybackService;
        if (playback is null) return;
        try
        {
            await Task.Delay(250, token);
            if (token.IsCancellationRequested || _hoverCard is not null || _desktopMediaStage is null
                || _viewModel.IsLibraryHome || _viewModel.SelectedPageIndex != 0 || _viewModel.SelectedGame?.Id != game.Id) return;

            // Play local retro Video Snap (.mp4/.webm) offline if configured on an emulated copy
            if (copy is { Store: "Emulador" })
            {
                var extras = await _store.GetRomGameExtrasAsync(copy.Id, token);
                if (!string.IsNullOrWhiteSpace(extras?.VideoSnapPath) && File.Exists(extras.VideoSnapPath)
                    && !token.IsCancellationRequested && _desktopMediaTrailerHost is { } snapHost)
                {
                    var snapMedia = new MediaElement
                    {
                        Source = new Uri(System.IO.Path.GetFullPath(extras.VideoSnapPath), UriKind.Absolute),
                        LoadedBehavior = MediaState.Manual,
                        UnloadedBehavior = MediaState.Close,
                        Stretch = Stretch.UniformToFill,
                        IsMuted = !_desktopMediaAudioEnabled,
                        Volume = _desktopMediaAudioEnabled ? 0.6 : 0.0
                    };
                    snapMedia.MediaEnded += (_, _) =>
                    {
                        try { snapMedia.Position = TimeSpan.Zero; snapMedia.Play(); } catch { }
                    };
                    _desktopMediaTrailerSurface = snapMedia;
                    snapHost.Child = snapMedia;
                    snapMedia.Play();
                    SetDesktopMediaStageTrailer(true);
                    return;
                }
            }

            var settings = await _viewModel.MediaPolicy.LoadAsync(token);
            if (token.IsCancellationRequested || _hoverCard is not null) return;
            var canStream = settings.Trailers.NetworkMode == MediaNetworkMode.OnSelection && settings.Trailers.AllowStreaming;
            var resolvedAppId = DesktopSteamAppId(game);
            var appIdText = copy?.Store == "Steam"
                ? copy.ExternalId
                : resolvedAppId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? game.MediaSteamAppId;
            var canPlaySteam = canStream || (appIdText is not null && await playback.HasCachedTrailerAsync(game.Id, appIdText, token));
            if (token.IsCancellationRequested || _hoverCard is not null) return;

            bool played = false;
            if (canPlaySteam && (copy?.Store == "Steam" || game.CanUseSteamMediaFallback))
                played = await playback.PlayAsync(game, copy, this, MediaRequestTrigger.Selection, preview: true, token);
            else if (canStream && resolvedAppId is > 0)
                played = await playback.PlayAppPreviewAsync(resolvedAppId.Value, game.Title, this, token);

            if (!played && !token.IsCancellationRequested && _hoverCard is null)
                await PlayDesktopMediaYouTubeTrailerAsync(game, copy, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested && _hoverCard is null)
                await PlayDesktopMediaYouTubeTrailerAsync(game, copy, token);
        }
    }

    private async Task PlayDesktopMediaYouTubeTrailerAsync(Game game, GameCopy? copy, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || _hoverCard is not null) return;
            if (_steamTrailerPlaybackService is { } playback
                && await playback.PlayYouTubePreviewAsync(game, this, token)) return;

            var embed = _youtubeTrailerEmbedService;
            var gallery = _mediaGalleryService;
            if (embed is null || gallery is null || _desktopMediaTrailerHost is null || _hoverCard is not null) return;
            if (!await embed.HasConsentAsync(token) || !embed.HasApiKey) return;
            var candidates = await gallery.GetIgdbTrailerCandidatesAsync(game.Id, copy?.Id, MediaRequestTrigger.Selection, token);
            if (token.IsCancellationRequested || candidates.Count == 0 || _hoverCard is not null) return;
            var selected = await embed.FindEmbeddableCandidateAsync(candidates, token);
            if (selected is null || token.IsCancellationRequested || _desktopMediaTrailerHost is null || _hoverCard is not null) return;
            _desktopMediaYouTube = true;
            if (await embed.PlayAsync(selected, _desktopMediaTrailerHost, autoplay: true, token, muted: true) && !token.IsCancellationRequested)
                SetDesktopMediaStageTrailer(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.GameMediaStage", "MainWindow.GameMediaStage suppressed exception", diagnosticError); }
    }

    private int DesktopMediaItemCount => (_desktopMediaHasTrailer ? 1 : 0) + _desktopMediaShots.Count;

    private void StepDesktopMediaItem(int step)
    {
        var count = DesktopMediaItemCount;
        if (count < 2) return;
        _desktopMediaNavigated = true;
        _desktopMediaIndex = (_desktopMediaIndex + step + count) % count;
        ShowDesktopMediaStageItem();
    }

    private void ShowDesktopMediaStageItem()
    {
        if (_desktopMediaStage is null || _desktopMediaTrailerHost is null || _desktopMediaPicture is null
            || _desktopMediaStatus is null || _desktopMediaPrev is null || _desktopMediaNext is null
            || _desktopMediaAudioButton is null || _desktopMediaDots is null) return;

        var count = DesktopMediaItemCount;
        _desktopMediaIndex = count == 0 ? 0 : Math.Clamp(_desktopMediaIndex, 0, count - 1);
        var onTrailer = _desktopMediaHasTrailer && _desktopMediaIndex == 0;
        _desktopMediaTrailerHost.Visibility = onTrailer ? Visibility.Visible : Visibility.Hidden;
        _desktopMediaAudioButton.Visibility = onTrailer ? Visibility.Visible : Visibility.Collapsed;
        if (!onTrailer && _desktopMediaAudioEnabled)
        {
            if (_desktopMediaYouTube) _youtubeTrailerEmbedService?.MutePreviewAudio(_desktopMediaTrailerHost);
            else _steamTrailerPlaybackService?.SetPreviewAudioEnabled(false);
            _desktopMediaAudioEnabled = false;
            UpdateDesktopMediaAudioButton();
        }
        var shot = onTrailer || _desktopMediaShots.Count == 0 ? -1 : _desktopMediaIndex - (_desktopMediaHasTrailer ? 1 : 0);
        _desktopMediaPicture.Source = shot >= 0 ? _desktopMediaShots[shot].Picture : null;
        _desktopMediaPicture.Visibility = shot >= 0 ? Visibility.Visible : Visibility.Hidden;
        _desktopMediaPicture.Cursor = shot >= 0 ? Cursors.Hand : null;
        _desktopMediaStatus.Text = count > 0 ? "" : LocalizationService.TranslateKey(_desktopMediaLoaded ? "GameHoverNoMedia" : "GameHoverLoading");
        _desktopMediaStatus.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _desktopMediaPrev.Visibility = _desktopMediaNext.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _desktopMediaDots.Children.Clear();
        for (var index = 0; index < count && count > 1; index++)
        {
            var dot = new Rectangle
            {
                Width = index == _desktopMediaIndex ? 18 : 8,
                Height = 4,
                RadiusX = 2,
                RadiusY = 2,
                Margin = new Thickness(2, 0, 2, 0)
            };
            dot.SetResourceReference(Shape.FillProperty, index == _desktopMediaIndex ? "AccentBrush" : "LineBrush");
            _desktopMediaDots.Children.Add(dot);
        }
    }

    private void DesktopMediaPrev_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        StepDesktopMediaItem(-1);
    }

    private void DesktopMediaNext_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        StepDesktopMediaItem(1);
    }

    private void DesktopMediaPicture_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) =>
        e.Handled = OpenDesktopMediaStageScreenshot();

    private void DesktopMediaStage_KeyDown(object sender, KeyEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && e.Key == Key.Enter)
            e.Handled = OpenDesktopMediaStageScreenshot();
    }

    private bool OpenDesktopMediaStageScreenshot()
    {
        var shot = _desktopMediaIndex - (_desktopMediaHasTrailer ? 1 : 0);
        if (shot < 0 || shot >= _desktopMediaShots.Count || _desktopMediaStage is not { } opener) return false;
        var entries = _desktopMediaShots.Select(item => item.Entry).ToArray();
        OpenDesktopGalleryViewer(entries, shot, opener);
        return true;
    }

    private async void DesktopMediaAudio_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_desktopMediaStage is not { } stage || _desktopMediaTrailerHost is not { } host
            || _desktopMediaAudioButton is not { } button || !_desktopMediaHasTrailer || _desktopMediaIndex != 0) return;
        var enabled = !_desktopMediaAudioEnabled;
        if (_desktopMediaYouTube)
        {
            if (_youtubeTrailerEmbedService is not { } embed) return;
            button.IsEnabled = false;
            try
            {
                if (enabled)
                {
                    if (!await embed.EnablePreviewAudioAsync(host, _viewModel.Audio)) return;
                    if (!ReferenceEquals(_desktopMediaStage, stage)) return;
                }
                else embed.MutePreviewAudio(host);
            }
            catch (Exception error)
            {
                AppDiagnosticsLog.Warning("MediaStage", "Failed to toggle trailer preview audio", error);
                return;
            }
            finally { button.IsEnabled = true; }
        }
        else if (_desktopMediaTrailerSurface is MediaElement localSnapAudio)
        {
            localSnapAudio.IsMuted = !enabled;
            localSnapAudio.Volume = enabled ? 0.6 : 0.0;
        }
        else _steamTrailerPlaybackService?.SetPreviewAudioEnabled(enabled);

        _desktopMediaAudioEnabled = enabled;
        UpdateDesktopMediaAudioButton();
    }

    private void MuteDesktopMediaStageAudio()
    {
        if (!_desktopMediaAudioEnabled) return;
        if (_desktopMediaYouTube && _desktopMediaTrailerHost is not null) _youtubeTrailerEmbedService?.MutePreviewAudio(_desktopMediaTrailerHost);
        else if (_desktopMediaTrailerSurface is MediaElement localSnapMute) { localSnapMute.IsMuted = true; localSnapMute.Volume = 0.0; }
        else _steamTrailerPlaybackService?.SetPreviewAudioEnabled(false);
        _desktopMediaAudioEnabled = false;
        UpdateDesktopMediaAudioButton();
    }

    private void UpdateDesktopMediaAudioButton()
    {
        if (_desktopMediaAudioButton is not { } button) return;
        var icon = ControllerIcons.Create(_desktopMediaAudioEnabled ? "Unmuted" : "Muted", 18);
        icon.Stroke = Brushes.White;
        button.Content = icon;
        var label = LocalizationService.Translate(_desktopMediaAudioEnabled ? "Mute" : "Unmute");
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
    }
}
