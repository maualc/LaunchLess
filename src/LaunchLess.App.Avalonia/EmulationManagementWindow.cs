using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-platform Avalonia hub for full Linux emulation parity:
/// BIOS verification (MD5/SHA-1 + open folder), layered reversible config, official Flathub/HTTPS installer,
/// reversible emulator config &amp; RetroAchievements sync (.bak), local DAT &amp; MAME -listxml importer,
/// ROM folder exclusions &amp; .m3u generation, retro scraping review, visual save states with thumbnails
/// and pre-resume safety snapshots, and OS evidence matrix.
/// </summary>
internal sealed class EmulationManagementWindow : Window
{
    private readonly LibraryStore _store;
    private readonly OfficialEmulatorInstallerService _installer = new();
    private readonly RomDatCatalogService _datService;
    private readonly RetroAchievementsBacklogSyncService _raBacklogSync;
    private readonly TabControl _tabs;
    private readonly ListBox _biosList;
    private readonly ComboBox _layerScopeCombo;
    private readonly TextBox _layerScopeKeyBox;
    private readonly ComboBox _layerAspectCombo;
    private readonly ListBox _layerResolvedList;
    private readonly ListBox _installerList;
    private readonly ComboBox _cfgProfileCombo;
    private readonly CheckBox _cfgFullscreen;
    private readonly CheckBox _cfgCleanExit;
    private readonly CheckBox _cfgUdp;
    private readonly CheckBox _cfgRaHardcore;
    private readonly CheckBox _cfgRaAutoBacklog;
    private readonly TextBox _cfgRaUser;
    private readonly TextBox _cfgUnifiedSaves;
    private readonly TextBox _cfgDiffBox;
    private readonly ComboBox _datSystemCombo;
    private readonly CheckBox _datExclBios;
    private readonly CheckBox _datExclClones;
    private readonly CheckBox _datExclNonWorking;
    private readonly CheckBox _datExclMahjong;
    private readonly ListBox _datSourcesList;
    private readonly ComboBox _folderCombo;
    private readonly TextBox _exclusionInput;
    private readonly CheckBox _exclusionRegex;
    private readonly ListBox _exclusionsList;
    private readonly ComboBox _reviewFilterCombo;
    private readonly ListBox _reviewList;
    private readonly ListBox _statesList;
    private readonly Image _stateThumbPreview;
    private readonly TextBlock _sharedTargetsText;
    private readonly ListBox _matrixList;
    private readonly TextBlock _statusText;

    private IReadOnlyList<EmulatorProfile> _profiles = [];
    private IReadOnlyList<RomScanFolder> _folders = [];
    private IReadOnlyList<RomFolderExclusion> _currentExclusions = [];
    private IReadOnlyList<EmulatorInstallPlan> _installPlans = [];
    private EmulatorConfigDiffPreview? _lastDiffPreview;
    private IReadOnlyList<RetroScrapingReviewItem> _reviewAll = [];
    private IReadOnlyList<(EmulatorSaveStateEntry Entry, SaveStateCompatibilityReport Compat, EmulatorProfile Profile, string RomPath, long GameId)> _stateRows = [];

    public int SupportMatrixCount => _matrixList.ItemCount;
    public int RetroReviewVisibleCount => _reviewList.ItemCount;
    public int SaveStateCount => _statesList.ItemCount;

    public EmulationManagementWindow(LibraryStore store, ResolvedAppearancePalette? palette = null)
    {
        _store = store;
        _datService = new RomDatCatalogService(store);
        _raBacklogSync = new RetroAchievementsBacklogSyncService(store);
        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = "Emulation, BIOS, Config & Save States";
        Width = 940;
        Height = 660;
        MinWidth = 720;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12
        };
        root.Children.Add(new TextBlock
        {
            Text = "Emulation, BIOS, official installers, config & save states",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(active, "TextBrush")
        });

        _biosList = StyledList(surfaceBrush, lineBrush);
        _layerScopeCombo = new ComboBox { Width = 140, ItemsSource = new[] { "Profile", "System", "Game" }, SelectedIndex = 0 };
        _layerScopeKeyBox = new TextBox { Width = 180, Text = "retroarch", PlaceholderText = "retroarch / snes / game:1" };
        _layerAspectCombo = new ComboBox { Width = 130, ItemsSource = new[] { "(Inherit)", "4:3", "16:9", "core" }, SelectedIndex = 0 };
        _layerResolvedList = StyledList(surfaceBrush, lineBrush);

