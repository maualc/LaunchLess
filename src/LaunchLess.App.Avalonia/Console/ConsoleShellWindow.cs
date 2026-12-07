using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed record ConsoleAccessibilitySettings(double TextScale = 1.0, bool HighContrast = false, bool ReducedMotion = false);

/// <summary>
/// Dedicated fullscreen Console Mode shell with controller-first spatial navigation, SDL3 gamepad polling,
/// dynamic button glyphs, right-stick VirtualPointer click dispatch, ConsoleEntryAnimation, ProfileEntry,
/// HomeStrip/HomeTiles, SurpriseWheel, ConsoleGamePage, Trophies, Offers, Downloads, Connections, Captures,
/// Profile, Settings, ConsoleIdleScreen with capture slides, and GameLaunchScene.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ConsoleShellWindow : Window
{
    public enum ConsoleSection { Home, Library, GamePage, Trophies, Offers, Downloads, Connections, Captures, Profile, Settings }

    private static readonly ConsoleSection[] Sections =
    [
        ConsoleSection.Home, ConsoleSection.Library, ConsoleSection.GamePage, ConsoleSection.Trophies,
        ConsoleSection.Offers, ConsoleSection.Downloads, ConsoleSection.Connections,
        ConsoleSection.Captures, ConsoleSection.Profile, ConsoleSection.Settings
    ];

    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly LinuxUiSoundPlayer _uiSounds;
    private readonly StackPanel _tabBar;
    private readonly ContentControl _sectionHost;
    private readonly TextBlock _glyphHintBar;
    private readonly ConsoleSearchPanel _virtualKeyboard;
    private readonly ConsoleIdleScreen _idleScreen;
    private readonly GameLaunchScene _launchScene;
    private readonly VirtualPointerOverlay _virtualPointer;
    private readonly VideoSurface _trailerBackdrop;
    private readonly SurpriseWheelView _surpriseWheel;
    private readonly Border _entryBanner;
    private readonly DispatcherTimer _idleWatch = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _gamepadTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly List<Button> _tabButtons = [];
    private SdlGamepadNavigation? _gamepad;
    private bool _gamepadBaseline = true;
    private IReadOnlyList<Game> _games = [];
    private IReadOnlyList<Game> _filteredGames = [];
    private IReadOnlyDictionary<long, (int Unlocked, int Total, double Percent)> _achievementSummaries = new Dictionary<long, (int Unlocked, int Total, double Percent)>();
    private IReadOnlyList<LocalProfileInfo> _profiles = [];
    private string? _activeProfileId;
    private string _librarySearchQuery = "";
    private bool _libraryFavoritesOnly;
    private Game? _selectedGame;
    private int _selectedIndex;
    private int _activeSectionIndex;
    private DateTimeOffset _lastInputAt = DateTimeOffset.UtcNow;
    private GamepadGlyphSet _glyphs = GamepadGlyphSet.For(GamepadGlyphFamily.Xbox);
    private ConsoleAccessibilitySettings _accessibility = new();

    public event Action<Game>? PlayGameRequested;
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

    public ConsoleShellWindow(LibraryStore store, XdgPlatformPaths paths)
    {
        _store = store;
        _paths = paths;
        _uiSounds = new LinuxUiSoundPlayer(paths.CacheDirectory);

        Title = "LaunchLess Console";
        Width = 1280;
        Height = 720;
        WindowState = WindowState.FullScreen;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _trailerBackdrop = new VideoSurface { MuteAndLoop = true, IsVisible = false, IsHitTestVisible = false, Opacity = 0.25 };
        _tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        for (var i = 0; i < Sections.Length; i++)
        {
            var idx = i;
            var btn = new Button { Content = Sections[i].ToString(), Padding = new Thickness(14, 8) };
            btn.Click += (_, _) => NavigateToSection(idx);
            _tabButtons.Add(btn);
            _tabBar.Children.Add(btn);
        }

        var desktopBtn = new Button { Content = "Desktop", Padding = new Thickness(12, 8) };
        desktopBtn.Click += (_, _) => { ReturnToDesktopRequested?.Invoke(); Close(); };
        var quickBtn = new Button { Content = "Quick Menu", Classes = { "accent" }, Padding = new Thickness(12, 8) };
        quickBtn.Click += (_, _) => QuickMenuRequested?.Invoke();

        var header = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(200, 18, 21, 28)),
            Padding = new Thickness(28, 14),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 20,
                Children =
                {
                    new TextBlock { Text = "LaunchLess", FontSize = 22, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center },
                    new ScrollViewer { [Grid.ColumnProperty] = 1, HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = _tabBar },
                    new StackPanel { [Grid.ColumnProperty] = 2, Orientation = Orientation.Horizontal, Spacing = 8, Children = { quickBtn, desktopBtn } }
                }
            }
        };

        _sectionHost = new ContentControl { Margin = new Thickness(32, 22) };
        _glyphHintBar = new TextBlock { FontSize = 14, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center };
        var footer = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 21, 28)),
            Padding = new Thickness(28, 12),
            Child = _glyphHintBar
        };

        _surpriseWheel = new SurpriseWheelView();
        _surpriseWheel.PlayRequested += game => PlayGameRequested?.Invoke(game);
        _surpriseWheel.TickSoundRequested += () => _uiSounds.Play(UiSound.Navigate);

        _virtualKeyboard = new ConsoleSearchPanel { IsVisible = false };
        _virtualKeyboard.Closed += submitted =>
        {
            _virtualKeyboard.IsVisible = false;
            if (submitted is not null)
            {
                _librarySearchQuery = submitted.Trim();
                ApplyLibraryFilter();
                if (ActiveSection != ConsoleSection.Library)
                    NavigateToSection((int)ConsoleSection.Library);
                else
                    RenderActiveSection();
            }
        };

        _idleScreen = new ConsoleIdleScreen();
        _launchScene = new GameLaunchScene();
        _virtualPointer = new VirtualPointerOverlay();

        // ConsoleEntryAnimation banner
        _entryBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(235, 12, 15, 22)),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = "LaunchLess Console", FontSize = 42, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center },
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
        root.Children.Add(_trailerBackdrop);
        root.Children.Add(shellGrid);
        root.Children.Add(_virtualKeyboard);
        root.Children.Add(_launchScene);
        root.Children.Add(_idleScreen);
        root.Children.Add(_entryBanner);
        root.Children.Add(_virtualPointer);
        Content = root;

        UpdateGlyphBar();
        KeyDown += OnShellKeyDown;
        PointerMoved += (_, _) => NoteUserActivity();
        _idleWatch.Tick += (_, _) => CheckIdle();
        _gamepadTimer.Tick += PollGamepad;
        Activated += (_, _) => _gamepadBaseline = true;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _idleWatch.Start();
        _gamepad = SdlGamepadNavigation.TryOpen();
        if (_gamepad is not null)
        {
            UpdateGlyphFamily(_gamepad.CurrentGlyphFamily);
            _gamepadTimer.Start();
        }
        await LoadAccessibilityAsync();
        await ReloadLibraryAsync();
        PlayConsoleEntryAnimation();
        NavigateToSection(0);
    }

    protected override void OnClosed(EventArgs e)
    {
        _idleWatch.Stop();
        _gamepadTimer.Stop();
        _gamepad?.Dispose();
        _gamepad = null;
        _uiSounds.Dispose();
        base.OnClosed(e);
    }

    private void PlayConsoleEntryAnimation()
    {
        if (_accessibility.ReducedMotion) return;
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

    private async Task LoadAccessibilityAsync()
    {
        try
        {
            var prefs = await _store.GetAllPreferencesAsync();
            var rawScale = prefs.GetValueOrDefault("console.accessibility.textScale")
                ?? prefs.GetValueOrDefault("desktop.accessibility.textScale");
            var scale = 1.0;
            if (double.TryParse(rawScale, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
                scale = parsed > 3 ? parsed / 100d : parsed;
            ApplyAccessibility(new ConsoleAccessibilitySettings(
                Math.Clamp(scale, 0.85, 1.5),
                string.Equals(prefs.GetValueOrDefault("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase),
                string.Equals(prefs.GetValueOrDefault("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase)));
        }
        catch { }
    }

    public void ApplyAccessibility(ConsoleAccessibilitySettings settings)
    {
        _accessibility = settings;
        FontSize = Math.Round(15 * Math.Clamp(settings.TextScale, 0.85, 1.5), 1);
        Classes.Set("high-contrast", settings.HighContrast);
        Classes.Set("reduced-motion", settings.ReducedMotion);
    }

    private void PollGamepad(object? sender, EventArgs e)
    {
        if (!IsActive || _gamepad is null) return;
        if (_gamepad.CurrentGlyphFamily != _glyphs.Family)
            UpdateGlyphFamily(_gamepad.CurrentGlyphFamily);

        var (rx, ry) = _gamepad.ReadRightStick();
        if (Math.Abs(rx) > 0.01f || Math.Abs(ry) > 0.01f)
            MoveVirtualPointer(rx * 14, ry * 14);

        var action = _gamepad.Poll(_gamepadBaseline);
        _gamepadBaseline = false;
        if (action is { } input) HandleGamepad(input);
    }

    public async Task ReloadLibraryAsync()
    {
        _games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        try { _achievementSummaries = await _store.GetAchievementCardSummariesAsync(); }
        catch { _achievementSummaries = new Dictionary<long, (int Unlocked, int Total, double Percent)>(); }
        if (_store.Profiles is { } directory)
        {
            try
            {
                _profiles = await directory.GetProfilesAsync();
                _activeProfileId = await directory.GetActiveProfileIdAsync();
            }
            catch { }
        }
        ApplyLibraryFilter();
        if (_filteredGames.Count > 0 && _selectedGame is null)
            _selectedGame = _filteredGames[0];
        _surpriseWheel.SetPool(_games);
        RenderActiveSection();
    }

    private void ApplyLibraryFilter()
    {
        IEnumerable<Game> seq = _games;
        if (_libraryFavoritesOnly) seq = seq.Where(g => g.IsFavorite);
        if (!string.IsNullOrWhiteSpace(_librarySearchQuery))
            seq = seq.Where(g => g.Title.Contains(_librarySearchQuery, StringComparison.OrdinalIgnoreCase));
        _filteredGames = seq.ToArray();
        if (_filteredGames.Count > 0)
        {
            _selectedIndex = Math.Clamp(_selectedIndex, 0, _filteredGames.Count - 1);
            _selectedGame = _filteredGames[_selectedIndex];
        }
    }

    public void UpdateGlyphFamily(GamepadGlyphFamily family)
    {
        _glyphs = GamepadGlyphSet.For(family);
        UpdateGlyphBar();
    }

    public void ShowGameLaunchScene(string title, string stage, string? coverPath = null) =>
        _launchScene.ShowLaunching(title, stage, coverPath);

    public void HideGameLaunchScene() => _launchScene.Hide();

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
        _virtualPointer.MoveBy(dx, dy, Bounds.Size);
    }

    public void TriggerIdleScreen(IReadOnlyList<string>? slidePaths = null)
    {
        var slides = slidePaths ?? DiscoverIdleSlides();
        _idleScreen.Activate(slides);
    }

    private IReadOnlyList<string> DiscoverIdleSlides()
    {
        var result = new List<string>();
        foreach (var g in _games)
        {
            if (!string.IsNullOrWhiteSpace(g.CoverPath) && File.Exists(g.CoverPath))
                result.Add(g.CoverPath);
            if (result.Count >= 12) break;
        }
        if (result.Count < 12)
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
                if (result.Count >= 16) break;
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
            return;
        }
        if (_virtualKeyboard.IsVisible)
        {
            _virtualKeyboard.HandleGamepad(action);
            return;
        }
        if (_virtualPointer.IsVisible && action == GamepadNavigationAction.Play)
        {
            if (_virtualPointer.TryClickUnderPointer(this))
            {
                _uiSounds.Play(UiSound.Confirm);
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
                MoveSelection(-4);
                break;
            case GamepadNavigationAction.Down:
                MoveSelection(4);
                break;
            case GamepadNavigationAction.PageUp:
                MoveSelection(-8);
                break;
            case GamepadNavigationAction.PageDown:
                MoveSelection(8);
                break;
            case GamepadNavigationAction.Play:
                _uiSounds.Play(UiSound.Confirm);
                if (ActiveSection == ConsoleSection.Home && _selectedGame is not null)
                    NavigateToSection((int)ConsoleSection.GamePage);
                else if (ActiveSection == ConsoleSection.GamePage && _selectedGame is { } game)
                    PlayGameRequested?.Invoke(game);
                else if (ActiveSection == ConsoleSection.Library && _selectedGame is not null)
                    NavigateToSection((int)ConsoleSection.GamePage);
                break;
            case GamepadNavigationAction.Back:
                _uiSounds.Play(UiSound.Back);
                if (_virtualPointer.IsVisible) { _virtualPointer.Hide(); break; }
                if (ActiveSection != ConsoleSection.Home) NavigateToSection((int)ConsoleSection.Home);
                else { ReturnToDesktopRequested?.Invoke(); Close(); }
                break;
            case GamepadNavigationAction.Search:
                _virtualKeyboard.Open(_librarySearchQuery, "Search Console library");
                break;
            case GamepadNavigationAction.QuickMenu:
            case GamepadNavigationAction.Overlay:
                QuickMenuRequested?.Invoke();
                break;
        }
    }

    private void NavigateToSection(int index)
    {
        _activeSectionIndex = Math.Clamp(index, 0, Sections.Length - 1);
        _uiSounds.Play(UiSound.Section);
        for (var i = 0; i < _tabButtons.Count; i++)
            _tabButtons[i].Classes.Set("accent", i == _activeSectionIndex);
        RenderActiveSection();
    }

    private void MoveSelection(int delta)
    {
        var list = ActiveSection == ConsoleSection.Library ? _filteredGames : _games;
        if (list.Count == 0) return;
        _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, list.Count - 1);
        _selectedGame = list[_selectedIndex];
        _uiSounds.Play(UiSound.Navigate);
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
            _ => BuildHomeView()
        };
    }

    private Control BuildHomeView()
    {
        var strip = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        for (var i = 0; i < Math.Min(8, _games.Count); i++)
            strip.Children.Add(BuildGameTile(_games[i], i == _selectedIndex, i));

        var tiles = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        tiles.Children.Add(BuildActionTile("Continue playing", _selectedGame?.Title ?? "Pick a game", () => { if (_selectedGame is { } g) PlayGameRequested?.Invoke(g); }));
        tiles.Children.Add(BuildActionTile("Quick Menu", "Audio · Wi-Fi · Bluetooth · Power", () => QuickMenuRequested?.Invoke()));
        tiles.Children.Add(BuildActionTile("Browse Library", $"{_games.Count} game(s) ready", () => NavigateToSection((int)ConsoleSection.Library)));
        tiles.Children.Add(BuildActionTile("Trophies", $"{_achievementSummaries.Values.Sum(s => s.Unlocked)} unlocked", () => NavigateToSection((int)ConsoleSection.Trophies)));

        var totalHours = _games.Sum(g => g.PlaytimeSeconds) / 3600d;
        var activityCard = new Border
        {
            Classes = { "card" },
            Padding = new Thickness(16),
            Child = new TextBlock
            {
                Text = $"Activity summary: {_games.Count} games · {_games.Count(g => g.IsFavorite)} favorites · {totalHours:0.1} h total playtime · {DiscoverIdleSlides().Count} media slide(s) ready",
                Opacity = 0.85,
                TextWrapping = TextWrapping.Wrap
            }
        };

        if (_surpriseWheel.Parent is Panel previousWheelHost)
            previousWheelHost.Children.Remove(_surpriseWheel);

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 20,
                Children =
                {
                    new TextBlock { Text = "Recent & Ready to Play", Classes = { "h1" } },
                    strip,
                    new TextBlock { Text = "Quick Actions", Classes = { "h2" } },
                    tiles,
                    activityCard,
                    _surpriseWheel
                }
            }
        };
    }

    private Control BuildLibraryView()
    {
        var searchBtn = new Button { Content = string.IsNullOrEmpty(_librarySearchQuery) ? $"Search ({_glyphs.Search})" : $"Search: \"{_librarySearchQuery}\"" };
        searchBtn.Click += (_, _) => _virtualKeyboard.Open(_librarySearchQuery, "Search Console library");
        var favBtn = new Button { Content = _libraryFavoritesOnly ? "★ Favorites only" : "All games" };
        favBtn.Click += (_, _) => { _libraryFavoritesOnly = !_libraryFavoritesOnly; ApplyLibraryFilter(); RenderActiveSection(); };
        var clearBtn = new Button { Content = "Clear filter", IsVisible = !string.IsNullOrEmpty(_librarySearchQuery) || _libraryFavoritesOnly };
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

    private Control BuildGamePageView()
    {
        if (_selectedGame is not { } game)
            return new TextBlock { Text = "Select a game from Home or Library.", Classes = { "h2" } };

        var playBtn = new Button { Content = $"{_glyphs.Confirm} Play now", Classes = { "accent" }, Padding = new Thickness(24, 12), FontSize = 17 };
        playBtn.Click += (_, _) => PlayGameRequested?.Invoke(game);
        var optBtn = new Button { Content = $"{_glyphs.Menu} Proton & Wrappers", Padding = new Thickness(18, 12) };
        optBtn.Click += (_, _) => GameOptionsRequested?.Invoke(game);
        var favBtn = new Button { Content = game.IsFavorite ? "★ Remove favorite" : "☆ Add favorite", Padding = new Thickness(18, 12) };
        favBtn.Click += async (_, _) => { await _store.SetFavoriteAsync(game.Id, !game.IsFavorite); await ReloadLibraryAsync(); };

        var hours = game.PlaytimeSeconds / 3600d;
        var trophyText = _achievementSummaries.TryGetValue(game.Id, out var ach) && ach.Total > 0
            ? $" · 🏆 {ach.Unlocked}/{ach.Total} ({ach.Percent:0}%)"
            : "";

        var detailStack = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = game.Title, FontSize = 36, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"{game.Platform} · {hours:0.1} h played · {game.CompletionStatusLabel}{trophyText}", Opacity = 0.8, FontSize = 15 },
                new WrapPanel { ItemSpacing = 12, LineSpacing = 8, Children = { playBtn, optBtn, favBtn } }
            }
        };
        if (!string.IsNullOrWhiteSpace(game.Tags))
            detailStack.Children.Add(new TextBlock { Text = $"Tags: {game.Tags}", Opacity = 0.75 });

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 24 };
        if (!string.IsNullOrWhiteSpace(game.CoverPath) && File.Exists(game.CoverPath))
        {
            try
            {
                using var stream = File.OpenRead(game.CoverPath);
                var cover = new Border
                {
                    Width = 220,
                    Height = 310,
                    CornerRadius = new CornerRadius(12),
                    ClipToBounds = true,
                    Child = new Image { Source = Bitmap.DecodeToWidth(stream, 360), Stretch = Stretch.UniformToFill }
                };
                Grid.SetColumn(cover, 0);
                row.Children.Add(cover);
            }
            catch { }
        }
        Grid.SetColumn(detailStack, 1);
        row.Children.Add(detailStack);

        return new Border { Classes = { "card" }, Padding = new Thickness(28), Child = row };
    }

    private Control BuildTrophiesView()
    {
        var items = _games
            .Where(g => _achievementSummaries.TryGetValue(g.Id, out var s) && s.Total > 0)
            .Select(g =>
            {
                var s = _achievementSummaries[g.Id];
                return $"🏆 {g.Title} — {s.Unlocked}/{s.Total} ({s.Percent:0}%)";
            }).ToArray();

        return new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "Console Trophies & Achievements", Classes = { "h1" } },
                new TextBlock { Text = $"{_achievementSummaries.Values.Sum(s => s.Unlocked)} unlocked across {items.Length} game(s).", Opacity = 0.8 },
                new ListBox { ItemsSource = items.Length > 0 ? items : ["No synced achievement records yet. Sync Steam, Epic, GOG, or RetroAchievements."], MinHeight = 360 }
            }
        };
    }

    private Control BuildOffersView()
    {
        var openBtn = new Button { Content = "Open full Offers & Wishlist catalog", Classes = { "accent" }, Padding = new Thickness(18, 12) };
        openBtn.Click += (_, _) => OpenOffersRequested?.Invoke();
        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Storefront Offers & Wishlist", Classes = { "h1" } },
                    new TextBlock { Text = "Browse multi-store discounts (Steam, Epic, GOG, Humble, Green Man Gaming) and manage your tracked wishlist.", Opacity = 0.85, TextWrapping = TextWrapping.Wrap },
                    openBtn
                }
            }
        };
    }

    private Control BuildDownloadsView()
    {
        var openBtn = new Button { Content = "Open Download Queue & Schedule", Classes = { "accent" }, Padding = new Thickness(18, 12) };
        openBtn.Click += (_, _) => OpenDownloadsRequested?.Invoke();
        var driveText = "";
        try
        {
            var drive = new DriveInfo(_paths.DataDirectory);
            driveText = $"Storage ({drive.Name}): {drive.AvailableFreeSpace / (1024d * 1024 * 1024):0.1} GiB free of {drive.TotalSize / (1024d * 1024 * 1024):0.1} GiB";
        }
        catch { }

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Console Downloads", Classes = { "h1" } },
                    new TextBlock { Text = string.IsNullOrEmpty(driveText) ? "Manage Epic (legendary), GOG (gogdl), and Amazon (nile) downloads." : driveText, Opacity = 0.85 },
                    openBtn
                }
            }
        };
    }

    private Control BuildConnectionsView()
    {
        var openBtn = new Button { Content = Loc.T("UiManageStoreConnections", "Manage Store Connections & RetroAchievements"), Classes = { "accent" }, Padding = new Thickness(18, 12) };
        openBtn.Click += (_, _) => OpenConnectionsRequested?.Invoke();
        var textBrush = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush");
        var cards = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        foreach (var provider in ConnectionProviderRegistry.All)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(StorefrontIconView.Create(provider.Id, 18, textBrush));
            row.Children.Add(new TextBlock { Text = provider.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            cards.Children.Add(new Border
            {
                Classes = { "card" },
                Padding = new Thickness(12, 8),
                Child = row
            });
        }
        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = Loc.T("UiConnectionsAndStorefronts", "Connections & Storefronts"), Classes = { "h1" } },
                    cards,
                    openBtn
                }
            }
        };
    }

    private Control BuildCapturesView()
    {
        var folders = LinuxCaptureFolders.Discover(new LinuxSteamInstallation(_paths)).ToArray();
        var openBtn = new Button { Content = "Open Personal Captures & Clip Player", Classes = { "accent" }, Padding = new Thickness(18, 12) };
        openBtn.Click += (_, _) => OpenCapturesRequested?.Invoke();
        var idleBtn = new Button { Content = "Preview Idle Slideshow", Padding = new Thickness(18, 12) };
        idleBtn.Click += (_, _) => TriggerIdleScreen();

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Captures & Clips", Classes = { "h1" } },
                    new TextBlock { Text = $"Detected {folders.Length} Linux capture folder(s) (Steam, OBS, GPU Screen Recorder, XDG Pictures/Videos).", Opacity = 0.85, TextWrapping = TextWrapping.Wrap },
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 8, Children = { openBtn, idleBtn } }
                }
            }
        };
    }

    private Control BuildProfileView()
    {
        var profilePanel = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
        foreach (var profile in _profiles)
        {
            var captured = profile;
            var isCurrent = string.Equals(profile.Id, _activeProfileId, StringComparison.Ordinal);
            var btn = new Button
            {
                Content = isCurrent ? $"● {profile.Name} (Active)" : profile.Name,
                Classes = { isCurrent ? "accent" : "card" },
                Padding = new Thickness(16, 12)
            };
            btn.Click += (_, _) => SwitchProfileRequested?.Invoke(captured.Id);
            profilePanel.Children.Add(btn);
        }
        if (_profiles.Count == 0)
            profilePanel.Children.Add(new TextBlock { Text = "Single local profile active.", Opacity = 0.8 });

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Profile Entry & Local Profiles", Classes = { "h1" } },
                    new TextBlock { Text = $"Library: {_games.Count} games · {_games.Sum(g => g.PlaytimeSeconds) / 3600d:0.1} h total played", Opacity = 0.85 },
                    profilePanel
                }
            }
        };
    }

    private Control BuildSettingsView()
    {
        var scaleSlider = new Slider { Minimum = 85, Maximum = 145, Value = Math.Round(_accessibility.TextScale * 100), Width = 240 };
        var contrastBox = new CheckBox { Content = "High contrast Console mode", IsChecked = _accessibility.HighContrast };
        var motionBox = new CheckBox { Content = "Reduce motion and entry animations", IsChecked = _accessibility.ReducedMotion };
        var applyBtn = new Button { Content = "Apply Console accessibility", Classes = { "accent" } };
        applyBtn.Click += async (_, _) =>
        {
            var next = new ConsoleAccessibilitySettings(scaleSlider.Value / 100d, contrastBox.IsChecked == true, motionBox.IsChecked == true);
            ApplyAccessibility(next);
            await _store.SetPreferenceAsync("console.accessibility.textScale", Math.Round(scaleSlider.Value).ToString(CultureInfo.InvariantCulture));
            await _store.SetPreferenceAsync("desktop.accessibility.highContrast", next.HighContrast ? "true" : "false");
            await _store.SetPreferenceAsync("controller.reducedMotion", next.ReducedMotion ? "true" : "false");
        };
        var fullSettingsBtn = new Button { Content = "Open full Linux & Proton Settings" };
        fullSettingsBtn.Click += (_, _) => OpenSettingsRequested?.Invoke();

        return new Border
        {
            Classes = { "card" },
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Console Accessibility & Settings", Classes = { "h1" } },
                    new TextBlock { Text = "Text scale (%)" },
                    scaleSlider,
                    contrastBox,
                    motionBox,
                    new WrapPanel { ItemSpacing = 10, LineSpacing = 8, Children = { applyBtn, fullSettingsBtn } }
                }
            }
        };
    }

    private Border BuildGameTile(Game game, bool isFocused, int index)
    {
        var card = new Border
        {
            Width = 176,
            Height = 236,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10),
            Background = new SolidColorBrush(Color.Parse(isFocused ? "#24304A" : "#181C24")),
            BorderBrush = new SolidColorBrush(Color.Parse(isFocused ? "#6EA8FE" : "#2A303C")),
            BorderThickness = new Thickness(isFocused ? 2.5 : 1),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        var stack = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(game.CoverPath) && File.Exists(game.CoverPath))
        {
            try
            {
                using var stream = File.OpenRead(game.CoverPath);
                stack.Children.Add(new Image { Source = Bitmap.DecodeToWidth(stream, 240), Height = 152, Stretch = Stretch.UniformToFill });
            }
            catch { }
        }
        stack.Children.Add(new TextBlock { Text = game.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        stack.Children.Add(new TextBlock { Text = game.Platform, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis });
        card.Child = stack;
        card.PointerPressed += (_, _) =>
        {
            _selectedIndex = index;
            _selectedGame = game;
            NavigateToSection((int)ConsoleSection.GamePage);
        };
        return card;
    }

    private static Button BuildActionTile(string title, string subtitle, Action onClick)
    {
        var btn = new Button
        {
            Width = 240,
            Padding = new Thickness(16, 14),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 15 },
                    new TextBlock { Text = subtitle, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void UpdateGlyphBar()
    {
        _glyphHintBar.Text = $"{_glyphs.Confirm} Select/Play   ·   {_glyphs.Back} Back   ·   {_glyphs.PrevTab}/{_glyphs.NextTab} Switch Section   ·   {_glyphs.Search} Search   ·   {_glyphs.Menu} Quick Menu   ·   R-Stick Virtual Pointer";
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        NoteUserActivity();
        if (_idleScreen.IsVisible) { _idleScreen.Dismiss(); e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.Left: HandleGamepad(GamepadNavigationAction.Left); e.Handled = true; break;
            case Key.Right: HandleGamepad(GamepadNavigationAction.Right); e.Handled = true; break;
            case Key.Up: HandleGamepad(GamepadNavigationAction.Up); e.Handled = true; break;
            case Key.Down: HandleGamepad(GamepadNavigationAction.Down); e.Handled = true; break;
            case Key.Enter: HandleGamepad(GamepadNavigationAction.Play); e.Handled = true; break;
            case Key.Escape: HandleGamepad(GamepadNavigationAction.Back); e.Handled = true; break;
            case Key.F6: HandleGamepad(GamepadNavigationAction.QuickMenu); e.Handled = true; break;
        }
    }

    private void NoteUserActivity() => _lastInputAt = DateTimeOffset.UtcNow;

    private void CheckIdle()
    {
        if (!_idleScreen.IsVisible && DateTimeOffset.UtcNow - _lastInputAt > TimeSpan.FromMinutes(5))
            TriggerIdleScreen();
    }
}
