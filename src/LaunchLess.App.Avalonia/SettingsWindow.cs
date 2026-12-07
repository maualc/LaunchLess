using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Import;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class SettingsWindow : Window
{
    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly LinuxGameCompatibility _compatibility;
    private readonly LinuxDownloadQueue? _downloads;
    private readonly LinuxSecretProtector? _secrets;
    private readonly TextBlock _status;
    private readonly ComboBox _languageBox;
    private readonly CheckBox _autostartBox;
    private readonly CheckBox _trayMinimizeBox;
    private readonly CheckBox _profilePickerBox;
    private readonly CheckBox _highContrastBox;
    private readonly CheckBox _reducedMotionBox;
    private readonly Slider _textScaleSlider;
    private readonly TextBlock _textScaleLabel;
    private readonly ComboBox _protonDefaultBox;
    private readonly ComboBox _geReleaseBox;
    private readonly TextBlock _umuStatusText;
    private readonly TextBlock _wrapperHintsText;
    private readonly CheckBox _globalGameModeBox;
    private readonly CheckBox _globalMangoHudBox;
    private readonly CheckBox _globalGamescopeBox;
    private readonly CheckBox _globalDgpuBox;
    private readonly TextBlock _hidrawDiagText;
    private readonly CheckBox _desktopMusicBox;
    private readonly CheckBox _uiSoundsBox;
    private readonly TextBlock _audioBackendText;
    private readonly TextBlock _portableStatusText;
    private readonly TextBox _speedLimitBox;
    private readonly TextBlock _diskSpaceText;
    private readonly TextBlock _secretStatusText;
    private readonly Button _migrateSecretsBtn;
    private readonly ProtonReleaseInstaller _protonInstaller;
    private readonly UmuRuntimeInstaller _umuInstaller;

    public event Action? SettingsChanged;

    public SettingsWindow(
        LibraryStore store,
        XdgPlatformPaths paths,
        LinuxGameCompatibility compatibility,
        LinuxDownloadQueue? downloads = null,
        LinuxSecretProtector? secrets = null)
    {
        _store = store;
        _paths = paths;
        _compatibility = compatibility;
        _downloads = downloads;
        _secrets = secrets;
        _protonInstaller = new ProtonReleaseInstaller(paths.DataDirectory);
        _umuInstaller = new UmuRuntimeInstaller(paths.DataDirectory);

        Title = "Settings";
        Width = 820;
        Height = 640;
        MinWidth = 680;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

        // --- General & Accessibility ---
        _languageBox = new ComboBox
        {
            ItemsSource = LocalizationService.Languages.Select(l => $"{l.Code} — {l.NativeName}").ToArray(),
            MinWidth = 220
        };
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

        var generalTab = new TabItem
        {
            Header = "General & Accessibility",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new TextBlock { Text = "Language", FontWeight = FontWeight.SemiBold },
                        _languageBox,
                        _autostartBox,
                        _trayMinimizeBox,
                        _profilePickerBox,
                        new TextBlock { Text = "Accessibility", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        _highContrastBox,
                        _reducedMotionBox,
                        _textScaleLabel,
                        _textScaleSlider,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Margin = new Thickness(0, 8, 0, 0),
                            Children = { saveGeneralBtn, resetBtn }
                        }
                    }
                }
            }
        };

        // --- Linux Compatibility & Proton ---
        _protonDefaultBox = new ComboBox { MinWidth = 280 };
        _geReleaseBox = new ComboBox { MinWidth = 240, PlaceholderText = "Load GE-Proton releases…" };
        _umuStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _wrapperHintsText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        _globalGameModeBox = new CheckBox { Content = "Enable GameMode by default" };
        _globalMangoHudBox = new CheckBox { Content = "Enable MangoHud by default" };
        _globalGamescopeBox = new CheckBox { Content = "Enable Gamescope by default" };
        _globalDgpuBox = new CheckBox { Content = "Prefer dedicated GPU (NVIDIA Optimus / AMD PRIME)" };
        _hidrawDiagText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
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

        var compatTab = new TabItem
        {
            Header = "Proton & Linux Gaming",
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
                        new TextBlock { Text = "GE-Proton manager (GloriousEggroll · SHA-512 verified)", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _geReleaseBox, fetchGeBtn, installGeBtn } },
                        new TextBlock { Text = "umu-launcher runtime", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        _umuStatusText,
                        installUmuBtn,
                        new TextBlock { Text = "Global wrappers & availability", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        new WrapPanel { ItemSpacing = 12, LineSpacing = 6, Children = { _globalGameModeBox, _globalMangoHudBox, _globalGamescopeBox, _globalDgpuBox } },
                        saveWrappersBtn,
                        _wrapperHintsText,
                        checkFlatpakRomBtn,
                        new TextBlock { Text = "Controller udev / hidraw diagnostics", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        _hidrawDiagText
                    }
                }
            }
        };

        // --- Downloads & Storage ---
        _speedLimitBox = new TextBox { PlaceholderText = "0 = unlimited (MB/s)", Width = 180 };
        _diskSpaceText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var saveSpeedBtn = new Button { Content = "Apply speed limit", Classes = { "accent" } };
        saveSpeedBtn.Click += async (_, _) => await SaveSpeedLimitAsync();

        var downloadsTab = new TabItem
        {
            Header = "Downloads & Storage",
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(12),
                Children =
                {
                    new TextBlock { Text = "Global download speed limit (MB/s, 0 = unlimited)", FontWeight = FontWeight.SemiBold },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _speedLimitBox, saveSpeedBtn } },
                    new TextBlock { Text = "Mounted storage", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                    _diskSpaceText
                }
            }
        };

        // --- Audio & Portable Mode ---
        _desktopMusicBox = new CheckBox { Content = "Allow ambient music playback in Desktop mode" };
        _uiSoundsBox = new CheckBox { Content = "Enable low-latency UI sounds (SDL3 Audio / libmpv)" };
        _audioBackendText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        _portableStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var saveAudioBtn = new Button { Content = "Save audio settings", Classes = { "accent" } };
        saveAudioBtn.Click += async (_, _) => await SaveAudioAsync();

        var audioPortableTab = new TabItem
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

        // --- Security, Backups & Import ---
        _secretStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _migrateSecretsBtn = new Button { Content = "Migrate fallback key to system keyring", IsVisible = false };
        _migrateSecretsBtn.Click += async (_, _) => await MigrateSecretsToKeyringAsync();
        var exportBackupBtn = new Button { Content = "Export full backup (.llbackup)" };
        exportBackupBtn.Click += async (_, _) => await ExportBackupAsync();
        var exportJsonBtn = new Button { Content = "Export LaunchLess JSON" };
        exportJsonBtn.Click += async (_, _) => await ExportJsonExchangeAsync();
        var importJsonBtn = new Button { Content = "Import LaunchLess JSON" };
        importJsonBtn.Click += async (_, _) => await ImportJsonExchangeAsync();
        var importPlayniteBtn = new Button { Content = "Import Playnite (.zip / folder)" };
        importPlayniteBtn.Click += async (_, _) => await ImportPlayniteAsync();
        var exportDiagBtn = new Button { Content = "Export sanitized diagnostics" };
        exportDiagBtn.Click += async (_, _) => await ExportDiagnosticsAsync();

        var securityTab = new TabItem
        {
            Header = "Security & Backups",
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(12),
                Children =
                {
                    new TextBlock { Text = "Secret storage status", FontWeight = FontWeight.SemiBold },
                    _secretStatusText,
                    _migrateSecretsBtn,
                    new TextBlock { Text = "Library backups & exchange", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { exportBackupBtn, exportJsonBtn, importJsonBtn, importPlayniteBtn, exportDiagBtn } }
                }
            }
        };

        var tabs = new TabControl { ItemsSource = new[] { generalTab, compatTab, downloadsTab, audioPortableTab, securityTab } };
        var closeBtn = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        closeBtn.Click += (_, _) => Close();

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        Grid.SetRow(tabs, 0);
        Grid.SetRow(_status, 1);
        Grid.SetRow(closeBtn, 2);
        root.Children.Add(tabs);
        root.Children.Add(_status);
        root.Children.Add(closeBtn);
        Content = root;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await LoadStateAsync();
    }

    private async Task LoadStateAsync()
    {
        var currentLang = await _store.GetPreferenceAsync(LocalizationService.PreferenceKey) ?? LocalizationService.CurrentCode;
        var languages = LocalizationService.Languages;
        var idx = 0;
        for (var i = 0; i < languages.Count; i++)
            if (languages[i].Code.Equals(currentLang, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        _languageBox.SelectedIndex = idx;

        _autostartBox.IsChecked = LinuxShellIntegration.IsAutostartEnabled(_paths);
        _trayMinimizeBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("startup.closeToTray"), "true", StringComparison.OrdinalIgnoreCase);
        _profilePickerBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("startup.profilePicker"), "true", StringComparison.OrdinalIgnoreCase);
        _highContrastBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("desktop.accessibility.highContrast"), "true", StringComparison.OrdinalIgnoreCase);
        _reducedMotionBox.IsChecked = string.Equals(await _store.GetPreferenceAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
        if (double.TryParse(await _store.GetPreferenceAsync("desktop.accessibility.textScale"), NumberStyles.Float, CultureInfo.InvariantCulture, out var scale))
            _textScaleSlider.Value = Math.Clamp(scale, 85, 140);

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
        var launcher = LinuxGameLauncher.CreateFor(_paths);
        var systemUmu = launcher.LocateExecutable("umu-run");
        _umuStatusText.Text = systemUmu is not null
            ? $"umu-run available: {systemUmu}"
            : (_umuInstaller.IsInstalled ? $"Managed umu-launcher installed: {_umuInstaller.ExecutablePath}" : "umu-run not found. Click below to install verified umu-launcher 1.4.4.");

        var missing = new List<string>();
        if (launcher.LocateExecutable("gamemoderun") is null) missing.Add("gamemode (apt: gamemode / dnf: gamemode / pacman: gamemode)");
        if (launcher.LocateExecutable("mangohud") is null) missing.Add("mangohud (apt/dnf/pacman: mangohud or Flatpak VulkanLayer.MangoHud)");
        if (launcher.LocateExecutable("gamescope") is null) missing.Add("gamescope (apt/dnf/pacman: gamescope or Flatpak VulkanLayer.gamescope)");
        _wrapperHintsText.Text = missing.Count == 0
            ? "All gaming wrappers detected (gamemoderun, mangohud, gamescope)."
            : "Optional wrappers not found on PATH: " + string.Join("; ", missing);

        var diag = LinuxDiagnosticsExporter.BuildReport(ProductIdentity.VersionLabel, _paths, compatibility: _compatibility);
        var hidrawLine = diag.Split('\n').FirstOrDefault(l => l.Contains("ControllerHidrawAccess", StringComparison.Ordinal))?.Trim();
        _hidrawDiagText.Text = hidrawLine ?? "Controller hidraw diagnostics unavailable.";

        var bps = _downloads?.MaxDownloadBytesPerSecond ?? 0;
        _speedLimitBox.Text = bps > 0 ? (bps / (1024d * 1024d)).ToString("0.##", CultureInfo.InvariantCulture) : "0";

        try
        {
            var drive = new DriveInfo(_paths.DataDirectory);
            _diskSpaceText.Text = $"{drive.Name} ({drive.DriveFormat}) · {drive.AvailableFreeSpace / (1024d * 1024 * 1024):0.1} GiB free of {drive.TotalSize / (1024d * 1024 * 1024):0.1} GiB";
        }
        catch { _diskSpaceText.Text = $"Data directory: {_paths.DataDirectory}"; }

        var keyringOk = _secrets is not null && await _secrets.IsKeyringAvailableAsync();
        var hasFallback = _secrets?.HasLocalFallbackKey == true;
        _migrateSecretsBtn.IsVisible = keyringOk && hasFallback;
        _secretStatusText.Text = keyringOk
            ? (hasFallback
                ? "Secret Service (org.freedesktop.secrets) is available. A legacy local 0600 AES fallback key is also present — click below to migrate."
                : "Secret Service (org.freedesktop.secrets) active and protecting credentials.")
            : "Secret Service unavailable in this session; using strict 0600 AES-256-GCM local fallback.";
    }

    private void RefreshProtonList(string? currentDefault)
    {
        var items = new List<string> { "(Auto)" };
        items.AddRange(_compatibility.FindProtonInstallations().Select(p => p.Id));
        _protonDefaultBox.ItemsSource = items;
        var match = items.FindIndex(i => string.Equals(i, currentDefault, StringComparison.Ordinal));
        _protonDefaultBox.SelectedIndex = match >= 0 ? match : 0;
    }

    private async Task SaveGeneralAsync()
    {
        var languages = LocalizationService.Languages;
        var langCode = _languageBox.SelectedIndex >= 0 && _languageBox.SelectedIndex < languages.Count
            ? languages[_languageBox.SelectedIndex].Code
            : "en-US";
        await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, langCode);
        Loc.SetLanguage(langCode);
        await _store.SetPreferenceAsync("startup.closeToTray", _trayMinimizeBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("startup.profilePicker", _profilePickerBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("desktop.accessibility.highContrast", _highContrastBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("controller.reducedMotion", _reducedMotionBox.IsChecked == true ? "true" : "false");
        await _store.SetPreferenceAsync("desktop.accessibility.textScale", Math.Round(_textScaleSlider.Value).ToString(CultureInfo.InvariantCulture));
        await LinuxShellIntegration.SetAutostartAsync(_paths, _autostartBox.IsChecked == true);
        _status.Text = "General & accessibility settings saved.";
        SettingsChanged?.Invoke();
    }

    private async Task ResetPreferencesAsync()
    {
        if (!await ConfirmDialog.ShowAsync(this, "Reset preferences", "Reset interface, accessibility, and Linux launcher preferences to defaults? Your games and saves will not be deleted.", "Reset", "Cancel", isDestructive: true))
            return;
        await _store.DeletePreferencesAsync([
            LocalizationService.PreferenceKey, "startup.closeToTray", "desktop.accessibility.highContrast",
            "desktop.accessibility.textScale", "controller.reducedMotion", LinuxGameCompatibility.DefaultProtonPreference,
            LinuxDownloadQueue.MaxDownloadSpeedPreferenceKey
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
            await _downloads.SetMaxDownloadBytesPerSecondAsync(bps);
        else
            await _store.SetPreferenceAsync(LinuxDownloadQueue.MaxDownloadSpeedPreferenceKey, bps.ToString(CultureInfo.InvariantCulture));
        _status.Text = bps == 0 ? "Download speed limit disabled (unlimited)." : $"Download speed limit set to {mbPerSec:0.##} MB/s.";
    }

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
            await new LibraryBackupService(_store).ExportAsync(path);
            _status.Text = $"Backup exported to {path}.";
        }
        catch (Exception ex) { _status.Text = $"Backup failed: {ex.Message}"; }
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

    private async Task MigrateSecretsToKeyringAsync()
    {
        if (_secrets is null) return;
        var ok = await _secrets.IsKeyringAvailableAsync();
        if (!ok)
        {
            _status.Text = "Could not connect to system keyring. Ensure GNOME Keyring or KWallet is unlocked.";
            return;
        }
        var probe = await _secrets.ProtectAsync("launchless-keyring-check"u8.ToArray(), "settings.migration.probe");
        var migrated = await _secrets.TryMigrateToKeyringAsync(probe, "settings.migration.probe");
        _status.Text = !_secrets.LastProtectionUsedLocalFallback || migrated is not null
            ? "Secret Service (org.freedesktop.secrets) verified; new and updated credentials use the system keyring."
            : "System keyring did not accept the test secret. Keeping 0600 AES-256-GCM fallback.";
        await LoadStateAsync();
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
}
