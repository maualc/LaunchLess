using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Import;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class SettingsWindow : Window
{
    private const string SteamIdPreference = "steam.id";
    private const string ConsoleBackgroundImagePreference = "controller.background.localImage";
    private const string ConsoleBackgroundVideoPreference = "controller.background.localVideo";
    private const string DisplayProfilesPreference = "linux.display.profiles.v1";

    private sealed record SavedDisplayProfile(
        string Name,
        string DisplayId,
        int Width,
        int Height,
        double RefreshRateHz,
        bool? HdrEnabled);

    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly LinuxGameCompatibility _compatibility;
    private readonly LinuxDownloadQueue? _downloads;
    private readonly LinuxSecretProtector? _secrets;
    private readonly IDisplayProfileBackend _displayProfiles;
    private readonly ProtonReleaseInstaller _protonInstaller;
    private readonly UmuRuntimeInstaller _umuInstaller;
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _speedTestCts;
    private bool _syncingLanguage;
    private bool _closed;

    // Footer & Tabs
    private readonly TextBlock _status;
    private readonly Button _closeBtn;
    private readonly TabItem _generalTab;
    private readonly TabItem _displayTab;
    private readonly TabItem _compatTab;
    private readonly TabItem _downloadsTab;
    private readonly TabItem _audioPortableTab;
    private readonly TabItem _securityTab;

    // General & Accessibility + Aligned Preferences + Local Profiles
    private readonly ComboBox _languageBox;
    private readonly TextBox _steamIdBox;
    private readonly TextBox _bgImageBox;
    private readonly TextBox _bgVideoBox;
    private readonly CheckBox _autostartBox;
    private readonly CheckBox _trayMinimizeBox;
    private readonly CheckBox _profilePickerBox;
    private readonly CheckBox _highContrastBox;
    private readonly CheckBox _reducedMotionBox;
    private readonly Slider _textScaleSlider;
    private readonly TextBlock _textScaleLabel;
    private readonly ListBox _profilesList;
    private readonly Button _deleteProfileBtn;
    private IReadOnlyList<LocalProfileInfo> _localProfiles = [];
    private string _activeProfileId = "";

    // Display Profiles
    private readonly ListBox _displaysList;
    private readonly TextBox _dispProfileNameBox;
    private readonly TextBox _dispWidthBox;
    private readonly TextBox _dispHeightBox;
    private readonly TextBox _dispRefreshBox;
    private readonly CheckBox _dispHdrBox;
    private readonly ListBox _savedDisplayProfilesList;
    private readonly TextBlock _displayBaselineText;
    private IReadOnlyList<DisplayOutputInfo> _detectedDisplays = [];
    private List<SavedDisplayProfile> _savedDisplayProfiles = [];
    private DisplayOutputInfo? _baselineDisplay;

    // Compatibility, Proton & CEF
    private readonly ComboBox _protonDefaultBox;
    private readonly ComboBox _geReleaseBox;
    private readonly TextBlock _umuStatusText;
    private readonly TextBlock _wrapperHintsText;
    private readonly CheckBox _globalGameModeBox;
    private readonly CheckBox _globalMangoHudBox;
    private readonly CheckBox _globalGamescopeBox;
    private readonly CheckBox _globalDgpuBox;
    private readonly TextBlock _hidrawDiagText;
    private readonly TextBlock _cefStatusText;
    private readonly Button _cefInstallBtn;
    private readonly Button _cefClearCacheBtn;
    private readonly Button _cefRemoveBtn;
    private CefRuntimeLocation? _detectedCef;

    // Downloads, Disk Inventory & Internet Speed Test
    private readonly TextBox _speedLimitBox;
    private readonly TextBlock _diskSpaceText;
    private readonly ListBox _inventoryList;
    private readonly TextBlock _speedTestSummaryText;
    private readonly TextBlock _speedTestRatingsText;
    private readonly Button _runSpeedTestBtn;
    private readonly Button _cancelSpeedTestBtn;

    // Audio & Portable
    private readonly CheckBox _desktopMusicBox;
    private readonly CheckBox _uiSoundsBox;
    private readonly TextBlock _audioBackendText;
    private readonly TextBlock _portableStatusText;

    // Security & Backups
    private readonly TextBlock _secretStatusText;
    private readonly Button _migrateSecretsBtn;

    public event Action? SettingsChanged;

    public SettingsWindow(
        LibraryStore store,
        XdgPlatformPaths paths,
        LinuxGameCompatibility compatibility,
        LinuxDownloadQueue? downloads = null,
        LinuxSecretProtector? secrets = null,
        IDisplayProfileBackend? displayProfiles = null)
    {
        _store = store;
        _paths = paths;
        _compatibility = compatibility;
        _downloads = downloads;
        _secrets = secrets;
        _displayProfiles = displayProfiles ?? new LinuxDisplayProfileBackend(LinuxGameLauncher.CreateFor(paths));
        _protonInstaller = new ProtonReleaseInstaller(paths.DataDirectory);
        _umuInstaller = new UmuRuntimeInstaller(paths.DataDirectory);

        Title = Loc.T("UiSettings", "Settings");
        Width = 920;
        Height = 690;
        MinWidth = 720;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.88 };

        // ==================== 1. General, Accessibility, Backgrounds & Profiles ====================
        _languageBox = new ComboBox
        {
            ItemsSource = LocalizationService.Languages.Select(l => $"{l.Code} — {l.NativeName}").ToArray(),
            MinWidth = 240
        };
        _languageBox.SelectionChanged += async (_, _) => await OnLanguageSelectionChangedAsync();

        _steamIdBox = new TextBox { PlaceholderText = "Steam64 ID (steam.id)", Width = 260 };
        _bgImageBox = new TextBox { PlaceholderText = "Console background image path (controller.background.localImage)" };
        _bgVideoBox = new TextBox { PlaceholderText = "Console background video path (controller.background.localVideo)" };
        var browseBgImgBtn = new Button { Content = "Browse" };
        browseBgImgBtn.Click += async (_, _) => await BrowseMediaPathAsync(_bgImageBox, "Select Console background image", ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"]);
        var browseBgVidBtn = new Button { Content = "Browse" };
        browseBgVidBtn.Click += async (_, _) => await BrowseMediaPathAsync(_bgVideoBox, "Select Console background video", ["*.mp4", "*.webm", "*.mkv"]);
        var clearBgBtn = new Button { Content = "Clear backgrounds" };
        clearBgBtn.Click += (_, _) => { _bgImageBox.Text = ""; _bgVideoBox.Text = ""; };

        _autostartBox = new CheckBox { Content = "Start LaunchLess on login (Portal / XDG Autostart)" };
        _trayMinimizeBox = new CheckBox { Content = "Minimize to system tray on close (StatusNotifierItem + low memory trim)" };
        _profilePickerBox = new CheckBox { Content = "Show profile picker on startup (when multiple profiles exist)" };
        _highContrastBox = new CheckBox { Content = "High contrast interface" };
        _reducedMotionBox = new CheckBox { Content = "Reduce motion and transitions" };
        _textScaleLabel = new TextBlock { Text = "Text scale: 100%" };
        _textScaleSlider = new Slider { Minimum = 85, Maximum = 140, Value = 100, Width = 240 };
        _textScaleSlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty)
                _textScaleLabel.Text = $"Text scale: {Math.Round(_textScaleSlider.Value)}%";
        };

        var saveGeneralBtn = new Button { Content = "Save general settings", Classes = { "accent" } };
        saveGeneralBtn.Click += async (_, _) => await SaveGeneralAsync();
        var resetBtn = new Button { Content = "Reset preferences to defaults" };
        resetBtn.Click += async (_, _) => await ResetPreferencesAsync();

        _profilesList = new ListBox { MaxHeight = 130 };
        _profilesList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _profilesList.SelectionChanged += (_, _) => UpdateProfileDeleteButton();
        _deleteProfileBtn = new Button { Content = "Delete selected profile", IsEnabled = false };
        _deleteProfileBtn.Click += async (_, _) => await DeleteSelectedProfileAsync();

        var bgImgRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        bgImgRow.Children.Add(_bgImageBox);
        Grid.SetColumn(browseBgImgBtn, 1);
        bgImgRow.Children.Add(browseBgImgBtn);

        var bgVidRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        bgVidRow.Children.Add(_bgVideoBox);
        Grid.SetColumn(browseBgVidBtn, 1);
        bgVidRow.Children.Add(browseBgVidBtn);

        _generalTab = new TabItem
        {
            Header = "General & Profiles",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 10,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new TextBlock { Text = "Language (applies live)", FontWeight = FontWeight.SemiBold },
                        _languageBox,
                        _autostartBox,
                        _trayMinimizeBox,
                        _profilePickerBox,
                        new TextBlock { Text = "Accessibility", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        _highContrastBox,
                        _reducedMotionBox,
                        _textScaleLabel,
                        _textScaleSlider,
                        new TextBlock { Text = "Steam ID & Console Background Media", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        _steamIdBox,
                        bgImgRow,
                        bgVidRow,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { saveGeneralBtn, clearBgBtn, resetBtn } },
                        new TextBlock { Text = "Local profiles (non-active profiles can be deleted safely)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 0) },
                        _profilesList,
                        _deleteProfileBtn
                    }
                }
            }
        };

        // ==================== 2. Display Profiles (Hyprland / KScreen / xrandr) ====================
        _displaysList = new ListBox { MaxHeight = 140 };
        _displaysList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _displaysList.SelectionChanged += (_, _) => PopulateFieldsFromSelectedDisplay();

        _dispProfileNameBox = new TextBox { Width = 200, PlaceholderText = "Profile name (e.g., Console 120Hz)" };
        _dispWidthBox = new TextBox { Width = 92, PlaceholderText = "Width" };
        _dispHeightBox = new TextBox { Width = 92, PlaceholderText = "Height" };
        _dispRefreshBox = new TextBox { Width = 92, PlaceholderText = "Hz" };
        _dispHdrBox = new CheckBox { Content = "HDR", IsThreeState = true, IsChecked = null };
        _savedDisplayProfilesList = new ListBox { MaxHeight = 150 };
        _savedDisplayProfilesList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _displayBaselineText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };

        var refreshDisplaysBtn = new Button { Content = "Detect displays" };
        refreshDisplaysBtn.Click += async (_, _) => await RefreshDisplaysAsync();
        var captureDispBtn = new Button { Content = "Save profile" };
        captureDispBtn.Click += async (_, _) => await SaveDisplayProfileAsync();
        var applyModeBtn = new Button { Content = "Apply mode now", Classes = { "accent" } };
        applyModeBtn.Click += async (_, _) => await ApplyDisplayModeAsync();
        var applySavedDispBtn = new Button { Content = "Apply selected profile" };
        applySavedDispBtn.Click += async (_, _) => await ApplySelectedSavedDisplayProfileAsync();
        var revertDispBtn = new Button { Content = "Revert to baseline" };
        revertDispBtn.Click += async (_, _) => await RevertDisplayBaselineAsync();
        var deleteSavedDispBtn = new Button { Content = "Delete profile" };
        deleteSavedDispBtn.Click += async (_, _) => await DeleteSelectedDisplayProfileAsync();

        _displayTab = new TabItem
        {
            Header = "Display Profiles",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 10,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new TextBlock { Text = "Connected displays (Hyprland / KDE KScreen / xrandr)", FontWeight = FontWeight.SemiBold },
                        refreshDisplaysBtn,
                        _displaysList,
                        _displayBaselineText,
                        new TextBlock { Text = "Mode configuration & capture", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { _dispProfileNameBox, _dispWidthBox, _dispHeightBox, _dispRefreshBox, _dispHdrBox } },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { applyModeBtn, captureDispBtn, revertDispBtn } },
                        new TextBlock { Text = "Saved display profiles (for Console / per-game)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        _savedDisplayProfilesList,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { applySavedDispBtn, deleteSavedDispBtn } }
                    }
                }
            }
        };

        // ==================== 3. Linux Compatibility, Proton & CEF Runtime ====================
        _protonDefaultBox = new ComboBox { MinWidth = 280 };
        _geReleaseBox = new ComboBox { MinWidth = 240, PlaceholderText = "Load GE-Proton releases…" };
        _umuStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _wrapperHintsText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        _globalGameModeBox = new CheckBox { Content = "Enable GameMode by default" };
        _globalMangoHudBox = new CheckBox { Content = "Enable MangoHud by default" };
        _globalGamescopeBox = new CheckBox { Content = "Enable Gamescope by default" };
        _globalDgpuBox = new CheckBox { Content = "Prefer dedicated GPU (NVIDIA Optimus / AMD PRIME)" };
        _hidrawDiagText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

        _cefStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _cefInstallBtn = new Button { Content = "Install / Update CEF OSR runtime", Classes = { "accent" } };
        _cefInstallBtn.Click += async (_, _) => await InstallCefRuntimeAsync();
        _cefClearCacheBtn = new Button { Content = "Clear CEF browser cache" };
        _cefClearCacheBtn.Click += async (_, _) => await ClearCefCacheAsync();
        _cefRemoveBtn = new Button { Content = "Remove managed CEF runtime", IsEnabled = false };
        _cefRemoveBtn.Click += async (_, _) => await RemoveManagedCefRuntimeAsync();

        var saveWrappersBtn = new Button { Content = "Save global wrapper defaults" };
        saveWrappersBtn.Click += async (_, _) => await SaveGlobalWrappersAsync();
        var checkFlatpakRomBtn = new Button { Content = "Check Flatpak ROM / disk permissions" };
        checkFlatpakRomBtn.Click += async (_, _) => await CheckFlatpakRomAccessAsync();

        var saveProtonBtn = new Button { Content = "Set default Proton" };
        saveProtonBtn.Click += async (_, _) =>
        {
            var selected = _protonDefaultBox.SelectedItem as string;
            await _store.SetPreferenceAsync(LinuxGameCompatibility.DefaultProtonPreference, selected == "(Auto)" ? "" : selected ?? "");
            _status.Text = $"Saved default Proton: {selected ?? "(Auto)"}.";
            SettingsChanged?.Invoke();
        };
        var deleteProtonBtn = new Button { Content = "Delete selected managed Proton" };
        deleteProtonBtn.Click += async (_, _) => await DeleteSelectedProtonAsync();

        var fetchGeBtn = new Button { Content = "List GE-Proton releases" };
        fetchGeBtn.Click += async (_, _) => await LoadGeReleasesAsync();
        var installGeBtn = new Button { Content = "Install selected / latest GE-Proton", Classes = { "accent" } };
        installGeBtn.Click += async (_, _) => await InstallSelectedGeAsync();
        var installUmuBtn = new Button { Content = "Install verified umu-launcher" };
        installUmuBtn.Click += async (_, _) => await InstallUmuAsync();

        _compatTab = new TabItem
        {
            Header = "Proton, CEF & Linux",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new TextBlock { Text = "Default Proton runtime", FontWeight = FontWeight.SemiBold },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _protonDefaultBox, saveProtonBtn, deleteProtonBtn } },
                        new TextBlock { Text = "GE-Proton manager (GloriousEggroll · SHA-512 verified)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _geReleaseBox, fetchGeBtn, installGeBtn } },
                        new TextBlock { Text = "umu-launcher runtime", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        _umuStatusText,
                        installUmuBtn,
                        new TextBlock { Text = "Embedded Browser (CEF OSR runtime)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        _cefStatusText,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _cefInstallBtn, _cefClearCacheBtn, _cefRemoveBtn } },
                        new TextBlock { Text = "Global wrappers & availability", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        new WrapPanel { ItemSpacing = 12, LineSpacing = 6, Children = { _globalGameModeBox, _globalMangoHudBox, _globalGamescopeBox, _globalDgpuBox } },
                        saveWrappersBtn,
                        _wrapperHintsText,
                        checkFlatpakRomBtn,
                        new TextBlock { Text = "Controller udev / hidraw diagnostics", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        _hidrawDiagText
                    }
                }
            }
        };

        // ==================== 4. Downloads, Storage Inventory & Speed Test ====================
        _speedLimitBox = new TextBox { PlaceholderText = "0 = unlimited (MB/s)", Width = 180 };
        _diskSpaceText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var saveSpeedBtn = new Button { Content = "Apply speed limit", Classes = { "accent" } };
        saveSpeedBtn.Click += async (_, _) => await SaveSpeedLimitAsync();

        _inventoryList = new ListBox { MaxHeight = 190 };
        _inventoryList[!ListBox.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        var refreshInvBtn = new Button { Content = "Scan disk usage" };
        refreshInvBtn.Click += async (_, _) => await RefreshDiskInventoryAsync();
        var clearArtworkCacheBtn = new Button { Content = "Clear artwork & thumbnail caches" };
        clearArtworkCacheBtn.Click += async (_, _) => await ClearArtworkAndThumbnailCacheAsync();
        var clearCefCacheInvBtn = new Button { Content = "Clear CEF cache" };
        clearCefCacheInvBtn.Click += async (_, _) => await ClearCefCacheAsync();

        _speedTestSummaryText = new TextBlock { Text = "Click 'Run speed test' to measure latency, download, and upload throughput.", TextWrapping = TextWrapping.Wrap };
        _speedTestRatingsText = new TextBlock { FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.Wrap };
        _runSpeedTestBtn = new Button { Content = "Run internet speed test", Classes = { "accent" } };
        _runSpeedTestBtn.Click += async (_, _) => await RunSpeedTestAsync();
        _cancelSpeedTestBtn = new Button { Content = "Stop test", IsEnabled = false };
        _cancelSpeedTestBtn.Click += (_, _) => _speedTestCts?.Cancel();

        _downloadsTab = new TabItem
        {
            Header = "Downloads, Storage & Network",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new TextBlock { Text = "Global download speed limit (MB/s, 0 = unlimited)", FontWeight = FontWeight.SemiBold },
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _speedLimitBox, saveSpeedBtn } },
                        new TextBlock { Text = "Mounted storage", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0) },
                        _diskSpaceText,
                        new TextBlock { Text = "Disk & Media Inventory", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                        _inventoryList,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { refreshInvBtn, clearArtworkCacheBtn, clearCefCacheInvBtn } },
                        new TextBlock { Text = "Internet Speed Test", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        _speedTestSummaryText,
                        _speedTestRatingsText,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _runSpeedTestBtn, _cancelSpeedTestBtn } }
                    }
                }
            }
        };

        // ==================== 5. Audio & Portable Mode ====================
        _desktopMusicBox = new CheckBox { Content = "Allow ambient music playback in Desktop mode" };
        _uiSoundsBox = new CheckBox { Content = "Enable low-latency UI sounds (SDL3 Audio / libmpv)" };
        _audioBackendText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        _portableStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var saveAudioBtn = new Button { Content = "Save audio settings", Classes = { "accent" } };
        saveAudioBtn.Click += async (_, _) => await SaveAudioAsync();

        _audioPortableTab = new TabItem
        {
            Header = "Audio & Portable",
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(12),
                Children =
                {
                    new TextBlock { Text = "Audio playback", FontWeight = FontWeight.SemiBold },
                    _desktopMusicBox,
                    _uiSoundsBox,
                    _audioBackendText,
                    saveAudioBtn,
                    new TextBlock { Text = "Portable mode & paths", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 0) },
                    _portableStatusText
                }
            }
        };

        // ==================== 6. Security, Backups & Restore ====================
        _secretStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _migrateSecretsBtn = new Button { Content = "Migrate stored secrets to system keyring", Classes = { "accent" }, IsVisible = false };
        _migrateSecretsBtn.Click += async (_, _) => await MigrateSecretsToKeyringAsync();

        var exportBackupBtn = new Button { Content = "Export full backup (.llbackup)", Classes = { "accent" } };
        exportBackupBtn.Click += async (_, _) => await ExportBackupAsync();
        var restoreReplaceBtn = new Button { Content = "Restore from .llbackup (Replace)" };
        restoreReplaceBtn.Click += async (_, _) => await RestoreBackupAsync(merge: false);
        var restoreMergeBtn = new Button { Content = "Merge from .llbackup" };
        restoreMergeBtn.Click += async (_, _) => await RestoreBackupAsync(merge: true);
        var exportJsonBtn = new Button { Content = "Export LaunchLess JSON" };
        exportJsonBtn.Click += async (_, _) => await ExportJsonExchangeAsync();
        var importJsonBtn = new Button { Content = "Import LaunchLess JSON" };
        importJsonBtn.Click += async (_, _) => await ImportJsonExchangeAsync();
        var importPlayniteBtn = new Button { Content = "Import Playnite (.zip)" };
        importPlayniteBtn.Click += async (_, _) => await ImportPlayniteAsync();
        var exportDiagBtn = new Button { Content = "Export sanitized diagnostics" };
        exportDiagBtn.Click += async (_, _) => await ExportDiagnosticsAsync();

        _securityTab = new TabItem
        {
            Header = "Security & Backups",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new TextBlock { Text = "Secret storage & Keyring migration", FontWeight = FontWeight.SemiBold },
                        _secretStatusText,
                        _migrateSecretsBtn,
                        new TextBlock { Text = "Library Backup & Restore (.llbackup)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { exportBackupBtn, restoreReplaceBtn, restoreMergeBtn } },
                        new TextBlock { Text = "Library Exchange & Diagnostics", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { exportJsonBtn, importJsonBtn, importPlayniteBtn, exportDiagBtn } }
                    }
                }
            }
        };

        var tabs = new TabControl
        {
            ItemsSource = new[] { _generalTab, _displayTab, _compatTab, _downloadsTab, _audioPortableTab, _securityTab }
        };
        _closeBtn = new Button { Content = Loc.T("UiClose", "Close"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 96 };
        _closeBtn.Click += (_, _) => Close();

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        Grid.SetRow(tabs, 0);
        Grid.SetRow(_status, 1);
        Grid.SetRow(_closeBtn, 2);
        root.Children.Add(tabs);
        root.Children.Add(_status);
        root.Children.Add(_closeBtn);
        Content = root;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        try { await LoadStateAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex.Message; }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _speedTestCts?.Cancel();
        _speedTestCts?.Dispose();
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    private async Task LoadStateAsync()
    {
        var currentLang = await _store.GetPreferenceAsync(LocalizationService.PreferenceKey) ?? LocalizationService.CurrentCode;
        var languages = LocalizationService.Languages;
        var idx = 0;
        for (var i = 0; i < languages.Count; i++)
            if (languages[i].Code.Equals(currentLang, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        _syncingLanguage = true;
        try { _languageBox.SelectedIndex = idx; }
        finally { _syncingLanguage = false; }

        _steamIdBox.Text = await _store.GetPreferenceAsync(SteamIdPreference) ?? "";
        _bgImageBox.Text = await _store.GetPreferenceAsync(ConsoleBackgroundImagePreference) ?? "";
        _bgVideoBox.Text = await _store.GetPreferenceAsync(ConsoleBackgroundVideoPreference) ?? "";

        _autostartBox.IsChecked = LinuxShellIntegration.IsAutostartEnabled(_paths);
        _trayMinimizeBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("startup.closeToTray"), "true", StringComparison.OrdinalIgnoreCase);
        _profilePickerBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("startup.profilePicker"), "true", StringComparison.OrdinalIgnoreCase);
        _highContrastBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase);
        _reducedMotionBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
        if (double.TryParse(await _store.GetPreferenceAsync("desktop.accessibility.textScale"), NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
            _textScaleSlider.Value = Math.Clamp(scale, 85, 140);

        await RefreshLocalProfilesAsync();
        await LoadSavedDisplayProfilesAsync();
        await RefreshDisplaysAsync();

        _globalGameModeBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("linux.wrappers.gamemode"), "true", StringComparison.OrdinalIgnoreCase);
        _globalMangoHudBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("linux.wrappers.mangohud"), "true", StringComparison.OrdinalIgnoreCase);
        _globalGamescopeBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("linux.wrappers.gamescope"), "true", StringComparison.OrdinalIgnoreCase);
        _globalDgpuBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("linux.wrappers.dgpu"), "true", StringComparison.OrdinalIgnoreCase);

        _desktopMusicBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("audio.desktop.enabled"), "true", StringComparison.OrdinalIgnoreCase);
        _uiSoundsBox.IsChecked = !string.Equals(await _store.GetPreferenceAsync("audio.ui.enabled"), "false", StringComparison.OrdinalIgnoreCase);
        var paVer = LinuxPulseAudioNative.TryGetLibraryVersion();
        _audioBackendText.Text = $"PipeWire/PulseAudio native library: {(paVer is not null ? $"libpulse {paVer}" : "CLI fallback (pactl/wpctl)")}";
        _portableStatusText.Text = AppDataPaths.IsPortable
            ? $"Portable mode ACTIVE · Data directory: {AppDataPaths.ApplicationRoot}"
            : $"Standard XDG install · Data: {_paths.DataDirectory} · Config: {_paths.ConfigDirectory}\nPlace a 'portable.marker' file next to LaunchLess or pass --portable to enable portable mode.";

        RefreshProtonList(await _store.GetPreferenceAsync(LinuxGameCompatibility.DefaultProtonPreference));
        RefreshCefStatus();

        var launcher = LinuxGameLauncher.CreateFor(_paths);
        var systemUmu = launcher.LocateExecutable("umu-run");
        _umuStatusText.Text = systemUmu is not null
            ? $"umu-run available: {systemUmu}"
            : (_umuInstaller.IsInstalled ? $"Managed umu-launcher installed: {_umuInstaller.ExecutablePath}" : "umu-run not found. Click below to install verified umu-launcher.");

        var missing = new List<string>();
        if (launcher.LocateExecutable("gamemoderun") is null) missing.Add("gamemode");
        if (launcher.LocateExecutable("mangohud") is null) missing.Add("mangohud");
        if (launcher.LocateExecutable("gamescope") is null) missing.Add("gamescope");
        _wrapperHintsText.Text = missing.Count == 0
            ? "All gaming wrappers detected (gamemoderun, mangohud, gamescope)."
            : "Optional wrappers not found on PATH: " + string.Join(", ", missing);

        var diag = LinuxDiagnosticsExporter.BuildReport(ProductIdentity.VersionLabel, _paths, compatibility: _compatibility);
        var hidrawLine = diag.Split('\n').FirstOrDefault(l => l.Contains("ControllerHidrawAccess", StringComparison.Ordinal))?.Trim();
        _hidrawDiagText.Text = hidrawLine ?? "Controller hidraw diagnostics unavailable.";

        // Preference Key Alignment: read canonical downloads.speedLimitBytesPerSecond with legacy fallback
        long bps = _downloads?.MaxDownloadBytesPerSecond ?? 0;
        if (bps <= 0)
        {
            var rawSpeed = await _store.GetPreferenceAsync(LinuxDownloadQueue.SpeedLimitPreferenceKey);
            if (string.IsNullOrWhiteSpace(rawSpeed))
                rawSpeed = await _store.GetPreferenceAsync(LinuxDownloadQueue.MaxDownloadSpeedPreferenceKey);
            if (long.TryParse(rawSpeed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                bps = parsed;
        }
        _speedLimitBox.Text = bps > 0 ? (bps / (1024d * 1024d)).ToString("0.##", CultureInfo.InvariantCulture) : "0";

        try
        {
            var drive = new DriveInfo(_paths.DataDirectory);
            _diskSpaceText.Text = $"{drive.Name} ({drive.DriveFormat}) · {FormatBytes(drive.AvailableFreeSpace)} free of {FormatBytes(drive.TotalSize)}";
        }
        catch { _diskSpaceText.Text = $"Data directory: {_paths.DataDirectory}"; }

        await RefreshDiskInventoryAsync();
        await RefreshSecretStatusAsync();
    }

    // ==================== Live Language Switch ====================

    private async Task OnLanguageSelectionChangedAsync()
    {
        if (_syncingLanguage || _closed) return;
        var languages = LocalizationService.Languages;
        if (_languageBox.SelectedIndex < 0 || _languageBox.SelectedIndex >= languages.Count) return;
        var langCode = languages[_languageBox.SelectedIndex].Code;
        Loc.SetLanguage(langCode);
        await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, langCode);
        ApplyLiveLocalizedStrings();
        _status.Text = string.Equals(langCode, "es-ES", StringComparison.OrdinalIgnoreCase)
            ? "Idioma aplicado en vivo (Español)."
            : $"Language applied live ({langCode}).";
        SettingsChanged?.Invoke();
    }

    private void ApplyLiveLocalizedStrings()
    {
        var isEs = string.Equals(LocalizationService.CurrentCode, "es-ES", StringComparison.OrdinalIgnoreCase);
        Title = Loc.T("UiSettings", "Settings");
        _closeBtn.Content = Loc.T("UiClose", "Close");
        _generalTab.Header = isEs ? "General y perfiles" : "General & Profiles";
        _displayTab.Header = isEs ? "Perfiles de pantalla" : "Display Profiles";
        _compatTab.Header = isEs ? "Proton, CEF y Linux" : "Proton, CEF & Linux";
        _downloadsTab.Header = isEs ? "Descargas, almacenamiento y red" : "Downloads, Storage & Network";
        _audioPortableTab.Header = isEs ? "Audio y modo portátil" : "Audio & Portable";
        _securityTab.Header = isEs ? "Seguridad y copias" : "Security & Backups";
    }

    // ==================== Local Profile Management ====================

    private async Task RefreshLocalProfilesAsync()
    {
        try
        {
            _localProfiles = await _store.GetLocalProfilesAsync(_closing.Token);
            _activeProfileId = await _store.GetActiveLocalProfileIdAsync(_closing.Token);
            _profilesList.ItemsSource = _localProfiles.Select(p =>
            {
                var activeBadge = string.Equals(p.Id, _activeProfileId, StringComparison.Ordinal) ? " [Active]" : "";
                return $"{p.Name}{activeBadge} · Created {p.CreatedAtUtc.ToLocalTime():d}";
            }).ToArray();
            UpdateProfileDeleteButton();
        }
        catch { }
    }

    private void UpdateProfileDeleteButton()
    {
        if (_profilesList.SelectedIndex < 0 || _profilesList.SelectedIndex >= _localProfiles.Count)
        {
            _deleteProfileBtn.IsEnabled = false;
            return;
        }
        var selected = _localProfiles[_profilesList.SelectedIndex];
        _deleteProfileBtn.IsEnabled = _localProfiles.Count > 1
            && !string.Equals(selected.Id, _activeProfileId, StringComparison.Ordinal);
    }

    private async Task DeleteSelectedProfileAsync()
    {
        if (_profilesList.SelectedIndex < 0 || _profilesList.SelectedIndex >= _localProfiles.Count) return;
        var target = _localProfiles[_profilesList.SelectedIndex];
        if (string.Equals(target.Id, _activeProfileId, StringComparison.Ordinal))
        {
            _status.Text = "Switch to another profile before deleting the currently active profile.";
            return;
        }
        if (!await ConfirmDialog.ShowAsync(
                this,
                "Delete local profile",
                $"Permanently delete local profile '{target.Name}' and its library data? This action cannot be undone.",
                "Delete profile",
                "Cancel",
                isDestructive: true))
            return;
        try
        {
            await _store.DeleteLocalProfileAsync(target.Id, _closing.Token);
            await RefreshLocalProfilesAsync();
            _status.Text = $"Deleted local profile '{target.Name}'.";
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Could not delete profile: {ex.Message}"; }
    }

    // ==================== Display Profiles (Phase 0 Fix) ====================

    private async Task RefreshDisplaysAsync()
    {
        try
        {
            _detectedDisplays = await _displayProfiles.GetDisplaysAsync(_closing.Token);
            if (_closed) return;
            _displaysList.ItemsSource = _detectedDisplays.Select(d =>
                $"{d.Name} ({d.Id}) · {d.Width}×{d.Height} @ {d.RefreshRateHz:0.##} Hz{(d.IsPrimary ? " [Primary]" : "")}{(d.HdrEnabled ? " [HDR]" : "")}").ToArray();
            if (_detectedDisplays.Count > 0)
            {
                _baselineDisplay ??= _detectedDisplays.FirstOrDefault(d => d.IsPrimary) ?? _detectedDisplays[0];
                _displayBaselineText.Text = $"Baseline display mode captured: {_baselineDisplay.Id} · {_baselineDisplay.Width}×{_baselineDisplay.Height} @ {_baselineDisplay.RefreshRateHz:0.##} Hz";
                if (_displaysList.SelectedIndex < 0) _displaysList.SelectedIndex = 0;
            }
            else
            {
                _displayBaselineText.Text = "No display outputs reported (hyprctl / kscreen-doctor / xrandr not active in this session).";
            }
        }
        catch (Exception ex) { if (!_closed) _displayBaselineText.Text = $"Display detection failed: {ex.Message}"; }
    }

    private void PopulateFieldsFromSelectedDisplay()
    {
        if (_displaysList.SelectedIndex < 0 || _displaysList.SelectedIndex >= _detectedDisplays.Count) return;
        var d = _detectedDisplays[_displaysList.SelectedIndex];
        _dispWidthBox.Text = d.Width.ToString(CultureInfo.InvariantCulture);
        _dispHeightBox.Text = d.Height.ToString(CultureInfo.InvariantCulture);
        _dispRefreshBox.Text = d.RefreshRateHz.ToString("0.##", CultureInfo.InvariantCulture);
        _dispHdrBox.IsChecked = d.HdrSupported ? d.HdrEnabled : null;
    }

    private async Task LoadSavedDisplayProfilesAsync()
    {
        try
        {
            var raw = await _store.GetPreferenceAsync(DisplayProfilesPreference, _closing.Token);
            _savedDisplayProfiles = !string.IsNullOrWhiteSpace(raw)
                ? JsonSerializer.Deserialize<List<SavedDisplayProfile>>(raw) ?? []
                : [];
        }
        catch { _savedDisplayProfiles = []; }
        RefreshSavedDisplayProfilesList();
    }

    private void RefreshSavedDisplayProfilesList()
    {
        _savedDisplayProfilesList.ItemsSource = _savedDisplayProfiles
            .Select(p => $"{p.Name} · {p.DisplayId} · {p.Width}×{p.Height} @ {p.RefreshRateHz:0.##} Hz{(p.HdrEnabled == true ? " · HDR On" : p.HdrEnabled == false ? " · HDR Off" : "")}")
            .ToArray();
    }

    private async Task SaveDisplayProfileAsync()
    {
        var name = _dispProfileNameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _status.Text = "Enter a name for the display profile (e.g., Console 120Hz).";
            return;
        }
        var displayId = _displaysList.SelectedIndex >= 0 && _displaysList.SelectedIndex < _detectedDisplays.Count
            ? _detectedDisplays[_displaysList.SelectedIndex].Id
            : _baselineDisplay?.Id ?? "";
        if (string.IsNullOrWhiteSpace(displayId)
            || !int.TryParse(_dispWidthBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) || w <= 0
            || !int.TryParse(_dispHeightBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) || h <= 0
            || !double.TryParse(_dispRefreshBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) || hz <= 0)
        {
            _status.Text = "Select a display and enter valid resolution (Width × Height) and refresh rate (Hz).";
            return;
        }
        _savedDisplayProfiles.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        _savedDisplayProfiles.Add(new SavedDisplayProfile(name, displayId, w, h, hz, _dispHdrBox.IsChecked));
        await _store.SetPreferenceAsync(DisplayProfilesPreference, JsonSerializer.Serialize(_savedDisplayProfiles), _closing.Token);
        RefreshSavedDisplayProfilesList();
        _status.Text = $"Saved display profile '{name}' ({displayId}: {w}×{h} @ {hz:0.##} Hz).";
    }

    private async Task ApplyDisplayModeAsync()
    {
        var displayId = _displaysList.SelectedIndex >= 0 && _displaysList.SelectedIndex < _detectedDisplays.Count
            ? _detectedDisplays[_displaysList.SelectedIndex].Id
            : "";
        if (string.IsNullOrWhiteSpace(displayId)
            || !int.TryParse(_dispWidthBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) || w <= 0
            || !int.TryParse(_dispHeightBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) || h <= 0
            || !double.TryParse(_dispRefreshBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) || hz <= 0)
        {
            _status.Text = "Select a connected display and enter valid Width, Height, and Hz.";
            return;
        }
        var applied = await _displayProfiles.ApplyModeAsync(displayId, w, h, hz, _dispHdrBox.IsChecked, _closing.Token);
        _status.Text = applied
            ? $"Applied {w}×{h} @ {hz:0.##} Hz on {displayId}."
            : $"Could not apply mode on {displayId}. Verify compositor tool availability (hyprctl / kscreen-doctor / xrandr).";
        await RefreshDisplaysAsync();
    }

    private async Task ApplySelectedSavedDisplayProfileAsync()
    {
        if (_savedDisplayProfilesList.SelectedIndex < 0 || _savedDisplayProfilesList.SelectedIndex >= _savedDisplayProfiles.Count) return;
        var profile = _savedDisplayProfiles[_savedDisplayProfilesList.SelectedIndex];
        var applied = await _displayProfiles.ApplyModeAsync(profile.DisplayId, profile.Width, profile.Height, profile.RefreshRateHz, profile.HdrEnabled, _closing.Token);
        _status.Text = applied
            ? $"Applied display profile '{profile.Name}' on {profile.DisplayId}."
            : $"Could not apply display profile '{profile.Name}'.";
        await RefreshDisplaysAsync();
    }

    private async Task RevertDisplayBaselineAsync()
    {
        if (_baselineDisplay is not { } b)
        {
            _status.Text = "No baseline display mode was captured yet.";
            return;
        }
        var ok = await _displayProfiles.ApplyModeAsync(b.Id, b.Width, b.Height, b.RefreshRateHz, b.HdrSupported ? b.HdrEnabled : null, _closing.Token);
        _status.Text = ok
            ? $"Reverted {b.Id} to {b.Width}×{b.Height} @ {b.RefreshRateHz:0.##} Hz."
            : $"Could not revert display {b.Id}.";
        await RefreshDisplaysAsync();
    }

    private async Task DeleteSelectedDisplayProfileAsync()
    {
        if (_savedDisplayProfilesList.SelectedIndex < 0 || _savedDisplayProfilesList.SelectedIndex >= _savedDisplayProfiles.Count) return;
        var profile = _savedDisplayProfiles[_savedDisplayProfilesList.SelectedIndex];
        _savedDisplayProfiles.RemoveAt(_savedDisplayProfilesList.SelectedIndex);
        await _store.SetPreferenceAsync(DisplayProfilesPreference, JsonSerializer.Serialize(_savedDisplayProfiles), _closing.Token);
        RefreshSavedDisplayProfilesList();
        _status.Text = $"Removed display profile '{profile.Name}'.";
    }

    // ==================== CEF OSR Runtime Management ====================

    private void RefreshCefStatus()
    {
        _detectedCef = CefRuntimeInstaller.Detect(_paths);
        if (_detectedCef is { } cef)
        {
            _cefStatusText.Text =
                $"CEF OSR runtime DETECTED · Source: {cef.Source} · Version: {cef.Version ?? "unknown"}\n" +
                $"Path: {cef.RootDirectory}{(cef.UseZypak ? " (Flatpak Zypak)" : "")}";
            _cefRemoveBtn.IsEnabled = cef.Source == CefInstallSource.UserManaged && !string.IsNullOrWhiteSpace(cef.Version);
        }
        else
        {
            _cefStatusText.Text = $"CEF OSR runtime not installed. Managed location: {CefRuntimeInstaller.GetManagedRootDirectory(_paths)}";
            _cefRemoveBtn.IsEnabled = false;
        }
    }

    private async Task InstallCefRuntimeAsync()
    {
        _cefInstallBtn.IsEnabled = false;
        try
        {
            using var installer = new CefRuntimeInstaller(_paths);
            var progress = new Progress<CefInstallProgress>(p =>
            {
                if (!_closed) _status.Text = $"[CEF {p.Stage} {Math.Round(p.ProgressFraction * 100)}%] {p.Message}";
            });
            var installed = await installer.InstallAsync(progress: progress, ct: _closing.Token);
            if (_closed) return;
            RefreshCefStatus();
            await RefreshDiskInventoryAsync();
            _status.Text = $"CEF runtime {installed.Version} installed at {installed.RootDirectory}.";
            SettingsChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) _status.Text = $"CEF installation failed: {ex.Message}"; }
        finally { if (!_closed) _cefInstallBtn.IsEnabled = true; }
    }

    private async Task ClearCefCacheAsync()
    {
        var cacheDir = Path.Combine(_paths.CacheDirectory, "cef");
        if (!Directory.Exists(cacheDir))
        {
            _status.Text = "CEF browser cache is already empty.";
            return;
        }
        if (!await ConfirmDialog.ShowAsync(this, "Clear CEF browser cache",
                $"Clear cached embedded browser data at '{cacheDir}'? Saved storefront credentials in the keyring will not be removed.",
                "Clear cache", "Cancel", isDestructive: true))
            return;
        try
        {
            Directory.Delete(cacheDir, recursive: true);
            await RefreshDiskInventoryAsync();
            _status.Text = "Cleared CEF browser cache.";
        }
        catch (Exception ex) { _status.Text = $"Could not clear CEF cache: {ex.Message}"; }
    }

    private async Task RemoveManagedCefRuntimeAsync()
    {
        if (_detectedCef is not { Source: CefInstallSource.UserManaged, Version: { Length: > 0 } ver }) return;
        if (!await ConfirmDialog.ShowAsync(this, "Remove managed CEF runtime",
                $"Remove managed CEF runtime version '{ver}' from LaunchLess?",
                "Remove", "Cancel", isDestructive: true))
            return;
        try
        {
            using var installer = new CefRuntimeInstaller(_paths);
            var removed = installer.RemoveManagedRuntime(ver);
            RefreshCefStatus();
            await RefreshDiskInventoryAsync();
            _status.Text = removed ? $"Removed managed CEF runtime '{ver}'." : "Managed CEF runtime was already absent.";
        }
        catch (Exception ex) { _status.Text = $"Could not remove CEF runtime: {ex.Message}"; }
    }

    // ==================== Disk & Media Inventory ====================

    private async Task RefreshDiskInventoryAsync()
    {
        var profileRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        var items = await Task.Run(() =>
        {
            var rows = new List<(string Label, string Path, long Bytes)>
            {
                ("Artwork cache (covers & metadata)", Path.Combine(profileRoot, "Media"),
                    ComputeDirBytes(Path.Combine(profileRoot, "Media", "Covers"))
                    + ComputeDirBytes(Path.Combine(profileRoot, "Media", "Metadata"))),
                ("Achievement icons cache", Path.Combine(profileRoot, "Media", "Achievements"),
                    ComputeDirBytes(Path.Combine(profileRoot, "Media", "Achievements"))
                    + ComputeDirBytes(Path.Combine(_paths.CacheDirectory, "achievements"))),
                ("Media thumbnails cache", Path.Combine(_paths.CacheDirectory, "thumbnails"),
                    ComputeDirBytes(Path.Combine(_paths.CacheDirectory, "thumbnails"))),
                ("Save snapshots", Path.Combine(profileRoot, "GameSaveBackups"),
                    Math.Max(0, ComputeDirBytes(Path.Combine(profileRoot, "GameSaveBackups"))
                        - ComputeDirBytes(Path.Combine(profileRoot, "GameSaveBackups", "Ludusavi")))),
                ("Ludusavi backups", Path.Combine(profileRoot, "GameSaveBackups", "Ludusavi"),
                    ComputeDirBytes(Path.Combine(profileRoot, "GameSaveBackups", "Ludusavi"))),
                ("CEF browser cache", Path.Combine(_paths.CacheDirectory, "cef"),
                    ComputeDirBytes(Path.Combine(_paths.CacheDirectory, "cef"))),
                ("Proton & UMU runtimes", Path.Combine(_paths.DataDirectory, "Runtimes"),
                    ComputeDirBytes(Path.Combine(_paths.DataDirectory, "Runtimes"))
                    + ComputeDirBytes(CefRuntimeInstaller.GetManagedRootDirectory(_paths)))
            };
            var total = rows.Sum(r => r.Bytes);
            var lines = rows.Select(r => $"{r.Label}: {FormatBytes(r.Bytes)}").ToList();
            lines.Add($"Total managed storage & caches: {FormatBytes(total)}");
            return lines.ToArray();
        }, _closing.Token);
        if (!_closed) _inventoryList.ItemsSource = items;
    }

    private async Task ClearArtworkAndThumbnailCacheAsync()
    {
        if (!await ConfirmDialog.ShowAsync(this, "Clear artwork & thumbnail caches",
                "Delete cached thumbnails and achievement icon caches? Your library database, save snapshots, and custom covers will be preserved.",
                "Clear caches", "Cancel", isDestructive: true))
            return;
        try
        {
            foreach (var dir in new[]
            {
                Path.Combine(_paths.CacheDirectory, "thumbnails"),
                Path.Combine(_paths.CacheDirectory, "achievements")
            })
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            await RefreshDiskInventoryAsync();
            _status.Text = "Cleared thumbnail and achievement icon caches.";
        }
        catch (Exception ex) { _status.Text = $"Cache cleanup failed: {ex.Message}"; }
    }

    private static long ComputeDirBytes(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (info.LinkTarget is null) total += info.Length;
                }
                catch { }
            }
        }
        catch { }
        return total;
    }

    // ==================== Internet Speed Test ====================

    private async Task RunSpeedTestAsync()
    {
        _speedTestCts?.Cancel();
        _speedTestCts?.Dispose();
        _speedTestCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _runSpeedTestBtn.IsEnabled = false;
        _cancelSpeedTestBtn.IsEnabled = true;
        _speedTestSummaryText.Text = "Starting speed test…";
        _speedTestRatingsText.Text = "";

        try
        {
            using var service = new InternetSpeedTestService(phaseDuration: TimeSpan.FromSeconds(8));
            var progress = new Progress<InternetSpeedTestSnapshot>(snap =>
            {
                if (_closed) return;
                var dl = snap.DownloadMbps is { } d ? $"{d:0.1} Mbps" : (snap.Phase == SpeedTestPhase.MeasuringDownload ? $"{snap.CurrentMbps:0.1} Mbps…" : "—");
                var ul = snap.UploadMbps is { } u ? $"{u:0.1} Mbps" : (snap.Phase == SpeedTestPhase.MeasuringUpload ? $"{snap.CurrentMbps:0.1} Mbps…" : "—");
                var ping = snap.IdlePingMs is { } p ? $"{p:0.#} ms" : "—";
                _speedTestSummaryText.Text = $"Phase: {snap.Phase} · Ping: {ping} · Download: {dl} · Upload: {ul}";
                if (snap.Phase == SpeedTestPhase.Completed)
                {
                    var r = snap.Ratings;
                    _speedTestRatingsText.Text = $"Quality ratings (1–5): Gaming {r.Gaming}/5 · Streaming {r.VideoStreaming}/5 · Web {r.WebBrowsing}/5 · Video Calls {r.VideoCalls}/5";
                }
                else if (!string.IsNullOrWhiteSpace(snap.ErrorMessage))
                {
                    _speedTestRatingsText.Text = snap.ErrorMessage;
                }
            });
            var result = await service.RunAsync(progress, _speedTestCts.Token);
            if (!_closed)
            {
                _status.Text = result.Phase == SpeedTestPhase.Completed
                    ? $"Speed test completed: ↓ {result.DownloadMbps:0.1} Mbps · ↑ {result.UploadMbps:0.1} Mbps · Ping {result.IdlePingMs:0.#} ms"
                    : $"Speed test ended ({result.Phase}). {result.ErrorMessage}";
            }
        }
        catch (OperationCanceledException)
        {
            if (!_closed) _speedTestSummaryText.Text = "Speed test canceled.";
        }
        catch (Exception ex)
        {
            if (!_closed) _speedTestSummaryText.Text = $"Speed test failed: {ex.Message}";
        }
        finally
        {
            if (!_closed)
            {
                _runSpeedTestBtn.IsEnabled = true;
                _cancelSpeedTestBtn.IsEnabled = false;
            }
        }
    }

    // ==================== General, Proton, Wrappers, Speed Limit, Audio ====================

    private void RefreshProtonList(string? currentDefault)
    {
        var items = new List<string> { "(Auto)" };
        items.AddRange(_compatibility.FindProtonInstallations().Select(p => p.Id));
        _protonDefaultBox.ItemsSource = items;
        var match = items.FindIndex(i => string.Equals(i, currentDefault, StringComparison.Ordinal));
        _protonDefaultBox.SelectedIndex = match >= 0 ? match : 0;
    }

    private async Task BrowseMediaPathAsync(TextBox target, string title, string[] patterns)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Media") { Patterns = patterns }]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) target.Text = path;
    }

    private async Task SaveGeneralAsync()
    {
        var languages = LocalizationService.Languages;
        var langCode = _languageBox.SelectedIndex >= 0 && _languageBox.SelectedIndex < languages.Count
            ? languages[_languageBox.SelectedIndex].Code
            : "en-US";
        await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, langCode);
        Loc.SetLanguage(langCode);
        ApplyLiveLocalizedStrings();

        await _store.SetPreferenceAsync(SteamIdPreference, _steamIdBox.Text?.Trim() ?? "");
        await _store.SetPreferenceAsync(ConsoleBackgroundImagePreference, _bgImageBox.Text?.Trim() ?? "");
        await _store.SetPreferenceAsync(ConsoleBackgroundVideoPreference, _bgVideoBox.Text?.Trim() ?? "");
        await _store.SetPreferenceAsync("startup.closeToTray", _trayMinimizeBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("startup.profilePicker", _profilePickerBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("desktop.accessibility.highContrast", _highContrastBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("controller.reducedMotion", _reducedMotionBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("desktop.accessibility.textScale", Math.Round(_textScaleSlider.Value).ToString(CultureInfo.InvariantCulture));
        await LinuxShellIntegration.SetAutostartAsync(_paths, _autostartBox.IsChecked == true);
        _status.Text = "General, accessibility & background settings saved.";
        SettingsChanged?.Invoke();
    }

    private async Task ResetPreferencesAsync()
    {
        if (!await ConfirmDialog.ShowAsync(this, "Reset preferences", "Reset interface, accessibility, and Linux launcher preferences to defaults? Your games and saves will not be deleted.", "Reset", "Cancel", isDestructive: true))
            return;
        await _store.DeletePreferencesAsync([
            LocalizationService.PreferenceKey, "startup.closeToTray", "desktop.accessibility.highContrast",
            "desktop.accessibility.textScale", "controller.reducedMotion", LinuxGameCompatibility.DefaultProtonPreference,
            LinuxDownloadQueue.SpeedLimitPreferenceKey, LinuxDownloadQueue.MaxDownloadSpeedPreferenceKey,
            ConsoleBackgroundImagePreference, ConsoleBackgroundVideoPreference
        ]);
        _status.Text = "Preferences reset to defaults.";
        await LoadStateAsync();
        SettingsChanged?.Invoke();
    }

    private async Task LoadGeReleasesAsync()
    {
        try
        {
            _status.Text = "Loading GE-Proton releases from GitHub…";
            var tags = await _protonInstaller.ListAvailableReleasesAsync(15);
            _geReleaseBox.ItemsSource = tags;
            if (tags.Count > 0) _geReleaseBox.SelectedIndex = 0;
            _status.Text = $"Loaded {tags.Count} GE-Proton releases.";
        }
        catch (Exception ex) { _status.Text = $"Could not list GE-Proton releases: {ex.Message}"; }
    }

    private async Task InstallSelectedGeAsync()
    {
        try
        {
            var tag = _geReleaseBox.SelectedItem as string;
            var progress = new Progress<string>(msg => _status.Text = msg);
            var installed = string.IsNullOrWhiteSpace(tag)
                ? await _protonInstaller.InstallLatestAsync(progress, CancellationToken.None)
                : await _protonInstaller.InstallReleaseAsync(tag, progress, CancellationToken.None);
            RefreshProtonList(installed.Id);
            await RefreshDiskInventoryAsync();
            _status.Text = $"Installed {installed.Id}.";
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"GE-Proton install failed: {ex.Message}"; }
    }

    private async Task DeleteSelectedProtonAsync()
    {
        var selected = _protonDefaultBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(selected) || selected == "(Auto)")
        {
            _status.Text = "Select a managed Proton version to delete.";
            return;
        }
        if (!await ConfirmDialog.ShowAsync(this, "Delete Proton runtime", $"Remove managed Proton runtime '{selected}' from LaunchLess?", "Delete", "Cancel", isDestructive: true))
            return;
        try
        {
            var removed = _protonInstaller.DeleteManagedInstallation(selected);
            _status.Text = removed ? $"Deleted {selected}." : $"'{selected}' is not a LaunchLess-managed Proton installation (Steam Protons are left untouched).";
            RefreshProtonList(null);
            await RefreshDiskInventoryAsync();
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task InstallUmuAsync()
    {
        try
        {
            var progress = new Progress<string>(msg => _status.Text = msg);
            var path = await _umuInstaller.InstallPinnedAsync(progress);
            _umuStatusText.Text = $"Managed umu-launcher installed: {path}";
            await RefreshDiskInventoryAsync();
            _status.Text = "Installed verified umu-launcher.";
        }
        catch (Exception ex) { _status.Text = $"umu-launcher install failed: {ex.Message}"; }
    }

    private async Task SaveSpeedLimitAsync()
    {
        if (!double.TryParse(_speedLimitBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mbPerSec) || mbPerSec < 0)
        {
            _status.Text = "Enter a valid non-negative speed in MB/s (0 = unlimited).";
            return;
        }
        var bps = (long)Math.Round(mbPerSec * 1024d * 1024d);
        if (_downloads is not null)
        {
            await _downloads.SetMaxDownloadBytesPerSecondAsync(bps);
        }
        else
        {
            var formatted = bps.ToString(CultureInfo.InvariantCulture);
            await _store.SetPreferenceAsync(LinuxDownloadQueue.SpeedLimitPreferenceKey, formatted);
            await _store.SetPreferenceAsync(LinuxDownloadQueue.MaxDownloadSpeedPreferenceKey, formatted);
        }
        _status.Text = bps == 0 ? "Download speed limit disabled (unlimited)." : $"Download speed limit set to {mbPerSec:0.##} MB/s.";
    }

    // ==================== Real Secret Migration (Phase 0 Fix) ====================

    private async Task RefreshSecretStatusAsync()
    {
        var keyringOk = _secrets is not null && await _secrets.IsKeyringAvailableAsync(_closing.Token);
        var hasFallback = _secrets?.HasLocalFallbackKey == true;
        _migrateSecretsBtn.IsVisible = keyringOk && hasFallback;
        _secretStatusText.Text = keyringOk
            ? (hasFallback
                ? "Secret Service (org.freedesktop.secrets) is available. A legacy local 0600 AES fallback key is also present — click below to re-encrypt all stored credentials into the system keyring."
                : "Secret Service (org.freedesktop.secrets) active and protecting all credentials.")
            : "Secret Service unavailable in this session; using strict 0600 AES-256-GCM local fallback.";
    }

    private async Task MigrateSecretsToKeyringAsync()
    {
        if (_secrets is null) return;
        _migrateSecretsBtn.IsEnabled = false;
        try
        {
            var ok = await _secrets.IsKeyringAvailableAsync(_closing.Token);
            if (!ok)
            {
                _status.Text = "Could not connect to system keyring. Ensure GNOME Keyring or KWallet is unlocked.";
                return;
            }

            _status.Text = "Migrating stored credentials, provider sessions, download engine profiles, and plugin secrets into Secret Service…";
            var profileRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
            var pluginSecretsDir = Path.Combine(profileRoot, "Plugins", "Secrets");
            var report = await _secrets.MigrateAllStoredSecretsAsync(_store, pluginSecretsDir, _closing.Token);

            // Verify post-migration keyring readiness
            var verifiedPrefs = await _store.GetAllPreferencesAsync(_closing.Token);
            var remainingFallback = 0;
            foreach (var raw in verifiedPrefs.Values)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                try
                {
                    var bytes = Convert.FromBase64String(raw);
                    if (LinuxSecretProtector.IsProtectedWithLocalFallback(bytes))
                        remainingFallback++;
                }
                catch (FormatException) { }
            }

            if (!report.KeyringAvailable)
            {
                _status.Text = "System keyring became unavailable during migration. Keeping local fallback key.";
            }
            else if (report.FailedCount > 0 || remainingFallback > 0)
            {
                _status.Text = $"Migrated {report.MigratedCount} secret(s), but {report.FailedCount + remainingFallback} item(s) could not be migrated. Local fallback key was preserved to prevent data loss.";
            }
            else
            {
                var keyNote = report.FallbackKeyRemoved
                    ? "Legacy local fallback master-key was securely wiped and removed."
                    : "Verified all secrets are now protected by the system keyring.";
                _status.Text = $"Migration verified: {report.MigratedCount} secret(s) re-encrypted into Secret Service. {keyNote}";
            }
            await RefreshSecretStatusAsync();
        }
        catch (Exception ex) { _status.Text = $"Secret migration failed: {ex.Message}"; }
        finally { if (!_closed) _migrateSecretsBtn.IsEnabled = true; }
    }

    // ==================== Library Backup & Restore (.llbackup) ====================

    private async Task ExportBackupAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export LaunchLess backup",
            SuggestedFileName = $"LaunchLess-Backup-{DateTime.Now:yyyyMMdd}.llbackup",
            DefaultExtension = "llbackup"
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            await new LibraryBackupService(_store).ExportAsync(path, _closing.Token);
            _status.Text = $"Backup exported to {path}.";
        }
        catch (Exception ex) { _status.Text = $"Backup failed: {ex.Message}"; }
    }

    private async Task RestoreBackupAsync(bool merge)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = merge ? "Select LaunchLess backup (.llbackup) to merge" : "Select LaunchLess backup (.llbackup) to restore",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("LaunchLess backup") { Patterns = ["*.llbackup"] }]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var svc = new LibraryBackupService(_store);
            var preview = await svc.InspectAsync(path, _closing.Token);
            string summary;
            if (merge)
            {
                var mergeInfo = await svc.InspectMergeAsync(path, _closing.Token);
                summary = $"Backup created {preview.CreatedAtUtc.ToLocalTime():g} (v{preview.ApplicationVersion}).\n" +
                          $"Incoming: {mergeInfo.IncomingGames} games ({mergeInfo.NewGames} new, {mergeInfo.MatchingGames} matching), {mergeInfo.NewSessions} new play sessions.\n" +
                          "LaunchLess will create an automatic safety backup before merging.";
            }
            else
            {
                summary = $"Backup created {preview.CreatedAtUtc.ToLocalTime():g} (v{preview.ApplicationVersion}).\n" +
                          $"Contains {preview.Games} games, {preview.Copies} copies, {preview.Sessions} sessions, {preview.Achievements} achievements.\n" +
                          "This replaces the current profile library (an automatic safety backup is saved first).";
            }

            if (!await ConfirmDialog.ShowAsync(
                    this,
                    merge ? "Merge library backup" : "Restore library backup",
                    summary,
                    merge ? "Merge backup" : "Restore & replace",
                    "Cancel",
                    isDestructive: !merge))
                return;

            _status.Text = merge ? "Merging backup…" : "Restoring backup…";
            if (merge) await svc.RestoreMergeAsync(path, _closing.Token);
            else await svc.RestoreReplaceAsync(path, _closing.Token);

            _status.Text = merge ? "Backup merged successfully." : "Backup restored successfully.";
            await LoadStateAsync();
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Backup restore failed: {ex.Message}"; }
    }

    private async Task ExportJsonExchangeAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export LaunchLess JSON exchange",
            SuggestedFileName = "launchless-library.json",
            DefaultExtension = "json"
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            var count = await LibraryExchangeService.ExportAsync(_store, path);
            _status.Text = $"Exported {count} games to {path}.";
        }
        catch (Exception ex) { _status.Text = $"Export failed: {ex.Message}"; }
    }

    private async Task ImportJsonExchangeAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import LaunchLess JSON exchange",
            AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var pkg = await LibraryExchangeService.ReadAsync(path);
            var engine = new LibraryImportEngine(_store);
            var options = new ImportOptions(CreateRecoveryBackup: true);
            var preview = await engine.AnalyzeAsync(pkg, options);
            if (!await ConfirmDialog.ShowAsync(this, "Confirm library import", $"Found {preview.Items.Count} entries ({preview.NewCount} new, {preview.MatchedCount} existing). Import now?", "Import", "Cancel"))
                return;
            var result = await engine.CommitAsync(preview, options);
            _status.Text = $"Imported {result.AddedGames} new games, updated {result.UpdatedGames}.";
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Import failed: {ex.Message}"; }
    }

    private async Task SaveGlobalWrappersAsync()
    {
        await _store.SetPreferenceAsync("linux.wrappers.gamemode", _globalGameModeBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("linux.wrappers.mangohud", _globalMangoHudBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("linux.wrappers.gamescope", _globalGamescopeBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("linux.wrappers.dgpu", _globalDgpuBox.IsChecked == true ? "true" : "false");
        _status.Text = "Saved global Linux wrapper defaults.";
        SettingsChanged?.Invoke();
    }

    private async Task SaveAudioAsync()
    {
        await _store.SetPreferenceAsync("audio.desktop.enabled", _desktopMusicBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("audio.ui.enabled", _uiSoundsBox.IsChecked == true ? "true" : "false");
        _status.Text = "Audio preferences saved.";
        SettingsChanged?.Invoke();
    }

    private async Task CheckFlatpakRomAccessAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Select ROM or external game folder to verify Flatpak access" });
        var folder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folder)) return;
        var discovery = new LinuxEmulatorDiscovery(_paths, LinuxGameLauncher.CreateFor(_paths));
        var issues = new List<string>();
        foreach (var preset in LaunchLess.Desktop.Services.Emulation.EmulatorPresetCatalog.Presets.Where(p => !string.IsNullOrWhiteSpace(p.FlathubAppId)))
        {
            var (hasAccess, warning) = await discovery.CheckFlatpakRomAccessAsync(preset.FlathubAppId!, folder);
            if (!hasAccess && !string.IsNullOrWhiteSpace(warning)) issues.Add($"{preset.DisplayName}: {warning}");
        }
        _status.Text = issues.Count == 0
            ? $"Flatpak sandbox access verified for {folder}."
            : string.Join(" | ", issues);
    }

    private async Task ImportPlayniteAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Playnite backup (.zip)",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Playnite backup") { Patterns = ["*.zip"] }]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var pkg = await PlayniteLibraryReader.ReadAsync(path);
            var engine = new LibraryImportEngine(_store);
            var options = new ImportOptions(CreateRecoveryBackup: true);
            var preview = await engine.AnalyzeAsync(pkg, options);
            if (!await ConfirmDialog.ShowAsync(this, "Confirm Playnite import", $"Found {preview.Items.Count} Playnite entries ({preview.NewCount} new, {preview.MatchedCount} existing). Import now?", "Import", "Cancel"))
                return;
            var result = await engine.CommitAsync(preview, options);
            _status.Text = $"Playnite import complete: {result.AddedGames} added, {result.UpdatedGames} updated.";
            SettingsChanged?.Invoke();
        }
        catch (Exception ex) { _status.Text = $"Playnite import failed: {ex.Message}"; }
    }

    private async Task ExportDiagnosticsAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export sanitized Linux diagnostics",
            SuggestedFileName = "launchless-linux-diagnostics.txt",
            DefaultExtension = "txt"
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        var report = LinuxDiagnosticsExporter.BuildReport(ProductIdentity.VersionLabel, _paths, compatibility: _compatibility);
        await File.WriteAllTextAsync(path, report);
        _status.Text = $"Diagnostics saved to {path}.";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}
