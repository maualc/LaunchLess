using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;
using Microsoft.Data.Sqlite;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed record ConsoleAccessibilitySettings(double TextScale = 1.0, bool HighContrast = false, bool ReducedMotion = false);

/// <summary>
/// Dedicated fullscreen Console Mode shell with controller-first spatial navigation, multi-controller SDL3
/// gamepad polling, crisp vector button glyphs (Xbox/PlayStation/Nintendo/Steam Deck), AvaloniaConsoleBackdrop
/// + ConsoleAmbientMusic + LinuxUiSoundPlayer integration, Home cover carousel + live Home Tiles,
/// 5-Band Game Details Page with auto-playing trailer, native Console sections (Offers + CEF Storefronts/Steam Chat,
/// Trophies Cabinet, Emulation Carousel, Connections, Downloads, Captures + Lightbox/VideoSurface, Profile,
/// Full Console Settings), Global ConsoleSearchOverlay, upgraded ConsoleIdleScreen, and GameLaunchScene.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed partial class ConsoleShellWindow : Window
{
    public enum ConsoleSection
    {
        Home = 0,
        Library = 1,
        GamePage = 2,
        Trophies = 3,
        Offers = 4,
        Downloads = 5,
        Connections = 6,
        Captures = 7,
        Profile = 8,
        Settings = 9,
        Stores = 10,
        Browser = 11
    }

    private static readonly ConsoleSection[] Sections =
    [
        ConsoleSection.Home,
        ConsoleSection.Library,
        ConsoleSection.GamePage,
        ConsoleSection.Trophies,
        ConsoleSection.Offers,
        ConsoleSection.Downloads,
        ConsoleSection.Connections,
        ConsoleSection.Captures,
        ConsoleSection.Profile,
        ConsoleSection.Settings,
        ConsoleSection.Stores,
        ConsoleSection.Browser
    ];

    private static readonly (string Key, string Label)[] HomeCategories =
    [
        ("all", "All"),
        ("installed", "Installed"),
        ("favorites", "Favorites"),
        ("recent", "Recent"),
        ("emulated", "Emulated")
    ];

    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly LinuxDownloadQueue? _downloads;
    private readonly LinuxQuickControls? _quickControls;
    private readonly LinuxLibrarySession? _librarySession;
    private readonly LinuxGameCompatibility? _compatibility;
    private readonly LinuxUiSoundPlayer _uiSounds;
    private readonly InAppNotificationCenter? _notificationCenter;
    private readonly AvaloniaInAppNotificationHost? _notificationHost;
    private readonly ConsoleAmbientMusic _ambientMusic = new();
    private readonly CoreLocalMusicLibraryService _localMusicLibrary;
    private readonly LocalMusicPlayerService _localMusicPlayer;
    private readonly ConsoleQuickMusicOverlay _quickMusicOverlay;
    private readonly AvaloniaConsoleBackdrop _consoleBackdrop;
    private readonly VideoSurface _videoBackdrop;
    private readonly Border _videoBackdropScrim;
    private readonly Image _heroBackdropA;
    private readonly Image _heroBackdropB;
    private readonly Border _heroScrim;
    private readonly StackPanel _tabBar;
    private readonly ContentControl _sectionHost;
    private readonly StackPanel _glyphFooterHost;
    private readonly StackPanel _headerUtilitiesPanel;
    private readonly TextBlock _headerStatusPill;
    private readonly TextBlock _headerClockText;
    private readonly ConsoleSearchPanel _virtualKeyboard;
    private readonly ConsoleSearchOverlay _globalSearch;
    private readonly ConsoleIdleScreen _idleScreen;
    private readonly GameLaunchScene _launchScene;
    private readonly VirtualPointerOverlay _virtualPointer;
    private readonly VideoSurface _trailerBackdrop;
    private readonly SurpriseWheelView _surpriseWheel;
    private readonly Border _entryBanner;
    private readonly ConsoleEntryAnimationControl _entryAnimationControl = new();
    private readonly List<(ConsoleSection Section, int OffersSubTab, Button Button, global::Avalonia.Controls.Shapes.Path Icon, TextBlock Label)> _topNavTabs = [];
    private readonly Border _headerSeparator;
    private readonly Border _footerSeparator;
    private readonly StackPanel _topHeaderBar;
    private readonly TextBlock _noticeText;
    private readonly Border _lightboxOverlay;
    private readonly Image _lightboxImage;
    private readonly VideoSurface _lightboxVideo;
    private readonly TextBlock _lightboxCaption;
    private readonly TextBlock _lightboxCounter;
    private readonly Button _lightboxPlayPauseBtn;
    private readonly Button _lightboxPrevBtn;
    private readonly Button _lightboxNextBtn;
    private readonly Border _rareTrophyOverlay;
    private readonly StackPanel _rareTrophyHost;
    private string _libraryQuickFilter = "all";
    private string? _libraryStoreFilter;
    private string _librarySortMode = "playtime";
    private HomeUtilityKind? _activeHomeSubPage;
    private Game? _achievementsDetailGame;
    private readonly DispatcherTimer _idleWatch = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _gamepadTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _heroCrossfadeTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly List<Button> _tabButtons = [];
    private readonly ConcurrentDictionary<string, Bitmap> _coverThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _remoteMediaHttp = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly CancellationTokenSource _lifetime = new();

    private ConsoleMultiGamepadPoller? _gamepad;
    private bool _gamepadBaseline = true;
    private ConsoleMusicSettings? _musicSettings;
    private bool _musicPausedByMedia;
    private string _backgroundStyle = ConsoleBackgroundCatalogCore.ThemeDefaultStyle;
    private string? _backgroundLocalImage;
    private string? _backgroundLocalVideo;
    private string _backgroundShading = "normal";

    private IReadOnlyList<Game> _games = [];
    private IReadOnlyList<Game> _filteredGames = [];
    private IReadOnlyList<Game> _homeCarouselGames = [];
    private Dictionary<long, (int Unlocked, int Total, double Percent)> _achievementSummaries = new();
    private IReadOnlyList<ConsoleTrophyEntry> _consoleTrophies = [];
    private IReadOnlyDictionary<long, GameMetadataSnapshot> _metadataSnapshots = new Dictionary<long, GameMetadataSnapshot>();
    private IReadOnlyDictionary<long, GameHowLongToBeat> _hltbMap = new Dictionary<long, GameHowLongToBeat>();
    private IReadOnlyList<LocalProfileInfo> _profiles = [];
    private IReadOnlyList<OfferTrackedProduct> _trackedOffers = [];
    private IReadOnlyList<GameOffer> _cachedOffers = [];
    private IReadOnlyList<NewsArticle> _cachedNews = [];
    private ProfileData? _profileData;
    private ProfileStreakSummary _streakSummary = ProfileStreakSummary.Empty;
    private long _recent7DaySeconds;
    private int _recent7DaySessions;
    private bool _newsLoadStarted;
    private string? _activeProfileId;

    private string _homeCategory = "all";
    private string _librarySearchQuery = "";
    private bool _libraryFavoritesOnly;
    private Game? _selectedGame;
    private int _selectedIndex;
    private int _activeSectionIndex;
    private DateTimeOffset _lastInputAt = DateTimeOffset.UtcNow;
    private GamepadGlyphSet _glyphs = GamepadGlyphSet.For(GamepadGlyphFamily.Xbox);
    private ConsoleAccessibilitySettings _accessibility = new();
    private bool _closed;
    private bool _surpriseWheelExpanded;
    private bool _heroShowingA = true;
    private double _heroFadeProgress = 1.0;
    private Bitmap? _heroBitmapA;
    private Bitmap? _heroBitmapB;
    private string? _lastHeroSource;
    private CancellationTokenSource? _heroLoadCts;
    private CancellationTokenSource? _lightboxLoadCts;
    private readonly ConsoleBackgroundPrefetcher _libraryPrefetcher = new();
    private Action<string>? _virtualKeyboardCustomSubmit;
    private LinuxWebViewControl? _embeddedBrowserView;
    private LinuxWebViewControl? _storesWebView;
    private LinuxWebViewControl? _steamChatView;

    public event Action<Game>? PlayGameRequested;
    public event Action<Game>? InstallGameRequested;
    public event Action<Game>? CloudSavesRequested;
    public event Action<Game>? GameOptionsRequested;
#pragma warning disable CS0067 // Compatibility events kept for LibraryWindow.ConsoleEntry host hooks
    public event Action? QuickMenuRequested;
    public event Action? ReturnToDesktopRequested;
    public event Action? OpenConnectionsRequested;
    public event Action? OpenSettingsRequested;
#pragma warning restore CS0067
    private AppearanceWizardWindow? _activeProfileWizard;
    public event Action<string>? SwitchProfileRequested;
    public event Action? ProfileAppearanceChanged;

    public ConsoleSection ActiveSection => Sections[_activeSectionIndex];
    internal bool IsClosed => _closed;
    public bool IsIdleActive => _idleScreen.IsVisible;
    public bool IsLaunchSceneActive => _launchScene.IsVisible;
    public ConsoleAccessibilitySettings Accessibility => _accessibility;
    public bool CanPresentInAppNotification =>
        !_closed
        && IsVisible
        && !IsConsoleLoading
        && !_idleScreen.IsVisible
        && !_launchScene.IsVisible
        && !_globalSearch.IsVisible
        && !_virtualKeyboard.IsVisible
        && !(_browserOsk?.IsVisible ?? false)
        && !(_libraryFiltersOverlay?.IsVisible ?? false)
        && !_quickMusicOverlay.IsVisible
        && !_lightboxOverlay.IsVisible;
    internal void RefreshNotificationHost() => _notificationHost?.RefreshNow();

    public ConsoleShellWindow(LibraryStore store, XdgPlatformPaths paths)
        : this(store, paths, coreServices: null, downloads: null, quickControls: null, librarySession: null, compatibility: null, notificationCenter: null, notificationSoundEnabled: null)
    {
    }

    public ConsoleShellWindow(
        LibraryStore store,
        XdgPlatformPaths paths,
        AvaloniaCoreServices? coreServices = null,
        LinuxDownloadQueue? downloads = null,
        LinuxQuickControls? quickControls = null,
        LinuxLibrarySession? librarySession = null,
        LinuxGameCompatibility? compatibility = null,
        InAppNotificationCenter? notificationCenter = null,
        Func<bool>? notificationSoundEnabled = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _coreServices = coreServices;
        _downloads = downloads;
        _quickControls = quickControls ?? new LinuxQuickControls(LinuxGameLauncher.CreateFor(paths));
        _librarySession = librarySession;
        _compatibility = compatibility;
        _uiSounds = new LinuxUiSoundPlayer(paths.CacheDirectory);
        _notificationCenter = notificationCenter;

        Title = "LaunchLess Console";
        Width = 680;
        Height = 350;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        CanMinimize = false;
        CanMaximize = false;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        global::Avalonia.Controls.Chrome.WindowDrawnDecorations.SetTitleBarDecorations(
            this, global::Avalonia.Controls.Chrome.TitleBarDecorations.None);
        if (Application.Current?.TryFindResource("ConsoleWindowDecorations", out var consoleDeco) == true
            && consoleDeco is global::Avalonia.Styling.ControlTheme consoleDecoTheme)
        {
            WindowDecorationsTheme = consoleDecoTheme;
        }
        AvaloniaAppearanceService.ApplyToWindow(this, AvaloniaAppearanceService.Current);

        // Layer 0: Theme-reactive AvaloniaConsoleBackdrop + aligned video backdrop
        _consoleBackdrop = new AvaloniaConsoleBackdrop { IsHitTestVisible = false };
        _videoBackdrop = new VideoSurface { MuteAndLoop = true, IsVisible = false, IsHitTestVisible = false };
        _videoBackdropScrim = new Border { IsVisible = false, IsHitTestVisible = false };

        // Layer 1: Dynamic hero crossfade behind Home Carousel & Game Page
        _heroBackdropA = new Image { Stretch = Stretch.UniformToFill, Opacity = 0, IsVisible = false, IsHitTestVisible = false };
        _heroBackdropB = new Image { Stretch = Stretch.UniformToFill, Opacity = 0, IsVisible = false, IsHitTestVisible = false };
        _trailerBackdrop = new VideoSurface { MuteAndLoop = false, FillViewport = true, Background = Brushes.Black, IsVisible = false, IsHitTestVisible = false, Opacity = 0.0 };

        // Dual Windows-matching scrim (sits ABOVE both hero image AND trailer video so foreground text/logos stay crisp)
        _heroScrim = new Border
        {
            IsHitTestVisible = false,
            IsVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.35, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.88, 0.55, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(228, 8, 8, 10), 0.0),
                    new GradientStop(Color.FromArgb(172, 8, 8, 10), 0.36),
                    new GradientStop(Color.FromArgb(68, 8, 8, 10), 0.68),
                    new GradientStop(Color.FromArgb(24, 8, 8, 10), 1.0)
                ]
            },
            Child = new Border
            {
                IsHitTestVisible = false,
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(Color.FromArgb(115, 8, 8, 10), 0.0),
                        new GradientStop(Color.FromArgb(0, 8, 8, 10), 0.22),
                        new GradientStop(Color.FromArgb(20, 8, 8, 10), 0.68),
                        new GradientStop(Color.FromArgb(188, 8, 8, 10), 1.0)
                    ]
                }
            }
        };

        // Top navigation tabs:
        // < Home | Library | Achievements | Offers | Stores | Downloads | Media | Browser >
        _tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, VerticalAlignment = VerticalAlignment.Center };
        (ConsoleSection Section, int SubTab, string Label, string IconPath)[] windowsNavSpec =
        [
            (ConsoleSection.Home, -1, Loc.T("UiHome", "Home"), ConsoleThemeHelper.IconHome),
            (ConsoleSection.Library, -1, Loc.T("UiLibrary", "Library"), ConsoleThemeHelper.IconLibrary),
            (ConsoleSection.Trophies, -1, Loc.T("UiAchievements", "Achievements"), ConsoleThemeHelper.IconTrophy),
            (ConsoleSection.Offers, -1, Loc.T("UiOffers", "Offers"), ConsoleThemeHelper.IconOffers),
            (ConsoleSection.Stores, -1, Loc.T("UiStores", "Stores"), ConsoleThemeHelper.IconStores),
            (ConsoleSection.Downloads, -1, Loc.T("UiDownloads", "Downloads"), ConsoleThemeHelper.IconDownloads),
            (ConsoleSection.Captures, -1, Loc.T("UiMedia", "Media"), ConsoleThemeHelper.IconMedia),
            (ConsoleSection.Browser, -1, Loc.T("UiBrowser", "Browser"), ConsoleThemeHelper.IconBrowser)
        ];

        var leftNavArrow = BuildNavArrowButton("‹", () => HandleGamepad(GamepadNavigationAction.PrevTab));
        var rightNavArrow = BuildNavArrowButton("›", () => HandleGamepad(GamepadNavigationAction.NextTab));
        _tabBar.Children.Add(leftNavArrow);
        for (var i = 0; i < windowsNavSpec.Length; i++)
        {
            var spec = windowsNavSpec[i];
            var isFirst = i == 0;
            var tabBrush = isFirst ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush;
            var iconPath = ConsoleThemeHelper.MakeIcon(spec.IconPath, 23, tabBrush, 1.7);
            var labelBlock = new TextBlock
            {
                Text = spec.Label,
                FontSize = 13,
                FontWeight = isFirst ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = tabBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var btn = new Button
            {
                Classes = { "nav" },
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(2.5),
                CornerRadius = new CornerRadius(6),
                MinWidth = 60,
                MinHeight = 56,
                Padding = new Thickness(8, 3),
                Opacity = isFirst ? 1.0 : 0.86,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = new StackPanel
                {
                    Spacing = 4,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children = { iconPath, labelBlock }
                }
            };
            btn.Click += (_, _) =>
            {
                _activeHomeSubPage = null;
                _achievementsDetailGame = null;
                if (spec.SubTab >= 0) _offersSubTab = spec.SubTab;
                NavigateToSection((int)spec.Section);
            };
            _tabButtons.Add(btn);
            _topNavTabs.Add((spec.Section, spec.SubTab, btn, iconPath, labelBlock));
            _tabBar.Children.Add(btn);
        }
        _tabBar.Children.Add(rightNavArrow);

        _headerStatusPill = new TextBlock
        {
            FontSize = 12,
            Foreground = ConsoleThemeHelper.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        _headerClockText = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeight.Normal,
            Foreground = ConsoleThemeHelper.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Text = DateTime.Now.ToString("HH:mm")
        };

        var searchBtn = BuildConsoleTopIconButton(ConsoleThemeHelper.IconSearch, "Global Search (/)", OpenGlobalSearch);
        var refreshBtn = BuildConsoleTopIconButton(ConsoleThemeHelper.IconRefresh, "Refresh Library & Sync", () => { _ = TriggerSyncAllAsync(); });
        var quickBtn = BuildConsoleTopIconButton(ConsoleThemeHelper.IconMenu, Loc.T("UiQuickMenu", "Quick Menu"), OpenConsoleQuickMenu);
        _consoleQuickMenuButton = quickBtn;

        _headerUtilitiesPanel = new StackPanel
        {
            [Grid.ColumnProperty] = 1,
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { searchBtn, refreshBtn, quickBtn, _headerClockText }
        };

        _headerSeparator = new Border
        {
            Height = 1,
            Background = ConsoleThemeHelper.LineBrush,
            Margin = new Thickness(32, 4, 32, 0),
            IsVisible = false
        };

        var header = new StackPanel
        {
            Spacing = 0,
            Children =
            {
                new Border
                {
                    Background = Brushes.Transparent,
                    Padding = new Thickness(36, 16, 36, 6),
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        ColumnSpacing = 16,
                        Children =
                        {
                            new ScrollViewer
                            {
                                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                                Content = _tabBar
                            },
                            _headerUtilitiesPanel
                        }
                    }
                },
                _headerSeparator
            }
        };
        _topHeaderBar = header;

        _sectionHost = new ContentControl { Margin = new Thickness(36, 6, 36, 8) };
        _footerSeparator = new Border
        {
            Height = 1,
            Background = ConsoleThemeHelper.LineBrush,
            Margin = new Thickness(36, 0, 36, 6),
            IsVisible = false
        };
        _noticeText = new TextBlock
        {
            FontSize = 15,
            Foreground = ConsoleThemeHelper.TextBrush,
            Margin = new Thickness(36, 0, 36, 4),
            IsVisible = false
        };
        _glyphFooterHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            VerticalAlignment = VerticalAlignment.Center
        };
        var footer = new StackPanel
        {
            Spacing = 0,
            Children =
            {
                _footerSeparator,
                _noticeText,
                new Border
                {
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(36, 8, 36, 14),
                    Child = new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = _glyphFooterHost
                    }
                }
            }
        };

        _surpriseWheel = new SurpriseWheelView();
        _surpriseWheel.AttachStore(_store);
        _surpriseWheel.PlayRequested += game => InvokePlayGame(game);
        _surpriseWheel.DetailsRequested += game => OpenGamePage(game);
        _surpriseWheel.TickSoundRequested += () => _uiSounds.Play(UiSound.Navigate);

        _virtualKeyboard = new ConsoleSearchPanel { IsVisible = false };
        _virtualKeyboard.Closed += submitted =>
        {
            _virtualKeyboard.IsVisible = false;
            var custom = _virtualKeyboardCustomSubmit;
            _virtualKeyboardCustomSubmit = null;
            if (submitted is not null)
            {
                _uiSounds.Play(UiSound.Confirm);
                if (custom is not null)
                {
                    custom(submitted);
                }
                else
                {
                    _librarySearchQuery = submitted.Trim();
                    ApplyLibraryFilter();
                    if (ActiveSection != ConsoleSection.Library)
                        NavigateToSection((int)ConsoleSection.Library);
                    else
                        RenderActiveSection();
                }
            }
            else
            {
                _uiSounds.Play(UiSound.Back);
            }
        };

        _globalSearch = new ConsoleSearchOverlay();
        _globalSearch.NavigateSoundRequested += () => _uiSounds.Play(UiSound.Navigate);
        _globalSearch.ConfirmSoundRequested += () => _uiSounds.Play(UiSound.Confirm);
        _globalSearch.ResultActivated += OnGlobalSearchResultActivated;
        _globalSearch.Closed += () => _uiSounds.Play(UiSound.Back);

        _localMusicLibrary = new CoreLocalMusicLibraryService(_store, new CoreMusicArtworkService(paths.CacheDirectory));
        _localMusicPlayer = new LocalMusicPlayerService(_localMusicLibrary);
        _localMusicPlayer.StateChanged += () => Dispatcher.UIThread.Post(ApplyConsoleMusic);
        _quickMusicOverlay = new ConsoleQuickMusicOverlay(
            _localMusicPlayer,
            getAmbientState: () =>
            {
                var s = _musicSettings ?? new ConsoleMusicSettings(true, AmbientMusicCatalog.Resolve(null), 50, false);
                return (s.Enabled, s.Track, s.Volume, s.Muted);
            },
            selectAmbientTrack: track =>
            {
                var current = _musicSettings ?? new ConsoleMusicSettings(true, track, 50, false);
                _musicSettings = current with { Track = track, Enabled = true };
                ApplyConsoleMusic();
                _ = PersistMusicSettingsAsync();
            },
            setAmbientEnabled: enabled =>
            {
                var current = _musicSettings ?? new ConsoleMusicSettings(enabled, AmbientMusicCatalog.Resolve(null), 50, false);
                _musicSettings = current with { Enabled = enabled };
                ApplyConsoleMusic();
                _ = PersistMusicSettingsAsync();
            },
            setSharedVolume: (volume, muted) =>
            {
                var current = _musicSettings ?? new ConsoleMusicSettings(true, AmbientMusicCatalog.Resolve(null), volume, muted);
                _musicSettings = current with { Volume = volume, Muted = muted };
                ApplyConsoleMusic();
                _ = PersistMusicSettingsAsync();
            });
        _quickMusicOverlay.NavigateSoundRequested += () => _uiSounds.Play(UiSound.Navigate);
        _quickMusicOverlay.ConfirmSoundRequested += () => _uiSounds.Play(UiSound.Confirm);
        _quickMusicOverlay.Closed += () => _uiSounds.Play(UiSound.Back);

        _idleScreen = new ConsoleIdleScreen();
        _launchScene = new GameLaunchScene();
        _virtualPointer = new VirtualPointerOverlay();

        // Integrated fullscreen Lightbox matching Windows ScreenshotViewer (floating circular arrows, counter, caption)
        _lightboxImage = new Image { Stretch = Stretch.Uniform, IsVisible = false };
        _lightboxVideo = new VideoSurface { MuteAndLoop = false, IsVisible = false };
        _lightboxCaption = new TextBlock { FontSize = 15, FontWeight = FontWeight.Normal, Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _lightboxCounter = new TextBlock { FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        _lightboxPlayPauseBtn = ConsoleThemeHelper.MakeConsoleButton("Play / Pause", () => _lightboxVideo.TogglePause(), iconData: ConsoleThemeHelper.IconPlay, minHeight: 40, fontSize: 14);
        _lightboxPlayPauseBtn.IsVisible = false;
        var closeLightboxBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconClose, Loc.T("UiClose", "Close"), CloseLightbox, size: 46, iconSize: 18, circular: true);
        _lightboxPrevBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconBack, "Previous", () => StepLightboxGallery(-1), size: 56, iconSize: 22, circular: true);
        _lightboxPrevBtn.HorizontalAlignment = HorizontalAlignment.Left;
        _lightboxPrevBtn.VerticalAlignment = VerticalAlignment.Center;
        _lightboxPrevBtn.Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        _lightboxNextBtn = ConsoleThemeHelper.MakeIconOnlyButton(ConsoleThemeHelper.IconForward, "Next", () => StepLightboxGallery(1), size: 56, iconSize: 22, circular: true);
        _lightboxNextBtn.HorizontalAlignment = HorizontalAlignment.Right;
        _lightboxNextBtn.VerticalAlignment = VerticalAlignment.Center;
        _lightboxNextBtn.Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));

        var lightboxHints = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 20,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = $"‹ ›  {Loc.T("ScreenshotViewerChange", "Change screenshot")}", FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new Border
                        {
                            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(6, 1),
                            Child = new TextBlock { Text = "Esc", FontSize = 12, Foreground = Brushes.White }
                        },
                        new TextBlock { Text = Loc.T("UiBack", "Back"), FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            }
        };

        _lightboxOverlay = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(228, 0, 0, 0)),
            Padding = new Thickness(36, 24),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                RowSpacing = 14,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            new Border { [Grid.ColumnProperty] = 1, Child = _lightboxPlayPauseBtn },
                            new Border { [Grid.ColumnProperty] = 2, Child = closeLightboxBtn }
                        }
                    },
                    new Grid
                    {
                        [Grid.RowProperty] = 1,
                        Children =
                        {
                            new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Margin = new Thickness(72, 0), Child = new Grid { Children = { _lightboxImage, _lightboxVideo } } },
                            _lightboxPrevBtn,
                            _lightboxNextBtn
                        }
                    },
                    new Grid
                    {
                        [Grid.RowProperty] = 2,
                        ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
                        ColumnSpacing = 16,
                        Margin = new Thickness(72, 0),
                        Children =
                        {
                            _lightboxCounter,
                            new Border { [Grid.ColumnProperty] = 1, HorizontalAlignment = HorizontalAlignment.Center, Child = lightboxHints },
                            new Border { [Grid.ColumnProperty] = 2, HorizontalAlignment = HorizontalAlignment.Right, Child = _lightboxCaption }
                        }
                    }
                }
            }
        };

        // Windows-matching Rare Trophy / Achievement Detail full-screen overlay (ControllerWindow.Trophies.cs ShowRareTrophy)
        _rareTrophyHost = new StackPanel
        {
            MaxWidth = 760,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var trophyBackHint = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Children =
            {
                new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(11),
                    BorderBrush = Brushes.White,
                    BorderThickness = new Thickness(1.6),
                    VerticalAlignment = VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = Loc.T("UiBack", "Back"),
                    FontSize = 17,
                    Foreground = Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        _rareTrophyOverlay = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(236, 0, 0, 0)),
            Padding = new Thickness(40, 28),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new Grid
            {
                Children = { _rareTrophyHost, trophyBackHint }
            }
        };
        _rareTrophyOverlay.PointerPressed += (_, e) =>
        {
            _rareTrophyOverlay.IsVisible = false;
            _uiSounds.Play(UiSound.Back);
            e.Handled = true;
        };

        // Windows-matching vector gamepad entry animation overlay (100% opaque solid black background)
        _entryBanner = new Border
        {
            Background = Brushes.Black,
            IsVisible = false,
            IsHitTestVisible = true,
            Child = _entryAnimationControl
        };
        _entryAnimationControl.Completed += (_, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _entryBanner.IsVisible = false;
            });
        };
        _entryBanner.PointerPressed += (_, _) => DismissEntryAnimation();

        var shellGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(header, 0);
        Grid.SetRow(_sectionHost, 1);
        Grid.SetRow(footer, 2);
        shellGrid.Children.Add(header);
        shellGrid.Children.Add(_sectionHost);
        shellGrid.Children.Add(footer);

        var root = new Grid();
        root.Children.Add(_consoleBackdrop);
        root.Children.Add(_videoBackdrop);
        root.Children.Add(_videoBackdropScrim);
        root.Children.Add(_heroBackdropA);
        root.Children.Add(_heroBackdropB);
        root.Children.Add(_trailerBackdrop); // Behind _heroScrim so text/logos stay crisp over trailers!
        root.Children.Add(_heroScrim);
        root.Children.Add(shellGrid);
        root.Children.Add(_rareTrophyOverlay);
        root.Children.Add(_lightboxOverlay);
        root.Children.Add(BuildConsoleConnectionOptionsOverlay());
        root.Children.Add(BuildConsoleConnectionAuthOverlay());
        root.Children.Add(BuildConsoleGameOptionsOverlay());
        root.Children.Add(BuildConsoleLibraryFiltersOverlay());
        root.Children.Add(BuildConsoleQuickMenuOverlay());
        root.Children.Add(_quickMusicOverlay);
        root.Children.Add(_globalSearch);
        root.Children.Add(_virtualKeyboard);
        root.Children.Add(BuildBrowserOskOverlay());
        root.Children.Add(_launchScene);
        root.Children.Add(_idleScreen);
        root.Children.Add(_entryBanner);
        if (_notificationCenter is not null)
        {
            _notificationHost = new AvaloniaInAppNotificationHost(
                _notificationCenter,
                topOffset: 76,
                canShow: () => CanPresentInAppNotification,
                findGame: id => _games.FirstOrDefault(g => g.Id == id),
                motionEnabled: () => !_accessibility.ReducedMotion,
                soundEnabled: notificationSoundEnabled ?? (() => true),
                playSound: kind => _uiSounds.Play(kind == InAppNotificationKind.Warning ? UiSound.Back : UiSound.Confirm));
            root.Children.Add(_notificationHost);
        }
        root.Children.Add(_virtualPointer);
        root.Children.Add(BuildConsoleLoadingOverlay(shellGrid));
        Content = root;

        InitializeHomeAnimationSystem();
        AddHandler(Button.ClickEvent, (_, _) => _uiSounds.Play(UiSound.Confirm), global::Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: false);

        UpdateGlyphBar();
        AddHandler(KeyDownEvent, OnShellKeyDown, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PointerMoved += (_, _) => NoteUserActivity();
        _idleWatch.Tick += (_, _) => CheckIdle();
        _gamepadTimer.Tick += PollGamepad;
        _clockTimer.Tick += (_, _) => UpdateHeaderClockAndStatus();
        _heroCrossfadeTimer.Tick += (_, _) => StepHeroCrossfade();
        Activated += (_, _) => _gamepadBaseline = true;

        if (_downloads is not null)
            _downloads.Changed += OnDownloadsChanged;
        if (_coreServices?.Friends is { } friends)
            friends.Changed += OnFriendsChanged;
        if (_coreServices?.OffersCatalog is { } offersCatalog)
            offersCatalog.FeedUpdated += OnOffersCatalogUpdated;
        LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _idleWatch.Start();
        _clockTimer.Start();
        _gamepad = ConsoleMultiGamepadPoller.TryOpen();
        if (_gamepad is not null)
        {
            UpdateGlyphFamily(_gamepad.ActiveGlyphFamily);
            _gamepadTimer.Start();
        }

        _coreServices?.Friends.SetActive(true);
        await PrepareConsoleEntryAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _lifetime.Cancel();
        _idleWatch.Stop();
        _gamepadTimer.Stop();
        _clockTimer.Stop();
        _heroCrossfadeTimer.Stop();
        _quickMenuEntranceTimer.Stop();
        _consoleLoadingLogo?.Dispose();
        _steamArtworkTimer?.Stop();
        _entryAnimationControl.Dispose();
        DisposeHomeAnimationSystem();
        _libraryPrefetcher.Dispose();
        try { _heroLoadCts?.Cancel(); _heroLoadCts?.Dispose(); } catch { }
        _heroLoadCts = null;
        try { _lightboxLoadCts?.Cancel(); _lightboxLoadCts?.Dispose(); } catch { }
        _lightboxLoadCts = null;

        if (_downloads is not null)
            _downloads.Changed -= OnDownloadsChanged;
        _friendsChangeDebounce?.Stop();
        if (_coreServices?.Friends is { } friends)
            friends.Changed -= OnFriendsChanged;
        if (_coreServices?.OffersCatalog is { } offersCatalog)
            offersCatalog.FeedUpdated -= OnOffersCatalogUpdated;
        LocalizationService.LanguageChanged -= OnLanguageChanged;

        StopGamePageTrailer();
        CloseLightbox();
        DisposeEmbeddedWebViews();
        _localMusicPlayer.Dispose();
        _ambientMusic.Dispose();
        _gamepad?.Dispose();
        _gamepad = null;
        _uiSounds.Dispose();
        // Hero bitmaps are shared cached instances owned by AvaloniaArtworkCache; never dispose them here.
        _heroBackdropA.Source = null;
        _heroBackdropB.Source = null;
        _heroBitmapA = null;
        _heroBitmapB = null;
        _platinumTrophyBitmap?.Dispose();
        _platinumTrophyBitmap = null;
        foreach (var bmp in _coverThumbCache.Values) bmp.Dispose();
        _coverThumbCache.Clear();
        _remoteMediaHttp.Dispose();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private async Task LoadShellPreferencesAndMediaAsync()
    {
        try
        {
            var ct = _lifetime.Token;
            var prefs = await _store.GetAllPreferencesAsync(ct);

            // Accessibility
            var rawScale = prefs.GetValueOrDefault("console.accessibility.textScale")
                ?? prefs.GetValueOrDefault("desktop.accessibility.textScale");
            var scale = 1.0;
            if (double.TryParse(rawScale, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                scale = parsed > 3 ? parsed / 100d : parsed;
            ApplyAccessibility(new ConsoleAccessibilitySettings(
                Math.Clamp(scale, 0.85, 1.5),
                string.Equals(prefs.GetValueOrDefault("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase),
                string.Equals(prefs.GetValueOrDefault("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase)));

            // UI sounds (audio.ui.enabled, audio.ui.volume)
            _uiSounds.Enabled = !string.Equals(prefs.GetValueOrDefault("audio.ui.enabled"), "false", StringComparison.OrdinalIgnoreCase);
            if (double.TryParse(prefs.GetValueOrDefault("audio.ui.volume"), NumberStyles.Float, CultureInfo.InvariantCulture, out var uiVol) && double.IsFinite(uiVol))
                _uiSounds.Volume = Math.Clamp(uiVol > 1.5 ? uiVol / 100d : uiVol, 0.0, 1.0);

            // Ambient & Local Music
            _musicSettings = ConsoleMusicSettings.FromPreferences(prefs);
            _localMusicPlayer.Volume = _musicSettings.Volume;
            _localMusicPlayer.IsMuted = _musicSettings.Muted;
            _ = _localMusicPlayer.LoadLibraryAndQueueAsync(ct);
            ApplyConsoleMusic();

            // Aligned Background Keys: controller.background.localImage / localVideo with legacy fallback
            _backgroundStyle = ConsoleBackgroundCatalogCore.NormalizeStyle(prefs.GetValueOrDefault(ConsoleBackgroundCatalogCore.PreferenceKey));
            var img = prefs.GetValueOrDefault("controller.background.localImage")
                ?? prefs.GetValueOrDefault(ConsoleBackgroundCatalogCore.ImagePreferenceKey);
            var vid = prefs.GetValueOrDefault("controller.background.localVideo")
                ?? prefs.GetValueOrDefault(ConsoleBackgroundCatalogCore.SteamVideoPreferenceKey);
            _backgroundLocalImage = string.IsNullOrWhiteSpace(img) ? null : img;
            _backgroundLocalVideo = string.IsNullOrWhiteSpace(vid) ? null : vid;
            _backgroundShading = ConsoleBackgroundCatalogCore.NormalizeShading(prefs.GetValueOrDefault(ConsoleBackgroundCatalogCore.ShadingPreferenceKey));

            await ApplyBackdropAsync(ct);
        }
        catch { }
    }

    internal async Task OpenConsoleProfileEditorAsync(bool quickThemeOnly, bool createNew = false)
    {
        if (_closed || _activeProfileWizard is not null) return;
        try
        {
            var ct = _lifetime.Token;
            var activeProfile = createNew
                ? null
                : _profiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.Ordinal))
                    ?? _profiles.FirstOrDefault();

            string[] keys =
            [
                AppearancePaletteCore.SurfaceKey,
                AppearancePaletteCore.AccentKey,
                AppearancePaletteCore.UserPalettesKey,
                ConsoleBackgroundCatalogCore.PreferenceKey,
                ConsoleBackgroundCatalogCore.ImagePreferenceKey,
                ConsoleBackgroundCatalogCore.ShadingPreferenceKey,
                ConsoleBackgroundCatalogCore.SteamVideoPreferenceKey,
                ConsoleBackgroundCatalogCore.GameArtPreferenceKey,
                PersonalBackgroundScannerCore.FolderPreferenceKey,
                SteamAvatarSyncCore.FollowSteamAvatarKey,
                SteamAvatarSyncCore.AvatarFrameKey,
                UserAvatarLibraryCore.SourceHashPreferenceKey
            ];
            var initialPrefs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var value = activeProfile is not null
                    ? await _store.GetLocalProfilePreferenceAsync(activeProfile.Id, key, ct)
                    : await _store.GetPreferenceAsync(key, ct);
                if (value is not null) initialPrefs[key] = value;
            }

            var wizard = new AppearanceWizardWindow(
                _store,
                activeProfile,
                quickThemeOnly,
                initialPrefs,
                steamId => _librarySession?.Steam.FindAccountAvatarCache(steamId),
                (previewPalette, bgStyle, bgImage, bgShading, bgVideo) =>
                {
                    if (_closed) return;
                    AvaloniaAppearanceService.ApplyToWindow(this, previewPalette);
                    _ = _consoleBackdrop.ConfigureAsync(previewPalette, bgStyle, bgImage, bgShading, _lifetime.Token);
                });

            _activeProfileWizard = wizard;
            _gamepadBaseline = true;
            AppearanceWizardResult? result;
            try
            {
                result = await wizard.ShowDialog<AppearanceWizardResult?>(this);
            }
            finally
            {
                _activeProfileWizard = null;
                _gamepadBaseline = true;
            }

            if (_closed) return;

            if (result is { Saved: true })
            {
                if (createNew && !string.IsNullOrWhiteSpace(result.ProfileId)
                    && !string.Equals(result.ProfileId, _activeProfileId, StringComparison.Ordinal))
                {
                    SwitchProfileRequested?.Invoke(result.ProfileId);
                }
                else
                {
                    await AvaloniaAppearanceService.LoadAsync(_store, ct);
                    await LoadShellPreferencesAndMediaAsync();
                    if (_store.Profiles is { } directory)
                    {
                        _profiles = await directory.GetProfilesAsync(ct);
                        _activeProfileId = await directory.GetActiveProfileIdAsync(ct);
                    }
                    InvalidateHomeView();
                    RenderActiveSection();
                    ProfileAppearanceChanged?.Invoke();
                }
            }
            else
            {
                await AvaloniaAppearanceService.LoadAsync(_store, ct);
                await ApplyBackdropAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task ApplyBackdropAsync(CancellationToken ct = default)
    {
        var palette = AvaloniaAppearanceService.Current;
        AvaloniaAppearanceService.ApplyToWindow(this, palette);
        await _consoleBackdrop.ConfigureAsync(palette, _backgroundStyle, _backgroundLocalImage, _backgroundShading, ct);

        var canPlayVideo = !_accessibility.HighContrast
            && !_accessibility.ReducedMotion
            && !string.IsNullOrWhiteSpace(_backgroundLocalVideo)
            && File.Exists(_backgroundLocalVideo);
        if (canPlayVideo)
        {
            _videoBackdrop.SetSource(_backgroundLocalVideo);
            _videoBackdrop.IsVisible = true;
            var canvasColor = AvaloniaAppearanceService.ParseColor(palette.Brushes["CanvasBrush"], "#101010");
            _videoBackdropScrim.Background = AvaloniaAdaptiveContrast.CreateScrimBrush(palette.IsLight, canvasColor);
            _videoBackdropScrim.Opacity = AdaptiveContrastCore.ApplyShading(AdaptiveContrastCore.DefaultScrimOpacity, _backgroundShading);
            _videoBackdropScrim.IsVisible = _videoBackdropScrim.Opacity > 0.005;
        }
        else
        {
            _videoBackdrop.SetSource(null);
            _videoBackdrop.IsVisible = false;
            _videoBackdropScrim.IsVisible = false;
        }
    }

    private void ApplyConsoleMusic()
    {
        if (_closed) return;
        var paused = IsConsoleLoading || _musicPausedByMedia || _launchScene.IsVisible || _lightboxVideo.IsVisible || _localMusicPlayer.IsPlaying;
        _ambientMusic.Apply(_musicSettings, inConsole: true, paused: paused);
    }

    public void OpenQuickMusic()
    {
        _uiSounds.Play(UiSound.OpenPanel);
        _quickMusicOverlay.Open(_selectedGame);
    }

    private async Task PersistMusicSettingsAsync()
    {
        if (_closed || _musicSettings is null) return;
        try
        {
            foreach (var (key, value) in _musicSettings.ToPreferences())
                await _store.SetPreferenceAsync(key, value, _lifetime.Token);
        }
        catch { }
    }

    private void PlayConsoleEntryAnimation()
    {
        if (_accessibility.ReducedMotion) return;
        _uiSounds.Play(UiSound.SignIn);
        _entryBanner.IsVisible = true;
        _entryBanner.Opacity = 1.0;
        _entryAnimationControl.Play();
    }

    private void DismissEntryAnimation()
    {
        if (!_entryBanner.IsVisible) return;
        _entryAnimationControl.Stop();
        _entryBanner.IsVisible = false;
    }

    public void ApplyAccessibility(ConsoleAccessibilitySettings settings)
    {
        _accessibility = settings;
        FontSize = Math.Round(15 * Math.Clamp(settings.TextScale, 0.85, 1.5), 1);
        Classes.Set("high-contrast", settings.HighContrast);
        Classes.Set("reduced-motion", settings.ReducedMotion);
        _idleScreen.ReducedMotion = settings.ReducedMotion;
    }

    private static readonly TimeSpan GamepadActivePollInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan GamepadIdlePollInterval = TimeSpan.FromMilliseconds(250);

    private void PollGamepad(object? sender, EventArgs e)
    {
        if ((!IsActive && _activeProfileWizard is not { IsActive: true }) || _gamepad is null) return;
        if (_gamepad.ActiveGlyphFamily != _glyphs.Family)
            UpdateGlyphFamily(_gamepad.ActiveGlyphFamily);

        if (_activeProfileWizard is { IsActive: true } wizard)
        {
            var wizardAction = _gamepad.Poll(_gamepadBaseline, suppressLeftStickNavigation: false);
            _gamepadBaseline = false;
            UpdateGamepadPollCadence();
            if (wizardAction is { } wizardInput)
            {
                _lastInputAt = DateTime.UtcNow;
                wizard.HandleGamepad(wizardInput);
            }
            return;
        }

        var inWebSection = (ActiveSection is ConsoleSection.Browser or ConsoleSection.Stores
                || _connectionAuthOverlay is { IsVisible: true })
            && !IsConsoleLoading
            && !(_topHeaderFocused && _connectionAuthOverlay is not { IsVisible: true })
            && !_entryBanner.IsVisible
            && !_idleScreen.IsVisible
            && _consoleQuickMenuOverlay is not { IsVisible: true }
            && _libraryFiltersOverlay is not { IsVisible: true }
            && _connectionOptionsOverlay is not { IsVisible: true }
            && !_globalSearch.IsVisible
            && !_quickMusicOverlay.IsVisible
            && !_virtualKeyboard.IsVisible
            && !_browserOsk.IsVisible
            && !_lightboxOverlay.IsVisible;

        if (inWebSection)
        {
            if (_gamepad.ConnectedControllerCount > 0 && !_virtualPointer.IsVisible)
                _virtualPointer.ShowCentered(Bounds.Size);

            var (lx, ly) = _gamepad.ReadLeftStick();
            if (Math.Abs(lx) > 0.005f || Math.Abs(ly) > 0.005f)
                MoveVirtualPointer(lx * 16, ly * 16);

            var (rx, ry) = _gamepad.ReadRightStick();
            if (Math.Abs(rx) > 0.005f || Math.Abs(ry) > 0.005f)
                _virtualPointer.TryScrollUnderPointer(this, (int)(-rx * 48), (int)(-ry * 48));
        }
        else if (_gamepad.ConnectedControllerCount > 0)
        {
            var (rx, ry) = _gamepad.ReadRightStick();
            if (Math.Abs(rx) > 0.01f || Math.Abs(ry) > 0.01f)
                MoveVirtualPointer(rx * 15, ry * 15);
        }

        var action = _gamepad.Poll(_gamepadBaseline, suppressLeftStickNavigation: inWebSection);
        _gamepadBaseline = false;
        UpdateGamepadPollCadence();
        if (action is { } input) HandleGamepad(input);
    }

    private void UpdateGamepadPollCadence()
    {
        if (_gamepad is null) return;
        var desired = _gamepad.ConnectedControllerCount > 0 ? GamepadActivePollInterval : GamepadIdlePollInterval;
        if (_gamepadTimer.Interval != desired)
            _gamepadTimer.Interval = desired;
    }

    public Task ReloadLibraryAsync() => ReloadLibraryAsync(prepareOnly: false);

    private async Task ReloadLibraryAsync(bool prepareOnly)
    {
        var ct = _lifetime.Token;
        _games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct);

        try
        {
            var copySummaries = await _store.GetAchievementCardSummariesAsync(ct);
            _achievementSummaries = BuildGameAchievementSummaries(_games, copySummaries);
        }
        catch { _achievementSummaries = new Dictionary<long, (int Unlocked, int Total, double Percent)>(); }

        try { _consoleTrophies = await _store.GetConsoleTrophiesAsync(ct); }
        catch { _consoleTrophies = []; }

        try
        {
            var ids = _games.Select(g => g.Id).ToArray();
            _homeLocalGameActivity = await _store.GetLocalGameActivityAsync(ct);
            if (ids.Length > 0)
            {
                _metadataSnapshots = await _store.GetMetadataSnapshotsAsync(ids, ct);
                _hltbMap = await _store.GetHowLongToBeatMapAsync(ids, ct);
            }
        }
        catch { }

        try
        {
            _profileData = await _store.GetProfileAsync(ct);
            var sessions = await _store.GetAllProfileSessionsAsync(ct);
            _streakSummary = ProfileAnalyticsService.ComputeStreaks(sessions, DateOnly.FromDateTime(DateTime.Now));
            var weekCutoff = DateTimeOffset.UtcNow.AddDays(-7);
            var recent = sessions.Where(s => s.StartedAtUtc >= weekCutoff).ToArray();
            _recent7DaySeconds = recent.Sum(s => s.DurationSeconds);
            _recent7DaySessions = recent.Length;
        }
        catch { }

        if (_coreServices is { } coreServices)
        {
            try
            {
                var prepared = coreServices.CachedOffersState;
                if (prepared is null || prepared.Feed.Offers.Count == 0)
                    prepared = await Task.Run(() => coreServices.WarmOffersCacheAsync(ct: ct), ct);

                _trackedOffers = prepared.TrackedOffers;
                _cachedOffers = prepared.Feed.Offers;

                if (_cachedOffers.Count == 0)
                {
                    var country = prepared.Country;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var res = await coreServices.OffersCatalog.RefreshAsync(
                                country, AvaloniaCoreServices.DefaultOfferStores, _lifetime.Token, forceRefresh: false).ConfigureAwait(false);
                            coreServices.UpdateCachedOffersFeed(country, res.Feed);
                        }
                        catch { }
                    }, _lifetime.Token);
                }
            }
            catch
            {
                try { _trackedOffers = await _store.GetTrackedOffersAsync(ct); } catch { _trackedOffers = []; }
            }
        }
        else
        {
            try { _trackedOffers = await _store.GetTrackedOffersAsync(ct); }
            catch { _trackedOffers = []; }
        }

        if (_store.Profiles is { } directory)
        {
            try
            {
                _profiles = await directory.GetProfilesAsync(ct);
                _activeProfileId = await directory.GetActiveProfileIdAsync(ct);
            }
            catch { }
        }

        ApplyLibraryFilter();
        ApplyHomeCategoryFilter();
        if (_selectedGame is null && _homeCarouselGames.Count > 0)
            _selectedGame = _homeCarouselGames[0];
        else if (_selectedGame is { } current)
            _selectedGame = _games.FirstOrDefault(g => g.Id == current.Id) ?? _homeCarouselGames.FirstOrDefault();

        _surpriseWheel.SetPool(_games);
        InvalidateHomeView();
        UpdateHeaderClockAndStatus();
        if (prepareOnly) return;
        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
        StartBackgroundSteamArtworkLookup();
    }

    private readonly HashSet<(long Id, string? StableId, string Title)> _searchedSteamArtwork = [];
    private DispatcherTimer? _steamArtworkTimer;
    private bool _loadingSteamArtwork;

    private void StartBackgroundSteamArtworkLookup()
    {
        if (_closed || _coreServices?.MediaGallery is null) return;
        if (_steamArtworkTimer is null)
        {
            _steamArtworkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _steamArtworkTimer.Tick += SteamArtworkTimer_Tick;
        }
        _steamArtworkTimer.Stop();
        _steamArtworkTimer.Start();
    }

    private async void SteamArtworkTimer_Tick(object? sender, EventArgs e)
    {
        _steamArtworkTimer?.Stop();
        if (_closed || _loadingSteamArtwork || _lifetime.IsCancellationRequested || _coreServices?.MediaGallery is not { } gallery)
            return;

        const int batchSize = 8;
        var games = _games
            .DistinctBy(game => game.Id)
            .Where(game => CoreMediaGalleryService.NeedsBackgroundArtworkLookup(game)
                && !_searchedSteamArtwork.Contains((game.Id, game.StableId, game.Title)))
            .Take(batchSize)
            .ToArray();
        if (games.Length == 0) return;

        var token = _lifetime.Token;
        var resolvedSteamById = new Dictionary<long, string>();
        var storeArtworkMatchedIds = new HashSet<long>();
        _loadingSteamArtwork = true;
        try
        {
            var continueSearch = true;
            foreach (var game in games)
            {
                try
                {
                    var epicMatched = false;
                    if (game.Copies.FirstOrDefault(c => c is { Store: "Epic", IsRetired: false }
                        && (GameArtworkResolver.StoreCover(c) is null || GameArtworkResolver.StoreBackground(c) is null)) is { } epicCopy)
                    {
                        if (await gallery.ResolveEpicArtworkAsync(epicCopy, token).ConfigureAwait(false))
                        {
                            storeArtworkMatchedIds.Add(game.Id);
                            epicMatched = true;
                        }
                    }

                    string? steamAppId = null;
                    if (!epicMatched && game.CanUseSteamArtworkFallback && !game.HasSteamCopy && game.MediaSteamAppId is null)
                    {
                        var copy = game.Copies.FirstOrDefault(c => !c.IsRetired && !string.IsNullOrWhiteSpace(c.SourceTitle));
                        steamAppId = await gallery.ResolveSteamArtworkAsync(game, copy, token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(steamAppId))
                            resolvedSteamById[game.Id] = steamAppId;
                    }
                    if (!epicMatched && string.IsNullOrWhiteSpace(steamAppId) && game.Copies.FirstOrDefault(c => c is { Store: "GOG", IsRetired: false }
                        && (GameArtworkResolver.StoreCover(c) is null || GameArtworkResolver.StoreBackground(c) is null)) is { } gogCopy)
                    {
                        if (await gallery.ResolveGogArtworkAsync(gogCopy, token).ConfigureAwait(false) is not null)
                            storeArtworkMatchedIds.Add(game.Id);
                    }
                }
                catch (Exception error) when (error is MediaPolicyDeniedException
                    || error is OperationCanceledException and not { InnerException: TimeoutException })
                {
                    continueSearch = false;
                    break;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                    or InvalidOperationException or SqliteException or OperationCanceledException) { }
                _searchedSteamArtwork.Add((game.Id, game.StableId, game.Title));
            }

            if ((resolvedSteamById.Count > 0 || storeArtworkMatchedIds.Count > 0) && !token.IsCancellationRequested && !_closed)
            {
                var updatedById = new Dictionary<long, Game>();
                if (storeArtworkMatchedIds.Count > 0)
                {
                    try
                    {
                        var refreshed = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, token).ConfigureAwait(false);
                        foreach (var g in refreshed)
                        {
                            if (storeArtworkMatchedIds.Contains(g.Id) || resolvedSteamById.ContainsKey(g.Id))
                                updatedById[g.Id] = g;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch { }
                }
                foreach (var g in games)
                {
                    if (!updatedById.ContainsKey(g.Id) && resolvedSteamById.TryGetValue(g.Id, out var appId))
                        updatedById[g.Id] = g with { MediaSteamAppId = appId };
                }

                if (updatedById.Count > 0 && !token.IsCancellationRequested && !_closed)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_closed || token.IsCancellationRequested) return;
                        _games = _games.Select(g => updatedById.TryGetValue(g.Id, out var fresh) ? fresh : g).ToArray();
                        if (_selectedGame is { } sel && updatedById.TryGetValue(sel.Id, out var freshSel))
                        {
                            _selectedGame = freshSel;
                            UpdateHeroBackdropForSelectedGame();
                        }
                        ApplyLibraryFilter();
                        ApplyHomeCategoryFilter();
                    });
                }
            }
            if (continueSearch && !token.IsCancellationRequested && !_closed)
                Dispatcher.UIThread.Post(StartBackgroundSteamArtworkLookup);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _loadingSteamArtwork = false;
        }
    }

    private void ApplyHomeCategoryFilter()
    {
        // Match Windows ControllerWindow.HomeTiles ordering: HasCopies -> IsFavorite -> LastPlayedAtUtc desc -> Title
        IEnumerable<Game> seq = _homeCategory switch
        {
            "installed" => _games.Where(IsGameInstalledLocally),
            "favorites" => _games.Where(g => g.IsFavorite),
            "recent" => _games.Where(g => g.LastPlayedAtUtc.HasValue).OrderByDescending(g => g.LastPlayedAtUtc),
            "emulated" => _games.Where(IsEmulatedGame),
            _ => _games
                .OrderByDescending(g => g.SourceCopies.Any(c => !c.IsRetired))
                .ThenByDescending(g => g.IsFavorite)
                .ThenByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue)
                .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
        };
        _homeCarouselGames = seq.ToArray();
        if (_homeCarouselGames.Count > 0 && ActiveSection == ConsoleSection.Home)
        {
            _selectedIndex = Math.Clamp(_selectedIndex, 0, _homeCarouselGames.Count - 1);
            _selectedGame = _homeCarouselGames[_selectedIndex];
        }
    }

    private void ApplyLibraryFilter()
    {
        IEnumerable<Game> seq = _games;
        if (_libraryFavoritesOnly || _libraryQuickFilter == "favorites")
            seq = seq.Where(g => g.IsFavorite);
        else if (_libraryQuickFilter == "installed")
            seq = seq.Where(IsGameInstalledLocally);
        else if (_libraryQuickFilter == "unplayed")
            seq = seq.Where(g => g.PlaytimeSeconds <= 0 && !g.LastPlayedAtUtc.HasValue);
        else if (_libraryQuickFilter == "emulated")
            seq = seq.Where(IsEmulatedGame);

        if (!string.IsNullOrWhiteSpace(_libraryStoreFilter))
            seq = seq.Where(g => string.Equals(g.PrimaryStoreLabel, _libraryStoreFilter, StringComparison.OrdinalIgnoreCase)
                || g.SourceCopies.Any(c => !c.IsRetired && string.Equals(c.Store, _libraryStoreFilter, StringComparison.OrdinalIgnoreCase)));

        if (!string.IsNullOrWhiteSpace(_librarySearchQuery))
            seq = seq.Where(g => g.Title.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)
                || g.Platform.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)
                || g.PrimaryStoreLabel.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(g.Tags) && g.Tags.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)));

        seq = _librarySortMode switch
        {
            "title" => seq.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            "lastPlayed" => seq.OrderByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            "store" => seq.OrderBy(g => g.PrimaryStoreLabel, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => seq.OrderByDescending(g => g.PlaytimeSeconds).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
        };

        _filteredGames = seq.ToArray();
        if (_filteredGames.Count > 0 && ActiveSection == ConsoleSection.Library)
        {
            _selectedIndex = Math.Clamp(_selectedIndex, 0, _filteredGames.Count - 1);
            _selectedGame = _filteredGames[_selectedIndex];
        }
    }

    public void UpdateGlyphFamily(GamepadGlyphFamily family)
    {
        _glyphs = GamepadGlyphSet.For(family);
        _globalSearch.UpdateGlyphFamily(family);
        _quickMusicOverlay.UpdateGlyphFamily(family);
        UpdateGlyphBar();
        UpdateHeaderClockAndStatus();
    }

    public void ShowGameLaunchScene(string title, string stage, string? coverPath = null)
    {
        _uiSounds.Play(UiSound.Launch);
        var heroPath = _selectedGame is { } g && g.Title == title ? ResolveHeroPath(g) : null;
        _launchScene.ShowLaunching(title, stage, coverPath, heroPath, _selectedGame?.PrimaryStoreLabel);
        ApplyConsoleMusic();
    }

    public void HideGameLaunchScene()
    {
        _launchScene.Hide();
        ApplyConsoleMusic();
    }

    public void SetTrailerBackdropSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            _trailerBackdrop.IsVisible = false;
            _trailerBackdrop.SetSource(null);
            return;
        }
        _trailerBackdrop.IsVisible = true;
        _trailerBackdrop.SetSource(source);
    }

    public void MoveVirtualPointer(double dx, double dy)
    {
        NoteUserActivity();
        _virtualPointer.MoveBy(dx, dy, Bounds.Size, this);
    }

    public void TriggerIdleScreen(IReadOnlyList<string>? slidePaths = null)
    {
        _idleScreen.HighContrast = _accessibility.HighContrast;
        _idleScreen.ReducedMotion = _accessibility.ReducedMotion;
        if (slidePaths is not null)
        {
            _idleScreen.Activate(slidePaths, BuildIdleStatusPillText());
            return;
        }
        var slides = BuildIdleSlides();
        var gallery = _coreServices?.MediaGallery;
        Func<ConsoleIdleSlide, CancellationToken, Task<string?>>? findLogo = gallery is null
            ? null
            : (slide, ct) => slide.Source is { } g ? gallery.FindTitleLogoAsync(g, ct) : Task.FromResult<string?>(null);
        _idleScreen.Activate(slides, findLogo, _glyphs.Family);
    }

    private IReadOnlyList<ConsoleIdleSlide> BuildIdleSlides()
    {
        var shuffled = _games.Where(g => !g.IsHidden).ToArray();
        Random.Shared.Shuffle(shuffled);
        var slides = new List<ConsoleIdleSlide>();
        var notPlayedLabel = LocalizationService.TranslateKey("IdleScreenNotPlayed");
        if (notPlayedLabel == "IdleScreenNotPlayed") notPlayedLabel = "Not played yet";

        foreach (var game in shuffled)
        {
            if (slides.Count >= 40) break;
            var picture = ResolveHeroPath(game) ?? ResolveCoverPath(game);
            if (string.IsNullOrWhiteSpace(picture) || !File.Exists(picture)) continue;

            var logo = !string.IsNullOrWhiteSpace(game.LogoSource) && File.Exists(game.LogoSource)
                ? game.LogoSource
                : null;
            var stores = game.SourceCopies
                .Where(c => !c.IsRetired)
                .Select(c => c.Store)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var label = game.PlaytimeLabel;
            var playtime = game.PlaytimeSeconds == 0 && game.LastPlayedAtUtc is null && label == Game.FormatDuration(0)
                ? notPlayedLabel
                : label;
            var lastPlayed = game.LastPlayedAtUtc?.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
            slides.Add(new ConsoleIdleSlide(picture, logo, game.Title, stores, playtime, lastPlayed, game));
        }

        if (slides.Count == 0)
        {
            foreach (var path in DiscoverIdleSlides())
                slides.Add(new ConsoleIdleSlide(path, null, "", [], "", null, null));
        }
        return slides;
    }

    private string? BuildIdleStatusPillText()
    {
        var parts = new List<string>();
        if (_coreServices?.Friends is { } friends && (friends.PlayingCount > 0 || friends.OnlineCount > 0))
            parts.Add($"👥 {friends.OnlineCount} online ({friends.PlayingCount} in-game)");
        if (_activeDownloadSummary is { Length: > 0 } dl)
            parts.Add($"⬇ {dl}");
        return parts.Count > 0 ? string.Join("   ·   ", parts) : null;
    }

    private IReadOnlyList<string> DiscoverIdleSlides()
    {
        var result = new List<string>();
        foreach (var g in _games)
        {
            var hero = ResolveHeroPath(g);
            if (!string.IsNullOrWhiteSpace(hero)) result.Add(hero);
            else if (ResolveCoverPath(g) is { } cover) result.Add(cover);
            if (result.Count >= 14) break;
        }
        if (result.Count < 14)
        {
            foreach (var folder in LinuxCaptureFolders.Discover(new LinuxSteamInstallation(_paths)))
            {
                if (!Directory.Exists(folder)) continue;
                try
                {
                    foreach (var img in Directory.EnumerateFiles(folder, "*.png", SearchOption.TopDirectoryOnly).Take(6))
                        result.Add(img);
                }
                catch { }
                if (result.Count >= 20) break;
            }
        }
        return result;
    }

    public void HandleGamepad(GamepadNavigationAction action)
    {
        NoteUserActivity();
        if (IsConsoleLoading)
        {
            HandleConsoleLoadingInput(action);
            return;
        }
        if (_entryBanner.IsVisible)
        {
            DismissEntryAnimation();
            return;
        }
        if (_idleScreen.IsVisible)
        {
            var slideGame = _idleScreen.Current?.Source;
            _idleScreen.Dismiss();
            _uiSounds.Play(UiSound.Ready);
            if (slideGame is not null)
            {
                if (action == GamepadNavigationAction.Play) OpenGamePage(slideGame);
                else if (action == GamepadNavigationAction.Search) InvokePlayGame(slideGame);
            }
            return;
        }
        if (_consoleQuickMenuOverlay is { IsVisible: true })
        {
            HandleConsoleQuickMenuGamepad(action);
            return;
        }
        if (_libraryFiltersOverlay is { IsVisible: true })
        {
            HandleLibraryFiltersModalInput(action);
            return;
        }
        if (_rareTrophyOverlay.IsVisible)
        {
            if (action is GamepadNavigationAction.Back or GamepadNavigationAction.Play)
            {
                _rareTrophyOverlay.IsVisible = false;
                _uiSounds.Play(UiSound.Back);
            }
            return;
        }
        if (_lightboxOverlay.IsVisible)
        {
            if (action is GamepadNavigationAction.Back) CloseLightbox();
            else if (action is GamepadNavigationAction.Left) StepLightboxGallery(-1);
            else if (action is GamepadNavigationAction.Right) StepLightboxGallery(1);
            else if (action is GamepadNavigationAction.Play)
            {
                if (_lightboxVideo.IsVisible) _lightboxVideo.TogglePause();
                else CloseLightbox();
            }
            return;
        }
        if (_globalSearch.IsVisible)
        {
            _globalSearch.HandleGamepad(action);
            return;
        }
        if (_quickMusicOverlay.IsVisible)
        {
            _quickMusicOverlay.HandleGamepad(action);
            return;
        }
        if (_browserOsk.IsVisible)
        {
            _browserOsk.HandleGamepad(action);
            return;
        }
        if (_virtualKeyboard.IsVisible)
        {
            _virtualKeyboard.HandleGamepad(action);
            return;
        }
        if (HandleTopHeaderInput(action))
        {
            return;
        }
        if (_virtualPointer.IsVisible)
        {
            if (action == GamepadNavigationAction.Play && _virtualPointer.TryClickUnderPointer(this))
            {
                _uiSounds.Play(UiSound.Confirm);
                return;
            }
            if (action == GamepadNavigationAction.PageUp && _virtualPointer.TryScrollUnderPointer(this, 0, 240))
                return;
            if (action == GamepadNavigationAction.PageDown && _virtualPointer.TryScrollUnderPointer(this, 0, -240))
                return;
        }

        if (ActiveSection is ConsoleSection.Browser or ConsoleSection.Stores
            && action == GamepadNavigationAction.Up
            && EnterTopHeaderFocus(ActiveSection))
        {
            return;
        }

        if (ActiveSection == ConsoleSection.GamePage
            && action is GamepadNavigationAction.Left or GamepadNavigationAction.Right or GamepadNavigationAction.Up or GamepadNavigationAction.Down or GamepadNavigationAction.PageUp or GamepadNavigationAction.PageDown or GamepadNavigationAction.Play or GamepadNavigationAction.Back
            && HandleGamePageDirectionalInput(action))
        {
            return;
        }

        if (ActiveSection == ConsoleSection.Home && _activeHomeSubPage is null
            && action is GamepadNavigationAction.Left or GamepadNavigationAction.Right or GamepadNavigationAction.Up or GamepadNavigationAction.Down or GamepadNavigationAction.Play or GamepadNavigationAction.Back
            && HandleHomeDirectionalInput(action))
        {
            return;
        }

        if (ActiveSection == ConsoleSection.Library
            && action is GamepadNavigationAction.Left or GamepadNavigationAction.Right or GamepadNavigationAction.Up or GamepadNavigationAction.Down or GamepadNavigationAction.PageUp or GamepadNavigationAction.PageDown or GamepadNavigationAction.Play
            && HandleLibraryDirectionalInput(action))
        {
            return;
        }

        if (ActiveSection == ConsoleSection.Trophies
            && action is GamepadNavigationAction.Left or GamepadNavigationAction.Right or GamepadNavigationAction.Up or GamepadNavigationAction.Down or GamepadNavigationAction.PageUp or GamepadNavigationAction.PageDown or GamepadNavigationAction.Play
            && HandleTrophiesDirectionalInput(action))
        {
            return;
        }

        if (action is GamepadNavigationAction.Left or GamepadNavigationAction.Right or GamepadNavigationAction.Up or GamepadNavigationAction.Down or GamepadNavigationAction.Play
            && HandleGenericSpatialNavigation(action))
        {
            return;
        }

        switch (action)
        {
            case GamepadNavigationAction.NextTab:
                StepTopNavTab(1);
                break;
            case GamepadNavigationAction.PrevTab:
                StepTopNavTab(-1);
                break;
            case GamepadNavigationAction.Play:
                _uiSounds.Play(UiSound.Confirm);
                if (ActiveSection == ConsoleSection.GamePage && _selectedGame is { } game)
                    InvokePlayGame(game);
                break;
            case GamepadNavigationAction.Back:
                _uiSounds.Play(UiSound.Back);
                if (_connectionOptionsOverlay is { IsVisible: true }) { CloseConsoleConnectionOptionsOverlay(); break; }
                if (_connectionAuthOverlay is { IsVisible: true }) { CloseConsoleConnectionAuthOverlay(); break; }
                if (_virtualPointer.IsVisible && ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores)) { _virtualPointer.Hide(); break; }
                if (ActiveSection == ConsoleSection.Browser && _embeddedBrowserView is { CanGoBack: true } bv) { bv.GoBack(); break; }
                if (ActiveSection == ConsoleSection.Stores && _storesWebView is { CanGoBack: true } sv) { sv.GoBack(); break; }
                if (_activeHomeSubPage is not null) { _activeHomeSubPage = null; RenderActiveSection(); break; }
                if (_achievementsDetailGame is not null)
                {
                    var returnToGame = _achievementsReturnToGamePage;
                    _achievementsDetailGame = null;
                    _achievementsReturnToGamePage = false;
                    if (returnToGame && _selectedGame is not null)
                        NavigateToSection((int)ConsoleSection.GamePage);
                    else
                    {
                        UpdateHeroBackdropForSelectedGame();
                        RenderActiveSection();
                    }
                    break;
                }
                if (TryHandleOffersBack()) break;
                if (TryHandleSettingsBack()) break;
                if (ActiveSection != ConsoleSection.Home) NavigateToSection((int)ConsoleSection.Home);
                else RequestExitToDesktop();
                break;
            case GamepadNavigationAction.Search:
                OpenGlobalSearch();
                break;
            case GamepadNavigationAction.ToggleConsole:
                RequestExitToDesktop();
                break;
            case GamepadNavigationAction.QuickMenu:
            case GamepadNavigationAction.Overlay:
                OpenConsoleQuickMenu();
                break;
        }
    }

    private void RequestExitToDesktop()
    {
        _uiSounds.Play(UiSound.Back);
        ReturnToDesktopRequested?.Invoke();
        Close();
    }

    private void InvokePlayGame(Game game)
    {
        _uiSounds.Play(UiSound.Launch);
        PlayGameRequested?.Invoke(game);
    }

    private void OpenGamePage(Game game)
    {
        if (ActiveSection != ConsoleSection.GamePage)
            _gamePageReturnSection = ActiveSection;
        _selectedGame = game;
        NavigateToSection((int)ConsoleSection.GamePage);
    }

    private void OpenGameAchievementsPage(Game game)
    {
        _achievementsReturnToGamePage = ActiveSection == ConsoleSection.GamePage;
        _achievementsDetailGame = game;
        _perGameAchSearch = "";
        _perGameAchFilter = "all";
        _perGameAchCopyId = null;
        NavigateToSection((int)ConsoleSection.Trophies);
    }

    private void StepTopNavTab(int delta)
    {
        if (_topNavTabs.Count == 0) return;
        var currentIdx = _topNavTabs.FindIndex(t => t.Section == ActiveSection);
        if (currentIdx < 0) currentIdx = 0;
        var nextIdx = (currentIdx + delta + _topNavTabs.Count) % _topNavTabs.Count;
        var target = _topNavTabs[nextIdx];
        _activeHomeSubPage = null;
        _achievementsDetailGame = null;
        NavigateToSection((int)target.Section);
    }

    private void NavigateToSection(ConsoleSection section)
    {
        var idx = Array.IndexOf(Sections, section);
        NavigateToSection(idx >= 0 ? idx : 0);
    }

    private void NavigateToSection(int index)
    {
        var previous = ActiveSection;
        _activeSectionIndex = Math.Clamp(index, 0, Sections.Length - 1);
        ClearTopHeaderFocus();
        CloseBrowserOsk();
        CloseConsoleLibraryFiltersModal(silent: true);
        ClearSpatialFocus();
        _spatialSavedBeforeHeader = null;

        if (previous == ConsoleSection.GamePage && ActiveSection != ConsoleSection.GamePage)
            StopGamePageTrailer();
        if (previous == ConsoleSection.Home && ActiveSection != ConsoleSection.Home)
            CancelHomeMediaAndTrailer();
        if (ActiveSection != ConsoleSection.Home)
            _activeHomeSubPage = null;
        if (ActiveSection != ConsoleSection.Trophies)
            _achievementsDetailGame = null;
        if (ActiveSection is ConsoleSection.Browser or ConsoleSection.Stores)
        {
            if (_gamepad is { ConnectedControllerCount: > 0 })
                _virtualPointer.ShowCentered(Bounds.Size);
        }
        else if (previous is ConsoleSection.Browser or ConsoleSection.Stores)
        {
            _virtualPointer.Hide();
        }

        _uiSounds.Play(UiSound.Section);
        var accentBrush = ConsoleThemeHelper.AccentBrush;
        var textBrush = ConsoleThemeHelper.TextBrush;
        foreach (var (sec, _, btn, icon, label) in _topNavTabs)
        {
            var active = sec == ActiveSection;
            btn.Opacity = active ? 1.0 : 0.84;
            var fg = active ? accentBrush : textBrush;
            icon.Stroke = fg;
            label.Foreground = fg;
            label.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        }

        // Windows hides top-right utilities on Stores (Image 6) and Offers
        _headerUtilitiesPanel.IsVisible = ActiveSection is not ConsoleSection.Stores and not ConsoleSection.Offers;

        // Windows modern separator lines on non-Home screens (hidden on Home and full-bleed Store/Browser)
        var showSeparators = ActiveSection is not ConsoleSection.Home and not ConsoleSection.GamePage and not ConsoleSection.Offers;
        _headerSeparator.IsVisible = showSeparators;
        _footerSeparator.IsVisible = showSeparators;

        if (ActiveSection == ConsoleSection.Home) ApplyHomeCategoryFilter();
        else if (ActiveSection == ConsoleSection.Library)
        {
            ApplyLibraryFilter();
            _libraryInPagerBar = false;
        }

        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
        UpdateGlyphBar();
    }

    private void CycleHomeCategory(int delta)
    {
        var idx = Array.FindIndex(HomeCategories, c => c.Key == _homeCategory);
        if (idx < 0) idx = 0;
        idx = (idx + delta + HomeCategories.Length) % HomeCategories.Length;
        _homeCategory = HomeCategories[idx].Key;
        _selectedIndex = 0;
        ApplyHomeCategoryFilter();
        _uiSounds.Play(UiSound.Navigate);
        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
    }

    private void MoveSelection(int delta)
    {
        var list = ActiveSection switch
        {
            ConsoleSection.Home => _homeCarouselGames,
            ConsoleSection.Library => _filteredGames,
            _ => _games
        };
        if (list.Count == 0) return;
        var next = Math.Clamp(_selectedIndex + delta, 0, list.Count - 1);
        if (next == _selectedIndex && _selectedGame?.Id == list[next].Id) return;
        _selectedIndex = next;
        _selectedGame = list[_selectedIndex];
        _uiSounds.Play(UiSound.Navigate);
        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
    }

    private void RenderActiveSection()
    {
        var isPerGameAchievements = ActiveSection == ConsoleSection.Trophies && _achievementsDetailGame is not null;
        _topHeaderBar.IsVisible = !isPerGameAchievements;
        var showSeparators = !isPerGameAchievements
            && ActiveSection is not ConsoleSection.Home and not ConsoleSection.GamePage and not ConsoleSection.Offers;
        _headerSeparator.IsVisible = showSeparators;
        _footerSeparator.IsVisible = showSeparators;

        _sectionHost.Content = ActiveSection switch
        {
            ConsoleSection.Home => _activeHomeSubPage is { } sub ? BuildHomeUtilitySubPage(sub) : BuildPersistentHomeView(),
            ConsoleSection.Library => BuildLibraryView(),
            ConsoleSection.GamePage => BuildGamePageView(),
            ConsoleSection.Trophies => _achievementsDetailGame is { } g ? BuildPerGameAchievementsView(g) : BuildTrophiesView(),
            ConsoleSection.Offers => BuildOffersView(),
            ConsoleSection.Stores => BuildStoresView(),
            ConsoleSection.Downloads => BuildDownloadsView(),
            ConsoleSection.Connections => BuildConnectionsView(),
            ConsoleSection.Captures => BuildCapturesView(),
            ConsoleSection.Browser => BuildBrowserView(),
            ConsoleSection.Profile => BuildProfileView(),
            ConsoleSection.Settings => BuildSettingsView(),
            _ => BuildPersistentHomeView()
        };
    }

    private Control BuildHomeView()
    {
        // Category filter tabs: All / Installed / Favorites / Recent / Emulated
        var catBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (key, label) in HomeCategories)
        {
            var captured = key;
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(14, 7),
                FontSize = 13
            };
            btn.Classes.Set("accent", _homeCategory == key);
            btn.Click += (_, _) =>
            {
                _homeCategory = captured;
                _selectedIndex = 0;
                ApplyHomeCategoryFilter();
                _uiSounds.Play(UiSound.Navigate);
                UpdateHeroBackdropForSelectedGame();
                RenderActiveSection();
            };
            catBar.Children.Add(btn);
        }

        // PS5-style square tile carousel: News tile, Friends tile, then game covers (matches Windows ControllerWindow)
        var carouselPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 6, 0, 8), VerticalAlignment = VerticalAlignment.Top };
        carouselPanel.Children.Add(BuildPs5UtilityTile(
            "News",
            "M3,4 H17 V20 H3 Z M17,8 H21 V19 C21,19.6 20.6,20 20,20 H17 M6,8 H14 M6,12 H14 M6,16 H11",
            null,
            () => OpenOffersSubTab(1)));

        var onlineFriends = _coreServices?.Friends?.OnlineCount ?? 0;
        carouselPanel.Children.Add(BuildPs5UtilityTile(
            "Friends",
            "M9,11 A4,4 0 1 1 9,3 A4,4 0 1 1 9,11 Z M1,21 C1,16 4.5,13.5 9,13.5 C13.5,13.5 17,16 17,21 M16,3.3 A4,4 0 0 1 16,10.7 M19,13.8 C21.5,14.8 23,17.3 23,21",
            onlineFriends > 0 ? onlineFriends.ToString() : null,
            () => OpenOffersSubTab(2)));

        Border? focusedCard = null;
        for (var i = 0; i < Math.Min(24, _homeCarouselGames.Count); i++)
        {
            var isFocused = i == _selectedIndex;
            var card = BuildCarouselCard(_homeCarouselGames[i], isFocused, i);
            if (isFocused) focusedCard = card;
            carouselPanel.Children.Add(card);
        }
        if (_homeCarouselGames.Count == 0)
        {
            carouselPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(190, 20, 20, 24)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(24, 36),
                MinWidth = 360,
                Child = new TextBlock { Text = "No games in this category yet. Connect a store or add a game.", Opacity = 0.8 }
            });
        }

        var carouselScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = carouselPanel
        };
        if (focusedCard is not null)
        {
            var target = focusedCard;
            carouselScroll.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => target.BringIntoView());
        }

        // Selected game hero info block (Logo + Store/Playtime + Play / ... / Favorite, matches Windows ControllerWindow)
        Control selectedBanner = new Border();
        if (_selectedGame is { } sel)
        {
            var logoTitleHost = new Grid { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 500, MinHeight = 64 };
            var fallbackTitle = new TextBlock
            {
                Text = sel.Title,
                FontSize = 44,
                FontWeight = FontWeight.Bold,
                Foreground = new SolidColorBrush(Color.Parse("#F5F5F5")),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var logoImg = new Image
            {
                MaxHeight = 112,
                MaxWidth = 480,
                HorizontalAlignment = HorizontalAlignment.Left,
                Stretch = Stretch.Uniform,
                IsVisible = false
            };
            logoTitleHost.Children.Add(fallbackTitle);
            logoTitleHost.Children.Add(logoImg);
            var logoCandidates = AvaloniaArtworkCache.GetLogoCandidates(sel);
            if (logoCandidates.Count > 0)
            {
                AvaloniaArtworkCache.LoadIntoImage(logoImg, logoCandidates, 520, loaded =>
                {
                    if (loaded)
                    {
                        logoImg.IsVisible = true;
                        fallbackTitle.IsVisible = false;
                    }
                }, _lifetime.Token);
            }

            var playBtn = new Button
            {
                Content = Loc.T("UiPlay", "Play"),
                Width = 148,
                Height = 44,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.Parse("#D8D8D8")),
                Foreground = new SolidColorBrush(Color.Parse("#101010")),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(3),
                FontSize = 15,
                FontWeight = FontWeight.SemiBold
            };
            playBtn.Click += (_, _) => InvokePlayGame(sel);

            var detailsBtn = new Button
            {
                Content = "•••",
                Width = 46,
                Height = 44,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(190, 24, 24, 28)),
                Foreground = new SolidColorBrush(Color.Parse("#F2F2F2")),
                BorderBrush = new SolidColorBrush(Color.FromArgb(120, 120, 120, 130)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                FontSize = 14
            };
            detailsBtn.Click += (_, _) => OpenGamePage(sel);

            var favBtn = new Button
            {
                Content = sel.IsFavorite ? "♥" : "♡",
                Width = 44,
                Height = 44,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Color.Parse(sel.IsFavorite ? "#FF5263" : "#B8B8B8")),
                FontSize = 22
            };
            favBtn.Click += async (_, _) =>
            {
                _uiSounds.Play(UiSound.Confirm);
                await _store.SetFavoriteAsync(sel.Id, !sel.IsFavorite, _lifetime.Token);
                await ReloadLibraryAsync();
            };

            var totalMin = sel.PlaytimeSeconds / 60;
            var hrs = totalMin / 60;
            var mins = totalMin % 60;
            var playtimeStr = totalMin <= 0
                ? ""
                : hrs > 0 && mins > 0 ? $" · {hrs} h {mins} min"
                : hrs > 0 ? $" · {hrs} h"
                : $" · {mins} min";

            selectedBanner = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(6, 26, 0, 12),
                HorizontalAlignment = HorizontalAlignment.Left,
                Children =
                {
                    logoTitleHost,
                    new TextBlock
                    {
                        Text = $"{sel.PrimaryStoreLabel}{playtimeStr}",
                        FontSize = 15,
                        Foreground = new SolidColorBrush(Color.Parse("#E6E6E6"))
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children = { playBtn, detailsBtn, favBtn }
                    }
                }
            };
        }

        // Bottom strip: subtle 16:9 media / quick cards (matches bottom row in Windows ControllerWindow)
        var bottomStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(6, 16, 0, 8) };
        if (_selectedGame is { } activeGame)
        {
            var heroCandidates = AvaloniaArtworkCache.GetHeroCandidates(activeGame);
            if (heroCandidates.Count > 0)
            {
                var mediaImg = new Image { Stretch = Stretch.UniformToFill };
                AvaloniaArtworkCache.LoadIntoImage(mediaImg, heroCandidates, 420, null, _lifetime.Token);
                var previewTile = new Border
                {
                    Width = 248,
                    Height = 136,
                    CornerRadius = new CornerRadius(3),
                    ClipToBounds = true,
                    Background = new SolidColorBrush(Color.FromArgb(180, 20, 20, 24)),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = mediaImg
                };
                previewTile.PointerPressed += (_, _) => OpenGamePage(activeGame);
                bottomStrip.Children.Add(previewTile);
            }
        }
        bottomStrip.Children.Add(BuildActivityHomeTile());
        bottomStrip.Children.Add(BuildSurpriseWheelHomeTile());

        if (_surpriseWheel.Parent is Panel previousWheelHost)
            previousWheelHost.Children.Remove(_surpriseWheel);
        _surpriseWheel.IsVisible = _surpriseWheelExpanded;

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    carouselScroll,
                    selectedBanner,
                    new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = bottomStrip
                    },
                    _surpriseWheel
                }
            }
        };
    }

    private Border BuildActivityHomeTile()
    {
        var weekHours = _recent7DaySeconds / 3600d;
        var streak = _streakSummary.CurrentStreakDays > 0
            ? $"🔥 {_streakSummary.CurrentStreakDays}-day streak (best {_streakSummary.LongestStreakDays})"
            : "Start a play streak today";
        var summary = $"{weekHours:0.0} h last 7 days · {_recent7DaySessions} session(s)\n{streak}";
        return BuildHomeTileCard("Activity & Streak", "📊", summary, "#243B64", () => NavigateToSection((int)ConsoleSection.Profile));
    }

    private Border BuildFriendsHomeTile()
    {
        string summary;
        if (_coreServices?.Friends is { } friends)
        {
            var top = friends.PlayingFriends.Take(2)
                .Select(f => $"{f.Name} ({f.GameTitle})")
                .Concat(friends.OnlineFriends.Take(2).Select(f => f.Name))
                .Take(2)
                .ToArray();
            var topLine = top.Length > 0 ? string.Join(", ", top) : "No friends currently online";
            summary = $"{friends.PlayingCount} in-game · {friends.OnlineCount} online / {friends.TotalCount}\n{topLine}";
        }
        else
        {
            summary = "Connect Steam, Epic, or GOG to see live friends and Steam Chat.";
        }
        return BuildHomeTileCard("Friends & Steam Chat", "👥", summary, "#1E4D3E", () => OpenOffersSubTab(2));
    }

    private Border BuildNewsHomeTile()
    {
        var headline = _cachedNews.FirstOrDefault() is { } top
            ? $"{top.FeedTitle}: {top.Title}"
            : (_newsLoadStarted ? "Loading latest gaming headlines…" : "Browse gaming news & storefronts");
        return BuildHomeTileCard("Gaming News", "📰", headline, "#4B3568", () =>
        {
            if (_cachedNews.FirstOrDefault() is { } article && !string.IsNullOrWhiteSpace(article.ArticleUrl))
                OpenUrlInEmbeddedBrowser(article.ArticleUrl);
            else
                OpenOffersSubTab(1);
        });
    }

    private Border BuildSurpriseWheelHomeTile()
    {
        var hint = _surpriseWheelExpanded
            ? "Wheel open below — spin for a random pick with HLTB length!"
            : $"Can't decide? Spin across {_games.Count} game(s) with cover art & HLTB hours.";
        return BuildHomeTileCard("Surprise Wheel", "🎲", hint, "#5A3D1C", () =>
        {
            _surpriseWheelExpanded = !_surpriseWheelExpanded;
            _uiSounds.Play(UiSound.OpenPanel);
            RenderActiveSection();
            if (_surpriseWheelExpanded) _surpriseWheel.StartSpin();
        });
    }

    private Border BuildHomeTileCard(string title, string icon, string body, string tintHex, Action onClick)
    {
        var card = new Border
        {
            Width = 285,
            MinHeight = 118,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(16, 14),
            Background = new SolidColorBrush(Color.FromArgb(205, 20, 24, 34)),
            BorderBrush = new SolidColorBrush(Color.Parse(tintHex)),
            BorderThickness = new Thickness(1.5),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            new TextBlock { Text = icon, FontSize = 18 },
                            new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center }
                        }
                    },
                    new TextBlock { Text = body, FontSize = 13, Opacity = 0.85, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            }
        };
        card.PointerEntered += (_, _) => _uiSounds.Play(UiSound.Navigate);
        card.PointerPressed += (_, _) => { _uiSounds.Play(UiSound.Confirm); onClick(); };
        return card;
    }

    private Border BuildCarouselCard(Game game, bool isFocused, int index)
    {
        var size = isFocused ? 152.0 : 114.0;
        var card = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(isFocused ? 2 : 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(220, 22, 22, 26)),
            BorderBrush = new SolidColorBrush(isFocused ? Color.Parse("#F2F2F2") : Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(isFocused ? 2.5 : 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            ClipToBounds = true
        };

        card.Child = CreateCoverControl(game, size - (isFocused ? 5 : 0), size - (isFocused ? 5 : 0));

        card.PointerEntered += (_, _) =>
        {
            if (_selectedIndex != index)
                _uiSounds.Play(UiSound.Navigate);
        };
        card.PointerPressed += (_, args) =>
        {
            _selectedIndex = index;
            _selectedGame = game;
            UpdateHeroBackdropForSelectedGame();
            if (args.ClickCount >= 2 || isFocused)
                OpenGamePage(game);
            else
            {
                _uiSounds.Play(UiSound.Navigate);
                RenderActiveSection();
            }
        };
        return card;
    }

    private Border BuildGameTile(Game game, bool isFocused, int index)
    {
        var accent = ConsoleThemeHelper.AccentBrush;
        var card = new Border
        {
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(4),
            Background = isFocused ? ConsoleThemeHelper.SelectedBrush : Brushes.Transparent,
            BorderBrush = isFocused ? accent : Brushes.Transparent,
            BorderThickness = new Thickness(isFocused ? 2.5 : 1),
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        var coverFallback = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(10),
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = game.Initials, FontSize = 34, FontWeight = FontWeight.Light, Foreground = ConsoleThemeHelper.MutedBrush, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = game.Title, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxLines = 2 }
            }
        };
        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        var coverCandidates = AvaloniaArtworkCache.GetCoverCandidates(game);
        if (coverCandidates.Count > 0)
        {
            ConsoleViewportMediaLoader.AttachLazyImage(
                coverImg,
                card,
                coverCandidates,
                decodeWidth: AvaloniaArtworkCache.ConsoleCoverDecodeWidth,
                onLoaded: ok => coverFallback.IsVisible = !ok,
                lifetimeToken: _lifetime.Token);
        }

        var coverGrid = new Grid { Children = { coverFallback, coverImg } };
        if (IsGameInstalledLocally(game))
        {
            coverGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6),
                Background = ConsoleThemeHelper.AccentBrush,
                Padding = new Thickness(6, 2),
                Child = new TextBlock { Text = Loc.T("UiInstalled", "Installed"), FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.AccentTextBrush }
            });
        }

        var coverBox = new Border
        {
            Height = 250,
            CornerRadius = new CornerRadius(0),
            ClipToBounds = true,
            Background = ConsoleThemeHelper.RaisedBrush,
            Child = coverGrid
        };

        var playLabel = game.PlaytimeSeconds > 0 ? $" · {Game.FormatDuration(game.PlaytimeSeconds)}" : "";
        var copyText = string.IsNullOrWhiteSpace(game.CopiesLabel) ? game.PrimaryStoreLabel : game.CopiesLabel;

        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(coverBox);
        stack.Children.Add(new TextBlock
        {
            Text = game.Title,
            FontSize = 17,
            FontWeight = FontWeight.Normal,
            Foreground = ConsoleThemeHelper.TextBrush,
            Margin = new Thickness(4, 6, 4, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"{copyText}{playLabel}",
            FontSize = 13,
            Foreground = ConsoleThemeHelper.MutedBrush,
            Margin = new Thickness(4, 0, 4, 4),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        card.Child = stack;
        card.PointerPressed += (_, _) =>
        {
            _selectedIndex = index;
            _selectedGame = game;
            OpenGamePage(game);
        };
        return card;
    }

    private Control CreateCoverControl(Game game, double width, double height)
    {
        var fallback = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(8),
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = game.Initials, FontSize = 24, FontWeight = FontWeight.Light, Opacity = 0.85, HorizontalAlignment = HorizontalAlignment.Center },
                new TextBlock { Text = game.Title, FontSize = 11, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        var img = new Image { Stretch = Stretch.UniformToFill };
        var grid = new Grid { Children = { fallback, img } };
        var border = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Background = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#1D1D1D")),
            Child = grid
        };

        var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
        if (candidates.Count > 0)
        {
            ConsoleViewportMediaLoader.AttachLazyImage(
                img,
                border,
                candidates,
                decodeWidth: AvaloniaArtworkCache.ConsoleCoverDecodeWidth,
                onLoaded: loaded => fallback.IsVisible = !loaded,
                lifetimeToken: _lifetime.Token);
        }

        return border;
    }

    private Bitmap? TryGetCachedBitmap(string path, int maxWidth)
    {
        var key = $"{path}|{maxWidth}";
        if (_coverThumbCache.TryGetValue(key, out var existing)) return existing;
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var decoded = Bitmap.DecodeToWidth(stream, maxWidth);
            if (_coverThumbCache.Count > 120)
            {
                foreach (var oldKey in _coverThumbCache.Keys.Take(30).ToArray())
                    if (_coverThumbCache.TryRemove(oldKey, out var oldBmp)) oldBmp.Dispose();
            }
            return _coverThumbCache.GetOrAdd(key, decoded);
        }
        catch { return null; }
    }

    private void UpdateHeroBackdropForSelectedGame()
    {
        var perGameAch = ActiveSection == ConsoleSection.Trophies ? _achievementsDetailGame : null;
        var showHero = perGameAch is not null || ActiveSection is ConsoleSection.Home or ConsoleSection.GamePage;
        var game = perGameAch ?? (showHero ? _selectedGame : null);
        var heroKey = game is not null ? $"game:{game.Id}" : null;
        if (string.Equals(_lastHeroSource, heroKey, StringComparison.Ordinal)) return;
        _lastHeroSource = heroKey;

        try { _heroLoadCts?.Cancel(); _heroLoadCts?.Dispose(); } catch { }
        _heroLoadCts = null;

        if (game is null)
        {
            _heroCrossfadeTimer.Stop();
            _heroBackdropA.Opacity = 0;
            _heroBackdropA.IsVisible = false;
            _heroBackdropB.Opacity = 0;
            _heroBackdropB.IsVisible = false;
            _heroScrim.IsVisible = false;
            return;
        }

        var candidates = AvaloniaArtworkCache.GetHeroCandidates(game)
            .Concat(AvaloniaArtworkCache.GetCoverCandidates(game))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
        {
            _heroCrossfadeTimer.Stop();
            _heroBackdropA.Opacity = 0;
            _heroBackdropA.IsVisible = false;
            _heroBackdropB.Opacity = 0;
            _heroBackdropB.IsVisible = false;
            _heroScrim.IsVisible = false;
            return;
        }

        // Fast zero-I/O RAM hit: present prefetched/cached hero immediately without a thread-pool hop.
        if (AvaloniaArtworkCache.TryGetCachedBitmap(candidates, AvaloniaArtworkCache.ConsoleHeroDecodeWidth, out var warmHero)
            && warmHero is not null)
        {
            PresentDecodedHeroBackdrop(warmHero);
            return;
        }

        var expectedKey = heroKey;
        _heroLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _heroLoadCts.Token;
        _ = Task.Run(async () =>
        {
            var decoded = await AvaloniaArtworkCache.LoadBitmapAsync(candidates, AvaloniaArtworkCache.ConsoleHeroDecodeWidth, ct, ArtworkLoadPriority.High).ConfigureAwait(false);
            if (_closed || ct.IsCancellationRequested || decoded is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || ct.IsCancellationRequested || !string.Equals(_lastHeroSource, expectedKey, StringComparison.Ordinal)) return;
                PresentDecodedHeroBackdrop(decoded);
            });
        }, ct);
    }

    private void PresentDecodedHeroBackdrop(Bitmap decoded)
    {
        _heroShowingA = !_heroShowingA;
        if (_heroShowingA)
        {
            _heroBitmapA = decoded;
            _heroBackdropA.Source = decoded;
        }
        else
        {
            _heroBitmapB = decoded;
            _heroBackdropB.Source = decoded;
        }

        _heroScrim.IsVisible = true;
        if (_homeTrailerPlaying)
        {
            // Keep hero hidden behind active trailer; RestoreHeroBackdropAfterTrailer will reveal it when trailer finishes
            _heroBackdropA.Opacity = 0;
            _heroBackdropA.IsVisible = false;
            _heroBackdropB.Opacity = 0;
            _heroBackdropB.IsVisible = false;
            return;
        }
        if (_accessibility.ReducedMotion)
        {
            _heroCrossfadeTimer.Stop();
            _heroFadeProgress = 1.0;
            _heroBackdropA.IsVisible = _heroShowingA;
            _heroBackdropA.Opacity = _heroShowingA ? 0.92 : 0;
            _heroBackdropB.IsVisible = !_heroShowingA;
            _heroBackdropB.Opacity = _heroShowingA ? 0 : 0.92;
        }
        else
        {
            _heroFadeProgress = 0.0;
            _heroBackdropA.IsVisible = _heroBackdropA.Source is not null;
            _heroBackdropB.IsVisible = _heroBackdropB.Source is not null;
            _heroCrossfadeTimer.Start();
        }
    }

    private void StepHeroCrossfade()
    {
        _heroFadeProgress = Math.Min(1.0, _heroFadeProgress + 0.12);
        const double maxOpacity = 0.92;
        if (_heroShowingA)
        {
            _heroBackdropA.Opacity = maxOpacity * _heroFadeProgress;
            _heroBackdropB.Opacity = maxOpacity * (1.0 - _heroFadeProgress);
        }
        else
        {
            _heroBackdropB.Opacity = maxOpacity * _heroFadeProgress;
            _heroBackdropA.Opacity = maxOpacity * (1.0 - _heroFadeProgress);
        }
        if (_heroFadeProgress >= 1.0)
        {
            _heroCrossfadeTimer.Stop();
            _heroBackdropA.IsVisible = _heroShowingA;
            _heroBackdropB.IsVisible = !_heroShowingA;
        }
    }

    private static Button BuildNavArrowButton(string glyph, Action onClick)
    {
        var btn = new Button
        {
            Content = new TextBlock { Text = glyph, FontSize = 13, Foreground = new SolidColorBrush(Color.Parse("#D0D0D6")), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            Width = 24,
            Height = 26,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Control BuildCustomNavTabContent(string label, string pathData)
    {
        return new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new global::Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse(pathData),
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Stroke = new SolidColorBrush(Color.Parse("#F2F2F2")),
                    StrokeThickness = 1.6,
                    StrokeJoin = PenLineJoin.Round,
                    StrokeLineCap = PenLineCap.Round
                },
                new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.Parse("#F2F2F2")),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        };
    }

    private static Control BuildConsoleNavTabContent(ConsoleSection section)
    {
        var pathData = section switch
        {
            ConsoleSection.Home => "M5,7 H19 C22,7 23,10 23,14 C23,19 20,20 17,16 H7 C4,20 1,19 1,14 C1,10 2,7 5,7 Z M7,10 V14 M5,12 H9 M16,11 H16.1 M19,14 H19.1",
            ConsoleSection.Library => "M2,2 H10 V10 H2 Z M14,2 H22 V10 H14 Z M2,14 H10 V22 H2 Z M14,14 H22 V22 H14 Z",
            ConsoleSection.Trophies => "M7,4 H17 V10 C17,13 14.8,15 12,15 C9.2,15 7,13 7,10 Z M7,6 H4 V9 C4,10.5 5.2,11.5 7,11.5 M17,6 H20 V9 C20,10.5 18.8,11.5 17,11.5 M12,15 V19 M8,19 H16",
            ConsoleSection.Offers => "M2,3 H12 L22,13 L13,22 L2,11 Z M6,7 H6.1 M10,16 L16,10",
            ConsoleSection.Downloads => "M12,3 V15 M7,10 L12,15 L17,10 M4,19 H20",
            ConsoleSection.Connections => "M5,3 A3,3 0 1 1 5,9 A3,3 0 1 1 5,3 Z M19,3 A3,3 0 1 1 19,9 A3,3 0 1 1 19,3 Z M12,15 A3,3 0 1 1 12,21 A3,3 0 1 1 12,15 Z",
            ConsoleSection.Captures => "M3,3 H21 V21 H3 Z M7,17 L11,12 L14,15 L17,10 L21,16 M8,8 H8.1",
            ConsoleSection.Profile => "M12,12 A4.5,4.5 0 1 1 12,3 A4.5,4.5 0 1 1 12,12 Z M4,21 C4,16.5 7.5,14 12,14 C16.5,14 20,16.5 20,21",
            ConsoleSection.Settings => "M12,8.5 A3.5,3.5 0 1 0 12,15.5 A3.5,3.5 0 1 0 12,8.5 Z M3,12 H6 M18,12 H21 M12,3 V6 M12,18 V21",
            _ => "M3,5 H21 V19 H3 Z M8,10 H16 M8,14 H13"
        };
        return new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new global::Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse(pathData),
                    Width = 20,
                    Height = 20,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Stroke = new SolidColorBrush(Color.Parse("#F2F2F2")),
                    StrokeThickness = 1.6,
                    StrokeJoin = PenLineJoin.Round,
                    StrokeLineCap = PenLineCap.Round
                },
                new TextBlock
                {
                    Text = SectionDisplayLabel(section),
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.Parse("#F2F2F2")),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        };
    }

    private static Button BuildConsoleTopIconButton(string pathData, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Classes = { "top-icon" },
            Width = 42,
            Height = 42,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(2.5),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = ConsoleThemeHelper.MakeNormalizedIcon(pathData, 20, new SolidColorBrush(Color.Parse("#EAEAEA")), 1.7)
        };
        ToolTip.SetTip(btn, tooltip);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Border BuildPs5UtilityTile(string label, string iconPath, string? badgeText, Action onClick)
    {
        var grid = new Grid();
        grid.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8,
            Children =
            {
                new global::Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse(iconPath),
                    Width = 30,
                    Height = 30,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Stroke = new SolidColorBrush(Color.Parse("#E6E6E6")),
                    StrokeThickness = 1.6,
                    StrokeJoin = PenLineJoin.Round,
                    StrokeLineCap = PenLineCap.Round
                },
                new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.Parse("#E6E6E6")),
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        });
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            grid.Children.Add(new Border
            {
                MinWidth = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(6, 0),
                Background = new SolidColorBrush(Color.Parse("#2EA043")),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 8, 8, 0),
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = new SolidColorBrush(Color.Parse("#FFFFFF")),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        var tile = new Border
        {
            Width = 114,
            Height = 114,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(200, 20, 20, 24)),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = grid
        };
        tile.PointerEntered += (_, _) => _uiSounds.Play(UiSound.Navigate);
        tile.PointerPressed += (_, _) => { _uiSounds.Play(UiSound.Confirm); onClick(); };
        return tile;
    }

    private void UpdateGlyphBar()
    {
        _glyphFooterHost.Children.Clear();
        var fam = _glyphs.Family;
        void AddHint(ConsoleGlyphButton btn, string label, Action onClick)
        {
            var hint = ConsoleGamepadGlyphs.CreateHintItem(fam, btn, label);
            var wrap = new Border { Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Child = hint };
            wrap.PointerPressed += (_, _) => onClick();
            _glyphFooterHost.Children.Add(wrap);
        }

        AddHint(ConsoleGlyphButton.Confirm, "Accept", () => HandleGamepad(GamepadNavigationAction.Play));
        AddHint(ConsoleGlyphButton.Back, "Back", () => HandleGamepad(GamepadNavigationAction.Back));
        var pairWrap = new Border
        {
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = ConsoleGamepadGlyphs.CreateHintPair(fam, ConsoleGlyphButton.PrevTab, ConsoleGlyphButton.NextTab, "Sections")
        };
        pairWrap.PointerPressed += (_, _) => StepTopNavTab(1);
        _glyphFooterHost.Children.Add(pairWrap);
        AddHint(ConsoleGlyphButton.Search, "Search", OpenGlobalSearch);
        AddHint(ConsoleGlyphButton.Menu, "Menu", OpenConsoleQuickMenu);
        if (_homeTrailerPlaying && ActiveSection == ConsoleSection.Home)
            AddHint(ConsoleGlyphButton.RightStick, _homeTrailerMuted ? "Unmute (M)" : "Mute (M)", ToggleHomeTrailerAudio);
    }

    private void ShowConsoleNotice(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            _noticeText.IsVisible = false;
            return;
        }
        _noticeText.Text = message;
        _noticeText.IsVisible = true;
    }

    private void UpdateHeaderClockAndStatus()
    {
        _headerClockText.Text = DateTime.Now.ToString("HH:mm");
        _headerStatusPill.Text = "";
        _headerStatusPill.IsVisible = false;
    }

    private void OpenGlobalSearch()
    {
        ClearTopHeaderFocus();
        _uiSounds.Play(UiSound.OpenPanel);
        var friends = _coreServices?.Friends.Friends.ToArray() ?? [];
        var quickActions = new (string Id, string Title, string Subtitle)[]
        {
            ("sync", "Sync All Connected Libraries", "Run CoreSyncCoordinator across connected stores"),
            ("surprise", "Surprise Me", "Spin the wheel across your games with HLTB filters"),
            ("friends", "Friends", "View online and in-game friends across platforms"),
            ("stores", "Stores", "Browse Steam, Epic, GOG, Xbox, PlayStation & more"),
            ("browser", "Browser", "Open the integrated multi-tab Console browser"),
            ("emulation", "Emulation", "Browse retro consoles, ROMs & RetroAchievements"),
            ("quick-music", "Quick Music", "Control ambient music, local tracks & soundtracks"),
            ("quick-menu", "Quick Menu", "Device, Sound, Music, Profile & Power rail"),
            ("settings", "Settings", "Accessibility, Display, Personalization, Audio & CEF"),
            ("idle", "Idle Slideshow", "Launch ambient Ken Burns gallery & clock"),
            ("desktop", "Return to Desktop", "Exit Console Mode and restore Desktop Library")
        };
        _globalSearch.Open(_games, friends, _consoleTrophies, _trackedOffers, _cachedOffers, quickActions);
    }

    private void OnGlobalSearchResultActivated(ConsoleSearchResultItem item)
    {
        switch (item.Kind)
        {
            case ConsoleSearchResultKind.Game:
            case ConsoleSearchResultKind.EmulatedRom:
                if (item.Payload is Game g) OpenGamePage(g);
                break;
            case ConsoleSearchResultKind.Friend:
                OpenHomeUtilitySubPage(HomeUtilityKind.Friends);
                break;
            case ConsoleSearchResultKind.Achievement:
                if (item.Payload is ConsoleTrophyEntry trophy && _games.FirstOrDefault(x => x.Id == trophy.GameId) is { } tg)
                    OpenGameAchievementsPage(tg);
                else
                    NavigateToSection((int)ConsoleSection.Trophies);
                break;
            case ConsoleSearchResultKind.Offer:
                if (item.Payload is GameOffer offer)
                    OpenOfferDetailInConsole(offer);
                else if (item.Payload is OfferTrackedProduct tracked && !string.IsNullOrWhiteSpace(tracked.Presentation?.Url))
                    OpenUrlInEmbeddedBrowser(tracked.Presentation.Url);
                else
                    NavigateToSection((int)ConsoleSection.Offers);
                break;
            case ConsoleSearchResultKind.QuickAction:
                switch (item.Payload as string)
                {
                    case "sync": _ = TriggerSyncAllAsync(); break;
                    case "surprise": OpenHomeUtilitySubPage(HomeUtilityKind.Surprise); break;
                    case "friends": OpenHomeUtilitySubPage(HomeUtilityKind.Friends); break;
                    case "stores": NavigateToSection((int)ConsoleSection.Stores); break;
                    case "browser": NavigateToSection((int)ConsoleSection.Browser); break;
                    case "quick-music": OpenQuickMusic(); break;
                    case "quick-menu": OpenConsoleQuickMenu(); break;
                    case "settings": NavigateToSection((int)ConsoleSection.Settings); break;
                    case "idle": TriggerIdleScreen(); break;
                    case "desktop": RequestExitToDesktop(); break;
                }
                break;
        }
    }

    private void OpenVirtualKeyboardForWebView(LinuxWebViewControl webView, string prompt = "Type text for browser")
    {
        _virtualKeyboardCustomSubmit = text =>
        {
            if (!string.IsNullOrEmpty(text))
                webView.InjectText(text);
        };
        _virtualKeyboard.Open("", prompt, extended: true);
    }

    private void ShowImageLightbox(string caption, string source)
    {
        _lightboxVideo.SetSource(null);
        _lightboxVideo.IsVisible = false;
        _lightboxPlayPauseBtn.IsVisible = false;
        _lightboxCaption.Text = caption;
        UpdateLightboxGalleryChrome();
        _lightboxImage.IsVisible = true;
        _lightboxOverlay.IsVisible = true;
        _uiSounds.Play(UiSound.OpenPanel);

        _ = LoadLightboxImageAsync(source);
    }

    private void UpdateLightboxGalleryChrome()
    {
        var hasMulti = _lightboxGallery.Count > 1;
        _lightboxPrevBtn.IsVisible = hasMulti;
        _lightboxNextBtn.IsVisible = hasMulti;
        _lightboxCounter.Text = hasMulti ? $"{_lightboxGalleryIndex + 1} / {_lightboxGallery.Count}" : "";
    }

    private static string ResolveTrophyGrade(GameAchievement achievement)
    {
        if (string.Equals(achievement.Provider, "Epic", StringComparison.OrdinalIgnoreCase))
        {
            var official = achievement.Tier?.Trim().ToLowerInvariant();
            if (official is "gold" or "silver" or "bronze" or "platinum")
                return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(official);
        }
        return achievement.RarityPercent switch
        {
            >= 0 and < 5 => "Gold",
            >= 5 and < 25 => "Silver",
            >= 25 and <= 100 => "Bronze",
            _ => ""
        };
    }

    private static IBrush ResolveTrophyBrush(string grade) => grade switch
    {
        "Gold" => new SolidColorBrush(Color.Parse("#E8C46A")),
        "Silver" => new SolidColorBrush(Color.Parse("#C0C4CC")),
        "Bronze" => new SolidColorBrush(Color.Parse("#D79A70")),
        "Platinum" => new SolidColorBrush(Color.Parse("#C8D9FF")),
        _ => ConsoleThemeHelper.MutedBrush
    };

    private static string ResolveTrophyGradeLabel(string grade) => grade switch
    {
        "Gold" => LocalizationService.Translate("Oro"),
        "Silver" => LocalizationService.Translate("Plata"),
        "Bronze" => LocalizationService.Translate("Bronce"),
        "Platinum" => LocalizationService.Translate("Platino"),
        _ => ""
    };

    private static string FormatTrophyGradeSummary(GameAchievement achievement)
    {
        var grade = ResolveTrophyGrade(achievement);
        var label = grade.Length > 0 ? ResolveTrophyGradeLabel(grade) : "";
        var rarity = achievement.RarityPercent is >= 0 and <= 100
            ? $"{achievement.RarityPercent.Value:0.#}%"
            : "";
        return label.Length > 0 && rarity.Length > 0 ? $"{label} · {rarity}"
            : label.Length > 0 ? label
            : rarity;
    }

    private void ShowRareTrophyOverlay(ConsoleTrophyEntry entry)
    {
        var game = _games.FirstOrDefault(g => g.Id == entry.GameId);
        ShowAchievementDetailOverlay(game?.Title ?? "Game", entry.Achievement, game?.PrimaryStoreLabel);
    }

    private void ShowAchievementDetailOverlay(string gameTitle, GameAchievement ach, string? fallbackStore = null)
    {
        _rareTrophyHost.Children.Clear();
        var provider = !string.IsNullOrWhiteSpace(ach.Provider) ? ach.Provider : (fallbackStore ?? "");
        var grade = ResolveTrophyGrade(ach);
        var gradeBrush = ResolveTrophyBrush(grade);

        var fallbackTrophy = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 54, gradeBrush, 1.6);
        var img = new Image { Stretch = Stretch.Uniform, Opacity = ach.IsUnlocked ? 1.0 : 0.6 };
        var iconSources = BuildAchievementIconSources(ach.IconUrl);
        if (iconSources.Length > 0)
            AvaloniaArtworkCache.LoadIntoImage(img, iconSources, 256, ok => { if (ok) fallbackTrophy.IsVisible = false; }, _lifetime.Token);

        var artBox = new Grid
        {
            Width = 112,
            Height = 112,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
            Children = { fallbackTrophy, img }
        };

        _rareTrophyHost.Children.Add(artBox);
        _rareTrophyHost.Children.Add(new TextBlock
        {
            Text = ach.Name,
            FontSize = 28,
            FontWeight = FontWeight.Normal,
            Foreground = Brushes.White,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        _rareTrophyHost.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(provider) ? gameTitle : $"{gameTitle} · {provider}",
            FontSize = 16,
            Foreground = ConsoleThemeHelper.MutedBrush,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(ach.Description))
        {
            _rareTrophyHost.Children.Add(new TextBlock
            {
                Text = ach.Description,
                FontSize = 18.5,
                Foreground = new SolidColorBrush(Color.Parse("#EFEFF4")),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 2)
            });
        }

        var rarity = ach.RarityPercent is >= 0 and <= 100
            ? $"{ach.RarityPercent.Value:0.#}%"
            : "";
        if (grade.Length > 0 || rarity.Length > 0)
        {
            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            if (grade.Length > 0)
                metaRow.Children.Add(ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 20, gradeBrush, 1.6));
            if (rarity.Length > 0)
            {
                metaRow.Children.Add(new TextBlock
                {
                    Text = rarity,
                    FontSize = 17,
                    Foreground = new SolidColorBrush(Color.Parse("#EFEFF4")),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            _rareTrophyHost.Children.Add(metaRow);
        }

        string statusLine;
        if (ach.IsUnlocked && ach.UnlockedAtUtc is { } date)
            statusLine = $"{LocalizationService.Translate("Conseguido")} {date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}";
        else if (ach.IsUnlocked)
            statusLine = LocalizationService.Translate("Conseguido");
        else if (ach.ProgressValue is { } current && ach.ProgressTarget is > 0)
            statusLine = $"{LocalizationService.Translate("Bloqueado")} · {current:N0} / {ach.ProgressTarget.Value:N0}";
        else
            statusLine = LocalizationService.Translate("Bloqueado");

        _rareTrophyHost.Children.Add(new TextBlock
        {
            Text = statusLine,
            FontSize = 16,
            Foreground = ConsoleThemeHelper.MutedBrush,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        });

        _rareTrophyOverlay.IsVisible = true;
        _uiSounds.Play(UiSound.Confirm);
    }

    private static Dictionary<long, (int Unlocked, int Total, double Percent)> BuildGameAchievementSummaries(
        IReadOnlyList<Game> games,
        IReadOnlyDictionary<long, (int Unlocked, int Total, double Percent)> copySummaries)
    {
        var result = new Dictionary<long, (int Unlocked, int Total, double Percent)>();
        foreach (var game in games)
        {
            (int Unlocked, int Total, double Percent)? best = null;
            foreach (var copy in game.SourceCopies)
            {
                if (copy.IsRetired || copy.Id <= 0) continue;
                if (!copySummaries.TryGetValue(copy.Id, out var summary) || summary.Total <= 0) continue;
                var pct = Math.Clamp(summary.Percent >= 0 ? summary.Percent : 100d * summary.Unlocked / summary.Total, 0d, 100d);
                var normalized = (summary.Unlocked, summary.Total, Percent: pct);
                if (best is null
                    || normalized.Percent > best.Value.Percent
                    || (Math.Abs(normalized.Percent - best.Value.Percent) < 0.001 && normalized.Total > best.Value.Total)
                    || (normalized.Total == best.Value.Total && normalized.Unlocked > best.Value.Unlocked))
                {
                    best = normalized;
                }
            }
            if (best is { Total: > 0 } chosen)
                result[game.Id] = chosen;
        }
        return result;
    }

    private static GameCopy? ResolveAchievementCopy(Game game)
    {
        return game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Id > 0 && CoreAchievementProviders.SupportsStoreAchievements(c.Store))
            ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Id > 0 && string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase))
            ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Id > 0);
    }

    private string[] BuildAchievementIconSources(string? iconUrl)
    {
        if (string.IsNullOrWhiteSpace(iconUrl)) return [];
        var cached = _coreServices?.AchievementIcons.GetCachedPath(iconUrl);
        // Avoid synchronous File.Exists() on the UI thread; AvaloniaArtworkCache skips missing local files off-thread.
        return !string.IsNullOrWhiteSpace(cached)
            ? [cached, iconUrl]
            : [iconUrl];
    }

    private async Task LoadLightboxImageAsync(string source)
    {
        try { _lightboxLoadCts?.Cancel(); _lightboxLoadCts?.Dispose(); } catch { }
        _lightboxLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _lightboxLoadCts.Token;

        try
        {
            if (AvaloniaArtworkCache.TryGetCachedBitmap([source], 1920, out var warm) && warm is not null)
            {
                _lightboxImage.Source = warm;
            }
            else
            {
                var decoded = await AvaloniaArtworkCache.LoadBitmapAsync([source], 1920, ct, ArtworkLoadPriority.High).ConfigureAwait(false);
                if (decoded is not null && !_closed && !ct.IsCancellationRequested && _lightboxOverlay.IsVisible)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closed && !ct.IsCancellationRequested && _lightboxOverlay.IsVisible)
                            _lightboxImage.Source = decoded;
                    });
                }
            }

            // Prefetch adjacent gallery items at low priority so stepping left/right is instantaneous.
            if (_lightboxGallery.Count > 1 && _lightboxGalleryIndex >= 0 && !ct.IsCancellationRequested)
            {
                var nextIdx = (_lightboxGalleryIndex + 1) % _lightboxGallery.Count;
                var prevIdx = (_lightboxGalleryIndex - 1 + _lightboxGallery.Count) % _lightboxGallery.Count;
                var neighbors = new List<(IReadOnlyList<string>, int, bool)>(2)
                {
                    ([_lightboxGallery[nextIdx].Source], 1920, false)
                };
                if (prevIdx != nextIdx)
                    neighbors.Add(([_lightboxGallery[prevIdx].Source], 1920, false));
                _ = AvaloniaArtworkCache.PreloadBatchAsync(neighbors, allowNetwork: !AvaloniaArtworkCache.LocalOnly, ct, ArtworkLoadPriority.Low);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void ShowVideoLightbox(string caption, string source)
    {
        _lightboxImage.IsVisible = false;
        _lightboxImage.Source = null;
        _lightboxCaption.Text = caption;
        _lightboxVideo.IsVisible = true;
        _lightboxPlayPauseBtn.IsVisible = true;
        _lightboxVideo.SetSource(source);
        _lightboxOverlay.IsVisible = true;
        _uiSounds.Play(UiSound.OpenPanel);
        ApplyConsoleMusic();
    }

    private void CloseLightbox()
    {
        if (!_lightboxOverlay.IsVisible) return;
        try { _lightboxLoadCts?.Cancel(); _lightboxLoadCts?.Dispose(); } catch { }
        _lightboxLoadCts = null;
        _lightboxVideo.SetSource(null);
        _lightboxVideo.IsVisible = false;
        _lightboxImage.Source = null;
        _lightboxImage.IsVisible = false;
        _lightboxOverlay.IsVisible = false;
        ApplyConsoleMusic();
    }

    private async Task LoadNewsHeadlinesAsync()
    {
        if (_newsLoadStarted || _closed) return;
        _newsLoadStarted = true;
        try
        {
            var ct = _lifetime.Token;
            var saved = await _store.GetPreferenceAsync(NewsFeedCatalog.PreferenceKey, ct);
            var feeds = saved is null
                ? NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode)
                : NewsFeedService.ParseFeedUrls(saved);
            using var reader = new NewsFeedService();
            var articles = await reader.RefreshAsync(feeds, ct);
            if (_closed) return;
            _cachedNews = articles;
            if (IsConsoleLoading || ActiveSection != ConsoleSection.Home) return;
            if (_activeHomeSubPage == HomeUtilityKind.News) RenderActiveSection();
            else if (_activeHomeSubPage is null && _homeUtilityPreviewKind == HomeUtilityKind.News)
                BuildHomeUtilityPreviewPanel(HomeUtilityKind.News);
        }
        catch { }
    }

    private DispatcherTimer? _friendsChangeDebounce;
    private string? _lastConsoleFriendsSignature;

    private void OnFriendsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _friendsChangeDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _friendsChangeDebounce.Stop();
            _friendsChangeDebounce.Tick -= OnConsoleFriendsDebounceTick;
            _friendsChangeDebounce.Tick += OnConsoleFriendsDebounceTick;
            _friendsChangeDebounce.Start();
        });
    }

    private void OnConsoleFriendsDebounceTick(object? sender, EventArgs e)
    {
        _friendsChangeDebounce?.Stop();
        if (_closed) return;
        var friends = _coreServices?.Friends.Friends.ToArray() ?? [];
        if (friends.Length == 0 && _coreServices?.Friends.IsRefreshing == true && _lastConsoleFriendsSignature is not null)
            return;
        var sb = new System.Text.StringBuilder(friends.Length * 40 + 16);
        sb.Append(friends.Length);
        foreach (var f in friends)
        {
            sb.Append(';').Append(f.PersonId).Append('|').Append(f.Name).Append('|')
              .Append((int)f.Availability).Append('|').Append(f.GameTitle ?? "").Append('|')
              .Append(f.AvatarPath ?? "");
        }
        var sig = sb.ToString();
        if (string.Equals(sig, _lastConsoleFriendsSignature, StringComparison.Ordinal))
            return;
        _lastConsoleFriendsSignature = sig;

        UpdateHeaderClockAndStatus();
        UpdateFriendsTileBadge();
        if (_idleScreen.IsVisible) _idleScreen.UpdateStatusPill(BuildIdleStatusPillText());
        if (ActiveSection == ConsoleSection.Home && _activeHomeSubPage is null && _homeRailBuilt && _homeRailIndex < _homeRailEntries.Count
            && _homeRailEntries[_homeRailIndex].UtilityKind == HomeUtilityKind.Friends)
        {
            BuildHomeUtilityPreviewPanel(HomeUtilityKind.Friends);
        }
        else if (ActiveSection == ConsoleSection.Offers && _offersSubTab == 2)
        {
            RenderActiveSection();
        }
    }

    private void OnOffersCatalogUpdated(LaunchLess.Desktop.Services.Offers.OfferFeedSnapshot feed)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _cachedOffers = feed.Offers;
            if (ActiveSection == ConsoleSection.Offers && _offersSubTab == 0)
                RenderActiveSection();
        });
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            InvalidateHomeView();
            RenderActiveSection();
        });
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsConsoleLoading && e.Key == Key.Escape)
        {
            RequestExitToDesktop();
            e.Handled = true;
            return;
        }
        if (IsConsoleLoading) return;
        NoteUserActivity();
        if (_entryBanner.IsVisible) { DismissEntryAnimation(); e.Handled = true; return; }
        if (_idleScreen.IsVisible)
        {
            var slideGame = _idleScreen.Current?.Source;
            _idleScreen.Dismiss();
            e.Handled = true;
            if (slideGame is not null)
            {
                if (e.Key == Key.Enter) OpenGamePage(slideGame);
                else if (e.Key == Key.Space) InvokePlayGame(slideGame);
            }
            return;
        }
        if (_consoleQuickMenuOverlay is { IsVisible: true })
        {
            switch (e.Key)
            {
                case Key.Escape or Key.F6 or Key.F10: CloseConsoleQuickMenu(); e.Handled = true; return;
                case Key.Up: HandleConsoleQuickMenuGamepad(GamepadNavigationAction.Up); e.Handled = true; return;
                case Key.Down: HandleConsoleQuickMenuGamepad(GamepadNavigationAction.Down); e.Handled = true; return;
                case Key.Enter: HandleConsoleQuickMenuGamepad(GamepadNavigationAction.Play); e.Handled = true; return;
            }
            return;
        }
        if (_libraryFiltersOverlay is { IsVisible: true })
        {
            switch (e.Key)
            {
                case Key.Escape: CloseConsoleLibraryFiltersModal(); e.Handled = true; return;
                case Key.Up: HandleLibraryFiltersModalInput(GamepadNavigationAction.Up); e.Handled = true; return;
                case Key.Down: HandleLibraryFiltersModalInput(GamepadNavigationAction.Down); e.Handled = true; return;
                case Key.Enter: HandleLibraryFiltersModalInput(GamepadNavigationAction.Play); e.Handled = true; return;
            }
            return;
        }
        if (_rareTrophyOverlay.IsVisible)
        {
            if (e.Key is Key.Escape or Key.Enter) { _rareTrophyOverlay.IsVisible = false; e.Handled = true; }
            return;
        }
        if (_lightboxOverlay.IsVisible)
        {
            if (e.Key is Key.Escape or Key.Back) { CloseLightbox(); e.Handled = true; }
            else if (e.Key == Key.Left) { StepLightboxGallery(-1); e.Handled = true; }
            else if (e.Key == Key.Right) { StepLightboxGallery(1); e.Handled = true; }
            else if (e.Key == Key.Space) { if (_lightboxVideo.IsVisible) _lightboxVideo.TogglePause(); else CloseLightbox(); e.Handled = true; }
            else if (e.Key == Key.Enter && !_lightboxVideo.IsVisible) { CloseLightbox(); e.Handled = true; }
            return;
        }
        if (_globalSearch.IsVisible)
        {
            if (_globalSearch.HandleKeyDown(e)) e.Handled = true;
            return;
        }
        if (_quickMusicOverlay.IsVisible)
        {
            if (_quickMusicOverlay.HandleKeyDown(e)) e.Handled = true;
            return;
        }
        if (_browserOsk.IsVisible)
        {
            if (_browserOsk.HandleKeyDown(e)) return;
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                var dir = e.Key switch
                {
                    Key.Left => GamepadNavigationAction.Left,
                    Key.Right => GamepadNavigationAction.Right,
                    Key.Up => GamepadNavigationAction.Up,
                    _ => GamepadNavigationAction.Down
                };
                _browserOsk.HandleGamepad(dir);
                e.Handled = true;
                return;
            }
            // Allow physical typing into focused address bar or webView while OSK is open
            if (FocusManager?.GetFocusedElement() is TextBox or LinuxWebViewControl)
                return;
            if (e.Key == Key.Enter)
            {
                _browserOsk.HandleGamepad(GamepadNavigationAction.Play);
                e.Handled = true;
                return;
            }
        }
        if (_virtualKeyboard.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                _virtualKeyboard.HandleGamepad(GamepadNavigationAction.Back);
                e.Handled = true;
            }
            return;
        }
        if (FocusManager?.GetFocusedElement() is TextBox or LinuxWebViewControl or ComboBox or Slider)
        {
            if (e.Key == Key.Escape)
            {
                CloseBrowserOsk();
                Focus();
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.F11:
                RequestExitToDesktop();
                e.Handled = true;
                break;
            case Key.OemQuestion: // '/' opens global search
                OpenGlobalSearch();
                e.Handled = true;
                break;
            case Key.M:
                if (_homeTrailerPlaying && ActiveSection == ConsoleSection.Home)
                    ToggleHomeTrailerAudio();
                else
                    OpenQuickMusic();
                e.Handled = true;
                break;
            case Key.Left: HandleGamepad(GamepadNavigationAction.Left); e.Handled = true; break;
            case Key.Right: HandleGamepad(GamepadNavigationAction.Right); e.Handled = true; break;
            case Key.Up: HandleGamepad(GamepadNavigationAction.Up); e.Handled = true; break;
            case Key.Down: HandleGamepad(GamepadNavigationAction.Down); e.Handled = true; break;
            case Key.Enter: HandleGamepad(GamepadNavigationAction.Play); e.Handled = true; break;
            case Key.Escape: HandleGamepad(GamepadNavigationAction.Back); e.Handled = true; break;
            case Key.F6 or Key.F10: HandleGamepad(GamepadNavigationAction.QuickMenu); e.Handled = true; break;
            case Key.Tab when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                HandleGamepad(GamepadNavigationAction.PrevTab);
                e.Handled = true;
                break;
            case Key.Tab:
                HandleGamepad(GamepadNavigationAction.NextTab);
                e.Handled = true;
                break;
        }
    }

    private void NoteUserActivity() => _lastInputAt = DateTimeOffset.UtcNow;

    private void CheckIdle()
    {
        if (!_idleScreen.IsVisible && !_launchScene.IsVisible && !_lightboxVideo.IsVisible
            && DateTimeOffset.UtcNow - _lastInputAt > TimeSpan.FromMinutes(5))
            TriggerIdleScreen();
    }

    private static string SectionDisplayLabel(ConsoleSection section) => section switch
    {
        ConsoleSection.Home => "Home",
        ConsoleSection.Library => Loc.T("UiLibrary", "Library"),
        ConsoleSection.GamePage => "Game",
        ConsoleSection.Trophies => "Trophies",
        ConsoleSection.Offers => Loc.T("UiOffers", "Offers"),
        ConsoleSection.Downloads => Loc.T("UiDownloads", "Downloads"),
        ConsoleSection.Connections => Loc.T("UiConnections", "Connections"),
        ConsoleSection.Captures => Loc.T("UiCaptures", "Captures"),
        ConsoleSection.Profile => Loc.T("UiProfiles", "Profile"),
        ConsoleSection.Settings => Loc.T("UiSettings", "Settings"),
        ConsoleSection.Stores => Loc.T("UiStores", "Stores"),
        ConsoleSection.Browser => Loc.T("UiBrowser", "Browser"),
        _ => section.ToString()
    };

    private static bool IsEmulatedGame(Game game) =>
        game.SourceCopies.Any(c => !c.IsRetired && string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase));

    private static bool IsGameInstalledLocally(Game game) =>
        game.SourceCopies.Any(c => !c.IsRetired && (c.IsInstalled
            || (!string.IsNullOrWhiteSpace(c.LaunchTarget) && Path.IsPathFullyQualified(c.LaunchTarget) && File.Exists(c.LaunchTarget))));

    private static string? ResolveCoverPath(Game game)
    {
        if (!string.IsNullOrWhiteSpace(game.CoverPath) && File.Exists(game.CoverPath)) return game.CoverPath;
        if (!string.IsNullOrWhiteSpace(game.MetadataCoverPath) && File.Exists(game.MetadataCoverPath)) return game.MetadataCoverPath;
        var art = game.ArtworkSource;
        return !string.IsNullOrWhiteSpace(art) && File.Exists(art) ? art : null;
    }

    private static string? ResolveHeroPath(Game game)
    {
        if (!string.IsNullOrWhiteSpace(game.MetadataBackgroundPath) && File.Exists(game.MetadataBackgroundPath)) return game.MetadataBackgroundPath;
        if (!string.IsNullOrWhiteSpace(game.PromotionalBackgroundPath) && File.Exists(game.PromotionalBackgroundPath)) return game.PromotionalBackgroundPath;
        var hero = game.HeroArtworkSource;
        return !string.IsNullOrWhiteSpace(hero) && File.Exists(hero) ? hero : null;
    }

    private static string ResolveStoreUrlForGame(Game game)
    {
        var steamId = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId;
        if (uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
            return $"https://store.steampowered.com/app/{appId}/";

        var store = game.SourceCopies.FirstOrDefault(c => !c.IsRetired)?.Store;
        return store switch
        {
            "Epic" => $"https://store.epicgames.com/browse?q={Uri.EscapeDataString(game.Title)}",
            "GOG" => $"https://www.gog.com/en/games?query={Uri.EscapeDataString(game.Title)}",
            "Itch" => $"https://itch.io/search?q={Uri.EscapeDataString(game.Title)}",
            "Xbox" => $"https://www.xbox.com/search?q={Uri.EscapeDataString(game.Title)}",
            _ => $"https://store.steampowered.com/search/?term={Uri.EscapeDataString(game.Title)}"
        };
    }

    private static (int Gold, int Silver, int Bronze) ClassifyTrophyGrades(IEnumerable<GameAchievement> achievements)
    {
        int gold = 0, silver = 0, bronze = 0;
        foreach (var a in achievements)
        {
            if (!a.IsUnlocked) continue;
            if (string.Equals(a.Tier, "Gold", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.Tier, "Platinum", StringComparison.OrdinalIgnoreCase)
                || a.RarityPercent is > 0 and < 10.0)
                gold++;
            else if (string.Equals(a.Tier, "Silver", StringComparison.OrdinalIgnoreCase)
                || a.RarityPercent is >= 10.0 and < 30.0)
                silver++;
            else
                bronze++;
        }
        return (gold, silver, bronze);
    }
}
