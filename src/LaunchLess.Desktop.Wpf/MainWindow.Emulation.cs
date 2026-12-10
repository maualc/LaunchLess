using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.ViewModels;
using LaunchLess.Desktop.Views;
using Microsoft.Win32;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private DesktopEmulationView _desktopEmulationView = null!;
    private TabItem? _desktopEmulationTab;
    private RomFolderWatchService? _romFolderWatcher;
    private StackPanel? _desktopRetroQuickBar;
    private int _retroQuickBarGeneration;
    private int _emulationRefreshGeneration;
    private bool _romScanInProgress;

    internal CancellationToken EmulationCancellationToken => _exitCancellation.Token;

    private void InitializeDesktopEmulation()
    {
        _desktopEmulationTab = new TabItem();
        MainPages.Items.Add(_desktopEmulationTab);
        _viewModel.PropertyChanged += DesktopEmulationLibraryChanged;
        _romFolderWatcher = new RomFolderWatchService(() => _viewModel.GameLauncher.HasActiveGameSession);
        _romFolderWatcher.DirtyFoldersChanged += () =>
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_exitCancellation.IsCancellationRequested && _desktopEmulationTab?.IsSelected == true && !_romScanInProgress)
                    _ = RefreshDesktopEmulationOverviewAsync();
            }));
        };
        Closed += (_, _) => _romFolderWatcher?.Dispose();
    }

    private void DesktopEmulationLibraryChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.AllLibraryGames) && _desktopEmulationTab?.IsSelected == true)
            _ = RefreshDesktopEmulationOverviewAsync();
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameCopy))
            _ = RefreshDesktopRetroQuickBarAsync();
    }

    private void DesktopRetroQuickBar_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is StackPanel panel)
        {
            _desktopRetroQuickBar = panel;
            _ = RefreshDesktopRetroQuickBarAsync();
        }
    }

    private void DesktopRetroQuickBar_Unloaded(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_desktopRetroQuickBar, sender))
            _desktopRetroQuickBar = null;
    }

    private async Task RefreshDesktopRetroQuickBarAsync()
    {
        var bar = _desktopRetroQuickBar;
        if (bar is null) return;
        var generation = ++_retroQuickBarGeneration;
        var game = _viewModel.SelectedGame;
        var copy = _viewModel.SelectedGameCopy ?? game?.Copies.FirstOrDefault(c => c.Store == "Emulador" && !c.IsRetired);
        if (game is null || copy is null || copy.Store != "Emulador" || copy.IsRetired)
        {
            bar.Children.Clear();
            bar.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var ct = _exitCancellation.Token;
            var discs = await _store.GetRomDiscEntriesAsync(copy.Id, ct);
            var extras = await _store.GetRomGameExtrasAsync(copy.Id, ct);
            if (generation != _retroQuickBarGeneration || !ReferenceEquals(_desktopRetroQuickBar, bar)) return;

            bar.Children.Clear();
            var manualPdf = !string.IsNullOrWhiteSpace(extras?.ManualPdfPath) && File.Exists(extras.ManualPdfPath)
                ? extras.ManualPdfPath
                : RomManualService.FindLocalManualPdf(copy.ExternalId, game.Title);

            if (discs.Count > 1)
            {
                var discCombo = new ComboBox { MinWidth = 115, Height = 36, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                discCombo.Items.Add(new ComboBoxItem { Tag = (int?)null, Content = LocalizationService.Translate("Auto (.m3u)") });
                foreach (var d in discs.OrderBy(d => d.DiscNumber))
                    discCombo.Items.Add(new ComboBoxItem { Tag = (int?)d.DiscNumber, Content = d.Label });
                var selectedIdx = extras?.PreferredDiscNumber is { } pref
                    ? discs.OrderBy(d => d.DiscNumber).ToList().FindIndex(d => d.DiscNumber == pref) + 1
                    : 0;
                discCombo.SelectedIndex = Math.Clamp(selectedIdx, 0, discCombo.Items.Count - 1);
                discCombo.SelectionChanged += async (_, _) =>
                {
                    if (discCombo.SelectedItem is not ComboBoxItem item) return;
                    var prefDisc = item.Tag as int?;
                    var cur = await _store.GetRomGameExtrasAsync(copy.Id, _exitCancellation.Token)
                        ?? new RomGameExtras(copy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
                    await _store.SaveRomGameExtrasAsync(cur with { PreferredDiscNumber = prefDisc }, _exitCancellation.Token);
                    _viewModel.SetStatusMessage(prefDisc is { } n
                        ? LocalizationService.Format("Próximo arranque en Disco {0}.", n)
                        : LocalizationService.Translate("Arranque automático multidisco activo."));
                };
                bar.Children.Add(discCombo);

                if (discs.All(d => string.IsNullOrWhiteSpace(d.M3uPath) || !File.Exists(d.M3uPath)))
                {
                    var m3uBtn = new Button { Content = LocalizationService.Translate("Crear .m3u"), Margin = new Thickness(0, 0, 6, 0) };
                    m3uBtn.SetResourceReference(StyleProperty, "SecondaryButton");
                    m3uBtn.Click += async (_, _) =>
                    {
                        var m3u = await RomMultiDiscService.GenerateM3uPlaylistAsync(game.Title, discs, overwrite: false, ct: _exitCancellation.Token);
                        if (!string.IsNullOrWhiteSpace(m3u))
                        {
                            await _store.SaveRomDiscEntriesAsync(copy.Id, discs.Select(d => d with { M3uPath = m3u }).ToArray(), _exitCancellation.Token);
                            _viewModel.SetStatusMessage(LocalizationService.Format("Lista multidisco creada: {0}", Path.GetFileName(m3u)));
                            await RefreshDesktopRetroQuickBarAsync();
                        }
                    };
                    bar.Children.Add(m3uBtn);
                }
            }

            if (!string.IsNullOrWhiteSpace(manualPdf) && File.Exists(manualPdf))
            {
                var pdfPath = manualPdf;
                var manualBtn = new Button { Content = LocalizationService.Translate("Manual PDF"), Margin = new Thickness(0, 0, 6, 0) };
                manualBtn.SetResourceReference(StyleProperty, "SecondaryButton");
                manualBtn.Click += (_, _) => new RomManualViewerWindow(this, pdfPath, game.Title).ShowDialog();
                bar.Children.Add(manualBtn);
            }

            bar.Visibility = bar.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppDiagnosticsLog.Warning("DesktopRetroQuickBar", "Could not populate retro bar.", ex); }
    }

    private Task RefreshDesktopEmulationOverviewAsync()
    {
        if (_desktopEmulationView is null)
        {
            _desktopEmulationView = new DesktopEmulationView();
            _desktopEmulationTab!.Content = _desktopEmulationView;
        }

        var generation = ++_emulationRefreshGeneration;
        var ct = _exitCancellation.Token;
        return AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var snapshot = await Task.Run(async () =>
            {
                var profiles = await _store.GetEmulatorProfilesAsync(ct);
                var folders = await _store.GetRomScanFoldersAsync(ct);
                var metadata = await _store.GetAllRomCopyMetadataAsync(ct);
                return (profiles, folders, metadata);
            }, ct);
            if (ct.IsCancellationRequested || generation != _emulationRefreshGeneration) return;
            _romFolderWatcher?.UpdateWatchedFolders(snapshot.folders);
            _desktopEmulationView.UpdateOverview(_viewModel.AllLibraryGames, snapshot.profiles, snapshot.folders, snapshot.metadata, _romFolderWatcher?.DirtyFolderIds);
            await RefreshDesktopEmulationPluginCatalogsAsync(generation, ct);
            if (!_romScanInProgress) _desktopEmulationView.SetStatus(null);
        }, "EmulationOverview", message =>
        {
            if (generation == _emulationRefreshGeneration && !_romScanInProgress) SetDesktopEmulationStatus(message);
        }, ct);
    }

    internal async Task RefreshDesktopEmulationPluginCatalogsAsync(int? expectedGeneration = null, CancellationToken ct = default)
    {
        if (_desktopEmulationView is null) return;
        if (_plugins is null)
        {
            _desktopEmulationView.UpdatePluginCatalogs([], []);
            return;
        }

        var token = ct == default ? _exitCancellation.Token : ct;
        var emulators = await _plugins.GetEmulatorCatalogsAsync(token);
        var roms = await _plugins.GetRomCatalogProvidersAsync(token);
        if (token.IsCancellationRequested) return;
        if (expectedGeneration is { } gen && gen != _emulationRefreshGeneration) return;
        _desktopEmulationView.UpdatePluginCatalogs(emulators, roms);
    }

    internal Task OpenDesktopEmulationWizardAsync() =>
        AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_romScanInProgress) return;
            var wizard = new EmulationSetupWizardWindow(this, _store, _viewModel.EmulatorDetector, _viewModel.RomScanner);
            wizard.ShowDialog();
            if (wizard.FinalReport is not null)
            {
                foreach (var scannedId in wizard.ScannedFolderIds)
                    _romFolderWatcher?.ClearDirty(scannedId);
                if (wizard.LibraryChanged)
                {
                    await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
                    await _viewModel.ReloadSelectedAchievementCacheAsync();
                }
                await RefreshDesktopEmulationOverviewAsync();
                if (wizard.FinalReport is { } rep)
                {
                    SetDesktopEmulationStatus(LocalizationService.FormatKey("EmulationWizardFinishedSummary",
                        rep.Added, rep.Updated, rep.Relocated, rep.Unchanged));
                }
                if ((wizard.TrialRomPath ?? wizard.MetadataRomPath) is { } selectedPath)
                {
                    var target = _viewModel.AllLibraryGames.SelectMany(game => game.Copies
                            .Where(copy => copy.Store == "Emulador" && !copy.IsRetired)
                            .Select(copy => (Game: game, Copy: copy)))
                        .FirstOrDefault(entry => string.Equals(entry.Copy.ExternalId, selectedPath, StringComparison.OrdinalIgnoreCase));
                    if (target.Game is null)
                        SetDesktopEmulationStatus(LocalizationService.Translate("La ROM elegida no figura entre las copias importadas."));
                    else if (wizard.TrialRomPath is not null)
                        await _viewModel.GameLauncher.LaunchAsync(target.Game, target.Copy, _exitCancellation.Token);
                    else
                        await OpenMetadataManagerAsync(target.Game.Id, "ScreenScraper");
                }
            }
            else
            {
                await RefreshDesktopEmulationOverviewAsync();
            }
        }, "EmulationWizard", SetDesktopEmulationStatus, _exitCancellation.Token);

    internal Task OpenDesktopEmulationManagerAsync(bool showEmulators = false, long? profileId = null, long? folderId = null) =>
        AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (!_romScanInProgress) await ShowEmulationManagerAsync(showEmulators, profileId, folderId);
        }, "Emulation", SetDesktopEmulationStatus, _exitCancellation.Token);

    internal Task OpenDesktopEmulationToolsAsync() =>
        AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_romScanInProgress) return;
            var tools = new EmulationToolsWindow(this, _store, _viewModel.EmulatorDetector, _viewModel.RetroAchievementsUserName);
            tools.ShowDialog();
            if (tools.LibraryChanged)
                await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            await RefreshDesktopEmulationOverviewAsync();
        }, "EmulationTools", SetDesktopEmulationStatus, _exitCancellation.Token);

    private async Task ShowEmulationManagerAsync(bool showEmulators = false, long? profileId = null, long? folderId = null)
    {
        var dialog = new EmulationManagerWindow(_store, _viewModel.EmulatorDetector, _viewModel.RomScanner,
            syncRetroAchievementsAsync: _viewModel.IsRetroAchievementsConnected
                ? ct => _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct)
                : null,
            showEmulators, profileId, folderId)
        { Owner = this };
        dialog.ShowDialog();
        if (dialog.LibraryChanged)
        {
            if (folderId is { } scannedFolderId) _romFolderWatcher?.ClearDirty(scannedFolderId);
            else _romFolderWatcher?.ClearAllDirty();
            await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            await _viewModel.ReloadSelectedAchievementCacheAsync();
        }
        await RefreshDesktopEmulationOverviewAsync();
    }

    internal async Task ScanDesktopRomFoldersAsync()
    {
        if (_romScanInProgress) return;
        _romScanInProgress = true;
        _desktopEmulationView.SetScanning(true);
        try
        {
            await AppDiagnosticsLog.RunSafelyAsync(async () =>
            {
                var ct = _exitCancellation.Token;
                var folders = await _store.GetRomScanFoldersAsync(ct);
                if (!folders.Any(folder => folder.IsEnabled))
                {
                    await ShowEmulationManagerAsync();
                    return;
                }

                var emulators = await _store.GetEmulatorProfilesAsync(ct);
                if (!emulators.Any(emu => emu.IsEnabled))
                {
                    SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationNeedEmulatorBeforeScan"));
                    await ShowEmulationManagerAsync(showEmulators: true);
                    return;
                }

                SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationScanning"));
                var progress = new Progress<string>(SetDesktopEmulationStatus);
                var report = await Task.Run(() => _viewModel.RomScanner.ScanAndImportAllEnabledFoldersAsync(
                    refreshRaIndex: false, progress, ct), ct);
                _romFolderWatcher?.ClearAllDirty();
                if (_viewModel.IsRetroAchievementsConnected && report.RaLinked > 0)
                    await _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct);
                await _viewModel.RefreshAsync(ct, preserveGallery: true);
                await _viewModel.ReloadSelectedAchievementCacheAsync();
                await RefreshDesktopEmulationOverviewAsync();
                SetDesktopEmulationStatus(report.Added == 0 && report.Updated == 0 && report.Relocated == 0
                    ? (report.Unchanged > 0
                        ? LocalizationService.FormatKey("EmulationIncrementalUpToDate", report.Unchanged)
                        : LocalizationService.TranslateKey("DesktopEmulationScanFoundNothing"))
                    : LocalizationService.Format(
                        "Escaneo de ROMs completado: {0} añadidas · {1} actualizadas · {2} reubicadas · {3} enlazadas con RetroAchievements.",
                        report.Added, report.Updated, report.Relocated, report.RaLinked));
            }, "RomScan", SetDesktopEmulationStatus, _exitCancellation.Token);
        }
        finally
        {
            _romScanInProgress = false;
            _desktopEmulationView.SetScanning(false);
        }
    }

    internal Task AddSingleDesktopRomAsync() =>
        AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_romScanInProgress) return;
            var picker = new OpenFileDialog
            {
                Title = LocalizationService.TranslateKey("DesktopEmulationAddRomDialogTitle"),
                Filter = EmulationSystemCatalog.BuildRomFileDialogFilter(),
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) != true) return;
            await ImportRomFileDirectlyAsync(picker.FileName, systemKeyHint: null);
        }, "RomImport", SetDesktopEmulationStatus, _exitCancellation.Token);

    internal async Task ImportRomFileDirectlyAsync(string romPath, string? systemKeyHint)
    {
        if (_romScanInProgress) return;
        if (string.IsNullOrWhiteSpace(romPath) || !File.Exists(romPath))
        {
            SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationRomFileMissing"));
            return;
        }

        var ct = _exitCancellation.Token;
        var system = (!string.IsNullOrWhiteSpace(systemKeyHint) ? EmulationSystemCatalog.FindByKey(systemKeyHint) : null)
            ?? EmulationSystemCatalog.GuessSystemForFile(romPath);
        if (system is null)
        {
            SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationCouldNotGuessConsole"));
            await ShowEmulationManagerAsync(showEmulators: false);
            return;
        }

        var folderPath = Path.GetDirectoryName(Path.GetFullPath(romPath));
        if (string.IsNullOrWhiteSpace(folderPath)) return;

        var emulators = await _store.GetEmulatorProfilesAsync(ct);
        var emulator = EmulatorDetectorService.FindBestEmulatorForSystem(emulators, system.Key);

        if (emulator is null)
        {
            // Try quick auto-detection first before asking the user to pick an executable.
            var detected = await Task.Run(() => _viewModel.EmulatorDetector.DetectInstalledEmulators(), ct);
            if (detected.Count > 0)
            {
                var savedList = new List<EmulatorProfile>();
                foreach (var profile in detected)
                    savedList.Add(await _store.SaveEmulatorProfileAsync(profile, ct));
                emulators = await _store.GetEmulatorProfilesAsync(ct);
                emulator = EmulatorDetectorService.FindBestEmulatorForSystem(emulators, system.Key);
            }
        }

        if (emulator is null)
        {
            var pickNow = DialogService.Confirm(
                this,
                LocalizationService.FormatKey("DesktopEmulationNeedEmulatorPrompt", system.DisplayName),
                LocalizationService.TranslateKey("DesktopEmulationNeedEmulatorTitle"),
                LocalizationService.TranslateKey("DesktopEmulationPickEmulatorExe"),
                AppDialogKind.Question);

            if (pickNow)
            {
                emulator = await PromptAndSaveEmulatorExeAsync(system.Key, ct);
            }
        }

        var existingFolders = await _store.GetRomScanFoldersAsync(ct);
        var matchingFolder = existingFolders.FirstOrDefault(f =>
            string.Equals(Path.GetFullPath(f.FolderPath).TrimEnd('\\'), Path.GetFullPath(folderPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            && string.Equals(f.SystemKey, system.Key, StringComparison.OrdinalIgnoreCase));

        var scanFolder = matchingFolder ?? await _store.SaveRomScanFolderAsync(
            new RomScanFolder(0, folderPath, system.Key, system.RaConsoleId, emulator?.Id, IncludeSubfolders: true, "", IsEnabled: true, LastScannedAtUtc: null),
            ct);

        if (emulator is null)
        {
            await RefreshDesktopEmulationOverviewAsync();
            SetDesktopEmulationStatus(LocalizationService.FormatKey("DesktopEmulationFolderSavedForSystemNeedEmulator", system.DisplayName));
            await ShowEmulationManagerAsync(showEmulators: true);
            return;
        }

        _romScanInProgress = true;
        _desktopEmulationView.SetScanning(true);
        try
        {
            SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationScanning"));
            var progress = new Progress<string>(SetDesktopEmulationStatus);
            var preview = await Task.Run(() => _viewModel.RomScanner.ScanFolderAsync(scanFolder, emulator, refreshRaIndex: false, progress, ct), ct);
            var report = await Task.Run(() => _store.ImportScannedRomsAsync(scanFolder, emulator, preview.Candidates, markMissingInFolder: true, ct), ct);
            _romFolderWatcher?.ClearDirty(scanFolder.Id);
            if (_viewModel.IsRetroAchievementsConnected && report.RaLinked > 0)
                await _viewModel.SyncAchievementsInBackgroundAsync("RetroAchievements", full: false, ct);
            await _viewModel.RefreshAsync(ct, preserveGallery: true);
            await _viewModel.ReloadSelectedAchievementCacheAsync();
            await RefreshDesktopEmulationOverviewAsync();
            SetDesktopEmulationStatus(LocalizationService.FormatKey(
                "DesktopEmulationQuickRomImported",
                system.DisplayName,
                emulator.Name,
                report.Added + report.Updated + report.Relocated));
        }
        finally
        {
            _romScanInProgress = false;
            _desktopEmulationView.SetScanning(false);
        }
    }

    internal Task QuickAddDesktopEmulatorAsync() =>
        AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (_romScanInProgress) return;
            var ct = _exitCancellation.Token;
            var saved = await PromptAndSaveEmulatorExeAsync(defaultSystemKey: null, ct);
            if (saved is null) return;

            await RefreshDesktopEmulationOverviewAsync();
            var folders = await _store.GetRomScanFoldersAsync(ct);
            if (folders.Any(f => f.IsEnabled))
            {
                await ScanDesktopRomFoldersAsync();
            }
            else
            {
                SetDesktopEmulationStatus(LocalizationService.FormatKey("DesktopEmulationEmulatorAddedReadyForRoms", saved.Name));
            }
        }, "Emulation", SetDesktopEmulationStatus, _exitCancellation.Token);

    private async Task<EmulatorProfile?> PromptAndSaveEmulatorExeAsync(string? defaultSystemKey, CancellationToken ct)
    {
        var picker = new OpenFileDialog
        {
            Title = LocalizationService.TranslateKey("DesktopEmulationPickEmulatorExeTitle"),
            Filter = LocalizationService.Translate("Ejecutables (*.exe)|*.exe|Todos los archivos (*.*)|*.*"),
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return null;

        var exePath = picker.FileName;
        var preset = EmulatorDetectorService.MatchPresetByExecutable(exePath);

        if (preset?.PresetKey == "retroarch")
        {
            var cores = await Task.Run(() => EmulatorDetectorService.DetectRetroArchCoreProfiles(exePath), ct);
            var savedCores = new List<EmulatorProfile>();
            foreach (var coreProfile in cores)
                savedCores.Add(await _store.SaveEmulatorProfileAsync(coreProfile, ct));
            return EmulatorDetectorService.FindBestEmulatorForSystem(savedCores, defaultSystemKey) ?? savedCores.FirstOrDefault();
        }

        var name = preset?.DisplayName ?? Path.GetFileNameWithoutExtension(exePath);
        var args = preset?.DefaultArgumentsTemplate ?? "\"{rom}\"";
        var systemKey = !string.IsNullOrWhiteSpace(preset?.DefaultSystemKey)
            ? preset.DefaultSystemKey
            : (defaultSystemKey ?? "");

        var profile = new EmulatorProfile(
            0,
            name,
            preset?.PresetKey ?? "custom",
            exePath,
            args,
            Path.GetDirectoryName(exePath) ?? "",
            "",
            systemKey,
            IsAutoDetected: false,
            IsEnabled: true,
            DateTimeOffset.UtcNow);
        return await _store.SaveEmulatorProfileAsync(profile, ct);
    }

    internal void OpenDesktopRom(long gameId, long copyId)
    {
        if (_viewModel.FindLibraryGame(gameId) is not { IsHidden: false } game
            || game.Copies.FirstOrDefault(copy => copy.Id == copyId && !copy.IsRetired) is not { } rom)
            return;

        _viewModel.SelectLibraryGameCommand.Execute(game);
        _viewModel.SelectedGameCopy = rom;
    }

    private void SetDesktopEmulationStatus(string message)
    {
        _desktopEmulationView.SetStatus(message);
        _viewModel.SetStatusMessage(message);
    }

    internal async void ConnectRetroAchievements_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _viewModel.ConnectRetroAchievementsAsync(_desktopEmulationView.RetroAchievementsUserNameInput.Text,
                _desktopEmulationView.RetroAchievementsApiKeyInput.Password))
            {
                _desktopEmulationView.RetroAchievementsApiKeyInput.Clear();
                _desktopEmulationView.RetroAchievementsUserNameInput.SetCurrentValue(TextBox.TextProperty, _viewModel.RetroAchievementsUserName);
            }
        }
        catch (Exception error) { SetDesktopEmulationStatus(LocalizationService.Translate(error.Message)); }
    }

    internal void OpenRetroAchievementsKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch { SetDesktopEmulationStatus(LocalizationService.TranslateKey("DesktopEmulationKeysError")); }
        e.Handled = true;
    }
}
