using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private enum HomeUtilityKind { Activity, Surprise, News, Friends }
    private enum HomeFocusZone { Rail, Actions, Achievements, Screenshots, UtilityCards }

    private sealed class HomeRailEntry
    {
        public HomeUtilityKind? UtilityKind { get; init; }
        public Game? Game { get; set; }
    }

    private sealed class HomeRailSlot
    {
        public required Border Card { get; init; }
        public required Border Dimmer { get; init; }
        public required ScaleTransform Scale { get; init; }
        public required TranslateTransform Shift { get; init; }
        public HomeUtilityKind? UtilityKind { get; init; }
        public int BoundIndex { get; set; } = -1;
        public Game? Game { get; set; }
        public Image? CoverImage { get; init; }
        public Control? CoverFallback { get; init; }
        public TextBlock? FallbackInitials { get; init; }
        public TextBlock? FallbackTitle { get; init; }
        public bool CoverLoadQueued { get; set; }
        public double CurrentScale { get; set; } = 1.0;
        public double TargetScale { get; set; } = 1.0;
        public double CurrentShiftX { get; set; }
        public double TargetShiftX { get; set; }
        public double CurrentDim { get; set; }
        public double TargetDim { get; set; }
    }

    private const int HomeRailSelectedSlot = 2;
    private const double HomeRailTileSize = 132.0;
    private const double HomeRailTileGap = 14.0;
    private const double HomeRailSelectedScale = 1.24;
    private const double HomeRailDimOpacity = 0.22;
    private const double HomeRailGlideOmega = 18.0;
    private const int HomeRailOverscanLeft = 5;
    private const int HomeRailOverscanRight = 8;
    private const int HomeRailMaxGameSlots = 32;
    // Windows parity: rest delay on a Home tile before transitioning hero, title, screenshots & trailer (ControllerWindow.HomeAndRender.cs)
    private const int HomePreviewDelayMilliseconds = 250;
    // Windows parity: Home screenshots are 10% larger than the 350x197 game page tiles (ControllerWindow.HomeScreenshots.cs)
    private const double HomeScreenshotWidth = 385.0;
    private const double HomeScreenshotHeight = 217.0;
    private static readonly TimeSpan HomeRailChainedWindow = TimeSpan.FromMilliseconds(260);
    private static readonly IBrush HomeTileBgBrush = new SolidColorBrush(Color.FromArgb(220, 20, 20, 24));
    private static readonly IBrush HomeUtilityTileBgBrush = new SolidColorBrush(Color.FromArgb(220, 22, 24, 30));
    private static readonly IBrush HomeCoverPlaceholderBrush = new SolidColorBrush(Color.Parse("#1D1D1D"));
    private static readonly IBrush HomeQuickMenuHighlightBrush = new SolidColorBrush(Color.FromArgb(64, 255, 255, 255));

    private readonly DispatcherTimer _homeAnimTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly List<HomeRailEntry> _homeRailEntries = [];
    private readonly List<HomeRailSlot> _homeUtilitySlots = [];
    private readonly Dictionary<int, HomeRailSlot> _activeHomeGameSlots = [];
    private readonly Stack<HomeRailSlot> _freeHomeGameSlots = [];
    private readonly List<HomeRailSlot> _allMaterializedRailSlots = [];
    private readonly ConsoleBackgroundPrefetcher _homePrefetcher = new();
    private readonly List<Border> _homeScreenshotBorders = [];
    private readonly List<(string Label, string Source, bool IsLocal)> _homeScreenshotEntries = [];
    private readonly List<Border> _homeUtilityCardBorders = [];
    private readonly List<Action> _homeUtilityCardActions = [];
    private readonly List<Button> _homeActionButtons = [];

    private Grid? _homeRootView;
    private ScrollViewer? _homeRailScroll;
    private Canvas? _homeRailCanvas;
    private double _homeRailLeftPad;
    private double _homeRailTopPad = 10.0;
    private int _homeRailMoveDirection = 1;
    private TranslateTransform _homeRailGlideTransform = new();
    private TranslateTransform _homeLowerShiftTransform = new();
    private Grid? _homeLowerStack;
    private StackPanel? _homeInfoHost;
    private ScrollViewer? _homeScreenshotsScroll;
    private StackPanel? _homeScreenshotsRow;
    private StackPanel? _homeUtilityPanel;
    private Button? _homeTrailerAudioButton;
    private TextBlock? _homeFriendsTileBadgeText;
    private Border? _homeFriendsTileBadge;

    private int _homeUtilityCount = 4;
    private int _homeRailIndex = 4;
    private HomeFocusZone _homeFocusZone = HomeFocusZone.Rail;
    private int _homeActionIndex;
    private int _homeScreenshotIndex;
    private int _homeUtilityCardIndex;
    private bool _homeStripHidden;
    private double _homeStripTargetY;
    private double _homeStripCurrentY;
    private double _homeRailCurrentOpacity = 1.0;
    private double _homeRailTargetOpacity = 1.0;
    private double _homeRailGlideX;
    private double _homeRailGlideVelocity;
    private long _homeRailLastMoveTicks;
    private long _homeAnimLastTick;
    private bool _homeRailBuilt;
    private long? _homePreviewGameId;
    private int _homePreviewRequest;
    private int _homeLogoGeneration;
    private Border? _homeAchievementCard;
    private Action? _homeAchievementOpenAction;
    private CancellationTokenSource? _homePreviewDelayCts;
    private CancellationTokenSource? _homeMediaCts;
    private CancellationTokenSource? _homeTrailerCts;
    private bool _homeTrailerPlaying;
    private bool _homeTrailerMuted = true;
    private double _homeInfoAnimProgress = 1.0;
    private TranslateTransform _homeInfoEntranceShift = new();

    internal int HomeRailEntryCount => _homeRailEntries.Count;
    internal int HomeRailMaterializedVisualCount => _homeRailCanvas?.Children.Count ?? 0;

    // Multi-image lightbox state
    private IReadOnlyList<(string Label, string Source, bool IsLocal)> _lightboxGallery = [];
    private int _lightboxGalleryIndex = -1;

    // In-Console Quick Menu drawer (matches Windows ControllerWindow.QuickMenu.cs floating icon rail)
    private Grid? _consoleQuickMenuOverlay;
    private Button? _consoleQuickMenuButton;
    private Border? _consoleQuickMenuRail;
    private UniformGrid? _consoleQuickMenuItemsHost;
    private readonly List<(Border HitArea, Border Ring, TextBlock Caption, Action Invoke)> _consoleQuickMenuItems = [];
    private int _consoleQuickMenuSelectedIndex;
    private readonly DispatcherTimer _quickMenuEntranceTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private long _quickMenuOpenedAt;

    private void InitializeHomeAnimationSystem()
    {
        _homeAnimTimer.Tick += OnHomeAnimationTick;
        _trailerBackdrop.FirstFrameRendered += () =>
        {
            if (_closed || ActiveSection != ConsoleSection.Home) return;
            _homeTrailerPlaying = true;
            _heroCrossfadeTimer.Stop();
            _heroBackdropA.Opacity = 0;
            _heroBackdropB.Opacity = 0;
            _trailerBackdrop.Opacity = 1.0;
            if (_homeTrailerAudioButton is not null)
                _homeTrailerAudioButton.IsVisible = true;
            UpdateGlyphBar();
        };
        _trailerBackdrop.PlaybackEnded += () =>
        {
            if (_closed) return;
            RestoreHeroBackdropAfterTrailer();
        };
    }

    private void RestoreHeroBackdropAfterTrailer()
    {
        _homeTrailerPlaying = false;
        _homeTrailerMuted = true;
        _trailerBackdrop.IsVisible = false;
        _trailerBackdrop.Opacity = 0;
        if (_homeTrailerAudioButton is not null)
            _homeTrailerAudioButton.IsVisible = false;
        if (_musicPausedByMedia)
        {
            _musicPausedByMedia = false;
            ApplyConsoleMusic();
        }
        if (ActiveSection == ConsoleSection.Home && _activeHomeSubPage is null && _homePreviewGameId is not null)
        {
            const double maxOpacity = 0.92;
            var showA = _heroShowingA && _heroBackdropA.Source is not null;
            var showB = !_heroShowingA && _heroBackdropB.Source is not null;
            _heroBackdropA.IsVisible = showA;
            _heroBackdropA.Opacity = showA ? maxOpacity : 0;
            _heroBackdropB.IsVisible = showB;
            _heroBackdropB.Opacity = showB ? maxOpacity : 0;
        }
        UpdateGlyphBar();
    }

    private void DisposeHomeAnimationSystem()
    {
        _homeAnimTimer.Stop();
        _homePrefetcher.Dispose();
        CancelHomePreviewDelay();
        CancelHomeMediaAndTrailer();
    }

    private void CancelHomePreviewDelay()
    {
        try { _homePreviewDelayCts?.Cancel(); } catch { }
        try { _homePreviewDelayCts?.Dispose(); } catch { }
        _homePreviewDelayCts = null;
    }

    private void CancelHomeMediaAndTrailer()
    {
        CancelHomePreviewDelay();
        _homePrefetcher.Cancel();
        try { _homeMediaCts?.Cancel(); } catch { }
        try { _homeMediaCts?.Dispose(); } catch { }
        _homeMediaCts = null;

        CancelHomeTrailer();
    }

    private void CancelHomeTrailer()
    {
        try { _homeTrailerCts?.Cancel(); } catch { }
        try { _homeTrailerCts?.Dispose(); } catch { }
        _homeTrailerCts = null;

        var wasPlaying = _homeTrailerPlaying;
        _homeTrailerPlaying = false;
        _homeTrailerMuted = true;
        _trailerBackdrop.SetSource(null);
        _trailerBackdrop.IsVisible = false;
        _trailerBackdrop.Opacity = 0;
        if (_homeTrailerAudioButton is not null)
            _homeTrailerAudioButton.IsVisible = false;
        if (_musicPausedByMedia)
        {
            _musicPausedByMedia = false;
            ApplyConsoleMusic();
        }
        if (wasPlaying && ActiveSection == ConsoleSection.Home && _activeHomeSubPage is null && _homePreviewGameId is not null)
        {
            const double maxOpacity = 0.92;
            var showA = _heroShowingA && _heroBackdropA.Source is not null;
            var showB = !_heroShowingA && _heroBackdropB.Source is not null;
            _heroBackdropA.IsVisible = showA;
            _heroBackdropA.Opacity = showA ? maxOpacity : 0;
            _heroBackdropB.IsVisible = showB;
            _heroBackdropB.Opacity = showB ? maxOpacity : 0;
        }
    }

    private void ToggleHomeTrailerAudio()
    {
        if (!_homeTrailerPlaying) return;
        _homeTrailerMuted = !_homeTrailerMuted;
        _trailerBackdrop.SetMuted(_homeTrailerMuted);
        _trailerBackdrop.SetVolume(_homeTrailerMuted ? 0 : 85);
        _musicPausedByMedia = !_homeTrailerMuted;
        ApplyConsoleMusic();
        UpdateHomeTrailerAudioButtonVisual();
        UpdateGlyphBar();
    }

    private void UpdateHomeTrailerAudioButtonVisual()
    {
        if (_homeTrailerAudioButton is null) return;
        _homeTrailerAudioButton.Content = ConsoleThemeHelper.MakeIcon(
            _homeTrailerMuted ? ConsoleThemeHelper.IconMute : ConsoleThemeHelper.IconSound,
            22,
            Brushes.White,
            1.8);
        ToolTip.SetTip(_homeTrailerAudioButton, _homeTrailerMuted ? "Unmute trailer (M)" : "Mute trailer (M)");
    }

    private void InvalidateHomeView()
    {
        _homeRailBuilt = false;
        _homePreviewGameId = null;
        _homeRootView = null;
        foreach (var slot in _allMaterializedRailSlots)
        {
            if (slot.CoverImage is not null)
            {
                AvaloniaArtworkCache.CancelImageLoad(slot.CoverImage);
                slot.CoverImage.Source = null;
            }
        }
        _homeRailEntries.Clear();
        _homeUtilitySlots.Clear();
        _activeHomeGameSlots.Clear();
        _freeHomeGameSlots.Clear();
        _allMaterializedRailSlots.Clear();
        _homeRailCanvas = null;
        CancelHomeMediaAndTrailer();
    }

    private Control BuildPersistentHomeView()
    {
        if (_homeRailBuilt && _homeRootView is not null)
        {
            UpdateFriendsTileBadge();
            SyncVirtualizedHomeRailSlots(instant: true);
            ApplyHomeSelectionVisuals(instant: true);
            return _homeRootView;
        }

        CancelHomeMediaAndTrailer();
        foreach (var slot in _allMaterializedRailSlots)
        {
            if (slot.CoverImage is not null)
            {
                AvaloniaArtworkCache.CancelImageLoad(slot.CoverImage);
                slot.CoverImage.Source = null;
            }
        }
        _homeRailEntries.Clear();
        _homeUtilitySlots.Clear();
        _activeHomeGameSlots.Clear();
        _freeHomeGameSlots.Clear();
        _allMaterializedRailSlots.Clear();
        _homeScreenshotBorders.Clear();
        _homeScreenshotEntries.Clear();
        _homeUtilityCardBorders.Clear();
        _homeUtilityCardActions.Clear();
        _homeUtilityPreviewKind = null;
        _homeActionButtons.Clear();

        _homeRailGlideTransform = new TranslateTransform();
        _homeLowerShiftTransform = new TranslateTransform();
        _homeInfoEntranceShift = new TranslateTransform();
        _homeRailGlideX = 0;
        _homeRailGlideVelocity = 0;
        _homeStripHidden = false;
        _homeStripCurrentY = 0;
        _homeStripTargetY = 0;
        _homeRailCurrentOpacity = 1.0;
        _homeRailTargetOpacity = 1.0;
        _homeFocusZone = HomeFocusZone.Rail;

        var expansion = HomeRailTileSize * (HomeRailSelectedScale - 1.0);
        _homeRailLeftPad = 12.0 + expansion * 0.5;
        _homeRailTopPad = 10.0;
        var rightPad = 48.0 + expansion;
        var bottomPad = 12.0 + expansion;

        // 4 Windows utility tiles at the left of the rail: Activity, Surprise me, News, Friends
        HomeUtilityKind[] utilityOrder = [HomeUtilityKind.Activity, HomeUtilityKind.Surprise, HomeUtilityKind.News, HomeUtilityKind.Friends];
        _homeUtilityCount = utilityOrder.Length;
        foreach (var kind in utilityOrder)
            _homeRailEntries.Add(new HomeRailEntry { UtilityKind = kind });

        // Lightweight data-only entries for all games in the Home carousel (visual slots are recycled on demand!)
        foreach (var game in _homeCarouselGames)
            _homeRailEntries.Add(new HomeRailEntry { Game = game });

        var stride = HomeRailTileSize + HomeRailTileGap;
        var totalEntries = _homeRailEntries.Count;
        var canvasWidth = totalEntries == 0
            ? _homeRailLeftPad + rightPad
            : _homeRailLeftPad + totalEntries * HomeRailTileSize + Math.Max(0, totalEntries - 1) * HomeRailTileGap + rightPad;
        var canvasHeight = _homeRailTopPad + HomeRailTileSize + bottomPad;

        _homeRailCanvas = new Canvas
        {
            Width = canvasWidth,
            Height = canvasHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            ClipToBounds = false,
            RenderTransform = _homeRailGlideTransform
        };

        for (var i = 0; i < utilityOrder.Length; i++)
        {
            var slot = CreateHomeUtilityRailSlot(utilityOrder[i], i);
            Canvas.SetLeft(slot.Card, _homeRailLeftPad + i * stride);
            Canvas.SetTop(slot.Card, _homeRailTopPad);
            _homeUtilitySlots.Add(slot);
            _allMaterializedRailSlots.Add(slot);
            _homeRailCanvas.Children.Add(slot.Card);
        }

        _homeRailScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _homeRailCanvas
        };
        _homeRailScroll.PointerWheelChanged += (_, e) =>
        {
            if (Math.Abs(e.Delta.Y) > 0.01)
            {
                MoveHomeRail(e.Delta.Y > 0 ? -1 : 1);
                e.Handled = true;
            }
        };
        _homeRailScroll.ScrollChanged += (_, _) =>
        {
            if (!_closed && _homeRailBuilt)
            {
                SyncVirtualizedHomeRailSlots(instant: true);
                QueueVisibleHomeCoverArtwork();
            }
        };

        _homeInfoHost = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(14, 0, 0, 22),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            RenderTransform = _homeInfoEntranceShift
        };

        _homeScreenshotsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(14, 0, 28, 0)
        };
        _homeScreenshotsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsVisible = false,
            Content = _homeScreenshotsRow
        };

        _homeTrailerAudioButton = new Button
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            Background = new SolidColorBrush(Color.FromArgb(140, 0, 0, 0)),
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -56, 18, 0),
            IsVisible = false,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        _homeTrailerAudioButton.Click += (_, _) => ToggleHomeTrailerAudio();
        UpdateHomeTrailerAudioButtonVisual();

        var screenshotsGrid = new Grid
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            ClipToBounds = false
        };
        screenshotsGrid.Children.Add(_homeScreenshotsScroll);
        screenshotsGrid.Children.Add(_homeTrailerAudioButton);

        _homeUtilityPanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false
        };

        _homeLowerStack = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RenderTransform = _homeLowerShiftTransform,
            ClipToBounds = false
        };
        Grid.SetRow(_homeInfoHost, 0);
        Grid.SetRow(screenshotsGrid, 1);
        Grid.SetRow(_homeUtilityPanel, 0);
        Grid.SetRowSpan(_homeUtilityPanel, 2);
        _homeLowerStack.Children.Add(_homeInfoHost);
        _homeLowerStack.Children.Add(screenshotsGrid);
        _homeLowerStack.Children.Add(_homeUtilityPanel);

        var viewport = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            ClipToBounds = false
        };
        _homeRootView = viewport;
        Grid.SetRow(_homeRailScroll, 0);
        Grid.SetRow(_homeLowerStack, 1);
        viewport.Children.Add(_homeRailScroll);
        viewport.Children.Add(_homeLowerStack);

        // Keep the bottom dissolve ONLY on the screenshots strip (never on the full viewport ancestor of the 60fps rail,
        // which would force a full-screen Skia SaveLayer on every frame on software/VM GPUs!).
        var bottomFade = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.72, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1.0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Colors.Black, 0),
                new GradientStop(Color.FromArgb(190, 0, 0, 0), 0.45),
                new GradientStop(Color.FromArgb(65, 0, 0, 0), 0.8),
                new GradientStop(Colors.Transparent, 1)
            ]
        };
        _homeScreenshotsScroll.OpacityMask = bottomFade;
        viewport.SizeChanged += (_, _) =>
        {
            UpdateHomeUtilityPreviewLayout();
            if (_homeRailBuilt)
            {
                SyncVirtualizedHomeRailSlots(instant: true);
                QueueVisibleHomeCoverArtwork();
            }
        };

        // Open on first game (or matching _selectedGame), just like Windows ResolveHomeInitialFocus!
        if (_homeCarouselGames.Count > 0)
        {
            var matchIdx = 0;
            if (_selectedGame is { } sg)
            {
                for (var i = 0; i < _homeCarouselGames.Count; i++)
                {
                    if (_homeCarouselGames[i].Id == sg.Id)
                    {
                        matchIdx = i;
                        break;
                    }
                }
            }
            _homeRailIndex = _homeUtilityCount + Math.Clamp(matchIdx, 0, _homeCarouselGames.Count - 1);
            _selectedIndex = _homeRailIndex - _homeUtilityCount;
            _selectedGame = _homeCarouselGames[_selectedIndex];
        }
        else
        {
            _homeRailIndex = Math.Min(_homeUtilityCount - 1, Math.Max(0, _homeRailEntries.Count - 1));
        }

        _homeRailBuilt = true;
        UpdateFriendsTileBadge();
        SyncVirtualizedHomeRailSlots(instant: true);
        ApplyHomeSelectionVisuals(instant: true);
        QueueVisibleHomeCoverArtwork();
        ScheduleHomeDirectionalPrefetch();
        RenderHomeDetailForCurrentRailItem();

        _homeRailScroll.AttachedToVisualTree += (_, _) =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                ScrollHomeRailToSelected(instant: true);
                SyncVirtualizedHomeRailSlots(instant: true);
                QueueVisibleHomeCoverArtwork();
            }, DispatcherPriority.Loaded);
        };

        return _homeRootView;
    }

    private HomeRailSlot CreateHomeUtilityRailSlot(HomeUtilityKind kind, int railIndex)
    {
        var (titleKey, pathData) = kind switch
        {
            HomeUtilityKind.Activity => ("HomeTileActivityTitle", HomeActivityGlyph),
            HomeUtilityKind.Surprise => ("HomeTileSurpriseTitle", HomeSurpriseGlyph),
            HomeUtilityKind.News => ("HomeTileNewsTitle", ConsoleThemeHelper.IconNews),
            _ => ("HomeTileFriendsTitle", ConsoleThemeHelper.IconFriends)
        };

        var icon = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Width = 36,
            Height = 36,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            Stroke = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#EAEAEA")),
            StrokeThickness = 1.8,
            StrokeJoin = PenLineJoin.Round,
            StrokeLineCap = PenLineCap.Round
        };

        var surface = new Grid
        {
            Background = AvaloniaAppearanceService.GetCachedBrush(Color.FromArgb(230, 32, 34, 40)),
            Children =
            {
                new StackPanel
                {
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        icon,
                        new TextBlock
                        {
                            Text = LocalizationService.TranslateKey(titleKey),
                            FontSize = 13,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#F2F2F2")),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    }
                }
            }
        };

        if (kind == HomeUtilityKind.Friends)
        {
            _homeFriendsTileBadgeText = new TextBlock
            {
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.Black,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _homeFriendsTileBadge = new Border
            {
                MinWidth = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(6, 0),
                Background = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#4ADE80")),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 7, 7, 0),
                IsVisible = false,
                Child = _homeFriendsTileBadgeText
            };
            surface.Children.Add(_homeFriendsTileBadge);
        }

        var dimmer = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
        surface.Children.Add(dimmer);

        var scale = new ScaleTransform(1, 1);
        var shift = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(shift);

        var card = new Border
        {
            Width = HomeRailTileSize,
            Height = HomeRailTileSize,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(3),
            Background = HomeUtilityTileBgBrush,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(3),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            RenderTransformOrigin = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
            RenderTransform = group,
            Child = new Border { CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = surface }
        };

        var capturedIndex = railIndex;
        card.PointerPressed += (_, args) =>
        {
            ClearTopHeaderFocus();
            _homeFocusZone = HomeFocusZone.Rail;
            SetHomeStripHidden(false);
            if (_homeRailIndex == capturedIndex)
                ActivateHomeUtilityTile(kind);
            else
                SelectHomeRailIndex(capturedIndex);
            args.Handled = true;
        };

        return new HomeRailSlot
        {
            Card = card,
            Dimmer = dimmer,
            Scale = scale,
            Shift = shift,
            UtilityKind = kind,
            BoundIndex = railIndex
        };
    }

    private HomeRailSlot CreateReusableHomeGameRailSlot()
    {
        var coverSize = HomeRailTileSize - 10;
        var initialsText = new TextBlock { FontSize = 24, FontWeight = FontWeight.Light, Opacity = 0.85, HorizontalAlignment = HorizontalAlignment.Center };
        var titleText = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis };
        var fallback = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(8),
            Spacing = 4,
            Children = { initialsText, titleText }
        };
        var img = new Image { Stretch = Stretch.UniformToFill };
        var cover = new Border
        {
            Width = coverSize,
            Height = coverSize,
            CornerRadius = new CornerRadius(3),
            ClipToBounds = true,
            Background = HomeCoverPlaceholderBrush,
            Child = new Grid { Children = { fallback, img } }
        };
        var dimmer = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
        var surface = new Grid { Children = { cover, dimmer } };

        var scale = new ScaleTransform(1, 1);
        var shift = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(shift);

        var card = new Border
        {
            Width = HomeRailTileSize,
            Height = HomeRailTileSize,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(3),
            Background = HomeTileBgBrush,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(3),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            IsVisible = false,
            RenderTransformOrigin = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
            RenderTransform = group,
            Child = new Border { CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = surface }
        };

        var slot = new HomeRailSlot
        {
            Card = card,
            Dimmer = dimmer,
            Scale = scale,
            Shift = shift,
            CoverImage = img,
            CoverFallback = fallback,
            FallbackInitials = initialsText,
            FallbackTitle = titleText
        };

        card.PointerPressed += (_, args) =>
        {
            if (slot.BoundIndex < 0 || slot.BoundIndex >= _homeRailEntries.Count) return;
            ClearTopHeaderFocus();
            _homeFocusZone = HomeFocusZone.Rail;
            SetHomeStripHidden(false);
            if (_homeRailIndex == slot.BoundIndex)
            {
                if ((_homeRailEntries[slot.BoundIndex].Game ?? slot.Game) is { } currentGame)
                    OpenGamePage(currentGame);
            }
            else
            {
                SelectHomeRailIndex(slot.BoundIndex);
            }
            args.Handled = true;
        };

        _allMaterializedRailSlots.Add(slot);
        _homeRailCanvas?.Children.Add(card);
        return slot;
    }

    private (int Start, int End) ComputeVirtualizedHomeRailWindow()
    {
        var total = _homeRailEntries.Count;
        if (total == 0) return (0, -1);

        var stride = HomeRailTileSize + HomeRailTileGap;
        var viewportW = _homeRailScroll is { Viewport.Width: > 10 } sv
            ? sv.Viewport.Width
            : (Bounds.Width > 100 ? Bounds.Width - 72 : 1600);
        var offsetX = _homeRailScroll?.Offset.X ?? 0;

        var scrollLeft = Math.Max(0, (int)Math.Floor((offsetX - _homeRailLeftPad) / stride) - HomeRailOverscanLeft);
        var scrollRight = Math.Min(total - 1, (int)Math.Ceiling((offsetX + viewportW - _homeRailLeftPad) / stride) + HomeRailOverscanRight);

        var start = Math.Max(0, Math.Min(_homeRailIndex - HomeRailOverscanLeft, scrollLeft));
        var end = Math.Min(total - 1, Math.Max(_homeRailIndex + HomeRailOverscanRight + 4, scrollRight));

        // Strictly cap materialized game slots so even 4K viewports + huge libraries keep O(1) visual trees.
        var maxSpan = HomeRailMaxGameSlots + _homeUtilityCount;
        if (end - start + 1 > maxSpan)
        {
            var halfLeft = Math.Min(HomeRailOverscanLeft + 2, maxSpan / 3);
            start = Math.Max(0, _homeRailIndex - halfLeft);
            end = Math.Min(total - 1, start + maxSpan - 1);
            if (end - start + 1 < maxSpan)
                start = Math.Max(0, end - maxSpan + 1);
        }

        return (start, end);
    }

    private void SyncVirtualizedHomeRailSlots(bool instant)
    {
        if (!_homeRailBuilt || _homeRailCanvas is null || _homeRailEntries.Count == 0) return;

        var (winStart, winEnd) = ComputeVirtualizedHomeRailWindow();
        var stride = HomeRailTileSize + HomeRailTileGap;
        var extraWidth = HomeRailTileSize * (HomeRailSelectedScale - 1.0);
        var railFocused = !_topHeaderFocused && _homeFocusZone == HomeFocusZone.Rail;

        // 1. Toggle visibility on the 4 fixed utility tiles so Skia skips them when scrolled far right.
        for (var i = 0; i < _homeUtilitySlots.Count; i++)
        {
            var utilSlot = _homeUtilitySlots[i];
            utilSlot.Card.IsVisible = utilSlot.BoundIndex >= winStart && utilSlot.BoundIndex <= winEnd;
        }

        // 2. Reclaim game slots that have scrolled outside the active window and cancel/release their cover bitmaps.
        List<int>? toRelease = null;
        foreach (var (idx, slot) in _activeHomeGameSlots)
        {
            if (idx < winStart || idx > winEnd || idx >= _homeRailEntries.Count || _homeRailEntries[idx].Game is null)
            {
                (toRelease ??= []).Add(idx);
            }
        }
        if (toRelease is not null)
        {
            foreach (var idx in toRelease)
            {
                var slot = _activeHomeGameSlots[idx];
                _activeHomeGameSlots.Remove(idx);
                if (slot.CoverImage is not null)
                {
                    AvaloniaArtworkCache.CancelImageLoad(slot.CoverImage);
                    slot.CoverImage.Source = null;
                }
                slot.BoundIndex = -1;
                slot.Game = null;
                slot.CoverLoadQueued = false;
                slot.Card.IsVisible = false;
                _freeHomeGameSlots.Push(slot);
            }
        }

        // 3. Materialize & bind game slots inside [max(_homeUtilityCount, winStart) .. winEnd].
        var gameStart = Math.Max(_homeUtilityCount, winStart);
        for (var idx = gameStart; idx <= winEnd; idx++)
        {
            var game = _homeRailEntries[idx].Game;
            if (game is null) continue;

            if (_activeHomeGameSlots.TryGetValue(idx, out var existing))
            {
                if (existing.Game?.Id != game.Id)
                    BindGameToRailSlot(existing, idx, game, stride, extraWidth, railFocused, snapTransforms: instant);
                continue;
            }

            if (_freeHomeGameSlots.Count == 0 && _activeHomeGameSlots.Count >= HomeRailMaxGameSlots)
                break;

            var slot = _freeHomeGameSlots.Count > 0 ? _freeHomeGameSlots.Pop() : CreateReusableHomeGameRailSlot();
            BindGameToRailSlot(slot, idx, game, stride, extraWidth, railFocused, snapTransforms: true);
            _activeHomeGameSlots[idx] = slot;
        }
    }

    private void BindGameToRailSlot(
        HomeRailSlot slot,
        int idx,
        Game game,
        double stride,
        double extraWidth,
        bool railFocused,
        bool snapTransforms)
    {
        slot.BoundIndex = idx;
        slot.Game = game;
        if (slot.FallbackInitials is not null) slot.FallbackInitials.Text = game.Initials;
        if (slot.FallbackTitle is not null) slot.FallbackTitle.Text = game.Title;

        Canvas.SetLeft(slot.Card, _homeRailLeftPad + idx * stride);
        Canvas.SetTop(slot.Card, _homeRailTopPad);
        slot.Card.IsVisible = true;

        var isSelected = idx == _homeRailIndex;
        slot.Card.ZIndex = isSelected ? 4 : 0;
        slot.Card.BorderBrush = isSelected && railFocused ? ConsoleFocusWhiteBrush : Brushes.Transparent;
        slot.TargetScale = isSelected ? HomeRailSelectedScale : 1.0;
        slot.TargetShiftX = isSelected ? 0 : (idx < _homeRailIndex ? -extraWidth * 0.5 : extraWidth * 0.5);
        slot.TargetDim = isSelected ? 0.0 : HomeRailDimOpacity;

        if (snapTransforms || _accessibility.ReducedMotion)
        {
            slot.CurrentScale = slot.TargetScale;
            slot.CurrentShiftX = slot.TargetShiftX;
            slot.CurrentDim = slot.TargetDim;
            slot.Scale.ScaleX = slot.CurrentScale;
            slot.Scale.ScaleY = slot.CurrentScale;
            slot.Shift.X = slot.CurrentShiftX;
            slot.Dimmer.Opacity = slot.CurrentDim;
        }

        if (slot.CoverImage is not null)
        {
            AvaloniaArtworkCache.CancelImageLoad(slot.CoverImage);
            var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
            if (candidates.Count > 0
                && AvaloniaArtworkCache.TryGetCachedBitmap(candidates, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, out var cached)
                && cached is not null)
            {
                slot.CoverImage.Source = cached;
                if (slot.CoverFallback is not null) slot.CoverFallback.IsVisible = false;
                slot.CoverLoadQueued = true;
            }
            else
            {
                slot.CoverImage.Source = null;
                if (slot.CoverFallback is not null) slot.CoverFallback.IsVisible = true;
                slot.CoverLoadQueued = false;
            }
        }
    }

    private void QueueVisibleHomeCoverArtwork()
    {
        if (_closed || !_homeRailBuilt || _activeHomeGameSlots.Count == 0) return;

        // Prioritize covers closest to the currently focused tile first so selection stays crisp.
        var ordered = _activeHomeGameSlots.Values
            .Where(s => !s.CoverLoadQueued && s.Game is not null && s.CoverImage is not null && s.Card.IsVisible)
            .OrderBy(s => Math.Abs(s.BoundIndex - _homeRailIndex))
            .ToArray();

        foreach (var slot in ordered)
        {
            var game = slot.Game!;
            var img = slot.CoverImage!;
            slot.CoverLoadQueued = true;
            var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
            if (candidates.Count == 0) continue;
            var capturedSlot = slot;
            var capturedGameId = game.Id;
            var priority = Math.Abs(slot.BoundIndex - _homeRailIndex) <= 6
                ? ArtworkLoadPriority.High
                : ArtworkLoadPriority.Normal;
            AvaloniaArtworkCache.LoadIntoImage(img, candidates, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, loaded =>
            {
                if (loaded && capturedSlot.Game?.Id == capturedGameId && capturedSlot.CoverFallback is not null)
                    capturedSlot.CoverFallback.IsVisible = false;
            }, _lifetime.Token, priority);
        }
    }

    private void ScheduleHomeDirectionalPrefetch()
    {
        if (_closed || !_homeRailBuilt || _homeRailEntries.Count == 0) return;
        var batch = new List<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)>();

        // 1. Prefetch immediate neighbors' Hero & Logo so the next step feels instantaneous.
        int[] neighborOffsets = [_homeRailMoveDirection, _homeRailMoveDirection * 2, -_homeRailMoveDirection];
        foreach (var offset in neighborOffsets)
        {
            var nIdx = _homeRailIndex + offset;
            if (nIdx < _homeUtilityCount || nIdx >= _homeRailEntries.Count) continue;
            if (_homeRailEntries[nIdx].Game is not { } neighbor) continue;

            var heroCands = HomePreviewArtwork(neighbor);
            if (heroCands.Count > 0)
                batch.Add((heroCands, AvaloniaArtworkCache.ConsoleHeroDecodeWidth, false));

            var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(neighbor);
            var logoCands = AvaloniaArtworkCache.GetLogoCandidates(neighbor, cachedLogoPath: cachedLogo);
            if (logoCands.Count > 0)
                batch.Add((logoCands, AvaloniaArtworkCache.ConsoleLogoDecodeWidth, true));
        }

        // 2. Prefetch upcoming covers ahead in the travel direction so rapid scrolling hits RAM cache.
        for (var step = 1; step <= 12; step++)
        {
            var ahead = _homeRailIndex + _homeRailMoveDirection * (HomeRailOverscanRight + step);
            if (ahead < _homeUtilityCount || ahead >= _homeRailEntries.Count) break;
            if (_homeRailEntries[ahead].Game is not { } g) continue;
            var coverCands = AvaloniaArtworkCache.GetCoverCandidates(g);
            if (coverCands.Count > 0)
                batch.Add((coverCands, AvaloniaArtworkCache.ConsoleCoverDecodeWidth, false));
        }

        if (batch.Count > 0)
            _homePrefetcher.ScheduleItems(batch, allowNetwork: true, delayMs: 160);
    }

    private void UpdateFriendsTileBadge()
    {
        if (_homeFriendsTileBadge is null || _homeFriendsTileBadgeText is null) return;
        var online = _coreServices?.Friends?.OnlineCount ?? 0;
        _homeFriendsTileBadgeText.Text = online.ToString(CultureInfo.InvariantCulture);
        _homeFriendsTileBadge.IsVisible = online > 0;
    }

    private void MoveHomeRail(int delta)
    {
        if (_homeRailEntries.Count == 0) return;
        var next = Math.Clamp(_homeRailIndex + delta, 0, _homeRailEntries.Count - 1);
        if (next == _homeRailIndex) return;
        _homeRailMoveDirection = delta >= 0 ? 1 : -1;
        SelectHomeRailIndex(next);
    }

    private void SelectHomeRailIndex(int index)
    {
        if (_homeRailEntries.Count == 0) return;
        var prevIndex = _homeRailIndex;
        _homeRailIndex = Math.Clamp(index, 0, _homeRailEntries.Count - 1);
        if (_homeRailIndex != prevIndex)
            _homeRailMoveDirection = _homeRailIndex > prevIndex ? 1 : -1;
        _homeFocusZone = HomeFocusZone.Rail;
        SetHomeStripHidden(false);

        var current = _homeRailEntries[_homeRailIndex];
        if (current.Game is { } g)
        {
            _selectedGame = g;
            _selectedIndex = Math.Max(0, _homeRailIndex - _homeUtilityCount);
        }

        _uiSounds.Play(UiSound.Navigate);
        ScrollHomeRailToSelected(instant: _accessibility.ReducedMotion);
        SyncVirtualizedHomeRailSlots(instant: _accessibility.ReducedMotion);
        ApplyHomeSelectionVisuals(instant: _accessibility.ReducedMotion);
        QueueVisibleHomeCoverArtwork();
        ScheduleHomeDirectionalPrefetch();
        ScheduleHomeDetailPreview();
    }

    private void ScheduleHomeDetailPreview()
    {
        var request = ++_homePreviewRequest;
        CancelHomePreviewDelay();
        // Stop pending media/trailer immediately while browsing, but keep current hero/info stable until user rests 250ms (Windows parity!)
        try { _homeMediaCts?.Cancel(); } catch { }
        try { _homeTrailerCts?.Cancel(); } catch { }
        if (_homeTrailerPlaying)
            CancelHomeTrailer();

        _homePreviewDelayCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var delayToken = _homePreviewDelayCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(HomePreviewDelayMilliseconds, delayToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }

            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || delayToken.IsCancellationRequested || request != _homePreviewRequest || ActiveSection != ConsoleSection.Home || _activeHomeSubPage is not null)
                    return;
                QueueVisibleHomeCoverArtwork();
                RenderHomeDetailForCurrentRailItem();
            });
        }, delayToken);
    }

    private void ApplyHomeSelectionVisuals(bool instant)
    {
        if (_homeRailEntries.Count == 0) return;
        var railFocused = !_topHeaderFocused && _homeFocusZone == HomeFocusZone.Rail;
        var extraWidth = HomeRailTileSize * (HomeRailSelectedScale - 1.0);
        var accentBorder = ConsoleFocusWhiteBrush;

        foreach (var item in _allMaterializedRailSlots)
        {
            if (item.BoundIndex < 0 || !item.Card.IsVisible) continue;
            var i = item.BoundIndex;
            var isSelected = i == _homeRailIndex;
            item.Card.ZIndex = isSelected ? 4 : 0;
            item.Card.BorderBrush = isSelected && railFocused ? accentBorder : Brushes.Transparent;

            item.TargetScale = isSelected ? HomeRailSelectedScale : 1.0;
            item.TargetShiftX = isSelected ? 0 : (i < _homeRailIndex ? -extraWidth * 0.5 : extraWidth * 0.5);
            item.TargetDim = isSelected ? 0.0 : HomeRailDimOpacity;

            if (instant || _accessibility.ReducedMotion)
            {
                item.CurrentScale = item.TargetScale;
                item.CurrentShiftX = item.TargetShiftX;
                item.CurrentDim = item.TargetDim;
                item.Scale.ScaleX = item.CurrentScale;
                item.Scale.ScaleY = item.CurrentScale;
                item.Shift.X = item.CurrentShiftX;
                item.Dimmer.Opacity = item.CurrentDim;
            }
        }

        if (!instant && !_accessibility.ReducedMotion)
            EnsureHomeAnimationRunning();
    }

    private void ScrollHomeRailToSelected(bool instant)
    {
        if (_homeRailScroll is null || _homeRailCanvas is null || _homeRailEntries.Count == 0) return;

        var stride = HomeRailTileSize + HomeRailTileGap;
        var maxScroll = Math.Max(0, _homeRailScroll.Extent.Width - _homeRailScroll.Viewport.Width);
        if (maxScroll <= 0.5)
        {
            var approxExtent = _homeRailCanvas.Width;
            var viewport = _homeRailScroll.Viewport.Width > 0 ? _homeRailScroll.Viewport.Width : Math.Max(800, Bounds.Width - 64);
            maxScroll = Math.Max(0, approxExtent - viewport);
        }

        var targetOffset = _homeRailIndex <= HomeRailSelectedSlot
            ? 0.0
            : Math.Clamp((_homeRailIndex - HomeRailSelectedSlot) * stride, 0, maxScroll);

        var currentOffset = _homeRailScroll.Offset.X;
        if (instant || _accessibility.ReducedMotion || Math.Abs(targetOffset - currentOffset) < 0.5)
        {
            _homeRailGlideX = 0;
            _homeRailGlideVelocity = 0;
            _homeRailGlideTransform.X = 0;
            _homeRailScroll.Offset = new Vector(targetOffset, 0);
            return;
        }

        // Exact Windows ControllerWindow critically damped spring glide!
        var chained = _homeRailLastMoveTicks != 0 && Stopwatch.GetElapsedTime(_homeRailLastMoveTicks) < HomeRailChainedWindow;
        _homeRailLastMoveTicks = Stopwatch.GetTimestamp();

        _homeRailScroll.Offset = new Vector(targetOffset, 0);
        var actualDelta = _homeRailScroll.Offset.X - currentOffset;
        _homeRailGlideX += actualDelta;
        _homeRailGlideTransform.X = _homeRailGlideX;
        if (!chained || !_homeAnimTimer.IsEnabled)
            _homeRailGlideVelocity = -HomeRailGlideOmega * _homeRailGlideX;
        EnsureHomeAnimationRunning();
    }

    private void SetHomeStripHidden(bool hidden)
    {
        if (_homeStripHidden == hidden) return;
        _homeStripHidden = hidden;
        var railHeight = _homeRailScroll?.Bounds.Height > 10 ? _homeRailScroll.Bounds.Height : HomeRailTileSize * HomeRailSelectedScale + 26;
        _homeStripTargetY = hidden ? -railHeight : 0;
        _homeRailTargetOpacity = hidden ? 0.0 : 1.0;
        if (_homeRailScroll is not null)
            _homeRailScroll.IsHitTestVisible = !hidden;

        if (_accessibility.ReducedMotion)
        {
            _homeStripCurrentY = _homeStripTargetY;
            _homeLowerShiftTransform.Y = _homeStripCurrentY;
            _homeRailCurrentOpacity = _homeRailTargetOpacity;
            if (_homeRailScroll is not null) _homeRailScroll.Opacity = _homeRailCurrentOpacity;
            return;
        }
        EnsureHomeAnimationRunning();
    }

    private void EnsureHomeAnimationRunning()
    {
        if (_closed) return;
        if (!_homeAnimTimer.IsEnabled)
        {
            _homeAnimLastTick = Stopwatch.GetTimestamp();
            _homeAnimTimer.Start();
        }
    }

    private void OnHomeAnimationTick(object? sender, EventArgs e)
    {
        if (_closed || ActiveSection != ConsoleSection.Home)
        {
            _homeAnimTimer.Stop();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = _homeAnimLastTick == 0 ? 1.0 / 60.0 : Math.Clamp(Stopwatch.GetElapsedTime(_homeAnimLastTick, now).TotalSeconds, 0.004, 0.05);
        _homeAnimLastTick = now;

        var active = false;
        var lerpFactor = 1.0 - Math.Exp(-20.0 * dt);

        // 1. Tile scale, neighbor push, and unfocused dim animations — iterates only the bounded materialized slots!
        for (var i = 0; i < _allMaterializedRailSlots.Count; i++)
        {
            var item = _allMaterializedRailSlots[i];
            if (item.BoundIndex < 0 || !item.Card.IsVisible) continue;

            if (Math.Abs(item.TargetScale - item.CurrentScale) > 0.001)
            {
                item.CurrentScale += (item.TargetScale - item.CurrentScale) * lerpFactor;
                item.Scale.ScaleX = item.CurrentScale;
                item.Scale.ScaleY = item.CurrentScale;
                active = true;
            }
            else if (item.CurrentScale != item.TargetScale)
            {
                item.CurrentScale = item.TargetScale;
                item.Scale.ScaleX = item.CurrentScale;
                item.Scale.ScaleY = item.CurrentScale;
            }

            if (Math.Abs(item.TargetShiftX - item.CurrentShiftX) > 0.15)
            {
                item.CurrentShiftX += (item.TargetShiftX - item.CurrentShiftX) * lerpFactor;
                item.Shift.X = item.CurrentShiftX;
                active = true;
            }
            else if (item.CurrentShiftX != item.TargetShiftX)
            {
                item.CurrentShiftX = item.TargetShiftX;
                item.Shift.X = item.CurrentShiftX;
            }

            if (Math.Abs(item.TargetDim - item.CurrentDim) > 0.002)
            {
                item.CurrentDim += (item.TargetDim - item.CurrentDim) * lerpFactor;
                item.Dimmer.Opacity = item.CurrentDim;
                active = true;
            }
            else if (item.CurrentDim != item.TargetDim)
            {
                item.CurrentDim = item.TargetDim;
                item.Dimmer.Opacity = item.CurrentDim;
            }
        }

        // 2. Critically damped spring rail scroll glide
        if (Math.Abs(_homeRailGlideX) > 0.25 || Math.Abs(_homeRailGlideVelocity) > 4.0)
        {
            var x0 = _homeRailGlideX;
            var decay = Math.Exp(-HomeRailGlideOmega * dt);
            var b = _homeRailGlideVelocity + HomeRailGlideOmega * x0;
            _homeRailGlideX = (x0 + b * dt) * decay;
            _homeRailGlideVelocity = (_homeRailGlideVelocity - HomeRailGlideOmega * b * dt) * decay;
            _homeRailGlideTransform.X = _homeRailGlideX;
            active = true;
        }
        else if (_homeRailGlideX != 0)
        {
            _homeRailGlideX = 0;
            _homeRailGlideVelocity = 0;
            _homeRailGlideTransform.X = 0;
        }

        // 3. HomeStrip rail hide & lower glide when focusing screenshots
        var stripFactor = 1.0 - Math.Exp(-14.0 * dt);
        if (Math.Abs(_homeStripTargetY - _homeStripCurrentY) > 0.3)
        {
            _homeStripCurrentY += (_homeStripTargetY - _homeStripCurrentY) * stripFactor;
            _homeLowerShiftTransform.Y = _homeStripCurrentY;
            active = true;
        }
        else if (_homeStripCurrentY != _homeStripTargetY)
        {
            _homeStripCurrentY = _homeStripTargetY;
            _homeLowerShiftTransform.Y = _homeStripCurrentY;
        }

        if (_homeRailScroll is not null && Math.Abs(_homeRailTargetOpacity - _homeRailCurrentOpacity) > 0.005)
        {
            _homeRailCurrentOpacity += (_homeRailTargetOpacity - _homeRailCurrentOpacity) * stripFactor;
            _homeRailScroll.Opacity = _homeRailCurrentOpacity;
            active = true;
        }
        else if (_homeRailScroll is not null && _homeRailCurrentOpacity != _homeRailTargetOpacity)
        {
            _homeRailCurrentOpacity = _homeRailTargetOpacity;
            _homeRailScroll.Opacity = _homeRailCurrentOpacity;
        }

        // 4. Game title/info entrance rise + fade
        if (_homeInfoAnimProgress < 1.0 && _homeInfoHost is not null)
        {
            _homeInfoAnimProgress = Math.Min(1.0, _homeInfoAnimProgress + dt / 0.28);
            var ease = 1.0 - Math.Pow(1.0 - _homeInfoAnimProgress, 3);
            _homeInfoHost.Opacity = ease;
            _homeInfoEntranceShift.Y = (1.0 - ease) * 14.0;
            active = true;
        }

        if (!active)
            _homeAnimTimer.Stop();
    }

    private void RenderHomeDetailForCurrentRailItem()
    {
        if (_homeRailEntries.Count == 0 || _homeInfoHost is null || _homeScreenshotsScroll is null || _homeUtilityPanel is null) return;
        var current = _homeRailEntries[_homeRailIndex];

        CancelHomeMediaAndTrailer();

        if (current.UtilityKind is { } kind)
        {
            _homePreviewGameId = null;
            _lastHeroSource = null;
            _heroCrossfadeTimer.Stop();
            _heroBackdropA.Opacity = 0;
            _heroBackdropA.IsVisible = false;
            _heroBackdropB.Opacity = 0;
            _heroBackdropB.IsVisible = false;
            _heroScrim.IsVisible = false;

            _homeInfoHost.IsVisible = false;
            _homeScreenshotsScroll.IsVisible = false;
            _homeUtilityPanel.IsVisible = true;
            BuildHomeUtilityPreviewPanel(kind);
            UpdateGlyphBar();
            return;
        }

        if (current.Game is not { } game) return;
        _homeUtilityPreviewKind = null;
        _homeUtilityPanel.IsVisible = false;
        _homeInfoHost.IsVisible = true;
        _selectedGame = game;
        UpdateHeroBackdropForSelectedGame();

        if (_homePreviewGameId == game.Id && _homeInfoHost.Children.Count > 0)
            return;
        _homePreviewGameId = game.Id;

        BuildHomeGameInfoBlock(game);
        StartHomeScreenshotsAndTrailerAsync(game);
        ScheduleHomeDirectionalPrefetch();
        UpdateGlyphBar();
    }

    private void BuildHomeGameInfoBlock(Game game)
    {
        if (_homeInfoHost is null) return;
        _homeInfoHost.Children.Clear();
        _homeActionButtons.Clear();
        _homeAchievementCard = null;
        _homeAchievementOpenAction = null;
        _homeActionIndex = 0;
        var logoGen = ++_homeLogoGeneration;

        // Entrance animation
        if (!_accessibility.ReducedMotion)
        {
            _homeInfoAnimProgress = 0.0;
            _homeInfoHost.Opacity = 0;
            _homeInfoEntranceShift.Y = 14.0;
            EnsureHomeAnimationRunning();
        }
        else
        {
            _homeInfoAnimProgress = 1.0;
            _homeInfoHost.Opacity = 1.0;
            _homeInfoEntranceShift.Y = 0;
        }

        // 1. Huge bottom-left anchored transparent logo (exact Windows ControllerWindow Image 1 proportions!)
        var logoHeight = Math.Clamp(Bounds.Height * 0.16, 108, 168);
        var logoMaxWidth = Math.Clamp(Bounds.Width * 0.48, 420, 680);
        var titleSlot = new Grid
        {
            Height = logoHeight,
            MaxWidth = logoMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        var fallbackTitle = new TextBlock
        {
            Text = game.Title,
            FontSize = 46,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#F5F5F5")),
            VerticalAlignment = VerticalAlignment.Bottom,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap
        };
        var logoImg = new Image
        {
            MaxHeight = logoHeight,
            MaxWidth = logoMaxWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Stretch = Stretch.Uniform,
            IsVisible = false
        };
        titleSlot.Children.Add(fallbackTitle);
        titleSlot.Children.Add(logoImg);

        var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(game);
        var logoCandidates = AvaloniaArtworkCache.GetLogoCandidates(game, cachedLogoPath: cachedLogo);
        if (logoCandidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, logoCandidates, AvaloniaArtworkCache.ConsoleLogoDecodeWidth, loaded =>
            {
                if (loaded && _homeLogoGeneration == logoGen && _homePreviewGameId == game.Id)
                {
                    logoImg.IsVisible = true;
                    fallbackTitle.IsVisible = false;
                }
            }, _lifetime.Token);
        }

        // Also resolve missing non-Steam logos asynchronously via CoreMediaGalleryService (just like Windows GameTitleLogos!)
        if (_coreServices?.MediaGallery is { } gallery && cachedLogo is null)
        {
            var targetGameId = game.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    var found = await gallery.FindTitleLogoAsync(game, _lifetime.Token).ConfigureAwait(false);
                    if (_closed || string.IsNullOrWhiteSpace(found)) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_closed || _homeLogoGeneration != logoGen || _homePreviewGameId != targetGameId || logoImg.IsVisible) return;
                        AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, [found], AvaloniaArtworkCache.ConsoleLogoDecodeWidth, loaded =>
                        {
                            if (loaded && _homeLogoGeneration == logoGen && _homePreviewGameId == targetGameId)
                            {
                                logoImg.IsVisible = true;
                                fallbackTitle.IsVisible = false;
                            }
                        }, _lifetime.Token);
                    });
                }
                catch { }
            }, _lifetime.Token);
        }

        // 2. Store Icon + Source & Playtime line (matching Image 1: [icon] This computer · 0 h)
        var isInstalled = IsGameInstalledLocally(game);
        var totalMin = game.PlaytimeSeconds / 60;
        var hrs = totalMin / 60;
        var mins = totalMin % 60;
        var playtimeLabel = totalMin <= 0
            ? "0 h"
            : hrs > 0 && mins > 0 ? $"{hrs} h {mins} min"
            : hrs > 0 ? $"{hrs} h"
            : $"{mins} min";
        var sourceName = string.IsNullOrWhiteSpace(game.PrimaryStoreLabel) ? "This computer" : game.PrimaryStoreLabel;

        var metaRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        var storeKey = game.SourceCopies.FirstOrDefault(c => !c.IsRetired)?.Store ?? sourceName;
        var iconView = StorefrontIconView.Create(storeKey, 20, new SolidColorBrush(Color.Parse("#EAEAEA")));
        if (iconView is not null)
        {
            iconView.VerticalAlignment = VerticalAlignment.Center;
            metaRow.Children.Add(iconView);
        }
        metaRow.Children.Add(new TextBlock
        {
            Text = $"{sourceName} · {playtimeLabel}",
            FontSize = 18,
            Foreground = new SolidColorBrush(Color.Parse("#ECECEC")),
            VerticalAlignment = VerticalAlignment.Center
        });

        // 3. Action buttons row (matching Windows ControllerWindow: Play/Install [Accent] + Platform Switcher + ••• + Heart)
        var primaryText = isInstalled
            ? Loc.T("UiPlay", "Play")
            : (game.SourceCopies.Any(c => !c.IsRetired && c.Store is "Epic" or "GOG")
                ? Loc.T("UiInstall", "Install")
                : Loc.T("UiOpenStore", "Open store"));

        var playBtn = new Button
        {
            Content = new TextBlock
            {
                Text = primaryText,
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                Foreground = ConsoleThemeHelper.AccentTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            },
            MinWidth = 190,
            Height = 54,
            Padding = new Thickness(26, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = ConsoleThemeHelper.AccentBrush,
            Foreground = ConsoleThemeHelper.AccentTextBrush,
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            CornerRadius = new CornerRadius(2),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        playBtn.Classes.Add("accent");
        playBtn.Click += (_, _) =>
        {
            if (isInstalled || InstallGameRequested is null) InvokePlayGame(game);
            else InstallGameRequested.Invoke(game);
        };

        var dotsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (var d = 0; d < 3; d++)
            dotsPanel.Children.Add(new global::Avalonia.Controls.Shapes.Ellipse { Width = 6, Height = 6, Fill = ConsoleThemeHelper.TextBrush });

        var moreBtn = new Button
        {
            Content = dotsPanel,
            Width = 64,
            Height = 54,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = ConsoleThemeHelper.RaisedBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(moreBtn, "Game details & options");
        moreBtn.Click += (_, _) => OpenGamePage(game);

        var favBrush = new SolidColorBrush(Color.Parse("#FF4D5E"));
        var heartIcon = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(ConsoleThemeHelper.IconHeart),
            Width = 25,
            Height = 25,
            Margin = new Thickness(0),
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = game.IsFavorite ? favBrush : Brushes.Transparent,
            Stroke = favBrush,
            StrokeThickness = 1.9,
            StrokeJoin = PenLineJoin.Round,
            StrokeLineCap = PenLineCap.Round
        };
        var favBtn = new Button
        {
            Tag = "home-favorite",
            Content = new Grid
            {
                Width = 54,
                Height = 54,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { heartIcon }
            },
            Width = 54,
            Height = 54,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(27),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        favBtn.Click += async (_, _) =>
        {
            var currentGame = (_homeRailIndex >= _homeUtilityCount && _homeRailIndex < _homeRailEntries.Count ? _homeRailEntries[_homeRailIndex].Game : null) ?? game;
            var nextFav = !currentGame.IsFavorite;
            await _store.SetFavoriteAsync(currentGame.Id, nextFav, _lifetime.Token);
            heartIcon.Fill = nextFav ? favBrush : Brushes.Transparent;
            var updated = currentGame with { IsFavorite = nextFav };
            _selectedGame = updated;
            if (_homeRailIndex >= _homeUtilityCount && _homeRailIndex < _homeRailEntries.Count)
                _homeRailEntries[_homeRailIndex].Game = updated;
            if (_activeHomeGameSlots.TryGetValue(_homeRailIndex, out var activeSlot))
                activeSlot.Game = updated;
        };

        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        _homeActionButtons.Add(playBtn);
        actionsRow.Children.Add(playBtn);

        // Multi-platform switcher button when game has copies on multiple stores (matches Windows _homePlatformButton)
        var activeCopies = game.SourceCopies.Where(c => !c.IsRetired).ToArray();
        if (activeCopies.Length > 1)
        {
            var platIcon = StorefrontIconView.Create(storeKey, 22, ConsoleThemeHelper.TextBrush)
                ?? ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconStores, 22);
            var platBtn = new Button
            {
                Content = platIcon,
                Width = 64,
                Height = 54,
                Padding = new Thickness(0),
                Background = ConsoleThemeHelper.RaisedBrush,
                BorderBrush = ConsoleThemeHelper.LineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            ToolTip.SetTip(platBtn, $"Owned on {activeCopies.Length} stores: {string.Join(", ", activeCopies.Select(c => c.Store).Distinct())}");
            platBtn.Click += (_, _) => OpenGamePage(game);
            _homeActionButtons.Add(platBtn);
            actionsRow.Children.Add(platBtn);
        }

        _homeActionButtons.Add(moreBtn);
        _homeActionButtons.Add(favBtn);
        actionsRow.Children.Add(moreBtn);
        actionsRow.Children.Add(favBtn);

        _homeInfoHost.Children.Add(titleSlot);
        _homeInfoHost.Children.Add(metaRow);
        _homeInfoHost.Children.Add(actionsRow);

        // 4. Transparent Inline Achievement Summary on Home with fixed reserved height (matches Windows CreateAchievementSummary!)
        // Always reserves height so title & action buttons never drop down when a game has no achievements.
        const double achSlotHeight = 88.0;
        const double achBarWidth = 373.0;
        if (_achievementSummaries.TryGetValue(game.Id, out var achSummary) && achSummary.Total > 0)
        {
            var clampedPct = Math.Clamp(achSummary.Percent, 0.0, 100.0);
            var barFillWidth = Math.Round(achBarWidth * (clampedPct / 100.0));
            var progressTrack = new Border
            {
                Width = achBarWidth,
                Height = 6,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(2),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
                Margin = new Thickness(0, 4, 0, 0),
                Child = new Border
                {
                    Width = barFillWidth,
                    Height = 6,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = ConsoleThemeHelper.AccentBrush
                }
            };

            var achCard = new Border
            {
                Height = achSlotHeight,
                MaxWidth = 560,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 6, 10, 6),
                Margin = new Thickness(-4, 6, 0, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new StackPanel
                {
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Children =
                    {
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconTrophy, 22, ConsoleThemeHelper.TextBrush, 1.8),
                                new TextBlock
                                {
                                    Text = Loc.T("UiYourAchievements", "Your achievements"),
                                    FontSize = 20,
                                    FontWeight = FontWeight.SemiBold,
                                    Foreground = ConsoleThemeHelper.TextBrush,
                                    VerticalAlignment = VerticalAlignment.Center
                                }
                            }
                        },
                        new TextBlock
                        {
                            Text = $"{achSummary.Unlocked} / {achSummary.Total} ({achSummary.Percent:0}%)",
                            FontSize = 16,
                            Foreground = new SolidColorBrush(Color.FromArgb(225, 236, 236, 240)),
                            HorizontalAlignment = HorizontalAlignment.Left
                        },
                        progressTrack
                    }
                }
            };
            achCard.PointerPressed += (_, e) => { OpenGameAchievementsPage(game); e.Handled = true; };
            _homeAchievementCard = achCard;
            _homeAchievementOpenAction = () => OpenGameAchievementsPage(game);
            _homeInfoHost.Children.Add(achCard);
        }
        else
        {
            // Keep exact same vertical footprint as Windows Visibility.Hidden so title/buttons never jump downward
            _homeInfoHost.Children.Add(new Border
            {
                Height = achSlotHeight,
                Margin = new Thickness(0, 6, 0, 0),
                Background = Brushes.Transparent,
                IsHitTestVisible = false
            });
        }
    }

    private void StartHomeScreenshotsAndTrailerAsync(Game game)
    {
        if (_homeScreenshotsRow is null || _homeScreenshotsScroll is null) return;
        _homeMediaCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _homeMediaCts.Token;
        var targetGameId = game.Id;

        _homeScreenshotBorders.Clear();
        _homeScreenshotEntries.Clear();
        _homeScreenshotIndex = 0;
        _homeScreenshotsRow.Children.Clear();
        _homeScreenshotsScroll.Offset = new Vector(0, 0);

        // Show subtle borderless loading placeholders immediately (matches Windows HomeScreenshots shimmer row!)
        for (var i = 0; i < 4; i++)
        {
            _homeScreenshotsRow.Children.Add(new Border
            {
                Width = HomeScreenshotWidth,
                Height = HomeScreenshotHeight,
                CornerRadius = new CornerRadius(0),
                Background = new SolidColorBrush(Color.FromArgb(105, 22, 24, 30)),
                BorderThickness = new Thickness(0)
            });
        }
        _homeScreenshotsScroll.IsVisible = true;

        // 1. Load & cache official screenshots
        _ = Task.Run(async () =>
        {
            try
            {
                var list = new List<(string Label, string Source, bool IsLocal)>();
                if (_coreServices?.MediaGallery is { } gallery)
                {
                    var cached = await gallery.GetCachedScreenshotsAsync(game.Id, ct).ConfigureAwait(false);
                    AppendMediaEntries(cached, list, game);
                    if (list.Count > 0)
                        Dispatcher.UIThread.Post(() => PopulateHomeScreenshotsRow(targetGameId, list.ToArray()));

                    var primaryCopy = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")
                        ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired);
                    var loaded = await gallery.LoadScreenshotsAsync(game, primaryCopy, ct, progress =>
                    {
                        if (ct.IsCancellationRequested) return;
                        var partial = new List<(string Label, string Source, bool IsLocal)>();
                        AppendMediaEntries(progress, partial, game);
                        if (partial.Count > 0)
                            Dispatcher.UIThread.Post(() => PopulateHomeScreenshotsRow(targetGameId, partial.ToArray()));
                    }).ConfigureAwait(false);
                    list.Clear();
                    AppendMediaEntries(loaded, list, game);
                }

                // Fallback to Steam Store search screenshots if MediaGallery returned none
                if (list.Count == 0)
                {
                    var steamAppId = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId
                        ?? game.MediaSteamAppId
                        ?? (_coreServices?.MediaGallery is { } mg ? await mg.ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false) : null);
                    if (uint.TryParse(steamAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId) && parsedId > 0)
                    {
                        using var search = new SteamStoreAppSearchService();
                        var mediaMatch = await search.GetFeaturedOfferMediaAsync(parsedId, "US", ct).ConfigureAwait(false);
                        if (mediaMatch?.StoreScreenshotUrls is { Count: > 0 } urls)
                            foreach (var u in urls.Take(6))
                                list.Add(($"Steam · {game.Title}", u, false));
                    }
                }

                if (!ct.IsCancellationRequested)
                    Dispatcher.UIThread.Post(() => PopulateHomeScreenshotsRow(targetGameId, list.ToArray()));
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);

        // 2. Schedule Home background trailer preview (3.0s dwell, plays once fully opaque replacing wallpaper until finished!)
        if (!_accessibility.ReducedMotion)
        {
            _homeTrailerCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            var tct = _homeTrailerCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(3000, tct).ConfigureAwait(false);
                    if (tct.IsCancellationRequested || _closed) return;

                    var trailerSource = await ResolvePlayableTrailerForGameAsync(game, tct).ConfigureAwait(false);
                    if (tct.IsCancellationRequested || _closed || string.IsNullOrWhiteSpace(trailerSource)) return;

                    Dispatcher.UIThread.Post(() =>
                    {
                        if (tct.IsCancellationRequested || _closed || ActiveSection != ConsoleSection.Home || _homePreviewGameId != targetGameId) return;
                        _homeTrailerMuted = true;
                        _trailerBackdrop.MuteAndLoop = false;
                        _trailerBackdrop.FillViewport = true;
                        _trailerBackdrop.Background = Brushes.Black;
                        _trailerBackdrop.SetMuted(true);
                        _trailerBackdrop.IsVisible = true;
                        _trailerBackdrop.Opacity = 0.0;
                        _trailerBackdrop.SetSource(trailerSource);
                        UpdateHomeTrailerAudioButtonVisual();
                    });
                }
                catch (OperationCanceledException) { }
                catch { }
            }, tct);
        }
    }

    private async Task<string?> ResolvePlayableTrailerForGameAsync(Game game, CancellationToken ct)
    {
        // 1. Saved trailer / clip in LibraryStore
        try
        {
            var saved = await _store.GetGameMediaPageAsync(game.Id, 0, 12, ct).ConfigureAwait(false);
            foreach (var item in saved)
            {
                if (item.Asset.Kind is GameMediaKind.Trailer or GameMediaKind.PersonalClip)
                {
                    if (!string.IsNullOrWhiteSpace(item.Asset.LocalPath) && File.Exists(item.Asset.LocalPath))
                        return item.Asset.LocalPath;
                    if (item.Asset.SourceUri is not null)
                        return item.Asset.SourceUri.AbsoluteUri;
                }
            }
        }
        catch { }

        // 2. ROM video snap
        var primaryCopy = game.SourceCopies.FirstOrDefault(c => !c.IsRetired);
        if (primaryCopy is { Store: "Emulador" })
        {
            try
            {
                var extras = await _store.GetRomGameExtrasAsync(primaryCopy.Id, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(extras?.VideoSnapPath) && File.Exists(extras.VideoSnapPath))
                    return extras.VideoSnapPath;
            }
            catch { }
        }

        // 3. Steam Store trailer (via Steam copy, title-resolved MediaSteamAppId, or exact Steam title lookup)
        try
        {
            using var tp = new SteamStoreTrailerProvider();
            var steamIdText = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId
                ?? game.MediaSteamAppId
                ?? (_coreServices?.MediaGallery is { } mg ? await mg.ResolveSteamAppIdAsync(game, ct).ConfigureAwait(false) : null);
            uint appId = 0;
            if (!uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out appId) || appId == 0)
            {
                if (!string.IsNullOrWhiteSpace(game.Title))
                    appId = await tp.FindExactAppIdByTitleAsync(game.Title, ct).ConfigureAwait(false) ?? 0;
            }
            if (appId > 0)
            {
                var playable = await tp.FindPlayableTrailersForAppAsync(appId, ct).ConfigureAwait(false);
                var preferred = playable.FirstOrDefault();
                if (preferred is not null)
                    return preferred.PlayableUri.AbsoluteUri;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        // 4. YouTube stream fallback via yt-dlp when installed
        if (!string.IsNullOrWhiteSpace(game.Title))
        {
            try
            {
                var ytResolver = new LinuxYouTubeStreamResolver(LinuxGameLauncher.CreateFor(_paths));
                if (ytResolver.IsYtDlpAvailable)
                {
                    var matches = await ytResolver.SearchAsync($"{game.Title} official game trailer", 1, ct).ConfigureAwait(false);
                    if (matches.Count > 0 && !string.IsNullOrWhiteSpace(matches[0].VideoId))
                    {
                        var streamUrl = await ytResolver.ResolvePlayableStreamAsync($"https://www.youtube.com/watch?v={matches[0].VideoId}", ct).ConfigureAwait(false);
                        if (streamUrl is not null)
                            return streamUrl.AbsoluteUri;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        return null;
    }

    private static string FormatScreenshotCaption(GameMediaEntry item, Game? game)
    {
        var provider = !string.IsNullOrWhiteSpace(item.Link.Provider)
            ? item.Link.Provider.Trim()
            : game?.PrimaryStoreLabel;
        var title = game?.Title;
        if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(title))
            return $"{provider} · {title}";
        if (!string.IsNullOrWhiteSpace(title))
            return title;
        if (!string.IsNullOrWhiteSpace(provider))
            return provider;
        return Loc.T("UiScreenshot", "Screenshot");
    }

    private static void AppendMediaEntries(IReadOnlyList<GameMediaEntry> entries, List<(string Label, string Source, bool IsLocal)> target, Game? game = null)
    {
        foreach (var item in entries)
        {
            var asset = item.Asset;
            if (asset.Kind is not (GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)) continue;
            var caption = FormatScreenshotCaption(item, game);
            if (!string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath))
            {
                if (!target.Any(x => string.Equals(x.Source, asset.LocalPath, StringComparison.OrdinalIgnoreCase)))
                    target.Add((caption, asset.LocalPath, true));
            }
            else if (asset.SourceUri?.AbsoluteUri is { Length: > 0 } u)
            {
                if (!target.Any(x => string.Equals(x.Source, u, StringComparison.OrdinalIgnoreCase)))
                    target.Add((caption, u, false));
            }
        }
    }

    private void PopulateHomeScreenshotsRow(long gameId, (string Label, string Source, bool IsLocal)[] items)
    {
        if (_closed || _homePreviewGameId != gameId || _homeScreenshotsRow is null || _homeScreenshotsScroll is null) return;
        _homeScreenshotsRow.Children.Clear();
        _homeScreenshotBorders.Clear();
        _homeScreenshotEntries.Clear();

        if (items.Length == 0)
        {
            _homeScreenshotsScroll.IsVisible = false;
            return;
        }

        _homeScreenshotEntries.AddRange(items);
        var mediaToken = _homeMediaCts?.Token ?? _lifetime.Token;
        for (var i = 0; i < items.Length; i++)
        {
            var idx = i;
            var entry = items[i];
            var img = new Image { Stretch = Stretch.UniformToFill };

            var card = new Border
            {
                Width = HomeScreenshotWidth,
                Height = HomeScreenshotHeight,
                CornerRadius = new CornerRadius(0),
                ClipToBounds = true,
                Background = AvaloniaAppearanceService.GetCachedBrush(Color.FromArgb(165, 16, 18, 22)),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(2),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = img
            };
            ConsoleViewportMediaLoader.AttachLazyImage(
                img,
                card,
                [entry.Source],
                decodeWidth: 480,
                lifetimeToken: mediaToken,
                overscanPx: 460,
                releaseWhenFarOffscreen: true);
            card.PointerPressed += (_, args) =>
            {
                _homeFocusZone = HomeFocusZone.Screenshots;
                _homeScreenshotIndex = idx;
                SetHomeStripHidden(true);
                UpdateHomeSubFocusVisuals();
                OpenScreenshotGalleryLightbox(_homeScreenshotEntries, idx);
                args.Handled = true;
            };
            _homeScreenshotBorders.Add(card);
            _homeScreenshotsRow.Children.Add(card);
        }

        _homeScreenshotsScroll.IsVisible = true;
        UpdateHomeSubFocusVisuals();
    }

    private string _surprisePoolFilter = "all";
    private string _surpriseDurationFilter = "any";
    private string _friendsSubPageSearch = "";
    private Border? _quickMenuFlyoutHost;
    private string? _quickMenuActiveFlyout;
    private readonly List<TextBlock> _quickMenuCaptions = [];

    private void ActivateHomeUtilityTile(HomeUtilityKind kind)
    {
        _uiSounds.Play(UiSound.Confirm);
        if (kind == HomeUtilityKind.Friends) _friendsSubPageSearch = "";
        OpenHomeUtilitySubPage(kind);
    }

    private void OpenHomeUtilitySubPage(HomeUtilityKind kind)
    {
        _activeHomeSubPage = kind;
        if (ActiveSection != ConsoleSection.Home)
        {
            _activeSectionIndex = (int)ConsoleSection.Home;
            foreach (var (sec, _, btn, icon, label) in _topNavTabs)
            {
                var active = sec == ConsoleSection.Home;
                btn.Opacity = active ? 1.0 : 0.84;
                var fg = active ? ConsoleThemeHelper.AccentBrush : ConsoleThemeHelper.TextBrush;
                icon.Stroke = fg;
                label.Foreground = fg;
            }
        }
        CancelHomeMediaAndTrailer();
        _headerUtilitiesPanel.IsVisible = true;
        _headerSeparator.IsVisible = true;
        _footerSeparator.IsVisible = true;
        RenderActiveSection();
        UpdateGlyphBar();
    }

    private void OpenConsoleFriendsScreen() => OpenHomeUtilitySubPage(HomeUtilityKind.Friends);

    private Control BuildHomeUtilitySubPage(HomeUtilityKind kind)
    {
        var backBtn = ConsoleThemeHelper.MakeConsoleButton("Back to Home", () =>
        {
            _activeHomeSubPage = null;
            _headerSeparator.IsVisible = false;
            _footerSeparator.IsVisible = false;
            RenderActiveSection();
            UpdateGlyphBar();
        }, iconData: ConsoleThemeHelper.IconBack, minHeight: 44, fontSize: 15);

        return kind switch
        {
            HomeUtilityKind.Activity => BuildHomeActivitySubPage(backBtn),
            HomeUtilityKind.Surprise => BuildHomeSurpriseSubPage(backBtn),
            HomeUtilityKind.News => BuildHomeNewsSubPage(backBtn),
            _ => BuildHomeFriendsSubPage(backBtn)
        };
    }

    private Control BuildHomeActivitySubPage(Button backBtn)
    {
        var totalPlaySeconds = _games.Sum(g => g.PlaytimeSeconds);
        var installedCount = _games.Count(IsGameInstalledLocally);
        var unlockedAch = _achievementSummaries.Values.Sum(v => v.Unlocked);

        var kpiRow = new WrapPanel { ItemSpacing = 28, LineSpacing = 12 };
        void AddKpi(string label, string value)
        {
            kpiRow.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.MutedBrush },
                    new TextBlock { Text = value, FontSize = 24, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush }
                }
            });
        }
        AddKpi("Last 7 days", Game.FormatDuration(_recent7DaySeconds));
        AddKpi("Sessions (7d)", _recent7DaySessions.ToString(CultureInfo.InvariantCulture));
        AddKpi("Current streak", $"{_streakSummary.CurrentStreakDays} d");
        AddKpi("Total library time", Game.FormatDuration(totalPlaySeconds));
        AddKpi("Installed / Achievements", $"{installedCount} · {unlockedAch}");

        var body = new StackPanel
        {
            Spacing = 22,
            Margin = new Thickness(0, 6, 10, 28),
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        new Border { [DockPanel.DockProperty] = Dock.Right, Child = ConsoleThemeHelper.MakeConsoleButton("Full Profile", () => { _activeHomeSubPage = null; NavigateToSection((int)ConsoleSection.Profile); }, minHeight: 44, fontSize: 14) },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 16,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children = { backBtn, new TextBlock { Text = "Activity", FontSize = 36, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center } }
                        }
                    }
                },
                ConsoleThemeHelper.MakeSectionSurface(kpiRow, new Thickness(20, 14))
            }
        };

        void AddShelf(string heading, IEnumerable<Game> games)
        {
            var items = games.Take(16).ToArray();
            if (items.Length == 0) return;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            foreach (var g in items)
            {
                var captured = g;
                var card = new Border
                {
                    Width = 170,
                    CornerRadius = new CornerRadius(0),
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new StackPanel
                    {
                        Children =
                        {
                            CreateCoverControl(captured, 168, 224),
                            new StackPanel
                            {
                                Margin = new Thickness(8, 6, 8, 8),
                                Spacing = 2,
                                Children =
                                {
                                    new TextBlock { Text = captured.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new TextBlock { Text = captured.PlaytimeSeconds > 0 ? Game.FormatDuration(captured.PlaytimeSeconds) : captured.PrimaryStoreLabel, FontSize = 12, Foreground = ConsoleThemeHelper.MutedBrush }
                                }
                            }
                        }
                    }
                };
                card.PointerPressed += (_, _) => OpenGamePage(captured);
                row.Children.Add(card);
            }
            body.Children.Add(new TextBlock { Text = heading, FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });
            body.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = row });
        }

        AddShelf("Played last", _games.Where(g => g.LastPlayedAtUtc.HasValue).OrderByDescending(g => g.LastPlayedAtUtc));
        AddShelf("Most played", _games.Where(g => g.PlaytimeSeconds > 0).OrderByDescending(g => g.PlaytimeSeconds));
        AddShelf("Still waiting", _games.Where(g => g.PlaytimeSeconds <= 0 && !g.LastPlayedAtUtc.HasValue).OrderByDescending(g => IsGameInstalledLocally(g)).ThenBy(g => g.Title));

        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
    }

    private Control BuildHomeSurpriseSubPage(Button backBtn)
    {
        IEnumerable<Game> pool = _surprisePoolFilter switch
        {
            "installed" => _games.Where(IsGameInstalledLocally),
            "unplayed" => _games.Where(g => g.PlaytimeSeconds <= 0 && !g.LastPlayedAtUtc.HasValue),
            _ => _games
        };
        if (_surpriseDurationFilter != "any")
        {
            pool = pool.Where(g =>
            {
                if (!_hltbMap.TryGetValue(g.Id, out var hltb) || !hltb.HasAnyEstimate) return false;
                var mins = hltb.MainStoryMinutes ?? hltb.MainExtraMinutes ?? 0;
                return _surpriseDurationFilter switch
                {
                    "short" => mins is > 0 and <= 300,
                    "medium" => mins is > 300 and <= 900,
                    "long" => mins is > 900 and <= 2400,
                    _ => true
                };
            });
        }
        var filteredPool = pool.ToArray();
        _surpriseWheel.SetPool(filteredPool.Length > 0 ? filteredPool : _games);

        var poolRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var (key, label) in new[] { ("all", "All games"), ("installed", "Installed"), ("unplayed", "Not played") })
        {
            var ck = key;
            poolRow.Children.Add(ConsoleThemeHelper.MakeChipButton(label, _surprisePoolFilter == key, () =>
            {
                _surprisePoolFilter = ck;
                RenderActiveSection();
            }, fontSize: 14, minHeight: 40));
        }

        var hltbRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var (key, label) in new[] { ("any", "Any length"), ("short", "Short ≤5h"), ("medium", "Medium 5–15h"), ("long", "Long 15–40h") })
        {
            var ck = key;
            hltbRow.Children.Add(ConsoleThemeHelper.MakeChipButton(label, _surpriseDurationFilter == key, () =>
            {
                _surpriseDurationFilter = ck;
                RenderActiveSection();
            }, fontSize: 14, minHeight: 40));
        }

        var spinBtn = ConsoleThemeHelper.MakeConsoleButton($"Spin ({filteredPool.Length} games)", () => _surpriseWheel.StartSpin(), primary: true, iconData: ConsoleThemeHelper.IconSurprise, minHeight: 46, fontSize: 16);

        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 18,
                Margin = new Thickness(0, 6, 10, 28),
                Children =
                {
                    new DockPanel
                    {
                        Children =
                        {
                            new Border { [DockPanel.DockProperty] = Dock.Right, Child = spinBtn },
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 16,
                                VerticalAlignment = VerticalAlignment.Center,
                                Children = { backBtn, new TextBlock { Text = "Surprise me", FontSize = 36, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center } }
                            }
                        }
                    },
                    new WrapPanel { ItemSpacing = 20, LineSpacing = 10, Children = { poolRow, hltbRow } },
                    ConsoleThemeHelper.MakeSectionSurface(_surpriseWheel, new Thickness(20, 18))
                }
            }
        };
    }

    private Control BuildHomeNewsSubPage(Button backBtn)
    {
        var refreshBtn = ConsoleThemeHelper.MakeConsoleButton("Refresh news", () =>
        {
            _newsLoadStarted = false;
            _ = LoadNewsHeadlinesAsync();
        }, iconData: ConsoleThemeHelper.IconRefresh, minHeight: 44, fontSize: 15);

        var body = new StackPanel
        {
            Spacing = 20,
            Margin = new Thickness(0, 6, 10, 28),
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        new Border { [DockPanel.DockProperty] = Dock.Right, Child = refreshBtn },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 16,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children = { backBtn, new TextBlock { Text = "Gaming News", FontSize = 36, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush, VerticalAlignment = VerticalAlignment.Center } }
                        }
                    }
                }
            }
        };

        if (_cachedNews.Count == 0)
        {
            body.Children.Add(ConsoleThemeHelper.MakeSectionSurface(new TextBlock
            {
                Text = "Fetching latest gaming news feeds…",
                FontSize = 18,
                Foreground = ConsoleThemeHelper.MutedBrush
            }));
        }
        else
        {
            var groups = _cachedNews.GroupBy(a => string.IsNullOrWhiteSpace(a.FeedTitle) ? "Latest" : a.FeedTitle);
            foreach (var grp in groups.Take(6))
            {
                body.Children.Add(new TextBlock { Text = grp.Key, FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });
                var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
                foreach (var article in grp.Take(10))
                {
                    var captured = article;
                    var img = new Image { Stretch = Stretch.UniformToFill };
                    var card = new Border
                    {
                        Width = 340,
                        Height = 192,
                        CornerRadius = new CornerRadius(0),
                        ClipToBounds = true,
                        Background = ConsoleThemeHelper.RaisedBrush,
                        BorderBrush = ConsoleThemeHelper.LineBrush,
                        BorderThickness = new Thickness(1),
                        Cursor = new Cursor(StandardCursorType.Hand),
                        Child = new Grid
                        {
                            Children =
                            {
                                img,
                                new Border
                                {
                                    VerticalAlignment = VerticalAlignment.Bottom,
                                    Height = 110,
                                    Background = new LinearGradientBrush
                                    {
                                        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                                        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                                        GradientStops = [new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(230, 0, 0, 0), 1)]
                                    }
                                },
                                new StackPanel
                                {
                                    VerticalAlignment = VerticalAlignment.Bottom,
                                    Margin = new Thickness(14, 0, 14, 12),
                                    Spacing = 3,
                                    Children =
                                    {
                                        new TextBlock { Text = captured.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, MaxLines = 2 },
                                        new TextBlock { Text = captured.PublishedAtUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? captured.FeedTitle, FontSize = 12, Foreground = AvaloniaAppearanceService.GetCachedBrush(Color.Parse("#D0D0D8")) }
                                    }
                                }
                            }
                        }
                    };
                    if (!string.IsNullOrWhiteSpace(captured.ImageUrl))
                    {
                        ConsoleViewportMediaLoader.AttachLazyImage(
                            img,
                            card,
                            [captured.ImageUrl],
                            decodeWidth: AvaloniaArtworkCache.ConsoleThumbnailDecodeWidth,
                            lifetimeToken: _lifetime.Token);
                    }
                    card.PointerPressed += (_, _) =>
                    {
                        if (!string.IsNullOrWhiteSpace(captured.ArticleUrl))
                            OpenUrlInEmbeddedBrowser(captured.ArticleUrl);
                    };
                    strip.Children.Add(card);
                }
                body.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = strip });
            }
        }

        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
    }

    private Control BuildHomeFriendsSubPage(Button backBtn)
    {
        var friendsSvc = _coreServices?.Friends;
        var all = friendsSvc?.Friends.ToArray() ?? [];
        var filtered = all.Where(f => string.IsNullOrWhiteSpace(_friendsSubPageSearch)
            || f.Name.Contains(_friendsSubPageSearch, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(f.GameTitle) && f.GameTitle.Contains(_friendsSubPageSearch, StringComparison.OrdinalIgnoreCase))).ToArray();

        var searchBtn = ConsoleThemeHelper.MakeConsoleButton(
            string.IsNullOrWhiteSpace(_friendsSubPageSearch) ? "Search friends" : $"Filter: \"{_friendsSubPageSearch}\"",
            () =>
            {
                _virtualKeyboardCustomSubmit = text =>
                {
                    _friendsSubPageSearch = text.Trim();
                    RenderActiveSection();
                };
                _virtualKeyboard.Open(_friendsSubPageSearch, "Search friends");
            },
            iconData: ConsoleThemeHelper.IconSearch, minHeight: 44, fontSize: 15);
        var refreshBtn = ConsoleThemeHelper.MakeConsoleButton("Refresh", () =>
        {
            if (friendsSvc is not null) _ = friendsSvc.RefreshAsync(lists: true);
        }, iconData: ConsoleThemeHelper.IconRefresh, minHeight: 44, fontSize: 15);
        var steamChatBtn = ConsoleThemeHelper.MakeConsoleButton("Steam Chat", () =>
        {
            _activeHomeSubPage = null;
            OpenUrlInEmbeddedBrowser("https://steamcommunity.com/chat/");
        }, iconData: ConsoleThemeHelper.IconFriends, minHeight: 44, fontSize: 15);

        var body = new StackPanel
        {
            Spacing = 18,
            Margin = new Thickness(0, 6, 10, 28),
            Children =
            {
                new DockPanel
                {
                    Children =
                    {
                        new StackPanel
                        {
                            [DockPanel.DockProperty] = Dock.Right,
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children = { searchBtn, steamChatBtn, refreshBtn }
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 16,
                            VerticalAlignment = VerticalAlignment.Center,
                            Children =
                            {
                                backBtn,
                                new StackPanel
                                {
                                    Children =
                                    {
                                        new TextBlock { Text = "Friends", FontSize = 34, FontWeight = FontWeight.Normal, Foreground = ConsoleThemeHelper.TextBrush },
                                        new TextBlock { Text = friendsSvc?.SummaryText ?? "Connect accounts in Connections to view friends", FontSize = 15, Foreground = ConsoleThemeHelper.MutedBrush }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        };

        if (filtered.Length == 0)
        {
            body.Children.Add(ConsoleThemeHelper.MakeSectionSurface(new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = all.Length == 0 ? "No friends imported yet. Connect Steam, Epic, GOG or Xbox accounts in Connections." : "No friends match your search.", FontSize = 17, Foreground = ConsoleThemeHelper.MutedBrush, TextWrapping = TextWrapping.Wrap },
                    ConsoleThemeHelper.MakeConsoleButton("Open Connections", () => { _activeHomeSubPage = null; NavigateToSection((int)ConsoleSection.Connections); }, primary: true)
                }
            }));
            return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
        }

        void AddFriendsGroup(string heading, IEnumerable<LaunchLess.Desktop.Models.Friends.FriendEntry> group)
        {
            var items = group.ToArray();
            if (items.Length == 0) return;
            body.Children.Add(new TextBlock { Text = $"{heading} ({items.Length})", FontSize = 21, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });
            var wrap = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
            foreach (var f in items)
            {
                var captured = f;
                var dotColor = captured.Availability switch
                {
                    LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing => ConsoleThemeHelper.SuccessBrush,
                    LaunchLess.Desktop.Models.Friends.FriendAvailability.Online => ConsoleThemeHelper.AccentBrush,
                    LaunchLess.Desktop.Models.Friends.FriendAvailability.Away => ConsoleThemeHelper.WarningBrush,
                    _ => ConsoleThemeHelper.MutedBrush
                };

                var initialsText = new TextBlock { Text = captured.Initials, FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var avatarImg = new Image { Stretch = Stretch.UniformToFill };
                var avatar = new Border
                {
                    Width = 64,
                    Height = 64,
                    CornerRadius = new CornerRadius(32),
                    ClipToBounds = true,
                    Background = ConsoleThemeHelper.RaisedBrush,
                    Child = new Grid { Children = { initialsText, avatarImg } }
                };

                var sub = !string.IsNullOrWhiteSpace(captured.GameTitle) ? $"Playing {captured.GameTitle}" : (!string.IsNullOrWhiteSpace(captured.ActivityText) ? captured.ActivityText : captured.Availability.ToString());
                var card = new Border
                {
                    Width = 340,
                    Height = 116,
                    CornerRadius = new CornerRadius(0),
                    Background = ConsoleThemeHelper.SurfaceBrush,
                    BorderBrush = ConsoleThemeHelper.LineBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 12),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                        ColumnSpacing = 14,
                        Children =
                        {
                            new Grid
                            {
                                Width = 68,
                                Height = 68,
                                VerticalAlignment = VerticalAlignment.Center,
                                Children =
                                {
                                    avatar,
                                    new Border
                                    {
                                        Width = 14,
                                        Height = 14,
                                        CornerRadius = new CornerRadius(7),
                                        Background = dotColor,
                                        BorderBrush = ConsoleThemeHelper.SurfaceBrush,
                                        BorderThickness = new Thickness(2),
                                        HorizontalAlignment = HorizontalAlignment.Right,
                                        VerticalAlignment = VerticalAlignment.Bottom
                                    }
                                }
                            },
                            new StackPanel
                            {
                                [Grid.ColumnProperty] = 1,
                                VerticalAlignment = VerticalAlignment.Center,
                                Spacing = 4,
                                Children =
                                {
                                    new TextBlock { Text = captured.Name, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new TextBlock { Text = sub, FontSize = 14, Foreground = captured.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing ? ConsoleThemeHelper.SuccessBrush : ConsoleThemeHelper.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                                    new TextBlock { Text = string.Join(" · ", captured.Providers), FontSize = 12, Foreground = ConsoleThemeHelper.MutedBrush }
                                }
                            }
                        }
                    }
                };
                if (!string.IsNullOrWhiteSpace(captured.AvatarPath))
                {
                    ConsoleViewportMediaLoader.AttachLazyImage(
                        avatarImg,
                        card,
                        [captured.AvatarPath],
                        decodeWidth: 128,
                        onLoaded: loaded => initialsText.IsVisible = !loaded,
                        lifetimeToken: _lifetime.Token);
                }
                card.PointerPressed += (_, _) =>
                {
                    if (captured.LinkedGameId is { } gid && _games.FirstOrDefault(g => g.Id == gid) is { } linked)
                    {
                        _activeHomeSubPage = null;
                        OpenGamePage(linked);
                    }
                };
                wrap.Children.Add(card);
            }
            body.Children.Add(wrap);
        }

        AddFriendsGroup("In-Game", filtered.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Playing));
        AddFriendsGroup("Online", filtered.Where(f => f.Availability is LaunchLess.Desktop.Models.Friends.FriendAvailability.Online or LaunchLess.Desktop.Models.Friends.FriendAvailability.Away));
        AddFriendsGroup("Offline", filtered.Where(f => f.Availability == LaunchLess.Desktop.Models.Friends.FriendAvailability.Offline).Take(40));

        return new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = body };
    }

    private bool HandleHomeDirectionalInput(GamepadNavigationAction action)
    {
        if (ActiveSection != ConsoleSection.Home || _activeHomeSubPage is not null || !_homeRailBuilt || _homeRailEntries.Count == 0)
            return false;

        var onUtilityTile = _homeRailEntries[_homeRailIndex].UtilityKind.HasValue;

        switch (_homeFocusZone)
        {
            case HomeFocusZone.Rail:
                if (action == GamepadNavigationAction.Up)
                    return EnterTopHeaderFocus(ConsoleSection.Home);
                if (action == GamepadNavigationAction.Left) { MoveHomeRail(-1); return true; }
                if (action == GamepadNavigationAction.Right) { MoveHomeRail(1); return true; }
                if (action == GamepadNavigationAction.Down)
                {
                    if (onUtilityTile)
                    {
                        if (_homeUtilityCardBorders.Count > 0)
                        {
                            _homeFocusZone = HomeFocusZone.UtilityCards;
                            _homeUtilityCardIndex = Math.Clamp(_homeUtilityCardIndex, 0, _homeUtilityCardBorders.Count - 1);
                            _uiSounds.Play(UiSound.Navigate);
                            ApplyHomeSelectionVisuals(instant: false);
                            UpdateHomeSubFocusVisuals();
                            return true;
                        }
                    }
                    else if (_homeActionButtons.Count > 0)
                    {
                        _homeFocusZone = HomeFocusZone.Actions;
                        _homeActionIndex = 0;
                        _uiSounds.Play(UiSound.Navigate);
                        ApplyHomeSelectionVisuals(instant: false);
                        UpdateHomeSubFocusVisuals();
                        return true;
                    }
                }
                if (action == GamepadNavigationAction.Play)
                {
                    if (_homeRailEntries[_homeRailIndex].UtilityKind is { } kind)
                    {
                        ActivateHomeUtilityTile(kind);
                        return true;
                    }
                    if (_homeRailEntries[_homeRailIndex].Game is { } g)
                    {
                        _uiSounds.Play(UiSound.Confirm);
                        OpenGamePage(g);
                        return true;
                    }
                }
                return false;

            case HomeFocusZone.Actions:
                if (action == GamepadNavigationAction.Left)
                {
                    _homeActionIndex = Math.Clamp(_homeActionIndex - 1, 0, Math.Max(0, _homeActionButtons.Count - 1));
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Right)
                {
                    _homeActionIndex = Math.Clamp(_homeActionIndex + 1, 0, Math.Max(0, _homeActionButtons.Count - 1));
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Up)
                {
                    _homeFocusZone = HomeFocusZone.Rail;
                    SetHomeStripHidden(false);
                    _uiSounds.Play(UiSound.Navigate);
                    ApplyHomeSelectionVisuals(instant: false);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Down)
                {
                    if (_homeAchievementCard is not null)
                    {
                        _homeFocusZone = HomeFocusZone.Achievements;
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateHomeSubFocusVisuals();
                        return true;
                    }
                    if (_homeScreenshotBorders.Count > 0)
                    {
                        _homeFocusZone = HomeFocusZone.Screenshots;
                        _homeScreenshotIndex = Math.Clamp(_homeScreenshotIndex, 0, _homeScreenshotBorders.Count - 1);
                        SetHomeStripHidden(true);
                        _uiSounds.Play(UiSound.Navigate);
                        UpdateHomeSubFocusVisuals();
                        return true;
                    }
                }
                if (action == GamepadNavigationAction.Play && _homeActionIndex >= 0 && _homeActionIndex < _homeActionButtons.Count)
                {
                    _homeActionButtons[_homeActionIndex].RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    return true;
                }
                if (action == GamepadNavigationAction.Back)
                {
                    _homeFocusZone = HomeFocusZone.Rail;
                    SetHomeStripHidden(false);
                    _uiSounds.Play(UiSound.Back);
                    ApplyHomeSelectionVisuals(instant: false);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                return false;

            case HomeFocusZone.Achievements:
                if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Back)
                {
                    _homeFocusZone = HomeFocusZone.Actions;
                    SetHomeStripHidden(false);
                    _uiSounds.Play(action == GamepadNavigationAction.Back ? UiSound.Back : UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Down && _homeScreenshotBorders.Count > 0)
                {
                    _homeFocusZone = HomeFocusZone.Screenshots;
                    _homeScreenshotIndex = Math.Clamp(_homeScreenshotIndex, 0, _homeScreenshotBorders.Count - 1);
                    SetHomeStripHidden(true);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Play && _homeAchievementOpenAction is not null)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _homeAchievementOpenAction();
                    return true;
                }
                return false;

            case HomeFocusZone.Screenshots:
                if (action == GamepadNavigationAction.Left && _homeScreenshotBorders.Count > 0)
                {
                    _homeScreenshotIndex = Math.Clamp(_homeScreenshotIndex - 1, 0, _homeScreenshotBorders.Count - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Right && _homeScreenshotBorders.Count > 0)
                {
                    _homeScreenshotIndex = Math.Clamp(_homeScreenshotIndex + 1, 0, _homeScreenshotBorders.Count - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Back)
                {
                    _homeFocusZone = _homeAchievementCard is not null ? HomeFocusZone.Achievements : HomeFocusZone.Actions;
                    SetHomeStripHidden(false);
                    _uiSounds.Play(action == GamepadNavigationAction.Back ? UiSound.Back : UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Play && _homeScreenshotIndex >= 0 && _homeScreenshotIndex < _homeScreenshotEntries.Count)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    OpenScreenshotGalleryLightbox(_homeScreenshotEntries, _homeScreenshotIndex);
                    return true;
                }
                return false;

            case HomeFocusZone.UtilityCards:
                if (action == GamepadNavigationAction.Left && _homeUtilityCardBorders.Count > 0)
                {
                    _homeUtilityCardIndex = Math.Clamp(_homeUtilityCardIndex - 1, 0, _homeUtilityCardBorders.Count - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Right && _homeUtilityCardBorders.Count > 0)
                {
                    _homeUtilityCardIndex = Math.Clamp(_homeUtilityCardIndex + 1, 0, _homeUtilityCardBorders.Count - 1);
                    _uiSounds.Play(UiSound.Navigate);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Back)
                {
                    _homeFocusZone = HomeFocusZone.Rail;
                    _uiSounds.Play(action == GamepadNavigationAction.Back ? UiSound.Back : UiSound.Navigate);
                    ApplyHomeSelectionVisuals(instant: false);
                    UpdateHomeSubFocusVisuals();
                    return true;
                }
                if (action == GamepadNavigationAction.Play && _homeUtilityCardIndex >= 0 && _homeUtilityCardIndex < _homeUtilityCardActions.Count)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    _homeUtilityCardActions[_homeUtilityCardIndex]();
                    return true;
                }
                return false;
        }

        return false;
    }

    private void UpdateHomeSubFocusVisuals()
    {
        var focusBrush = ConsoleFocusWhiteBrush;
        for (var i = 0; i < _homeActionButtons.Count; i++)
        {
            var btn = _homeActionButtons[i];
            var focused = !_topHeaderFocused && _homeFocusZone == HomeFocusZone.Actions && i == _homeActionIndex;
            var isFav = Equals(btn.Tag, "home-favorite");
            btn.BorderBrush = focused
                ? focusBrush
                : (i == 0 || isFav ? Brushes.Transparent : ConsoleThemeHelper.LineBrush);
            btn.BorderThickness = new Thickness(focused ? 2.5 : (i == 0 || isFav ? 2 : 1));
        }

        if (_homeAchievementCard is not null)
        {
            var achFocused = !_topHeaderFocused && _homeFocusZone == HomeFocusZone.Achievements;
            _homeAchievementCard.BorderBrush = achFocused ? focusBrush : Brushes.Transparent;
        }

        for (var i = 0; i < _homeScreenshotBorders.Count; i++)
        {
            var focused = !_topHeaderFocused && _homeFocusZone == HomeFocusZone.Screenshots && i == _homeScreenshotIndex;
            _homeScreenshotBorders[i].BorderBrush = focused ? focusBrush : Brushes.Transparent;
            if (focused) _homeScreenshotBorders[i].BringIntoView();
        }

        for (var i = 0; i < _homeUtilityCardBorders.Count; i++)
        {
            var focused = !_topHeaderFocused && _homeFocusZone == HomeFocusZone.UtilityCards && i == _homeUtilityCardIndex;
            _homeUtilityCardBorders[i].BorderBrush = focused ? focusBrush : Brushes.Transparent;
            if (focused) _homeUtilityCardBorders[i].BringIntoView();
        }

        // Prevent a previously-focused action button (like Play / Open Store) from hijacking Enter when focus moves to Screenshots/Rail/Achievements!
        if (_homeFocusZone != HomeFocusZone.Actions && FocusManager?.GetFocusedElement() is Button)
            Focus();
    }

    private void OpenScreenshotGalleryLightbox(IReadOnlyList<(string Label, string Source, bool IsLocal)> entries, int startIndex)
    {
        if (entries.Count == 0) return;
        _lightboxGallery = entries;
        _lightboxGalleryIndex = Math.Clamp(startIndex, 0, entries.Count - 1);
        ShowCurrentLightboxGalleryItem();
    }

    private void StepLightboxGallery(int delta)
    {
        if (_lightboxGallery.Count <= 1) return;
        _lightboxGalleryIndex = (_lightboxGalleryIndex + delta + _lightboxGallery.Count) % _lightboxGallery.Count;
        _uiSounds.Play(UiSound.Navigate);
        ShowCurrentLightboxGalleryItem();
    }

    private void ShowCurrentLightboxGalleryItem()
    {
        if (_lightboxGalleryIndex < 0 || _lightboxGalleryIndex >= _lightboxGallery.Count) return;
        var item = _lightboxGallery[_lightboxGalleryIndex];
        ShowImageLightbox(item.Label, item.Source);
    }

    // ==================== Windows-Matching Floating Icon Rail Quick Menu + Anchored Flyouts ====================

    private Grid BuildConsoleQuickMenuOverlay()
    {
        _consoleQuickMenuItemsHost = new UniformGrid
        {
            Columns = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        _quickMenuFlyoutHost = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 148, 0),
            MaxWidth = 420,
            MinWidth = 340,
            Background = ConsoleThemeHelper.CanvasBrush,
            BorderBrush = ConsoleThemeHelper.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(20, 18)
        };

        var railHost = new Border
        {
            Width = 112,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 58, 30, 18),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Child = _consoleQuickMenuItemsHost
        };

        // Windows RadialGradientBrush vignette backdrop (exact stops from ControllerWindow.QuickMenu.cs)
        var overlay = new Grid
        {
            IsVisible = false,
            Background = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.48, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.72, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.78, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(48, 0, 0, 0), 0.0),
                    new GradientStop(Color.FromArgb(92, 0, 0, 0), 0.48),
                    new GradientStop(Color.FromArgb(160, 0, 0, 0), 0.78),
                    new GradientStop(Color.FromArgb(220, 0, 0, 0), 1.0)
                ]
            },
            Children = { _quickMenuFlyoutHost, railHost }
        };
        overlay.PointerPressed += (_, args) =>
        {
            if (args.Source == overlay) CloseConsoleQuickMenu();
        };
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        overlay.SizeChanged += (_, _) => PositionQuickMenuRail();
        _quickMenuEntranceTimer.Tick += (_, _) => UpdateQuickMenuEntrance();
        _consoleQuickMenuRail = railHost;
        _consoleQuickMenuOverlay = overlay;
        return overlay;
    }

    private void OpenConsoleQuickMenu()
    {
        ClearTopHeaderFocus();
        if (_consoleQuickMenuOverlay is null || _consoleQuickMenuItemsHost is null) return;
        if (_consoleQuickMenuOverlay.IsVisible)
        {
            CloseConsoleQuickMenu();
            return;
        }
        _uiSounds.Play(UiSound.OpenPanel);
        _consoleQuickMenuItemsHost.Children.Clear();
        _consoleQuickMenuItems.Clear();
        _quickMenuCaptions.Clear();
        _quickMenuActiveFlyout = null;
        if (_quickMenuFlyoutHost is not null) _quickMenuFlyoutHost.IsVisible = false;

        var activeProfile = _profiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.Ordinal))
            ?? _profiles.FirstOrDefault();

        var itemHeight = Math.Max(1, ClientSize.Height - 110) / 10;
        var ringSize = Math.Clamp(itemHeight - 26, 42, 62);

        void AddRailIcon(string label, string iconData, Action action, bool isFlyout = false, Control? customIcon = null)
        {
            var idx = _consoleQuickMenuItems.Count;
            var iconVisual = customIcon ?? ConsoleThemeHelper.MakeIcon(iconData, 24, ConsoleThemeHelper.TextBrush, 1.6);

            var ring = new Border
            {
                Width = ringSize,
                Height = ringSize,
                CornerRadius = new CornerRadius(ringSize / 2.0),
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1.2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
                RenderTransform = new ScaleTransform(1.0, 1.0),
                Child = iconVisual
            };

            var caption = new TextBlock
            {
                Text = label,
                FontSize = 13.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ConsoleThemeHelper.TextBrush,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 112,
                Margin = new Thickness(0, 4, 0, 0),
                Opacity = 0.0
            };

            Action invoke = () =>
            {
                if (!isFlyout) CloseConsoleQuickMenu(silent: true);
                action();
            };

            var hitArea = new Border
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Focusable = true,
                RenderTransform = new TranslateTransform(),
                Child = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { ring, caption }
                }
            };
            ToolTip.SetTip(hitArea, label);
            hitArea.PointerEntered += (_, _) =>
            {
                _consoleQuickMenuSelectedIndex = idx;
                UpdateConsoleQuickMenuFocus();
            };
            hitArea.PointerPressed += (_, e) =>
            {
                _consoleQuickMenuSelectedIndex = idx;
                UpdateConsoleQuickMenuFocus();
                invoke();
                e.Handled = true;
            };

            _consoleQuickMenuItems.Add((hitArea, ring, caption, invoke));
            _quickMenuCaptions.Add(caption);
            _consoleQuickMenuItemsHost.Children.Add(hitArea);
        }

        // Profile icon: circular user avatar when available, matching Windows ProfileAvatarIcon
        Control profileAvatarIcon;
        if (!string.IsNullOrWhiteSpace(activeProfile?.AvatarPath) && File.Exists(activeProfile.AvatarPath))
        {
            var avatarImg = new Image { Stretch = Stretch.UniformToFill };
            AvaloniaArtworkCache.LoadIntoImage(avatarImg, [activeProfile.AvatarPath], 96, null, _lifetime.Token);
            profileAvatarIcon = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                ClipToBounds = true,
                Background = ConsoleThemeHelper.RaisedBrush,
                Child = avatarImg
            };
        }
        else
        {
            profileAvatarIcon = ConsoleThemeHelper.MakeIcon(ConsoleThemeHelper.IconProfile, 24, ConsoleThemeHelper.TextBrush, 1.6);
        }

        // Exact Windows ControllerWindow.QuickMenu.cs right-rail items & order
        AddRailIcon(Loc.T("UiProfile", "Profile"), ConsoleThemeHelper.IconProfile, () => NavigateToSection((int)ConsoleSection.Profile), customIcon: profileAvatarIcon);
        AddRailIcon(Loc.T("ConsoleEditProfile", "Edit profile"), ConsoleThemeHelper.IconEdit, () => { CloseConsoleQuickMenu(silent: true); _ = OpenConsoleProfileEditorAsync(quickThemeOnly: false); });
        AddRailIcon(Loc.T("QuickSwitchProfile", "Switch profile"), ConsoleThemeHelper.IconSwitchProfile, () => ToggleQuickMenuFlyout("switch-profile"), isFlyout: true);
        AddRailIcon(Loc.T("UiConnections", "Connections"), ConsoleThemeHelper.IconConnections, () => NavigateToSection((int)ConsoleSection.Connections));
        AddRailIcon(Loc.T("UiSettings", "Settings"), ConsoleThemeHelper.IconSettings, () => NavigateToSection((int)ConsoleSection.Settings));
        AddRailIcon("Device", ConsoleThemeHelper.IconSpeedtest, () => ToggleQuickMenuFlyout("device"), isFlyout: true);
        AddRailIcon("Sound", ConsoleThemeHelper.IconSound, () => ToggleQuickMenuFlyout("sound"), isFlyout: true);
        AddRailIcon("Music", ConsoleThemeHelper.IconMusic, () => { CloseConsoleQuickMenu(silent: true); OpenQuickMusic(); });
        AddRailIcon(Loc.T("UiReturnToDesktop", "Desktop"), ConsoleThemeHelper.IconDesktop, RequestExitToDesktop);
        AddRailIcon("Power", ConsoleThemeHelper.IconPower, () => ToggleQuickMenuFlyout("power"), isFlyout: true);

        _consoleQuickMenuSelectedIndex = 0;
        _quickMenuOpenedAt = Stopwatch.GetTimestamp();
        UpdateQuickMenuEntrance();
        _consoleQuickMenuOverlay.IsVisible = true;
        PositionQuickMenuRail();
        if (!_accessibility.ReducedMotion) _quickMenuEntranceTimer.Start();
        UpdateConsoleQuickMenuFocus();
    }

    private void PositionQuickMenuRail()
    {
        if (_consoleQuickMenuRail is not { } rail || ClientSize.Width <= 0) return;
        var railWidth = Math.Clamp(ClientSize.Width / 14, 96, 128);
        var button = _consoleQuickMenuButton;
        var anchor = button is { IsEffectivelyVisible: true }
            ? button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height), this)
            : null;
        var x = anchor?.X ?? ClientSize.Width - 64;
        var y = Math.Clamp((anchor?.Y ?? 58) + 14, 18, Math.Max(18, ClientSize.Height - 120));
        var right = Math.Max(18, ClientSize.Width - x - railWidth / 2);
        rail.Width = railWidth;
        rail.Margin = new Thickness(0, y, right, 18);
        if (_quickMenuFlyoutHost is { } flyout)
            flyout.Margin = new Thickness(0, 0, right + railWidth + 8, 0);
    }

    private void UpdateQuickMenuEntrance()
    {
        var elapsed = Stopwatch.GetElapsedTime(_quickMenuOpenedAt).TotalMilliseconds;
        var finished = true;
        for (var index = 0; index < _consoleQuickMenuItems.Count; index++)
        {
            var item = _consoleQuickMenuItems[index].HitArea;
            var progress = _accessibility.ReducedMotion ? 1 : Math.Clamp((elapsed - index * 58) / 190, 0, 1);
            var eased = 1 - (Math.Exp(5 * (1 - progress)) - 1) / (Math.Exp(5) - 1);
            item.Opacity = eased;
            ((TranslateTransform)item.RenderTransform!).Y = -12 * (1 - eased);
            finished &= progress == 1;
        }
        if (finished) _quickMenuEntranceTimer.Stop();
    }

    private void ToggleQuickMenuFlyout(string key)
    {
        if (_quickMenuFlyoutHost is null) return;
        if (_quickMenuActiveFlyout == key && _quickMenuFlyoutHost.IsVisible)
        {
            _quickMenuFlyoutHost.IsVisible = false;
            _quickMenuActiveFlyout = null;
            return;
        }
        _quickMenuActiveFlyout = key;
        _quickMenuFlyoutHost.Background = ConsoleThemeHelper.CanvasBrush;
        _quickMenuFlyoutHost.BorderBrush = ConsoleThemeHelper.LineBrush;
        _quickMenuFlyoutHost.Child = key switch
        {
            "switch-profile" => BuildQuickMenuSwitchProfileFlyout(),
            "device" => BuildQuickMenuDeviceFlyout(),
            "sound" => BuildQuickMenuSoundFlyout(),
            "power" => BuildQuickMenuPowerFlyout(),
            _ => null
        };
        _quickMenuFlyoutHost.IsVisible = true;
        _uiSounds.Play(UiSound.OpenPanel);
    }

    private Control BuildQuickMenuSwitchProfileFlyout()
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = Loc.T("QuickSwitchProfile", "Switch profile"),
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = ConsoleThemeHelper.TextBrush,
            Margin = new Thickness(0, 0, 0, 4)
        });

        var activeProfile = _profiles.FirstOrDefault(p => string.Equals(p.Id, _activeProfileId, StringComparison.Ordinal))
            ?? _profiles.FirstOrDefault();

        if (_profiles.Count == 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "No local profiles found.",
                FontSize = 15,
                Foreground = ConsoleThemeHelper.MutedBrush
            });
        }
        else
        {
            foreach (var prof in _profiles)
            {
                var captured = prof;
                var isCur = string.Equals(captured.Id, activeProfile?.Id, StringComparison.Ordinal);
                var label = isCur ? $"{captured.Name} (Active)" : captured.Name;
                stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton(
                    label,
                    () =>
                    {
                        CloseConsoleQuickMenu(silent: true);
                        if (!isCur) SwitchProfileRequested?.Invoke(captured.Id);
                    },
                    primary: isCur,
                    iconData: ConsoleThemeHelper.IconProfile,
                    minHeight: 48,
                    fontSize: 15));
            }
        }

        return stack;
    }

    private Control BuildQuickMenuDeviceFlyout()
    {
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(new TextBlock { Text = "Device", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });

        var brightRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        brightRow.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Brightness −10%", () => _ = AdjustBrightnessAsync(-10), minHeight: 44, fontSize: 14));
        brightRow.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Brightness +10%", () => _ = AdjustBrightnessAsync(10), minHeight: 44, fontSize: 14));
        stack.Children.Add(new TextBlock { Text = "Display brightness", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush });
        stack.Children.Add(brightRow);

        stack.Children.Add(new TextBlock { Text = "Power profile", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush, Margin = new Thickness(0, 4, 0, 0) });
        var powerProfileRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var (id, label) in new[] { ("power-saver", "Saver"), ("balanced", "Balanced"), ("performance", "Performance") })
        {
            var pid = id;
            powerProfileRow.Children.Add(ConsoleThemeHelper.MakeConsoleButton(label, () => { if (_quickControls is not null) _ = _quickControls.SetPowerProfileAsync(pid, _lifetime.Token); }, minHeight: 40, fontSize: 13));
        }
        stack.Children.Add(powerProfileRow);

        stack.Children.Add(new TextBlock { Text = "System & display", FontSize = 14, Foreground = ConsoleThemeHelper.MutedBrush, Margin = new Thickness(0, 4, 0, 0) });
        stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Display & Resolution Settings", () => { CloseConsoleQuickMenu(silent: true); OpenConsoleSettingsCategory("display"); }, iconData: ConsoleThemeHelper.IconDevice, minHeight: 46, fontSize: 15));
        stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Start Idle Slideshow", () => { CloseConsoleQuickMenu(silent: true); TriggerIdleScreen(); }, iconData: ConsoleThemeHelper.IconMedia, minHeight: 46, fontSize: 15));
        return stack;
    }

    private async Task AdjustBrightnessAsync(int deltaPercent)
    {
        if (_quickControls is null) return;
        try
        {
            var cur = await _quickControls.GetBrightnessPercentAsync(_lifetime.Token);
            if (cur is { } current)
                await _quickControls.SetBrightnessPercentAsync(Math.Clamp(current + deltaPercent, 5, 100), _lifetime.Token);
        }
        catch { }
    }

    private Control BuildQuickMenuSoundFlyout()
    {
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(new TextBlock { Text = "Sound", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush });

        var volLabel = new TextBlock { Text = "System volume", FontSize = 15, Foreground = ConsoleThemeHelper.MutedBrush };
        var volSlider = new Slider { Minimum = 0, Maximum = 100, Value = 75, Width = 300 };
        var uiSoundsLabel = new TextBlock { Text = _uiSounds.Enabled ? "UI sound effects: On" : "UI sound effects: Off", FontSize = 15, Foreground = ConsoleThemeHelper.TextBrush };

        if (_quickControls is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var state = await _quickControls.ReadVolumeAsync(_lifetime.Token);
                    if (state is { } s)
                    {
                        var pct = (int)Math.Round(s.Volume * 100);
                        Dispatcher.UIThread.Post(() =>
                        {
                            volSlider.Value = Math.Clamp(pct, 0, 100);
                            volLabel.Text = $"System volume: {pct}%{(s.IsMuted ? " (Muted)" : "")}";
                        });
                    }
                }
                catch { }
            });
        }

        volSlider.ValueChanged += (_, args) =>
        {
            var pct = (int)Math.Round(args.NewValue);
            volLabel.Text = $"System volume: {pct}%";
            if (_quickControls is not null) _ = _quickControls.SetVolumeAsync(pct / 100.0, _lifetime.Token);
        };

        var toggleUiSound = ConsoleThemeHelper.MakeConsoleButton(_uiSounds.Enabled ? "Mute UI sounds" : "Enable UI sounds", () =>
        {
            _uiSounds.Enabled = !_uiSounds.Enabled;
            uiSoundsLabel.Text = _uiSounds.Enabled ? "UI sound effects: On" : "UI sound effects: Off";
            _ = _store.SetPreferenceAsync("audio.ui.enabled", _uiSounds.Enabled ? "true" : "false", _lifetime.Token);
            ToggleQuickMenuFlyout("sound");
            ToggleQuickMenuFlyout("sound");
        }, iconData: _uiSounds.Enabled ? ConsoleThemeHelper.IconSound : ConsoleThemeHelper.IconMute, minHeight: 46, fontSize: 15);

        stack.Children.Add(volLabel);
        stack.Children.Add(volSlider);
        stack.Children.Add(uiSoundsLabel);
        stack.Children.Add(toggleUiSound);
        return stack;
    }

    private Control BuildQuickMenuPowerFlyout()
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock { Text = "Power", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = ConsoleThemeHelper.TextBrush, Margin = new Thickness(0, 0, 0, 4) });
        stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Sleep / Suspend", () => { CloseConsoleQuickMenu(silent: true); if (_quickControls is not null) _ = _quickControls.PerformPowerActionAsync(LinuxPowerAction.Suspend, _lifetime.Token); }, iconData: ConsoleThemeHelper.IconPower, minHeight: 52, fontSize: 16));
        stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Restart", () => { CloseConsoleQuickMenu(silent: true); if (_quickControls is not null) _ = _quickControls.PerformPowerActionAsync(LinuxPowerAction.Reboot, _lifetime.Token); }, iconData: ConsoleThemeHelper.IconRefresh, minHeight: 52, fontSize: 16));
        stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton("Shut down", () => { CloseConsoleQuickMenu(silent: true); if (_quickControls is not null) _ = _quickControls.PerformPowerActionAsync(LinuxPowerAction.PowerOff, _lifetime.Token); }, iconData: ConsoleThemeHelper.IconPower, minHeight: 52, fontSize: 16));
        stack.Children.Add(ConsoleThemeHelper.MakeConsoleButton(Loc.T("UiReturnToDesktop", "Return to Desktop"), () => { CloseConsoleQuickMenu(silent: true); RequestExitToDesktop(); }, primary: true, iconData: ConsoleThemeHelper.IconDesktop, minHeight: 52, fontSize: 16));
        return stack;
    }

    private void CloseConsoleQuickMenu(bool silent = false)
    {
        if (_consoleQuickMenuOverlay is null || !_consoleQuickMenuOverlay.IsVisible) return;
        _quickMenuEntranceTimer.Stop();
        _consoleQuickMenuOverlay.IsVisible = false;
        _quickMenuActiveFlyout = null;
        if (_quickMenuFlyoutHost is not null) _quickMenuFlyoutHost.IsVisible = false;
        if (!silent)
        {
            _consoleQuickMenuButton?.Focus();
            _uiSounds.Play(UiSound.Back);
        }
    }

    private bool HandleConsoleQuickMenuGamepad(GamepadNavigationAction action)
    {
        if (_consoleQuickMenuOverlay is not { IsVisible: true }) return false;
        switch (action)
        {
            case GamepadNavigationAction.Back or GamepadNavigationAction.QuickMenu or GamepadNavigationAction.Overlay:
                if (_quickMenuFlyoutHost is { IsVisible: true })
                {
                    _quickMenuFlyoutHost.IsVisible = false;
                    _quickMenuActiveFlyout = null;
                    _uiSounds.Play(UiSound.Back);
                }
                else
                {
                    CloseConsoleQuickMenu();
                }
                return true;
            case GamepadNavigationAction.Up:
                _consoleQuickMenuSelectedIndex = (_consoleQuickMenuSelectedIndex - 1 + _consoleQuickMenuItems.Count) % Math.Max(1, _consoleQuickMenuItems.Count);
                _uiSounds.Play(UiSound.Navigate);
                UpdateConsoleQuickMenuFocus();
                return true;
            case GamepadNavigationAction.Down:
                _consoleQuickMenuSelectedIndex = (_consoleQuickMenuSelectedIndex + 1) % Math.Max(1, _consoleQuickMenuItems.Count);
                _uiSounds.Play(UiSound.Navigate);
                UpdateConsoleQuickMenuFocus();
                return true;
            case GamepadNavigationAction.Play:
                if (_consoleQuickMenuSelectedIndex >= 0 && _consoleQuickMenuSelectedIndex < _consoleQuickMenuItems.Count)
                {
                    _consoleQuickMenuItems[_consoleQuickMenuSelectedIndex].Invoke();
                }
                return true;
        }
        return true;
    }

    private void UpdateConsoleQuickMenuFocus()
    {
        for (var i = 0; i < _consoleQuickMenuItems.Count; i++)
        {
            var sel = i == _consoleQuickMenuSelectedIndex;
            var (hitArea, ring, caption, _) = _consoleQuickMenuItems[i];
            ring.BorderBrush = sel ? ConsoleThemeHelper.TextBrush : Brushes.Transparent;
            ring.BorderThickness = new Thickness(sel ? 1.5 : 0);
            ring.Background = sel ? HomeQuickMenuHighlightBrush : Brushes.Transparent;
            if (ring.RenderTransform is ScaleTransform st)
            {
                st.ScaleX = sel ? 1.12 : 1.0;
                st.ScaleY = sel ? 1.12 : 1.0;
            }
            else
            {
                ring.RenderTransform = new ScaleTransform(sel ? 1.12 : 1.0, sel ? 1.12 : 1.0);
            }
            caption.Opacity = sel ? 1.0 : 0.0;
            if (sel) hitArea.Focus();
        }
    }
}
