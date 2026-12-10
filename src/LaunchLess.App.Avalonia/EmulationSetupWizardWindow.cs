using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Emulation;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Visually integrated 4-step Avalonia Emulation Setup Wizard:
/// 1) Detect Emulators (native, Flatpak, AppImage, RetroArch .so cores + custom)
/// 2) ROM Folders &amp; Systems (with subfolder toggle)
/// 3) Dry-Run Validation (CoreEmulatorProfileValidator with Pass/Warning/Error badges &amp; command previews)
/// 4) Scan &amp; Summary (save to LibraryStore, run RomScannerService with live progress, report ROM &amp; RA hash counts).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416", Justification = "Linux-only emulator discovery is guarded with OperatingSystem.IsLinux().")]
internal sealed class EmulationSetupWizardWindow : Window
{
    private sealed class SelectableEmulatorCandidate
    {
        public EmulatorProfile Profile { get; set; }
        public string SourceTag { get; }
        public bool IsSelected { get; set; }
        public bool IsExistingInStore => Profile.Id > 0;

        public SelectableEmulatorCandidate(EmulatorProfile profile, string sourceTag, bool isSelected)
        {
            Profile = profile;
            SourceTag = sourceTag;
            IsSelected = isSelected;
        }
    }

    private sealed class PendingRomFolder
    {
        public long ExistingId { get; set; }
        public string FolderPath { get; }
        public string SystemKey { get; }
        public int RaConsoleId { get; }
        public EmulatorProfile? PreferredEmulator { get; set; }
        public bool IncludeSubfolders { get; set; }

        public PendingRomFolder(long existingId, string folderPath, string systemKey, int raConsoleId, EmulatorProfile? preferredEmulator, bool includeSubfolders)
        {
            ExistingId = existingId;
            FolderPath = folderPath;
            SystemKey = systemKey;
            RaConsoleId = raConsoleId;
            PreferredEmulator = preferredEmulator;
            IncludeSubfolders = includeSubfolders;
        }
    }

    private readonly LibraryStore _store;
    private readonly ResolvedAppearancePalette _palette;
    private readonly IBrush _surfaceBrush;
    private readonly IBrush _lineBrush;
    private readonly IBrush _mutedBrush;
    private readonly IBrush _textBrush;
    private readonly IBrush _accentBrush;
    private readonly IBrush _passBrush = new SolidColorBrush(Color.Parse("#4ADE80"));
    private readonly IBrush _warnBrush = new SolidColorBrush(Color.Parse("#FBBF24"));
    private readonly IBrush _errorBrush = new SolidColorBrush(Color.Parse("#F87171"));

    private readonly CancellationTokenSource _cts = new();
    private readonly List<SelectableEmulatorCandidate> _candidates = [];
    private readonly List<PendingRomFolder> _folders = [];
    private readonly List<EmulatorValidationReport> _validationReports = [];

