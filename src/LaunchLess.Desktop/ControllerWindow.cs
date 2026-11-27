using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

// Presentation-only window. The desktop application continues to own all services.
public sealed partial class ControllerWindow : Window
{
    private sealed record ControllerViewPosition(string? StableGameId, int PreviousIndex, int Page, double ScrollOffset, ControllerFilter Filter);
    private static readonly string[] NavigationSections =
        ["Inicio", "Biblioteca", "Logros", "Ofertas", "Tiendas", "Descargas", "Capturas", "Navegador"];
    private const int HomeCoverSelectedSlot = 2;
    private const int HomeCoverTransitionDurationMs = 140;
    // The rail's tiles are 10% larger than before, and the selected tile ends 5% larger than before
    // (1.1 * 1.1 * 1.25 is about 1.05 * 1.1 * 1.3125).
    private const double HomeCoverSizeFactor = 1.1 * 1.1;
    private const double HomeCoverSelectionScale = 1.25;
    private const double HomeCoverDimOpacity = .16;
    public string SyncStatus { get; set; } = LocalizationService.Translate("Consulta el estado de sincronización en Conexiones.");
    private readonly LibraryStore _store;
    private readonly MainViewModel _vm;
    private readonly MediaGalleryService? _mediaGalleryService;
    private readonly PersonalMediaCatalogService? _personalMediaCatalog;
    private readonly VideoPlaybackService? _videoPlayback;
    private readonly SteamTrailerPlaybackService? _steamTrailerPlayback;
    private readonly YouTubeTrailerEmbedService? _youtubeTrailerEmbed;
    private readonly ControllerLibraryService _library;
    private readonly ControllerInputService _input;
    private readonly Action<int> _desktop;
    private readonly Action<string> _openOffer;
    private readonly Grid _root = new();
    private FrameworkElement? _headerNavigationBar;
    private Button? _achievementBackButton;
    private readonly DockPanel _shell = new() { Margin = new Thickness(40, 22, 40, 18), Visibility = Visibility.Hidden };
    private readonly Border _bodyViewport = new() { Padding = new Thickness(FocusOutlineClearance) };
    private readonly StackPanel _pageBody = new();
    // The viewport can show another page while Home keeps its controls and decoded artwork.
    private readonly StackPanel _homeBody = new();
    private StackPanel _body;
    private readonly StackPanel _libraryPager = new() { HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _bodyScroll = new() { Background = Brushes.Transparent, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Grid _contentHost = new();
    private readonly Grid _achievementSurface = new() { Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _achievementListScroll = new()
    { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly Image _screenTransitionGhost = new()
    { Visibility = Visibility.Collapsed, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private string? _presentedScreenKey;
    private int _screenTransitionGeneration;
    private bool _screenTransitionPending;
    private readonly Grid _storefrontRoot = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(-32, 0, -32, -18) };
    private readonly StorefrontBrowserView? _storefrontView;
    private readonly Grid _browserRoot = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(-32, 0, -32, -18) };
    private readonly StackPanel _utilities = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _homeInfo = new();
    private readonly WrapPanel _hints = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _notice = new() { FontSize = 19, TextWrapping = TextWrapping.Wrap };
    private readonly Border _headerSeparator = new() { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed };
    private readonly Border _footerSeparator = new() { Height = 1, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
    private readonly Image _outgoingGameBackground = new CenteredCropImage { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
    private readonly Image _background = new CenteredCropImage { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly Image _localBackground = new CenteredCropImage { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Canvas _ambientBackground = new() { IsHitTestVisible = false, ClipToBounds = true, Visibility = Visibility.Collapsed };
    private readonly Border _scrim = new() { IsHitTestVisible = false, Background = new LinearGradientBrush(new GradientStopCollection { new(Color.FromArgb(190, 0, 0, 0), 0), new(Color.FromArgb(100, 0, 0, 0), .5), new(Color.FromArgb(15, 0, 0, 0), 1) }, new Point(0, 1), new Point(1, 0)) };
    private readonly Border _artworkScrim = new() { IsHitTestVisible = false, Background = Brushes.Black };
    private readonly TextBlock _clock = new() { Foreground = Brushes.White, FontSize = 21, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 24, 12) };
    private readonly FileImageConverter _images = new();
    private readonly List<Button> _pageCovers = [];
    private readonly List<Button> _homeCovers = [];
    private List<Button> _covers;
    private readonly Dictionary<Button, Border> _homeCoverDimmers = [];
    private ScrollViewer? _homeGamesScrollViewer;
    private readonly Dictionary<string, Button> _navButtons = [];
    private GameSaveManagerWindow? _gameSaveWindow;
    private string _lastSignature = "";
    private readonly List<Action> _unwire = [];
    private List<Game> _games = [];
    private ControllerFilter _filter = new("current", "Biblioteca");
    private string _screen = "Inicio";
    private long? _focusedGame;
    private int _page, _generation;
    private bool _partial = true, _closed, _launching, _refreshing, _reducedMotion;
    private bool _libraryCompatibleOnly;
    private bool _startInConsole;
    private bool _returnShortcutEnabled = true;
    private bool _consolePaletteLinked = true;
    private string _consoleSurfacePalette = "charcoal";
    private string _consoleAccentPalette = "neutral";
    private string _consoleIconColor = "white";
    private string _consoleGridSize = "balanced";
    private string _ambientIntensity = "normal";
    private string _ambientMode = "game";
    private string _backgroundShading = "normal";
    private string _localBackgroundPath = "";
    private string _localBackgroundZoom = "1";
    private string _localBackgroundX = "0";
    private string _localBackgroundY = "0";
    private ImageSource? _localBackgroundImage;
    private IReadOnlyList<string> _navigationOrder = NavigationSections;
    private ControllerAppearanceDraft? _appearanceDraft;
    private ImageSource? _appearanceOriginalLocalImage;
    private const string HomeBackgroundPreferenceKey = "controller.background.homeMode";
    private const string LibraryCompatibleOnlyPreferenceKey = "controller.library.compatibleOnly";
    private string _homeBackgroundMode = "game";
    private ConsoleAccessibilitySettings _accessibilitySettings = new();
    private MediaSettingsSnapshot _mediaPolicySettings = MediaSettingsSnapshot.Defaults;
    private MediaStorageUsage? _mediaStorageUsage;
    private readonly SemaphoreSlim _settingsSave = new(1, 1);
    private string _settingsCategory = "";
    private string _settingsFocusId = "category-accessibility";
    private readonly Dictionary<string, double> _settingsScrollOffsets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _viewScrollOffsets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ControllerViewPosition> _viewPositions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ControllerFilter> _screenFilters = new(StringComparer.Ordinal);
    private ControllerViewPosition? _pendingViewPosition;
    private bool _accessibilityApplyQueued, _libraryViewportRefreshPending;
    private string? _downloadFocusTag;
    private string _labels = "automatic";
    private FrameworkElement? _modal;
    private IInputElement? _returnFocus;
    private readonly Stack<(FrameworkElement Modal, IInputElement? ReturnFocus)> _modalStack = new();
    private Game? _detail;
    private bool ShowingHome => _screen == "Inicio" && _detail is null;
    internal Func<bool> IsInGameOverlayOpen { get; set; } = () => false;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly CancellationTokenSource _discoveryCancellation = new();
    public ControllerWindow(LibraryStore store, MainViewModel vm, Action<int> desktop, Action<string> openOffer, StorefrontBrowserView? storefronts = null, bool playEntryAnimation = false, MediaGalleryService? mediaGalleryService = null, PersonalMediaCatalogService? personalMediaCatalog = null, VideoPlaybackService? videoPlayback = null, SteamTrailerPlaybackService? steamTrailerPlayback = null, YouTubeTrailerEmbedService? youtubeTrailerEmbed = null, long entryRequestedAt = 0, HttpMessageHandler? offersMediaHandler = null)
    {
        _body = _pageBody;
        _covers = _pageCovers;
        _offersMediaHandler = offersMediaHandler;
        _entryRequestedAt = entryRequestedAt == 0 ? System.Diagnostics.Stopwatch.GetTimestamp() : entryRequestedAt;
        _storefrontView = storefronts;
        _store = store; _vm = vm; _desktop = desktop; _openOffer = openOffer; _library = new(store); _mediaGalleryService = mediaGalleryService; _personalMediaCatalog = personalMediaCatalog; _videoPlayback = videoPlayback; _steamTrailerPlayback = steamTrailerPlayback; _youtubeTrailerEmbed = youtubeTrailerEmbed;
        InitializeControllerAudioIntegration();
        _vm.DeferAchievementPreparation = true;
        Closed += (_, _) => { DisposeQuickMusicPanel(); CancelConsoleAchievementPreparation(); _vm.DeferAchievementPreparation = false; _vm.Audio.LeaveConsole(); };
        if (_steamTrailerPlayback is not null) _steamTrailerPlayback.PreviewVisibilityChanged += HomeTrailerPreviewVisibilityChanged;
        if (_personalMediaCatalog is not null) _personalMediaCatalog.CatalogChanged += PersonalMediaCatalogChanged;
        if (_personalMediaCatalog is not null) _personalCaptureThumbnails = new PersonalMediaThumbnailService(store);
        Closed += (_, _) => { if (_personalMediaCatalog is not null) _personalMediaCatalog.CatalogChanged -= PersonalMediaCatalogChanged; if (_steamTrailerPlayback is not null) _steamTrailerPlayback.PreviewVisibilityChanged -= HomeTrailerPreviewVisibilityChanged; DisposeSteamTrailerPreview(); _youtubeTrailerEmbed?.Stop(); _videoPlayback?.Close(); };
        InitializeSteamTrailerPreview();
        _vm.MediaPolicy.Changed += MediaPolicy_Changed;
        _vm.MediaJobs.JobsChanged += MediaJobs_Changed;
        AttachFriends();
        _gameInstall = new(downloads: vm.Downloads);
        ApplyConsolePalette();
        AppearancePaletteService.Changed += DesktopPaletteChanged;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("/LaunchLess;component/Presentation/ConsoleStyles.xaml", UriKind.Relative) });
        Title = LocalizationService.Translate("LaunchLess · Modo consola"); WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual; FontSize = 24;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        DataContext = vm; Content = _root; _root.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        ToolTipService.SetIsEnabled(_root, false);
        _root.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((_, e) =>
        {
            if (!_closed && e.OriginalSource is DependencyObject element)
                ConsoleFontScaling.Apply(element, LibraryTextScale, _accessibilitySettings.BoldText);
        }), true);
        AddHandler(ToolTipService.ToolTipOpeningEvent, new ToolTipEventHandler((_, e) => e.Handled = true), true);
        _background.ImageFailed += BackgroundImageFailed;
        _root.Children.Add(_outgoingGameBackground); _root.Children.Add(_background); _root.Children.Add(_localBackground); _root.Children.Add(_ambientBackground); _root.Children.Add(_scrim); _root.Children.Add(_artworkScrim); _root.Children.Add(_gamePageScrim); _root.Children.Add(_shell);
        InitializeAmbientBackground();
        InitializeConsolePresentation();
        Panel.SetZIndex(_screenTransitionGhost, 90);
        _root.Children.Add(_screenTransitionGhost);
        InitializeNotifications();
        _footerSeparator.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        var footer = new StackPanel(); footer.Children.Add(_footerSeparator); footer.Children.Add(_notice); footer.Children.Add(_hints);
        DockPanel.SetDock(footer, Dock.Bottom); _shell.Children.Add(footer);
        DockPanel.SetDock(_libraryPager, Dock.Bottom); _shell.Children.Add(_libraryPager);
        var header = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        var headerLayout = new DockPanel();
        _searchButton = IconButton("Buscar", Search); _utilities.Children.Add(_searchButton);
        Button refreshButton = null!;
        refreshButton = IconButton("Actualizar", () => _ = Safe(async () =>
        {
            var icon = (FrameworkElement)refreshButton.Content;
            if (LoadingRotation.GetIsActive(icon)) return;
            LoadingRotation.SetIsActive(icon, true);
            try
            {
                if (_screen == "Ofertas") await RefreshControllerStoreAsync();
                else
                {
                    await _vm.RefreshAsync();
                    await ReloadAsync();
                }
            }
            finally { LoadingRotation.SetIsActive(icon, false); }
        }));
        _utilities.Children.Add(refreshButton);
        _quickMenuButton = IconButton("Menú", QuickMenu);
        _utilities.Children.Add(_quickMenuButton);
        _utilities.Children.Add(_clock);
        // The bar keeps its old overall width (88 px per section), but each
        // section is as wide as its label and the spare room is split into
        // equal gaps, so the space between neighbouring labels is constant.
        var nav = new Grid
        {
            Width = NavigationSections.Length * 88,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        foreach (var name in NavigationSections)
        {
            var button = IconButton(name, () => Go(name));
            SetClickSound(button, Services.Media.UiSound.Section);
            var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            FrameworkElement icon = ControllerIcons.Create(name, 23); icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ConsoleIconBrush");
            var title = NavigationSectionTitle(name);
            AutomationProperties.SetName(button, title);
            var label = new TextBlock { Text = title, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
            label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Foreground)) { Source = button });
            content.Children.Add(icon); content.Children.Add(label);
            button.Content = content;
            button.Width = double.NaN; button.MinWidth = 60; button.MinHeight = 70; button.Padding = new Thickness(8, 3, 8, 3);
            button.Margin = new Thickness(0, 0, 0, 8);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            _navButtons[name] = button;
        }
        LayoutNavigationButtons(nav, NavigationSections.Select(name => _navButtons[name]));
        var navigationBar = new DockPanel { LastChildFill = false, VerticalAlignment = VerticalAlignment.Center };
        _headerNavigationBar = navigationBar;
        _leftNavigationShoulder = NavigationShoulderHint(ConsoleControl.Previous);
        _rightNavigationShoulder = NavigationShoulderHint(ConsoleControl.Next);
        navigationBar.Children.Add(_leftNavigationShoulder);
        _navigationContent.Children.Add(nav); _navigationItems = nav;
        navigationBar.Children.Add(_navigationContent);
        navigationBar.Children.Add(_rightNavigationShoulder);
        DockPanel.SetDock(_utilities, Dock.Right); headerLayout.Children.Add(_utilities);
        _achievementBackButton = Button("Volver", Back);
        _achievementBackButton.Tag = "achievement-back";
        _achievementBackButton.MinWidth = 88;
        _achievementBackButton.MinHeight = 0;
        _achievementBackButton.Height = 48;
        _achievementBackButton.Padding = new Thickness(14, 0, 14, 0);
        _achievementBackButton.Margin = new Thickness(0, 0, 12, 12);
        _achievementBackButton.VerticalAlignment = VerticalAlignment.Top;
        _achievementBackButton.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_achievementBackButton, Dock.Left);
        headerLayout.Children.Add(_achievementBackButton);
        headerLayout.Children.Add(navigationBar);
        header.Children.Add(headerLayout);
        _headerSeparator.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        header.Children.Add(_headerSeparator);
        _headerOverlayHost = header;
        InitializeInlineSearch();
        DockPanel.SetDock(header, Dock.Top); _shell.Children.Add(header); _clock.Text = DateTime.Now.ToString("HH:mm");
        _bodyViewport.Child = _body;
        _bodyScroll.Content = _bodyViewport;
        _bodyViewport.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler((_, args) =>
            {
                if (_screen == "Perfil") args.Handled = true;
                // the page of a game glides through its own bands
                if (GamePageActive && _modal is null) args.Handled = true;
                // The row of pictures only needs its own horizontal scroll. Its reveal is asked for while the rail is still in place
                // and would push the whole page up; once the rail hides, the row sits fully in view.
                if (_screen == "Inicio" && _detail is null && args.TargetObject is Visual pictures
                    && (ReferenceEquals(pictures, _homeScreenshots) || _homeScreenshots.IsAncestorOf(pictures)))
                    args.Handled = true;
                if (_achievementPage && args.TargetObject is FrameworkElement target)
                {
                    args.Handled = true;
                    if (_modal is null) BringConsoleFocusIntoView(target);
                }
            }), true);
        _bodyScroll.ScrollChanged += (_, args) =>
        {
            if (_modal is null && _bodyScroll.Visibility == Visibility.Visible && _screen != "Ajustes")
                _viewScrollOffsets[CurrentScrollKey] = args.VerticalOffset;
            if (_screen == "Ajustes" && (args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0))
                UpdateControllerHints();
        };
        _bodyScroll.SizeChanged += BodyScroll_SizeChanged;
        _bodyScroll.SizeChanged += (_, _) => UpdateHomeBottomFade();
        _achievementListScroll.ScrollChanged += (_, _) =>
        {
            if (_achievementPage && _modal is null) _viewScrollOffsets[CurrentScrollKey] = _achievementListScroll.VerticalOffset;
            UpdateAchievementEdgeFade();
        };
        _achievementListScroll.SizeChanged += (_, _) => UpdateAchievementEdgeFade();
        _achievementListScroll.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler((_, args) =>
            {
                if (!_achievementPage || args.TargetObject is not FrameworkElement target) return;
                args.Handled = true;
                if (_modal is null) BringConsoleFocusIntoView(target);
            }), true);
        _contentHost.Children.Add(_achievementSurface);
        _contentHost.Children.Add(_bodyScroll); InitializeControllerStoreSurface(); InitializeControllerBrowserSurface(); _contentHost.Children.Add(_browserRoot); _shell.Children.Add(_contentHost);
        if (_storefrontView is not null)
        {
            _storefrontRoot.Children.Add(_storefrontView);
            _storefrontView.FocusNavigation += FocusStorefrontNavigation;
            _storefrontView.ControllerContentChanged += ScheduleAccessibilityAppearance;
        }
        _contentHost.Children.Add(_storefrontRoot);
        _input = new(SdlGamepadBackend.AcquireShared())
        {
            OwnsFocus = () => _videoPlayback?.IsWindowActive == true || IsActive && IsVisible && _entryOverlay is null,
            SuppressBackgroundReturn = () => IsInGameOverlayOpen(),
            FastHorizontalNavigation = () => _modal is null && _screen == "Inicio" && _detail is null
                && IsHomeRailItem(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)
        };
        _notice.Foreground = Brushes.White;
        UpdateControllerHints();
        InitializeInputMode();
        _input.BackgroundReturnRequested += BringLauncherToFront;
        _input.DeviceChanged += ControllerDeviceChanged;
        _input.Sampled += ControllerBrowserSampled;
        _input.Sampled += ControllerProfileSampled;
        _input.Sampled += ControllerStoreSampled;
        _input.Sampled += ControllerGamePageSampled;
        _input.Sampled += StorefrontSampled;
        InitializeIdleScreen();
        PreviewKeyDown += KeyInput;
        SizeChanged += (_, _) => { if (_games.Count > 0 && _modal is null && (_detail is not null || (_screen is "Inicio" or "Biblioteca" or "Ofertas" or "Perfil" or "Ajustes" or "Logros" or ActivityScreen or SurpriseScreen or NewsScreen or FriendsScreen))) Render(); };
        Activated += async (_, _) =>
        {
            if (_loadingScreen is not null || _consoleProfileEntryRequired) return;
            await Safe(async () =>
            {
                if (_detail is { } previous)
                {
                    await _vm.RefreshAsync();
                    _detail = (await _library.LoadForConsoleAsync(_partial, _filter, _libraryCompatibleOnly)).FirstOrDefault(g => g.Id == previous.Id);
                    Render();
                }
                else await ReloadAsync();
            });
        };
        _vm.PropertyChanged += VmChanged;
        _vm.ActionWarningRequested += VmActionWarningRequested;
        _vm.SimilarGames.CollectionChanged += SimilarGames_CollectionChanged;
        _vm.NewsArticles.CollectionChanged += NewsArticles_CollectionChanged;
        InitializeHomeTiles();
        _vm.GameLauncher.LaunchChanged += LauncherLaunchChanged;
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        _vm.DownloadJobs.CollectionChanged += DownloadJobs_CollectionChanged;
        _vm.Downloads.JobChanged += DownloadQueue_JobChanged;
        _refresh.Tick += async (_, _) => { _clock.Text = DateTime.Now.ToString("HH:mm"); if (IsActive && _modal is null && _detail is null && _screen is "Inicio" or "Biblioteca") await Safe(ReloadAsync); };
        SourceInitialized += (_, _) => SetMonitor(Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle));
        _vm.Games.CollectionChanged += LoadingLibraryChanged;
        Closed += (_, _) => _vm.Games.CollectionChanged -= LoadingLibraryChanged;
        InitializeLoadingScreen();
        Loaded += async (_, _) => await RunConsoleEntryAsync(playEntryAnimation);
        Closed += (_, _) =>
        {
            _loadingCancellation?.Cancel();
            _firstHomeReady.TrySetResult();
            _loadingPresented.TrySetCanceled();
            ++_screenTransitionGeneration;
            PageTransitions.Reset(_contentHost);
            PageTransitions.Reset(_screenTransitionGhost);
            _screenTransitionGhost.Source = null;
            DiscardControllerAppearanceDraft();
            CancelActiveConsoleSpeedTests();
            FinishEntryAnimation();
            _input.Sampled -= StorefrontSampled;
            if (_storefrontView is not null)
            {
                _storefrontView.FocusNavigation -= FocusStorefrontNavigation;
                _storefrontView.ControllerContentChanged -= ScheduleAccessibilityAppearance;
                _storefrontView.Deactivate(); _storefrontRoot.Children.Remove(_storefrontView);
            }
            _closed = true; CancelSurpriseSpin(); _launchLifetime?.Dispose(); RemoveLaunchOverlay(); AppearancePaletteService.Changed -= DesktopPaletteChanged; _vm.MediaPolicy.Changed -= MediaPolicy_Changed; _vm.MediaJobs.JobsChanged -= MediaJobs_Changed; _vm.GameLauncher.LaunchChanged -= LauncherLaunchChanged; _vm.SimilarGames.CollectionChanged -= SimilarGames_CollectionChanged; _vm.NewsArticles.CollectionChanged -= NewsArticles_CollectionChanged; StopHomeCoverFocusFollow(); StopHomeCoverScrollAnimation(); StopHomeStripFollow(); StopActivityFollow(); StopNewsFollow(); ClearHomeScreenshotShimmers(); ++_generation; _refresh.Stop(); StopAmbientBackground(); StopControllerStoreExpiryTimer(); SaveBrowserSession(); DisposeControllerBrowser(); _input.Sampled -= ControllerBrowserSampled; _input.Sampled -= ControllerProfileSampled; _input.Sampled -= ControllerStoreSampled; _input.BackgroundReturnRequested -= BringLauncherToFront; _input.DeviceChanged -= ControllerDeviceChanged; _input.Dispose(); _vm.PropertyChanged -= VmChanged; _vm.ActionWarningRequested -= VmActionWarningRequested; _vm.DownloadJobs.CollectionChanged -= DownloadJobs_CollectionChanged; _vm.Downloads.JobChanged -= DownloadQueue_JobChanged;
            _achievementSummaryCancellation?.Cancel();
            _vm.ControllerOfferCatalogChanged -= ControllerOfferCatalogChanged;
            _discoveryCancellation.Cancel();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
            ClearBindings(); Mouse.OverrideCursor = null;
        };
    }
    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() => SetMonitor(Forms.Screen.AllScreens.FirstOrDefault(s => s.Bounds.Contains((int)Left, (int)Top)) ?? Forms.Screen.PrimaryScreen!)));
    private void SetMonitor(Forms.Screen screen)
    {
        _presentationMonitor = screen;
        WindowState = WindowState.Normal;
        var source = PresentationSource.FromVisual(this); var matrix = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var p = matrix.Transform(new Point(screen.Bounds.Left, screen.Bounds.Top));
        var size = matrix.Transform(new Vector(screen.Bounds.Width, screen.Bounds.Height));
        if (_entryWindowed)
        {
            var workOrigin = matrix.Transform(new Point(screen.WorkingArea.Left, screen.WorkingArea.Top));
            var workSize = matrix.Transform(new Vector(screen.WorkingArea.Width, screen.WorkingArea.Height));
            Width = Math.Min(680, workSize.X); Height = Math.Min(350, workSize.Y);
            Left = workOrigin.X + (workSize.X - Width) / 2;
            Top = workOrigin.Y + (workSize.Y - Height) / 2;
        }
        else { Left = p.X; Top = p.Y; Width = size.X; Height = size.Y; }
    }
    private void Fail(Exception error)
    {
        _notice.Text = LocalizationService.Translate(error.Message);
        PlayConsoleSound(Services.Media.UiSound.Alert);
    }
    private void ApplyConsolePalette()
    {
        if (!_consolePaletteLinked)
        {
            AppearancePaletteService.Apply(Resources, _accessibilitySettings.HighContrast || SystemParameters.HighContrast, _consoleSurfacePalette, _consoleAccentPalette);
            ApplyConsoleIconColor();
            _ambientVisual.RefreshTheme();
            return;
        }
        foreach (var key in new[]
        {
            "CanvasBrush", "SidebarBrush", "SurfaceBrush", "DetailSurfaceBrush", "RaisedBrush", "LineBrush",
            "TextBrush", "MutedBrush", "AccentBrush", "AccentTextBrush", "PlayBrush", "PlayTextBrush",
            "ErrorBrush", "HoverBrush", "SelectedBrush", "DownloadReadBrush", "DownloadWriteBrush"
        })
            Resources[key] = Application.Current.Resources[key];
        ApplyConsoleIconColor();
        _ambientVisual.RefreshTheme();
    }

    private static string NormalizeConsoleIconColor(string? value) => value is "accent" or "gray" or "blue" or "violet" or "green" or "amber" or "red" or "windows" ? value : "white";

    private void ApplyConsoleIconColor()
    {
        if (_accessibilitySettings.HighContrast || SystemParameters.HighContrast || _consoleIconColor == "white")
            Resources["ConsoleIconBrush"] = Brushes.White;
        else if (_consoleIconColor == "gray")
            Resources["ConsoleIconBrush"] = Brushes.Silver;
        else if (_consoleIconColor == "accent")
            Resources["ConsoleIconBrush"] = Resources["AccentBrush"];
        else
        {
            var palette = new ResourceDictionary();
            AppearancePaletteService.Apply(palette, false, accentPalette: _consoleIconColor);
            Resources["ConsoleIconBrush"] = palette["AccentBrush"];
        }
    }

    private void DesktopPaletteChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ApplyConsolePalette();
            _appliedConsoleHighContrast = null;
            ApplyAccessibilityAppearance();
        }));
    }

    private static string NormalizeConsoleGrid(string? value) => value is "more" or "large" ? value : "balanced";

    private bool UsesModernConsolePresentation => _screen != "Inicio" || _detail is not null || _achievementPage;
    private bool UsesModernConsoleFocusPresentation => UsesModernConsolePresentation || _modal is not null;

    private void ApplyConsoleShellPresentation()
    {
        var modern = UsesModernConsolePresentation;
        foreach (var button in _navButtons.Values)
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleTopNavigationButton(button, modern);
        foreach (var button in _utilities.Children.OfType<Button>())
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(button, modern);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(_browserAddress, modern);
        foreach (var button in _browserControls.Children.OfType<Button>())
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleButton(button, modern);
        if (_browserNewTabButton is not null)
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(_browserNewTabButton, modern);
        foreach (var tab in _browserTabs)
        {
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(tab.Selector, modern);
            foreach (var close in Descendants(tab.Selector).OfType<Button>())
                LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(close, modern);
        }
        if (_browserRetryButton is not null)
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleButton(_browserRetryButton, modern);
        if (modern)
        {
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(_browserStatusCard, true);
            _browserKeyboard.CornerRadius = new CornerRadius(0);
            _browserKeyboard.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
            _browserKeyboard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            _browserKeyboard.BorderThickness = new Thickness(1);
        }
        else
        {
            _browserStatusCard.ClearValue(FrameworkElement.StyleProperty);
            _browserStatusCard.CornerRadius = new CornerRadius(10);
            _browserKeyboard.ClearValue(FrameworkElement.StyleProperty);
            _browserKeyboard.CornerRadius = new CornerRadius(10);
            _browserKeyboard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            _browserKeyboard.BorderThickness = new Thickness(2);
        }
        var achievementDetail = _achievementPage && _detail is not null;
        if (_achievementBackButton is not null)
        {
            _achievementBackButton.Visibility = achievementDetail ? Visibility.Visible : Visibility.Collapsed;
            var label = LocalizationService.Translate("Volver");
            _achievementBackButton.Content = label;
            AutomationProperties.SetName(_achievementBackButton, label);
            ConsoleComponents.StyleButton(_achievementBackButton, modern);
        }
        if (_headerNavigationBar is not null)
            _headerNavigationBar.Visibility = achievementDetail ? Visibility.Collapsed : Visibility.Visible;
        // Activity, Surprise me and News are pages of their own: the whole bar at the top goes, and the page takes its room
        // (nor the line over the hints of the controls)
        var fullPage = IsHomeTileScreen(_screen) && _detail is null;
        var footerLine = modern && !fullPage ? Visibility.Visible : Visibility.Collapsed;
        var headerChanged = _headerOverlayHost is { } headerHost && (headerHost.Visibility == Visibility.Collapsed) != fullPage;
        if (headerChanged || _footerSeparator.Visibility != footerLine)
        {
            if (_headerOverlayHost is { } host) host.Visibility = fullPage ? Visibility.Collapsed : Visibility.Visible;
            _footerSeparator.Visibility = footerLine;
            // the page measures its height from what is left: the layout has to know the bar and the line are gone (or back) first
            _shell.UpdateLayout();
        }
        foreach (var control in _utilities.Children.OfType<UIElement>())
            control.Visibility = !achievementDetail || ReferenceEquals(control, _quickMenuButton)
                ? Visibility.Visible : Visibility.Collapsed;
        if (_quickMenuButton is not null)
            _quickMenuButton.Margin = achievementDetail ? new Thickness(18, 0, 24, 12) : new Thickness(0, 0, 10, 8);
        _headerSeparator.Visibility = modern && !achievementDetail ? Visibility.Visible : Visibility.Collapsed;
        UpdateAchievementEdgeFade();
    }

    private async Task DiscoverCompatibilityAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try { await _vm.RefreshControllerCompatibilityAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) Fail(error); }
        finally { if (!_closed && _detail is null && _modal is null) await Safe(ReloadAsync); }
    }
    private async Task Safe(Func<Task> action) { try { await action(); } catch (Exception error) { Fail(error); } }
    private Button Button(string label, Action action, bool translate = true)
    {
        var displayedLabel = translate ? LocalizationService.Translate(label) : label;
        var button = new Button { Content = displayedLabel, FontSize = 22, MinHeight = 56, Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 0, 12, 12) };
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleButton(button, UsesModernConsolePresentation);
        button.FocusVisualStyle = null;
        ToolTipService.SetIsEnabled(button, false);
        button.SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(button, displayedLabel);
        button.Click += (_, _) => { try { action(); } catch (Exception error) { Fail(error); } };
        button.GotKeyboardFocus += (_, _) => { BringConsoleFocusIntoView(button); MoveConsoleFocus(button); };
        if (BackSoundLabels.Contains(label)) SetClickSound(button, Services.Media.UiSound.Back);
        return button;
    }
    private Button AsyncButton(string label, Func<Task> action) => Button(label, () => _ = Safe(action));
    private Button RawButton(string label, Action action) => Button(label, action, translate: false);
    private Button RawAsyncButton(string label, Func<Task> action) => RawButton(label, () => _ = Safe(action));
    private Button IconButton(string name, Action action)
    {
        var button = Button(name, action);
        button.SetResourceReference(ForegroundProperty, "ConsoleIconBrush");
        var icon = ControllerIcons.Create(name);
        icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
        button.Content = icon;
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(button, UsesModernConsolePresentation);
        button.LostKeyboardFocus += (_, _) => button.BorderBrush = Brushes.Transparent;
        button.Width = 52; button.MinHeight = 48; button.Padding = new Thickness(12); button.Margin = new Thickness(0, 0, 10, 8); return button;
    }

    private Button CreateConsoleActionButton(string id, string title, string iconName, Action action)
    {
        var button = Button(title, action);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(button, UsesModernConsolePresentation);
        button.Tag = id;
        button.Margin = new Thickness(0);
        button.MinHeight = 72;
        button.Padding = new Thickness(16, 9, 16, 9);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;

        var icon = ControllerIcons.Create(iconName, 27);
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        var label = Text(title, 24);
        label.Margin = new Thickness(0);
        var arrow = Text("›", 34);
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        button.Content = LaunchLess.Desktop.Presentation.ConsoleComponents.CreateRowContent(icon, label, arrow);
        AutomationProperties.SetName(button, LocalizationService.Translate(title));
        return button;
    }

    private (Button Row, Action<string> UpdateValue) CreateConsoleValueSelector(string id, string title, string description,
        string icon, string selectedId, IReadOnlyList<(string Id, string Label)> options, Action<string> selected, bool compact = false)
    {
        var currentId = selectedId;
        var value = new TextBlock
        {
            Text = LocalizationService.Translate(options.FirstOrDefault(option => option.Id == selectedId).Label),
            FontSize = compact ? 18 : 21,
            TextAlignment = compact ? TextAlignment.Left : TextAlignment.Right,
            TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap,
            TextTrimming = compact ? TextTrimming.CharacterEllipsis : TextTrimming.None,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = compact ? 300 : 360
        };
        value.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var arrow = Text("›", 34); arrow.VerticalAlignment = VerticalAlignment.Center;
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); arrow.Margin = new Thickness(8, 0, 0, 0);
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        trailing.Children.Add(value); trailing.Children.Add(arrow);

        var iconElement = ControllerIcons.Create(icon, 27);
        iconElement.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = Text(title, 26); heading.Margin = new Thickness(0, 0, 12, 3); text.Children.Add(heading);
        var help = Text(description, 18); help.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); help.Margin = new Thickness(0); text.Children.Add(help);

        Button row = null!;
        row = Button(title, OpenOptions);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(row, UsesModernConsolePresentation);
        if (compact)
        {
            row.Content = trailing;
            row.Padding = new Thickness(12, 5, 8, 5);
            row.MinWidth = 230;
            row.MaxWidth = 360;
            row.MinHeight = 48;
            row.HorizontalAlignment = HorizontalAlignment.Right;
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        }
        else
            row.Content = LaunchLess.Desktop.Presentation.ConsoleComponents.CreateRowContent(iconElement, text, trailing);
        row.Tag = id;
        row.Margin = new Thickness(0);
        AutomationProperties.SetName(row, LocalizationService.Translate(title));
        AutomationProperties.SetHelpText(row, LocalizationService.Translate(description));
        AutomationProperties.SetItemStatus(row, LocalizationService.Translate(value.Text));
        return (row, UpdateValue);

        void UpdateValue(string optionId)
        {
            currentId = optionId;
            value.Text = LocalizationService.Translate(options.FirstOrDefault(option => option.Id == optionId).Label);
            AutomationProperties.SetItemStatus(row, LocalizationService.Translate(value.Text));
        }

        void OpenOptions()
        {
            var panel = new StackPanel();
            panel.Children.Add(Text(title, 30));
            panel.Children.Add(Text(description, 20));
            Button? selectedOption = null;
            foreach (var option in options)
            {
                var isSelected = string.Equals(option.Id, currentId, StringComparison.OrdinalIgnoreCase);
                var label = LocalizationService.Translate(option.Label);
                var optionButton = Button(label + (isSelected ? "  ✓" : ""), () =>
                {
                    Dismiss();
                    UpdateValue(option.Id);
                    selected(option.Id);
                }, translate: false);
                optionButton.MinHeight = 64;
                optionButton.Tag = "selector-option-" + option.Id;
                AutomationProperties.SetName(optionButton, label);
                if (isSelected) selectedOption = optionButton;
                panel.Children.Add(optionButton);
            }
            ShowSelectorPopup(panel, row, selectedOption);
        }
    }

    private TextBlock Text(string value, int size = 24) => new() { Text = LocalizationService.Translate(value), FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 15) };
    private TextBlock RawText(string value, int size = 24) => new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 15) };
    private void BoundText(Panel panel, string path, int size = 24)
    {
        var text = Text("", size); text.SetBinding(TextBlock.TextProperty, new Binding(path)); panel.Children.Add(text);
    }
    private void ClearBindings() { foreach (var action in _unwire) action(); _unwire.Clear(); }
    private async void Go(string screen) => await GoCoreAsync(screen, useCurrentFilter: false);

    private async void GoInDirection(string screen, int transitionDirection) =>
        await GoCoreWithDirectionAsync(screen, useCurrentFilter: false, transitionDirection);

    private async void GoWithFilter(string screen) => await GoCoreAsync(screen, useCurrentFilter: true);

    private Task GoCoreAsync(string screen, bool useCurrentFilter) =>
        GoCoreWithDirectionAsync(screen, useCurrentFilter, transitionDirection: null);

    private async Task GoCoreWithDirectionAsync(string screen, bool useCurrentFilter, int? transitionDirection)
    {
        var keepAcceptedSearch = _keepAcceptedSearch;
        var preserveFilter = useCurrentFilter || keepAcceptedSearch;
        var sameScreen = string.Equals(_screen, screen, StringComparison.Ordinal);
        var clearingSearch = !preserveFilter && !sameScreen && !string.IsNullOrWhiteSpace(_filter.Search);
        if (clearingSearch) _filter = _filter with { Search = "" };
        if ((!preserveFilter || sameScreen) && !clearingSearch) SaveCurrentViewPosition();
        _keepAcceptedSearch = false;
        if (_screen is ("Inicio" or "Biblioteca") && (!preserveFilter || sameScreen)) _screenFilters[_screen] = _filter;
        if (_screen == "Ajustes" && _settingsCategory == "personalization" && screen != "Ajustes")
            DiscardControllerAppearanceDraft();
        if (_screen == "Ajustes" && screen != "Ajustes")
            CancelActiveConsoleSpeedTests();
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _trophyLibraryGames = null; _trophyLibraryProgress = null;
        if (_searchOpen) Dismiss();
        else if (!_consoleProfileSigningIn && !Equals(_modal?.Tag, "console-profile-switcher") && (_modal is not null || _modalStack.Count > 0)) DismissAllModals();
        if (_screen == "Ofertas" && screen != "Ofertas") SuspendControllerStorePreview();
        if (_screen == SurpriseScreen && screen != SurpriseScreen) CancelSurpriseSpin();
        if (preserveFilter)
        {
            _screenFilters[screen] = _filter;
            _viewPositions.Remove(screen);
        }
        else if (screen is ("Inicio" or "Biblioteca") && _screenFilters.TryGetValue(screen, out var savedFilter))
            _filter = savedFilter;
        else
            _filter = _filter with { Search = "" };
        _pendingViewPosition = !preserveFilter && _viewPositions.TryGetValue(screen, out var position) ? position : null;
        if (_pendingViewPosition is { } pendingPosition) _filter = pendingPosition.Filter;
        if (_screen == "Navegador" && screen != "Navegador") ReleaseControllerBrowser();
        if (_screen == "Capturas" && screen != "Capturas") ReleaseCaptures();
        if (_screen == "Tiendas" && screen != "Tiendas") _storefrontView?.ReleaseBrowserViews();
        if (screen == "Ajustes" && _screen != "Ajustes")
        {
            _settingsCategory = "";
            _settingsFocusId = "category-accessibility";
        }
        _achievementSummaryCancellation?.Cancel();
        ++_generation; _refreshing = false;
        if (screen == "Ofertas") StartControllerStoreExpiryTimer(); else _storeExpiry.Stop();
        if (screen == "Ofertas") _notice.Text = "";
        _trophyPagingFocus = 0; _achievementPage = false; _achievementFromHome = false; _achievementFromTrophyLibrary = false;
        if (screen != "Logros") { _focusedTrophyGame = null; _restoreTrophyFocus = false; }
        _downloadSelectorOpen = false;
        // Offers chosen again from the page of an offer goes back to the offers, as Back does
        if (sameScreen && screen == "Ofertas" && _storeRoute == ControllerStoreRoute.Detail) _storeRoute = ControllerStoreRoute.Browse;
        _screen = screen; _detail = null; _page = _pendingViewPosition?.Page ?? 0;
        if (ShowingHome && !sameScreen && !preserveFilter && _renderedHomeFilter == _filter
            && _renderedHomeGames is { } preparedHome && _renderedHomeIncludesPartial == _partial
            && _renderedHomeCompatibility == _libraryCompatibleOnly)
            _games = [.. preparedHome];
        _lastSignature = "";
        if (screen == "Tiendas") { RenderWithDirection(transitionDirection); _storefrontView?.ActivatePresentation(); if (_storefrontView is not null) await Safe(() => _storefrontView.OpenAsync(_storefrontView.SelectedProvider)); return; }
        if (screen == "Navegador") { ApplyInputCursor(); RenderWithDirection(transitionDirection); ActivateControllerBrowser(); return; }
        RenderWithDirection(transitionDirection);
        if (screen == "Capturas") { await Safe(() => LoadPersonalCapturesAsync(scan: true)); return; }
        if (screen is "Ajustes" or "Perfil" or "Logros" or "Descargas" or ActivityScreen or SurpriseScreen or NewsScreen or FriendsScreen) return;
        await Safe(ReloadAsync);
    }
    private async Task ReloadAsync()
    {
        if (_closed || _loadingScreen is not null || _modal is not null && !_consoleProfileSigningIn) return;
        if (_screen == "Capturas") { await Safe(() => LoadPersonalCapturesAsync(scan: false)); return; }
        if (_screen is "Navegador" or "Tiendas" or "Descargas") { Render(); return; }
        // the first visit finds the catalog already read while Console loaded, and has nothing to read again
        if (_screen == "Ofertas") { if (!TakePreparedControllerStore()) await LoadControllerStoreAsync(); return; }
        if (_refreshing) return;
        if (_screen is "Ajustes" or "Perfil" or ActivityScreen or SurpriseScreen or NewsScreen or FriendsScreen) return;
        if (_screen == "Logros") { Render(); return; }
        _refreshing = true; var generation = ++_generation;
        try
        {
            var result = await LoadPreparedLibraryAsync();
            if (_closed || generation != _generation) return;
            if (_detail is { } openDetail)
            {
                var updatedDetail = result.FirstOrDefault(game => game.Id == openDetail.Id);
                if (updatedDetail is not null) _detail = updatedDetail;
                else
                {
                    var previousOrder = _screen == "Inicio"
                        ? OrderVisibleHomeGames(_games).ToArray()
                        : _games.ToArray();
                    var oldIndex = Array.FindIndex(previousOrder, game => game.Id == openDetail.Id);
                    var nextOrder = _screen == "Inicio"
                        ? OrderVisibleHomeGames(result).ToArray()
                        : result.ToArray();
                    _detail = null;
                    _achievementPage = false;
                    _achievementFromHome = false;
                    _detailPlayCopyId = null;
                    _achievementCopyId = null;
                    if (nextOrder.Length == 0) _focusedGame = null;
                    else
                    {
                        var nextIndex = Math.Clamp(oldIndex < 0 ? 0 : oldIndex, 0, nextOrder.Length - 1);
                        _focusedGame = nextOrder[nextIndex].Id;
                        if (_screen == "Biblioteca") _page = nextIndex / LibraryPageSize;
                    }
                }
            }
            _games = _screen == "Biblioteca"
                ? result.OrderByDescending(game => game.PlaytimeSeconds)
                    .ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToList()
                : result.ToList();
            RestorePendingViewPosition();
            var signature = _libraryCompatibleOnly + "|" + string.Join("|", result.Select(g =>
                $"{g.Id}:{g.Title}:{g.IsFavorite}:{g.PlaytimeSeconds}:{g.ArtworkSource}:{g.IconSource}:{g.HeroArtworkSource}:{g.LogoSource}:"
                + string.Join(',', g.SourceCopies.Select(c => $"{c.Id}:{c.InstallState}:{c.IconUrl}:{c.CoverCachePath}:{c.BackgroundCachePath}"))));
            if (_games.Count > 0 && signature == _lastSignature && _body.Children.Count > 0) return;
            _lastSignature = signature;
            Render();
        }
        catch (Exception error)
        {
            if (_closed || generation != _generation) return;
            if (ShowingHome && _homeGamesScrollViewer is not null) { Fail(error); return; }
            _body.Children.Clear(); _body.Children.Add(RawText(LocalizationService.Translate(error.Message)));
            _body.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); GoWithFilter("Biblioteca"); }));
            _body.Children.Add(Button("Ajustes", () => Go("Ajustes"))); FocusFirst(_body); Fail(error);
        }
        finally { if (generation == _generation) _refreshing = false; }
    }
    private void Render() => RenderWithDirection(transitionDirection: null);

    private void RenderWithDirection(int? transitionDirection)
    {
        var key = CurrentScrollKey + ":" + _settingsCategory + ":" + _storeRoute + ":" + _downloadSelectorOpen;
        var previousKey = _presentedScreenKey;
        var changed = previousKey != key;
        _presentedScreenKey = key;
        var generation = changed ? ++_screenTransitionGeneration : _screenTransitionGeneration;
        var direction = ScreenTransitionDirection(previousKey, key, transitionDirection);
        var animate = changed && previousKey is not null && MotionEnabled && !_consoleProfileSigningIn
            && !_consoleProfileEntryRequired && _modal is null && !ShowingHome && _body != _homeBody;
        // ReloadAsync can finish during the outgoing animation. Its latest data is
        // consumed by the pending render instead of rebuilding the destination twice.
        if (!changed && _screenTransitionPending) return;
        CancelConsoleAchievementPreparation();
        _achievementTransitionRunning = animate;
        if (changed)
        {
            CaptureOutgoingScreen(animate);
            PageTransitions.Reset(_contentHost);
            _contentHost.Opacity = animate ? 0 : 1;
            _screenTransitionPending = animate;
        }
        void RenderDestination()
        {
            if (_closed || generation != _screenTransitionGeneration) return;
            _screenTransitionPending = false;
            if (ShowingHome) RestorePendingViewPosition();
            var savedOffset = _viewScrollOffsets.GetValueOrDefault(CurrentScrollKey, 0);
            RenderCore();
            ApplyAccessibilityAppearance();
            RestoreBodyScrollPosition(savedOffset);
            if (!animate) { ScheduleConsoleAchievementPreparation(); return; }
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_closed || generation != _screenTransitionGeneration) return;
                _contentHost.UpdateLayout();
                PageTransitions.Reset(_screenTransitionGhost);
                _screenTransitionGhost.Visibility = Visibility.Collapsed;
                _screenTransitionGhost.Source = null;
                PageTransitions.Reveal(_contentHost, MotionEnabled, direction, () =>
                {
                    if (!_closed && generation == _screenTransitionGeneration)
                    {
                        _achievementTransitionRunning = false;
                        UpdateConsoleFocus(animateTransition: false);
                        ScheduleConsoleAchievementPreparation();
                    }
                });
            }));
        }
        // Start moving the existing frame before constructing the next page. This
        // also coalesces library reloads while keeping the UI thread free for exit.
        if (animate && _screenTransitionGhost.Source is not null)
            PageTransitions.Exit(_screenTransitionGhost, MotionEnabled, direction, RenderDestination);
        else RenderDestination();
    }

    private int ScreenTransitionDirection(string? previous, string next, int? requestedDirection)
    {
        if (requestedDirection is -1 or 1) return requestedDirection.Value;
        static int Depth(string key) => key.Contains(":achievements:") ? 2 : key.Contains(":detail:") ? 1 : 0;
        if (previous is null) return 1;
        var oldSection = previous.Split(':')[0];
        var newSection = next.Split(':')[0];
        if (oldSection == newSection) return Depth(next) < Depth(previous) ? -1 : 1;

        int Position(string screen)
        {
            for (var index = 0; index < _navigationOrder.Count; index++)
                if (string.Equals(_navigationOrder[index], screen, StringComparison.Ordinal)) return index;
            return screen switch
            {
                "Perfil" => _navigationOrder.Count,
                "Ajustes" => _navigationOrder.Count + 1,
                _ => _navigationOrder.Count
            };
        }

        return Position(newSection) < Position(oldSection) ? -1 : 1;
    }

    private void CaptureOutgoingScreen(bool animate)
    {
        PageTransitions.Reset(_screenTransitionGhost);
        _screenTransitionGhost.Visibility = Visibility.Collapsed;
        _screenTransitionGhost.Source = null;
        if (!animate || !_contentHost.IsVisible || _contentHost.Opacity < .01 || _contentHost.ActualWidth < 1 || _contentHost.ActualHeight < 1) return;
        // Keep the outgoing frame during layout/focus restoration, avoiding a blank flash.
        var bounds = _contentHost.TransformToAncestor(_root).TransformBounds(new Rect(_contentHost.RenderSize));
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
        // Use a fixed, unscaled viewport. The default relative brush viewport
        // fits overflowing descendants into the frame and compresses Home's rail.
        // Drawing through a brush also excludes the host's DockPanel layout offset.
        var frame = new DrawingVisual();
        using (var drawing = frame.RenderOpen())
        {
            var viewport = new Rect(_contentHost.RenderSize);
            var brush = new VisualBrush(_contentHost)
            {
                AutoLayoutContent = false,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect((Point)VisualTreeHelper.GetOffset(_contentHost), _contentHost.RenderSize),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = viewport,
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            };
            drawing.DrawRectangle(brush, null, viewport);
        }
        bitmap.Render(frame);
        bitmap.Freeze();
        _screenTransitionGhost.Source = bitmap;
        _screenTransitionGhost.Width = bounds.Width;
        _screenTransitionGhost.Height = bounds.Height;
        _screenTransitionGhost.Margin = new Thickness(bounds.Left, bounds.Top, 0, 0);
        _screenTransitionGhost.Opacity = 1;
        _screenTransitionGhost.Visibility = Visibility.Visible;
    }

    private void RestoreBodyScrollPosition(double offset)
    {
        var key = CurrentScrollKey;
        if (_screen == "Ajustes") return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && _modal is null && CurrentScrollKey == key)
            {
                var scroll = _achievementPage ? _achievementListScroll : _bodyScroll;
                if (scroll.Visibility != Visibility.Visible) return;
                if (ShowingHome && IsHomeRailItem(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement))
                    scroll.ScrollToTop();
                else scroll.ScrollToVerticalOffset(offset);
            }
        }));
    }

    private string CurrentScrollKey => _achievementPage ? $"{_screen}:achievements:{_detail?.Id}" : _detail is not null ? $"{_screen}:detail:{_detail.Id}" : _screen is "Inicio" or "Biblioteca" ? $"{_screen}:{_filter.Id}:{_filter.Search}" : _screen;

    private void SaveCurrentViewPosition()
    {
        if (_screen is not ("Inicio" or "Biblioteca") || _detail is not null || _achievementPage) return;
        var games = GetVisibleGames(_screen);
        var focusedIndex = games.FindIndex(game => game.Id == _focusedGame);
        _viewPositions[_screen] = new(
            focusedIndex >= 0 ? games[focusedIndex].StableId : null,
            focusedIndex,
            _page,
            _bodyScroll.VerticalOffset,
            _filter);
    }

    private void RestorePendingViewPosition()
    {
        if (_pendingViewPosition is not { } position || _screen is not ("Inicio" or "Biblioteca")) return;
        _pendingViewPosition = null;
        var games = GetVisibleGames(_screen);
        if (games.Count == 0) { _focusedGame = null; _page = 0; return; }
        var index = position.StableGameId is null
            ? -1
            : games.FindIndex(game => string.Equals(game.StableId, position.StableGameId, StringComparison.OrdinalIgnoreCase));
        if (index < 0 && position.PreviousIndex >= 0) index = Math.Min(position.PreviousIndex, games.Count - 1);
        if (index >= 0)
        {
            _focusedGame = games[index].Id;
            _page = _screen == "Biblioteca" ? index / LibraryPageSize : 0;
        }
        else _page = Math.Clamp(position.Page, 0, Math.Max(0, (games.Count - 1) / (_screen == "Inicio" ? 12 : LibraryPageSize)));
        _viewScrollOffsets[CurrentScrollKey] = Math.Max(0, position.ScrollOffset);
    }

    private List<Game> GetVisibleGames(string screen)
    {
        if (screen == "Inicio")
            return OrderVisibleHomeGames(_games);
        return _games;
    }

    private static List<Game> OrderVisibleHomeGames(IEnumerable<Game> games)
        => OrderHomeGames(games).ToList();

    private static IOrderedEnumerable<Game> OrderHomeGames(IEnumerable<Game> games) => games
        .OrderByDescending(game => game.Copies.Count > 0)
        .ThenByDescending(game => game.IsFavorite)
        .ThenBy(game => game.LastPlayedAtUtc is null)
        .ThenByDescending(game => game.LastPlayedAtUtc)
        .ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase);

    private void ScheduleAccessibilityAppearance()
    {
        if (_accessibilityApplyQueued || _closed) return;
        _accessibilityApplyQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _accessibilityApplyQueued = false;
            ApplyAccessibilityAppearance();
        }));
    }
    private void RenderCore()
    {
        var home = ShowingHome;
        var returningHome = home && _body != _homeBody;
        if (!home && _body == _homeBody)
        {
            ++_previewRequest;
            ++_previewArtworkGeneration;
            _previewArtworkPending = false;
            StopHomeCoverScrollAnimation();
            ResetHomeStrip();
            CancelSteamTrailerPreview(stopAnyTrailer: true);
        }
        _body = home ? _homeBody : _pageBody;
        _covers = home ? _homeCovers : _pageCovers;
        if (!ReferenceEquals(_bodyViewport.Child, _body)) _bodyViewport.Child = _body;
        _achievementSummaryCancellation?.Cancel();
        _libraryPager.HorizontalAlignment = HorizontalAlignment.Right;
        // the paged grid of the Library never scrolls, but the page of a game opened from it glides through its bands
        _bodyScroll.VerticalScrollBarVisibility = _screen == "Biblioteca" && _detail is null ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        ApplyConsoleShellPresentation();
        _achievementListScroll.Content = null;
        _achievementSurface.Children.Clear();
        _achievementSurface.Visibility = Visibility.Collapsed;
        CancelGamePageWork();
        ClearBindings();
        _pageBody.Children.Clear();
        _pageCovers.Clear();
        UpdateHomeBottomFade();
        _libraryPager.Children.Clear(); _libraryPager.Visibility = Visibility.Collapsed;
        _utilities.Visibility = _screen == "Ofertas" ? Visibility.Collapsed : Visibility.Visible;
        _searchButton.Visibility = _screen == "Ajustes" ? Visibility.Collapsed : Visibility.Visible;
        _bodyScroll.Visibility = _achievementPage || _screen is "Ofertas" or "Navegador" or "Tiendas" ? Visibility.Collapsed : Visibility.Visible;
        _storeRoot.Visibility = _screen == "Ofertas" ? Visibility.Visible : Visibility.Collapsed;
        _storeBackgroundSurface.Visibility = _storeRoot.Visibility;
        _storefrontRoot.Visibility = _screen == "Tiendas" ? Visibility.Visible : Visibility.Collapsed;
        _browserRoot.Visibility = _screen == "Navegador" ? Visibility.Visible : Visibility.Collapsed;
        HideConsoleFocus();
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        foreach (var (name, button) in _navButtons)
        {
            var isActive = string.Equals(name, _screen, StringComparison.OrdinalIgnoreCase);
            button.BorderThickness = new Thickness(0);
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            if (isActive) button.SetResourceReference(ForegroundProperty, "AccentBrush");
            else button.SetResourceReference(ForegroundProperty, "TextBrush");
        }
        if (_screen == "Tiendas") { _background.Opacity = .12; _scrim.Opacity = 0; UpdateAmbientBackground(); _utilities.Visibility = Visibility.Collapsed; UpdateControllerHints(browser: true); return; }
        if (_screen == "Navegador")
        {
            _background.Opacity = .12; _scrim.Opacity = 0; UpdateAmbientBackground();
            UpdateControllerHints(browser: true);
            UpdateBrowserStatus();
            return;
        }
        if (_detail is not null)
        {
            _background.Opacity = (_accessibilitySettings.HighContrast || SystemParameters.HighContrast) ? 0 : .84;
            _scrim.Opacity = (_accessibilitySettings.HighContrast || SystemParameters.HighContrast) ? 0 : .62;
            UpdateAmbientBackground();
            if (_achievementPage) Achievements(); else Details(_detail);
            return;
        }
        _background.Opacity = home ? 1 : .12; _scrim.Opacity = home ? 1 : 0; UpdateAmbientBackground();
        if (_screen == "Ajustes") { Settings(); return; }
        if (_screen == "Perfil") { Profile(); return; }
        if (_screen == "Logros") { TrophyLibrary(); return; }
        if (_screen == "Ofertas") { RenderControllerStore(); return; }
        if (_screen == "Descargas") { RenderDownloads(); return; }
        if (_screen == "Capturas") { RenderPersonalCaptures(); return; }
        if (_screen == ActivityScreen) { RenderActivityPage(); return; }
        if (_screen == SurpriseScreen) { RenderSurprisePage(); return; }
        if (_screen == NewsScreen) { RenderNewsPage(); return; }
        if (_screen == FriendsScreen) { RenderFriendsPage(); return; }
        var games = home ? GetVisibleGames("Inicio") : _screen == "Biblioteca"
            ? _games.OrderByDescending(game => game.PlaytimeSeconds)
                .ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToList()
            : _games;
        if (home)
        {
            var focusedInHome = System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused
                && HasUsableConsoleFocus(focused) && (IsNavigationButton(focused) || focused.IsDescendantOf(_homeBody));
            if (TryReuseHomeRail(games))
            {
                if (returningHome)
                {
                    _homeRailSnapNext = true;
                    if (_focusedHomeTile is null) RestoreHomeGameBackground();
                    else ShowHomePageBackground(null);
                    QueueVisibleHomeCoverArtwork();
                }
                if (!focusedInHome || returningHome) QueueHomeFocus(returningHome);
                else if (_homePreviewStale && _focusedHomeTile is null && _homePreviewGame is { } preview && _focusedGame == preview.Id
                    && _homeCoverArtwork.Values.FirstOrDefault(artwork => artwork.Game.Id == preview.Id) is { } updated)
                    Preview(updated.Game);
                return;
            }
            if (_renderedHomeSize != new Size(Width, Height)) _homePreviewStale = true;
            ClearHomeRail();
            _renderedHomeGames = games;
            _renderedHomeFilter = _filter;
            _renderedHomeIncludesPartial = _partial;
            _renderedHomeCompatibility = _libraryCompatibleOnly;
            _renderedHomeSize = new Size(Width, Height);
            if (returningHome && _focusedHomeTile is null) RestoreHomeGameBackground();
        }
        var pageSize = home ? Math.Max(1, games.Count) : LibraryPageSize;
        var pageCount = Math.Max(1, (games.Count + pageSize - 1) / pageSize);
        _page = Math.Clamp(_page, 0, pageCount - 1);
        Button? libraryFilterButton = _screen == "Biblioteca" ? RenderLibraryPager(games.Count, pageCount) : null;
        Grid? libraryLayout = null;
        var libraryCardsRow = 0;
        if (_screen == "Biblioteca" && games.Count > 0)
        {
            libraryLayout = new Grid { Height = LibraryViewportHeight, ClipToBounds = true };
            libraryLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var title = Text(_screen, 36);
            Grid.SetRow(title, 0);
            libraryLayout.Children.Add(title);
            if (_filter.Id != "current")
            {
                libraryLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var filterTitle = Text(_filter.Name, 20);
                filterTitle.TextWrapping = TextWrapping.NoWrap;
                filterTitle.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetRow(filterTitle, libraryLayout.RowDefinitions.Count - 1);
                libraryLayout.Children.Add(filterTitle);
            }
            libraryCardsRow = libraryLayout.RowDefinitions.Count;
            libraryLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _body.Children.Add(libraryLayout);
        }
        else
        {
            if (!home && _screen is not "Ofertas" and not "Logros" and not "Descargas" and not "Ajustes") _body.Children.Add(Text(_screen, 36));
            if (!home && _filter.Id != "current") _body.Children.Add(Text(_filter.Name, 20));
        }
        if (games.Count == 0)
        {
            _body.Children.Add(Text(_screen == "Biblioteca" && !_libraryCompatibleOnly
                ? "No hay juegos que coincidan"
                : "No hay juegos compatibles para este filtro."));
            _body.Children.Add(Button("Biblioteca completa", () => Go("Biblioteca")));
            _body.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); GoWithFilter("Biblioteca"); }));
            _body.Children.Add(Button("Revisar juegos en el escritorio", () => _desktop(0)));
            if (libraryFilterButton is not null)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!_closed && _screen == "Biblioteca" && _games.Count == 0 && _modal is null)
                        libraryFilterButton.Focus();
                }));
            else FocusFirst(_body);
            return;
        }
        // Home keeps its full horizontal rail; the library materializes one page at a time.
        var homeCoverBase = Math.Clamp(Width * .066, 84, 130) * HomeCoverSizeFactor;
        var coverExpansion = home ? homeCoverBase * (HomeCoverSelectionScale - 1) : 0;
        var railVerticalMargin = Height < 820 ? 6 : 12;
        Panel row = _screen == "Inicio" ? new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10 + coverExpansion, railVerticalMargin, 10 + coverExpansion, railVerticalMargin + coverExpansion) } : new UniformGrid { Columns = LibraryColumns, Rows = LibraryRows, Margin = new Thickness(8, 5, 8, 15) };
        if (home)
        {
            _homeRailSnapNext = true;
            _homeInfo.Visibility = Visibility.Visible;
            foreach (var tile in CreateHomeTiles(homeCoverBase)) { row.Children.Add(tile); _homeTiles.Add(tile); }
        }
        var tileCount = home ? _homeTiles.Count : 0;
        foreach (var game in games.Skip(_page * pageSize).Take(pageSize))
        {
            HomeCoverArtwork? homeArtwork = null;
            var card = RawButton(game.Title, () => OpenGameDetails(homeArtwork?.Game ?? game));
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleCardButton(card, !home && UsesModernConsolePresentation);
            card.Padding = new Thickness(4); card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            if (!home) { card.Margin = new Thickness(4); card.VerticalContentAlignment = VerticalAlignment.Stretch; }
            card.Tag = game.Id;
            if (home) card.Width = homeCoverBase;
            var cardContent = home ? (Panel)new StackPanel() : new Grid { ClipToBounds = true };
            var cardLayout = cardContent as Grid;
            if (cardLayout is not null)
            {
                cardLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                cardLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                cardLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            var art = new Grid { Height = home ? homeCoverBase - 9 : double.NaN, ClipToBounds = true };
            art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
            var initials = RawText(game.Initials, 40); initials.HorizontalAlignment = HorizontalAlignment.Center; initials.VerticalAlignment = VerticalAlignment.Center; art.Children.Add(initials);
            var coverImage = CreateConsoleCover(320, home ? null : game);
            art.Children.Add(coverImage);
            if (home)
            {
                var background = new Image { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
                var fallbackScrim = new Border { Background = Brushes.Black, Opacity = .2, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                var fallbackLogo = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(8), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                art.Children.Add(background);
                art.Children.Add(fallbackScrim);
                art.Children.Add(fallbackLogo);
                var artwork = new HomeCoverArtwork(game, coverImage, background, fallbackScrim, fallbackLogo, initials);
                coverImage.ImageLoaded += (_, _) =>
                {
                    if (artwork.Game.IsEpicArtwork && coverImage.Source is { } source)
                        CoverSquareCrop.Show(coverImage, source);
                    ShowHomeCoverFallback(artwork);
                };
                coverImage.SourcesExhausted += (_, _) => ShowHomeCoverFallback(artwork);
                background.ImageFailed += (_, _) =>
                {
                    background.Source = null;
                    fallbackScrim.Visibility = Visibility.Collapsed;
                    if (fallbackLogo.Source is null) initials.Visibility = Visibility.Visible;
                };
                fallbackLogo.ImageFailed += (_, _) =>
                {
                    fallbackLogo.Source = null;
                    if (background.Source is null) initials.Visibility = Visibility.Visible;
                };
                _homeCoverArtwork[card] = homeArtwork = artwork;
            }
            Border? homeCoverDimmer = null;
            if (home)
            {
                homeCoverDimmer = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
                art.Children.Add(homeCoverDimmer);
            }
            if (cardLayout is null) cardContent.Children.Add(LaunchLess.Desktop.Presentation.ConsoleComponents.Raise(art));
            else { Grid.SetRow(art, 0); cardLayout.Children.Add(art); }
            if (!home)
            {
                var title = new TextBlock { Text = game.Title, FontSize = 21, MinHeight = 32, MaxHeight = 32 * LibraryTextScale, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 8, 4, 2) };
                Grid.SetRow(title, 1); cardLayout!.Children.Add(title);
                var metadataLabel = string.IsNullOrWhiteSpace(game.CopiesLabel)
                    ? game.PlaytimeLabel
                    : game.CopiesLabel + " · " + game.PlaytimeLabel;
                var metadata = new TextBlock { Text = metadataLabel, FontSize = 15, MaxHeight = 22 * LibraryTextScale, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 4, 6) };
                metadata.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                Grid.SetRow(metadata, 2); cardLayout.Children.Add(metadata);
            }
            card.Content = cardContent;
            if (homeCoverDimmer is not null) _homeCoverDimmers[card] = homeCoverDimmer;
            if (home) card.RequestBringIntoView += (_, e) => e.Handled = true;
            card.GotKeyboardFocus += (_, _) =>
            {
                if (home) HideHomeTilePanel();
                Preview(homeArtwork?.Game ?? game);
                if (!home) QueueVisibleHomeCoverArtwork();
            };
            var column = home ? tileCount + _covers.Count : _covers.Count % LibraryColumns;
            var columns = home ? tileCount + Math.Min(pageSize, games.Count) : LibraryColumns;
            card.RenderTransformOrigin = new Point(column == 0 ? 0 : column == columns - 1 ? 1 : .5, 0);
            card.GotKeyboardFocus += (_, _) =>
            {
                Panel.SetZIndex(card, 1);
                if (home) AnimateHomeCoverSelection(card);
                else AnimateCover(card, 1);
            };
            card.LostKeyboardFocus += (_, e) =>
            {
                if (e.NewFocus is null) return;
                Panel.SetZIndex(card, 0);
                if (home)
                {
                    // The next cover's GotKeyboardFocus animates both cards together.
                    // Reset only when focus moves to another control inside Console outside the cover row.
                    if (e.NewFocus is not Button next || !_homeRailItems.Contains(next)) AnimateHomeCoverSelection(null);
                }
                else AnimateCover(card, 1);
                card.BorderBrush = Brushes.Transparent;
            };
            row.Children.Add(card); _covers.Add(card);
        }
        if (home)
        {
            // the tiles and the covers make up the rail, in this order
            _homeRailItems.Clear();
            _homeRailItems.AddRange(_homeTiles);
            _homeRailItems.AddRange(_covers);
            for (var index = 0; index < _homeTiles.Count; index++)
                _homeTiles[index].RenderTransformOrigin = new Point(index == 0 ? 0 : index == _homeRailItems.Count - 1 ? 1 : .5, 0);
        }
        if (_screen == "Inicio")
        {
            _homeGamesScrollViewer = new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, RenderTransform = _homeStripShift };
            _homeGamesScrollViewer.ScrollChanged += (_, _) => QueueVisibleHomeCoverArtwork();
            _homeGamesScrollViewer.Loaded += (_, _) => QueueVisibleHomeCoverArtwork();
            _homeGamesScrollViewer.PreviewMouseWheel += HomeRail_PreviewMouseWheel;
            _homeWheelRemainder = 0;
            _body.Children.Add(_homeGamesScrollViewer);
        }
        else if (libraryLayout is not null) { Grid.SetRow(row, libraryCardsRow); libraryLayout.Children.Add(row); }
        else _body.Children.Add(row);
        if (home)
        {
            _homeInfo.Margin = new Thickness(22, HomeInfoResolvedTopMargin, 0, 0);
            _homeInfo.MaxWidth = Math.Max(400, Width * .48);
            _homeInfo.HorizontalAlignment = HorizontalAlignment.Left;
            _homeInfo.SetValue(TextElement.ForegroundProperty, Brushes.White);
            _homeInfo.RenderTransform = _homeLowerShift;
            _body.Children.Add(_homeInfo);
            _homeScreenshotsRoot = CreateHomeScreenshotsPanel();
            _body.Children.Add(_homeScreenshotsRoot);
            _body.Children.Add(CreateHomeTilePanel());
        }
        if (home)
        {
            var initialSelected = _focusedHomeTile is { } tileKind
                ? _homeTiles.FirstOrDefault(tile => tile.Tag is HomeTileKind kind && kind == tileKind)
                : _covers.FirstOrDefault(c => c.Tag is long id && id == _focusedGame) ?? _covers.FirstOrDefault();
            if (initialSelected is not null)
            {
                Panel.SetZIndex(initialSelected, 1);
                AnimateHomeCoverSelection(initialSelected, instant: true);
            }
            QueueHomeFocus(returningHome);
            return;
        }
        var chosen = _covers.FirstOrDefault(c => (long)c.Tag == _focusedGame) ?? _covers[0];
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && _screen == "Biblioteca" && _detail is null && _modal is null
                && _pendingViewPosition is null && chosen.IsVisible)
            {
                var pagingDirection = _libraryPagingFocus;
                _libraryPagingFocus = 0;
                var pagingTarget = _libraryPager.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Button>())
                    .FirstOrDefault(button => Equals(button.Tag, pagingDirection < 0 ? "library-previous" : "library-next") && button.IsEnabled)
                    ?? _libraryPager.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Button>())
                        .FirstOrDefault(button => button.IsEnabled && button.Tag is string tag && tag.StartsWith("library-"));
                if (_screen == "Biblioteca" && pagingDirection != 0 && pagingTarget is not null) pagingTarget.Focus();
                else chosen.Focus();
            }
        }));
    }

    private Button RenderLibraryPager(int gameCount, int pageCount)
    {
        var paging = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var filters = IconButton("Filtros", ShowControllerLibraryFilters);
        filters.Tag = "console-library-compatibility-filter";
        if (_libraryCompatibleOnly) filters.SetResourceReference(BackgroundProperty, "SelectedBrush");
        AutomationProperties.SetItemStatus(filters, LocalizationService.Translate(_libraryCompatibleOnly ? "Compatible con mando" : "Todos los juegos"));
        paging.Children.Add(filters);

        var previous = IconButton("Página anterior", () => ChangeLibraryPage(-1));
        previous.Tag = "library-previous";
        previous.IsEnabled = _page > 0;
        paging.Children.Add(previous);

        var pageLabel = Text($"{_page + 1}/{pageCount}", 19);
        pageLabel.VerticalAlignment = VerticalAlignment.Center;
        pageLabel.Margin = new Thickness(8, 0, 18, 8);
        AutomationProperties.SetName(pageLabel, LocalizationService.Format("{0} juegos · página {1} / {2}", gameCount, _page + 1, pageCount));
        paging.Children.Add(pageLabel);

        var next = IconButton("Página siguiente", () => ChangeLibraryPage(1));
        next.Tag = "library-next";
        next.IsEnabled = _page + 1 < pageCount;
        paging.Children.Add(next);
        _libraryPager.Children.Add(paging);
        _libraryPager.Visibility = Visibility.Visible;
        return filters;
    }

    private sealed class HomeCoverArtwork(Game game, OfferArtworkImage image, Image background, Border scrim, Image logo, TextBlock initials)
    {
        public Game Game { get; set; } = game;
        public OfferArtworkImage Image { get; } = image;
        public Image Background { get; } = background;
        public Border Scrim { get; } = scrim;
        public Image Logo { get; } = logo;
        public TextBlock Initials { get; } = initials;
        public bool PrimaryLoadQueued { get; set; }
    }

    private readonly Dictionary<Button, HomeCoverArtwork> _homeCoverArtwork = new();
    private bool _homeCoverArtworkQueued;
    private List<Game>? _renderedHomeGames;
    private ControllerFilter? _renderedHomeFilter;
    private bool _renderedHomeIncludesPartial;
    private bool _renderedHomeCompatibility;
    private Size _renderedHomeSize;

    private bool TryReuseHomeRail(List<Game> games)
    {
        if (_homeGamesScrollViewer is null || _renderedHomeSize != new Size(Width, Height)
            || _renderedHomeGames?.Count != games.Count
            || !_homeTiles.Select(tile => tile.Tag).SequenceEqual(
                HomeTileOrder.Where(IsHomeTileEnabled).Select(kind => (object)HomeTileTag(kind))))
            return false;

        for (var index = 0; index < games.Count; index++)
        {
            var previous = _renderedHomeGames[index];
            if (previous.Id != games[index].Id || previous.Title != games[index].Title)
                return false;
        }
        var activityChanged = false;
        for (var index = 0; index < games.Count; index++)
        {
            var game = games[index];
            var artwork = _homeCoverArtwork[_homeCovers[index]];
            var previous = artwork.Game;
            if (ReferenceEquals(previous, game)) continue;
            activityChanged |= previous.PlaytimeSeconds != game.PlaytimeSeconds || previous.LastPlayedAtUtc != game.LastPlayedAtUtc;
            if (game.MediaSteamAppId is null && _homeMediaSteamIds.TryGetValue(game.Id, out var mediaId))
                game = game with { MediaSteamAppId = mediaId };
            if (_homePromotionalBackgrounds.TryGetValue(game.Id, out var background))
                game = game with { PromotionalBackgroundPath = background };
            UpdateHomeCoverArtwork(artwork, game);
            if (_homePreviewGame?.Id == game.Id)
                _homePreviewStale |= previous with { AvailableCopies = null, AllCopies = null }
                    != game with { AvailableCopies = null, AllCopies = null }
                    || !previous.Copies.SequenceEqual(game.Copies) || !previous.SourceCopies.SequenceEqual(game.SourceCopies);
        }
        _renderedHomeGames = games;
        _renderedHomeFilter = _filter;
        _renderedHomeIncludesPartial = _partial;
        _renderedHomeCompatibility = _libraryCompatibleOnly;
        if (activityChanged && _homeTilePanelKind == HomeTileKind.Activity) RefreshHomeTilePanel();
        return true;
    }

    private void ClearHomeRail()
    {
        _homeBody.Children.Clear();
        _homeCovers.Clear();
        _homeCoverArtwork.Clear();
        _homeCoverDimmers.Clear();
        StopHomeCoverScrollAnimation();
        ResetHomeStrip();
        _homeGamesScrollViewer = null;
        _renderedHomeGames = null;
        ClearHomeTiles();
    }

    private void InvalidateHome()
    {
        ++_previewRequest;
        _homePreviewGame = null;
        _homePreviewBackground = null;
        _homePreviewStale = true;
        _homeInfo.Children.Clear();
        CancelHomeScreenshots();
        ClearHomeRail();
    }

    private void QueueHomeFocus(bool returningHome)
    {
        var previousFocus = System.Windows.Input.Keyboard.FocusedElement;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !ShowingHome || _modal is not null || _consoleProfileSigningIn) return;
            if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused && HasUsableConsoleFocus(focused)
                && (focused.IsDescendantOf(_homeBody)
                    || IsNavigationButton(focused) && (!returningHome || !ReferenceEquals(focused, previousFocus)))) return;
            if (!FocusHomeRailSelection()) FocusFirst(_homeBody);
        }));
    }

    private void ShowHomeCoverFallback(HomeCoverArtwork artwork)
    {
        var loaded = artwork.Image.HasLoadedImage;
        var background = loaded ? null : ResolveArtwork(artwork.Game.HeroArtworkSource, 320);
        var logo = loaded ? null : ResolveArtwork(GetPreviewLogoSource(artwork.Game), 256);
        artwork.Background.Source = background;
        artwork.Scrim.Visibility = background is null ? Visibility.Collapsed : Visibility.Visible;
        artwork.Logo.Source = logo;
        artwork.Logo.Visibility = logo is null ? Visibility.Collapsed : Visibility.Visible;
        artwork.Initials.Visibility = !loaded && background is null && logo is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHomeCoverArtwork(HomeCoverArtwork artwork, Game game)
    {
        var previous = artwork.Game;
        artwork.Game = game;
        if (!artwork.PrimaryLoadQueued) return;
        var sources = game.ArtworkCandidates.ToArray();
        if (artwork.Image.Sources is not { } current || !current.SequenceEqual(sources))
            artwork.Image.Sources = sources;
        else if (artwork.Image.AreSourcesExhausted
            && (previous.HeroArtworkSource != game.HeroArtworkSource || previous.LogoSource != game.LogoSource))
            ShowHomeCoverFallback(artwork);
    }

    private void QueueVisibleHomeCoverArtwork()
    {
        if (_homeCoverArtworkQueued || _closed) return;
        _homeCoverArtworkQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _homeCoverArtworkQueued = false;
            if (_closed || !ShowingHome || _homeGamesScrollViewer is not { IsVisible: true } viewport) return;
            foreach (var (card, artwork) in _homeCoverArtwork)
            {
                if (artwork.PrimaryLoadQueued || !card.IsLoaded || !card.IsDescendantOf(viewport)) continue;
                var bounds = card.TransformToAncestor(viewport).TransformBounds(new Rect(card.RenderSize));
                if (bounds.Right < -320 || bounds.Left > viewport.ActualWidth + 320) continue;
                artwork.PrimaryLoadQueued = true;
                artwork.Image.Sources = artwork.Game.ArtworkCandidates.ToArray();
            }
        }));
    }

    private int _previewRequest;
    private bool _homeMediaRefreshRequired;
    private bool _homePreviewStale;
    // how long the focus has to rest on a game of Home before its background, pictures and trailer are asked for
    private const int HomePreviewDelayMilliseconds = 250;
    private void Preview(Game game) => _ = Safe(() => PreviewDeferredAsync(game));
    private async Task PreviewDeferredAsync(Game game)
    {
        var request = ++_previewRequest;
        var screen = _screen;
        var homePreview = screen == "Inicio" && _detail is null;
        _focusedGame = game.Id;
        if (homePreview && _homePreviewGame?.Id != game.Id)
        {
            ++_previewArtworkGeneration;
            // Retain the displayed media, but prevent further work for it during browsing.
            _homeMediaRefreshRequired |= _homeScreenshotsCancellation is not null;
            _homeScreenshotsCancellation?.Cancel();
            _steamTrailerPreviewTimer.Stop();
            _steamTrailerPreviewCancellation?.Cancel();
        }
        await Task.Delay(HomePreviewDelayMilliseconds);
        if (_closed || request != _previewRequest || _screen != screen || _detail is not null
            || _modal is not null || _consoleProfileEntryRequired || _consoleProfileSigningIn) return;
        QueueVisibleHomeCoverArtwork();
        var trailerCopy = game.SourceCopies.FirstOrDefault(copy => copy.Store == "Steam" && !copy.IsRetired)
            ?? game.SourceCopies.FirstOrDefault(copy => !copy.IsRetired);
        if (homePreview && !_homePreviewStale && _homePreviewGame?.Id == game.Id && _homeInfo.Children.Count > 0)
        {
            if (_previewArtworkPending) ApplyPreviewArtwork(_homePreviewGame);
            if (_homeMediaRefreshRequired) ScheduleHomeScreenshots(game, preserveContent: true);
            _homeMediaRefreshRequired = false;
            ScheduleSteamTrailerPreview(game, trailerCopy);
            return;
        }
        var focusWasInHomeInfo = homePreview && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused
            && focused.IsDescendantOf(_homeInfo);
        PreviewGame(game);
        if (focusWasInHomeInfo) QueueHomeFocus(returningHome: false);
        if (homePreview) ScheduleSteamTrailerPreview(game, trailerCopy);
    }

    private async Task LaunchAsync(Game game, GameCopy copy)
    {
        if (_launching) return;
        var current = (await _library.LoadForConsoleAsync(_partial, _filter, _libraryCompatibleOnly)).FirstOrDefault(g => g.Id == game.Id);
        var target = current?.Copies.FirstOrDefault(c => c.Id == copy.Id);
        if (current is null || target is null) throw new InvalidOperationException("La copia ha cambiado. Actualiza la biblioteca.");
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        if (_detail is null) SaveCurrentViewPosition();
        _vm.SelectedGame = current; _vm.SelectedGameCopy = target; _launching = true;
        try { await _vm.LaunchGameCommand.ExecuteAsync(); _notice.Text = _vm.StatusMessage; }
        finally { _launching = false; }
    }
    private void Details(Game game) { CancelSteamTrailerPreview(stopAnyTrailer: true); RenderGameDetails(game); }
    private void OpenGameDetails(Game game)
    {
        SaveCurrentViewPosition();
        _vm.SelectLibraryGameCommand.Execute(game);
        _detail = game;
        _achievementPage = false;
        _achievementFromHome = false;
        _achievementFromTrophyLibrary = false;
        Render();
    }
    private void Achievements()
    {
        RenderGameAchievements();
    }
    private void Profile() => RenderConsoleProfile();
    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e)));
            return;
        }

        var restoreLanguageFocus = _screen == "Ajustes"
            && System.Windows.Input.Keyboard.FocusedElement is ComboBox { Tag: "application-language" };
        InvalidateHome();
        _vm.RefreshLocalizedPresentation();
        RefreshControllerStaticLocalization();
        RefreshControllerBrowserLocalization();
        _notice.Text = "";
        if (_modal is null) Render();
        else UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");

        if (restoreLanguageFocus)
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                Descendants(_body).OfType<ComboBox>().FirstOrDefault(combo => Equals(combo.Tag, "application-language"))?.Focus()));
    }

    private static string NavigationSectionTitle(string section) =>
        LocalizationService.Translate(section == "Capturas" ? "MediaSectionTitle" : section);

    private void RefreshControllerStaticLocalization()
    {
        foreach (var (name, button) in _navButtons)
        {
            if (button.Content is not StackPanel content) continue;
            var label = content.Children.OfType<TextBlock>().LastOrDefault();
            var title = NavigationSectionTitle(name);
            if (label is not null) label.Text = title;
            AutomationProperties.SetName(button, title);
        }

        var utilityNames = new[] { "Buscar", "Actualizar", "Menú" };
        foreach (var (button, name) in _utilities.Children.OfType<Button>().Zip(utilityNames))
            AutomationProperties.SetName(button, LocalizationService.Translate(name));
        AutomationProperties.SetName(_leftNavigationShoulder, LocalizationService.Translate("L1 / R1 · Cambiar pantalla"));
        AutomationProperties.SetName(_rightNavigationShoulder, LocalizationService.Translate("L1 / R1 · Cambiar pantalla"));
    }
    private static string NormalizeControllerLabels(string? value) => value?.Trim() switch
    {
        "playstation" or "PlayStation" => "playstation",
        "xbox" or "Xbox" => "xbox",
        _ => "automatic"
    };

    private void Search()
    {
        if (_screen == FriendsScreen && _detail is null) { OpenFriendsSearch(); return; }
        // (the search opens in the bar at the top, which these pages do not show)
        if (IsHomeTileScreen(_screen)) return;
        OpenInlineSearch(offers: _screen == "Ofertas");
    }
    // (profileName: the keys of the search, as when a profile is made, for a name of up to 32 characters)
    private void Keyboard(string title, string value, Action<string> accept, string extraCharacters = "", bool pushCurrentModal = false, bool profileName = false)
    {
        var panel = new StackPanel(); panel.Children.Add(Text(title, 32));
        var input = new TextBox { Text = value, FontSize = 26, MinHeight = 56 }; panel.Children.Add(input);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(input, UsesModernConsolePresentation);
        if (profileName)
        {
            input.MaxLength = 32;
            input.Margin = new Thickness(0, 0, 0, 16);
            AddProfileNameKeyboard(panel, input);
            var nameActions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            nameActions.Children.Add(Button("Limpiar", () => input.Clear()));
            nameActions.Children.Add(Button("Aceptar", () => { Dismiss(); accept(input.Text.Trim()); }));
            panel.Children.Add(nameActions); ShowModal(panel, pushCurrentModal);
            return;
        }
        var keys = new UniformGrid { Columns = 10, Margin = new Thickness(0, 15, 0, 10) };
        var keyboardCharacters = LocalizationService.CurrentCode == "es-ES" ? "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ÁÉÍÓÚÑ" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        foreach (var key in (keyboardCharacters + extraCharacters).Distinct()) { var ch = key; keys.Children.Add(Button(ch.ToString(), () => input.Text += ch)); }
        panel.Children.Add(keys);
        var actions = new WrapPanel(); actions.Children.Add(Button("Espacio", () => input.Text += " ")); actions.Children.Add(Button("Borrar", () => { if (input.Text.Length > 0) input.Text = input.Text[..^1]; })); actions.Children.Add(Button("Limpiar", () => input.Clear()));
        actions.Children.Add(Button("Aceptar", () => { Dismiss(); accept(input.Text.Trim()); })); panel.Children.Add(actions); ShowModal(panel, pushCurrentModal);
    }
    private async void Filters()
    {
        if (_screen == "Ofertas") { ShowControllerStoreFilters(); return; }
        await Safe(async () =>
        {
            var presets = await _library.PresetsAsync(); var collections = await _store.GetSidebarCollectionsAsync();
            var panel = new StackPanel(); panel.Children.Add(Text("Filtros guardados", 32));
            var current = _filter;
            var providers = new ComboBox
            {
                ItemsSource = ControllerLibraryService.ProviderOptions(current.Provider),
                DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = current.Provider, MinHeight = 56, FontSize = 24
            };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(providers, UsesModernConsolePresentation);
            panel.Children.Add(Text("Tienda (vacío: todas)", 20)); panel.Children.Add(providers);
            var categoryItems = new[] { new SidebarCollection(0, LocalizationService.Translate("Todas las colecciones"), new HashSet<long>()) }.Concat(collections).ToList();
            if (current.CollectionId is { } missingId && categoryItems.All(item => item.Id != missingId))
                categoryItems.Add(new SidebarCollection(missingId, LocalizationService.Format("Colección desconocida: {0}", missingId), new HashSet<long>()));
            var category = new ComboBox { ItemsSource = categoryItems, DisplayMemberPath = "Name", SelectedItem = categoryItems.FirstOrDefault(c => c.Id == current.CollectionId) ?? categoryItems[0], MinHeight = 56, FontSize = 24 };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(category, UsesModernConsolePresentation);
            panel.Children.Add(category);
            var fav = new CheckBox { Content = LocalizationService.Translate("Favoritos"), IsChecked = current.Favorites, MinHeight = 56 }; var installed = new CheckBox { Content = LocalizationService.Translate("Solo instalados"), IsChecked = current.Installed, MinHeight = 56 }; var hidden = new CheckBox { Content = LocalizationService.Translate("Ver ocultos"), IsChecked = current.Hidden, MinHeight = 56 };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(fav, UsesModernConsolePresentation);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(installed, UsesModernConsolePresentation);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(hidden, UsesModernConsolePresentation);
            panel.Children.Add(fav); panel.Children.Add(installed); panel.Children.Add(hidden);
            var sort = new ComboBox
            {
                ItemsSource = ControllerLibraryService.SortOptions(current.Sort),
                DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = current.Sort, MinHeight = 56, FontSize = 24
            }; panel.Children.Add(sort);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(sort, UsesModernConsolePresentation);
            ControllerFilter Read() => current with { Provider = providers.SelectedValue as string ?? current.Provider, CollectionId = category.SelectedItem is SidebarCollection c && c.Id != 0 ? c.Id : null, Favorites = fav.IsChecked == true, Installed = installed.IsChecked == true, Hidden = hidden.IsChecked == true, Sort = sort.SelectedValue as string ?? current.Sort };
            panel.Children.Add(Button("Aplicar", () => { _filter = Read(); Dismiss(); GoWithFilter("Biblioteca"); }));
            panel.Children.Add(Button("Guardar como…", () => { var preset = Read(); Dismiss(); Keyboard("Nombre del filtro", preset.Name, name => _ = Safe(async () => { if (name.Length is < 1 or > 80) throw new InvalidOperationException("El nombre debe tener entre 1 y 80 caracteres."); var saved = preset with { Id = Guid.NewGuid().ToString("N"), Name = name }; presets.Add(saved); await _library.SavePresetsAsync(presets); _filter = saved; await _store.SetPreferenceAsync("controller.lastPreset", saved.Id); GoWithFilter("Biblioteca"); })); }));
            foreach (var preset in presets)
            {
                var row = new WrapPanel(); row.Children.Add(RawAsyncButton(preset.Name, async () => { _filter = preset; await _store.SetPreferenceAsync("controller.lastPreset", preset.Id); Dismiss(); GoWithFilter("Biblioteca"); }));
                row.Children.Add(AsyncButton("Actualizar", async () => { var index = presets.FindIndex(p => p.Id == preset.Id); presets[index] = Read() with { Id = preset.Id, Name = preset.Name }; await _library.SavePresetsAsync(presets); Dismiss(); Filters(); }));
                row.Children.Add(Button("Renombrar", () => { Dismiss(); Keyboard("Nombre del filtro", preset.Name, name => _ = Safe(async () => { if (name.Length is < 1 or > 80) return; var index = presets.FindIndex(p => p.Id == preset.Id); presets[index] = preset with { Name = name }; await _library.SavePresetsAsync(presets); Filters(); })); }));
                row.Children.Add(AsyncButton("Eliminar", async () => { presets.Remove(preset); await _library.SavePresetsAsync(presets); Dismiss(); Filters(); })); panel.Children.Add(row);
            }
            panel.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); Dismiss(); GoWithFilter("Biblioteca"); })); ShowModal(panel);
        });
    }

    private void ShowControllerLibraryFilters()
    {
        if (_screen != "Biblioteca") return;
        var panel = new StackPanel();
        panel.Children.Add(Text("Filtros", 28));
        Button? selectedOption = null;

        void AddOption(string id, string label, bool compatibleOnly)
        {
            var isSelected = _libraryCompatibleOnly == compatibleOnly;
            var option = Button(LocalizationService.Translate(label) + (isSelected ? "  ✓" : ""),
                () => _ = Safe(() => SetLibraryCompatibilityFilterAsync(compatibleOnly)), translate: false);
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(option, UsesModernConsolePresentation);
            option.MinHeight = 64;
            option.Margin = new Thickness(0, 0, 0, 8);
            option.Tag = "library-compatibility-filter:" + id;
            AutomationProperties.SetName(option, LocalizationService.Translate(label));
            if (isSelected) selectedOption = option;
            panel.Children.Add(option);
        }

        AddOption("all", "Todos los juegos", compatibleOnly: false);
        AddOption("compatible", "Compatible con mando", compatibleOnly: true);
        ShowSelectorPopup(panel, System.Windows.Input.Keyboard.FocusedElement as FrameworkElement, selectedOption);
    }

    private async Task SetLibraryCompatibilityFilterAsync(bool compatibleOnly)
    {
        if (_libraryCompatibleOnly == compatibleOnly)
        {
            Dismiss();
            return;
        }

        await _store.SetPreferenceAsync(LibraryCompatibleOnlyPreferenceKey, compatibleOnly ? "true" : "false");
        _libraryCompatibleOnly = compatibleOnly;
        _page = 0;
        _focusedGame = null;
        Dismiss();
        if (_refreshing)
        {
            _generation++;
            _refreshing = false;
        }
        await ReloadAsync();
    }

    private Button CreateConsoleBackRow(Action action)
    {
        var button = Button("Volver", action);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(button, modern: true);
        button.MinHeight = 64;
        button.Margin = new Thickness(0, 8, 0, 0);
        button.Padding = new Thickness(16, 8, 16, 8);
        var icon = ControllerIcons.Create("Página anterior", 27);
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        var title = Text("Volver", 24);
        title.Margin = new Thickness(0);
        button.Content = LaunchLess.Desktop.Presentation.ConsoleComponents.CreateRowContent(icon, title, null);
        return button;
    }

    private void ApplyConsoleOverlayStyles(Panel content)
    {
        foreach (var control in Descendants(content).OfType<Control>())
        {
            switch (control)
            {
                case Button button:
                    if (VisualTreeHelper.GetParent(button) is StackPanel { Orientation: Orientation.Vertical })
                    {
                        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(button, modern: true);
                        button.Margin = new Thickness(0, 0, 0, 6);
                        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    }
                    else LaunchLess.Desktop.Presentation.ConsoleComponents.StyleButton(button, modern: true);
                    break;
                case CheckBox checkBox:
                    LaunchLess.Desktop.Presentation.ConsoleComponents.StyleFilterCheckBox(checkBox, modern: true);
                    break;
                case ComboBox comboBox:
                    LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(comboBox, modern: true);
                    break;
                case TextBox textBox:
                    LaunchLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(textBox, modern: true);
                    break;
            }
        }

        foreach (var list in Descendants(content).OfType<StackPanel>().Where(panel => panel.Orientation == Orientation.Vertical).ToArray())
        {
            for (var index = list.Children.Count - 2; index >= 0; index--)
            {
                if (list.Children[index] is not System.Windows.Controls.Button
                    || list.Children[index + 1] is not System.Windows.Controls.Button) continue;
                var divider = new Border { Height = 1, Margin = new Thickness(48, 0, 0, 0) };
                divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                list.Children.Insert(index + 1, divider);
            }
        }
    }

    private void Context(Game game, FrameworkElement? anchor = null)
    {
        _vm.SelectLibraryGameCommand.Execute(game);
        var panel = new StackPanel();
        panel.Children.Add(Button("Ver ficha y copias", () => { Dismiss(); SaveCurrentViewPosition(); _detail = game; Render(); }));
        panel.Children.Add(AsyncButton(game.IsFavorite ? "Quitar favorito" : "Añadir favorito", async () => { _vm.SelectedGame = game; await _vm.ToggleFavoriteCommand.ExecuteAsync(); Dismiss(); await ReloadAsync(); }));
        panel.Children.Add(Button("Editar en escritorio", () => { _vm.SelectedGame = game; _desktop(0); _vm.EditGameCommand.Execute(null); }));
        foreach (var copy in game.Copies.Where(copy => copy.IsInstalled))
            panel.Children.Add(AsyncButton(LocalizationService.Translate("Uninstall · ") + copy.DisplayLabel,
                async () => await ShowUninstallConfirmationAsync(game, copy)));
        ShowActionMenu(panel, anchor ?? System.Windows.Input.Keyboard.FocusedElement as FrameworkElement);
    }

    private void ShowDetailUninstallOptions(Game game, IReadOnlyList<GameCopy> installedCopies)
    {
        if (installedCopies.Count == 1)
        {
            _ = Safe(() => ShowUninstallConfirmationAsync(game, installedCopies[0]));
            return;
        }

        var panel = new StackPanel();
        foreach (var copy in installedCopies)
        {
            panel.Children.Add(Button(copy.DisplayLabel, () => _ = Safe(async () =>
            {
                Dismiss();
                await ShowUninstallConfirmationAsync(game, copy);
            })));
        }
        ShowModal(panel);
    }

    private async Task ShowUninstallConfirmationAsync(Game game, GameCopy copy)
    {
        var service = new GameUninstallService(_store, downloads: _vm.Downloads);
        var capability = await service.GetCapabilityAsync(copy);
        if (!capability.Available)
        {
            ShowConsoleActionWarning(capability.Reason, capability.MissingClientStore, "ExternalClientUninstallUnavailableTitle");
            return;
        }
        var confirm = new StackPanel(); confirm.Children.Add(RawText(LocalizationService.Format("Uninstall {0}?", game.Title), 32));
        confirm.Children.Add(RawText(copy.DisplayLabel, 19));
        confirm.Children.Add(Text("Installation folder", 18));
        confirm.Children.Add(RawText(capability.Location, 18));
        confirm.Children.Add(RawText(LocalizationService.Translate(capability.Reason), 18));
        confirm.Children.Add(Text("Your LaunchLess token and history will be preserved.", 18));
        confirm.Children.Add(AsyncButton("Confirmar desinstalación", async () =>
        {
            try
            {
                await service.UninstallAsync(copy);
                Dismiss();
                _notice.Text = LocalizationService.Translate("Se ha solicitado la desinstalación. Actualiza las instalaciones al terminar.");
            }
            catch (Exception error)
            {
                ShowConsoleActionWarning(error.Message, ExternalClientAvailability.InferMissingClientStore(copy, error), "ExternalClientUninstallUnavailableTitle");
            }
        }));
        ShowModal(confirm);
    }
    // backRow: false for a dialog with buttons of its own to leave it; footer: those buttons, kept in view under what scrolls;
    // width: a dialog narrower than the usual one, of that width
    private void ShowModal(Panel content, bool pushCurrentModal = false, bool backRow = true, double? width = null, FrameworkElement? footer = null)
    {
        CancelConsoleAchievementPreparation();
        if (pushCurrentModal && _modal is not null)
        {
            _modalStack.Push((_modal, _returnFocus));
            _modal.IsEnabled = false;
            _modal = null;
            _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        }
        else
        {
            DismissAllModals();
            _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        }
        ApplyConsoleOverlayStyles(content);
        var dock = new DockPanel();
        if (backRow) { var close = CreateConsoleBackRow(Dismiss); DockPanel.SetDock(close, Dock.Bottom); dock.Children.Add(close); }
        if (footer is not null) { DockPanel.SetDock(footer, Dock.Bottom); dock.Children.Add(footer); }
        dock.Children.Add(new ScrollViewer { Content = FocusOutlineViewport(content), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var border = new Border { Padding = new Thickness(32), Margin = new Thickness(Math.Max(20, Width * .12), 25, Math.Max(20, Width * .12), 25), Child = dock };
        if (width is { } narrow) { border.Width = Math.Min(narrow, Math.Max(320, ActualWidth - 40)); border.HorizontalAlignment = HorizontalAlignment.Center; }
        border.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        _modal = border; _root.Children.Add(border); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(border, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(border, KeyboardNavigationMode.Cycle); FocusFirst(content);
        ScheduleAccessibilityAppearance();
    }

    private void ShowSelectorPopup(Panel content, FrameworkElement? anchor, FrameworkElement? initialFocus = null)
    {
        CancelConsoleAchievementPreparation();
        var nestedInCurrentModal = _modal is not null && anchor is not null && IsInside(anchor, _modal);
        if (anchor is null || !anchor.IsDescendantOf(_root) || _root.ActualWidth <= 0 || _root.ActualHeight <= 0)
        {
            ShowModal(content, pushCurrentModal: nestedInCurrentModal);
            return;
        }

        if (nestedInCurrentModal && _modal is not null)
        {
            _modalStack.Push((_modal, _returnFocus));
            _modal.IsEnabled = false;
            _modal = null;
            _returnFocus = anchor;
        }
        else
        {
            DismissAllModals();
            _returnFocus = anchor;
        }
        ApplyConsoleOverlayStyles(content);

        const double edgeMargin = 24;
        const double anchorGap = 8;
        var viewportWidth = _root.ActualWidth;
        var viewportHeight = _root.ActualHeight;
        var focusBounds = GetConsoleFocusBounds(anchor);
        var popupWidth = Math.Min(440, Math.Max(240, viewportWidth - edgeMargin * 2));
        var popupMaxHeight = Math.Max(120, viewportHeight - edgeMargin * 2);
        var popup = new Border
        {
            Tag = "console-selector",
            Width = popupWidth,
            MaxHeight = popupMaxHeight,
            Padding = new Thickness(16),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new ScrollViewer
            {
                Content = FocusOutlineViewport(content),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = popupMaxHeight
            }
        };
        popup.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        popup.Measure(new Size(popupWidth, popupMaxHeight));
        var popupHeight = Math.Min(popupMaxHeight, popup.DesiredSize.Height);

        var spaceRight = viewportWidth - edgeMargin - focusBounds.Right;
        var spaceLeft = focusBounds.Left - edgeMargin;
        var left = spaceRight >= popupWidth + anchorGap
            ? focusBounds.Right + anchorGap
            : spaceLeft >= popupWidth + anchorGap
                ? focusBounds.Left - popupWidth - anchorGap
                : focusBounds.Right >= viewportWidth / 2
                    ? focusBounds.Right - popupWidth
                    : focusBounds.Left;
        left = Math.Clamp(left, edgeMargin, Math.Max(edgeMargin, viewportWidth - popupWidth - edgeMargin));

        var spaceBelow = viewportHeight - edgeMargin - focusBounds.Top;
        var spaceAbove = focusBounds.Bottom - edgeMargin;
        var top = popupHeight <= spaceBelow || spaceBelow >= spaceAbove
            ? focusBounds.Top
            : focusBounds.Bottom - popupHeight;
        top = Math.Clamp(top, edgeMargin, Math.Max(edgeMargin, viewportHeight - popupHeight - edgeMargin));
        popup.Margin = new Thickness(left, top, 0, 0);

        _modal = popup; _root.Children.Add(popup); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(popup, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(popup, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !ReferenceEquals(_modal, popup)) return;
            var target = initialFocus is { Focusable: true, IsEnabled: true, IsVisible: true } selectedOption
                && IsInside(selectedOption, popup)
                ? selectedOption
                : Descendants(content).OfType<Control>().FirstOrDefault(control => control.Focusable
                    && control.IsEnabled && control.IsVisible
                    && (control is ButtonBase or ComboBox or TextBoxBase or PasswordBox or Slider or ListBox));
            target?.Focus();
        }));
        ScheduleAccessibilityAppearance();
    }

    private void DismissAllModals()
    {
        while (_modalStack.Count > 0)
        {
            var (stacked, _) = _modalStack.Pop();
            _root.Children.Remove(stacked);
        }
        if (_modal?.Tag is ScreenshotViewerTag) CloseScreenshotViewer(immediate: true);
        Dismiss();
    }

    private void Dismiss()
    {
        CloseInlineSearch();
        if (_modal is null)
        {
            if (_modalStack.Count == 0) _shell.IsEnabled = true;
            return;
        }
        if (_modal.Tag is ScreenshotViewerTag) { CloseScreenshotViewer(); return; }
        if (_modal.Tag is "console-quick-menu") CloseQuickMenuPanel();
        var returningFromSelector = string.Equals(_modal.Tag as string, "console-selector", StringComparison.Ordinal);
        _root.Children.Remove(_modal); _modal = null;
        var target = _returnFocus as FrameworkElement;
        if (returningFromSelector && target is not null) _focusSizeSnapTarget = target;
        if (_modalStack.Count > 0)
        {
            var (parentModal, parentReturnFocus) = _modalStack.Pop();
            _modal = parentModal;
            parentModal.IsEnabled = true;
            _shell.IsEnabled = false;
            _returnFocus = parentReturnFocus;
            if (target is { IsVisible: true, IsEnabled: true } && target.IsDescendantOf(_root) && target.Focus()) return;
            FocusFirst(parentModal);
            return;
        }
        _shell.IsEnabled = true;
        if (_screen == "Capturas") UpdateControllerHints();
        ScheduleConsoleAchievementPreparation();
        _returnFocus = null;
        if (target is { IsVisible: true, IsEnabled: true } && target.IsDescendantOf(_root) && target.Focus()) return;
        RestoreScreenFocusFallback();
    }

    private void RestoreScreenFocusFallback()
    {
        if (_screen == "Navegador")
        {
            if (_browserToolbarMode && _browserAddress.IsVisible) _browserAddress.Focus();
            else FocusCurrentSection();
            return;
        }
        if (_screen == "Tiendas" && _storefrontRoot.IsVisible) { FocusFirst(_storefrontRoot); return; }
        if (_screen == "Ofertas" && _storeRoot.IsVisible) { FocusFirst(_storeRoot); return; }
        // (the first control of Settings is now its search button: go back to the remembered row)
        if (_screen == "Ajustes" && _detail is null && !string.IsNullOrWhiteSpace(_settingsFocusId)) { FocusSettingsElement(_settingsFocusId); return; }
        if (_achievementPage && _achievementBackButton is { IsVisible: true } back) { back.Focus(); return; }
        if (_detailPrimaryButton is { IsVisible: true, IsEnabled: true }) { _detailPrimaryButton.Focus(); return; }
        if (FocusHomeRailSelection()) return;
        var selectedCard = _covers.FirstOrDefault(card => card.Tag is long id && id == _focusedGame && card.IsEnabled && card.IsVisible);
        if (selectedCard is not null) { selectedCard.Focus(); return; }
        FocusFirst(_body);
    }
    private void Back()
    {
        PlayConsoleSound(Services.Media.UiSound.Back);
        if (_modal?.Tag is string modalTag && modalTag is "console-quick-menu" or "console-profile-switcher")
        { BackQuickMenu(); return; }
        if (_modal?.Tag is "rare-trophy-detail") { CloseRareTrophy(); return; }
        if (HandleConsoleSteamChatBack()) return;
        if (ExitAvatarCropZoomEditing()) return;
        if (_modal is not null) { Dismiss(); return; }
        if (_screen == "Descargas" && _downloadSelectorOpen) { CloseConsoleDownloadSelection(); return; }
        if (_screen == "Ajustes" && BackSettings()) return;
        if (_screen == "Ofertas") { BackControllerStore(); return; }
        if (_achievementPage)
        {
            _achievementPage = false;
            if (_achievementFromHome) { _detail = null; _restoreHomeAchievementFocus = true; }
            else if (_achievementFromTrophyLibrary) { _detail = null; _restoreTrophyFocus = true; }
            else _restoreDetailAchievementFocus = true;
            _achievementFromHome = false; _achievementFromTrophyLibrary = false;
            Render();
            return;
        }
        if (_detail is not null) { CancelSteamTrailerPreview(stopAnyTrailer: true); _detail = null; Render(); return; }
        if (!string.IsNullOrWhiteSpace(_filter.Search)) { _filter = _filter with { Search = "" }; GoWithFilter("Biblioteca"); return; }
        if (IsHomeTileScreen(_screen)) { BackHomeTilePage(); return; }
        if (_screen != "Inicio") Go("Inicio"); else QuickMenu();
    }
    private void KeyInput(object sender, KeyEventArgs e)
    {
        // F10 and Alt combinations arrive as Key.System; the key itself is in SystemKey.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        _inputMode.ObserveKey(key);
        if (_loadingScreen is not null)
        {
            if (e.Key == Key.F11) { Close(); e.Handled = true; return; }
            if (_loadingRecovery && e.Key is Key.Up or Key.Down or Key.Return or Key.Escape)
                Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Escape => ControllerAction.Back, _ => ControllerAction.Confirm });
            e.Handled = !_loadingRecovery || e.Key != Key.Tab;
            return;
        }
        if (HandleConsoleSteamChatKey(e)) return;
        if (_entryOverlay is not null) { e.Handled = true; return; }
        if (ShowingHome && _modal is null && !_consoleProfileSigningIn
            && key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Return or Key.Space
            && !HasUsableConsoleFocus(System.Windows.Input.Keyboard.FocusedElement))
            FocusHomeRailSelection();
        if (_launchOverlay is not null)
        {
            if (e.Key == Key.Escape) { DismissLaunchOverlayByUser(); e.Handled = true; }
            else if (e.Key is not (Key.Tab or Key.Return or Key.Space or Key.Left or Key.Right or Key.Up or Key.Down)) e.Handled = true;
            return;
        }
        if (_modal?.Tag is "rare-trophy-detail" && e.Key is Key.Escape or Key.Back or Key.Return or Key.Space)
        {
            CloseRareTrophy();
            e.Handled = true;
            return;
        }
        if (HandleScreenshotViewerKey(e)) return;
        if (key == Key.M && System.Windows.Input.Keyboard.Modifiers == ModifierKeys.None && CanToggleHomeTrailerAudio)
        {
            if (!e.IsRepeat) ToggleHomeTrailerAudio();
            e.Handled = true;
            return;
        }
        if (_screen == SurpriseScreen && _modal is null && e.Key is Key.Return or Key.Space && SkipSurpriseSpin())
        { e.Handled = true; return; }
        if (_modal is ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag } && HandleNewsFeedKeyboardKey(e)) return;
        if (_modal is ConsoleVirtualKeyboard { Tag: FriendNicknameKeyboardTag } && HandleFriendNicknameKeyboardKey(e)) return;
        if (_modal is null && e.Key is Key.Return or Key.Space
            && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement shot && OpenScreenshotFromCard(shot))
        { e.Handled = true; return; }
        if (_searchOpen && HandleInlineSearchKey(e)) return;
        if (_achievementPage && _modal is null && e.Key is Key.Return or Key.Space
            && TryOpenAchievementDetail(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement))
        {
            e.Handled = true;
            return;
        }
        if (_achievementPage && _modal is null && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left, _ => ControllerAction.Right });
            e.Handled = true;
            return;
        }
        if (_screen == "Tiendas" && _modal is null) { if (e.Key == Key.F11) { Close(); e.Handled = true; } return; }
        if (_screen == "Navegador" && _modal is null && HandleBrowserPhysicalKey(e)) return;
        if (HandleQuickMusicPreviewKeyDown(e)) return;
        if (_modal?.Tag is "console-quick-menu" && _quickMenuPanel == QuickMenuPanel.Sound
            && System.Windows.Input.Keyboard.FocusedElement is { } audioControl
            && (ReferenceEquals(audioControl, _quickAudioVolumeSlider)
                || ReferenceEquals(audioControl, _quickAudioOutputSelector) && _quickAudioOutputSelector is { IsDropDownOpen: false })
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Return or Key.Space)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left, Key.Right => ControllerAction.Right, _ => ControllerAction.Confirm });
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement screenshot
            && ReturnHomeScreenshotFocusToActions(screenshot))
        { e.Handled = true; return; }
        if (e.Key is Key.Left or Key.Right && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement screenshotCard
            && MoveHomeScreenshotFocus(screenshotCard, e.Key == Key.Right))
        { e.Handled = true; return; }
        if (_modal is null && e.Key is Key.Up or Key.Down or Key.Left or Key.Right
            && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement pageItem
            && (GamePageActive && _gameBands.Any(band => band.Items.Contains(pageItem)) || IsStoreDetailBandItem(pageItem)))
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Left => ControllerAction.Left, _ => ControllerAction.Right });
            e.Handled = true; return;
        }
        if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement zoomTarget
            && ReferenceEquals(zoomTarget, _avatarCropZoomSlider)
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Return or Key.Space)
        {
            Input(e.Key switch
            {
                Key.Up => ControllerAction.Up,
                Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left,
                Key.Right => ControllerAction.Right,
                _ => ControllerAction.Confirm
            });
            e.Handled = true;
            return;
        }
        if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement arrowTarget
            && (arrowTarget is Button || _screen == "Ajustes" && _modal is null && arrowTarget is Slider)
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Left => ControllerAction.Left, _ => ControllerAction.Right }); e.Handled = true; return;
        }
        if (key == Key.F11) { Close(); e.Handled = true; return; }
        if (key == Key.Escape) { Back(); e.Handled = true; return; }
        var modifiers = System.Windows.Input.Keyboard.Modifiers;
        if (_modal is null && ConsoleKeyMap.Translate(key, modifiers) is { } mapped
            && !ConsoleKeyMap.BelongsToFocusedSurface(key, System.Windows.Input.Keyboard.FocusedElement is TextBox, _screen == "Navegador"))
        {
            if (mapped == ControllerAction.Back) Back(); else Input(mapped);
            e.Handled = true; return;
        }
        if (key == Key.F10) { QuickMenu(); e.Handled = true; return; }
        if (key == Key.F && modifiers == ModifierKeys.Control) { Search(); e.Handled = true; }
    }
    private void Input(ControllerAction action)
    {
        if (TakeActionForIdleScreen()) return;
        if (action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right) MarkDirectionalInput();
        else if (action == ControllerAction.Back && _loadingScreen is null) PlayConsoleSound(Services.Media.UiSound.Back);
        if (_loadingScreen is not null)
        {
            if (_loadingRecovery)
            {
                var buttons = Descendants(_loadingScreen).OfType<Button>().ToArray();
                var recoveryFocus = System.Windows.Input.Keyboard.FocusedElement as Button;
                if (action == ControllerAction.Back) { Close(); return; }
                if (action == ControllerAction.Confirm) { recoveryFocus?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); return; }
                if (buttons.Length > 0 && action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
                {
                    var index = Array.IndexOf(buttons, recoveryFocus);
                    var step = action is ControllerAction.Up or ControllerAction.Left ? -1 : 1;
                    buttons[(index + step + buttons.Length) % buttons.Length].Focus();
                }
            }
            return;
        }
        if (_modal?.Tag is "rare-trophy-detail")
        {
            if (action is ControllerAction.Confirm or ControllerAction.Back or ControllerAction.Context or ControllerAction.Search)
                CloseRareTrophy();
            return;
        }
        if (_modal?.Tag is ScreenshotViewerTag) { HandleScreenshotViewerInput(action); return; }
        if (_gameSaveWindow is { IsVisible: true }) { HandleGameSaveWindowInput(action); return; }
        if (action == ControllerAction.RightStickClick && CanToggleHomeTrailerAudio)
        {
            ToggleHomeTrailerAudio();
            return;
        }
        if (_videoPlayback?.HandleControllerAction(action) == true) return;
        if (_entryOverlay is not null || _consoleProfileSigningIn) return;
        // while the Surprise me wheel turns, Accept makes it settle on its winner
        if (_screen == SurpriseScreen && _modal is null && action == ControllerAction.Confirm && SkipSurpriseSpin()) return;
        if (_launchOverlay is not null)
        {
            if (action == ControllerAction.Back) DismissLaunchOverlayByUser();
            else if (action == ControllerAction.Confirm && System.Windows.Input.Keyboard.FocusedElement is Button launchAction)
                launchAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (action is ControllerAction.Left or ControllerAction.Up)
                _launchOverlay.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            else if (action is ControllerAction.Right or ControllerAction.Down)
                _launchOverlay.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            return;
        }
        var physicalConfirm = action == ControllerAction.Confirm;
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        if (_searchOpen && HandleInlineSearchAction(action)) return;
        if (_modal is ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag or FriendNicknameKeyboardTag } feedKeyboard
            && feedKeyboard.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search))) return;
        if (_modal is null && _screen == "Navegador" && _browserKeyboard.Visibility == Visibility.Visible)
        { HandleControllerBrowserAction(action); return; }
        if (_modal is null && _screen == "Tiendas" && _storefrontView?.KeyboardVisible == true)
        {
            _storefrontView.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search));
            return;
        }
        if (action is ControllerAction.Next or ControllerAction.Previous && _modal is null)
        {
        if (_achievementPage || IsHomeTileScreen(_screen)) return;
        var screens = _navigationOrder.ToArray();
        var index = Array.IndexOf(screens, _screen);
        var transitionDirection = action == ControllerAction.Next ? 1 : -1;
        PlayConsoleSound(Services.Media.UiSound.Section);
        GoInDirection(screens[(index + (transitionDirection > 0 ? 1 : screens.Length - 1)) % screens.Length], transitionDirection);
        return;
        }
        var currentFocus = System.Windows.Input.Keyboard.FocusedElement ?? FocusManager.GetFocusedElement(this);
        if (ShowingHome && _modal is null
            && action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down or ControllerAction.Confirm
            && !HasUsableConsoleFocus(currentFocus) && FocusHomeRailSelection())
            currentFocus = System.Windows.Input.Keyboard.FocusedElement;
        if (_screen == "Tiendas" && _modal is null && _storefrontView is not null
            && !(IsNavigationButton(currentFocus) && _storefrontView.ControllerToolbar))
        { _storefrontView.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search)); return; }
        if (HandleAchievementDirectionalInput(action, currentFocus as FrameworkElement)) return;
        if (_modal is null && (_screen != "Navegador" || _browserToolbarMode) && IsNavigationButton(currentFocus)
            && action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
        { MoveNavigationFocus(action); return; }
        if (_screen == "Navegador" && _modal is null && _browserToolbarMode && action == ControllerAction.Up
            && _browserKeyboard.Visibility != Visibility.Visible)
        { FocusCurrentSection(); return; }
        if (_screen == "Navegador" && _modal is null) { HandleControllerBrowserAction(action); return; }
        if (_screen == "Ofertas" && _modal is null && HandleControllerStoreInput(action)) return;
        if (_achievementPage && _modal is null && action == ControllerAction.RightTrigger) return;
        if (action == ControllerAction.Back) { Back(); return; }
        // Menu / Options is the quick menu, as on a console; the options of the thing in focus are on X / square.
        if (action == ControllerAction.Menu)
        {
            if (_modal is not null) Back(); else QuickMenu();
            return;
        }
        // View / Create opens the captures (the pad's own capture button).
        if (action == ControllerAction.View)
        {
            if (_modal is null && _screen != "Capturas") Go("Capturas");
            return;
        }
        if (action == ControllerAction.Search && _modal is null) { Search(); return; }
        if (action == ControllerAction.Context && _modal is null)
        {
            if (_screen == "Capturas" && TryShowCaptureOptions()) return;
            if (GamePageActive && _detail is { } pageGame) { ShowGameOptions(pageGame, null); return; }
            if (_screen is ("Inicio" or "Biblioteca") && _focusedGame is { } id && _games.FirstOrDefault(g => g.Id == id) is { } game) Context(game);
            else if (_detail is { } detail) Context(detail);
            return; }
        var focused = currentFocus as FrameworkElement;
        if (_modal is null && _screen == "Ajustes" && action == ControllerAction.Up
            && focused is Button { Tag: "settings-search" } && FocusCurrentSection()) return;
        if (HandleGamePageInput(action, focused)) return;
        if (_profileLookDirectional?.Invoke(action, focused) == true) return;
        if (HandleQuickMenuDirectionalInput(action, focused)) return;
        if (HandleConsoleProfileSwitcherDirectionalInput(action, focused)) return;
        if (_modal?.Tag is string profileTag && profileTag == "console-profile-switcher"
            && _quickProfileCreationLayer is not null && focused is TextBox && action == ControllerAction.Confirm)
        {
            _quickProfileCreateButton?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return;
        }
        if (_modal is null && action == ControllerAction.Up && ReturnHomeAchievementFocusToPlay(focused)) return;
        if (_modal is null && action == ControllerAction.Up && ReturnHomeActionFocusToGame(focused)) return;
        if (_modal is null && action == ControllerAction.Up && ReturnHomeScreenshotFocusToActions(focused)) return;
        if (_modal is null && (HandleHomeTileInput(focused, action) || HandleActivityInput(focused, action) || HandleNewsInput(focused, action)
            || HandleFriendsPageDirection(focused, action))) return;
        if (_modal is null && action == ControllerAction.Down && MoveHomeCoverFocusToActions(focused)) return;
        if (_modal is null && (action is ControllerAction.Left or ControllerAction.Right)
            && MoveHomeScreenshotFocus(focused, action == ControllerAction.Right)) return;
        if (_modal is null && (action is ControllerAction.Left or ControllerAction.Right)
            && MoveHomeCoverFocus(focused, action == ControllerAction.Right)) return;
        if (_modal is null && _screen == "Perfil" && HandleConsoleProfileDirectionalInput(focused, action)) return;
        if (HandleTrophyLibraryPageInput(action, focused)) return;
        if (_modal is null && focused is Button { Tag: long } cover && _screen == "Biblioteca" && action is ControllerAction.Left or ControllerAction.Right)
        {
            var index = _covers.IndexOf(cover);
            if (index >= 0)
            {
                var columns = LibraryColumns;
                var row = index / columns;
                var column = index % columns;
                var pageSize = LibraryPageSize;
                if (action == ControllerAction.Right && (column == columns - 1 || index == _covers.Count - 1)
                    && (_page + 1) * pageSize < _games.Count)
                {
                    _page++;
                    var targetIndex = Math.Min(_games.Count - 1, _page * pageSize + row * columns);
                    _focusedGame = _games[targetIndex].Id;
                    Render();
                    return;
                }
                if (action == ControllerAction.Left && column == 0 && _page > 0)
                {
                    _page--;
                    var targetIndex = Math.Min(_games.Count - 1, _page * pageSize + row * columns + columns - 1);
                    _focusedGame = _games[targetIndex].Id;
                    Render();
                    return;
                }
            }
        }
        if (ReferenceEquals(focused, _quickAudioOutputSelector) && _quickAudioOutputSelector is { } audioSelector && action == ControllerAction.Confirm)
        { audioSelector.IsDropDownOpen = !audioSelector.IsDropDownOpen; return; }
        if (focused is ComboBox selectedCombo && action == ControllerAction.Confirm)
        { selectedCombo.SelectedIndex = (selectedCombo.SelectedIndex + 1) % Math.Max(1, selectedCombo.Items.Count); return; }
        if (HandleConsoleSteamChatAction(action)) return;
        if (HandleAvatarCropZoomInput(action, focused)) return;
        if (focused is Slider slider && action is ControllerAction.Left or ControllerAction.Right)
        {
            slider.SetCurrentValue(Slider.ValueProperty,
                Math.Clamp(slider.Value + (action == ControllerAction.Right ? 1 : -1) * slider.SmallChange, slider.Minimum, slider.Maximum));
            return;
        }
        if (action == ControllerAction.Confirm)
        {
            if (_modal is null && focused is not null && OpenScreenshotFromCard(focused)) return;
            if (_modal is null && TryOpenAchievementDetail(focused)) return;
            if (focused is Button { Tag: "console-play" } && !physicalConfirm) return;
            if (focused is Button button && button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (focused is CheckBox check) { check.IsChecked = !check.IsChecked; check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
            return;
        }
        if (focused is ComboBox combo && action is ControllerAction.Left or ControllerAction.Right)
        { combo.SelectedIndex = Math.Clamp(combo.SelectedIndex + (action == ControllerAction.Right ? 1 : -1), 0, combo.Items.Count - 1); return; }
        if (ParentList(focused) is { } list && action is ControllerAction.Up or ControllerAction.Down)
        {
            if (action == ControllerAction.Up && list.SelectedIndex <= 0 && _modal is null)
            {
                FocusCurrentSection();
                return;
            }
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + (action == ControllerAction.Down ? 1 : -1), 0, list.Items.Count - 1);
            if (list.SelectedItem is not null) { list.ScrollIntoView(list.SelectedItem); if (_achievementPage && list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) is FrameworkElement item) { item.Focus(); item.BringIntoView(); } } return;
        }
        if (action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right && TryMoveCaptureFocus(action)) return;
        var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
        var next = focused?.PredictFocus(direction) as FrameworkElement;
        if (action == ControllerAction.Up && IsNavigationButton(next) && _modal is null) { FocusCurrentSection(); return; }
        if (action == ControllerAction.Up && _modal is null && focused is not null && IsInside(focused, _contentHost)
            && (next is null || !IsInside(next, _contentHost))) { FocusCurrentSection(); return; }
        if (_modal is not null && !Equals(_quickProfileCreationLayer?.Tag, "quick-profile-create")
            && action is ControllerAction.Up or ControllerAction.Down)
        {
            var controls = Descendants(_modal).OfType<Control>().Where(c => c.Focusable && c.IsEnabled && c.IsVisible && c is ButtonBase or ComboBox or TextBox or Slider or ListBox).ToList();
            var index = controls.FindIndex(c => c == focused);
            if (controls.Count > 0) { var target = controls[(index + (action == ControllerAction.Down ? 1 : controls.Count - 1)) % controls.Count]; target.Focus(); BringConsoleFocusIntoView(target); }
            return;
        }
        if (next is not null && (_modal is null || IsInside(next, _modal))) { next.Focus(); BringConsoleFocusIntoView(next); }
    }
    private bool IsNavigationButton(IInputElement? element) => element is Button button && (_navButtons.Values.Contains(button) || _utilities.Children.Contains(button));
    private bool HasUsableConsoleFocus(IInputElement? element) =>
        element is FrameworkElement { Focusable: true, IsVisible: true, IsEnabled: true } active
        && active is not (ScrollViewer or ScrollContentPresenter)
        && active.IsDescendantOf(_root);
    private bool FocusCurrentSection()
    {
        if (_modal is not null) return false;
        if (_achievementPage && _achievementBackButton is { IsVisible: true } back) return back.Focus();
        var button = _screen == "Ajustes" ? _quickMenuButton : _navButtons.GetValueOrDefault(_screen);
        if (button is not { IsEnabled: true, IsVisible: true } || !button.Focus()) return false;
        BringConsoleFocusIntoView(button);
        return true;
    }
    private void MoveNavigationFocus(ControllerAction action)
    {
        if (System.Windows.Input.Keyboard.FocusedElement is not Button focused) return;
        if (action == ControllerAction.Up) return;
        if (action == ControllerAction.Down)
        {
            if (_screen == "Navegador") { _browserToolbarMode = true; FocusBrowserToolbar(); }
            else if (_screen == "Ajustes") FocusSettingsElement(_settingsFocusId);
            else if (_screen == "Inicio" && _detail is null && FocusHomeRailSelection()) { }
            else if (_screen == ActivityScreen && FocusActivityCard()) { }
            else FocusFirst(_screen == "Tiendas" ? _storefrontRoot : _screen == "Ofertas" ? _storeRoot : _body);
            return;
        }
        var navigation = _navigationOrder.Select(name => _navButtons[name]).Concat(_utilities.Children.OfType<Button>()).Where(button => button.IsVisible && button.IsEnabled).ToArray();
        var index = Array.IndexOf(navigation, focused);
        if (index >= 0) navigation[(index + (action == ControllerAction.Left ? navigation.Length - 1 : 1)) % navigation.Length].Focus();
    }

    private int _homeWheelRemainder;

    // The mouse wheel walks the Home rail one game per notch, like Left/Right: down or towards you moves on, up moves back.
    // A finer wheel or touchpad adds up its small steps; the page under the rail does not scroll.
    private void HomeRail_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_screen != "Inicio" || _detail is not null || _modal is not null || _homeRailItems.Count == 0) return;
        _homeWheelRemainder += e.Delta;
        var steps = _homeWheelRemainder / System.Windows.Input.Mouse.MouseWheelDeltaForOneLine;
        if (steps == 0) return;
        _homeWheelRemainder -= steps * System.Windows.Input.Mouse.MouseWheelDeltaForOneLine;
        var focused = System.Windows.Input.Keyboard.FocusedElement as Button;
        var index = focused is null ? -1 : _homeRailItems.IndexOf(focused);
        if (index < 0)
        {
            // the focus is elsewhere on Home: start from the game shown above, else from the first cover
            var shown = _focusedGame is { } gameId ? _covers.FirstOrDefault(cover => cover.Tag is long id && id == gameId) : null;
            index = shown is null ? _homeRailItems.IndexOf(_covers.FirstOrDefault()!) : _homeRailItems.IndexOf(shown);
            if (index < 0) index = 0;
            steps -= steps > 0 ? 1 : -1;
        }
        var target = Math.Clamp(index - steps, 0, _homeRailItems.Count - 1);
        if (target == index && focused is not null && _homeRailItems.Contains(focused)) return;
        MarkDirectionalInput();
        if (_homeRailItems[target].Focus()) BringConsoleFocusIntoView(_homeRailItems[target]);
    }

    private bool MoveHomeCoverFocus(FrameworkElement? focused, bool forward)
    {
        if (_screen != "Inicio" || _detail is not null || focused is not Button cover) return false;
        var index = _homeRailItems.IndexOf(cover);
        if (index < 0) return false;

        var nextIndex = index + (forward ? 1 : -1);
        if (nextIndex >= 0 && nextIndex < _homeRailItems.Count && _homeRailItems[nextIndex].Focus())
            BringConsoleFocusIntoView(_homeRailItems[nextIndex]);
        return true;
    }

    private void ApplyNavigationOrder(IReadOnlyList<string> order)
    {
        if (_navigationItems is not Grid panel || _navButtons.Count == 0) return;
        var normalized = ControllerNavigationOrder.Normalize(ControllerNavigationOrder.Serialize(order), NavigationSections);
        _navigationOrder = normalized;
        LayoutNavigationButtons(panel, normalized.Where(_navButtons.ContainsKey).Select(section => _navButtons[section]));
    }

    // Auto columns for the sections with star spacers between them (half
    // spacers at both ends), so every gap between labels is the same.
    private static void LayoutNavigationButtons(Grid panel, IEnumerable<Button> buttons)
    {
        panel.Children.Clear(); panel.ColumnDefinitions.Clear();
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(.5, GridUnitType.Star) });
        var first = true;
        foreach (var button in buttons)
        {
            if (!first) panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            first = false;
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(button, panel.ColumnDefinitions.Count - 1);
            panel.Children.Add(button);
        }
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(.5, GridUnitType.Star) });
    }
    private bool PlayStationControllerLabels => _labels == "playstation" || _labels == "automatic" && _input.PlayStation;
    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    { for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node)) if (node == ancestor) return true; return false; }
    private void FocusFirst(DependencyObject panel)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (_closed) return;
            if (ReferenceEquals(panel, _homeBody) && FocusHomeRailSelection()) return;
            if (ReferenceEquals(panel, _body) && _screen == "Capturas" && _detail is null
                && _captureCards.FirstOrDefault(card => card.Button.IsEnabled && card.Button.IsVisible) is { } firstCapture && firstCapture.Button.Focus()) return;
            var target = Descendants(panel).OfType<Control>().FirstOrDefault(c => c.Focusable && c.IsEnabled && c.IsVisible
            && c is ButtonBase or ComboBox or TextBoxBase or PasswordBox or Slider or ListBox); target?.Focus(); }));
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    { for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; } }
    private void VmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Profile)) _preparedLibraries.Clear();
        if (e.PropertyName == nameof(MainViewModel.Profile))
        {
            _videoPlayback?.Close();
            _trophyLibraryGames = null; _trophyLibraryProgress = null;
            if (!_closed && _screen == "Logros" && _detail is null && _modal is null) Render();
        }
        if (e.PropertyName == nameof(MainViewModel.StatusMessage)) _notice.Text = _vm.StatusMessage.Contains("automática está lista", StringComparison.OrdinalIgnoreCase) ? "" : _vm.StatusMessage;
        if (!_closed && _screen == "Descargas" && !_downloadSelectorOpen && _modal is null
            && e.PropertyName is nameof(MainViewModel.IsDownloadQueuePaused) or nameof(MainViewModel.DownloadRateLimitLabel)
                or nameof(MainViewModel.DownloadQueueSummary) or nameof(MainViewModel.DownloadRateLimitInput)
                or nameof(MainViewModel.HasDownloadStorageIssue) or nameof(MainViewModel.DownloadStorageIssueMessage))
        { RememberDownloadFocus(); Render(); }
    }

    private void VmActionWarningRequested(object? sender, ViewModels.ActionWarningEventArgs e)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => VmActionWarningRequested(sender, e)));
            return;
        }
        if (!IsVisible) return;
        ShowConsoleActionWarning(e.Message, e.MissingClientStore, e.Title);
    }

    private void DownloadJobs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    { if (!_closed && _screen == "Descargas" && !_downloadSelectorOpen && _modal is null) { RememberDownloadFocus(); Render(); } }

    private void DownloadQueue_JobChanged(Models.DownloadJob job)
    { if (!_closed && _screen == "Descargas") _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed || _screen != "Descargas" || _downloadSelectorOpen || _modal is not null) return;
            if (_downloadProgressViews.TryGetValue(job.Id, out var view) && view.Signature == DownloadViewSignature(job))
            {
                view.State.Text = job.StateLabel;
                view.Label.Text = DownloadProgressText(job);
                view.Progress.Value = job.DisplayProgressPercent;
                view.Progress.IsIndeterminate = job.IsProgressIndeterminate;
                return;
            }
            RememberDownloadFocus(); Render();
        })); }

    private readonly Dictionary<string, (string Signature, TextBlock State, TextBlock Label, ProgressBar Progress)> _downloadProgressViews = new();
    private static string DownloadViewSignature(Models.DownloadJob job) =>
        $"{job.State}|{job.Operation}|{job.ProgressPhase}|{job.ScheduledForUtc:O}|{job.LocalizedErrorMessage}|{job.Priority}|{job.QueueOrder}|{job.CanPause}|{job.CanChangePriority}|{job.CanResume}|{job.CanRetry}|{job.CanDeletePartial}|{job.CanRemoveHistory}";
    private static string DownloadProgressText(Models.DownloadJob job) => job.ProgressLabel
        + (string.IsNullOrWhiteSpace(job.SpeedLabel) ? "" : " · " + job.SpeedLabel)
        + (string.IsNullOrWhiteSpace(job.EtaLabel) ? "" : " · " + job.EtaLabel);

    private void RememberDownloadFocus()
    {
        if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused && focused.Tag is string tag && tag.StartsWith("download:", StringComparison.Ordinal))
            _downloadFocusTag = tag;
    }

    private void RenderDownloads()
    {
        _downloadProgressViews.Clear();
        if (_downloadSelectorOpen) { RenderConsoleDownloadSelection(); return; }
        _body.Children.Add(Text("Descargas", 34));

        var queueActions = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
        void AddQueueAction(string id, string title, Action action)
        {
            var button = DownloadToolbarButton(title, action);
            button.Tag = id;
            queueActions.Children.Add(button);
        }
        AddQueueAction("downloads:pause-queue", _vm.IsDownloadQueuePaused ? "Reanudar cola" : "Pausar cola",
            () => _vm.ToggleDownloadQueuePauseCommand.Execute(null));
        var downloadButton = DownloadToolbarButton(LocalizationService.TranslateKey("DownloadsQueueAction"), OpenConsoleDownloadSelection);
        downloadButton.Width = 240;
        downloadButton.Tag = "downloads:queue";
        queueActions.Children.Add(downloadButton);
        var speedOptions = new List<(string Id, string Label)>
        {
            ("0", "Sin límite"), ("1", "1 MiB/s"), ("5", "5 MiB/s"), ("10", "10 MiB/s"), ("25", "25 MiB/s"), ("custom", "Límite personalizado")
        };
        var currentRate = _vm.Downloads.MaxDownloadBytesPerSecond;
        var currentMiBExact = currentRate / 1048576m;
        var presetId = currentRate == 0 ? "0" : currentRate % 1048576 == 0 ? ((long)currentMiBExact).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        var selectedRate = speedOptions.Any(option => option.Id == presetId) ? presetId : "current-custom";
        if (selectedRate == "current-custom") speedOptions.Insert(5, (selectedRate, $"{currentMiBExact:0.##} MiB/s (actual)"));
        var speedSelector = CreateConsoleValueSelector("downloads:speed", "Límite de velocidad", "Velocidad global de las descargas de juegos y sus dependencias.",
            "Descargas", selectedRate, speedOptions, value =>
            {
                if (value == "custom") Keyboard("Límite máximo (MiB/s)", _vm.DownloadRateLimitInput, input =>
                {
                    _vm.DownloadRateLimitInput = input;
                    _vm.ApplyDownloadRateLimitCommand.Execute(null);
                });
                else if (value != "current-custom") _vm.SetDownloadRateLimitPresetCommand.Execute(value);
            });
        StyleDownloadValueSelector(speedSelector.Row, "Límite de velocidad");
        queueActions.Children.Add(speedSelector.Row);
        _body.Children.Add(queueActions);
        BoundText(_body, nameof(MainViewModel.DownloadQueueSummary), 17);
        BoundText(_body, nameof(MainViewModel.DownloadStatus), 19);
        if (_vm.HasDownloadStorageIssue)
        {
            BoundText(_body, nameof(MainViewModel.DownloadStorageIssueMessage), 19);
            var retryQueue = Button(_vm.RetryDownloadQueueLabel, () => _vm.RetryDownloadStorageCommand.Execute(null));
            retryQueue.Tag = "downloads:retry-storage";
            _body.Children.Add(retryQueue);
        }
        if (_vm.DownloadJobs.Count == 0)
        {
            _body.Children.Add(Text("The queue is empty. Select an Epic, GOG, or Amazon Games copy in your library to get started.", 20));
            FocusFirst(_body); return;
        }

        var active = _vm.ActiveDownloadJob;
        if (active is not null)
        {
            AddDownloadsSection("Current activity", 1);
            var activeContent = new StackPanel();
            activeContent.Children.Add(RawText(active.Title, 26));
            var activeMeta = RawText(active.Store + " · " + active.OperationLabel + " · " + active.ProgressPhaseLabel, 18);
            activeMeta.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            activeContent.Children.Add(activeMeta);
            var activeState = RawText(active.StateLabel, 18);
            activeContent.Children.Add(activeState);
            var activeLabel = RawText(DownloadProgressText(active), 18);
            activeLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            activeContent.Children.Add(activeLabel);
            var activeProgress = new ProgressBar { Minimum = 0, Maximum = 100, Value = active.DisplayProgressPercent,
                IsIndeterminate = active.IsProgressIndeterminate, Height = 14, Margin = new Thickness(0, 0, 0, 14) };
            activeProgress.SetResourceReference(ProgressBar.ForegroundProperty, "AccentBrush");
            activeProgress.SetResourceReference(ProgressBar.BackgroundProperty, "RaisedBrush");
            activeContent.Children.Add(activeProgress);
            _downloadProgressViews[active.Id] = (DownloadViewSignature(active), activeState, activeLabel, activeProgress);
            var activeActions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            void AddActiveAction(string key, string label, Action action)
            {
                var button = Button(label, action);
                button.Tag = $"download:{active.Id}:{key}";
                button.GotKeyboardFocus += (_, _) => _downloadFocusTag = button.Tag as string;
                activeActions.Children.Add(button);
            }
            AddActiveAction("activity-details", "Activity details", () => ShowDownloadActivityDetails(active));
            AddActiveAction("pause", "Pause", () => _vm.PauseDownloadCommand.Execute(active.Id));
            AddActiveAction("cancel", "Cancel", () => _vm.CancelDownloadCommand.Execute(active.Id));
            activeContent.Children.Add(activeActions);
            var activeRow = new Border { Child = activeContent, Margin = new Thickness(0, 0, 0, 14), Padding = new Thickness(20, 14, 20, 12) };
            activeRow.Tag = $"download-job:{active.Id}";
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(activeRow, UsesModernConsolePresentation);
            _body.Children.Add(activeRow);
        }

        AddDownloadsSection("Up next", _vm.QueuedDownloadJobs.Count);
        foreach (var job in _vm.QueuedDownloadJobs.ToArray()) AddDownloadJobRow(job, "queue");
        AddDownloadsSection("Scheduled", _vm.ScheduledDownloadJobs.Count);
        foreach (var job in _vm.ScheduledDownloadJobs.ToArray()) AddDownloadJobRow(job, "scheduled");
        AddDownloadsSection("Needs attention", _vm.AttentionDownloadJobs.Count);
        foreach (var job in _vm.AttentionDownloadJobs.ToArray()) AddDownloadJobRow(job, "attention");

        var historyToggle = Button(LocalizationService.Format(_downloadsHistoryExpanded ? "Hide history ({0})" : "History ({0})", _vm.HistoryDownloadJobs.Count),
            () => { _downloadsHistoryExpanded = !_downloadsHistoryExpanded; _downloadFocusTag = "downloads:history"; Render(); }, translate: false);
        historyToggle.Tag = "downloads:history";
        historyToggle.GotKeyboardFocus += (_, _) => _downloadFocusTag = "downloads:history";
        _body.Children.Add(historyToggle);
        if (_downloadsHistoryExpanded)
        {
            var historyGrid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 6, 0, 12) };
            foreach (var job in _vm.HistoryDownloadJobs.ToArray())
                historyGrid.Children.Add(CreateDownloadHistoryCard(job));
            _body.Children.Add(historyGrid);
        }

        var restoreTag = _downloadFocusTag;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Descargas" || _downloadSelectorOpen || _modal is not null) return;
            var target = restoreTag is null ? null : Descendants(_body).OfType<Control>().FirstOrDefault(control => Equals(control.Tag, restoreTag) && control.IsEnabled && control.IsVisible);
            if (target is not null && target.Focus()) return;
            if (restoreTag is not null && TryGetDownloadFocusJobId(restoreTag) is { } jobId)
            {
                var jobs = Descendants(_body).OfType<Border>().Where(border => border.Tag is string tag && tag.StartsWith("download-job:", StringComparison.Ordinal)).ToArray();
                var currentIndex = Array.FindIndex(jobs, border => Equals(border.Tag, "download-job:" + jobId));
                var sameJobAction = currentIndex >= 0 ? Descendants(jobs[currentIndex]).OfType<Button>().FirstOrDefault(button => button.IsEnabled && button.IsVisible) : null;
                if (sameJobAction is not null && sameJobAction.Focus()) { _downloadFocusTag = sameJobAction.Tag as string; return; }
                for (var index = Math.Max(0, currentIndex + 1); index < jobs.Length; index++)
                {
                    var nextAction = Descendants(jobs[index]).OfType<Button>().FirstOrDefault(button => button.IsEnabled && button.IsVisible);
                    if (nextAction is null || !nextAction.Focus()) continue;
                    _downloadFocusTag = nextAction.Tag as string;
                    return;
                }
            }
            var first = Descendants(_body).OfType<Control>().FirstOrDefault(control => control.Focusable && control.IsEnabled && control.IsVisible);
            first?.Focus();
            if (first is not null) _downloadFocusTag = first.Tag as string;
        }));

        void AddDownloadsSection(string title, int count)
        {
            var heading = RawText(LocalizationService.Format("{0} · {1}", LocalizationService.Translate(title), count), 24);
            heading.FontWeight = FontWeights.SemiBold;
            _body.Children.Add(heading);
        }

        void AddDownloadJobRow(Models.DownloadJob job, string section)
        {
            var content = new StackPanel();
            content.Children.Add(RawText(job.Title, 24));
            var operation = RawText(job.Store + " · " + job.OperationLabel, 17);
            operation.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(operation);
            var state = RawText(job.StateLabel, 18);
            state.SetResourceReference(TextBlock.ForegroundProperty, job.State is "Failed" or "NeedsReview" or "NeedsAccount" ? "ErrorBrush" : "TextBrush");
            content.Children.Add(state);
            var labelText = section == "scheduled"
                ? job.ScheduledForLocalLabel + " · " + job.QueueSizeLabel
                : section == "history" ? job.StateLabel + " · " + job.ProgressLabel : DownloadProgressText(job);
            var progressLabel = RawText(labelText, 17);
            progressLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(progressLabel);
            var progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = job.DisplayProgressPercent,
                IsIndeterminate = job.IsProgressIndeterminate, Height = 12, Margin = new Thickness(0, 0, 0, 12) };
            progress.SetResourceReference(ProgressBar.ForegroundProperty, "AccentBrush");
            progress.SetResourceReference(ProgressBar.BackgroundProperty, "RaisedBrush");
            if (job.State is "Downloading" or "Queued" or "Paused") content.Children.Add(progress);
            _downloadProgressViews[job.Id] = (DownloadViewSignature(job), state, progressLabel, progress);
            if (!string.IsNullOrWhiteSpace(job.LocalizedErrorMessage)) content.Children.Add(Text(job.LocalizedErrorMessage, 17));

            if (job.CanChangePriority)
            {
                var priorityChoices = new[] { ("2", "Prioridad alta"), ("1", "Prioridad normal"), ("0", "Prioridad baja") };
                var prioritySelector = CreateConsoleValueSelector($"download:{job.Id}:priority", "Priority",
                    "Only changes the order of pending downloads.", "Descargas", ((int)job.Priority).ToString(), priorityChoices,
                    selected => { if (int.TryParse(selected, out var value)) _vm.SetDownloadPriorityCommand.Execute(new DownloadPriorityRequest(job.Id, (DownloadPriority)value)); });
                content.Children.Add(prioritySelector.Row);
            }

            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            void AddAction(string key, string label, Action action)
            {
                var button = Button(label, action);
                button.Tag = $"download:{job.Id}:{key}";
                button.GotKeyboardFocus += (_, _) => _downloadFocusTag = button.Tag as string;
                actions.Children.Add(button);
            }
            if (section == "scheduled")
            {
                AddAction("edit-schedule", "Edit schedule", () => OpenDownloadScheduleEditor(job));
                AddAction("now", "Download now", () => _vm.DownloadNextCommand.Execute(job.Id));
                AddAction("unschedule", "Remove schedule", () => _vm.RemoveDownloadScheduleCommand.Execute(job.Id));
                if (job.CanResume) AddAction("resume", "Resume", () => _vm.ResumeDownloadCommand.Execute(job.Id));
                if (job.CanPause) AddAction("pause", "Pause", () => _vm.PauseDownloadCommand.Execute(job.Id));
                AddAction("up", "Move up", () => _vm.MoveDownloadUpCommand.Execute(job.Id));
                AddAction("down", "Move down", () => _vm.MoveDownloadDownCommand.Execute(job.Id));
                AddAction("cancel", "Cancel", () => _vm.CancelDownloadCommand.Execute(job.Id));
            }
            else if (section == "history")
            {
                if (job.CanRemoveHistory) AddAction("remove", "Remove", () => _vm.RemoveDownloadCommand.Execute(job.Id));
            }
            else
            {
                if (job.CanRetry) AddAction("retry", "Retry", () => _vm.RetryDownloadCommand.Execute(job.Id));
                if (job.CanPause) AddAction("pause", "Pause", () => _vm.PauseDownloadCommand.Execute(job.Id));
                if (job.CanResume) AddAction("resume", "Resume", () => _vm.ResumeDownloadCommand.Execute(job.Id));
                if (job.CanChangePriority)
                {
                    AddAction("next", "Download next", () => _vm.DownloadNextCommand.Execute(job.Id));
                    AddAction("schedule", "Schedule…", () => OpenDownloadScheduleEditor(job));
                    AddAction("up", "Move up", () => _vm.MoveDownloadUpCommand.Execute(job.Id));
                    AddAction("down", "Move down", () => _vm.MoveDownloadDownCommand.Execute(job.Id));
                }
                if (job.CanCancel) AddAction("cancel", "Cancel", () => _vm.CancelDownloadCommand.Execute(job.Id));
                if (job.HasFailureDetails) AddAction("details", "Technical details", () =>
                {
                    var details = new StackPanel();
                    details.Children.Add(Text(job.LocalizedErrorMessage, 24));
                    details.Children.Add(Text(job.SafeFailureDiagnostic, 16));
                    details.Children.Add(Button("Close", Dismiss));
                    ShowModal(details);
                });
                if (job.CanDeletePartial) AddAction("remove-files", "Delete partial files", () =>
                {
                    var confirmation = new StackPanel();
                    confirmation.Children.Add(Text("Eliminar archivos parciales", 28));
                    confirmation.Children.Add(Text("Se eliminarán los archivos parciales de esta carpeta", 18));
                    confirmation.Children.Add(RawText(job.InstallPath, 18));
                    confirmation.Children.Add(Button("Cancelar", Dismiss));
                    confirmation.Children.Add(AsyncButton("Eliminar archivos parciales", async () =>
                    {
                        await _vm.Downloads.RemoveFromHistoryAsync(job.Id, true);
                        Dismiss();
                    }));
                    ShowModal(confirmation);
                });
            }
            content.Children.Add(actions);
            var row = new Border { Child = content, Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(20, 14, 20, 12) };
            row.Tag = $"download-job:{job.Id}";
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(row, UsesModernConsolePresentation);
            _body.Children.Add(row);
        }

        Border CreateDownloadHistoryCard(Models.DownloadJob job)
        {
            var game = _games.FirstOrDefault(item => item.Id == job.GameId)
                ?? _vm.Games.FirstOrDefault(item => item.Id == job.GameId);
            var coverSource = game is null ? null : ResolveArtwork(game.ArtworkSource, 240);

            var coverBorder = new Border
            {
                Width = 92,
                Height = 138,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            coverBorder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            if (coverSource is not null)
            {
                coverBorder.Child = new Image
                {
                    Source = coverSource,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                var fallback = RawText(GetProfileInitials(job.Title), 22);
                fallback.HorizontalAlignment = HorizontalAlignment.Center;
                fallback.VerticalAlignment = VerticalAlignment.Center;
                fallback.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                coverBorder.Child = fallback;
            }

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            info.Children.Add(CreateMarqueeTitle(job.Title, 18));

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            var storeIcon = CreateDownloadStoreIcon(job.Store, 15);
            if (storeIcon is not null)
            {
                storeIcon.Margin = new Thickness(0, 0, 6, 0);
                storeIcon.ToolTip = job.Store;
                metaRow.Children.Add(storeIcon);
            }
            var opText = RawText(job.OperationLabel, 14);
            opText.Margin = new Thickness(0);
            opText.VerticalAlignment = VerticalAlignment.Center;
            opText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            metaRow.Children.Add(opText);
            info.Children.Add(metaRow);

            var state = RawText(job.StateLabel, 14);
            state.Margin = new Thickness(0, 0, 0, 2);
            state.TextTrimming = TextTrimming.CharacterEllipsis;
            state.TextWrapping = TextWrapping.NoWrap;
            state.SetResourceReference(TextBlock.ForegroundProperty, job.State is "Failed" or "NeedsReview" or "NeedsAccount" ? "ErrorBrush" : "TextBrush");
            info.Children.Add(state);

            var progressLabel = RawText(job.ProgressLabel, 13);
            progressLabel.Margin = new Thickness(0);
            progressLabel.TextTrimming = TextTrimming.CharacterEllipsis;
            progressLabel.TextWrapping = TextWrapping.NoWrap;
            progressLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            info.Children.Add(progressLabel);

            var actions = new UniformGrid { Rows = 1, Margin = new Thickness(0, 8, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
            void AddHistoryAction(string key, string label, Action action)
            {
                var button = Button(label, action);
                button.Tag = $"download:{job.Id}:{key}";
                button.MinWidth = 0;
                button.MinHeight = 36;
                button.FontSize = 14;
                button.Padding = new Thickness(10, 4, 10, 4);
                button.Margin = new Thickness(0, 0, 6, 0);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.GotKeyboardFocus += (_, _) => _downloadFocusTag = button.Tag as string;
                actions.Children.Add(button);
            }
            if (job.CanResume) AddHistoryAction("resume", "Resume", () => _vm.ResumeDownloadCommand.Execute(job.Id));
            if (job.CanRetry) AddHistoryAction("retry", "Retry", () => _vm.RetryDownloadCommand.Execute(job.Id));
            if (job.CanRemoveHistory) AddHistoryAction("remove", "Remove", () => _vm.RemoveDownloadCommand.Execute(job.Id));

            var right = new Grid { Margin = new Thickness(12, 0, 0, 0) };
            right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(info, 0);
            Grid.SetRow(actions, 1);
            right.Children.Add(info);
            right.Children.Add(actions);

            var layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(coverBorder, 0);
            Grid.SetColumn(right, 1);
            layout.Children.Add(coverBorder);
            layout.Children.Add(right);

            var card = new Border
            {
                Child = layout,
                Margin = new Thickness(0, 0, 12, 12),
                Padding = new Thickness(12),
                Tag = $"download-job:{job.Id}"
            };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(card, UsesModernConsolePresentation);
            return card;
        }

        FrameworkElement? CreateDownloadStoreIcon(string store, double size)
        {
            var normalized = store?.Trim() ?? string.Empty;
            if (normalized.Contains("amazon", StringComparison.OrdinalIgnoreCase))
            {
                return new Image
                {
                    Source = new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Connections/amazon-games.png", UriKind.Absolute)),
                    Width = size + 3,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            var brush = TryFindResource("MutedBrush") as Brush ?? Brushes.White;
            if (LaunchLess.Desktop.Presentation.StoreLogos.Create(normalized, size, brush) is { } logo)
                return logo;
            return null;
        }

        FrameworkElement CreateMarqueeTitle(string title, double fontSize)
        {
            var shift = new TranslateTransform();
            var label = new TextBlock
            {
                Text = title,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                RenderTransform = shift
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

            var viewport = new Grid { ClipToBounds = true, Height = Math.Ceiling(fontSize * 1.4) };
            var canvas = new Canvas { ClipToBounds = false };
            canvas.Children.Add(label);
            viewport.Children.Add(canvas);

            void UpdateMarquee()
            {
                shift.BeginAnimation(TranslateTransform.XProperty, null);
                shift.X = 0;
                if (!MotionEnabled || viewport.ActualWidth <= 0) return;
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var overflow = label.DesiredSize.Width - viewport.ActualWidth;
                if (overflow <= 2) return;
                var travelSeconds = Math.Clamp(overflow / 36d, 1.8, 8.0);
                const double holdSeconds = 1.4;
                var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds + travelSeconds))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds * 2 + travelSeconds))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds * 2 + travelSeconds * 2))));
                shift.BeginAnimation(TranslateTransform.XProperty, animation);
            }

            viewport.Loaded += (_, _) => UpdateMarquee();
            viewport.SizeChanged += (_, _) => UpdateMarquee();
            viewport.Unloaded += (_, _) => shift.BeginAnimation(TranslateTransform.XProperty, null);
            return viewport;
        }
    }

    private bool _downloadsHistoryExpanded;

    private void ShowDownloadActivityDetails(Models.DownloadJob job)
    {
        var details = new StackPanel();
        details.Children.Add(Text("Activity details", 30));
        details.Children.Add(Text(job.Title + " · " + job.Store + " · " + job.OperationLabel, 20));
        details.Children.Add(RawText(LocalizationService.Format("Download: {0}", _vm.DownloadActivitySpeed), 20));
        details.Children.Add(RawText(LocalizationService.Format("Maximum in the last five minutes: {0}", _vm.DownloadActivityPeak), 20));
        details.Children.Add(RawText(LocalizationService.Format("Read: {0}", _vm.DownloadActivityRead), 20));
        details.Children.Add(RawText(LocalizationService.Format("Write: {0}", _vm.DownloadActivityWrite), 20));
        details.Children.Add(Text(_vm.DownloadActivityDriveLabel, 18));
        details.Children.Add(Button("Close", Dismiss));
        ShowModal(details);
    }

    private void OpenDownloadScheduleEditor(Models.DownloadJob job)
    {
        var today = DateTime.Today;
        var firstTime = job.ScheduledForUtc?.ToLocalTime().LocalDateTime ?? DateTime.Now.AddHours(1);
        var roundedMinutes = ((firstTime.Minute + 14) / 15) * 15;
        firstTime = new DateTime(firstTime.Year, firstTime.Month, firstTime.Day, firstTime.Hour, 0, 0).AddMinutes(roundedMinutes);
        var selectedDate = firstTime.Date;
        var selectedTime = firstTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var panel = new StackPanel();
        panel.Children.Add(Text("Schedule download", 30));
        panel.Children.Add(Text(job.Title, 20));
        var preview = Text("", 18);
        preview.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var dates = Enumerable.Range(0, 91).Select(offset =>
        {
            var date = today.AddDays(offset);
            return (date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                date.ToString("ddd, d MMM", System.Globalization.CultureInfo.CurrentCulture));
        }).ToArray();
        var times = Enumerable.Range(0, 96).Select(index =>
        {
            var time = TimeSpan.FromMinutes(index * 15);
            var label = time.ToString(@"hh\:mm", System.Globalization.CultureInfo.InvariantCulture);
            return (label, label);
        }).ToArray();
        var datePicker = CreateConsoleValueSelector($"download:{job.Id}:schedule-date", "Date",
            "Choose a local calendar date.", "Descargas", selectedDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            dates, value =>
            {
                if (DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var date)) selectedDate = date.Date;
                UpdatePreview();
            });
        var timePicker = CreateConsoleValueSelector($"download:{job.Id}:schedule-time", "Time",
            "Choose local time in 15-minute steps.", "Descargas", selectedTime, times,
            value => { selectedTime = value; UpdatePreview(); });
        panel.Children.Add(datePicker.Row);
        panel.Children.Add(timePicker.Row);
        panel.Children.Add(preview);
        panel.Children.Add(AsyncButton("Confirm schedule", async () =>
        {
            if (!TryGetLocalSchedule(selectedDate, selectedTime, out var utc, out var error))
            {
                preview.Text = LocalizationService.Translate(error);
                preview.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
                return;
            }
            await _vm.Downloads.ScheduleAsync(job.Id, utc);
            Dismiss();
            _notice.Text = LocalizationService.Translate("Download scheduled.");
        }));
        panel.Children.Add(Button("Cancel", Dismiss));
        UpdatePreview();
        ShowModal(panel);

        void UpdatePreview()
        {
            if (TryGetLocalSchedule(selectedDate, selectedTime, out _, out var error))
            {
                _ = TryGetLocalSchedule(selectedDate, selectedTime, out var utc, out _);
                preview.Text = LocalizationService.Format("The download will be added to the queue for {0}.",
                    utc.ToLocalTime().ToString("f", System.Globalization.CultureInfo.CurrentCulture));
                preview.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            }
            else
            {
                preview.Text = LocalizationService.Translate(error);
                preview.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            }
        }
    }

    private static bool TryGetLocalSchedule(DateTime date, string time, out DateTimeOffset utc, out string error)
    {
        utc = default;
        error = "";
        if (!TimeSpan.TryParseExact(time, @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture, out var timeOfDay))
        { error = "Enter a valid local time."; return false; }
        var local = DateTime.SpecifyKind(date.Date.Add(timeOfDay), DateTimeKind.Unspecified);
        return DownloadScheduleTime.TryConvertLocal(local, TimeZoneInfo.Local, DateTimeOffset.Now, out utc, out error);
    }

    private static string? TryGetDownloadFocusJobId(string tag)
    {
        var parts = tag.Split(':');
        return parts.Length >= 3 && parts[0] == "download" && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : null;
    }
}
