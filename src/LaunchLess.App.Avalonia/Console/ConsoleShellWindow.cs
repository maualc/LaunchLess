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
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Dedicated fullscreen Console Mode shell with controller-first spatial navigation, dynamic button glyphs,
/// HomeStrip/HomeTiles, SurpriseWheel, ConsoleGamePage, ConsoleIdleScreen, GameLaunchScene, and VirtualPointer.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ConsoleShellWindow : Window
{
    public enum ConsoleSection { Home, Library, GamePage, Offers, Downloads, Connections, Captures, Profile, Settings }

    private static readonly ConsoleSection[] Sections =
    [
        ConsoleSection.Home, ConsoleSection.Library, ConsoleSection.GamePage,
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
    private readonly DispatcherTimer _idleWatch = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly List<Button> _tabButtons = [];
    private IReadOnlyList<Game> _games = [];
    private Game? _selectedGame;
    private int _selectedIndex;
    private int _activeSectionIndex;
    private DateTimeOffset _lastInputAt = DateTimeOffset.UtcNow;
    private GamepadGlyphSet _glyphs = GamepadGlyphSet.For(GamepadGlyphFamily.Xbox);

    public event Action<Game>? PlayGameRequested;
    public event Action<Game>? GameOptionsRequested;
    public event Action? QuickMenuRequested;
    public event Action? ReturnToDesktopRequested;

    public ConsoleSection ActiveSection => Sections[_activeSectionIndex];
    public bool IsIdleActive => _idleScreen.IsVisible;
    public bool IsLaunchSceneActive => _launchScene.IsVisible;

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
        _virtualKeyboard.Closed += _ => { _virtualKeyboard.IsVisible = false; };
        _idleScreen = new ConsoleIdleScreen();
        _launchScene = new GameLaunchScene();
        _virtualPointer = new VirtualPointerOverlay();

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
        root.Children.Add(_virtualPointer);
        Content = root;

        UpdateGlyphBar();
        KeyDown += OnShellKeyDown;
        PointerMoved += (_, _) => NoteUserActivity();
        _idleWatch.Tick += (_, _) => CheckIdle();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _idleWatch.Start();
        await ReloadLibraryAsync();
        NavigateToSection(0);
    }

    protected override void OnClosed(EventArgs e)
    {
        _idleWatch.Stop();
        _uiSounds.Dispose();
        base.OnClosed(e);
    }

    public async Task ReloadLibraryAsync()
    {
        _games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        if (_games.Count > 0 && _selectedGame is null)
            _selectedGame = _games[0];
        _surpriseWheel.SetPool(_games);
        RenderActiveSection();
    }

    public void UpdateGlyphFamily(GamepadGlyphFamily family)
    {
        _glyphs = GamepadGlyphSet.For(family);
        UpdateGlyphBar();
    }

    public void ShowGameLaunchScene(string title, string stage, string? coverPath = null)
    {
        _uiSounds.Play(UiSound.Launch);
        _launchScene.ShowLaunching(title, stage, coverPath);
    }

    public void HideGameLaunchScene() => _launchScene.Hide();

    public void TriggerIdleScreen(IReadOnlyList<string>? slidePaths = null) =>
        _idleScreen.Activate(slidePaths ?? []);

    public void MoveVirtualPointer(float stickX, float stickY)
    {
        if (MathF.Abs(stickX) < 0.01f && MathF.Abs(stickY) < 0.01f) return;
        NoteUserActivity();
        _virtualPointer.MoveBy(stickX * 14d, stickY * 14d, Bounds.Size);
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

        switch (action)
        {
            case GamepadNavigationAction.PrevTab:
                NavigateToSection((_activeSectionIndex - 1 + Sections.Length) % Sections.Length);
                break;
            case GamepadNavigationAction.NextTab:
                NavigateToSection((_activeSectionIndex + 1) % Sections.Length);
                break;
            case GamepadNavigationAction.Left:
            case GamepadNavigationAction.Up:
                MoveSelection(-1);
                break;
            case GamepadNavigationAction.Right:
            case GamepadNavigationAction.Down:
                MoveSelection(+1);
                break;
            case GamepadNavigationAction.PageUp:
                MoveSelection(-5);
                break;
            case GamepadNavigationAction.PageDown:
                MoveSelection(+5);
                break;
            case GamepadNavigationAction.Play:
                if (_selectedGame is { } g)
                {
                    _uiSounds.Play(UiSound.Confirm);
                    if (ActiveSection == ConsoleSection.GamePage) PlayGameRequested?.Invoke(g);
                    else NavigateToSection((int)ConsoleSection.GamePage);
                }
                break;
            case GamepadNavigationAction.Search:
                _uiSounds.Play(UiSound.OpenPanel);
                _virtualKeyboard.IsVisible = true;
                break;
            case GamepadNavigationAction.QuickMenu:
            case GamepadNavigationAction.Overlay:
                _uiSounds.Play(UiSound.OpenPanel);
                QuickMenuRequested?.Invoke();
                break;
            case GamepadNavigationAction.Back:
                _uiSounds.Play(UiSound.Back);
                if (ActiveSection != ConsoleSection.Home) NavigateToSection(0);
                else { ReturnToDesktopRequested?.Invoke(); Close(); }
                break;
        }
    }

    public void NavigateToSection(int index)
    {
        _activeSectionIndex = Math.Clamp(index, 0, Sections.Length - 1);
        _uiSounds.Play(UiSound.Section);
        for (var i = 0; i < _tabButtons.Count; i++)
            _tabButtons[i].Classes.Set("accent", i == _activeSectionIndex);
        RenderActiveSection();
    }

    private void MoveSelection(int delta)
    {
        if (_games.Count == 0) return;
        _selectedIndex = Math.Clamp(_selectedIndex + delta, 0, _games.Count - 1);
        _selectedGame = _games[_selectedIndex];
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
            ConsoleSection.Settings => BuildConsoleInfoCard("Console Settings", "Configure Proton/umu, accessibility (text scale, high contrast, reduced motion), audio, and display profiles."),
            _ => BuildConsoleInfoCard(ActiveSection.ToString(), $"Console {ActiveSection} hub — use {_glyphs.PrevTab}/{_glyphs.NextTab} to switch sections or {_glyphs.Menu} for Quick Menu.")
        };
    }

    private Control BuildHomeView()
    {
        var strip = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        for (var i = 0; i < Math.Min(8, _games.Count); i++)
        {
            var game = _games[i];
            var isFocused = i == _selectedIndex;
            var tile = BuildGameTile(game, isFocused, i);
            strip.Children.Add(tile);
        }

        var tiles = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        tiles.Children.Add(BuildActionTile("Continue playing", _selectedGame?.Title ?? "Pick a game", () => { if (_selectedGame is { } g) PlayGameRequested?.Invoke(g); }));
        tiles.Children.Add(BuildActionTile("Quick Menu", "Audio · Wi-Fi · Bluetooth · Power", () => QuickMenuRequested?.Invoke()));
        tiles.Children.Add(BuildActionTile("Browse Library", $"{_games.Count} game(s) ready", () => NavigateToSection((int)ConsoleSection.Library)));

        if (_surpriseWheel.Parent is Panel previousWheelHost)
            previousWheelHost.Children.Remove(_surpriseWheel);

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 22,
                Children =
                {
                    new TextBlock { Text = "Recent & Ready to Play", Classes = { "h1" } },
                    strip,
                    new TextBlock { Text = "Quick Actions", Classes = { "h2" } },
                    tiles,
                    _surpriseWheel
                }
            }
        };
    }

    private Control BuildLibraryView()
    {
        var grid = new WrapPanel { ItemSpacing = 14, LineSpacing = 14 };
        for (var i = 0; i < _games.Count; i++)
            grid.Children.Add(BuildGameTile(_games[i], i == _selectedIndex, i));

        return new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = $"Console Library ({_games.Count})", Classes = { "h1" } },
                    grid
                }
            }
        };
    }

    private Control BuildGamePageView()
    {
        if (_selectedGame is not { } game)
            return BuildConsoleInfoCard("No game selected", "Select a game from Home or Library.");

        var playBtn = new Button { Content = $"{_glyphs.Confirm}  Play", Classes = { "accent" }, FontSize = 18, Padding = new Thickness(24, 12) };
        playBtn.Click += (_, _) => PlayGameRequested?.Invoke(game);
        var optsBtn = new Button { Content = "Game options (Proton / Wrappers)", FontSize = 16, Padding = new Thickness(18, 12) };
        optsBtn.Click += (_, _) => GameOptionsRequested?.Invoke(game);

        var cover = new Border { Width = 220, Height = 300, CornerRadius = new CornerRadius(12), ClipToBounds = true, Classes = { "card" } };
        if (!string.IsNullOrWhiteSpace(game.CoverPath) && File.Exists(game.CoverPath))
        {
            try
            {
                using var stream = File.OpenRead(game.CoverPath);
                cover.Child = new Image { Source = Bitmap.DecodeToWidth(stream, 300), Stretch = Stretch.UniformToFill };
            }
            catch { }
        }

        var details = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = game.Title, FontSize = 36, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"{game.PrimaryStoreLabel} · {(game.PlaytimeSeconds / 3600d):0.1} h · {game.CompletionStatus}", FontSize = 18, Opacity = 0.85 },
                new TextBlock { Text = string.IsNullOrWhiteSpace(game.Tags) ? "Ready to play on Linux" : $"Tags: {game.Tags}", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { playBtn, optsBtn } }
            }
        };

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 28 };
        Grid.SetColumn(cover, 0);
        Grid.SetColumn(details, 1);
        layout.Children.Add(cover);
        layout.Children.Add(details);
        return new Border { Classes = { "card" }, Padding = new Thickness(28), Child = layout };
    }

    private Border BuildGameTile(Game game, bool focused, int index)
    {
        var tile = new Border { Classes = { "console-tile" }, Width = 200, Height = 128 };
        if (focused) tile.Classes.Add("focused");
        tile.Child = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Bottom,
            Children =
            {
                new TextBlock { Text = game.Title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = $"{game.PrimaryStoreLabel} · {(game.PlaytimeSeconds / 3600d):0.1} h", Classes = { "caption" } }
            }
        };
        tile.PointerPressed += (_, _) =>
        {
            _selectedIndex = index;
            _selectedGame = game;
            NavigateToSection((int)ConsoleSection.GamePage);
        };
        return tile;
    }

    private static Border BuildActionTile(string title, string subtitle, Action onClick)
    {
        var tile = new Border { Classes = { "console-tile" }, Width = 240, Padding = new Thickness(18) };
        tile.Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = subtitle, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        tile.PointerPressed += (_, _) => onClick();
        return tile;
    }

    private static Control BuildConsoleInfoCard(string title, string description) =>
        new Border
        {
            Classes = { "card" },
            Padding = new Thickness(28),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = title, Classes = { "h1" } },
                    new TextBlock { Text = description, FontSize = 16, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 }
                }
            }
        };

    private void UpdateGlyphBar()
    {
        _glyphHintBar.Text =
            $"{_glyphs.Confirm} Open / Play   ·   {_glyphs.Back} Back   ·   {_glyphs.Search} Search Keyboard   ·   {_glyphs.Menu} Quick Menu   ·   {_glyphs.PrevTab}/{_glyphs.NextTab} Switch Section   ·   {_glyphs.Overlay} Overlay";
    }

    private void NoteUserActivity() => _lastInputAt = DateTimeOffset.UtcNow;

    private void CheckIdle()
    {
        if (!_idleScreen.IsVisible && !_launchScene.IsVisible && DateTimeOffset.UtcNow - _lastInputAt > TimeSpan.FromMinutes(10))
            TriggerIdleScreen();
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        NoteUserActivity();
        if (_idleScreen.IsVisible) { _idleScreen.Dismiss(); e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.Left: HandleGamepad(GamepadNavigationAction.Left); e.Handled = true; break;
            case Key.Right: HandleGamepad(GamepadNavigationAction.Right); e.Handled = true; break;
            case Key.Enter: HandleGamepad(GamepadNavigationAction.Play); e.Handled = true; break;
            case Key.Escape: HandleGamepad(GamepadNavigationAction.Back); e.Handled = true; break;
            case Key.F6: HandleGamepad(GamepadNavigationAction.Overlay); e.Handled = true; break;
            case Key.Q: HandleGamepad(GamepadNavigationAction.PrevTab); e.Handled = true; break;
            case Key.E: HandleGamepad(GamepadNavigationAction.NextTab); e.Handled = true; break;
        }
    }
}