        _installerList = StyledList(surfaceBrush, lineBrush);
        _cfgProfileCombo = new ComboBox { Width = 240 };
        _cfgFullscreen = new CheckBox { Content = "Fullscreen", IsChecked = true };
        _cfgCleanExit = new CheckBox { Content = "Clean exit hotkey (Esc/gamepad)", IsChecked = true };
        _cfgUdp = new CheckBox { Content = "RetroArch UDP overlay commands", IsThreeState = true, IsChecked = null };
        _cfgRaHardcore = new CheckBox { Content = "RetroAchievements Hardcore", IsChecked = false };
        _cfgRaAutoBacklog = new CheckBox { Content = "Auto-update Backlog from RetroAchievements", IsChecked = false };
        _cfgRaUser = new TextBox { Width = 180, PlaceholderText = "RA username (optional)" };
        _cfgUnifiedSaves = new TextBox { Width = 260, PlaceholderText = "Unified saves folder (optional)" };
        _cfgDiffBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, Height = 120, TextWrapping = TextWrapping.Wrap };

        _datSystemCombo = new ComboBox
        {
            Width = 220,
            ItemsSource = EmulationSystemCatalog.All.Select(s => $"{s.Key} · {s.DisplayName}").ToArray(),
            SelectedIndex = 0
        };
        _datExclBios = new CheckBox { Content = "Exclude BIOS", IsChecked = true };
        _datExclClones = new CheckBox { Content = "Exclude clones", IsChecked = true };
        _datExclNonWorking = new CheckBox { Content = "Exclude non-working", IsChecked = true };
        _datExclMahjong = new CheckBox { Content = "Exclude Mahjong/Casino", IsChecked = true };
        _datSourcesList = StyledList(surfaceBrush, lineBrush);

        _folderCombo = new ComboBox { Width = 320 };
        _folderCombo.SelectionChanged += async (_, _) => await RefreshExclusionsAsync();
        _exclusionInput = new TextBox { Width = 220, PlaceholderText = "*BIOS*, *(Beta)*, saves/*" };
        _exclusionRegex = new CheckBox { Content = "Regex", IsChecked = false };
        _exclusionsList = StyledList(surfaceBrush, lineBrush);

        _reviewFilterCombo = new ComboBox
        {
            Width = 220,
            ItemsSource = new[] { "All", "No match", "Multiple editions", "Missing media", "Pending retry" },
            SelectedIndex = 0
        };
        _reviewFilterCombo.SelectionChanged += (_, _) => ApplyRetroReviewFilter();
        _reviewList = StyledList(surfaceBrush, lineBrush);

        _statesList = StyledList(surfaceBrush, lineBrush);
        _statesList.SelectionChanged += (_, _) => UpdateSelectedStateThumbnail();
        _stateThumbPreview = new Image { MaxHeight = 130, Stretch = Stretch.Uniform };
        _sharedTargetsText = new TextBlock { Foreground = accentBrush, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        _matrixList = StyledList(surfaceBrush, lineBrush);

        _tabs = new TabControl();
        _tabs.Items.Add(BuildBiosAndLayersTab(mutedBrush));
        _tabs.Items.Add(BuildOfficialInstallerTab(mutedBrush));
        _tabs.Items.Add(BuildConfigSyncTab(mutedBrush));
        _tabs.Items.Add(BuildDatAndMameTab(mutedBrush));
        _tabs.Items.Add(BuildFolderExclusionsTab(mutedBrush));
        _tabs.Items.Add(BuildRetroReviewTab(mutedBrush));
        _tabs.Items.Add(BuildSaveStatesTab(mutedBrush, surfaceBrush, lineBrush));
        _tabs.Items.Add(BuildSupportMatrixTab(mutedBrush));
        Grid.SetRow(_tabs, 1);
        root.Children.Add(_tabs);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _statusText = new TextBlock { Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var closeBtn = new Button { Content = "Close", IsCancel = true, MinWidth = 100 };
        closeBtn.Click += (_, _) => Close();
        footer.Children.Add(_statusText);
        Grid.SetColumn(closeBtn, 1);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        PopulateSupportMatrix();
        PopulateInstallPlans();
        Opened += async (_, _) => await RefreshAllAsync();
    }

    internal async Task RefreshAllAsync()
    {
        _profiles = await _store.GetEmulatorProfilesAsync();
        _folders = await _store.GetRomScanFoldersAsync();
        _cfgProfileCombo.ItemsSource = _profiles.Select(p => p.Name).ToArray();
        if (_profiles.Count > 0 && _cfgProfileCombo.SelectedIndex < 0) _cfgProfileCombo.SelectedIndex = 0;
        _cfgRaAutoBacklog.IsChecked = await _raBacklogSync.IsEnabledAsync();

        _folderCombo.ItemsSource = _folders.Select(f => $"[{f.SystemKey}] {f.FolderPath}").ToArray();
        if (_folders.Count > 0 && _folderCombo.SelectedIndex < 0) _folderCombo.SelectedIndex = 0;

        await RefreshBiosAsync();
        await RefreshLayeredConfigAsync();
        await RefreshDatSourcesAsync();
        await RefreshExclusionsAsync();
        await RefreshRetroReviewAsync();
        await RefreshSaveStatesAsync();
    }

    internal void SelectReviewFilter(RetroScrapingReviewFilter filter)
    {
        _reviewFilterCombo.SelectedIndex = filter switch
        {
            RetroScrapingReviewFilter.NoMatch => 1,
            RetroScrapingReviewFilter.MultipleEditions => 2,
            RetroScrapingReviewFilter.MissingMedia => 3,
            RetroScrapingReviewFilter.PendingRetry => 4,
            _ => 0
        };
        ApplyRetroReviewFilter();
    }

    internal async Task SaveLayerAsync(EmulatorConfigLayerScope scope, string key, string? aspectRatio, bool? fullscreen)
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var updated = EmulatorLayeredConfigService.SetLayer(doc, scope, key, new EmulatorLayerValues(null, aspectRatio, fullscreen));
        await EmulatorLayeredConfigService.SaveAsync(_store, updated);
        await RefreshLayeredConfigAsync();
        _statusText.Text = $"Saved {scope} layer ({key}).";
    }

    internal async Task RevertLayerAsync(EmulatorConfigLayerScope scope, string key)
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var updated = EmulatorLayeredConfigService.RevertLayer(doc, scope, key);
        await EmulatorLayeredConfigService.SaveAsync(_store, updated);
        await RefreshLayeredConfigAsync();
        _statusText.Text = $"Reverted {scope} layer ({key}).";
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Left:
                _tabs.SelectedIndex = Math.Max(0, _tabs.SelectedIndex - 1);
                break;
            case GamepadNavigationAction.Right:
                _tabs.SelectedIndex = Math.Min(_tabs.ItemCount - 1, _tabs.SelectedIndex + 1);
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private TabItem BuildBiosAndLayersTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var topBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var checkBios = new Button { Content = "Check local BIOS (MD5 / SHA-1)", Classes = { "accent" } };
        checkBios.Click += async (_, _) => await RefreshBiosAsync();
        var openBiosDir = new Button { Content = "Open local BIOS folder" };
        openBiosDir.Click += (_, _) => OpenLocalBiosDirectory();
        topBar.Children.Add(checkBios);
        topBar.Children.Add(openBiosDir);
        grid.Children.Add(topBar);
        Grid.SetRow(_biosList, 1);
        grid.Children.Add(_biosList);

        var layerHeader = new TextBlock { Text = "Layered config (Profile → System → Game)", FontWeight = FontWeight.SemiBold, Foreground = muted };
        Grid.SetRow(layerHeader, 2);
        grid.Children.Add(layerHeader);

        var layerBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        layerBar.Children.Add(_layerScopeCombo);
        layerBar.Children.Add(_layerScopeKeyBox);
        layerBar.Children.Add(_layerAspectCombo);
        var saveLayer = new Button { Content = "Save layer" };
        saveLayer.Click += async (_, _) =>
        {
            var scope = _layerScopeCombo.SelectedIndex switch
            {
                1 => EmulatorConfigLayerScope.System,
                2 => EmulatorConfigLayerScope.Game,
                _ => EmulatorConfigLayerScope.Profile
            };
            var aspect = _layerAspectCombo.SelectedIndex <= 0 ? null : _layerAspectCombo.SelectedItem?.ToString();
            await SaveLayerAsync(scope, _layerScopeKeyBox.Text?.Trim() ?? "", aspect, null);
        };
        var revertLayer = new Button { Content = "Revert layer" };
        revertLayer.Click += async (_, _) =>
        {
            var scope = _layerScopeCombo.SelectedIndex switch
            {
                1 => EmulatorConfigLayerScope.System,
                2 => EmulatorConfigLayerScope.Game,
                _ => EmulatorConfigLayerScope.Profile
            };
            await RevertLayerAsync(scope, _layerScopeKeyBox.Text?.Trim() ?? "");
        };
        layerBar.Children.Add(saveLayer);
        layerBar.Children.Add(revertLayer);
        Grid.SetRow(layerBar, 3);
        grid.Children.Add(layerBar);

        Grid.SetRow(_layerResolvedList, 4);
        grid.Children.Add(_layerResolvedList);
        return new TabItem { Header = "BIOS & Layers", Content = grid };
    }

    private TabItem BuildOfficialInstallerTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(new TextBlock
        {
            Text = "Install open-source emulators via official Flathub/Flatpak or open their official HTTPS website. LaunchLess never hosts third-party binaries.",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(_installerList, 1);
        grid.Children.Add(_installerList);

        var bar = new WrapPanel { ItemSpacing = 8 };
        var installBtn = new Button { Content = "Install via Flatpak / system manager", Classes = { "accent" } };
        installBtn.Click += async (_, _) => await InstallSelectedPlanAsync();
        var webBtn = new Button { Content = "Open official website" };
        webBtn.Click += (_, _) => OpenSelectedOfficialWebsite();
        bar.Children.Add(installBtn);
        bar.Children.Add(webBtn);
        Grid.SetRow(bar, 2);
        grid.Children.Add(bar);
        return new TabItem { Header = "Official Installer", Content = grid };
    }

    private TabItem BuildConfigSyncTab(IBrush muted)
    {
        var scroll = new ScrollViewer();
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        stack.Children.Add(new TextBlock
        {
            Text = "Reversible emulator configuration & RetroAchievements propagation (always writes an atomic .launchless.bak backup first).",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        var row1 = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
        row1.Children.Add(_cfgProfileCombo);
        row1.Children.Add(_cfgRaUser);
        row1.Children.Add(_cfgUnifiedSaves);
        stack.Children.Add(row1);

        var row2 = new WrapPanel { ItemSpacing = 12, LineSpacing = 6 };
        row2.Children.Add(_cfgFullscreen);
        row2.Children.Add(_cfgCleanExit);
        row2.Children.Add(_cfgUdp);
        row2.Children.Add(_cfgRaHardcore);
        row2.Children.Add(_cfgRaAutoBacklog);
        stack.Children.Add(row2);

        var actions = new WrapPanel { ItemSpacing = 8 };
        var previewBtn = new Button { Content = "Preview diff" };
        previewBtn.Click += (_, _) => BuildConfigDiffPreview();
        var applyBtn = new Button { Content = "Apply with .bak backup", Classes = { "accent" } };
        applyBtn.Click += async (_, _) => await ApplyConfigDiffAsync();
        var restoreBtn = new Button { Content = "Restore .bak backup" };
        restoreBtn.Click += (_, _) => RestoreConfigBackup();
        actions.Children.Add(previewBtn);
        actions.Children.Add(applyBtn);
        actions.Children.Add(restoreBtn);
        stack.Children.Add(actions);

        stack.Children.Add(_cfgDiffBox);
        scroll.Content = stack;
        return new TabItem { Header = "Config & RA", Content = scroll };
    }

    private TabItem BuildDatAndMameTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(new TextBlock
        {
            Text = "Import local No-Intro/Redump .dat XML files or query your local MAME executable (-listxml) offline.",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        var bar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        bar.Children.Add(_datSystemCombo);
        var importDat = new Button { Content = "Import .dat XML", Classes = { "accent" } };
        importDat.Click += async (_, _) => await ImportDatAsync();
        var importMame = new Button { Content = "Read local MAME -listxml" };
        importMame.Click += async (_, _) => await ImportMameAsync();
        bar.Children.Add(importDat);
        bar.Children.Add(importMame);
        Grid.SetRow(bar, 1);
        grid.Children.Add(bar);

        var filters = new WrapPanel { ItemSpacing = 12, LineSpacing = 4 };
        filters.Children.Add(_datExclBios);
        filters.Children.Add(_datExclClones);
        filters.Children.Add(_datExclNonWorking);
        filters.Children.Add(_datExclMahjong);
        Grid.SetRow(filters, 2);
        grid.Children.Add(filters);

        Grid.SetRow(_datSourcesList, 3);
        grid.Children.Add(_datSourcesList);
        return new TabItem { Header = "DATs & MAME", Content = grid };
    }

    private TabItem BuildFolderExclusionsTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(new TextBlock
        {
            Text = "Exclude BIOS files, prototypes, saves, or custom glob/regex patterns per configured ROM folder.",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        var row1 = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        row1.Children.Add(_folderCombo);
        row1.Children.Add(_exclusionInput);
        row1.Children.Add(_exclusionRegex);
        var addBtn = new Button { Content = "Add exclusion", Classes = { "accent" } };
        addBtn.Click += async (_, _) => await AddExclusionAsync();
        var delBtn = new Button { Content = "Remove selected" };
        delBtn.Click += async (_, _) => await DeleteSelectedExclusionAsync();
        row1.Children.Add(addBtn);
        row1.Children.Add(delBtn);
        Grid.SetRow(row1, 1);
        grid.Children.Add(row1);

        var presets = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var p in new[] { "*BIOS*", "[BIOS]*", "*(Beta)*", "*(Proto)*", "saves/*" })
        {
            var pattern = p;
            var btn = new Button { Content = $"+ {pattern}" };
            btn.Click += async (_, _) => await AddPresetExclusionAsync(pattern);
            presets.Children.Add(btn);
        }
        Grid.SetRow(presets, 2);
        grid.Children.Add(presets);

        Grid.SetRow(_exclusionsList, 3);
        grid.Children.Add(_exclusionsList);
        return new TabItem { Header = "Exclusions", Content = grid };
    }

    private TabItem BuildRetroReviewTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var bar = new WrapPanel { ItemSpacing = 8 };
        bar.Children.Add(_reviewFilterCombo);
        var refresh = new Button { Content = "Refresh retro review" };
        refresh.Click += async (_, _) => await RefreshRetroReviewAsync();
        bar.Children.Add(refresh);
        grid.Children.Add(bar);

        var hint = new TextBlock { Text = "Inspect region, variant, disc and missing media before applying retro metadata.", Foreground = muted, FontSize = 12 };
        Grid.SetRow(hint, 1);
        grid.Children.Add(hint);

        Grid.SetRow(_reviewList, 2);
        grid.Children.Add(_reviewList);
        return new TabItem { Header = "Retro review", Content = grid };
    }

    private TabItem BuildSaveStatesTab(IBrush muted, IBrush surface, IBrush line)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var bar = new WrapPanel { ItemSpacing = 8 };
        var refresh = new Button { Content = "Scan save states" };
        refresh.Click += async (_, _) => await RefreshSaveStatesAsync();
        var resume = new Button { Content = "Resume from state", Classes = { "accent" } };
        resume.Click += (_, _) => ResumeSelectedState();
        var snapshotFirst = new Button { Content = "Create safety snapshot first" };
        snapshotFirst.Click += async (_, _) => await CreateSafetySnapshotForSelectedStateAsync();
        bar.Children.Add(refresh);
        bar.Children.Add(resume);
        bar.Children.Add(snapshotFirst);
        grid.Children.Add(bar);

        Grid.SetRow(_sharedTargetsText, 1);
        grid.Children.Add(_sharedTargetsText);

        var contentGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,240"), ColumnSpacing = 12 };
        contentGrid.Children.Add(_statesList);
        var previewCard = new Border
        {
            Background = surface,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Child = _stateThumbPreview
        };
        Grid.SetColumn(previewCard, 1);
        contentGrid.Children.Add(previewCard);
        Grid.SetRow(contentGrid, 2);
        grid.Children.Add(contentGrid);

        var hint = new TextBlock
        {
            Text = "Direct state resume is enabled only when game, emulator format, core, and RetroAchievements mode are verified compatible.",
            Foreground = muted,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(hint, 3);
        grid.Children.Add(hint);
        return new TabItem { Header = "Save states", Content = grid };
    }

    private TabItem BuildSupportMatrixTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(new TextBlock
        {
            Text = "Emulator support and evidence level by operating system (synthetic vs real hardware).",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        Grid.SetRow(_matrixList, 1);
        grid.Children.Add(_matrixList);
        return new TabItem { Header = "Support matrix", Content = grid };
    }

    private void PopulateInstallPlans()
    {
        _installPlans = OfficialEmulatorInstallerService.GetAvailableInstallPlans();
        _installerList.ItemsSource = _installPlans.Select(p =>
            $"{p.DisplayName} · {(p.CanExecutePackageManager ? $"[{p.Method}] {p.PackageId}" : $"[Official HTTPS] {p.OfficialWebsiteUrl}")}").ToArray();
    }

    private async Task InstallSelectedPlanAsync()
    {
        if (_installerList.SelectedIndex < 0 || _installerList.SelectedIndex >= _installPlans.Count) return;
        var plan = _installPlans[_installerList.SelectedIndex];
        if (!plan.CanExecutePackageManager) { OpenSelectedOfficialWebsite(); return; }
        _statusText.Text = $"Running {plan.CommandPreview}…";
        var result = await _installer.ExecutePackageInstallAsync(plan, new Progress<string>(msg => _statusText.Text = msg));
        _statusText.Text = result.Summary;
    }

    private void OpenSelectedOfficialWebsite()
    {
        if (_installerList.SelectedIndex < 0 || _installerList.SelectedIndex >= _installPlans.Count) return;
        var plan = _installPlans[_installerList.SelectedIndex];
        if (string.IsNullOrWhiteSpace(plan.OfficialWebsiteUrl) || !EmulationCompliancePolicy.IsSafeExternalUrl(plan.OfficialWebsiteUrl)) return;
        var url = plan.OfficialWebsiteUrl;
        try
        {
            Process.Start(new ProcessStartInfo(OperatingSystem.IsLinux() ? "xdg-open" : url)
            {
                Arguments = OperatingSystem.IsLinux() ? url : "",
                UseShellExecute = !OperatingSystem.IsLinux()
            })?.Dispose();
            _statusText.Text = $"Opened official website: {url}";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private void OpenLocalBiosDirectory()
    {
        var dir = BiosVerificationService.ResolvePrimaryLocalBiosDirectory(_profiles);
        if (string.IsNullOrWhiteSpace(dir))
        {
            _statusText.Text = "No local BIOS folder detected yet. Configure RetroArch, DuckStation, or PCSX2 first.";
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(OperatingSystem.IsLinux() ? "xdg-open" : "explorer.exe", dir)
            {
                UseShellExecute = !OperatingSystem.IsLinux()
            })?.Dispose();
            _statusText.Text = $"Opened BIOS directory: {dir}";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private void BuildConfigDiffPreview()
    {
        if (_cfgProfileCombo.SelectedIndex < 0 || _cfgProfileCombo.SelectedIndex >= _profiles.Count)
        {
            _statusText.Text = "Select an emulator profile.";
            return;
        }
        var profile = _profiles[_cfgProfileCombo.SelectedIndex];
        var opts = new EmulatorConfigSyncOptions(
            RetroAchievementsUsername: string.IsNullOrWhiteSpace(_cfgRaUser.Text) ? null : _cfgRaUser.Text.Trim(),
            RetroAchievementsHardcore: _cfgRaHardcore.IsChecked == true,
            EnableFullscreen: _cfgFullscreen.IsChecked == true,
            EnableRetroArchLocalhostUdp: _cfgUdp.IsChecked,
            EnableCleanExitHotkey: _cfgCleanExit.IsChecked == true,
            UnifiedSavesDirectory: string.IsNullOrWhiteSpace(_cfgUnifiedSaves.Text) ? null : _cfgUnifiedSaves.Text.Trim());
        _lastDiffPreview = EmulatorConfigSyncService.BuildPreview(profile, opts);
        if (_lastDiffPreview is null || _lastDiffPreview.Changes.Count == 0)
        {
            _cfgDiffBox.Text = "No pending changes for this emulator profile.";
            return;
        }
        var lines = new List<string> { $"Target: {_lastDiffPreview.TargetFilePath}", $"Backup: {_lastDiffPreview.BackupFilePath}", "" };
        foreach (var c in _lastDiffPreview.Changes)
            lines.Add($"  {(string.IsNullOrEmpty(c.Section) ? "" : $"[{c.Section}] ")}{c.Key}: {(c.IsSecret ? "••••" : c.PreviousValue ?? "(unset)")} -> {(c.IsSecret ? "••••" : c.NewValue)}");
        _cfgDiffBox.Text = string.Join(Environment.NewLine, lines);
        _statusText.Text = $"Preview ready ({_lastDiffPreview.Changes.Count} changes).";
    }

    private async Task ApplyConfigDiffAsync()
    {
        await _raBacklogSync.SetEnabledAsync(_cfgRaAutoBacklog.IsChecked == true);
        if (_lastDiffPreview is null) { BuildConfigDiffPreview(); return; }
        if (_lastDiffPreview.Changes.Count == 0) return;
        var applied = await EmulatorConfigSyncService.ApplyPreviewAsync(_lastDiffPreview);
        _statusText.Text = applied ? $"Applied config with backup at {_lastDiffPreview.BackupFilePath}." : "No changes applied.";
        _lastDiffPreview = null;
    }

    private void RestoreConfigBackup()
    {
        if (_cfgProfileCombo.SelectedIndex < 0 || _cfgProfileCombo.SelectedIndex >= _profiles.Count) return;
        var path = EmulatorConfigSyncService.ResolveConfigFilePath(_profiles[_cfgProfileCombo.SelectedIndex]);
        _statusText.Text = path is not null && EmulatorConfigSyncService.RestoreBackup(path)
            ? $"Restored .launchless.bak backup to {path}."
            : "No .launchless.bak backup found for this profile.";
    }

    private DatImportFilterOptions CurrentDatFilters() => new(
        ExcludeBios: _datExclBios.IsChecked == true,
        ExcludeClones: _datExclClones.IsChecked == true,
        ExcludeNotWorking: _datExclNonWorking.IsChecked == true,
        ExcludeMahjongCasino: _datExclMahjong.IsChecked == true);

    private async Task ImportDatAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select local DAT XML file",
            AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        var sysKey = (_datSystemCombo.SelectedItem?.ToString() ?? "arcade").Split(' ')[0];
        var source = await _datService.ImportDatFileAsync(sysKey, path, CurrentDatFilters());
        await RefreshDatSourcesAsync();
        _statusText.Text = $"Imported {source.EntryCount} entries for {sysKey}.";
    }

    private async Task ImportMameAsync()
    {
        var mame = _profiles.FirstOrDefault(p => p.PresetKey.Equals("mame", StringComparison.OrdinalIgnoreCase) && File.Exists(p.ExecutablePath));
        var exe = mame?.ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Select local mame binary", AllowMultiple = false });
            exe = files.FirstOrDefault()?.TryGetLocalPath();
        }
        if (string.IsNullOrWhiteSpace(exe)) return;
        _statusText.Text = "Running local mame -listxml…";
        var source = await _datService.ImportFromLocalMameExecutableAsync(exe, "arcade", CurrentDatFilters());
        await RefreshDatSourcesAsync();
        _statusText.Text = $"Imported {source.EntryCount} MAME entries.";
    }

    private async Task RefreshDatSourcesAsync()
    {
        var sources = await _store.GetUserDatSourcesAsync();
        _datSourcesList.ItemsSource = sources.Select(s => $"[{s.SystemKey}] {s.Format} · {s.EntryCount} entries · {s.FilePath}").ToArray();
    }

    private async Task RefreshExclusionsAsync()
    {
        if (_folderCombo.SelectedIndex < 0 || _folderCombo.SelectedIndex >= _folders.Count)
        {
            _currentExclusions = [];
            _exclusionsList.ItemsSource = Array.Empty<string>();
            return;
        }
        var folder = _folders[_folderCombo.SelectedIndex];
        _currentExclusions = await _store.GetRomFolderExclusionsAsync(folder.Id);
        _exclusionsList.ItemsSource = _currentExclusions.Select(e => $"{e.Pattern} [{(e.IsRegex ? "Regex" : "Glob")}]").ToArray();
    }

    private async Task AddExclusionAsync()
    {
        if (_folderCombo.SelectedIndex < 0 || _folderCombo.SelectedIndex >= _folders.Count) return;
        var pattern = _exclusionInput.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(pattern)) return;
        await _store.SaveRomFolderExclusionAsync(new RomFolderExclusion(0, _folders[_folderCombo.SelectedIndex].Id, pattern, _exclusionRegex.IsChecked == true, true));
        _exclusionInput.Text = "";
        await RefreshExclusionsAsync();
        _statusText.Text = $"Saved exclusion «{pattern}».";
    }

    private async Task AddPresetExclusionAsync(string pattern)
    {
        if (_folderCombo.SelectedIndex < 0 || _folderCombo.SelectedIndex >= _folders.Count) return;
        await _store.SaveRomFolderExclusionAsync(new RomFolderExclusion(0, _folders[_folderCombo.SelectedIndex].Id, pattern, false, true));
        await RefreshExclusionsAsync();
        _statusText.Text = $"Added preset exclusion «{pattern}».";
    }

    private async Task DeleteSelectedExclusionAsync()
    {
        if (_exclusionsList.SelectedIndex < 0 || _exclusionsList.SelectedIndex >= _currentExclusions.Count) return;
        var item = _currentExclusions[_exclusionsList.SelectedIndex];
        await _store.DeleteRomFolderExclusionAsync(item.Id);
        await RefreshExclusionsAsync();
        _statusText.Text = $"Removed exclusion «{item.Pattern}».";
    }

    private async Task RefreshBiosAsync()
    {
        var profiles = await _store.GetEmulatorProfilesAsync();
        var verifier = new BiosVerificationService();
        var rows = new List<string>();
        foreach (var system in new[] { "ps1", "ps2", "gba", "snes", "saturn", "dreamcast", "segacd", "pcenginecd" })
        {
            foreach (var entry in verifier.VerifySystem(system, profiles))
                rows.Add($"[{system.ToUpperInvariant()}] {entry.Requirement.FileName} · {entry.Status}" + (entry.ActualSizeBytes is { } sz ? $" ({sz:N0} B)" : ""));
        }
        foreach (var duck in profiles.Where(DuckStationAdapterService.IsDuckStationProfile))
        {
            var report = DuckStationAdapterService.InspectReadiness(duck, "");
            rows.Add($"[DuckStation] {duck.Name} · Exe={report.ExecutablePresent} · PS1 BIOS={report.HasVerifiedPs1Bios} · {report.Capabilities.InEmulatorMenuHint}");
        }
        _biosList.ItemsSource = rows;
    }

    private async Task RefreshLayeredConfigAsync()
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var resolved = EmulatorLayeredConfigService.Resolve(doc, "retroarch", "snes", "game:1");
        _layerResolvedList.ItemsSource = resolved.Settings
            .Select(s => $"{s.DisplayName}: {s.EffectiveValue ?? "(default)"} · {s.InheritanceLabel}")
            .ToArray();
    }

    private async Task RefreshRetroReviewAsync()
    {
        var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        var links = await RetroScrapingReviewService.LoadLocalMediaLinksAsync(_store);
        var snapshots = await _store.GetMetadataSnapshotsAsync(games.Select(g => g.Id));
        var items = new List<RetroScrapingReviewItem>();
        foreach (var game in games)
        {
            var emu = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Emulador");
            if (emu is null) continue;
            var edition = RetroScrapingReviewService.ParseEditionFromFileName(emu.ExternalId);
            var snapshot = snapshots.GetValueOrDefault(game.Id);
            var missing = new List<MetadataImageRole>();
            if (string.IsNullOrWhiteSpace(game.CoverPath) && snapshot?.Images.ContainsKey(MetadataImageRole.Cover) != true)
                missing.Add(MetadataImageRole.Cover);
            var confirmed = snapshot?.Associations.FirstOrDefault();
            links.TryGetValue(emu.ExternalId, out var local);
            items.Add(new RetroScrapingReviewItem(
                game.Id, emu.ExternalId, game.Platform, edition,
                RetroArcadeRelation.Standalone, null,
                confirmed is { Key: not null } ? 1 : 0,
                confirmed?.Key, confirmed?.Value.ExternalId,
                missing, null, local,
                snapshot?.Fields.Values.Any(f => f.IsManualOverride) == true));
        }
        _reviewAll = items;
        ApplyRetroReviewFilter();
    }

    private void ApplyRetroReviewFilter()
    {
        var filter = _reviewFilterCombo.SelectedIndex switch
        {
            1 => RetroScrapingReviewFilter.NoMatch,
            2 => RetroScrapingReviewFilter.MultipleEditions,
            3 => RetroScrapingReviewFilter.MissingMedia,
            4 => RetroScrapingReviewFilter.PendingRetry,
            _ => RetroScrapingReviewFilter.All
        };
        var filtered = RetroScrapingReviewService.FilterItems(_reviewAll, filter);
        _reviewList.ItemsSource = filtered.Select(item =>
        {
            var region = string.IsNullOrEmpty(item.Edition.Region) ? "" : $" [{item.Edition.Region}]";
            var variant = string.IsNullOrEmpty(item.Edition.Variant) ? "" : $" · {item.Edition.Variant}";
            var status = item.ConfirmedProviderId ?? "No match";
            return $"{item.Edition.CleanTitle}{region}{variant} ({item.SystemKey}) · {status}";
        }).ToArray();
    }

    private async Task RefreshSaveStatesAsync()
    {
        var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        var rows = new List<(EmulatorSaveStateEntry, SaveStateCompatibilityReport, EmulatorProfile, string, long)>();
        var sharedNotices = new List<string>();
        foreach (var game in games)
        {
            foreach (var copy in game.SourceCopies.Where(c => !c.IsRetired && c.Store == "Emulador"))
            {
                var (emulated, profile, _) = await _store.ResolveEmulatedCopyAsync(copy);
                if (profile is null) continue;
                var detailed = EmulatorSaveManagerService.ScanSaveStatesDetailed(profile, emulated.ExternalId);
                foreach (var shared in detailed.SharedTargets)
                    sharedNotices.Add(shared.Description);
                var cfg = EmulatorConfigSyncService.ResolveConfigFilePath(profile);
                var hc = profile.PresetKey.Equals("retroarch", StringComparison.OrdinalIgnoreCase)
                    ? RetroArchUdpClient.ReadHardcoreModeFromConfig(cfg)
                    : RetroArchHardcoreMode.Disabled;
                foreach (var state in detailed.Assigned)
                {
                    var compat = EmulatorSaveManagerService.EvaluateCompatibility(state, profile, emulated.ExternalId, hc);
                    rows.Add((state, compat, profile, emulated.ExternalId, game.Id));
                }
            }
        }
        _stateRows = rows;
        _statesList.ItemsSource = rows.Select(r =>
            $"{r.Item1.FileName} · {r.Item3.Name} · {(r.Item1.SlotNumber is { } s ? $"slot {s}" : "—")} · {r.Item2.Status}" +
            (r.Item1.ThumbnailPath is not null ? " · [Thumb]" : "")).ToArray();
        if (sharedNotices.Count > 0)
        {
            _sharedTargetsText.Text = "⚠ " + string.Join(" · ", sharedNotices.Distinct());
            _sharedTargetsText.IsVisible = true;
        }
        else
        {
            _sharedTargetsText.IsVisible = false;
        }
        UpdateSelectedStateThumbnail();
    }

    private void UpdateSelectedStateThumbnail()
    {
        _stateThumbPreview.Source = null;
        if (_statesList.SelectedIndex < 0 || _statesList.SelectedIndex >= _stateRows.Count) return;
        var thumb = _stateRows[_statesList.SelectedIndex].Entry.ThumbnailPath;
        if (string.IsNullOrWhiteSpace(thumb) || !File.Exists(thumb)) return;
        try
        {
            if (new FileInfo(thumb).Length <= 4 * 1024 * 1024)
            {
                using var stream = File.OpenRead(thumb);
                _stateThumbPreview.Source = Bitmap.DecodeToWidth(stream, 240);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppDiagnosticsLog.Warning("AvaloniaEmulation", "Could not decode save state thumbnail.", ex);
        }
    }

    private async Task CreateSafetySnapshotForSelectedStateAsync()
    {
        if (_statesList.SelectedIndex < 0 || _statesList.SelectedIndex >= _stateRows.Count) return;
        var (_, _, profile, _, gameId) = _stateRows[_statesList.SelectedIndex];
        try
        {
            await EmulatorSaveManagerService.RegisterEmulatorSaveTargetsForGameAsync(_store, gameId, profile);
            var snapshots = new GameSaveSnapshotService(_store, _ => false);
            var manifest = await snapshots.CreateAsync(gameId);
            _statusText.Text = $"Safety snapshot created: {manifest.SnapshotId}";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private void ResumeSelectedState()
    {
        if (_statesList.SelectedIndex < 0 || _statesList.SelectedIndex >= _stateRows.Count) return;
        var (entry, compat, profile, romPath, _) = _stateRows[_statesList.SelectedIndex];
        if (!compat.CanDirectResume)
        {
            _statusText.Text = compat.Reason;
            return;
        }
        var tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "ResumeStates");
        var args = EmulatorSaveManagerService.BuildResumeLaunchArguments(profile, romPath, entry, tempDir);
        if (args is null)
        {
            _statusText.Text = compat.Reason;
            return;
        }
        try
        {
            var psi = new ProcessStartInfo(profile.ExecutablePath)
            {
                WorkingDirectory = Path.GetDirectoryName(profile.ExecutablePath) ?? "",
                UseShellExecute = false
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            Process.Start(psi);
            _statusText.Text = $"Resuming {entry.FileName} in {profile.Name}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _statusText.Text = error.Message;
        }
    }

    private void PopulateSupportMatrix()
    {
        _matrixList.ItemsSource = EmulationSupportMatrix.Entries
            .Select(e => $"[{e.OperatingSystem}] {e.DisplayName} ({e.EvidenceLevel}) · LiveOverlay={YesNo(e.LiveOverlayActions)} · Shaders={YesNo(e.ReversibleShaders)} · Layers={YesNo(e.LayeredConfig)} · ResumeState={YesNo(e.DirectStateResume)} · {e.Notes}")
            .ToArray();
    }

    private static string YesNo(bool value) => value ? "Yes" : "No";

    private static ListBox StyledList(IBrush bg, IBrush border) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8)
    };
}
