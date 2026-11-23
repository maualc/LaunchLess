using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private PersonalMediaCatalogService? _personalMediaCatalog;
    private VideoPlaybackService? _videoPlaybackService;
    private SteamTrailerPlaybackService? _steamTrailerPlaybackService;
    private YouTubeTrailerEmbedService? _youtubeTrailerEmbedService;
    private PersonalCapturesView? _personalCapturesView;
    private TabItem? _personalCapturesTab;
    private Button? _personalCapturesNavigationButton;
    private TextBlock? _personalCapturesNavigationLabel;
    private CaptureLightboxWindow? _captureLightbox;
    private Border? _captureViewerBackdrop;

    private void InitializePersonalCaptures()
    {
        _personalMediaCatalog = new PersonalMediaCatalogService(_store);
        _videoPlaybackService = new VideoPlaybackService(_viewModel.Audio);
        _steamTrailerPlaybackService = new SteamTrailerPlaybackService(_store, _viewModel.MediaPolicy,
            _viewModel.MediaJobs, _videoPlaybackService);
        _youtubeTrailerEmbedService = new YouTubeTrailerEmbedService(_store, _viewModel.MediaPolicy,
            System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_store.DatabasePath))!);
        _personalCapturesView = new PersonalCapturesView(_store, _personalMediaCatalog, OpenPersonalCaptureAsync);
        _personalCapturesTab = new TabItem { Content = _personalCapturesView };
        MainPages.Items.Add(_personalCapturesTab);
        MainPages.SelectionChanged += PersonalCaptures_SelectionChanged;
        _viewModel.PropertyChanged += PersonalVideoViewModel_PropertyChanged;
        _viewModel.GameLaunchStarting += GameLaunchStarting;
        InitializeAudioIntegration();
        AddDesktopCapturesNavigation();
    }

    private Task OpenPersonalCaptureAsync(PersonalCaptureOpenRequest request)
    {
        if (request.Selected.Kind == GameMediaKind.PersonalClip)
            return PlayPersonalVideoCinemaAsync(request);
        OpenPersonalImageCinema(request);
        return Task.CompletedTask;
    }

    private async Task PlayPersonalVideoCinemaAsync(PersonalCaptureOpenRequest request)
    {
        if (_videoPlaybackService is null) return;
        CloseCaptureLightbox();
        var clips = request.AllItems
            .Where(asset => asset.Kind == GameMediaKind.PersonalClip && asset.Availability == MediaAvailability.LocalReady)
            .ToArray();
        var bounds = DesktopCaptureViewerBounds();
        var backdrop = ShowCaptureViewerBackdrop(() => _videoPlaybackService?.Close());
        try
        {
            await _videoPlaybackService.PlayAsync(request.Selected, clips, this, window =>
            {
                if (bounds is { } area) window.UseBounds(area);
                window.CaptionProvider = request.CaptionProvider;
                window.NeighbourAvailable = (asset, direction) => FindCaptureNeighbour(request.AllItems, asset, direction) is not null;
                window.NavigateNeighbour = (asset, direction) => NavigateDesktopCaptureVideoAsync(window, request, asset, direction);
                window.Closed += (_, _) => HideCaptureViewerBackdrop(backdrop);
            }, cinemaMode: true);
        }
        catch
        {
            HideCaptureViewerBackdrop(backdrop);
            throw;
        }
    }

    private void OpenPersonalImageCinema(PersonalCaptureOpenRequest request)
    {
        _videoPlaybackService?.Close();
        CloseCaptureLightbox();
        var bounds = DesktopCaptureViewerBounds();
        CaptureLightboxWindow? lightbox = null;
        var backdrop = ShowCaptureViewerBackdrop(() => lightbox?.Close());
        lightbox = new CaptureLightboxWindow(request.Selected)
        {
            Owner = this,
            CaptionProvider = request.CaptionProvider,
            NeighbourProvider = (asset, direction) => FindCaptureNeighbour(request.AllItems, asset, direction),
            NavigateToClip = clip => PlayPersonalVideoCinemaAsync(request with { Selected = clip })
        };
        if (bounds is { } area) lightbox.UseBounds(area);
        _captureLightbox = lightbox;
        lightbox.Closed += (_, _) =>
        {
            if (ReferenceEquals(_captureLightbox, lightbox)) _captureLightbox = null;
            HideCaptureViewerBackdrop(backdrop);
        };
        lightbox.Show();
    }

    private async Task NavigateDesktopCaptureVideoAsync(VideoPlayerWindow window, PersonalCaptureOpenRequest request, MediaAsset current, int direction)
    {
        var target = FindCaptureNeighbour(request.AllItems, current, direction);
        if (target is null) return;
        if (target.Kind == GameMediaKind.PersonalClip)
        {
            var playlistIndex = window.IndexOfAsset(target.Id);
            if (playlistIndex >= 0) await window.MoveToIndexAsync(playlistIndex);
            return;
        }
        window.Close();
        await Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded) return;
            OpenPersonalImageCinema(request with { Selected = target });
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static MediaAsset? FindCaptureNeighbour(IReadOnlyList<MediaAsset> items, MediaAsset current, int direction)
    {
        var index = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].Id, current.Id, StringComparison.Ordinal)) { index = i; break; }
        }
        if (index < 0) return null;
        for (var candidate = index + direction; candidate >= 0 && candidate < items.Count; candidate += direction)
        {
            var asset = items[candidate];
            if (asset.Availability != MediaAvailability.LocalReady) continue;
            if (asset.Kind == GameMediaKind.PersonalClip && !VideoPlaybackMediaResolver.TryApprove(asset, out _, out _)) continue;
            return asset;
        }
        return null;
    }

    private Rect? DesktopCaptureViewerBounds()
    {
        if (Content is not FrameworkElement root || root.ActualWidth < 480 || root.ActualHeight < 320
            || PresentationSource.FromVisual(root) is not { } source) return null;
        const double share = 0.84;
        const double aspect = 16d / 9d;
        var width = Math.Min(root.ActualWidth * share, root.ActualHeight * share * aspect);
        var height = width / aspect;
        var corner = root.PointToScreen(new Point((root.ActualWidth - width) / 2d, (root.ActualHeight - height) / 2d));
        var scaled = source.CompositionTarget.TransformFromDevice.Transform(corner);
        return new Rect(scaled, new Size(width, height));
    }

    private Border ShowCaptureViewerBackdrop(Action dismiss)
    {
        if (_captureViewerBackdrop is not null && Content is Grid existingRoot)
            existingRoot.Children.Remove(_captureViewerBackdrop);
        var backdrop = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(196, 0, 0, 0)),
            Tag = "desktop-capture-backdrop"
        };
        Grid.SetRowSpan(backdrop, 2);
        Panel.SetZIndex(backdrop, 999);
        backdrop.MouseLeftButtonDown += (_, e) => { dismiss(); e.Handled = true; };
        if (Content is Grid root) root.Children.Add(backdrop);
        _captureViewerBackdrop = backdrop;
        return backdrop;
    }

    private void HideCaptureViewerBackdrop(Border backdrop)
    {
        if (Content is Grid root) root.Children.Remove(backdrop);
        if (ReferenceEquals(_captureViewerBackdrop, backdrop)) _captureViewerBackdrop = null;
    }

    private void CloseCaptureLightbox()
    {
        var lightbox = _captureLightbox;
        _captureLightbox = null;
        if (lightbox is { IsVisible: true }) lightbox.Close();
    }

    private void PersonalVideoViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Profile))
        {
            _steamTrailerPlaybackService?.StopTrailerStream();
            _videoPlaybackService?.Close();
            CloseCaptureLightbox();
        }
        else if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameCopy))
            _steamTrailerPlaybackService?.StopTrailerStream();
    }

    private void GameLaunchStarting(object? sender, EventArgs e) => _steamTrailerPlaybackService?.StopTrailerStream();

    private void AddDesktopCapturesNavigation()
    {
        if (DesktopSidebar.Child is not Grid sidebar) return;
        var sections = sidebar.Children.OfType<StackPanel>().FirstOrDefault();
        if (sections is null) return;
        var capturesStyle = new Style(typeof(Button), (Style)FindResource("DesktopSectionButton"));
        capturesStyle.Triggers.Add(new DataTrigger
        {
            Binding = new Binding(nameof(MainViewModel.SelectedPageIndex)),
            Value = 7,
            Setters =
            {
                new Setter(Control.ForegroundProperty, new DynamicResourceExtension("AccentBrush")),
                new Setter(Control.BackgroundProperty, new DynamicResourceExtension("SelectedBrush"))
            }
        });
        var button = new Button
        {
            Style = capturesStyle,
            Command = _viewModel.NavigateCommand,
            CommandParameter = 7
        };
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M3,3 H21 V21 H3 Z M7,17 L11,12 L14,15 L17,10 L21,16 M8,8 H8.1"),
            Width = 20, Height = 20, Stretch = Stretch.Uniform, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round
        };
        icon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = button });
        content.Children.Add(icon);
        var label = new TextBlock
        {
            Text = LocalizationService.Translate("Captures"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(label, 1); content.Children.Add(label);
        button.Content = content;
        sections.Children.Add(button);
        _personalCapturesNavigationButton = button;
        _personalCapturesNavigationLabel = label;
        RefreshDesktopCapturesNavigationLocalization();
    }

    private void RefreshDesktopCapturesNavigationLocalization()
    {
        if (_personalCapturesNavigationButton is null || _personalCapturesNavigationLabel is null) return;
        var title = LocalizationService.Translate("Captures");
        _personalCapturesNavigationLabel.Text = title;
        AutomationProperties.SetName(_personalCapturesNavigationButton, title);
        ToolTipService.SetToolTip(_personalCapturesNavigationButton, title);
    }

    private void PersonalCaptures_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, MainPages) && _viewModel.SelectedPageIndex == 7 && _personalCapturesView is not null)
            _ = _personalCapturesView.RefreshFromNavigationAsync();
    }

    private void DisposePersonalCaptures()
    {
        MainPages.SelectionChanged -= PersonalCaptures_SelectionChanged;
        _viewModel.PropertyChanged -= PersonalVideoViewModel_PropertyChanged;
        _viewModel.GameLaunchStarting -= GameLaunchStarting;
        DisposeAudioIntegration();
        _steamTrailerPlaybackService?.Dispose();
        _steamTrailerPlaybackService = null;
        _youtubeTrailerEmbedService?.Dispose();
        _youtubeTrailerEmbedService = null;
        _videoPlaybackService?.Dispose();
        _videoPlaybackService = null;
        CloseCaptureLightbox();
        if (_personalCapturesView is not null)
        {
            _personalCapturesView.Dispose();
            _personalCapturesView = null;
        }
        if (_personalMediaCatalog is not null)
        {
            _personalMediaCatalog.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _personalMediaCatalog = null;
        }
    }
}
