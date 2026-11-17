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

    private void InitializePersonalCaptures()
    {
        _personalMediaCatalog = new PersonalMediaCatalogService(_store);
        _videoPlaybackService = new VideoPlaybackService(_viewModel.Audio);
        _steamTrailerPlaybackService = new SteamTrailerPlaybackService(_store, _viewModel.MediaPolicy,
            _viewModel.MediaJobs, _videoPlaybackService);
        _youtubeTrailerEmbedService = new YouTubeTrailerEmbedService(_store, _viewModel.MediaPolicy,
            System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_store.DatabasePath))!);
        _personalCapturesView = new PersonalCapturesView(_store, _personalMediaCatalog, PlayPersonalVideoAsync);
        _personalCapturesTab = new TabItem { Content = _personalCapturesView };
        MainPages.Items.Add(_personalCapturesTab);
        MainPages.SelectionChanged += PersonalCaptures_SelectionChanged;
        _viewModel.PropertyChanged += PersonalVideoViewModel_PropertyChanged;
        _viewModel.GameLaunchStarting += GameLaunchStarting;
        InitializeAudioIntegration();
        AddDesktopCapturesNavigation();
    }

    private Task PlayPersonalVideoAsync(MediaAsset selected, IReadOnlyList<MediaAsset> collection) =>
        _videoPlaybackService?.PlayAsync(selected, collection, this) ?? Task.CompletedTask;

    private void PersonalVideoViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Profile))
        {
            _steamTrailerPlaybackService?.StopTrailerStream();
            _videoPlaybackService?.Close();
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