    private readonly Border[] _stepPills = new Border[4];
    private readonly TextBlock _stepTitle = new() { FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stepSubtitle = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl _stepBody = new();
    private readonly TextBlock _statusText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Button _cancelButton;
    private readonly Button _backButton;
    private readonly Button _nextButton;

    private ProgressBar? _scanProgressBar;
    private TextBlock? _scanLiveLog;
    private StackPanel? _scanSummaryPanel;

    private int _stepIndex;
    private bool _busy;
    private bool _closed;
    private bool _scanCompleted;

    public bool LibraryChanged { get; private set; }
    public RomImportReport? FinalReport { get; private set; }
    public int TotalHashedRoms { get; private set; }

    public EmulationSetupWizardWindow(LibraryStore store, ResolvedAppearancePalette? palette = null)
    {
        _store = store;
        _palette = palette ?? AvaloniaAppearanceService.Current;

        Title = "Emulation Setup Wizard";
        Width = 900;
        Height = 680;
        MinWidth = 700;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        _surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush");
        _lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush");
        _mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush");
        _textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush");
        _accentBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush");

        _stepTitle.Foreground = _textBrush;
        _stepSubtitle.Foreground = _mutedBrush;
        _statusText.Foreground = _mutedBrush;

        var stepBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        string[] labels = ["1. Detect Emulators", "2. ROM Folders", "3. Dry-Run Validation", "4. Scan & Summary"];
        for (var i = 0; i < labels.Length; i++)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 5),
                Child = new TextBlock { Text = labels[i], FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = _textBrush }
            };
            _stepPills[i] = pill;
            stepBar.Children.Add(pill);
        }

        var header = new StackPanel { Spacing = 6 };
        header.Children.Add(stepBar);
        header.Children.Add(_stepTitle);
        header.Children.Add(_stepSubtitle);

        var bodyScroll = new ScrollViewer
        {
            Content = _stepBody,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        _cancelButton = new Button { Content = "Cancel", MinWidth = 96, IsCancel = true };
        _cancelButton.Click += (_, _) => { if (!_busy) Close(); };

        _backButton = new Button { Content = "← Back", MinWidth = 104 };
        _backButton.Click += (_, _) =>
        {
            if (_busy || _stepIndex <= 0) return;
            _stepIndex--;
            RenderCurrentStep();
        };

        _nextButton = new Button { Content = "Next →", Classes = { "accent" }, MinWidth = 136, IsDefault = true };
        _nextButton.Click += async (_, _) => await HandleNextOrFinishAsync();

        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        footerButtons.Children.Add(_cancelButton);
        footerButtons.Children.Add(_backButton);
        footerButtons.Children.Add(_nextButton);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        footer.Children.Add(_statusText);
        Grid.SetColumn(footerButtons, 1);
        footer.Children.Add(footerButtons);

        var root = new Grid
        {
            Margin = new Thickness(22),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 14
        };
        root.Children.Add(header);
        Grid.SetRow(bodyScroll, 1);
        root.Children.Add(bodyScroll);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await InitializeAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_busy)
        {
            e.Handled = true;
            if (_stepIndex > 0 && !_scanCompleted)
            {
                _stepIndex--;
                RenderCurrentStep();
            }
            else
            {
                Close();
            }
            return;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_closed || _busy) return;
        switch (action)
        {
            case GamepadNavigationAction.Back:
                if (_stepIndex > 0 && !_scanCompleted)
                {
                    _stepIndex--;
                    RenderCurrentStep();
                }
                else
                {
                    Close();
                }
                break;
            case GamepadNavigationAction.PrevTab:
                if (_stepIndex > 0 && !_scanCompleted)
                {
                    _stepIndex--;
                    RenderCurrentStep();
                }
                break;
            case GamepadNavigationAction.NextTab:
            case GamepadNavigationAction.Play:
                _ = HandleNextOrFinishAsync();
                break;
        }
    }

    private async Task InitializeAsync()
    {
        SetBusy(true, "Loading existing profiles and scanning installed emulators…");
        try
        {
            var existingProfiles = await _store.GetEmulatorProfilesAsync(_cts.Token);
            var existingFolders = await _store.GetRomScanFoldersAsync(_cts.Token);
            if (_closed) return;

            _candidates.Clear();
            foreach (var p in existingProfiles)
                _candidates.Add(new SelectableEmulatorCandidate(p, "Saved", isSelected: p.IsEnabled));

            _folders.Clear();
            foreach (var f in existingFolders)
            {
                var matchedEmu = existingProfiles.FirstOrDefault(p => p.Id == f.EmulatorProfileId);
                _folders.Add(new PendingRomFolder(f.Id, f.FolderPath, f.SystemKey, f.RaConsoleId, matchedEmu, f.IncludeSubfolders));
            }

            await DetectInstalledEmulatorsCoreAsync();
            if (_closed) return;

            RenderCurrentStep();
            SetBusy(false, $"Ready · {_candidates.Count} emulator profile(s) available.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed)
            {
                RenderCurrentStep();
                SetBusy(false, $"Initialization notice: {ex.Message}");
            }
        }
    }

    private async Task DetectInstalledEmulatorsCoreAsync()
    {
        var detected = new List<(EmulatorProfile Profile, string SourceTag)>();

        if (OperatingSystem.IsLinux())
        {
            var discovery = new LinuxEmulatorDiscovery(XdgPlatformPaths.Resolve(), new LinuxGameLauncher());
            var found = await discovery.FindAsync(_cts.Token);
            foreach (var opt in found)
            {
                var source = opt.Profile.Name.Contains("(Flatpak)", StringComparison.OrdinalIgnoreCase) ? "Flatpak"
                    : opt.Profile.Name.Contains("(AppImage)", StringComparison.OrdinalIgnoreCase) ? "AppImage"
                    : "Native";
                detected.Add((opt.Profile, source));

                if (string.Equals(opt.Profile.PresetKey, "retroarch", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var coreProfile in DiscoverLinuxRetroArchCoreProfiles(opt.Profile))
                        detected.Add((coreProfile, "RetroArch Core"));
                }
            }
        }

        foreach (var (profile, sourceTag) in detected)
        {
            if (!CandidateExists(profile))
                _candidates.Add(new SelectableEmulatorCandidate(profile, sourceTag, isSelected: true));
        }
    }

    private static IReadOnlyList<EmulatorProfile> DiscoverLinuxRetroArchCoreProfiles(EmulatorProfile retroArchProfile)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] coreDirs =
        [
            "/usr/lib/libretro",
            "/usr/lib64/libretro",
            "/usr/lib/x86_64-linux-gnu/libretro",
            "/usr/lib/aarch64-linux-gnu/libretro",
            Path.Combine(home, ".config", "retroarch", "cores"),
            Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "cores")
        ];

        var coreFiles = new List<string>();
        foreach (var dir in coreDirs.Where(Directory.Exists))
        {
            try
            {
                coreFiles.AddRange(Directory.EnumerateFiles(dir, "*_libretro.so", SearchOption.TopDirectoryOnly));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var results = new List<EmulatorProfile>();
        var seenSystems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var corePath in coreFiles.Distinct(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(corePath);
            var prefix = fileName.Replace("_libretro.so", "", StringComparison.OrdinalIgnoreCase);
            var matchingSystem = EmulationSystemCatalog.All.FirstOrDefault(sys =>
                sys.RetroArchCorePrefixes.Any(p => prefix.Equals(p, StringComparison.OrdinalIgnoreCase)
                    || prefix.StartsWith(p, StringComparison.OrdinalIgnoreCase)));
            if (matchingSystem is null || !seenSystems.Add(matchingSystem.Key)) continue;

            var isFlatpak = Path.GetFileName(retroArchProfile.ExecutablePath).Contains("flatpak", StringComparison.OrdinalIgnoreCase);
            var args = isFlatpak
                ? retroArchProfile.ArgumentsTemplate.Replace("org.libretro.RetroArch ", $"org.libretro.RetroArch -L \"{{core}}\" ", StringComparison.Ordinal)
                : "-L \"{core}\" \"{rom}\"";

            results.Add(new EmulatorProfile(
                0,
                $"RetroArch · {matchingSystem.ShortName} ({prefix})",
                "retroarch",
                retroArchProfile.ExecutablePath,
                args,
                retroArchProfile.WorkingDirectory,
                corePath,
                matchingSystem.Key,
                IsAutoDetected: true,
                IsEnabled: true,
                DateTimeOffset.UtcNow));
        }

        return results;
    }

    private bool CandidateExists(EmulatorProfile candidate) =>
        _candidates.Any(existing =>
            string.Equals(existing.Profile.ExecutablePath, candidate.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Profile.RetroArchCorePath, candidate.RetroArchCorePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Profile.SystemKey, candidate.SystemKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Profile.ArgumentsTemplate, candidate.ArgumentsTemplate, StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<EmulatorProfile> SelectedProfiles =>
        _candidates.Where(c => c.IsSelected).Select(c => c.Profile).ToArray();

    private void RenderCurrentStep()
    {
        for (var i = 0; i < _stepPills.Length; i++)
        {
            _stepPills[i].Background = i == _stepIndex ? _accentBrush : _surfaceBrush;
            _stepPills[i].BorderBrush = i <= _stepIndex ? _accentBrush : _lineBrush;
        }

        _backButton.IsVisible = _stepIndex is 1 or 2;
        _cancelButton.IsVisible = !_scanCompleted;
        _nextButton.Content = _stepIndex switch
        {
            0 => "Next: ROM Folders →",
            1 => "Next: Dry-Run Check →",
            2 => "Save & Scan ROMs →",
            _ => "Finish"
        };

        switch (_stepIndex)
        {
            case 0:
                _stepTitle.Text = "Step 1 · Detect Emulators";
                _stepSubtitle.Text = "Select installed emulators (native, Flatpak, AppImage, or RetroArch cores) to import into LaunchLess, or browse for a custom binary.";
                _stepBody.Content = BuildStep1Emulators();
                break;
            case 1:
                _stepTitle.Text = "Step 2 · ROM Folders & Systems";
                _stepSubtitle.Text = "Add one or more local ROM directories, map each folder to its console system, and choose whether to scan subfolders.";
                _stepBody.Content = BuildStep2RomFolders();
                break;
            case 2:
                _stepTitle.Text = "Step 3 · Dry-Run Validation";
                _stepSubtitle.Text = "Review executable/Flatpak presence, RetroArch cores, BIOS readiness, ROM folder readability, and exact dry-run command lines before importing.";
                _stepBody.Content = BuildStep3Validation();
                break;
            default:
                _stepTitle.Text = "Step 4 · Scan & Summary";
                _stepSubtitle.Text = "Saving emulator profiles and ROM folders, scanning ROM files, and computing RetroAchievements hashes.";
                _stepBody.Content = BuildStep4ScanSummary();
                break;
        }

        UpdateButtonStates();
    }

    private void UpdateButtonStates()
    {
        _backButton.IsEnabled = !_busy && _stepIndex is 1 or 2;
        _cancelButton.IsEnabled = !_busy;
        _nextButton.IsEnabled = !_busy && (_stepIndex != 3 || _scanCompleted);
    }

    private Control BuildStep1Emulators()
    {
        var panel = new StackPanel { Spacing = 10 };

        var toolbar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var rescanBtn = new Button { Content = "Re-scan installed emulators" };
        rescanBtn.Click += async (_, _) =>
        {
            if (_busy || _closed) return;
            SetBusy(true, "Scanning Linux emulators (native, Flatpak, AppImage, RetroArch cores)…");
            try
            {
                await DetectInstalledEmulatorsCoreAsync();
                if (!_closed)
                {
                    RenderCurrentStep();
                    SetBusy(false, $"Scan complete · {_candidates.Count} profile(s) listed.");
                }
            }
            catch (Exception ex) { if (!_closed) SetBusy(false, ex.Message); }
        };

        var addCustomBtn = new Button { Content = "Add custom executable…" };
        addCustomBtn.Click += async (_, _) => await AddCustomExecutableAsync();

        var selectAllBtn = new Button { Content = "Select all" };
        selectAllBtn.Click += (_, _) =>
        {
            foreach (var c in _candidates) c.IsSelected = true;
            RenderCurrentStep();
        };

        var selectNoneBtn = new Button { Content = "Select none" };
        selectNoneBtn.Click += (_, _) =>
        {
            foreach (var c in _candidates) c.IsSelected = false;
            RenderCurrentStep();
        };

        toolbar.Children.Add(rescanBtn);
        toolbar.Children.Add(addCustomBtn);
        toolbar.Children.Add(selectAllBtn);
        toolbar.Children.Add(selectNoneBtn);
        panel.Children.Add(toolbar);

        if (_candidates.Count == 0)
        {
            panel.Children.Add(CreateCard(new TextBlock
            {
                Text = "No local emulators were detected automatically. Use 'Add custom executable…' to select an emulator binary or AppImage, or continue to configure folders.",
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap
            }));
            return panel;
        }

        foreach (var candidate in _candidates)
        {
            var captured = candidate;
            var sysName = EmulationSystemCatalog.FindByKey(captured.Profile.SystemKey)?.DisplayName
                ?? (string.IsNullOrWhiteSpace(captured.Profile.SystemKey) ? "Multi-system" : captured.Profile.SystemKey);

            var check = new CheckBox
            {
                IsChecked = captured.IsSelected,
                VerticalAlignment = VerticalAlignment.Center
            };
            check.IsCheckedChanged += (_, _) => captured.IsSelected = check.IsChecked == true;

            var details = new StackPanel { Spacing = 2 };
            details.Children.Add(new TextBlock
            {
                Text = $"{captured.Profile.Name} · {sysName} · [{captured.SourceTag}]",
                FontWeight = FontWeight.SemiBold,
                Foreground = _textBrush,
                TextWrapping = TextWrapping.Wrap
            });
            var pathSummary = string.IsNullOrWhiteSpace(captured.Profile.RetroArchCorePath)
                ? captured.Profile.ExecutablePath
                : $"{captured.Profile.ExecutablePath} · Core: {Path.GetFileName(captured.Profile.RetroArchCorePath)}";
            details.Children.Add(new TextBlock
            {
                Text = pathSummary,
                FontSize = 11,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap
            });

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            row.Children.Add(check);
            Grid.SetColumn(details, 1);
            row.Children.Add(details);
            panel.Children.Add(CreateCard(row));
        }

        return panel;
    }

    private async Task AddCustomExecutableAsync()
    {
        if (_busy || _closed) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select emulator executable or AppImage",
            AllowMultiple = false
        });
        var exe = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(exe) || _closed) return;

        var preset = EmulatorPresetCatalog.MatchPresetByExecutable(exe);
        var profile = new EmulatorProfile(
            0,
            preset?.DisplayName ?? Path.GetFileNameWithoutExtension(exe),
            preset?.PresetKey ?? "custom",
            exe,
            preset?.DefaultArgumentsTemplate ?? "\"{rom}\"",
            Path.GetDirectoryName(exe) ?? "",
            "",
            preset?.DefaultSystemKey ?? "",
            IsAutoDetected: false,
            IsEnabled: true,
            DateTimeOffset.UtcNow);

        if (!CandidateExists(profile))
            _candidates.Add(new SelectableEmulatorCandidate(profile, "Custom", isSelected: true));

        RenderCurrentStep();
        _statusText.Text = $"Added custom emulator '{profile.Name}'.";
    }

    private Control BuildStep2RomFolders()
    {
        var panel = new StackPanel { Spacing = 10 };

        var systemCombo = new ComboBox
        {
            Width = 220,
            ItemsSource = EmulationSystemCatalog.All.Select(s => $"{s.DisplayName} ({s.Key})").ToArray(),
            SelectedIndex = 0
        };

        var activeProfiles = SelectedProfiles;
        var emuLabels = new List<string> { "(Auto-match best emulator)" };
        emuLabels.AddRange(activeProfiles.Select(p => p.Name));
        var emuCombo = new ComboBox
        {
            Width = 240,
            ItemsSource = emuLabels,
            SelectedIndex = 0
        };

        var subfoldersCheck = new CheckBox { Content = "Include subfolders", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };

        var addFolderBtn = new Button { Content = "Add ROM Folder…", Classes = { "accent" } };
        addFolderBtn.Click += async (_, _) =>
        {
            if (_busy || _closed || systemCombo.SelectedIndex < 0) return;
            var sys = EmulationSystemCatalog.All[systemCombo.SelectedIndex];
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = $"Select ROM folder for {sys.DisplayName}",
                AllowMultiple = false
            });
            var dir = picked.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(dir) || _closed) return;

            var chosenEmu = emuCombo.SelectedIndex > 0 && emuCombo.SelectedIndex - 1 < activeProfiles.Count
                ? activeProfiles[emuCombo.SelectedIndex - 1]
                : EmulatorPresetCatalog.FindBestEmulatorForSystem(activeProfiles, sys.Key);

            var existingIdx = _folders.FindIndex(f =>
                string.Equals(f.FolderPath, dir, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.SystemKey, sys.Key, StringComparison.OrdinalIgnoreCase));

            var item = new PendingRomFolder(
                existingIdx >= 0 ? _folders[existingIdx].ExistingId : 0,
                dir,
                sys.Key,
                sys.RaConsoleId,
                chosenEmu,
                subfoldersCheck.IsChecked == true);

            if (existingIdx >= 0) _folders[existingIdx] = item;
            else _folders.Add(item);

            RenderCurrentStep();
            _statusText.Text = $"Added ROM folder for {sys.DisplayName}: {dir}";
        };

        var controlsBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        controlsBar.Children.Add(systemCombo);
        controlsBar.Children.Add(emuCombo);
        controlsBar.Children.Add(subfoldersCheck);
        controlsBar.Children.Add(addFolderBtn);
        panel.Children.Add(CreateCard(controlsBar));

        if (_folders.Count == 0)
        {
            panel.Children.Add(CreateCard(new TextBlock
            {
                Text = "No ROM folders configured yet. Pick a console system above and click 'Add ROM Folder…'.",
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap
            }));
            return panel;
        }

        foreach (var folder in _folders)
        {
            var captured = folder;
            var sys = EmulationSystemCatalog.FindByKey(captured.SystemKey);
            var matchedEmu = captured.PreferredEmulator
                ?? EmulatorPresetCatalog.FindBestEmulatorForSystem(activeProfiles, captured.SystemKey);

            var info = new StackPanel { Spacing = 3 };
            info.Children.Add(new TextBlock
            {
                Text = $"{sys?.DisplayName ?? captured.SystemKey} · {(matchedEmu?.Name ?? "No emulator assigned")}",
                FontWeight = FontWeight.SemiBold,
                Foreground = _textBrush,
                TextWrapping = TextWrapping.Wrap
            });
            info.Children.Add(new TextBlock
            {
                Text = $"{captured.FolderPath} · Subfolders: {(captured.IncludeSubfolders ? "Yes" : "No")}",
                FontSize = 12,
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap
            });

            var removeBtn = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
            removeBtn.Click += async (_, _) =>
            {
                if (_busy || _closed) return;
                if (captured.ExistingId > 0)
                    await _store.DeleteRomScanFolderAsync(captured.ExistingId, _cts.Token);
                _folders.Remove(captured);
                RenderCurrentStep();
            };

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
            row.Children.Add(info);
            Grid.SetColumn(removeBtn, 1);
            row.Children.Add(removeBtn);
            panel.Children.Add(CreateCard(row));
        }

        return panel;
    }

    private void RunDryRunValidation()
    {
        _validationReports.Clear();
        var activeProfiles = SelectedProfiles;
        var coveredProfiles = new HashSet<EmulatorProfile>();

        foreach (var folder in _folders)
        {
            var emu = folder.PreferredEmulator
                ?? EmulatorPresetCatalog.FindBestEmulatorForSystem(activeProfiles, folder.SystemKey)
                ?? activeProfiles.FirstOrDefault();
            if (emu is null) continue;
            coveredProfiles.Add(emu);
            var scanFolder = new RomScanFolder(folder.ExistingId, folder.FolderPath, folder.SystemKey, folder.RaConsoleId, emu.Id, folder.IncludeSubfolders, "", true, null);
            _validationReports.Add(CoreEmulatorProfileValidator.Validate(emu, scanFolder));
        }

        foreach (var profile in activeProfiles)
        {
            if (coveredProfiles.Contains(profile)) continue;
            _validationReports.Add(CoreEmulatorProfileValidator.Validate(profile));
        }
    }

    private Control BuildStep3Validation()
    {
        var panel = new StackPanel { Spacing = 10 };

        var topBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var rerunBtn = new Button { Content = "Re-run dry-run validation" };
        rerunBtn.Click += (_, _) =>
        {
            RunDryRunValidation();
            RenderCurrentStep();
        };
        topBar.Children.Add(rerunBtn);

        var totalPass = _validationReports.Sum(r => r.PassCount);
        var totalWarn = _validationReports.Sum(r => r.WarningCount);
        var totalErr = _validationReports.Sum(r => r.ErrorCount);
        topBar.Children.Add(new TextBlock
        {
            Text = $"Summary: {totalPass} pass · {totalWarn} warning(s) · {totalErr} error(s)",
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.SemiBold,
            Foreground = totalErr > 0 ? _errorBrush : totalWarn > 0 ? _warnBrush : _passBrush
        });
        panel.Children.Add(topBar);

        if (_validationReports.Count == 0)
        {
            panel.Children.Add(CreateCard(new TextBlock
            {
                Text = "No emulator profiles or ROM folders selected to validate. Go back to Step 1 or Step 2 to select profiles and folders.",
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap
            }));
            return panel;
        }

        foreach (var report in _validationReports)
        {
            var cardStack = new StackPanel { Spacing = 6 };

            var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            var targetLabel = string.IsNullOrWhiteSpace(report.RomFolderPath)
                ? report.Profile.Name
                : $"{report.Profile.Name}  →  {report.RomFolderPath}";
            headerRow.Children.Add(new TextBlock
            {
                Text = targetLabel,
                FontWeight = FontWeight.SemiBold,
                Foreground = _textBrush,
                TextWrapping = TextWrapping.Wrap
            });

            var badgeColor = report.ErrorCount > 0 ? _errorBrush : report.WarningCount > 0 ? _warnBrush : _passBrush;
            var badge = new Border
            {
                BorderBrush = badgeColor,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2),
                Child = new TextBlock
                {
                    Text = report.StatusBadge,
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = badgeColor
                }
            };
            Grid.SetColumn(badge, 1);
            headerRow.Children.Add(badge);
            cardStack.Children.Add(headerRow);

            foreach (var check in report.Checks)
            {
                var (tag, brush) = check.Severity switch
                {
                    EmulatorValidationSeverity.Pass => ("PASS", _passBrush),
                    EmulatorValidationSeverity.Warning => ("WARN", _warnBrush),
                    _ => ("ERROR", _errorBrush)
                };
                cardStack.Children.Add(new TextBlock
                {
                    Text = $"[{tag}] {check.Title}: {check.Message}",
                    FontSize = 12,
                    Foreground = brush,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            cardStack.Children.Add(new TextBlock
            {
                Text = "Dry-run command preview:",
                FontSize = 11,
                Foreground = _mutedBrush,
                Margin = new Thickness(0, 4, 0, 0)
            });
            cardStack.Children.Add(new TextBox
            {
                Text = report.DryRunCommandPreview,
                IsReadOnly = true,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap
            });

            panel.Children.Add(CreateCard(cardStack));
        }

        return panel;
    }

    private Control BuildStep4ScanSummary()
    {
        var panel = new StackPanel { Spacing = 12 };

        _scanProgressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = !_scanCompleted,
            Value = _scanCompleted ? 100 : 0,
            Height = 8
        };
        _scanLiveLog = new TextBlock
        {
            Text = _scanCompleted ? "Scan and import completed." : "Preparing to save profiles and scan ROM folders…",
            Foreground = _mutedBrush,
            TextWrapping = TextWrapping.Wrap
        };
        _scanSummaryPanel = new StackPanel { Spacing = 8 };

        panel.Children.Add(CreateCard(new StackPanel
        {
            Spacing = 8,
            Children = { _scanProgressBar, _scanLiveLog }
        }));
        panel.Children.Add(_scanSummaryPanel);

        if (_scanCompleted)
            PopulateFinalSummaryCard();

        return panel;
    }

    private async Task HandleNextOrFinishAsync()
    {
        if (_busy || _closed) return;

        if (_stepIndex == 0)
        {
            _stepIndex = 1;
            RenderCurrentStep();
            return;
        }

        if (_stepIndex == 1)
        {
            SetBusy(true, "Running dry-run validation…");
            try
            {
                await Task.Run(RunDryRunValidation, _cts.Token);
                if (_closed) return;
                _stepIndex = 2;
                RenderCurrentStep();
                SetBusy(false, $"Validated {_validationReports.Count} configuration(s).");
            }
            catch (Exception ex) { if (!_closed) SetBusy(false, ex.Message); }
            return;
        }

        if (_stepIndex == 2)
        {
            _stepIndex = 3;
            _scanCompleted = false;
            RenderCurrentStep();
            await ExecuteSaveAndScanAsync();
            return;
        }

        Close(LibraryChanged);
    }

    private async Task ExecuteSaveAndScanAsync()
    {
        SetBusy(true, "Saving profiles and scanning ROM folders…");
        try
        {
            var ct = _cts.Token;
            var savedProfiles = new Dictionary<EmulatorProfile, EmulatorProfile>();
            var savedProfileCount = 0;

            foreach (var candidate in _candidates.Where(c => c.IsSelected))
            {
                var saved = await _store.SaveEmulatorProfileAsync(candidate.Profile, ct);
                savedProfiles[candidate.Profile] = saved;
                candidate.Profile = saved;
                savedProfileCount++;
            }

            if (savedProfileCount > 0) LibraryChanged = true;

            var savedFolders = new List<(RomScanFolder Folder, EmulatorProfile? Emulator)>();
            var allSavedProfiles = savedProfiles.Values.ToArray();

            foreach (var pending in _folders)
            {
                EmulatorProfile? resolvedEmu = null;
                if (pending.PreferredEmulator is not null && savedProfiles.TryGetValue(pending.PreferredEmulator, out var mapped))
                    resolvedEmu = mapped;
                resolvedEmu ??= EmulatorPresetCatalog.FindBestEmulatorForSystem(allSavedProfiles, pending.SystemKey);

                var folderToSave = new RomScanFolder(
                    pending.ExistingId,
                    pending.FolderPath,
                    pending.SystemKey,
                    pending.RaConsoleId,
                    resolvedEmu?.Id,
                    pending.IncludeSubfolders,
                    "",
                    true,
                    null);
                var savedFolder = await _store.SaveRomScanFolderAsync(folderToSave, ct);
                pending.ExistingId = savedFolder.Id;
                savedFolders.Add((savedFolder, resolvedEmu));
            }

            if (savedFolders.Count > 0) LibraryChanged = true;

            var scanner = new RomScannerService(_store, new RomHashCalculator());
            int added = 0, updated = 0, relocated = 0, missing = 0, retired = 0, raLinked = 0, total = 0, unchanged = 0, hashedCount = 0;

            var progress = new Progress<string>(msg =>
            {
                if (_closed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_scanLiveLog is not null) _scanLiveLog.Text = msg;
                    _statusText.Text = msg;
                });
            });

            for (var i = 0; i < savedFolders.Count; i++)
            {
                var (folder, emu) = savedFolders[i];
                if (emu is null || !Directory.Exists(folder.FolderPath)) continue;

                var preview = await Task.Run(() => scanner.ScanFolderAsync(folder, emu, refreshRaIndex: false, progress, ct), ct);
                if (_closed) return;

                hashedCount += preview.Candidates.Count(c => !c.IsRetired && c.RomHashState == RomHashStates.Hashed);

                var report = await Task.Run(() => _store.ImportScannedRomsAsync(folder, emu, preview.Candidates, markMissingInFolder: true, ct), ct);
                if (_closed) return;

                added += report.Added;
                updated += report.Updated;
                relocated += report.Relocated;
                missing += report.MarkedMissing;
                retired += report.SkippedRetired;
                raLinked += report.RaLinked;
                total += report.TotalProcessed;
                unchanged += report.Unchanged;

                var pct = (int)Math.Round(((i + 1.0) / Math.Max(1, savedFolders.Count)) * 100.0);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_scanProgressBar is not null)
                    {
                        _scanProgressBar.IsIndeterminate = false;
                        _scanProgressBar.Value = pct;
                    }
                });
            }

            FinalReport = new RomImportReport(added, updated, relocated, missing, retired, raLinked, total, unchanged);
            TotalHashedRoms = hashedCount;
            if (added > 0 || updated > 0 || relocated > 0 || missing > 0) LibraryChanged = true;

            _scanCompleted = true;
            if (_scanProgressBar is not null)
            {
                _scanProgressBar.IsIndeterminate = false;
                _scanProgressBar.Value = 100;
            }
            if (_scanLiveLog is not null)
                _scanLiveLog.Text = "Emulation setup complete.";

            PopulateFinalSummaryCard();
            SetBusy(false, $"Imported {added} new ROM(s) · {hashedCount} RetroAchievements hash(es) computed.");
            RenderCurrentStep();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _scanCompleted = true;
                if (_scanProgressBar is not null) _scanProgressBar.IsIndeterminate = false;
                if (_scanLiveLog is not null) _scanLiveLog.Text = $"Scan error: {ex.Message}";
                SetBusy(false, ex.Message);
            }
        }
    }

    private void PopulateFinalSummaryCard()
    {
        if (_scanSummaryPanel is null) return;
        _scanSummaryPanel.Children.Clear();

        var report = FinalReport ?? new RomImportReport(0, 0, 0, 0, 0, 0, 0, 0);
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = "Import Summary",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = _textBrush
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"• Emulator profiles saved: {_candidates.Count(c => c.IsSelected)}",
            Foreground = _textBrush
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"• ROM folders configured: {_folders.Count}",
            Foreground = _textBrush
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"• ROMs imported: {report.Added} added · {report.Updated} updated · {report.Relocated} relocated · {report.Unchanged} unchanged",
            Foreground = _passBrush,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"• RetroAchievements hashes computed: {TotalHashedRoms} · Auto-linked to RA: {report.RaLinked}",
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap
        });

        _scanSummaryPanel.Children.Add(CreateCard(stack));
    }

    private Border CreateCard(Control child) => new()
    {
        Background = _surfaceBrush,
        BorderBrush = _lineBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 10),
        Child = child
    };

    private void SetBusy(bool busy, string message)
    {
        _busy = busy;
        _stepBody.IsEnabled = !busy || _stepIndex == 3;
        _statusText.Text = message;
        UpdateButtonStates();
    }
}
