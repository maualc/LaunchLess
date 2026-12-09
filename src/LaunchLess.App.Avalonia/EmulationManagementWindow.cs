using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Emulation;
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
/// Emulator CRUD + launch/extension preview, BIOS verification (MD5/SHA-1 + open folder),
/// dynamic layered reversible config, official Flathub/HTTPS installer, reversible emulator config &amp;
/// RetroAchievements sync (.bak), RetroAchievements manual ROM link &amp; auto-index,
/// local DAT &amp; MAME -listxml importer, ROM folder watch &amp; exclusions, retro scraping review,
/// visual save states with thumbnails and pre-resume safety snapshots, and OS evidence matrix.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416", Justification = "Linux-only services are guarded with OperatingSystem.IsLinux().")]
internal sealed class EmulationManagementWindow : Window
{
    private const string RomWatchEnabledPreference = "emulation.romFolderWatch.enabled";

    private sealed record EmulatedRomLinkRow(
        long GameId,
        long CopyId,
        string GameTitle,
        string RomPath,
        string SystemKey,
        int RaConsoleId,
        string? RomHash,
        string? LinkedRaGameId,
        string? LinkedRaTitle)
    {
        public override string ToString()
        {
            var ra = string.IsNullOrWhiteSpace(LinkedRaGameId)
                ? "Unlinked"
                : $"RA #{LinkedRaGameId}{(string.IsNullOrWhiteSpace(LinkedRaTitle) ? "" : $" · {LinkedRaTitle}")}";
            return $"{GameTitle} [{SystemKey}] · {ra}";
        }
    }

    private sealed record LayerTargetChoice(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly LibraryStore _store;
    private readonly ResolvedAppearancePalette _palette;
    private readonly ISecretProtector? _secrets;
    private readonly LinuxRomFolderWatchService? _romWatch;
    private readonly bool _ownsRomWatch;
    private readonly HttpClient _raHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly OfficialEmulatorInstallerService _installer = new();
    private readonly RomDatCatalogService _datService;
    private readonly RetroAchievementsBacklogSyncService _raBacklogSync;
    private readonly TabControl _tabs;

    // Emulator CRUD + Preview
    private readonly ListBox _emuProfilesList;
    private readonly ComboBox _emuPresetCombo;
    private readonly TextBox _emuNameBox;
    private readonly ComboBox _emuSystemCombo;
    private readonly TextBox _emuExeBox;
    private readonly TextBox _emuArgsBox;
    private readonly TextBox _emuWorkDirBox;
    private readonly TextBox _emuCoreBox;
    private readonly CheckBox _emuEnabledBox;
    private readonly TextBlock _emuExtensionsPreview;
    private readonly TextBox _emuCommandPreview;
    private readonly Border _emuValidationCard;
    private readonly TextBlock _emuValidationHeader;
    private readonly StackPanel _emuValidationChecksPanel;
    private long _editingProfileId;
    private bool _syncingEmuEditor;

    // BIOS & Dynamic Layers
    private readonly ListBox _biosList;
    private readonly ComboBox _layerProfileCombo;
    private readonly ComboBox _layerSystemCombo;
    private readonly ComboBox _layerGameCombo;
    private readonly ComboBox _layerScopeCombo;
    private readonly TextBox _layerScopeKeyBox;
    private readonly ComboBox _layerAspectCombo;
    private readonly ListBox _layerResolvedList;
    private bool _syncingLayerSelectors;

    // Installer & Config Sync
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

    // RetroAchievements Manual ROM Link
    private readonly ListBox _raRomList;
    private readonly ComboBox _raConsoleCombo;
    private readonly TextBox _raSearchBox;
    private readonly ListBox _raCatalogList;
    private readonly TextBox _raManualIdBox;
    private readonly TextBlock _raAccountStatus;

    // DATs & MAME
    private readonly ComboBox _datSystemCombo;
    private readonly CheckBox _datExclBios;
    private readonly CheckBox _datExclClones;
    private readonly CheckBox _datExclNonWorking;
    private readonly CheckBox _datExclMahjong;
    private readonly ListBox _datSourcesList;

    // ROM Folders Watch & Exclusions
    private readonly CheckBox _romWatchEnabledBox;
    private readonly TextBlock _romWatchStatusText;
    private readonly ListBox _romWatchFoldersList;
    private readonly ComboBox _folderCombo;
    private readonly TextBox _exclusionInput;
    private readonly CheckBox _exclusionRegex;
    private readonly ListBox _exclusionsList;

    // Review, Save States & Matrix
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
    private IReadOnlyList<RetroScrapingReviewItem> _reviewFiltered = [];
    private IReadOnlyList<EmulatedRomLinkRow> _raRomRows = [];
    private IReadOnlyList<RetroAchievementsCatalogGame> _raCatalogResults = [];
    private IReadOnlyList<(EmulatorSaveStateEntry Entry, SaveStateCompatibilityReport Compat, EmulatorProfile Profile, string RomPath, long GameId)> _stateRows = [];
    private bool _closed;

    public int SupportMatrixCount => _matrixList.ItemCount;
    public int RetroReviewVisibleCount => _reviewList.ItemCount;
    public int SaveStateCount => _statesList.ItemCount;

    public EmulationManagementWindow(
        LibraryStore store,
        ResolvedAppearancePalette? palette = null,
        ISecretProtector? secrets = null,
        LinuxRomFolderWatchService? romWatchService = null)
    {
        _store = store;
        _secrets = secrets;
        _ownsRomWatch = romWatchService is null && OperatingSystem.IsLinux();
        _romWatch = romWatchService ?? (OperatingSystem.IsLinux() ? new LinuxRomFolderWatchService() : null);
        if (_romWatch is not null) _romWatch.DirtyFoldersChanged += OnRomWatchDirtyChanged;
        _datService = new RomDatCatalogService(store);
        _raBacklogSync = new RetroAchievementsBacklogSyncService(store);

        var active = palette ?? AvaloniaAppearanceService.Current;
        _palette = active;
        Title = "Emulation, BIOS, Config & Save States";
        Width = 1040;
        Height = 700;
        MinWidth = 760;
        MinHeight = 540;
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
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        headerGrid.Children.Add(new TextBlock
        {
            Text = "Emulation, BIOS, official installers, config, RetroAchievements & save states",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = AvaloniaAppearanceService.Brush(active, "TextBrush")
        });
        var setupWizardBtn = new Button
        {
            Content = "Setup Wizard…",
            Classes = { "accent" },
            VerticalAlignment = VerticalAlignment.Center
        };
        setupWizardBtn.Click += async (_, _) => await OpenSetupWizardAsync();
        Grid.SetColumn(setupWizardBtn, 1);
        headerGrid.Children.Add(setupWizardBtn);
        root.Children.Add(headerGrid);

        // --- Emulator CRUD + Preview controls ---
        _emuProfilesList = StyledList(surfaceBrush, lineBrush);
        _emuProfilesList.SelectionChanged += (_, _) => LoadSelectedEmulatorIntoEditor();

        var presetItems = new List<string> { "custom · Custom emulator" };
        presetItems.AddRange(EmulatorPresetCatalog.Presets.Select(p => $"{p.PresetKey} · {p.DisplayName}"));
        _emuPresetCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = presetItems, SelectedIndex = 0 };
        _emuPresetCombo.SelectionChanged += (_, _) => OnEmulatorPresetChanged();

        _emuNameBox = new TextBox { PlaceholderText = "Emulator name (e.g., RetroArch SNES)" };
        _emuNameBox.TextChanged += (_, _) => UpdateEmulatorPreview();

        var systemItems = new List<string> { "(Multi-system)" };
        systemItems.AddRange(EmulationSystemCatalog.All.Select(s => $"{s.Key} · {s.DisplayName}"));
        _emuSystemCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = systemItems, SelectedIndex = 0 };
        _emuSystemCombo.SelectionChanged += (_, _) => UpdateEmulatorPreview();

