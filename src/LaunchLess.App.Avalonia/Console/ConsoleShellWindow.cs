using System.Collections.Concurrent;
using System.Globalization;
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
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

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
        Emulation = 10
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
        ConsoleSection.Emulation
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
    private readonly Border _lightboxOverlay;
    private readonly Image _lightboxImage;
    private readonly VideoSurface _lightboxVideo;
    private readonly TextBlock _lightboxCaption;
    private readonly Button _lightboxPlayPauseBtn;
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
    private IReadOnlyDictionary<long, (int Unlocked, int Total, double Percent)> _achievementSummaries = new Dictionary<long, (int Unlocked, int Total, double Percent)>();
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
    private Bitmap? _lightboxBitmap;
    private Action<string>? _virtualKeyboardCustomSubmit;
    private LinuxWebViewControl? _embeddedBrowserView;
    private LinuxWebViewControl? _steamChatView;

    public event Action<Game>? PlayGameRequested;
    public event Action<Game>? InstallGameRequested;
    public event Action<Game>? CloudSavesRequested;
    public event Action<Game>? GameOptionsRequested;
    public event Action? QuickMenuRequested;
    public event Action? ReturnToDesktopRequested;
    public event Action? OpenOffersRequested;
    public event Action? OpenDownloadsRequested;
    public event Action? OpenConnectionsRequested;
    public event Action? OpenCapturesRequested;
    public event Action? OpenSettingsRequested;
    public event Action<string>? SwitchProfileRequested;

    public ConsoleSection ActiveSection => Sections[_activeSectionIndex];
    public bool IsIdleActive => _idleScreen.IsVisible;
    public bool IsLaunchSceneActive => _launchScene.IsVisible;
    public ConsoleAccessibilitySettings Accessibility => _accessibility;
    public bool CanPresentInAppNotification =>
        !_closed
        && IsVisible
        && !_idleScreen.IsVisible
        && !_launchScene.IsVisible
        && !_globalSearch.IsVisible
        && !_virtualKeyboard.IsVisible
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
        Width = 1280;
        Height = 720;
        WindowState = WindowState.FullScreen;
        AvaloniaAppearanceService.ApplyToWindow(this, AvaloniaAppearanceService.Current);

        // Layer 0: Theme-reactive AvaloniaConsoleBackdrop + aligned video backdrop
        _consoleBackdrop = new AvaloniaConsoleBackdrop { IsHitTestVisible = false };
        _videoBackdrop = new VideoSurface { MuteAndLoop = true, IsVisible = false, IsHitTestVisible = false };
        _videoBackdropScrim = new Border { IsVisible = false, IsHitTestVisible = false };

        // Layer 1: Dynamic hero crossfade behind Home Carousel & Game Page
        _heroBackdropA = new Image { Stretch = Stretch.UniformToFill, Opacity = 0, IsHitTestVisible = false };
        _heroBackdropB = new Image { Stretch = Stretch.UniformToFill, Opacity = 0, IsHitTestVisible = false };
        _heroScrim = new Border
        {
            IsHitTestVisible = false,
            IsVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.75, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(205, 8, 8, 10), 0.0),
                    new GradientStop(Color.FromArgb(145, 8, 8, 10), 0.42),
                    new GradientStop(Color.FromArgb(95, 8, 8, 10), 0.72),
                    new GradientStop(Color.FromArgb(215, 8, 8, 10), 1.0)
                ]
            }
        };

        _trailerBackdrop = new VideoSurface { MuteAndLoop = true, IsVisible = false, IsHitTestVisible = false, Opacity = 0.25 };

        _tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        for (var i = 0; i < Sections.Length; i++)
        {
            var idx = i;
            var btn = new Button
            {
                Classes = { "nav" },
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 6),
                Opacity = i == 0 ? 1.0 : 0.58,
                Content = BuildConsoleNavTabContent(Sections[i])
            };
            btn.Click += (_, _) => NavigateToSection(idx);
            _tabButtons.Add(btn);
            _tabBar.Children.Add(btn);
        }

        _headerStatusPill = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.75,
            VerticalAlignment = VerticalAlignment.Center
        };
        _headerClockText = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeight.Normal,
            Foreground = new SolidColorBrush(Color.Parse("#F2F2F2")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Text = DateTime.Now.ToString("HH:mm")
        };

        var searchBtn = BuildConsoleTopIconButton("M11,6 A5,5 0 1 1 1,6 A5,5 0 1 1 11,6 M10,10 L15,15", "Global Search (/)", OpenGlobalSearch);
        var musicBtn = BuildConsoleTopIconButton("M8,17 V5 L20,2 V14 M8,8 L20,5 M8,17 C8,19 4,21 2,20 C0,18 5,15 8,17 M20,14 C20,16 16,18 14,17 C12,15 17,12 20,14", "QuickMusic (M)", OpenQuickMusic);
        var quickBtn = BuildConsoleTopIconButton("M3,6 H21 M3,12 H21 M3,18 H21", Loc.T("UiQuickMenu", "Quick Menu"), () => { _uiSounds.Play(UiSound.OpenPanel); QuickMenuRequested?.Invoke(); });
        var desktopBtn = BuildConsoleTopIconButton("M9,21 H5 C3.9,21 3,20.1 3,19 V5 C3,3.9 3.9,3 5,3 H9 M16,17 L21,12 L16,7 M21,12 H9", Loc.T("UiDesktop", "Exit to Desktop"), RequestExitToDesktop);

        var header = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(200, 8, 8, 10), 0.0),
                    new GradientStop(Color.FromArgb(0, 8, 8, 10), 1.0)
                ]
            },
            Padding = new Thickness(32, 14, 32, 8),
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
                    new StackPanel
                    {
                        [Grid.ColumnProperty] = 1,
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children = { _headerStatusPill, searchBtn, musicBtn, quickBtn, desktopBtn, _headerClockText }
                    }
                }
            }
        };

        _sectionHost = new ContentControl { Margin = new Thickness(32, 6, 32, 8) };
        _glyphFooterHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            VerticalAlignment = VerticalAlignment.Center
        };
        var footer = new Border
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(24, 10),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _glyphFooterHost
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

        // Integrated fullscreen Lightbox (for screenshots, trailers, and video clips)
        _lightboxImage = new Image { Stretch = Stretch.Uniform, IsVisible = false };
        _lightboxVideo = new VideoSurface { MuteAndLoop = false, IsVisible = false };
        _lightboxCaption = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _lightboxPlayPauseBtn = new Button { Content = "⏯ Play / Pause", IsVisible = false, Padding = new Thickness(12, 6) };
        _lightboxPlayPauseBtn.Click += (_, _) => _lightboxVideo.TogglePause();
        var closeLightboxBtn = new Button { Content = Loc.T("UiClose", "Close"), Classes = { "accent" }, Padding = new Thickness(14, 6) };
        closeLightboxBtn.Click += (_, _) => CloseLightbox();
        _lightboxOverlay = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(242, 8, 10, 16)),
            Padding = new Thickness(32),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                RowSpacing = 14,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            _lightboxCaption,
                            new Border { [Grid.ColumnProperty] = 1, Child = _lightboxPlayPauseBtn },
                            new Border { [Grid.ColumnProperty] = 2, Child = closeLightboxBtn }
                        }
                    },
                    new Grid
                    {
                        [Grid.RowProperty] = 1,
                        Children = { _lightboxImage, _lightboxVideo }
                    }
                }
            }
        };

        // ConsoleEntryAnimation banner
        _entryBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(240, 12, 15, 22)),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "LaunchLess Console", FontSize = 44, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = "Controller-first gaming shell", FontSize = 16, Opacity = 0.8, HorizontalAlignment = HorizontalAlignment.Center }
                }
            }
        };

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
        root.Children.Add(_heroScrim);
        root.Children.Add(_trailerBackdrop);
        root.Children.Add(shellGrid);
        root.Children.Add(_lightboxOverlay);
        root.Children.Add(_quickMusicOverlay);
        root.Children.Add(_globalSearch);
        root.Children.Add(_virtualKeyboard);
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
        Content = root;

        UpdateGlyphBar();
        KeyDown += OnShellKeyDown;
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

        await LoadShellPreferencesAndMediaAsync();
        await ReloadLibraryAsync();
        PlayConsoleEntryAnimation();
        NavigateToSection(0);
        _ = LoadNewsHeadlinesAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _lifetime.Cancel();
        _idleWatch.Stop();
        _gamepadTimer.Stop();
        _clockTimer.Stop();
        _heroCrossfadeTimer.Stop();

        if (_downloads is not null)
            _downloads.Changed -= OnDownloadsChanged;
        if (_coreServices?.Friends is { } friends)
            friends.Changed -= OnFriendsChanged;
        LocalizationService.LanguageChanged -= OnLanguageChanged;

        StopGamePageTrailer();
        CloseLightbox();
        DisposeEmbeddedWebViews();
        _localMusicPlayer.Dispose();
        _ambientMusic.Dispose();
        _gamepad?.Dispose();
        _gamepad = null;
        _uiSounds.Dispose();
        _heroBitmapA?.Dispose();
        _heroBitmapB?.Dispose();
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
        var paused = _musicPausedByMedia || _launchScene.IsVisible || _lightboxVideo.IsVisible || _localMusicPlayer.IsPlaying;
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
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        var step = 0;
        timer.Tick += (_, _) =>
        {
            step++;
            if (step < 10) return;
            _entryBanner.Opacity = Math.Max(0, 1.0 - (step - 10) * 0.14);
            if (_entryBanner.Opacity <= 0.01)
            {
                _entryBanner.IsVisible = false;
                timer.Stop();
            }
        };
        timer.Start();
    }

    public void ApplyAccessibility(ConsoleAccessibilitySettings settings)
    {
        _accessibility = settings;
        FontSize = Math.Round(15 * Math.Clamp(settings.TextScale, 0.85, 1.5), 1);
        Classes.Set("high-contrast", settings.HighContrast);
        Classes.Set("reduced-motion", settings.ReducedMotion);
        _idleScreen.ReducedMotion = settings.ReducedMotion;
    }

    private void PollGamepad(object? sender, EventArgs e)
    {
        if (!IsActive || _gamepad is null) return;
        if (_gamepad.ActiveGlyphFamily != _glyphs.Family)
            UpdateGlyphFamily(_gamepad.ActiveGlyphFamily);

        var (rx, ry) = _gamepad.ReadRightStick();
        if (Math.Abs(rx) > 0.01f || Math.Abs(ry) > 0.01f)
            MoveVirtualPointer(rx * 15, ry * 15);

        var action = _gamepad.Poll(_gamepadBaseline);
        _gamepadBaseline = false;
        if (action is { } input) HandleGamepad(input);
    }

    public async Task ReloadLibraryAsync()
    {
        var ct = _lifetime.Token;
        _games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct);

        try { _achievementSummaries = await _store.GetAchievementCardSummariesAsync(ct); }
        catch { _achievementSummaries = new Dictionary<long, (int Unlocked, int Total, double Percent)>(); }

        try { _consoleTrophies = await _store.GetConsoleTrophiesAsync(ct); }
        catch { _consoleTrophies = []; }

        try
        {
            var ids = _games.Select(g => g.Id).ToArray();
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

        try { _trackedOffers = await _store.GetTrackedOffersAsync(ct); }
        catch { _trackedOffers = []; }

        if (_coreServices?.OffersCache is { } offersCache)
        {
            try
            {
                var snapshots = await offersCache.GetSnapshotsAsync(ct);
                _cachedOffers = snapshots.SelectMany(s => s.Offers)
                    .DistinctBy(o => $"{o.Provider}|{o.OfferId}", StringComparer.OrdinalIgnoreCase)
                    .Take(80)
                    .ToArray();
            }
            catch { }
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
        UpdateHeaderClockAndStatus();
        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
    }

    private void ApplyHomeCategoryFilter()
    {
        IEnumerable<Game> seq = _homeCategory switch
        {
            "installed" => _games.Where(IsGameInstalledLocally),
            "favorites" => _games.Where(g => g.IsFavorite),
            "recent" => _games.Where(g => g.LastPlayedAtUtc.HasValue).OrderByDescending(g => g.LastPlayedAtUtc),
            "emulated" => _games.Where(IsEmulatedGame),
            _ => _games.OrderByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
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
        if (_libraryFavoritesOnly) seq = seq.Where(g => g.IsFavorite);
        if (!string.IsNullOrWhiteSpace(_librarySearchQuery))
            seq = seq.Where(g => g.Title.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)
                || g.Platform.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(g.Tags) && g.Tags.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase)));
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
        var slides = slidePaths ?? DiscoverIdleSlides();
        _idleScreen.Activate(slides, BuildIdleStatusPillText());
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
        if (_idleScreen.IsVisible)
        {
            _idleScreen.Dismiss();
            _uiSounds.Play(UiSound.Ready);
            return;
        }
        if (_lightboxOverlay.IsVisible)
        {
            if (action is GamepadNavigationAction.Back) CloseLightbox();
            else if (action is GamepadNavigationAction.Play && _lightboxVideo.IsVisible) _lightboxVideo.TogglePause();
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
        if (_virtualKeyboard.IsVisible)
        {
            _virtualKeyboard.HandleGamepad(action);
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
            if (action == GamepadNavigationAction.Search && _virtualPointer.FindWebViewUnderPointer(this) is { } webView)
            {
                OpenVirtualKeyboardForWebView(webView);
                return;
            }
        }

        switch (action)
        {
            case GamepadNavigationAction.NextTab:
                NavigateToSection((_activeSectionIndex + 1) % Sections.Length);
                break;
            case GamepadNavigationAction.PrevTab:
                NavigateToSection((_activeSectionIndex - 1 + Sections.Length) % Sections.Length);
                break;
            case GamepadNavigationAction.Left:
                MoveSelection(-1);
                break;
            case GamepadNavigationAction.Right:
                MoveSelection(1);
                break;
            case GamepadNavigationAction.Up:
                if (ActiveSection == ConsoleSection.Home) CycleHomeCategory(-1);
                else MoveSelection(-4);
                break;
            case GamepadNavigationAction.Down:
                if (ActiveSection == ConsoleSection.Home) CycleHomeCategory(1);
                else MoveSelection(4);
                break;
            case GamepadNavigationAction.PageUp:
                MoveSelection(-6);
                break;
            case GamepadNavigationAction.PageDown:
                MoveSelection(6);
                break;
            case GamepadNavigationAction.Play:
                _uiSounds.Play(UiSound.Confirm);
                if (ActiveSection is ConsoleSection.Home or ConsoleSection.Library or ConsoleSection.Emulation && _selectedGame is not null)
                    OpenGamePage(_selectedGame);
                else if (ActiveSection == ConsoleSection.GamePage && _selectedGame is { } game)
                    InvokePlayGame(game);
                break;
            case GamepadNavigationAction.Back:
                _uiSounds.Play(UiSound.Back);
                if (_virtualPointer.IsVisible) { _virtualPointer.Hide(); break; }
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
                _uiSounds.Play(UiSound.OpenPanel);
                QuickMenuRequested?.Invoke();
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
        _selectedGame = game;
        NavigateToSection((int)ConsoleSection.GamePage);
    }

    private void NavigateToSection(int index)
    {
        var previous = ActiveSection;
        _activeSectionIndex = Math.Clamp(index, 0, Sections.Length - 1);
        if (previous == ConsoleSection.GamePage && ActiveSection != ConsoleSection.GamePage)
            StopGamePageTrailer();

        _uiSounds.Play(UiSound.Section);
        for (var i = 0; i < _tabButtons.Count; i++)
            _tabButtons[i].Opacity = i == _activeSectionIndex ? 1.0 : 0.55;

        if (ActiveSection == ConsoleSection.Home) ApplyHomeCategoryFilter();
        else if (ActiveSection == ConsoleSection.Library) ApplyLibraryFilter();

        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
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
            ConsoleSection.Emulation => GetEmulatedGamesForSelectedSystem(),
            _ => _games
        };
        if (list.Count == 0) return;
        _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, list.Count - 1);
        _selectedGame = list[_selectedIndex];
        _uiSounds.Play(UiSound.Navigate);
        UpdateHeroBackdropForSelectedGame();
        RenderActiveSection();
    }

    private void RenderActiveSection()
    {
        _sectionHost.Content = ActiveSection switch
        {
            ConsoleSection.Home => BuildHomeView(),
            ConsoleSection.Library => BuildLibraryView(),
            ConsoleSection.GamePage => BuildGamePageView(),
            ConsoleSection.Trophies => BuildTrophiesView(),
            ConsoleSection.Offers => BuildOffersView(),
            ConsoleSection.Downloads => BuildDownloadsView(),
            ConsoleSection.Connections => BuildConnectionsView(),
            ConsoleSection.Captures => BuildCapturesView(),
            ConsoleSection.Profile => BuildProfileView(),
            ConsoleSection.Settings => BuildSettingsView(),
            ConsoleSection.Emulation => BuildEmulationView(),
            _ => BuildHomeView()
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
        var summary = $"{weekHours:0.1} h last 7 days · {_recent7DaySessions} session(s)\n{streak}";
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

    private Control BuildLibraryView()
    {
        var searchBtn = new Button
        {
            Content = string.IsNullOrEmpty(_librarySearchQuery) ? $"🔍 Search ({_glyphs.Search})" : $"🔍 Filter: \"{_librarySearchQuery}\"",
            Padding = new Thickness(14, 8)
        };
        searchBtn.Click += (_, _) => _virtualKeyboard.Open(_librarySearchQuery, "Filter Console library");
        var favBtn = new Button { Content = _libraryFavoritesOnly ? "★ Favorites only" : "All games", Padding = new Thickness(14, 8) };
        favBtn.Classes.Set("accent", _libraryFavoritesOnly);
        favBtn.Click += (_, _) => { _libraryFavoritesOnly = !_libraryFavoritesOnly; ApplyLibraryFilter(); RenderActiveSection(); };
        var clearBtn = new Button { Content = "Clear filter", IsVisible = !string.IsNullOrEmpty(_librarySearchQuery) || _libraryFavoritesOnly, Padding = new Thickness(14, 8) };
        clearBtn.Click += (_, _) => { _librarySearchQuery = ""; _libraryFavoritesOnly = false; ApplyLibraryFilter(); RenderActiveSection(); };

        var grid = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        for (var i = 0; i < _filteredGames.Count; i++)
            grid.Children.Add(BuildGameTile(_filteredGames[i], i == _selectedIndex, i));

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = $"Console Library ({_filteredGames.Count} / {_games.Count})", Classes = { "h1" } },
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 8, Children = { searchBtn, favBtn, clearBtn } },
                    grid
                }
            }
        };
    }

    private Border BuildGameTile(Game game, bool isFocused, int index)
    {
        var accent = AvaloniaAppearanceService.ParseColor(AvaloniaAppearanceService.Current.Brushes["AccentBrush"], "#7AA2F7");
        var card = new Border
        {
            Width = 178,
            Height = 256,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10),
            Background = new SolidColorBrush(isFocused ? Color.FromArgb(230, 30, 42, 66) : Color.FromArgb(195, 20, 24, 33)),
            BorderBrush = new SolidColorBrush(isFocused ? accent : Color.FromArgb(85, 80, 96, 128)),
            BorderThickness = new Thickness(isFocused ? 2.5 : 1),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        var stack = new StackPanel { Spacing = 7 };
        stack.Children.Add(CreateCoverControl(game, 156, 178));
        stack.Children.Add(new TextBlock { Text = game.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock { Text = $"{game.PrimaryStoreLabel} · {game.Platform}", Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis });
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

        var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
        if (candidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadIntoImage(img, candidates, 320, loaded =>
            {
                if (loaded) fallback.IsVisible = false;
            }, _lifetime.Token);
        }

        return new Border
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#1D1D1D")),
            Child = grid
        };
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
        var showHero = ActiveSection is ConsoleSection.Home or ConsoleSection.GamePage or ConsoleSection.Emulation;
        var game = showHero ? _selectedGame : null;
        var heroKey = game is not null ? $"game:{game.Id}" : null;
        if (string.Equals(_lastHeroSource, heroKey, StringComparison.Ordinal)) return;
        _lastHeroSource = heroKey;

        if (game is null)
        {
            _heroCrossfadeTimer.Stop();
            _heroBackdropA.Opacity = 0;
            _heroBackdropB.Opacity = 0;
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
            _heroBackdropB.Opacity = 0;
            _heroScrim.IsVisible = false;
            return;
        }

        var expectedKey = heroKey;
        _ = Task.Run(async () =>
        {
            var decoded = await AvaloniaArtworkCache.LoadBitmapAsync(candidates, 1440, _lifetime.Token).ConfigureAwait(false);
            if (_closed || decoded is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || !string.Equals(_lastHeroSource, expectedKey, StringComparison.Ordinal)) return;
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
                if (_accessibility.ReducedMotion)
                {
                    _heroFadeProgress = 1.0;
                    _heroBackdropA.Opacity = _heroShowingA ? 0.92 : 0;
                    _heroBackdropB.Opacity = _heroShowingA ? 0 : 0.92;
                }
                else
                {
                    _heroFadeProgress = 0.0;
                    _heroCrossfadeTimer.Start();
                }
            });
        }, _lifetime.Token);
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
            _heroCrossfadeTimer.Stop();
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
            ConsoleSection.Emulation => "M5,3 H19 L22,6 V21 H2 V6 Z M6,6 H18 V15 H6 Z M6,18 H18",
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
            Classes = { "nav" },
            Width = 38,
            Height = 38,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new global::Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(pathData),
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                Stroke = new SolidColorBrush(Color.Parse("#E6E6E6")),
                StrokeThickness = 1.7,
                StrokeJoin = PenLineJoin.Round,
                StrokeLineCap = PenLineCap.Round
            }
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
        _glyphFooterHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(fam, ConsoleGlyphButton.Confirm, "Select / Play"));
        _glyphFooterHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(fam, ConsoleGlyphButton.Back, "Back"));
        _glyphFooterHost.Children.Add(ConsoleGamepadGlyphs.CreateHintPair(fam, ConsoleGlyphButton.PrevTab, ConsoleGlyphButton.NextTab, "Sections"));
        _glyphFooterHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(fam, ConsoleGlyphButton.Search, "Global Search"));
        _glyphFooterHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(fam, ConsoleGlyphButton.Menu, "Quick Menu"));
        _glyphFooterHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(fam, ConsoleGlyphButton.RightStick, "Virtual Pointer"));
    }

    private void UpdateHeaderClockAndStatus()
    {
        _headerClockText.Text = DateTime.Now.ToString("HH:mm");
        var bits = new List<string>();
        if (_gamepad is { ConnectedControllerCount: > 0 } gp)
        {
            var bat = gp.BatteryPercentage();
            var label = gp.ConnectedControllerCount > 1
                ? $"🎮 ×{gp.ConnectedControllerCount} ({ConsoleGamepadGlyphs.FamilyDisplayName(_glyphs.Family)})"
                : $"🎮 {ConsoleGamepadGlyphs.FamilyDisplayName(_glyphs.Family)}";
            if (bat is not null) label += $" {bat}%";
            bits.Add(label);
        }
        if (_coreServices?.Friends is { OnlineCount: > 0 } friends)
            bits.Add($"👥 {friends.OnlineCount}");
        if (_activeDownloadSummary is { Length: > 0 } dl)
            bits.Add($"⬇ {dl}");
        _headerStatusPill.Text = string.Join("  ·  ", bits);
    }

    private void OpenGlobalSearch()
    {
        _uiSounds.Play(UiSound.OpenPanel);
        var friends = _coreServices?.Friends.Friends.ToArray() ?? [];
        var quickActions = new (string Id, string Title, string Subtitle)[]
        {
            ("sync", "Sync All Connected Libraries", "Run CoreSyncCoordinator across connected stores"),
            ("surprise", "Spin Surprise Wheel", "Pick a random game with cover art & HLTB length"),
            ("steam-chat", "Open Steam Chat (CEF)", "Embedded Chromium Steam Chat with Virtual Pointer"),
            ("browser", "Open Embedded Storefronts & Browser", "Browse Steam, Epic, GOG, Humble & more inside Console"),
            ("emulation", "Open Emulation Carousel", "Browse retro consoles, ROMs & RetroAchievements"),
            ("quick-music", "Open QuickMusic", "Control ambient music, local tracks & per-game soundtracks"),
            ("quick-menu", "Open Quick Menu", "Audio, Wi-Fi, Bluetooth, Brightness, Power"),
            ("settings", "Console Settings & Display Profiles", "Audio, backgrounds, themes, displays, CEF & language"),
            ("idle", "Start Idle Slideshow", "Launch ambient Ken Burns gallery & clock"),
            ("desktop", "Return to Desktop Mode", "Exit Console Mode and restore Desktop Library")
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
                OpenOffersSubTab(2);
                break;
            case ConsoleSearchResultKind.Achievement:
                if (item.Payload is ConsoleTrophyEntry trophy && _games.FirstOrDefault(x => x.Id == trophy.GameId) is { } tg)
                    OpenGamePage(tg);
                else
                    NavigateToSection((int)ConsoleSection.Trophies);
                break;
            case ConsoleSearchResultKind.Offer:
                if (item.Payload is GameOffer offer && !string.IsNullOrWhiteSpace(offer.Url))
                    OpenUrlInEmbeddedBrowser(offer.Url);
                else if (item.Payload is OfferTrackedProduct tracked && !string.IsNullOrWhiteSpace(tracked.Presentation?.Url))
                    OpenUrlInEmbeddedBrowser(tracked.Presentation.Url);
                else
                    NavigateToSection((int)ConsoleSection.Offers);
                break;
            case ConsoleSearchResultKind.QuickAction:
                switch (item.Payload as string)
                {
                    case "sync": _ = TriggerSyncAllAsync(); break;
                    case "surprise":
                        _surpriseWheelExpanded = true;
                        NavigateToSection((int)ConsoleSection.Home);
                        _surpriseWheel.StartSpin();
                        break;
                    case "steam-chat": OpenOffersSubTab(2); break;
                    case "browser": OpenOffersSubTab(1); break;
                    case "emulation": NavigateToSection((int)ConsoleSection.Emulation); break;
                    case "quick-music": OpenQuickMusic(); break;
                    case "quick-menu": QuickMenuRequested?.Invoke(); break;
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
        _lightboxImage.IsVisible = true;
        _lightboxOverlay.IsVisible = true;
        _uiSounds.Play(UiSound.OpenPanel);

        _ = LoadLightboxImageAsync(source);
    }

    private async Task LoadLightboxImageAsync(string source)
    {
        try
        {
            Bitmap? decoded = null;
            if (File.Exists(source))
            {
                await using var fs = File.OpenRead(source);
                decoded = await Task.Run(() => new Bitmap(fs));
            }
            else if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
            {
                var bytes = await _remoteMediaHttp.GetByteArrayAsync(uri, _lifetime.Token);
                using var ms = new MemoryStream(bytes);
                decoded = new Bitmap(ms);
            }
            if (decoded is not null && !_closed && _lightboxOverlay.IsVisible)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var old = _lightboxBitmap;
                    _lightboxBitmap = decoded;
                    _lightboxImage.Source = decoded;
                    old?.Dispose();
                });
            }
        }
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
        _lightboxVideo.SetSource(null);
        _lightboxVideo.IsVisible = false;
        _lightboxImage.Source = null;
        _lightboxImage.IsVisible = false;
        _lightboxBitmap?.Dispose();
        _lightboxBitmap = null;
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
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed && ActiveSection == ConsoleSection.Home)
                    RenderActiveSection();
            });
        }
        catch { }
    }

    private void OnFriendsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            UpdateHeaderClockAndStatus();
            if (_idleScreen.IsVisible) _idleScreen.UpdateStatusPill(BuildIdleStatusPillText());
            if (ActiveSection == ConsoleSection.Home) RenderActiveSection();
        });
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            for (var i = 0; i < _tabButtons.Count && i < Sections.Length; i++)
                _tabButtons[i].Content = BuildConsoleNavTabContent(Sections[i]);
            RenderActiveSection();
        });
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        NoteUserActivity();
        if (_idleScreen.IsVisible) { _idleScreen.Dismiss(); e.Handled = true; return; }
        if (_lightboxOverlay.IsVisible)
        {
            if (e.Key == Key.Escape) { CloseLightbox(); e.Handled = true; }
            else if (e.Key == Key.Space && _lightboxVideo.IsVisible) { _lightboxVideo.TogglePause(); e.Handled = true; }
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
        if (FocusManager?.GetFocusedElement() is TextBox or LinuxWebViewControl)
        {
            if (e.Key == Key.Escape)
            {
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
            case Key.M: // 'M' opens QuickMusic
                OpenQuickMusic();
                e.Handled = true;
                break;
            case Key.Left: HandleGamepad(GamepadNavigationAction.Left); e.Handled = true; break;
            case Key.Right: HandleGamepad(GamepadNavigationAction.Right); e.Handled = true; break;
            case Key.Up: HandleGamepad(GamepadNavigationAction.Up); e.Handled = true; break;
            case Key.Down: HandleGamepad(GamepadNavigationAction.Down); e.Handled = true; break;
            case Key.Enter: HandleGamepad(GamepadNavigationAction.Play); e.Handled = true; break;
            case Key.Escape: HandleGamepad(GamepadNavigationAction.Back); e.Handled = true; break;
            case Key.F6: HandleGamepad(GamepadNavigationAction.QuickMenu); e.Handled = true; break;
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
        ConsoleSection.Emulation => Loc.T("UiEmulation", "Emulation"),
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
