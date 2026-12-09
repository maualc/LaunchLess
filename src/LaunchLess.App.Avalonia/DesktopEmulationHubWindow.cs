using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// 1:1 Windows DesktopEmulationView.xaml hub for Linux Avalonia:
/// Hero banner (34px title, subtitle, Games/Emulators/Folders metrics, 5 action buttons, retro Canvas illustration)
/// + 4 underline tabs (Games, Emulators, Folders, RetroAchievements).
/// Technical BIOS/Config/DAT/Save-State/Matrix tools open in EmulationManagementWindow via "BIOS, Config & Tools".
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class DesktopEmulationHubWindow : Window
{
    private const int InitialGamesPage = 30;

    private readonly LibraryStore _store;
    private readonly ISecretProtector? _secrets;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly Action<Game>? _onOpenGame;
    private readonly Func<Task>? _onScanRomsAsync;
    private readonly Func<Task>? _onLibraryChangedAsync;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly TextBlock _gamesMetricText;
    private readonly TextBlock _emulatorsMetricText;
    private readonly TextBlock _foldersMetricText;
    private readonly TextBlock _statusText;
    private readonly Button[] _tabButtons;
    private readonly ContentControl _tabContentHost;

    private IReadOnlyList<Game> _emulatedGames = [];
    private IReadOnlyList<EmulatorProfile> _emulators = [];
    private IReadOnlyList<RomScanFolder> _folders = [];
    private string? _selectedSystemFilter;
    private int _gamesVisibleLimit = InitialGamesPage;
    private int _activeTab;
    private bool _closed;

    internal Window? EmbeddedHostWindow { get; set; }
    private Window OwnerHost => EmbeddedHostWindow ?? this;

    internal DesktopEmulationHubWindow(
        LibraryStore store,
        ISecretProtector? secrets = null,
        AvaloniaCoreServices? coreServices = null,
        Action<Game>? onOpenGame = null,
        Func<Task>? onScanRomsAsync = null,
        Func<Task>? onLibraryChangedAsync = null)
    {
        _store = store;
        _secrets = secrets;
        _coreServices = coreServices;
        _onOpenGame = onOpenGame;
        _onScanRomsAsync = onScanRomsAsync;
        _onLibraryChangedAsync = onLibraryChangedAsync;

        Title = Loc.T("UiEmulation", "Emulation");
        Width = 1160;
        Height = 760;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _gamesMetricText = new TextBlock { Text = "0", FontSize = 23, FontWeight = FontWeight.SemiBold };
        _emulatorsMetricText = new TextBlock { Text = "0", FontSize = 23, FontWeight = FontWeight.SemiBold };
        _foldersMetricText = new TextBlock { Text = "0", FontSize = 23, FontWeight = FontWeight.SemiBold };
        _statusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var heroCard = BuildHeroBanner();

        // 4 Windows Underline Tabs: Games | Emulators | Folders | RetroAchievements
        var tabStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Margin = new Thickness(0, 18, 0, 0)
        };
        string[] tabLabels =
        [
            Loc.T("UiEmulationTabGames", "Games"),
            Loc.T("UiEmulationTabEmulators", "Emulators"),
            Loc.T("UiEmulationTabFolders", "Folders"),
            "RetroAchievements"
        ];
        _tabButtons = new Button[tabLabels.Length];
        for (var i = 0; i < tabLabels.Length; i++)
        {
            var idx = i;
            var btn = new Button
            {
                Content = tabLabels[i],
                FontWeight = FontWeight.SemiBold,
                Padding = new Thickness(15, 10, 15, 12),
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                BorderThickness = new Thickness(0, 0, 0, 2),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            btn.Click += (_, _) =>
            {
                _activeTab = idx;
                UpdateTabStyles();
                RenderActiveTab();
            };
            _tabButtons[i] = btn;
            tabStrip.Children.Add(btn);
        }

        var tabDivider = new Border { Height = 1, Margin = new Thickness(0, -1, 0, 16) };
        tabDivider[!Border.BackgroundProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        _tabContentHost = new ContentControl();

        var pageStack = new StackPanel
        {
            MaxWidth = 1200,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(26, 24, 26, 30),
            Children =
            {
                heroCard,
                tabStrip,
                tabDivider,
                _tabContentHost
            }
        };

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = pageStack
        };

        UpdateTabStyles();
        Opened += (_, _) => _ = RefreshDataAsync();
    }

    internal void ActivateEmbedded() => _ = RefreshDataAsync();
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override void OnClosed(EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        try { _lifetime.Cancel(); _lifetime.Dispose(); } catch { }
        base.OnClosed(e);
    }

    private Border BuildHeroBanner()
    {
        var titleText = new TextBlock
        {
            Text = Loc.T("UiEmulation", "Emulation"),
            FontSize = 34,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        var subtitleText = new TextBlock
        {
            Text = "Organize emulated consoles, ROM folders, RetroAchievements, and BIOS tools in one place.",
            Margin = new Thickness(0, 4, 0, 15),
            TextWrapping = TextWrapping.Wrap
        };
        subtitleText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var metrics = new WrapPanel
        {
            ItemSpacing = 22,
            LineSpacing = 10,
            Children =
            {
                BuildMetricBlock(_gamesMetricText, Loc.T("UiEmulationTabGames", "Games")),
                BuildMetricBlock(_emulatorsMetricText, Loc.T("UiEmulationTabEmulators", "Emulators")),
                BuildMetricBlock(_foldersMetricText, Loc.T("UiEmulationTabFolders", "Folders"))
            }
        };

        var scanBtn = new Button
        {
            Content = Loc.T("UiEmulationScanRoms", "Scan ROMs"),
            Classes = { "accent" },
            Padding = new Thickness(13, 8)
        };
        scanBtn.Click += async (_, _) => await ScanRomsAsync();

        var wizardBtn = new Button
        {
            Content = Loc.T("UiEmulationGuidedSetup", "Guided setup"),
            Padding = new Thickness(13, 8)
        };
        wizardBtn.Click += async (_, _) => await OpenSetupWizardAsync();

        var addRomBtn = new Button
        {
            Content = Loc.T("UiEmulationAddRom", "Add ROM file"),
            Padding = new Thickness(13, 8)
        };
        addRomBtn.Click += async (_, _) => await OpenToolsWindowAsync();

        var quickEmuBtn = new Button
        {
            Content = Loc.T("UiEmulationQuickAdd", "Quick add emulator"),
            Padding = new Thickness(13, 8)
        };
        quickEmuBtn.Click += async (_, _) => await OpenToolsWindowAsync();

        var toolsBtn = new Button
        {
            Content = Loc.T("UiEmulationBiosTools", "BIOS, Config & Tools"),
            Padding = new Thickness(13, 8)
        };
        toolsBtn.Click += async (_, _) => await OpenToolsWindowAsync();

        var actions = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { scanBtn, wizardBtn, addRomBtn, quickEmuBtn, toolsBtn }
        };

        var leftCol = new StackPanel
        {
            Children = { titleText, subtitleText, metrics, actions, _statusText }
        };

        var illustration = BuildRetroIllustration();
        Grid.SetColumn(illustration, 1);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,0.43*"),
            ColumnSpacing = 12,
            Children = { leftCol, illustration }
        };

        var hero = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(24, 20),
            Child = grid
        };
        hero[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        hero[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return hero;
    }

    private StackPanel BuildMetricBlock(TextBlock valueText, string label)
    {
        var labelText = new TextBlock { Text = label, FontSize = 12 };
        labelText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
        return new StackPanel { Children = { valueText, labelText } };
    }

    private Viewbox BuildRetroIllustration()
    {
        var canvas = new Canvas { Width = 244, Height = 178 };

        // Subtle accent glow ellipses behind handheld & cartridge
        var glow1 = new Ellipse { Width = 140, Height = 140, Opacity = 0.09 };
        glow1[!Shape.FillProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        Canvas.SetLeft(glow1, 68);
        Canvas.SetTop(glow1, 14);
        canvas.Children.Add(glow1);

        var glow2 = new Ellipse { Width = 96, Height = 96, Opacity = 0.07 };
        glow2[!Shape.FillProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        Canvas.SetLeft(glow2, 20);
        Canvas.SetTop(glow2, 56);
        canvas.Children.Add(glow2);

        // Circuit traces (exact WPF path)
        var traces = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(WindowsParityIcons.CircuitTraces),
            StrokeThickness = 1,
            Opacity = 0.5
        };
        traces[!Shape.StrokeProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        canvas.Children.Add(traces);

        // Tilted retro cartridge (+13 deg)
        var cart = new Border
        {
            Width = 74,
            Height = 82,
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1.5),
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = new RotateTransform(13),
            Child = new StackPanel
            {
                Margin = new Thickness(8),
                Spacing = 6,
                Children =
                {
                    new Border
                    {
                        Height = 40,
                        CornerRadius = new CornerRadius(4),
                        Opacity = 0.25,
                        Child = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.Cartridge, 22, "AccentBrush", 1.5)
                    },
                    new Border { Height = 4, CornerRadius = new CornerRadius(2), Opacity = 0.35, Background = Brushes.Gray },
                    new Border { Height = 4, CornerRadius = new CornerRadius(2), Opacity = 0.25, Background = Brushes.Gray }
                }
            }
        };
        cart[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
        cart[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        Canvas.SetLeft(cart, 134);
        Canvas.SetTop(cart, 46);
        canvas.Children.Add(cart);

        // Tilted Game Boy handheld (-11 deg) with PixelHeart screen & D-pad
        var screen = new Border
        {
            Height = 48,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Child = new global::Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(WindowsParityIcons.PixelHeart),
                Width = 36,
                Height = 24,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        screen[!Border.BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        screen[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        ((global::Avalonia.Controls.Shapes.Path)screen.Child!)[!Shape.FillProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var dpad = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(WindowsParityIcons.DPad),
            Width = 21,
            Height = 21,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        dpad[!Shape.FillProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var abBtns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children =
            {
                MakeDot(9, "AccentBrush"),
                MakeDot(9, "AccentBrush")
            }
        };

        var controlsRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(2, 10, 2, 0),
            Children = { dpad, abBtns }
        };
        Grid.SetColumn(abBtns, 1);

        var handheld = new Border
        {
            Width = 86,
            Height = 122,
            CornerRadius = new CornerRadius(8, 8, 22, 8),
            BorderThickness = new Thickness(1.6),
            Padding = new Thickness(9),
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = new RotateTransform(-11),
            Child = new StackPanel
            {
                Children = { screen, controlsRow }
            }
        };
        handheld[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
        handheld[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        Canvas.SetLeft(handheld, 56);
        Canvas.SetTop(handheld, 28);
        canvas.Children.Add(handheld);

        return new Viewbox
        {
            MaxWidth = 280,
            MaxHeight = 186,
            Margin = new Thickness(10, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas
        };
    }

    private Ellipse MakeDot(double size, string resourceKey)
    {
        var e = new Ellipse { Width = size, Height = size };
        e[!Shape.FillProperty] = this.GetResourceObservable(resourceKey).ToBinding();
        return e;
    }

    private void UpdateTabStyles()
    {
        for (var i = 0; i < _tabButtons.Length; i++)
        {
            var active = i == _activeTab;
            var btn = _tabButtons[i];
            if (active)
            {
                btn[!BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
                btn[!BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                btn[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.BorderBrush = Brushes.Transparent;
                btn[!ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            }
        }
    }

    private async Task RefreshDataAsync()
    {
        try
        {
            var ct = _lifetime.Token;
            var allGamesTask = _store.GetGamesAsync("", "all", "title", ct);
            var emusTask = _store.GetEmulatorProfilesAsync(ct);
            var foldersTask = _store.GetRomScanFoldersAsync(ct);
            await Task.WhenAll(allGamesTask, emusTask, foldersTask);
            if (_closed) return;

            _emulatedGames = allGamesTask.Result
                .Where(g => g.SourceCopies.Any(c => !c.IsRetired && string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            _emulators = emusTask.Result;
            _folders = foldersTask.Result;

            _gamesMetricText.Text = _emulatedGames.Count.ToString("N0", CultureInfo.CurrentCulture);
            _emulatorsMetricText.Text = _emulators.Count.ToString("N0", CultureInfo.CurrentCulture);
            _foldersMetricText.Text = _folders.Count.ToString("N0", CultureInfo.CurrentCulture);

            RenderActiveTab();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed) _statusText.Text = ex.Message;
        }
    }

    private void RenderActiveTab()
    {
        if (_closed) return;
        _tabContentHost.Content = _activeTab switch
        {
            1 => BuildEmulatorsTab(),
            2 => BuildFoldersTab(),
            3 => BuildRetroAchievementsTab(),
            _ => BuildGamesTab()
        };
    }

    private Control BuildGamesTab()
    {
        var stack = new StackPanel { Spacing = 14 };

        // System filter chips (WrapPanel with 22x22 AccentBrush SVG + Name + count)
        var systems = _emulatedGames
            .GroupBy(g => string.IsNullOrWhiteSpace(g.Platform) ? "Emulated" : g.Platform, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        if (systems.Length > 0)
        {
            var chips = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
            chips.Children.Add(BuildSystemChip("All systems", null, _emulatedGames.Count));
            foreach (var group in systems)
                chips.Children.Add(BuildSystemChip(group.Key, group.Key, group.Count()));
            stack.Children.Add(chips);
        }

        var filtered = string.IsNullOrWhiteSpace(_selectedSystemFilter)
            ? _emulatedGames
            : _emulatedGames.Where(g =>
                string.Equals(string.IsNullOrWhiteSpace(g.Platform) ? "Emulated" : g.Platform, _selectedSystemFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (filtered.Count == 0)
        {
            var addRomBtn = new Button { Content = Loc.T("UiEmulationAddRom", "Add ROM file"), Classes = { "accent" }, Padding = new Thickness(13, 8) };
            addRomBtn.Click += async (_, _) => await OpenToolsWindowAsync();
            var foldersBtn = new Button { Content = Loc.T("UiEmulationManageFolders", "Manage folders"), Padding = new Thickness(13, 8) };
            foldersBtn.Click += (_, _) => { _activeTab = 2; UpdateTabStyles(); RenderActiveTab(); };

            var msg = new TextBlock
            {
                Text = "No emulated games found yet. Scan a ROM folder or add a ROM file to populate your collection.",
                TextWrapping = TextWrapping.Wrap
            };
            msg[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var emptyCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(20),
                Child = new StackPanel
                {
                    Spacing = 14,
                    Children =
                    {
                        msg,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { addRomBtn, foldersBtn } }
                    }
                }
            };
            emptyCard[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
            emptyCard[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            stack.Children.Add(emptyCard);
            return stack;
        }

        var gridWrap = new WrapPanel { ItemSpacing = 10, LineSpacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var game in filtered.Take(_gamesVisibleLimit))
            gridWrap.Children.Add(BuildGameTile(game));
        stack.Children.Add(gridWrap);

        if (filtered.Count > _gamesVisibleLimit)
        {
            var loadMore = new Button
            {
                Content = $"Load more ({filtered.Count - _gamesVisibleLimit} remaining)",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 8)
            };
            loadMore.Click += (_, _) =>
            {
                _gamesVisibleLimit += InitialGamesPage;
                RenderActiveTab();
            };
            stack.Children.Add(loadMore);
        }

        return stack;
    }

    private Border BuildSystemChip(string label, string? key, int count)
    {
        var active = string.Equals(_selectedSystemFilter, key, StringComparison.OrdinalIgnoreCase);
        var countText = new TextBlock { Text = $"{count:N0} games", FontSize = 12 };
        countText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var chip = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.SystemIconPath(key ?? label), 22, "AccentBrush", 1.7),
                    new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, MaxWidth = 230, TextTrimming = TextTrimming.CharacterEllipsis },
                            countText
                        }
                    }
                }
            }
        };
        chip[!Border.BackgroundProperty] = this.GetResourceObservable(active ? "SelectedBrush" : "SurfaceBrush").ToBinding();
        chip[!Border.BorderBrushProperty] = this.GetResourceObservable(active ? "AccentBrush" : "LineBrush").ToBinding();

        chip.PointerPressed += (_, _) =>
        {
            _selectedSystemFilter = key;
            _gamesVisibleLimit = InitialGamesPage;
            RenderActiveTab();
        };
        return chip;
    }

    private Border BuildGameTile(Game game)
    {
        var initials = string.Concat(game.Title
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2)
            .Select(w => char.ToUpperInvariant(w[0])));
        if (string.IsNullOrEmpty(initials)) initials = "EM";

        var fallback = new TextBlock
        {
            Text = initials,
            FontSize = 38,
            FontWeight = FontWeight.Light,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        fallback[!TextBlock.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
        if (candidates.Count > 0)
        {
            AvaloniaArtworkCache.LoadIntoImage(coverImg, candidates, 240, ok =>
            {
                if (ok && !_closed) fallback.IsVisible = false;
            }, _lifetime.Token);
        }

        var coverStage = new Border
        {
            Height = 194,
            ClipToBounds = true,
            Child = new Grid { Children = { fallback, coverImg } }
        };
        coverStage[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var sysText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(game.Platform) ? "Emulated" : game.Platform,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        sysText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var footer = new StackPanel
        {
            Margin = new Thickness(10, 7, 10, 9),
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = game.Title,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                sysText
            }
        };

        var card = new Border
        {
            Width = 153,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Children = { coverStage, footer } }
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        card.PointerEntered += (_, _) => card[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
        card.PointerExited += (_, _) => card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        card.PointerPressed += (_, _) => _onOpenGame?.Invoke(game);
        return card;
    }

    private Control BuildEmulatorsTab()
    {
        var configBtn = new Button
        {
            Content = Loc.T("UiEmulationConfigureEmulators", "Configure emulators"),
            Padding = new Thickness(13, 8)
        };
        configBtn.Click += async (_, _) => await OpenToolsWindowAsync();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 12),
            Children =
            {
                new TextBlock { Text = Loc.T("UiEmulationTabEmulators", "Emulators"), FontSize = 21, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                configBtn
            }
        };
        Grid.SetColumn(configBtn, 1);

        var wrap = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        foreach (var emu in _emulators)
        {
            var iconBox = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 12, 0),
                Child = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.SystemIconPath(emu.SystemKey), 25, "AccentBrush", 1.7)
            };
            iconBox[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

            var sysText = new TextBlock { Text = emu.SystemKey, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            sysText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var exists = !string.IsNullOrWhiteSpace(emu.ExecutablePath) && File.Exists(emu.ExecutablePath);
            var statusLabel = new TextBlock
            {
                Text = exists ? "Ready" : string.IsNullOrWhiteSpace(emu.ExecutablePath) ? "Path not set" : "Executable not found",
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0)
            };
            statusLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var info = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = emu.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                    sysText,
                    statusLabel
                }
            };

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { iconBox, info } };
            Grid.SetColumn(info, 1);

            var card = new Border
            {
                Width = 245,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = row
            };
            card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
            card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            card.PointerEntered += (_, _) => card[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            card.PointerExited += (_, _) => card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            card.PointerPressed += async (_, _) => await OpenToolsWindowAsync();
            wrap.Children.Add(card);
        }

        if (_emulators.Count == 0)
        {
            var empty = new TextBlock { Text = "No emulator profiles configured yet. Click Configure emulators or Guided setup.", TextWrapping = TextWrapping.Wrap };
            empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            return new StackPanel { Spacing = 10, Children = { header, empty } };
        }

        return new StackPanel { Children = { header, wrap } };
    }

    private Control BuildFoldersTab()
    {
        var manageBtn = new Button
        {
            Content = Loc.T("UiEmulationManageFolders", "Manage folders"),
            Padding = new Thickness(13, 8)
        };
        manageBtn.Click += async (_, _) => await OpenToolsWindowAsync();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new TextBlock { Text = Loc.T("UiEmulationTabFolders", "Folders"), FontSize = 21, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                manageBtn
            }
        };
        Grid.SetColumn(manageBtn, 1);

        var sub = new TextBlock
        {
            Text = "Watched ROM folders automatically import matching console titles during scans.",
            Margin = new Thickness(0, 4, 0, 12),
            TextWrapping = TextWrapping.Wrap
        };
        sub[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var wrap = new WrapPanel { ItemSpacing = 10, LineSpacing = 10 };
        foreach (var folder in _folders)
        {
            var icon = WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.FolderCompact, 23, "AccentBrush", 1.7);
            icon.Margin = new Thickness(0, 2, 12, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;

            var pathText = new TextBlock { Text = folder.FolderPath, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            pathText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var exists = Directory.Exists(folder.FolderPath);
            var statusText = new TextBlock
            {
                Text = exists ? (folder.IncludeSubfolders ? "Ready · Includes subfolders" : "Ready") : "Folder not found",
                FontSize = 12,
                Margin = new Thickness(0, 4, 0, 0)
            };
            statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var info = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = string.IsNullOrWhiteSpace(folder.SystemKey) ? "ROM folder" : folder.SystemKey, FontWeight = FontWeight.SemiBold },
                    pathText,
                    statusText
                }
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { icon, info } };
            Grid.SetColumn(info, 1);

            var card = new Border
            {
                Width = 285,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = row
            };
            card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
            card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            card.PointerEntered += (_, _) => card[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            card.PointerExited += (_, _) => card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            card.PointerPressed += async (_, _) => await OpenToolsWindowAsync();
            wrap.Children.Add(card);
        }

        if (_folders.Count == 0)
        {
            var empty = new TextBlock { Text = "No ROM folders configured yet. Click Manage folders or Guided setup to add one.", TextWrapping = TextWrapping.Wrap };
            empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            return new StackPanel { Children = { header, sub, empty } };
        }

        return new StackPanel { Children = { header, sub, wrap } };
    }

    private Control BuildRetroAchievementsTab()
    {
        var userBox = new TextBox { PlaceholderText = "RetroAchievements username", Height = 36 };
        var keyBox = new TextBox { PlaceholderText = "Web API key", PasswordChar = '●', Height = 36 };
        var modeBox = new ComboBox { Width = 135, Height = 36, ItemsSource = new[] { "Hardcore", "Softcore" }, SelectedIndex = 0 };
        var raStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        raStatus[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var connectBtn = new Button { Content = "Connect", Classes = { "accent" }, Height = 36, Padding = new Thickness(14, 6) };
        var disconnectBtn = new Button { Content = "Disconnect", Height = 36, Padding = new Thickness(14, 6) };
        var openToolsBtn = new Button { Content = "Link ROM hashes & view achievements", Height = 36, Padding = new Thickness(14, 6) };
        openToolsBtn.Click += async (_, _) => await OpenToolsWindowAsync();

        if (_coreServices?.RetroAchievements is { } ra)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var saved = await ra.GetSavedAccountAsync(_lifetime.Token).ConfigureAwait(false);
                    var mode = await ra.GetPreferredModeAsync(_lifetime.Token).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_closed) return;
                        if (saved is not null)
                        {
                            userBox.Text = saved.DisplayName;
                            raStatus.Text = $"Connected as {saved.DisplayName}.";
                        }
                        else
                        {
                            raStatus.Text = "Connect your RetroAchievements account to track classic console trophies.";
                        }
                        modeBox.SelectedIndex = mode == AchievementMode.Softcore ? 1 : 0;
                    });
                }
                catch { }
            });

            connectBtn.Click += async (_, _) =>
            {
                var u = userBox.Text?.Trim() ?? "";
                var k = keyBox.Text?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(u) || string.IsNullOrWhiteSpace(k))
                {
                    raStatus.Text = "Enter both your RetroAchievements username and Web API key.";
                    return;
                }
                connectBtn.IsEnabled = false;
                raStatus.Text = "Connecting to RetroAchievements…";
                try
                {
                    var mode = modeBox.SelectedIndex == 1 ? AchievementMode.Softcore : AchievementMode.Hardcore;
                    await ra.SetPreferredModeAsync(mode, _lifetime.Token);
                    var acc = await ra.ConnectAsync(u, k, _lifetime.Token);
                    keyBox.Clear();
                    raStatus.Text = $"Connected as {acc.DisplayName}.";
                }
                catch (Exception ex) { raStatus.Text = ex.Message; }
                finally { connectBtn.IsEnabled = true; }
            };

            disconnectBtn.Click += async (_, _) =>
            {
                await ra.DisconnectAsync(_lifetime.Token);
                userBox.Clear();
                keyBox.Clear();
                raStatus.Text = "RetroAchievements account disconnected.";
            };
        }
        else
        {
            raStatus.Text = "Open BIOS, Config & Tools to manage RetroAchievements.";
            connectBtn.IsEnabled = false;
            disconnectBtn.IsEnabled = false;
        }

        var inputs = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12,
            Children = { userBox, keyBox }
        };
        Grid.SetColumn(keyBox, 1);

        var actions = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 8,
            Children = { modeBox, connectBtn, disconnectBtn, openToolsBtn }
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "RetroAchievements", FontSize = 19, FontWeight = FontWeight.SemiBold },
                    inputs,
                    actions,
                    raStatus
                }
            }
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    private async Task ScanRomsAsync()
    {
        if (_onScanRomsAsync is not null)
        {
            _statusText.Text = "Scanning configured ROM folders…";
            await _onScanRomsAsync();
            if (!_closed)
            {
                _statusText.Text = "ROM scan completed.";
                await RefreshDataAsync();
            }
            return;
        }
        await OpenToolsWindowAsync();
    }

    private async Task OpenSetupWizardAsync()
    {
        var wizard = new EmulationSetupWizardWindow(_store);
        await wizard.ShowDialog(OwnerHost);
        if (!_closed)
        {
            if (_onLibraryChangedAsync is not null) await _onLibraryChangedAsync();
            await RefreshDataAsync();
        }
    }

    private async Task OpenToolsWindowAsync()
    {
        var tools = new EmulationManagementWindow(_store, secrets: _secrets, romWatchService: _coreServices?.RomWatcher);
        await tools.ShowDialog(OwnerHost);
        if (!_closed)
        {
            if (_onLibraryChangedAsync is not null) await _onLibraryChangedAsync();
            await RefreshDataAsync();
        }
    }
}