        _emuExeBox = new TextBox { PlaceholderText = "/usr/bin/retroarch or flatpak" };
        _emuExeBox.TextChanged += (_, _) => UpdateEmulatorPreview();
        _emuArgsBox = new TextBox { PlaceholderText = "\"{rom}\" or -L \"{core}\" \"{rom}\"" };
        _emuArgsBox.TextChanged += (_, _) => UpdateEmulatorPreview();
        _emuWorkDirBox = new TextBox { PlaceholderText = "Working directory (optional)" };
        _emuCoreBox = new TextBox { PlaceholderText = "RetroArch core .so path (optional)" };
        _emuCoreBox.TextChanged += (_, _) => UpdateEmulatorPreview();
        _emuEnabledBox = new CheckBox { Content = "Enabled", IsChecked = true };
        _emuExtensionsPreview = new TextBlock { Foreground = mutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _emuCommandPreview = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MaxHeight = 64 };
        _emuValidationHeader = new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _emuValidationChecksPanel = new StackPanel { Spacing = 4 };
        _emuValidationCard = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            IsVisible = false,
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { _emuValidationHeader, _emuValidationChecksPanel }
            }
        };

        // --- BIOS & Dynamic Layers ---
        _biosList = StyledList(surfaceBrush, lineBrush);
        _layerProfileCombo = new ComboBox { Width = 190 };
        _layerSystemCombo = new ComboBox { Width = 190 };
        _layerGameCombo = new ComboBox { Width = 220 };
        _layerProfileCombo.SelectionChanged += async (_, _) => await OnLayerContextChangedAsync();
        _layerSystemCombo.SelectionChanged += async (_, _) => await OnLayerContextChangedAsync();
        _layerGameCombo.SelectionChanged += async (_, _) => await OnLayerContextChangedAsync();

        _layerScopeCombo = new ComboBox { Width = 130, ItemsSource = new[] { "Profile", "System", "Game" }, SelectedIndex = 0 };
        _layerScopeCombo.SelectionChanged += (_, _) => SyncLayerScopeKeyFromSelectors();
        _layerScopeKeyBox = new TextBox { Width = 200, PlaceholderText = "profile / system / game:<id>" };
        _layerAspectCombo = new ComboBox { Width = 130, ItemsSource = new[] { "(Inherit)", "4:3", "16:9", "core" }, SelectedIndex = 0 };
        _layerResolvedList = StyledList(surfaceBrush, lineBrush);

        // --- Installer & Config Sync ---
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

        // --- RetroAchievements Manual ROM Link ---
        _raRomList = StyledList(surfaceBrush, lineBrush);
        _raRomList.SelectionChanged += (_, _) => OnSelectedRaRomChanged();
        var raConsoles = EmulationSystemCatalog.All
            .Where(s => s.RaConsoleId > 0)
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(s => new LayerTargetChoice(s.RaConsoleId.ToString(CultureInfo.InvariantCulture), $"{s.DisplayName} (RA #{s.RaConsoleId})"))
            .ToArray();
        _raConsoleCombo = new ComboBox { Width = 230, ItemsSource = raConsoles, SelectedIndex = raConsoles.Length > 0 ? 0 : -1 };
        _raSearchBox = new TextBox { Width = 220, PlaceholderText = "Search RetroAchievements catalog…" };
        _raManualIdBox = new TextBox { Width = 130, PlaceholderText = "RA Game ID" };
        _raCatalogList = StyledList(surfaceBrush, lineBrush);
        _raCatalogList.SelectionChanged += (_, _) =>
        {
            if (_raCatalogList.SelectedIndex >= 0 && _raCatalogList.SelectedIndex < _raCatalogResults.Count)
                _raManualIdBox.Text = _raCatalogResults[_raCatalogList.SelectedIndex].RaGameId;
        };
        _raAccountStatus = new TextBlock { Foreground = mutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };

        // --- DATs & MAME ---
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

        // --- ROM Folder Watch & Exclusions ---
        _romWatchEnabledBox = new CheckBox { Content = "Watch configured ROM folders automatically (inotify with safe polling fallback)" };
        _romWatchEnabledBox.IsCheckedChanged += async (_, _) => await ToggleRomFolderWatchAsync();
        _romWatchStatusText = new TextBlock { Foreground = mutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _romWatchFoldersList = StyledList(surfaceBrush, lineBrush);
        _romWatchFoldersList.MaxHeight = 135;

        _folderCombo = new ComboBox { Width = 320 };
        _folderCombo.SelectionChanged += async (_, _) => await RefreshExclusionsAsync();
        _exclusionInput = new TextBox { Width = 220, PlaceholderText = "*BIOS*, *(Beta)*, saves/*" };
        _exclusionRegex = new CheckBox { Content = "Regex", IsChecked = false };
        _exclusionsList = StyledList(surfaceBrush, lineBrush);

        // --- Review, Save States & Support Matrix ---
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
        _tabs.Items.Add(BuildEmulatorsCrudTab(mutedBrush, surfaceBrush, lineBrush));
        _tabs.Items.Add(BuildBiosAndLayersTab(mutedBrush));
        _tabs.Items.Add(BuildOfficialInstallerTab(mutedBrush));
        _tabs.Items.Add(BuildConfigSyncTab(mutedBrush));
        _tabs.Items.Add(BuildRetroAchievementsLinkTab(mutedBrush));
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
        UpdateEmulatorPreview();
        Opened += async (_, _) => await RefreshAllAsync();
    }

    internal Window? EmbeddedHostWindow { get; set; }
    private Window HostWindow => EmbeddedHostWindow ?? this;
    internal void ActivateEmbedded() => _ = RefreshAllAsync();
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (_romWatch is not null)
        {
            _romWatch.DirtyFoldersChanged -= OnRomWatchDirtyChanged;
            if (_ownsRomWatch) _romWatch.Dispose();
        }
        _raHttp.Dispose();
        base.OnClosed(e);
    }

    internal async Task RefreshAllAsync()
    {
        _profiles = await _store.GetEmulatorProfilesAsync();
        _folders = await _store.GetRomScanFoldersAsync();
        var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);

        _emuProfilesList.ItemsSource = _profiles.Select(p =>
            $"{(p.IsEnabled ? "●" : "○")} {p.Name} [{(string.IsNullOrWhiteSpace(p.SystemKey) ? "multi" : p.SystemKey)}] · {p.PresetKey}").ToArray();
        if (_profiles.Count > 0 && _emuProfilesList.SelectedIndex < 0)
            _emuProfilesList.SelectedIndex = 0;

        _cfgProfileCombo.ItemsSource = _profiles.Select(p => p.Name).ToArray();
        if (_profiles.Count > 0 && _cfgProfileCombo.SelectedIndex < 0) _cfgProfileCombo.SelectedIndex = 0;
        _cfgRaAutoBacklog.IsChecked = await _raBacklogSync.IsEnabledAsync();

        _folderCombo.ItemsSource = _folders.Select(f => $"[{f.SystemKey}] {f.FolderPath}").ToArray();
        if (_folders.Count > 0 && _folderCombo.SelectedIndex < 0) _folderCombo.SelectedIndex = 0;

        PopulateDynamicLayerSelectors(games);
        await RefreshRomWatchStateAsync();
        await RefreshBiosAsync();
        await RefreshLayeredConfigAsync();
        await RefreshRetroAchievementsLinksAsync(games);
        await RefreshDatSourcesAsync();
        await RefreshExclusionsAsync();
        await RefreshRetroReviewAsync();
        await RefreshSaveStatesAsync();
    }

    private void PopulateDynamicLayerSelectors(IReadOnlyList<Game> games)
    {
        _syncingLayerSelectors = true;
        try
        {
            var profileChoices = _profiles
                .Select(p => new LayerTargetChoice(
                    string.IsNullOrWhiteSpace(p.PresetKey) ? p.Name.ToLowerInvariant() : p.PresetKey.ToLowerInvariant(),
                    $"{p.Name} ({(string.IsNullOrWhiteSpace(p.PresetKey) ? "custom" : p.PresetKey)})"))
                .DistinctBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (profileChoices.Count == 0)
                profileChoices.Add(new LayerTargetChoice("", "(No emulator profiles)"));
            _layerProfileCombo.ItemsSource = profileChoices;
            if (_layerProfileCombo.SelectedIndex < 0 || _layerProfileCombo.SelectedIndex >= profileChoices.Count)
                _layerProfileCombo.SelectedIndex = 0;

            var activeSystems = _folders.Select(f => f.SystemKey)
                .Concat(_profiles.Select(p => p.SystemKey))
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var systemChoices = EmulationSystemCatalog.All
                .OrderByDescending(s => activeSystems.Contains(s.Key))
                .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(s => new LayerTargetChoice(s.Key, $"{s.Key} · {s.DisplayName}"))
                .ToArray();
            _layerSystemCombo.ItemsSource = systemChoices;
            if (_layerSystemCombo.SelectedIndex < 0 || _layerSystemCombo.SelectedIndex >= systemChoices.Length)
                _layerSystemCombo.SelectedIndex = 0;

            var emulatedGames = games
                .Where(g => g.SourceCopies.Any(c => !c.IsRetired && c.Store == "Emulador"))
                .OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => new LayerTargetChoice($"game:{g.Id}", $"{g.Title} (#{g.Id})"))
                .ToList();
            if (emulatedGames.Count == 0)
                emulatedGames.Add(new LayerTargetChoice("", "(No emulated games)"));
            _layerGameCombo.ItemsSource = emulatedGames;
            if (_layerGameCombo.SelectedIndex < 0 || _layerGameCombo.SelectedIndex >= emulatedGames.Count)
                _layerGameCombo.SelectedIndex = 0;

            SyncLayerScopeKeyFromSelectors();
        }
        finally { _syncingLayerSelectors = false; }
    }

    private void SyncLayerScopeKeyFromSelectors()
    {
        var key = _layerScopeCombo.SelectedIndex switch
        {
            1 => (_layerSystemCombo.SelectedItem as LayerTargetChoice)?.Key ?? "",
            2 => (_layerGameCombo.SelectedItem as LayerTargetChoice)?.Key ?? "",
            _ => (_layerProfileCombo.SelectedItem as LayerTargetChoice)?.Key ?? ""
        };
        if (!string.IsNullOrWhiteSpace(key))
            _layerScopeKeyBox.Text = key;
    }

    private async Task OnLayerContextChangedAsync()
    {
        if (_syncingLayerSelectors || _closed) return;
        SyncLayerScopeKeyFromSelectors();
        await RefreshLayeredConfigAsync();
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

    private TabItem BuildEmulatorsCrudTab(IBrush muted, IBrush surface, IBrush line)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("34*,66*"), ColumnSpacing = 14, Margin = new Thickness(0, 8, 0, 0) };

        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 8 };
        left.Children.Add(new TextBlock { Text = "Configured emulator profiles", FontWeight = FontWeight.SemiBold, Foreground = muted });
        Grid.SetRow(_emuProfilesList, 1);
        left.Children.Add(_emuProfilesList);
        var leftActions = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        var newBtn = new Button { Content = "New profile" };
        newBtn.Click += (_, _) => StartNewEmulatorProfile();
        var dupBtn = new Button { Content = "Duplicate" };
        dupBtn.Click += async (_, _) => await DuplicateSelectedEmulatorAsync();
        var delBtn = new Button { Content = "Remove" };
        delBtn.Click += async (_, _) => await DeleteSelectedEmulatorAsync();
        leftActions.Children.Add(newBtn);
        leftActions.Children.Add(dupBtn);
        leftActions.Children.Add(delBtn);
        Grid.SetRow(leftActions, 2);
        left.Children.Add(leftActions);
        grid.Children.Add(left);

        var editorStack = new StackPanel { Spacing = 8 };
        editorStack.Children.Add(new TextBlock { Text = "Profile details & launch preview", FontWeight = FontWeight.SemiBold });

        editorStack.Children.Add(LabeledRow("Preset:", _emuPresetCombo));
        editorStack.Children.Add(LabeledRow("Name:", _emuNameBox));
        editorStack.Children.Add(LabeledRow("System:", _emuSystemCombo));

        var exeGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        exeGrid.Children.Add(_emuExeBox);
        var browseExe = new Button { Content = "Browse" };
        browseExe.Click += async (_, _) => await BrowseEmulatorFileAsync(_emuExeBox, "Select emulator executable");
        Grid.SetColumn(browseExe, 1);
        exeGrid.Children.Add(browseExe);
        editorStack.Children.Add(LabeledRow("Executable:", exeGrid));

        editorStack.Children.Add(LabeledRow("Arguments:", _emuArgsBox));

        var dirGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        dirGrid.Children.Add(_emuWorkDirBox);
        var browseDir = new Button { Content = "Browse" };
        browseDir.Click += async (_, _) => await BrowseFolderIntoAsync(_emuWorkDirBox, "Select emulator working directory");
        Grid.SetColumn(browseDir, 1);
        dirGrid.Children.Add(browseDir);
        editorStack.Children.Add(LabeledRow("Working dir:", dirGrid));

        var coreGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        coreGrid.Children.Add(_emuCoreBox);
        var browseCore = new Button { Content = "Browse" };
        browseCore.Click += async (_, _) => await BrowseEmulatorFileAsync(_emuCoreBox, "Select RetroArch core (.so)");
        Grid.SetColumn(browseCore, 1);
        coreGrid.Children.Add(browseCore);
        editorStack.Children.Add(LabeledRow("Core path:", coreGrid));

        editorStack.Children.Add(_emuEnabledBox);

        var previewCard = new Border
        {
            Background = surface,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "ROM extensions & launch command preview", FontWeight = FontWeight.SemiBold, FontSize = 12 },
                    _emuExtensionsPreview,
                    _emuCommandPreview
                }
            }
        };
        editorStack.Children.Add(previewCard);
        editorStack.Children.Add(_emuValidationCard);

        var editorActions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        var validateBtn = new Button { Content = "Validate Profile (Dry-Run)" };
        validateBtn.Click += (_, _) => ValidateSelectedEmulatorProfile();
        var saveBtn = new Button { Content = "Save emulator profile", Classes = { "accent" } };
        saveBtn.Click += async (_, _) => await SaveEmulatorProfileAsync();
        editorActions.Children.Add(validateBtn);
        editorActions.Children.Add(saveBtn);
        editorStack.Children.Add(editorActions);

        var rightScroll = new ScrollViewer { Content = editorStack };
        Grid.SetColumn(rightScroll, 1);
        grid.Children.Add(rightScroll);

        return new TabItem { Header = "Emulators", Content = grid };
    }

    private static Grid LabeledRow(string label, Control control)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*"), ColumnSpacing = 8 };
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }

    private void LoadSelectedEmulatorIntoEditor()
    {
        if (_emuProfilesList.SelectedIndex < 0 || _emuProfilesList.SelectedIndex >= _profiles.Count) return;
        var profile = _profiles[_emuProfilesList.SelectedIndex];
        _syncingEmuEditor = true;
        try
        {
            _editingProfileId = profile.Id;
            _emuNameBox.Text = profile.Name;
            _emuExeBox.Text = profile.ExecutablePath;
            _emuArgsBox.Text = profile.ArgumentsTemplate;
            _emuWorkDirBox.Text = profile.WorkingDirectory;
            _emuCoreBox.Text = profile.RetroArchCorePath;
            _emuEnabledBox.IsChecked = profile.IsEnabled;

            var presetIdx = 0;
            for (var i = 0; i < EmulatorPresetCatalog.Presets.Count; i++)
            {
                if (EmulatorPresetCatalog.Presets[i].PresetKey.Equals(profile.PresetKey, StringComparison.OrdinalIgnoreCase))
                {
                    presetIdx = i + 1;
                    break;
                }
            }
            _emuPresetCombo.SelectedIndex = presetIdx;

            var sysIdx = 0;
            for (var i = 0; i < EmulationSystemCatalog.All.Count; i++)
            {
                if (EmulationSystemCatalog.All[i].Key.Equals(profile.SystemKey, StringComparison.OrdinalIgnoreCase))
                {
                    sysIdx = i + 1;
                    break;
                }
            }
            _emuSystemCombo.SelectedIndex = sysIdx;
        }
        finally { _syncingEmuEditor = false; }
        _emuValidationCard.IsVisible = false;
        UpdateEmulatorPreview();
    }

    private void StartNewEmulatorProfile()
    {
        _syncingEmuEditor = true;
        try
        {
            _editingProfileId = 0;
            _emuProfilesList.SelectedIndex = -1;
            _emuPresetCombo.SelectedIndex = 0;
            _emuNameBox.Text = "";
            _emuSystemCombo.SelectedIndex = 0;
            _emuExeBox.Text = "";
            _emuArgsBox.Text = "\"{rom}\"";
            _emuWorkDirBox.Text = "";
            _emuCoreBox.Text = "";
            _emuEnabledBox.IsChecked = true;
        }
        finally { _syncingEmuEditor = false; }
        _emuValidationCard.IsVisible = false;
        UpdateEmulatorPreview();
        _emuNameBox.Focus();
    }

    private void OnEmulatorPresetChanged()
    {
        if (_syncingEmuEditor || _emuPresetCombo.SelectedIndex <= 0) return;
        var preset = EmulatorPresetCatalog.Presets[_emuPresetCombo.SelectedIndex - 1];
        if (_editingProfileId == 0 || string.IsNullOrWhiteSpace(_emuNameBox.Text))
            _emuNameBox.Text = preset.DisplayName;
        if (_editingProfileId == 0 || string.IsNullOrWhiteSpace(_emuArgsBox.Text))
            _emuArgsBox.Text = preset.DefaultArgumentsTemplate;
        if (!string.IsNullOrWhiteSpace(preset.DefaultSystemKey))
        {
            for (var i = 0; i < EmulationSystemCatalog.All.Count; i++)
            {
                if (EmulationSystemCatalog.All[i].Key.Equals(preset.DefaultSystemKey, StringComparison.OrdinalIgnoreCase))
                {
                    _emuSystemCombo.SelectedIndex = i + 1;
                    break;
                }
            }
        }
        UpdateEmulatorPreview();
    }

    private void UpdateEmulatorPreview()
    {
        var sysKey = _emuSystemCombo.SelectedIndex > 0 && _emuSystemCombo.SelectedIndex - 1 < EmulationSystemCatalog.All.Count
            ? EmulationSystemCatalog.All[_emuSystemCombo.SelectedIndex - 1].Key
            : "";
        var sysDef = EmulationSystemCatalog.All.FirstOrDefault(s => s.Key.Equals(sysKey, StringComparison.OrdinalIgnoreCase));
        var exts = sysDef is not null
            ? string.Join(", ", sysDef.Extensions)
            : ".zip, .7z, .iso, .chd, .sfc, .nes, .gba, .cue (multi-system)";
        _emuExtensionsPreview.Text = $"Supported ROM extensions: {exts}";

        var exe = string.IsNullOrWhiteSpace(_emuExeBox.Text) ? "<emulator-executable>" : _emuExeBox.Text.Trim();
        var args = string.IsNullOrWhiteSpace(_emuArgsBox.Text) ? "\"{rom}\"" : _emuArgsBox.Text.Trim();
        var sampleExt = sysDef?.Extensions.FirstOrDefault() ?? ".rom";
        var sampleRom = $"/home/user/ROMs/{(string.IsNullOrWhiteSpace(sysKey) ? "game" : sysKey)}/SampleGame{sampleExt}";
        var core = string.IsNullOrWhiteSpace(_emuCoreBox.Text) ? "/usr/lib/libretro/core_libretro.so" : _emuCoreBox.Text.Trim();
        var renderedArgs = args
            .Replace("{rom}", sampleRom, StringComparison.OrdinalIgnoreCase)
            .Replace("<core>", core, StringComparison.OrdinalIgnoreCase)
            .Replace("{core}", core, StringComparison.OrdinalIgnoreCase)
            .Replace("{romName}", "SampleGame", StringComparison.OrdinalIgnoreCase)
            .Replace("{romDir}", Path.GetDirectoryName(sampleRom) ?? "/home/user/ROMs", StringComparison.OrdinalIgnoreCase);
        _emuCommandPreview.Text = $"{exe} {renderedArgs}";
    }

    private async Task SaveEmulatorProfileAsync()
    {
        try
        {
            var presetKey = _emuPresetCombo.SelectedIndex > 0 && _emuPresetCombo.SelectedIndex - 1 < EmulatorPresetCatalog.Presets.Count
                ? EmulatorPresetCatalog.Presets[_emuPresetCombo.SelectedIndex - 1].PresetKey
                : "custom";
            var sysKey = _emuSystemCombo.SelectedIndex > 0 && _emuSystemCombo.SelectedIndex - 1 < EmulationSystemCatalog.All.Count
                ? EmulationSystemCatalog.All[_emuSystemCombo.SelectedIndex - 1].Key
                : "";
            var draft = new EmulatorProfile(
                _editingProfileId,
                _emuNameBox.Text?.Trim() ?? "",
                presetKey,
                _emuExeBox.Text?.Trim() ?? "",
                _emuArgsBox.Text?.Trim() ?? "\"{rom}\"",
                _emuWorkDirBox.Text?.Trim() ?? "",
                _emuCoreBox.Text?.Trim() ?? "",
                sysKey,
                IsAutoDetected: false,
                IsEnabled: _emuEnabledBox.IsChecked == true,
                DateTimeOffset.UtcNow);
            var saved = await _store.SaveEmulatorProfileAsync(draft);
            _editingProfileId = saved.Id;
            await RefreshAllAsync();
            var idx = _profiles.ToList().FindIndex(p => p.Id == saved.Id);
            if (idx >= 0) _emuProfilesList.SelectedIndex = idx;
            _statusText.Text = $"Saved emulator profile '{saved.Name}'.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task DuplicateSelectedEmulatorAsync()
    {
        if (_emuProfilesList.SelectedIndex < 0 || _emuProfilesList.SelectedIndex >= _profiles.Count) return;
        var src = _profiles[_emuProfilesList.SelectedIndex];
        try
        {
            var copy = src with { Id = 0, Name = $"{src.Name} (Copy)", IsAutoDetected = false, UpdatedAtUtc = DateTimeOffset.UtcNow };
            var saved = await _store.SaveEmulatorProfileAsync(copy);
            await RefreshAllAsync();
            var idx = _profiles.ToList().FindIndex(p => p.Id == saved.Id);
            if (idx >= 0) _emuProfilesList.SelectedIndex = idx;
            _statusText.Text = $"Duplicated emulator profile as '{saved.Name}'.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task DeleteSelectedEmulatorAsync()
    {
        if (_emuProfilesList.SelectedIndex < 0 || _emuProfilesList.SelectedIndex >= _profiles.Count) return;
        var target = _profiles[_emuProfilesList.SelectedIndex];
        if (!await ConfirmDialog.ShowAsync(this, "Remove emulator profile",
                $"Remove emulator profile '{target.Name}'? Your ROM files will not be deleted.",
                "Remove", "Cancel", isDestructive: true))
            return;
        await _store.DeleteEmulatorProfileAsync(target.Id);
        _editingProfileId = 0;
        await RefreshAllAsync();
        _statusText.Text = $"Removed emulator profile '{target.Name}'.";
    }

    private async Task BrowseEmulatorFileAsync(TextBox target, string title)
    {
        var files = await HostWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) target.Text = path;
    }

    private async Task BrowseFolderIntoAsync(TextBox target, string title)
    {
        var folders = await HostWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) target.Text = path;
    }

    private TabItem BuildBiosAndLayersTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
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

        var layerHeader = new TextBlock { Text = "Layered config resolution (Profile → System → Game)", FontWeight = FontWeight.SemiBold, Foreground = muted };
        Grid.SetRow(layerHeader, 2);
        grid.Children.Add(layerHeader);

        var contextBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        contextBar.Children.Add(new TextBlock { Text = "Emulator:", VerticalAlignment = VerticalAlignment.Center });
        contextBar.Children.Add(_layerProfileCombo);
        contextBar.Children.Add(new TextBlock { Text = "System:", VerticalAlignment = VerticalAlignment.Center });
        contextBar.Children.Add(_layerSystemCombo);
        contextBar.Children.Add(new TextBlock { Text = "Game:", VerticalAlignment = VerticalAlignment.Center });
        contextBar.Children.Add(_layerGameCombo);
        Grid.SetRow(contextBar, 3);
        grid.Children.Add(contextBar);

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
        Grid.SetRow(layerBar, 4);
        grid.Children.Add(layerBar);

        Grid.SetRow(_layerResolvedList, 5);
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

    private TabItem BuildRetroAchievementsLinkTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 10, Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(_raAccountStatus);

        var split = new Grid { ColumnDefinitions = new ColumnDefinitions("44*,56*"), ColumnSpacing = 12 };
        var left = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 6 };
        left.Children.Add(new TextBlock { Text = "Emulated ROMs in library", FontWeight = FontWeight.SemiBold, Foreground = muted });
        Grid.SetRow(_raRomList, 1);
        left.Children.Add(_raRomList);
        split.Children.Add(left);

        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8 };
        right.Children.Add(new TextBlock { Text = "RetroAchievements catalog search & manual link", FontWeight = FontWeight.SemiBold, Foreground = muted });
        var searchBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        searchBar.Children.Add(_raConsoleCombo);
        searchBar.Children.Add(_raSearchBox);
        var searchBtn = new Button { Content = "Search catalog", Classes = { "accent" } };
        searchBtn.Click += async (_, _) => await SearchRetroAchievementsCatalogAsync();
        searchBar.Children.Add(searchBtn);
        Grid.SetRow(searchBar, 1);
        right.Children.Add(searchBar);

        Grid.SetRow(_raCatalogList, 2);
        right.Children.Add(_raCatalogList);
        Grid.SetColumn(right, 1);
        split.Children.Add(right);

        Grid.SetRow(split, 1);
        grid.Children.Add(split);

        var footerBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        footerBar.Children.Add(_raManualIdBox);
        var linkBtn = new Button { Content = "Link ROM to RA Game ID", Classes = { "accent" } };
        linkBtn.Click += async (_, _) => await LinkSelectedRomToRaAsync();
        var unlinkBtn = new Button { Content = "Unlink selected ROM" };
        unlinkBtn.Click += async (_, _) => await UnlinkSelectedRomFromRaAsync();
        var autoIndexBtn = new Button { Content = "Auto-index consoles & match ROM hashes" };
        autoIndexBtn.Click += async (_, _) => await AutoIndexAndMatchRetroAchievementsAsync();
        var viewManualBtn = new Button { Content = "View Manual" };
        viewManualBtn.Click += async (_, _) => await OpenManualForSelectedRaRomAsync();
        footerBar.Children.Add(linkBtn);
        footerBar.Children.Add(unlinkBtn);
        footerBar.Children.Add(autoIndexBtn);
        footerBar.Children.Add(viewManualBtn);
        Grid.SetRow(footerBar, 2);
        grid.Children.Add(footerBar);

        return new TabItem { Header = "RA ROM Link", Content = grid };
    }

    private CrossPlatformRetroAchievementsService? CreateRetroAchievementsService()
    {
        var protector = _secrets ?? (OperatingSystem.IsLinux() ? new LinuxSecretProtector(XdgPlatformPaths.Resolve()) : null);
        return protector is not null ? new CrossPlatformRetroAchievementsService(_raHttp, _store, protector) : null;
    }

    private async Task RefreshRetroAchievementsLinksAsync(IReadOnlyList<Game> games)
    {
        var ra = CreateRetroAchievementsService();
        var account = ra is not null ? await ra.GetSavedAccountAsync() : null;
        _raAccountStatus.Text = account is not null
            ? $"Connected to RetroAchievements as {account.DisplayName} ({account.ExternalAccountId}). Select a ROM and search or enter a Game ID to link."
            : "RetroAchievements account not connected. You can still search cached catalogs or enter a manual RA Game ID; connect in Connections to fetch online indexes.";

        var rows = new List<EmulatedRomLinkRow>();
        foreach (var game in games)
        {
            foreach (var copy in game.SourceCopies.Where(c => !c.IsRetired && c.Store == "Emulador"))
            {
                var romMeta = await _store.GetRomCopyMetadataAsync(copy.Id);
                var target = await _store.GetRetroAchievementsTargetForCopyAsync(copy.Id);
                var sysKey = !string.IsNullOrWhiteSpace(romMeta?.SystemKey) ? romMeta.SystemKey : game.Platform;
                var raConsoleId = romMeta?.RaConsoleId > 0
                    ? romMeta.RaConsoleId
                    : EmulationSystemCatalog.All.FirstOrDefault(s => s.Key.Equals(sysKey, StringComparison.OrdinalIgnoreCase))?.RaConsoleId ?? 0;
                rows.Add(new EmulatedRomLinkRow(
                    game.Id, copy.Id, game.Title, copy.ExternalId, sysKey, raConsoleId,
                    romMeta?.RomHash, target?.ExternalTitleId ?? romMeta?.RaGameId, target?.Title ?? romMeta?.RaMatchedTitle));
            }
        }
        _raRomRows = rows.OrderBy(r => r.GameTitle, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _raRomList.ItemsSource = _raRomRows;
        if (_raRomRows.Count > 0 && _raRomList.SelectedIndex < 0)
            _raRomList.SelectedIndex = 0;
    }

    private void OnSelectedRaRomChanged()
    {
        if (_raRomList.SelectedItem is not EmulatedRomLinkRow row) return;
        _raSearchBox.Text = row.GameTitle;
        _raManualIdBox.Text = row.LinkedRaGameId ?? "";
        if (row.RaConsoleId > 0 && _raConsoleCombo.ItemsSource is LayerTargetChoice[] consoles)
        {
            var match = Array.FindIndex(consoles, c => c.Key == row.RaConsoleId.ToString(CultureInfo.InvariantCulture));
            if (match >= 0) _raConsoleCombo.SelectedIndex = match;
        }
    }

    private async Task SearchRetroAchievementsCatalogAsync()
    {
        try
        {
            var consoleId = _raConsoleCombo.SelectedItem is LayerTargetChoice choice
                && int.TryParse(choice.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : 0;
            var query = _raSearchBox.Text?.Trim() ?? "";
            _statusText.Text = "Searching RetroAchievements catalog…";
            var ra = CreateRetroAchievementsService();
            if (ra is null) { _statusText.Text = "Secret protector unavailable in this environment."; return; }
            _raCatalogResults = await ra.SearchGamesInConsoleIndexAsync(consoleId, query, limit: 50);
            _raCatalogList.ItemsSource = _raCatalogResults.Select(g =>
                $"#{g.RaGameId} · {g.Title} ({g.NumAchievements} achievements · {g.Points} pts)").ToArray();
            _statusText.Text = $"Found {_raCatalogResults.Count} RetroAchievements game(s).";
        }
        catch (Exception ex) { _statusText.Text = $"RetroAchievements search failed: {ex.Message}"; }
    }

    private async Task LinkSelectedRomToRaAsync()
    {
        if (_raRomList.SelectedItem is not EmulatedRomLinkRow row)
        {
            _statusText.Text = "Select an emulated ROM first.";
            return;
        }
        if (!int.TryParse(_raManualIdBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var raGameId) || raGameId <= 0)
        {
            _statusText.Text = "Select a game from search results or enter a valid numeric RetroAchievements Game ID.";
            return;
        }
        try
        {
            var ra = CreateRetroAchievementsService();
            if (ra is null) { _statusText.Text = "Secret protector unavailable in this environment."; return; }
            await ra.LinkCopyToRetroAchievementsGameAsync(row.CopyId, raGameId, matchedHash: null);
            var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
            await RefreshRetroAchievementsLinksAsync(games);
            _statusText.Text = $"Linked '{row.GameTitle}' to RetroAchievements Game #{raGameId}.";
        }
        catch (Exception ex) { _statusText.Text = $"Could not link ROM: {ex.Message}"; }
    }

    private async Task UnlinkSelectedRomFromRaAsync()
    {
        if (_raRomList.SelectedItem is not EmulatedRomLinkRow row) return;
        try
        {
            var ra = CreateRetroAchievementsService();
            if (ra is null) { _statusText.Text = "Secret protector unavailable in this environment."; return; }
            await ra.UnlinkCopyAsync(row.CopyId);
            var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
            await RefreshRetroAchievementsLinksAsync(games);
            _statusText.Text = $"Unlinked '{row.GameTitle}' from RetroAchievements.";
        }
        catch (Exception ex) { _statusText.Text = $"Could not unlink ROM: {ex.Message}"; }
    }

    private async Task AutoIndexAndMatchRetroAchievementsAsync()
    {
        try
        {
            var ra = CreateRetroAchievementsService();
            if (ra is null) { _statusText.Text = "Secret protector unavailable in this environment."; return; }
            var consoles = _folders.Select(f => f.RaConsoleId)
                .Concat(_raRomRows.Select(r => r.RaConsoleId))
                .Where(id => id > 0)
                .Distinct()
                .ToArray();
            if (consoles.Length == 0)
            {
                _statusText.Text = "No RetroAchievements-compatible ROM consoles found in your configured folders.";
                return;
            }
            _statusText.Text = $"Indexing RetroAchievements hashes for {consoles.Length} console(s)…";
            var totalIndexed = 0;
            foreach (var consoleId in consoles)
                totalIndexed += await ra.EnsureConsoleIndexCachedAsync(consoleId, forceRefresh: false);

            var matched = 0;
            foreach (var rom in _raRomRows.Where(r => string.IsNullOrWhiteSpace(r.LinkedRaGameId) && r.RaConsoleId > 0 && !string.IsNullOrWhiteSpace(r.RomHash)))
            {
                var hits = await ra.LookupByHashAsync(rom.RaConsoleId, rom.RomHash!);
                if (hits.Count > 0 && int.TryParse(hits[0].RaGameId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var raId) && raId > 0)
                {
                    await ra.LinkCopyToRetroAchievementsGameAsync(rom.CopyId, raId, rom.RomHash);
                    matched++;
                }
            }
            var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
            await RefreshRetroAchievementsLinksAsync(games);
            _statusText.Text = $"Auto-index complete: {totalIndexed:N0} hashes refreshed, {matched} ROM(s) automatically linked.";
        }
        catch (Exception ex) { _statusText.Text = $"RetroAchievements auto-index failed: {ex.Message}"; }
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
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };

        // ROM Folder Watch panel
        var watchHeader = new WrapPanel { ItemSpacing = 10, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        watchHeader.Children.Add(_romWatchEnabledBox);
        var refreshWatchBtn = new Button { Content = "Refresh watchers" };
        refreshWatchBtn.Click += async (_, _) => await RefreshRomWatchStateAsync();
        var clearDirtyBtn = new Button { Content = "Clear dirty flags" };
        clearDirtyBtn.Click += (_, _) => { _romWatch?.ClearAllDirty(); UpdateRomWatchDisplay(); };
        watchHeader.Children.Add(refreshWatchBtn);
        watchHeader.Children.Add(clearDirtyBtn);
        grid.Children.Add(watchHeader);

        var watchBox = new StackPanel { Spacing = 4, Children = { _romWatchStatusText, _romWatchFoldersList } };
        Grid.SetRow(watchBox, 1);
        grid.Children.Add(watchBox);

        var exclHint = new TextBlock
        {
            Text = "Exclude BIOS files, prototypes, saves, or custom glob/regex patterns per configured ROM folder.",
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(exclHint, 2);
        grid.Children.Add(exclHint);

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
        Grid.SetRow(row1, 3);
        grid.Children.Add(row1);

        var presets = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var p in new[] { "*BIOS*", "[BIOS]*", "*(Beta)*", "*(Proto)*", "saves/*" })
        {
            var pattern = p;
            var btn = new Button { Content = $"+ {pattern}" };
            btn.Click += async (_, _) => await AddPresetExclusionAsync(pattern);
            presets.Children.Add(btn);
        }
        Grid.SetRow(presets, 4);
        grid.Children.Add(presets);

        Grid.SetRow(_exclusionsList, 5);
        grid.Children.Add(_exclusionsList);
        return new TabItem { Header = "ROM Watch & Exclusions", Content = grid };
    }

    private async Task RefreshRomWatchStateAsync()
    {
        var pref = await _store.GetPreferenceAsync(RomWatchEnabledPreference);
        var enabled = !string.Equals(pref, "false", StringComparison.OrdinalIgnoreCase);
        _romWatchEnabledBox.IsChecked = enabled;
        _romWatch?.UpdateWatchedFolders(enabled ? _folders : []);
        UpdateRomWatchDisplay();
    }

    private async Task ToggleRomFolderWatchAsync()
    {
        if (_closed) return;
        var enabled = _romWatchEnabledBox.IsChecked == true;
        await _store.SetPreferenceAsync(RomWatchEnabledPreference, enabled ? "true" : "false");
        _romWatch?.UpdateWatchedFolders(enabled ? _folders : []);
        UpdateRomWatchDisplay();
        _statusText.Text = enabled ? "ROM folder watching enabled." : "ROM folder watching paused.";
    }

    private void OnRomWatchDirtyChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed) UpdateRomWatchDisplay();
    });

    private void UpdateRomWatchDisplay()
    {
        var enabled = _romWatchEnabledBox.IsChecked == true;
        var dirtyCount = _romWatch?.DirtyFolderIds.Count ?? 0;
        var mode = _romWatch is null
            ? "Unavailable on non-Linux host"
            : !enabled
                ? "Paused"
                : _romWatch.IsWatcherDegraded
                    ? "Active (inotify + polling fallback for nested/limit folders)"
                    : "Active (native inotify)";
        _romWatchStatusText.Text = $"ROM Folder Watch: {mode} · {_folders.Count(f => f.IsEnabled)} enabled folder(s) · {dirtyCount} pending change(s).";
        _romWatchFoldersList.ItemsSource = _folders.Select(f =>
        {
            var exists = Directory.Exists(f.FolderPath);
            var status = _romWatch is null || !enabled || !f.IsEnabled ? "Disabled"
                : !exists ? "Missing"
                : _romWatch.IsFolderDirty(f.Id) ? "Changed (rescan needed)"
                : _romWatch.IsFolderPollingFallback(f.Id) ? "Watching (polling fallback)"
                : "Watching (inotify)";
            return $"[{f.SystemKey}] {f.FolderPath} · {status}";
        }).ToArray();
    }

    private TabItem BuildRetroReviewTab(IBrush muted)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var bar = new WrapPanel { ItemSpacing = 8 };
        bar.Children.Add(_reviewFilterCombo);
        var refresh = new Button { Content = "Refresh retro review" };
        refresh.Click += async (_, _) => await RefreshRetroReviewAsync();
        var viewManual = new Button { Content = "View Manual" };
        viewManual.Click += async (_, _) => await OpenManualForSelectedReviewRomAsync();
        bar.Children.Add(refresh);
        bar.Children.Add(viewManual);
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

    // Phase 0 Fix: Dynamically resolve emulator profile, system, and game key from live selections instead of hardcoded values.
    private async Task RefreshLayeredConfigAsync()
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store);
        var profileKey = (_layerProfileCombo.SelectedItem as LayerTargetChoice)?.Key ?? "";
        var systemKey = (_layerSystemCombo.SelectedItem as LayerTargetChoice)?.Key ?? "";
        var gameKey = (_layerGameCombo.SelectedItem as LayerTargetChoice)?.Key ?? "";
        var resolved = EmulatorLayeredConfigService.Resolve(doc, profileKey, systemKey, gameKey);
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
        _reviewFiltered = filtered;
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

    private async Task OpenSetupWizardAsync()
    {
        var wizard = new EmulationSetupWizardWindow(_store, _palette);
        await wizard.ShowDialog(HostWindow);
        await RefreshAllAsync();
        if (wizard.FinalReport is { } report)
            _statusText.Text = $"Setup wizard finished: {report.Added} ROM(s) added · {wizard.TotalHashedRoms} RA hash(es) computed.";
        else if (wizard.LibraryChanged)
            _statusText.Text = "Emulation setup updated.";
    }

    private EmulatorProfile BuildDraftProfileFromEditor()
    {
        var presetKey = _emuPresetCombo.SelectedIndex > 0 && _emuPresetCombo.SelectedIndex - 1 < EmulatorPresetCatalog.Presets.Count
            ? EmulatorPresetCatalog.Presets[_emuPresetCombo.SelectedIndex - 1].PresetKey
            : "custom";
        var sysKey = _emuSystemCombo.SelectedIndex > 0 && _emuSystemCombo.SelectedIndex - 1 < EmulationSystemCatalog.All.Count
            ? EmulationSystemCatalog.All[_emuSystemCombo.SelectedIndex - 1].Key
            : "";
        return new EmulatorProfile(
            _editingProfileId,
            string.IsNullOrWhiteSpace(_emuNameBox.Text) ? "(Unsaved profile)" : _emuNameBox.Text.Trim(),
            presetKey,
            _emuExeBox.Text?.Trim() ?? "",
            _emuArgsBox.Text?.Trim() ?? "\"{rom}\"",
            _emuWorkDirBox.Text?.Trim() ?? "",
            _emuCoreBox.Text?.Trim() ?? "",
            sysKey,
            IsAutoDetected: false,
            IsEnabled: _emuEnabledBox.IsChecked == true,
            DateTimeOffset.UtcNow);
    }

    private void ValidateSelectedEmulatorProfile()
    {
        var draft = BuildDraftProfileFromEditor();
        var matchingFolder = _folders.FirstOrDefault(f =>
            (draft.Id > 0 && f.EmulatorProfileId == draft.Id)
            || (!string.IsNullOrWhiteSpace(draft.SystemKey) && f.SystemKey.Equals(draft.SystemKey, StringComparison.OrdinalIgnoreCase)));

        var report = CoreEmulatorProfileValidator.Validate(draft, matchingFolder);
        _emuCommandPreview.Text = report.DryRunCommandPreview;

        var passBrush = new SolidColorBrush(Color.Parse("#4ADE80"));
        var warnBrush = new SolidColorBrush(Color.Parse("#FBBF24"));
        var errBrush = new SolidColorBrush(Color.Parse("#F87171"));

        _emuValidationHeader.Text = $"Dry-run validation · {report.StatusBadge}";
        _emuValidationHeader.Foreground = report.ErrorCount > 0 ? errBrush : report.WarningCount > 0 ? warnBrush : passBrush;

        _emuValidationChecksPanel.Children.Clear();
        foreach (var check in report.Checks)
        {
            var (tag, brush) = check.Severity switch
            {
                EmulatorValidationSeverity.Pass => ("PASS", passBrush),
                EmulatorValidationSeverity.Warning => ("WARN", warnBrush),
                _ => ("ERROR", errBrush)
            };
            _emuValidationChecksPanel.Children.Add(new TextBlock
            {
                Text = $"[{tag}] {check.Title}: {check.Message}",
                FontSize = 12,
                Foreground = brush,
                TextWrapping = TextWrapping.Wrap
            });
        }

        _emuValidationCard.IsVisible = true;
        _statusText.Text = $"Dry-run validation for '{draft.Name}': {report.StatusBadge}.";
    }

    private async Task OpenManualForSelectedRaRomAsync()
    {
        if (_raRomList.SelectedItem is not EmulatedRomLinkRow row)
        {
            _statusText.Text = "Select an emulated ROM first to view its manual.";
            return;
        }
        var extras = await _store.GetRomGameExtrasAsync(row.CopyId);
        var manualPath = RomManualService.FindLocalManualPdf(row.RomPath, row.GameTitle, extras?.ManualPdfPath);
        await OpenManualViewerAsync(manualPath, row.GameTitle);
    }

    private async Task OpenManualForSelectedReviewRomAsync()
    {
        if (_reviewList.SelectedIndex < 0 || _reviewList.SelectedIndex >= _reviewFiltered.Count)
        {
            _statusText.Text = "Select a ROM in the retro review list first to view its manual.";
            return;
        }
        var item = _reviewFiltered[_reviewList.SelectedIndex];
        var manualPath = RomManualService.FindLocalManualPdf(item.RomPath, item.Edition.CleanTitle, item.LocalMedia?.LocalManualPdfPath);
        await OpenManualViewerAsync(manualPath, item.Edition.CleanTitle);
    }

    private async Task OpenManualViewerAsync(string? manualPath, string gameTitle)
    {
        var resolvedPath = manualPath;
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
        {
            _statusText.Text = $"No local manual found for '{gameTitle}'. Choose a PDF or image manual…";
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Select manual for {gameTitle}",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Manuals (PDF & Images)")
                    {
                        Patterns = ["*.pdf", "*.png", "*.jpg", "*.jpeg", "*.webp"]
                    }
                ]
            });
            resolvedPath = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
            {
                _statusText.Text = $"No manual selected for '{gameTitle}'.";
                return;
            }
        }

        var viewer = new RomManualViewerWindow(resolvedPath, gameTitle, _palette);
        await viewer.ShowDialog(HostWindow);
        _statusText.Text = $"Viewed manual: {Path.GetFileName(resolvedPath)}";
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
