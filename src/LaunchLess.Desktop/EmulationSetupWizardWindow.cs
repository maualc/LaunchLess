using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LaunchLess.Desktop;

/// <summary>
/// 3-step guided local emulation setup wizard:
/// 1) Systems + auto-detect &amp; validate local emulators/cores (with dry-run preview)
/// 2) Pick ROM folders + background scan preview (New, Moved, Duplicate, Unchanged, Skipped with reasons)
/// 3) Confirm &amp; atomic import preserving manual RetroAchievements links.
/// Contains zero online emulator/ROM download catalogs.
/// </summary>
public sealed class EmulationSetupWizardWindow : Window
{
    private readonly LibraryStore _store;
    private readonly EmulatorDetectorService _detector;
    private readonly RomScannerService _scanner;
    private readonly CancellationTokenSource _cts = new();

    private readonly List<EmulatorProfile> _profiles = [];
    private readonly List<RomScanFolder> _folders = [];
    private readonly List<RomScanPreview> _previews = [];
    private int _stepIndex;

    private readonly TextBlock _stepTitle = new() { FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stepSubtitle = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14) };
    private readonly ContentControl _stepBody = new();
    private readonly TextBlock _statusText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _backButton;
    private readonly Button _nextButton;
    private bool _busy;

    public bool LibraryChanged { get; private set; }
    public RomImportReport? FinalReport { get; private set; }

    public EmulationSetupWizardWindow(
        Window? owner,
        LibraryStore store,
        EmulatorDetectorService detector,
        RomScannerService scanner)
    {
        if (owner is { IsLoaded: true }) Owner = owner;
        _store = store;
        _detector = detector;
        _scanner = scanner;

        Title = LocalizationService.TranslateKey("EmulationWizardTitle");
        Width = 840;
        Height = 660;
        MinWidth = 660;
        MinHeight = 520;
        WindowStartupLocation = owner is { IsLoaded: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResize;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        _stepSubtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(_statusText, AutomationLiveSetting.Polite);

        _backButton = new Button
        {
            Content = LocalizationService.TranslateKey("EmulationWizardBack"),
            MinWidth = 110,
            MinHeight = 40,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _backButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _backButton.Click += (_, _) => { if (!_busy && _stepIndex > 0) { _stepIndex--; RenderCurrentStep(); } };

        _nextButton = new Button
        {
            Content = LocalizationService.TranslateKey("EmulationWizardNext"),
            MinWidth = 140,
            MinHeight = 40,
            IsDefault = true
        };
        _nextButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _nextButton.Click += async (_, _) => await HandleNextOrFinishAsync();

        var cancelBtn = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            MinWidth = 100,
            MinHeight = 40,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        cancelBtn.SetResourceReference(StyleProperty, "SecondaryButton");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel();
        header.Children.Add(_stepTitle);
        header.Children.Add(_stepSubtitle);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var scroll = new ScrollViewer
        {
            Content = _stepBody,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        rightButtons.Children.Add(cancelBtn);
        rightButtons.Children.Add(_backButton);
        rightButtons.Children.Add(_nextButton);
        DockPanel.SetDock(rightButtons, Dock.Right);
        footer.Children.Add(rightButtons);
        footer.Children.Add(_statusText);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        if (owner is not null) DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);

        Loaded += async (_, _) => await InitializeWizardDataAsync();
        Closed += (_, _) =>
        {
            _isClosed = true;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _busy) return;
            e.Handled = true;
            Close();
        };
    }

    private bool _isClosed;
    public IReadOnlyList<long> ScannedFolderIds { get; private set; } = Array.Empty<long>();

    private async Task InitializeWizardDataAsync()
    {
        SetBusy(true, LocalizationService.TranslateKey("EmulationWizardLoading"));
        try
        {
            var ct = _cts.Token;
            var existingProfiles = await _store.GetEmulatorProfilesAsync(ct);
            var existingFolders = await _store.GetRomScanFoldersAsync(ct);
            if (_isClosed) return;
            _profiles.Clear();
            _profiles.AddRange(existingProfiles);
            _folders.Clear();
            _folders.AddRange(existingFolders);
            RenderCurrentStep();
            SetBusy(false, "");
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
        catch (Exception ex)
        {
            if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message));
        }
    }

    private void RenderCurrentStep()
    {
        _backButton.Visibility = _stepIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
        _nextButton.Content = _stepIndex switch
        {
            0 => LocalizationService.TranslateKey("EmulationWizardNext"),
            1 => LocalizationService.TranslateKey("EmulationWizardScanAndReview"),
            _ => LocalizationService.TranslateKey("EmulationWizardImportNow")
        };

        switch (_stepIndex)
        {
            case 0:
                _stepTitle.Text = LocalizationService.TranslateKey("EmulationWizardStep1Title");
                _stepSubtitle.Text = LocalizationService.TranslateKey("EmulationWizardStep1Subtitle");
                _stepBody.Content = BuildStep1Emulators();
                break;
            case 1:
                _stepTitle.Text = LocalizationService.TranslateKey("EmulationWizardStep2Title");
                _stepSubtitle.Text = LocalizationService.TranslateKey("EmulationWizardStep2Subtitle");
                _stepBody.Content = BuildStep2Folders();
                break;
            default:
                _stepTitle.Text = LocalizationService.TranslateKey("EmulationWizardStep3Title");
                _stepSubtitle.Text = LocalizationService.TranslateKey("EmulationWizardStep3Subtitle");
                _stepBody.Content = BuildStep3Preview();
                break;
        }
        _nextButton.IsEnabled = !_busy && (_stepIndex != 2 || _previews.Count > 0);
    }

    private UIElement BuildStep1Emulators()
    {
        var panel = new StackPanel();
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };

        var detectBtn = new Button { Content = LocalizationService.TranslateKey("EmulationWizardAutoDetect"), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 6) };
        detectBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        detectBtn.Click += async (_, _) => await AutoDetectEmulatorsAsync();

        var addExeBtn = new Button { Content = LocalizationService.TranslateKey("EmulationWizardAddEmulatorExe"), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 0, 6) };
        addExeBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        addExeBtn.Click += async (_, _) => await AddCustomEmulatorAsync();

        toolbar.Children.Add(detectBtn);
        toolbar.Children.Add(addExeBtn);
        panel.Children.Add(toolbar);

        if (_profiles.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = LocalizationService.TranslateKey("EmulationWizardNoEmulatorsYet"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 8)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(empty);
            return panel;
        }

        foreach (var profile in _profiles)
        {
            var report = EmulatorProfileValidator.Validate(profile);
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            var stack = new StackPanel();
            var sysName = EmulationSystemCatalog.FindByKey(profile.SystemKey)?.DisplayName
                ?? (string.IsNullOrWhiteSpace(profile.SystemKey) ? LocalizationService.TranslateKey("DesktopEmulationMultiSystem") : profile.SystemKey);
            var badge = report.IsReady
                ? LocalizationService.TranslateKey("EmulationValidationReady")
                : LocalizationService.TranslateKey("EmulationValidationNeedsFix");
            stack.Children.Add(new TextBlock
            {
                Text = $"{profile.Name} · {sysName} · {badge}",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            var previewText = new TextBlock
            {
                Text = LocalizationService.FormatKey("EmulationWizardDryRunLabel", report.DryRunCommandPreview),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            previewText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            stack.Children.Add(previewText);

            foreach (var issue in report.Issues)
            {
                var issueLine = new TextBlock
                {
                    Text = "• " + issue.Message,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                };
                issueLine.SetResourceReference(TextBlock.ForegroundProperty,
                    issue.Severity == EmulatorValidationSeverity.Error ? "ErrorBrush" : "AccentBrush");
                stack.Children.Add(issueLine);
            }

            card.Child = stack;
            panel.Children.Add(card);
        }

        return panel;
    }

    private UIElement BuildStep2Folders()
    {
        var panel = new StackPanel();
        var addRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var systemSelector = new ComboBox
        {
            ItemsSource = EmulationSystemCatalog.All,
            DisplayMemberPath = nameof(EmulationSystemDefinition.DisplayName),
            SelectedIndex = 0,
            MinHeight = 38
        };
        var pickFolderBtn = new Button
        {
            Content = LocalizationService.TranslateKey("EmulationWizardAddRomFolder"),
            Padding = new Thickness(12, 7, 12, 7),
            MinHeight = 38
        };
        pickFolderBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        pickFolderBtn.Click += async (_, _) =>
        {
            if (_busy || _isClosed) return;
            if (systemSelector.SelectedItem is not EmulationSystemDefinition sys) return;
            var picker = new OpenFolderDialog { Title = LocalizationService.FormatKey("EmulationWizardPickFolderFor", sys.DisplayName) };
            if (picker.ShowDialog(this) != true || string.IsNullOrWhiteSpace(picker.FolderName) || _isClosed) return;
            SetBusy(true, "");
            try
            {
                var ct = _cts.Token;
                var bestEmu = EmulatorDetectorService.FindBestEmulatorForSystem(_profiles, sys.Key);
                var saved = await _store.SaveRomScanFolderAsync(
                    new RomScanFolder(0, picker.FolderName, sys.Key, sys.RaConsoleId, bestEmu?.Id, true, "", true, null), ct);
                if (_isClosed) return;
                if (_folders.All(f => f.Id != saved.Id)) _folders.Add(saved);
                else _folders[_folders.FindIndex(f => f.Id == saved.Id)] = saved;
                RenderCurrentStep();
                SetBusy(false, "");
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
            catch (Exception ex) { if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message)); }
        };

        Grid.SetColumn(systemSelector, 0);
        Grid.SetColumn(pickFolderBtn, 2);
        addRow.Children.Add(systemSelector);
        addRow.Children.Add(pickFolderBtn);
        panel.Children.Add(addRow);

        if (_folders.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = LocalizationService.TranslateKey("EmulationWizardNoFoldersYet"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 8)
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(empty);
            return panel;
        }

        foreach (var folder in _folders)
        {
            var captured = folder;
            var sys = EmulationSystemCatalog.FindByKey(captured.SystemKey);
            var emu = EmulatorDetectorService.FindBestEmulatorForSystem(_profiles, captured.SystemKey, captured.EmulatorProfileId);
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = $"{sys?.DisplayName ?? captured.SystemKey} · {(emu?.Name ?? LocalizationService.TranslateKey("EmulationWizardMissingEmulator"))}",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            var pathLine = new TextBlock { Text = captured.FolderPath, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            pathLine.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            info.Children.Add(pathLine);
            grid.Children.Add(info);

            var removeBtn = new Button { Content = LocalizationService.Translate("Eliminar"), Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center };
            removeBtn.SetResourceReference(StyleProperty, "SecondaryButton");
            removeBtn.Click += async (_, _) =>
            {
                if (_busy || _isClosed) return;
                SetBusy(true, "");
                try
                {
                    var ct = _cts.Token;
                    await _store.DeleteRomScanFolderAsync(captured.Id, ct);
                    if (_isClosed) return;
                    _folders.RemoveAll(f => f.Id == captured.Id);
                    RenderCurrentStep();
                    SetBusy(false, "");
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
                catch (Exception ex) { if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message)); }
            };
            Grid.SetColumn(removeBtn, 1);
            grid.Children.Add(removeBtn);

            card.Child = grid;
            panel.Children.Add(card);
        }

        return panel;
    }

    private UIElement BuildStep3Preview()
    {
        var panel = new StackPanel();
        if (_previews.Count == 0)
        {
            var empty = new TextBlock { Text = LocalizationService.TranslateKey("EmulationWizardNothingToImport"), TextWrapping = TextWrapping.Wrap };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(empty);
            return panel;
        }

        foreach (var preview in _previews)
        {
            var sys = EmulationSystemCatalog.FindByKey(preview.Folder.SystemKey)?.DisplayName ?? preview.Folder.SystemKey;
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 10)
            };
            card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = $"{sys} · {preview.Folder.FolderPath}",
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            stack.Children.Add(new TextBlock
            {
                Text = LocalizationService.FormatKey("EmulationWizardPreviewCounts",
                    preview.NewCount, preview.MovedCount, preview.DuplicateCount, preview.UnchangedCount, preview.SkippedFileDetails.Count),
                Margin = new Thickness(0, 4, 0, 4),
                TextWrapping = TextWrapping.Wrap
            });

            if (preview.SkippedFileDetails.Count > 0)
            {
                var skippedPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
                foreach (var skipped in preview.SkippedFileDetails.Take(25))
                {
                    var line = new TextBlock
                    {
                        Text = $"• {Path.GetFileName(skipped.FilePath)} — {skipped.ReasonText}",
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap
                    };
                    line.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    skippedPanel.Children.Add(line);
                }
                stack.Children.Add(new Expander
                {
                    Header = LocalizationService.FormatKey("EmulationWizardSkippedHeader", preview.SkippedFileDetails.Count),
                    Content = skippedPanel,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }

            card.Child = stack;
            panel.Children.Add(card);
        }

        return panel;
    }

    private bool ProfileAlreadyExists(EmulatorProfile candidate) =>
        _profiles.Any(p =>
            string.Equals(p.ExecutablePath, candidate.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.RetroArchCorePath, candidate.RetroArchCorePath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.SystemKey, candidate.SystemKey, StringComparison.OrdinalIgnoreCase));

    private async Task AutoDetectEmulatorsAsync()
    {
        if (_busy || _isClosed) return;
        SetBusy(true, LocalizationService.TranslateKey("EmulationWizardDetecting"));
        try
        {
            var ct = _cts.Token;
            var detected = await Task.Run(() => _detector.DetectInstalledEmulators(), ct);
            if (_isClosed) return;
            foreach (var profile in detected)
            {
                if (!ProfileAlreadyExists(profile))
                {
                    var saved = await _store.SaveEmulatorProfileAsync(profile, ct);
                    if (_isClosed) return;
                    _profiles.Add(saved);
                }
            }
            RenderCurrentStep();
            SetBusy(false, LocalizationService.FormatKey("EmulationWizardDetectedCount", detected.Count));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
        catch (Exception ex) { if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message)); }
    }

    private async Task AddCustomEmulatorAsync()
    {
        if (_busy || _isClosed) return;
        var picker = new OpenFileDialog
        {
            Title = LocalizationService.TranslateKey("DesktopEmulationPickEmulatorExeTitle"),
            Filter = LocalizationService.Translate("Ejecutables (*.exe)|*.exe|Todos los archivos (*.*)|*.*"),
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true || _isClosed) return;

        SetBusy(true, "");
        try
        {
            var ct = _cts.Token;
            var exe = picker.FileName;
            var preset = EmulatorDetectorService.MatchPresetByExecutable(exe);
            if (preset?.PresetKey == "retroarch")
            {
                var cores = await Task.Run(() => EmulatorDetectorService.DetectRetroArchCoreProfiles(exe), ct);
                if (_isClosed) return;
                foreach (var core in cores)
                {
                    if (ProfileAlreadyExists(core)) continue;
                    var savedCore = await _store.SaveEmulatorProfileAsync(core, ct);
                    if (_isClosed) return;
                    _profiles.Add(savedCore);
                }
            }
            else
            {
                var profile = new EmulatorProfile(0, preset?.DisplayName ?? Path.GetFileNameWithoutExtension(exe),
                    preset?.PresetKey ?? "custom", exe, preset?.DefaultArgumentsTemplate ?? "\"{rom}\"",
                    Path.GetDirectoryName(exe) ?? "", "", preset?.DefaultSystemKey ?? "", false, true, DateTimeOffset.UtcNow);
                if (!ProfileAlreadyExists(profile))
                {
                    var saved = await _store.SaveEmulatorProfileAsync(profile, ct);
                    if (_isClosed) return;
                    _profiles.Add(saved);
                }
            }
            RenderCurrentStep();
            SetBusy(false, "");
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
        catch (Exception ex) { if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message)); }
    }

    private async Task HandleNextOrFinishAsync()
    {
        if (_busy || _isClosed) return;
        if (_stepIndex == 0)
        {
            _stepIndex = 1;
            RenderCurrentStep();
            return;
        }
        if (_stepIndex == 1)
        {
            await RunPreviewScanAsync();
            return;
        }
        await CommitImportAsync();
    }

    private async Task RunPreviewScanAsync()
    {
        if (_busy || _isClosed) return;
        SetBusy(true, LocalizationService.TranslateKey("DesktopEmulationScanning"));
        try
        {
            var ct = _cts.Token;
            _previews.Clear();
            var progress = new Progress<string>(msg => { if (!_isClosed) _statusText.Text = msg; });
            foreach (var folder in _folders.Where(f => f.IsEnabled && Directory.Exists(f.FolderPath)))
            {
                var emu = EmulatorDetectorService.FindBestEmulatorForSystem(_profiles, folder.SystemKey, folder.EmulatorProfileId);
                if (emu is null) continue;
                var preview = await Task.Run(() => _scanner.ScanFolderAsync(folder, emu, refreshRaIndex: false, progress, ct), ct);
                if (_isClosed) return;
                _previews.Add(preview);
            }
            _stepIndex = 2;
            RenderCurrentStep();
            SetBusy(false, "");
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
        catch (Exception ex) { if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message)); }
    }

    private async Task CommitImportAsync()
    {
        if (_busy || _isClosed || _previews.Count == 0) return;
        SetBusy(true, LocalizationService.TranslateKey("EmulationWizardImporting"));
        try
        {
            var ct = _cts.Token;
            var scannedIds = new List<long>();
            int added = 0, updated = 0, relocated = 0, missing = 0, retired = 0, raLinked = 0, total = 0, unchanged = 0;
            foreach (var preview in _previews)
            {
                if (preview.Emulator is null) continue;
                var report = await Task.Run(() => _store.ImportScannedRomsAsync(preview.Folder, preview.Emulator, preview.Candidates, markMissingInFolder: true, ct), ct);
                if (_isClosed) return;
                scannedIds.Add(preview.Folder.Id);
                added += report.Added;
                updated += report.Updated;
                relocated += report.Relocated;
                missing += report.MarkedMissing;
                retired += report.SkippedRetired;
                raLinked += report.RaLinked;
                total += report.TotalProcessed;
                unchanged += report.Unchanged;
            }
            ScannedFolderIds = scannedIds;
            FinalReport = new RomImportReport(added, updated, relocated, missing, retired, raLinked, total, unchanged);
            LibraryChanged = added > 0 || updated > 0 || relocated > 0 || missing > 0;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && _isClosed) { }
        catch (Exception ex) { if (!_isClosed) SetBusy(false, LocalizationService.Translate(ex.Message)); }
    }

    private void SetBusy(bool busy, string message)
    {
        _busy = busy;
        _stepBody.IsEnabled = !busy;
        _backButton.IsEnabled = !busy;
        _nextButton.IsEnabled = !busy && (_stepIndex != 2 || _previews.Count > 0);
        _statusText.Text = message;
    }
}
