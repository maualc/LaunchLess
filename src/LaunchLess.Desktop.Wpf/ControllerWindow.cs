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
        ["Inicio", "Biblioteca", EmulationScreen, "Logros", "Ofertas", "Tiendas", "Descargas", "Capturas", "Navegador"];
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
    private readonly MediaElement _steamVideoBackground = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Stop, IsMuted = true, Volume = 0, Stretch = Stretch.UniformToFill, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private string _localBackgroundVideoPath = "";
    private string? _activeVideoBackgroundSource;
    private readonly Canvas _ambientBackground = new() { IsHitTestVisible = false, ClipToBounds = true, Visibility = Visibility.Collapsed };
    private readonly Border _scrim = new() { IsHitTestVisible = false, Background = new LinearGradientBrush(new GradientStopCollection { new(Color.FromArgb(190, 0, 0, 0), 0), new(Color.FromArgb(100, 0, 0, 0), .5), new(Color.FromArgb(15, 0, 0, 0), 1) }, new Point(0, 1), new Point(1, 0)) };
    private readonly Border _artworkScrim = new() { IsHitTestVisible = false, Background = Brushes.Black };
    private readonly TextBlock _clock = new() { FontSize = 21, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 24, 12) };
    internal string? PreferredMonitorDeviceName { get; set; }
    internal bool EnableAutoHdrOnConsole { get; set; }
    private IDisposable? _consoleHdrScope;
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
    private long _lastLoadedStoreChangeRevision = -1;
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
        _steamVideoBackground.MediaEnded += (_, _) =>
        {
            if (!_closed && _steamVideoBackground.Visibility == Visibility.Visible)
            {
                _steamVideoBackground.Position = TimeSpan.Zero;
                _steamVideoBackground.Play();
            }
        };
        _steamVideoBackground.MediaFailed += (_, _) =>
        {
            _steamVideoBackground.Visibility = Visibility.Collapsed;
            _activeVideoBackgroundSource = null;
        };
        _root.Children.Add(_outgoingGameBackground); _root.Children.Add(_background); _root.Children.Add(_localBackground); _root.Children.Add(_steamVideoBackground); _root.Children.Add(_ambientBackground); _root.Children.Add(_scrim); _root.Children.Add(_artworkScrim); _root.Children.Add(_gamePageScrim); _root.Children.Add(_shell);
        InitializeAmbientBackground();
        InitializeConsolePresentation();
        Panel.SetZIndex(_screenTransitionGhost, 90);
        _root.Children.Add(_screenTransitionGhost);
        InitializeNotifications();
        _clock.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _notice.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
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
        SizeChanged += (_, _) => { if (_games.Count > 0 && _modal is null && (_detail is not null || (_screen is "Inicio" or "Biblioteca" or "Ofertas" or "Perfil" or "Ajustes" or "Logros" or ConnectionsScreen or ActivityScreen or SurpriseScreen or NewsScreen or FriendsScreen))) Render(); };
        Activated += async (_, _) =>
        {
            if (_loadingScreen is not null || _consoleProfileEntryRequired || ShouldSuppressActivatedReload()) return;
            ActivatedReloadCountForTesting++;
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
        _refresh.Tick += async (_, _) =>
        {
            _clock.Text = DateTime.Now.ToString("HH:mm");
            if (IsActive && _modal is null && _detail is null && _screen is "Inicio" or "Biblioteca"
                && _store.ChangeRevision != _lastLoadedStoreChangeRevision)
                await Safe(ReloadAsync);
        };
        SourceInitialized += (_, _) =>
        {
            var fallbackScreen = Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            var targetScreen = DisplayProfileService.ResolveTargetScreen(PreferredMonitorDeviceName, fallbackScreen);
            SetMonitor(targetScreen);
            if (EnableAutoHdrOnConsole && _consoleHdrScope is null)
                _consoleHdrScope = DisplayProfileService.TryActivateTemporaryHdr(targetScreen.DeviceName);
        };
        _vm.Games.CollectionChanged += LoadingLibraryChanged;
        Closed += (_, _) => _vm.Games.CollectionChanged -= LoadingLibraryChanged;
        InitializeLoadingScreen();
        Loaded += async (_, _) => await RunConsoleEntryAsync(playEntryAnimation);
        Closed += (_, _) =>
        {
            var hdrScope = _consoleHdrScope;
            _consoleHdrScope = null;
            hdrScope?.Dispose();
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
            _closed = true; CancelSurpriseSpin(); _launchReturnRestoreCts?.Cancel(); _launchReturnRestoreCts?.Dispose(); _launchReturnRestoreCts = null; _launchLifetime?.Dispose(); RemoveLaunchOverlay(); AppearancePaletteService.Changed -= DesktopPaletteChanged; _vm.MediaPolicy.Changed -= MediaPolicy_Changed; _vm.MediaJobs.JobsChanged -= MediaJobs_Changed; _vm.GameLauncher.LaunchChanged -= LauncherLaunchChanged; _vm.SimilarGames.CollectionChanged -= SimilarGames_CollectionChanged; _vm.NewsArticles.CollectionChanged -= NewsArticles_CollectionChanged; StopGameTrailerTimers(); StopHomeCoverFocusFollow(); StopHomeCoverScrollAnimation(); StopHomeStripFollow(); StopActivityFollow(); StopNewsFollow(); ClearHomeScreenshotShimmers(); ++_generation; _refresh.Stop(); _captureHeroTimer.Stop(); _storePreviewDelay.Stop(); StopAmbientBackground(); StopControllerStoreExpiryTimer(); SaveBrowserSession(); DisposeControllerBrowser(); _input.Sampled -= ControllerBrowserSampled; _input.Sampled -= ControllerProfileSampled; _input.Sampled -= ControllerStoreSampled; _input.Sampled -= ControllerGamePageSampled; _input.BackgroundReturnRequested -= BringLauncherToFront; _input.DeviceChanged -= ControllerDeviceChanged; _input.Dispose(); _vm.PropertyChanged -= VmChanged; _vm.ActionWarningRequested -= VmActionWarningRequested; _vm.DownloadJobs.CollectionChanged -= DownloadJobs_CollectionChanged; _vm.Downloads.JobChanged -= DownloadQueue_JobChanged;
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
    private bool IsLightConsoleTheme =>
        !(_accessibilitySettings.HighContrast || SystemParameters.HighContrast)
        && Resources["IsLightTheme"] is true;

    private void ApplyConsolePalette()
    {
        if (!_consolePaletteLinked)
        {
            AppearancePaletteService.Apply(Resources, _accessibilitySettings.HighContrast || SystemParameters.HighContrast, _consoleSurfacePalette, _consoleAccentPalette);
            ApplyConsoleIconColor();
            _ambientVisual.RefreshTheme();
            UpdateAdaptiveScrimBrush();
            return;
        }
        foreach (var key in new[]
        {
            "CanvasBrush", "SidebarBrush", "SurfaceBrush", "DetailSurfaceBrush", "RaisedBrush", "LineBrush",
            "TextBrush", "MutedBrush", "AccentBrush", "AccentTextBrush", "PlayBrush", "PlayTextBrush",
            "ErrorBrush", "HoverBrush", "SelectedBrush", "DownloadReadBrush", "DownloadWriteBrush", "IsLightTheme",
            ConsoleAmbientBackground.ThemeStyleResourceKey
        })
            if (Application.Current.Resources.Contains(key))
                Resources[key] = Application.Current.Resources[key];
        ApplyConsoleIconColor();
        _ambientVisual.RefreshTheme();
        UpdateAdaptiveScrimBrush();
    }

    private static string NormalizeConsoleIconColor(string? value) => value is "accent" or "gray" or "blue" or "violet" or "green" or "amber" or "red" or "windows" ? value : "white";

    private void ApplyConsoleIconColor()
    {
        if (_accessibilitySettings.HighContrast || SystemParameters.HighContrast)
            Resources["ConsoleIconBrush"] = Brushes.White;
        else if (_consoleIconColor == "white")
            Resources["ConsoleIconBrush"] = Resources["TextBrush"] as Brush ?? Brushes.White;
        else if (_consoleIconColor == "gray")
            Resources["ConsoleIconBrush"] = Resources["MutedBrush"] as Brush ?? Brushes.Silver;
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
    private async void Go(string screen) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => GoCoreAsync(screen, useCurrentFilter: false), "ConsoleNav");

    private async void GoInDirection(string screen, int transitionDirection) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => GoCoreWithDirectionAsync(screen, useCurrentFilter: false, transitionDirection), "ConsoleNav");

    private async void GoWithFilter(string screen) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => GoCoreAsync(screen, useCurrentFilter: true), "ConsoleNav");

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
        if (screen is "Ajustes" or "Perfil" or "Logros" or "Descargas" or ConnectionsScreen or ActivityScreen or SurpriseScreen or NewsScreen or FriendsScreen) return;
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
        if (_screen is "Ajustes" or "Perfil" or ConnectionsScreen or ActivityScreen or SurpriseScreen or NewsScreen or FriendsScreen) return;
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
                ? OrderConsoleLibraryGames(result)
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

}
