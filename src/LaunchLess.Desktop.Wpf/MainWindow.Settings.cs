using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Connectivity;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using Microsoft.Win32;
using System.Diagnostics;
using System.ComponentModel;
using System.Text.Json;
using System.Globalization;
using System.Windows.Navigation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private async Task LoadSettingsControlsAsync(
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null,
        bool chromeAlreadyLoaded = false)
    {
        _loadingSettings = true;
        try
        {
            async Task<string?> ReadPrefAsync(string key) =>
                prefetchedPreferences is not null
                    ? prefetchedPreferences.GetValueOrDefault(key)
                    : await _store.GetPreferenceAsync(key);

            async Task<bool> ReadBoolPrefAsync(string key, bool defaultValue)
            {
                var value = await ReadPrefAsync(key);
                return value is null ? defaultValue : string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }

            if (!chromeAlreadyLoaded) await AppearancePaletteService.LoadAsync(_store);
            RefreshAppearancePalettePanel();
            DesktopHighContrastToggle.IsChecked = AppearancePaletteService.HighContrast;
            if (!chromeAlreadyLoaded)
            {
                _desktopTextScale = int.TryParse(await ReadPrefAsync("desktop.accessibility.textScale"), out var desktopScale) && desktopScale is 125 or 150 ? desktopScale : 100;
                _desktopBoldText = await ReadBoolPrefAsync("desktop.accessibility.boldText", false);
                _desktopStrongFocus = await ReadBoolPrefAsync("desktop.accessibility.strongFocus", false);
                SelectComboItemByTag(DesktopTextScaleCombo, _desktopTextScale.ToString(CultureInfo.InvariantCulture));
                DesktopBoldTextToggle.IsChecked = _desktopBoldText;
                DesktopStrongFocusToggle.IsChecked = _desktopStrongFocus;
            }
            var savedPresentations = await ReadPrefAsync("library.presentation.saved");
            try
            {
                _savedLibraryPresentations.Clear();
                var loadedPresentations = JsonSerializer.Deserialize<List<LibraryPresentationPreset>>(savedPresentations ?? "[]") ?? [];
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in loadedPresentations)
                {
                    if (string.IsNullOrWhiteSpace(item.Id) || item.Name is null || item.Name.Trim().Length is < 1 or > 40
                        || !seenIds.Add(item.Id) || !seenNames.Add(item.Name.Trim())) continue;
                    _savedLibraryPresentations.Add(item with
                    {
                        Name = item.Name.Trim(),
                        CoverSize = item.CoverSize is "small" or "large" ? item.CoverSize : "medium",
                        Density = item.Density == "compact" ? "compact" : "comfortable",
                        ImageFit = item.ImageFit == "cover" ? "cover" : "contain"
                    });
                }
            }
            catch (JsonException) { _savedLibraryPresentations.Clear(); }
            SavedLibraryPresentationCombo.ItemsSource = null;
            SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
            var activePresentation = await ReadPrefAsync("library.presentation.active") ?? "actual";
            if (activePresentation.StartsWith("user:", StringComparison.Ordinal))
                SavedLibraryPresentationCombo.SelectedItem = _savedLibraryPresentations.FirstOrDefault(item => item.Id == activePresentation[5..]);
            else SelectComboItemByTag(LibraryPresentationPresetCombo, activePresentation);
            if (!chromeAlreadyLoaded)
            {
                var savedHomeStart = await ReadPrefAsync("library.homeStart");
                _libraryHomeStart = savedHomeStart is "recent" or "favorites" or "installed" or "all" ? savedHomeStart : "home";
                var savedViewOnOpen = await ReadPrefAsync("library.viewOnOpen");
                _libraryViewOnOpen = ResolveLibraryViewOnOpen(savedViewOnOpen);
                _rememberLibraryFilters = await ReadBoolPrefAsync("library.rememberFilters", false);
                _rememberLibrarySearch = await ReadBoolPrefAsync("library.rememberSearch", false);
            }
            SelectComboItemByTag(LibraryHomeStartCombo, _libraryHomeStart);
            SelectComboItemByTag(LibraryViewOnOpenCombo, _libraryViewOnOpen);
            LibraryRememberFiltersToggle.IsChecked = _rememberLibraryFilters;
            LibraryRememberSearchToggle.IsChecked = _rememberLibrarySearch;
            _syncCoordinator.IsPaused = string.Equals(await ReadPrefAsync("sync.paused"), "true", StringComparison.OrdinalIgnoreCase);
            SyncPauseToggle.IsChecked = _syncCoordinator.IsPaused;
            AutoSyncToggle.IsChecked = !string.Equals(await ReadPrefAsync("sync.enabled"), "false", StringComparison.OrdinalIgnoreCase);
            SyncIntervalCombo.SelectedItem = await ReadPrefAsync("sync.intervalHours") ?? "4";
            var savedLanguage = await ReadPrefAsync(LocalizationService.PreferenceKey);
            LanguageCombo.SelectedValue = LocalizationService.NormalizeCode(savedLanguage ?? LocalizationService.CurrentCode);
            StartWithWindowsToggle.IsEnabled = StartInTrayToggle.IsEnabled = !AppDataPaths.IsPortable;
            StartWithWindowsToggle.IsChecked = !AppDataPaths.IsPortable && StartupRegistryService.IsEnabled();
            StartInTrayToggle.IsChecked = string.Equals(await ReadPrefAsync("startup.tray"), "true", StringComparison.OrdinalIgnoreCase);
            _closeToTrayOnWindowClose = !string.Equals(await ReadPrefAsync("startup.closeToTray"), "false", StringComparison.OrdinalIgnoreCase);
            CloseToTrayToggle.IsChecked = _closeToTrayOnWindowClose;
            if (!chromeAlreadyLoaded)
            {
                var sidebarContentMode = await ReadPrefAsync("desktop.sidebarContent");
                _desktopSidebarContentMode = string.Equals(sidebarContentMode, "quick", StringComparison.OrdinalIgnoreCase) ? "quick" : "all";
                SetDesktopSidebarContentMode(_desktopSidebarContentMode);
            }
            DesktopSidebarContentModeCombo.SelectedValue = _desktopSidebarContentMode;

            InstallFolderInput.Text = await ReadPrefAsync("downloads.installRoot")
                ?? Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
            MediaFolderInput.Text = await MediaStorageSettings.GetRootAsync(_store, _exitCancellation.Token);
            var mediaPolicy = await _viewModel.MediaPolicy.LoadAsync(_exitCancellation.Token);
            _viewModel.MediaJobs.SetPauseHeavyWorkWhileGameRuns(mediaPolicy.PauseHeavyWorkWhileGameRuns);
            RefreshMediaJobsPresentation();
            GogContentLanguageCombo.ItemsSource = DownloadContentLanguage.SupportedCodes.OrderBy(code => code, StringComparer.Ordinal).ToArray();
            GogContentLanguageCombo.SelectedItem = DownloadContentLanguage.RequireSupported(
                await ReadPrefAsync("downloads.language") ?? DownloadContentLanguage.DefaultCode);

            ConsoleStartupToggle.IsChecked = string.Equals(await ReadPrefAsync("controller.startup"), "true", StringComparison.OrdinalIgnoreCase);
            var labels = await ReadPrefAsync("controller.labels");
            SelectComboItemByTag(ControllerLabelsCombo, string.IsNullOrWhiteSpace(labels) ? "automatic" : labels);
            _consoleAccessibilitySettings = await ConsoleAccessibilitySettings.LoadAsync(_store);
            SelectComboItemByTag(NavigationRepeatCombo, ConsoleAccessibilitySettings.RepeatValue(_consoleAccessibilitySettings.NavigationRepeat));
            SelectComboItemByTag(ConsoleTextScaleCombo, _consoleAccessibilitySettings.TextScale.ToString(CultureInfo.InvariantCulture));
            SelectComboItemByTag(ConsoleFocusStyleCombo, ConsoleAccessibilitySettings.FocusStyleValue(_consoleAccessibilitySettings.FocusStyle));
            SelectComboItemByTag(ConsoleFocusColorCombo, ConsoleAccessibilitySettings.FocusColorValue(_consoleAccessibilitySettings.FocusColor));
            ConsoleBoldTextToggle.IsChecked = _consoleAccessibilitySettings.BoldText;
            ConsoleHighContrastToggle.IsChecked = _consoleAccessibilitySettings.HighContrast;
            ConsoleStrongFocusToggle.IsChecked = _consoleAccessibilitySettings.StrongFocus;
            ConsoleFocusTransitionToggle.IsChecked = _consoleAccessibilitySettings.FocusTransition;
            ConsoleFocusCoverZoomToggle.IsChecked = _consoleAccessibilitySettings.FocusCoverZoom;
            ConsoleAnimateBackgroundToggle.IsChecked = _consoleAccessibilitySettings.AnimateBackground;
            ConsoleEntryAnimationToggle.IsChecked = _consoleAccessibilitySettings.EntryAnimation;
            ConsoleReducedMotionToggle.IsChecked = string.Equals(await ReadPrefAsync("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);

            LaunchAudioReadinessToggle.IsChecked = await ReadBoolPrefAsync(GameLaunchService.AudioReadinessPreference, true);
            await LoadDisplayAndHudSettingsAsync(ReadPrefAsync);
            await LoadQuickWinSettingsAsync();
            SetGameOverlaySettings(await ReadBoolPrefAsync(GameOverlayShortcut.EnabledPreference, true),
                GameOverlayShortcut.Parse(await ReadPrefAsync(GameOverlayShortcut.ShortcutPreference)));
            await LoadNotificationSettingsControlsAsync();
            lock (_downloadNotificationGate)
            {
                foreach (var job in _viewModel.Downloads.Jobs)
                    _downloadNotificationStates[job.Id] = job.State;
            }
            SettingsCategoryList.SelectedIndex = 0;
            UpdateSettingsCategoryPage();
            _libraryPresentationSettingsReady = true;
            if (!chromeAlreadyLoaded)
            {
                await ApplyLibraryStartupPreferencesAsync();
                ApplyDesktopAccessibility();
            }
        }
        finally { _loadingSettings = false; }
    }

    internal void SettingsCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSettingsCategoryPage();

    private void SystemParameters_StaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not ("HighContrast" or "WindowGlassColor")) return;
        Dispatcher.BeginInvoke(new Action(AppearancePaletteService.Refresh));
    }

    private void UpdateSettingsCategoryPage()
    {
        if (SettingsCategoryPages is null || SettingsCategoryList?.SelectedItem is not ListBoxItem { Tag: string selectedTag }) return;
        foreach (var page in SettingsCategoryPages.Children.OfType<FrameworkElement>())
            page.Visibility = string.Equals(page.Tag as string, selectedTag, StringComparison.Ordinal)
                ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll?.ScrollToTop();
        if (selectedTag != "speedtest") DesktopSpeedTestView?.CancelActiveTest();
        if (selectedTag == "storage") _ = RefreshStorageInventoryAsync();
        else if (selectedTag == "media") _ = RefreshMediaInventoryAsync();
        else if (selectedTag == "plugins") RenderDesktopPluginsPanel();
    }

    private void MediaPolicy_Changed(MediaSettingsSnapshot settings) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (!IsLoaded) return;
        if (_mediaGalleryService is not null && settings.Images.NetworkMode == MediaNetworkMode.OnSelection)
            StartSteamArtworkTimer();
        RefreshFeaturedOfferMedia(force: true);
    }));

    private void MediaJobs_JobsChanged() => Dispatcher.BeginInvoke(new Action(RefreshMediaJobsPresentation));

    private void RefreshMediaJobsPresentation()
    {
        if (!IsLoaded) return;
        var jobs = _viewModel.MediaJobs.GetJobs();
        MediaJobsList.ItemsSource = jobs;
        MediaJobsEmptyText.Visibility = jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async void ClearMediaCache_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string kindName } || !Enum.TryParse<GameMediaKind>(kindName, out var kind)) return;
        try
        {
            var service = new MediaStorageInventoryService(_store);
            var preview = await service.PreviewCleanupAsync(kind, _exitCancellation.Token);
            if (preview.AssetCount == 0)
            {
                _viewModel.SetStatusMessage(LocalizationService.TranslateKey("MediaCleanupNothing"));
                return;
            }
            var name = LocalizationService.TranslateKey(kind switch
            {
                GameMediaKind.PromotionalScreenshot => "MediaImagesTitle",
                GameMediaKind.Trailer => "MediaTrailersTitle",
                _ => "MediaMusicTitle"
            });
            var message = LocalizationService.FormatKey("MediaCleanupConfirm", name, preview.AssetCount,
                FormatMediaBytes(preview.BytesToFree), preview.ProtectedAssetsKept);
            if (!DialogService.Confirm(this, message, LocalizationService.TranslateKey("MediaCleanupTitle"),
                LocalizationService.TranslateKey("MediaCleanupAction"))) return;
            var result = await service.ClearCachedContentAsync(kind, _exitCancellation.Token);
            _viewModel.SetStatusMessage(LocalizationService.FormatKey("MediaCleanupResult", result.AssetsCleared,
                FormatMediaBytes(result.BytesFreed), result.FilesRetainedAfterError));
            await RefreshMediaInventoryAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("MediaCleanupError"),
                AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    internal async void RefreshMediaUsage_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(RefreshMediaInventoryAsync, "MediaSettings", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async void CancelMediaJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            await AppDiagnosticsLog.RunSafelyAsync(() => _viewModel.MediaJobs.CancelAsync(id, _exitCancellation.Token), "MediaSettings", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }

    internal async void RetryMediaJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        try { await _viewModel.MediaJobs.RetryAsync(id, _exitCancellation.Token); }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("MediaSettingsSaveError"),
                AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    private async Task RefreshMediaInventoryAsync()
    {
        if (_exitCancellation.IsCancellationRequested || !IsLoaded) return;
        MediaStorageUsageText.Text = LocalizationService.TranslateKey("MediaStorageLoading");
        try
        {
            var usage = await new MediaStorageInventoryService(_store).GetUsageAsync(_exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested) return;
            var summary = LocalizationService.FormatKey("MediaStorageUsageSummary", usage.ActiveRoot,
                FormatMediaBytes(usage.ActiveRootUsedBytes), FormatMediaBytes(usage.ActiveRootLimitBytes),
                FormatMediaBytes(usage.ActiveRootAvailableBytes), FormatMediaBytes(usage.AllKnownRootsUsedBytes));
            var imageBytes = usage.Roots.Sum(root => root.OriginalBytesByKind.GetValueOrDefault(GameMediaKind.PromotionalScreenshot));
            var trailerBytes = usage.Roots.Sum(root => root.OriginalBytesByKind.GetValueOrDefault(GameMediaKind.Trailer));
            MediaStorageUsageText.Text = summary + Environment.NewLine + LocalizationService.FormatKey("MediaStorageUsageByType",
                FormatMediaBytes(imageBytes), FormatMediaBytes(trailerBytes));
            if (usage.InaccessibleRoots.Count > 0)
                MediaStorageUsageText.Text += Environment.NewLine + LocalizationService.FormatKey("MediaStorageInaccessible", usage.InaccessibleRoots.Count);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            MediaStorageUsageText.Text = LocalizationService.TranslateKey("MediaStorageUnavailable");
        }
    }

    private static string FormatMediaBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private static void SelectComboItemByTag(ComboBox comboBox, string tag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (!string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase)) continue;
            comboBox.SelectedItem = item;
            return;
        }
    }

    internal async void LibraryPresentationPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || LibraryPresentationPresetCombo.SelectedItem is not ComboBoxItem { Tag: string preset } || preset == "custom") return;
        _applyingLibraryPresentation = true;
        try
        {
            switch (preset)
            {
                case "minimalist":
                    _viewModel.CoverSizePreference = "large"; _viewModel.DensityPreference = "comfortable";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = false; _viewModel.ShowCardPlaytime = false;
                    _viewModel.ShowInstalledBadge = false; _viewModel.ShowFavoriteBadge = false; break;
                case "collector":
                    _viewModel.CoverSizePreference = "medium"; _viewModel.DensityPreference = "comfortable";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = true; _viewModel.ShowCardPlaytime = true;
                    _viewModel.ShowInstalledBadge = true; _viewModel.ShowFavoriteBadge = true; break;
                case "compact":
                    _viewModel.CoverSizePreference = "small"; _viewModel.DensityPreference = "compact";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = true; _viewModel.ShowCardPlaytime = false;
                    _viewModel.ShowInstalledBadge = true; _viewModel.ShowFavoriteBadge = true; break;
                default:
                    _viewModel.CoverSizePreference = "medium"; _viewModel.DensityPreference = "comfortable";
                    _viewModel.ShowCardTitles = true; _viewModel.ShowCardStores = true; _viewModel.ShowCardPlaytime = false;
                    _viewModel.ShowInstalledBadge = true; _viewModel.ShowFavoriteBadge = true; break;
            }
            await _store.SetPreferenceAsync("library.presentation.active", preset);
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); }
        finally { _applyingLibraryPresentation = false; }
    }

    private void LibraryPresentation_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsLibraryListView) or nameof(MainViewModel.ShowShelf)) UpdateLibraryGameRows();
        if (!_libraryPresentationSettingsReady || _loadingSettings || _applyingLibraryPresentation) return;
        if (e.PropertyName is not (nameof(MainViewModel.CoverSizePreference) or nameof(MainViewModel.DensityPreference) or nameof(MainViewModel.CoverImageFit)
            or nameof(MainViewModel.ShowCardTitles) or nameof(MainViewModel.ShowCardStores) or nameof(MainViewModel.ShowCardPlaytime)
            or nameof(MainViewModel.ShowInstalledBadge) or nameof(MainViewModel.ShowFavoriteBadge))) return;
        SelectComboItemByTag(LibraryPresentationPresetCombo, "custom");
        _ = _store.SetPreferenceAsync("library.presentation.active", "custom");
    }

    private static string ResolveLibraryViewOnOpen(string? preference) => preference switch
    {
        "grid" or "table" => "grid",
        "list" => "list",
        _ => "remember"
    };

    internal async void LibraryPersistence_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        try
        {
            if (ReferenceEquals(sender, LibraryHomeStartCombo)
                && LibraryHomeStartCombo.SelectedItem is ComboBoxItem { Tag: string start })
            {
                _libraryHomeStart = start is "recent" or "favorites" or "installed" or "all" ? start : "home";
                await _store.SetPreferenceAsync("library.homeStart", _libraryHomeStart);
            }
            else if (ReferenceEquals(sender, LibraryViewOnOpenCombo)
                && LibraryViewOnOpenCombo.SelectedItem is ComboBoxItem { Tag: string view })
            {
                _libraryViewOnOpen = view is "grid" or "list" ? view : "remember";
                await _store.SetPreferenceAsync("library.viewOnOpen", _libraryViewOnOpen);
                if (_libraryViewOnOpen != "remember") _viewModel.IsLibraryListView = _libraryViewOnOpen == "list";
            }
            else if (ReferenceEquals(sender, LibraryRememberFiltersToggle))
            {
                _rememberLibraryFilters = LibraryRememberFiltersToggle.IsChecked == true;
                await _store.SetPreferenceAsync("library.rememberFilters", _rememberLibraryFilters ? "true" : "false");
            }
            else if (ReferenceEquals(sender, LibraryRememberSearchToggle))
            {
                _rememberLibrarySearch = LibraryRememberSearchToggle.IsChecked == true;
                await _store.SetPreferenceAsync("library.rememberSearch", _rememberLibrarySearch ? "true" : "false");
            }
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); }
    }

    internal async void SavedLibraryPresentation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings || SavedLibraryPresentationCombo.SelectedItem is not LibraryPresentationPreset preset) return;
        _applyingLibraryPresentation = true;
        try
        {
            _viewModel.CoverSizePreference = preset.CoverSize;
            _viewModel.DensityPreference = preset.Density;
            _viewModel.CoverImageFit = preset.ImageFit;
            _viewModel.ShowCardTitles = preset.ShowTitles;
            _viewModel.ShowCardStores = preset.ShowStores;
            _viewModel.ShowCardPlaytime = preset.ShowPlaytime;
            _viewModel.ShowInstalledBadge = preset.ShowInstalled;
            _viewModel.ShowFavoriteBadge = preset.ShowFavorite;
            SelectComboItemByTag(LibraryPresentationPresetCombo, "custom");
            await _store.SetPreferenceAsync("library.presentation.active", "user:" + preset.Id);
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); }
        finally { _applyingLibraryPresentation = false; }
    }

    internal async void SaveLibraryPresentation_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var prompted = DialogService.PromptText(this, "Escribe un nombre para la presentación.", "Guardar presentación", LocalizationService.Translate("Mi presentación"), maxLength: 40);
            if (prompted is null) return;
            var name = prompted.Trim();
            if (name.Length is < 1 or > 40) { _viewModel.SetStatusMessage(LocalizationService.Translate("El nombre debe tener entre 1 y 40 caracteres.")); return; }
            if (_savedLibraryPresentations.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            { _viewModel.SetStatusMessage(LocalizationService.Translate("Ya existe una presentación con ese nombre.")); return; }
            var preset = CaptureLibraryPresentation(Guid.NewGuid().ToString("N"), name);
            _savedLibraryPresentations.Add(preset);
            if (!await SaveLibraryPresentationsAsync()) { _savedLibraryPresentations.Remove(preset); return; }
            SavedLibraryPresentationCombo.ItemsSource = null;
            SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
            SavedLibraryPresentationCombo.SelectedItem = preset;
        }, "LibraryPresentation", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async void RenameLibraryPresentation_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (SavedLibraryPresentationCombo.SelectedItem is not LibraryPresentationPreset preset) return;
            var prompted = DialogService.PromptText(this, "Escribe un nombre para la presentación.", "Cambiar nombre", preset.Name, maxLength: 40);
            if (prompted is null) return;
            var name = prompted.Trim();
            if (name.Length is < 1 or > 40) { _viewModel.SetStatusMessage(LocalizationService.Translate("El nombre debe tener entre 1 y 40 caracteres.")); return; }
            if (_savedLibraryPresentations.Any(item => item.Id != preset.Id && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            { _viewModel.SetStatusMessage(LocalizationService.Translate("Ya existe una presentación con ese nombre.")); return; }
            var index = _savedLibraryPresentations.FindIndex(item => item.Id == preset.Id);
            _savedLibraryPresentations[index] = preset with { Name = name };
            if (!await SaveLibraryPresentationsAsync()) { _savedLibraryPresentations[index] = preset; return; }
            SavedLibraryPresentationCombo.ItemsSource = null;
            SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
            SavedLibraryPresentationCombo.SelectedItem = _savedLibraryPresentations[index];
        }, "LibraryPresentation", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async void DeleteLibraryPresentation_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (SavedLibraryPresentationCombo.SelectedItem is not LibraryPresentationPreset preset) return;
            if (!DialogService.Confirm(this, LocalizationService.Format("¿Eliminar la presentación {0}?", preset.Name), "Eliminar presentación", "Eliminar")) return;
            var index = _savedLibraryPresentations.FindIndex(item => item.Id == preset.Id);
            _savedLibraryPresentations.RemoveAt(index);
            if (!await SaveLibraryPresentationsAsync()) { _savedLibraryPresentations.Insert(index, preset); return; }
            SavedLibraryPresentationCombo.ItemsSource = null;
            SavedLibraryPresentationCombo.ItemsSource = _savedLibraryPresentations;
            SavedLibraryPresentationCombo.SelectedItem = null;
            if (await _store.GetPreferenceAsync("library.presentation.active") == "user:" + preset.Id)
                await _store.SetPreferenceAsync("library.presentation.active", "custom");
        }, "LibraryPresentation", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private LibraryPresentationPreset CaptureLibraryPresentation(string id, string name) => new(
        id, name, _viewModel.CoverSizePreference, _viewModel.DensityPreference, _viewModel.CoverImageFit,
        _viewModel.ShowCardTitles, _viewModel.ShowCardStores, _viewModel.ShowCardPlaytime, _viewModel.ShowInstalledBadge, _viewModel.ShowFavoriteBadge);

    private async Task<bool> SaveLibraryPresentationsAsync()
    {
        try { await _store.SetPreferenceAsync("library.presentation.saved", JsonSerializer.Serialize(_savedLibraryPresentations)); return true; }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message)); return false; }
    }

    internal async void DesktopHighContrast_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !IsLoaded) return;
        try { await AppearancePaletteService.SetHighContrastAsync(_store, DesktopHighContrastToggle.IsChecked == true); }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message));
            DesktopHighContrastToggle.IsChecked = AppearancePaletteService.HighContrast;
        }
    }

    internal async void DesktopAccessibility_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || _loadingDesktopAccessibility || !IsLoaded) return;
        string key;
        string value;
        if (ReferenceEquals(sender, DesktopTextScaleCombo))
        {
            if (DesktopTextScaleCombo.SelectedItem is not ComboBoxItem { Tag: string scaleValue }) return;
            _desktopTextScale = int.TryParse(scaleValue, out var parsed) && parsed is 125 or 150 ? parsed : 100;
            key = "desktop.accessibility.textScale";
            value = _desktopTextScale.ToString(CultureInfo.InvariantCulture);
        }
        else if (ReferenceEquals(sender, DesktopBoldTextToggle)) { _desktopBoldText = DesktopBoldTextToggle.IsChecked == true; key = "desktop.accessibility.boldText"; value = _desktopBoldText ? "true" : "false"; }
        else if (ReferenceEquals(sender, DesktopStrongFocusToggle)) { _desktopStrongFocus = DesktopStrongFocusToggle.IsChecked == true; key = "desktop.accessibility.strongFocus"; value = _desktopStrongFocus ? "true" : "false"; }
        else return;
        try
        {
            await _store.SetPreferenceAsync(key, value);
            ApplyDesktopAccessibility();
        }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message));
            await LoadDesktopAccessibilitySettingsAsync();
        }
    }

    private async Task LoadDesktopAccessibilitySettingsAsync(IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        _loadingDesktopAccessibility = true;
        try
        {
            async Task<string?> ReadPrefAsync(string key) =>
                prefetchedPreferences is not null
                    ? prefetchedPreferences.GetValueOrDefault(key)
                    : await _store.GetPreferenceAsync(key);

            _desktopTextScale = int.TryParse(await ReadPrefAsync("desktop.accessibility.textScale"), out var scale) && scale is 125 or 150 ? scale : 100;
            _desktopBoldText = string.Equals(await ReadPrefAsync("desktop.accessibility.boldText"), "true", StringComparison.OrdinalIgnoreCase);
            _desktopStrongFocus = string.Equals(await ReadPrefAsync("desktop.accessibility.strongFocus"), "true", StringComparison.OrdinalIgnoreCase);
            SelectComboItemByTag(DesktopTextScaleCombo, _desktopTextScale.ToString(CultureInfo.InvariantCulture));
            DesktopBoldTextToggle.IsChecked = _desktopBoldText;
            DesktopStrongFocusToggle.IsChecked = _desktopStrongFocus;
        }
        finally { _loadingDesktopAccessibility = false; }
        ApplyDesktopAccessibility();
    }

    private void ApplyDesktopAccessibility()
    {
        if (!IsInitialized) return;
        DesktopAccessibilityService.Apply(this, _desktopTextScale, _desktopBoldText, _desktopStrongFocus);
        UpdateOfferCarouselTimer();
    }

    private async Task<bool> ReadBooleanPreferenceAsync(string key, bool defaultValue)
    {
        var value = await _store.GetPreferenceAsync(key);
        return value is null ? defaultValue : string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ApplyLibraryStartupPreferencesAsync(IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        async Task<string?> ReadPrefAsync(string key) =>
            prefetchedPreferences is not null
                ? prefetchedPreferences.GetValueOrDefault(key)
                : await _store.GetPreferenceAsync(key);

        if (prefetchedPreferences is not null)
        {
            var savedHomeStart = prefetchedPreferences.GetValueOrDefault("library.homeStart");
            _libraryHomeStart = savedHomeStart is "recent" or "favorites" or "installed" or "all" ? savedHomeStart : "home";
            var savedViewOnOpen = prefetchedPreferences.GetValueOrDefault("library.viewOnOpen");
            _libraryViewOnOpen = ResolveLibraryViewOnOpen(savedViewOnOpen);
            _rememberLibraryFilters = string.Equals(prefetchedPreferences.GetValueOrDefault("library.rememberFilters"), "true", StringComparison.OrdinalIgnoreCase);
            _rememberLibrarySearch = string.Equals(prefetchedPreferences.GetValueOrDefault("library.rememberSearch"), "true", StringComparison.OrdinalIgnoreCase);
        }

        if (_libraryViewOnOpen != "remember") _viewModel.IsLibraryListView = _libraryViewOnOpen == "list";
        if (!_viewModel.IsLibraryHome) return;
        var destination = _libraryHomeStart switch { "recent" => "recent", "favorites" => "favorites", "installed" => "installed", "all" => "all", _ => "all" };
        _viewModel.SelectedFilter = destination;
        _viewModel.IsLibraryHome = true;
        if (_rememberLibraryFilters)
        {
            var savedFilter = await ReadPrefAsync("library.lastFilter");
            if (!_viewModel.IsLibraryHome) return;
            if (_viewModel.Filters.Any(option => option.Id == savedFilter)) _viewModel.SelectedFilter = savedFilter!;
            var savedCollection = await ReadPrefAsync("library.lastCollection");
            if (!_viewModel.IsLibraryHome) return;
            if (_viewModel.CollectionFilters.Any(option => option.Id == savedCollection)) _viewModel.SelectedCollection = savedCollection!;
        }
        if (_rememberLibrarySearch)
        {
            var savedSearch = await ReadPrefAsync("library.lastSearch") ?? string.Empty;
            if (!_viewModel.IsLibraryHome) return;
            _viewModel.SearchText = savedSearch;
        }
    }

    private async Task SaveLibraryStartupStateAsync()
    {
        if (_rememberLibraryFilters)
        {
            await _store.SetPreferenceAsync("library.lastFilter", _viewModel.SelectedFilter);
            await _store.SetPreferenceAsync("library.lastCollection", _viewModel.SelectedCollection);
        }
        if (_rememberLibrarySearch) await _store.SetPreferenceAsync("library.lastSearch", _viewModel.SearchText);
    }

    private async Task SaveSettingPreferenceAsync(string key, string value)
    {
        try { await _store.SetPreferenceAsync(key, value, _exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Settings", $"Failed to persist preference '{key}'", error);
            _viewModel.SetStatusMessage("No se pudo guardar uno de los ajustes.");
        }
    }

    internal async void CloseToTrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        _closeToTrayOnWindowClose = CloseToTrayToggle.IsChecked == true;
        await AppDiagnosticsLog.RunSafelyAsync(
            () => SaveSettingPreferenceAsync("startup.closeToTray", _closeToTrayOnWindowClose ? "true" : "false"),
            "Settings");
    }

    internal async void SyncPauseToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        _syncCoordinator.IsPaused = SyncPauseToggle.IsChecked == true;
        await AppDiagnosticsLog.RunSafelyAsync(
            () => SaveSettingPreferenceAsync("sync.paused", _syncCoordinator.IsPaused ? "true" : "false"),
            "Settings");
    }

    internal async void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _syncCoordinator.SyncNowAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo completar la sincronización: {0}", LocalizationService.Translate(error.Message)));
        }
    }

    internal void ManageConnections_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedPageIndex = 3;

    internal void OpenDownloads_Click(object sender, RoutedEventArgs e) => _viewModel.SelectedPageIndex = 6;

    internal async void ChangeInstallRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = LocalizationService.Translate("Choose the default folder for managed installs.")
        };
        try
        {
            if (Directory.Exists(InstallFolderInput.Text)) dialog.InitialDirectory = InstallFolderInput.Text;
            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
            var selectedPath = Path.GetFullPath(dialog.FolderName);
            InstallFolderInput.Text = selectedPath;
            await SaveSettingPreferenceAsync("downloads.installRoot", selectedPath);
            await RefreshStorageInventoryAsync();
        }
        catch (Exception error)
        {
            DialogService.Show(this, error.Message, LocalizationService.Translate("Could not change folder"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    internal async void ChangeMediaRoot_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = MediaFolderDescription.Text
        };
        try
        {
            if (Directory.Exists(MediaFolderInput.Text)) dialog.InitialDirectory = MediaFolderInput.Text;
            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;
            await MediaStorageSettings.SetRootAsync(_store, dialog.FolderName, _exitCancellation.Token);
            MediaFolderInput.Text = await MediaStorageSettings.GetRootAsync(_store, _exitCancellation.Token);
            await RefreshMediaInventoryAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            DialogService.Show(this, error.Message, LocalizationService.Translate("Could not change folder"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    internal async void CopyExistingMedia_Click(object sender, RoutedEventArgs e)
    {
        if (!DialogService.Confirm(this,
            "Se copiarán los medios gestionados disponibles a la carpeta seleccionada y se actualizarán sus referencias. Los archivos anteriores permanecerán para recuperación y la copia puede ocupar espacio adicional. ¿Continuar?",
            "Copiar medios existentes", "Copiar medios")) return;
        CopyExistingMediaButton.IsEnabled = false; ChangeMediaRootButton.IsEnabled = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _mediaRelocationCancellation = cancellation;
        CancelMediaCopyButton.Visibility = Visibility.Visible; CancelMediaCopyButton.IsEnabled = true;
        MediaRelocationStatus.Visibility = Visibility.Visible;
        MediaRelocationStatus.Text = LocalizationService.Translate("Copiando medios existentes…");
        try
        {
            _viewModel.MediaJobs.CancelAllNetworkWork();
            await using var lease = await EnterBackupMaintenanceAsync(cancellation.Token);
            var result = await new MediaRelocationService(_store).CopyExistingAsync(cancellation.Token);
            MediaRelocationStatus.Text = LocalizationService.Format("Copiados: {0} · Ya estaban en la carpeta: {1} · No disponibles: {2}",
                result.Copied, result.AlreadyInFolder, result.Unavailable);
            if (result.PreviousFolders.Count > 0)
                MediaRelocationStatus.Text += Environment.NewLine + LocalizationService.Translate("Archivos anteriores conservados en:")
                    + " " + string.Join("; ", result.PreviousFolders);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            MediaRelocationStatus.Text = LocalizationService.Translate("Copia cancelada; se conservan las referencias anteriores.");
        }
        catch (Exception error)
        {
            MediaRelocationStatus.Text = LocalizationService.Translate("No se pudieron copiar los medios; las referencias anteriores se conservan.");
            DialogService.Show(this, error.Message, LocalizationService.Translate("No se pudieron copiar los medios"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
        finally
        {
            _mediaRelocationCancellation = null;
            CancelMediaCopyButton.Visibility = Visibility.Collapsed;
            CopyExistingMediaButton.IsEnabled = true; ChangeMediaRootButton.IsEnabled = true;
        }
    }

    internal void CancelMediaCopy_Click(object sender, RoutedEventArgs e)
    {
        CancelMediaCopyButton.IsEnabled = false;
        _mediaRelocationCancellation?.Cancel();
    }

    private async Task RefreshStorageInventoryAsync()
    {
        _storageRefreshCancellation?.Cancel();
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _storageRefreshCancellation = refresh;
        StorageScanProgress.Visibility = Visibility.Visible;
        LoadingRotation.SetIsActive(StorageRefreshIcon, true);
        StorageStatusText.Text = LocalizationService.Translate("Calculating installed game sizes…");
        StorageStatusText.Visibility = Visibility.Visible;

        try
        {
            var drives = await _storageInventoryService.ScanAsync(_store, InstallFolderInput.Text, refresh.Token);
            if (!ReferenceEquals(_storageRefreshCancellation, refresh)) return;

            StorageDrives.Clear();
            foreach (var drive in drives) StorageDrives.Add(drive);
            StorageDriveCombo.SelectedItem = drives.FirstOrDefault(drive => drive.IsDefault)
                ?? drives.FirstOrDefault(drive => drive.Games.Count > 0)
                ?? drives.FirstOrDefault();
            StorageStatusText.Text = drives.Count == 0
                ? LocalizationService.Translate("Unable to calculate storage for this drive.")
                : string.Empty;
            StorageStatusText.Visibility = drives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ReferenceEquals(_storageRefreshCancellation, refresh)) return;
            StorageStatusText.Text = LocalizationService.Translate("Unable to calculate storage for this drive.");
            StorageStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_storageRefreshCancellation, refresh))
            {
                _storageRefreshCancellation = null;
                StorageScanProgress.Visibility = Visibility.Collapsed;
                LoadingRotation.SetIsActive(StorageRefreshIcon, false);
                if (string.IsNullOrEmpty(StorageStatusText.Text)) StorageStatusText.Visibility = Visibility.Collapsed;
            }
            refresh.Dispose();
        }
    }

    internal async void RefreshStorage_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(RefreshStorageInventoryAsync, "StorageInventory", _viewModel.SetStatusMessage, _exitCancellation.Token);

    internal async void GogContentLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || GogContentLanguageCombo.SelectedItem is not string language) return;
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveSettingPreferenceAsync("downloads.language", language), "Settings");
    }

    internal async void ConsoleStartupToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings) return;
        await AppDiagnosticsLog.RunSafelyAsync(
            () => SaveSettingPreferenceAsync("controller.startup", ConsoleStartupToggle.IsChecked == true ? "true" : "false"),
            "Settings");
    }

    internal async void ControllerSettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not ComboBox comboBox
            || comboBox.SelectedItem is not ComboBoxItem { Tag: not null } selected) return;
        var key = comboBox.Name switch
        {
            nameof(ControllerLabelsCombo) => "controller.labels",
            nameof(NavigationRepeatCombo) => ConsoleAccessibilitySettings.NavigationRepeatKey,
            _ => null
        };
        if (key is not null)
            await AppDiagnosticsLog.RunSafelyAsync(() => SaveSettingPreferenceAsync(key, selected.Tag.ToString() ?? ""), "Settings");
    }

    internal async void ConsoleAccessibilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not ComboBox comboBox
            || comboBox.SelectedItem is not ComboBoxItem { Tag: not null } selected) return;
        var value = selected.Tag.ToString() ?? "";
        var key = comboBox.Name switch
        {
            nameof(ConsoleTextScaleCombo) => ConsoleAccessibilitySettings.TextScaleKey,
            nameof(ConsoleFocusStyleCombo) => ConsoleAccessibilitySettings.FocusStyleKey,
            nameof(ConsoleFocusColorCombo) => ConsoleAccessibilitySettings.FocusColorKey,
            _ => null
        };
        if (key is null) return;
        _consoleAccessibilitySettings = comboBox.Name switch
        {
            nameof(ConsoleTextScaleCombo) when int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var scale)
                => _consoleAccessibilitySettings with { TextScale = ConsoleAccessibilitySettings.ParseTextScale(scale.ToString(CultureInfo.InvariantCulture)) },
            nameof(ConsoleFocusStyleCombo) => _consoleAccessibilitySettings with { FocusStyle = ConsoleAccessibilitySettings.ParseFocusStyle(value) },
            nameof(ConsoleFocusColorCombo) => _consoleAccessibilitySettings with { FocusColor = ConsoleAccessibilitySettings.ParseFocusColor(value) },
            _ => _consoleAccessibilitySettings
        };
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveSettingPreferenceAsync(key, value), "Settings");
    }

    internal async void ConsoleAccessibilityToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || sender is not CheckBox checkBox) return;
        var value = checkBox.IsChecked == true;
        var key = checkBox.Name switch
        {
            nameof(ConsoleBoldTextToggle) => ConsoleAccessibilitySettings.BoldTextKey,
            nameof(ConsoleHighContrastToggle) => ConsoleAccessibilitySettings.HighContrastKey,
            nameof(ConsoleStrongFocusToggle) => ConsoleAccessibilitySettings.StrongFocusKey,
            nameof(ConsoleFocusTransitionToggle) => ConsoleAccessibilitySettings.FocusTransitionKey,
            nameof(ConsoleFocusCoverZoomToggle) => ConsoleAccessibilitySettings.FocusCoverZoomKey,
            nameof(ConsoleAnimateBackgroundToggle) => ConsoleAccessibilitySettings.AnimateBackgroundKey,
            nameof(ConsoleEntryAnimationToggle) => ConsoleAccessibilitySettings.EntryAnimationKey,
            nameof(ConsoleReducedMotionToggle) => "controller.reducedMotion",
            _ => null
        };
        if (key is null) return;
        _consoleAccessibilitySettings = checkBox.Name switch
        {
            nameof(ConsoleBoldTextToggle) => _consoleAccessibilitySettings with { BoldText = value },
            nameof(ConsoleHighContrastToggle) => _consoleAccessibilitySettings with { HighContrast = value },
            nameof(ConsoleStrongFocusToggle) => _consoleAccessibilitySettings with { StrongFocus = value },
            nameof(ConsoleFocusTransitionToggle) => _consoleAccessibilitySettings with { FocusTransition = value },
            nameof(ConsoleFocusCoverZoomToggle) => _consoleAccessibilitySettings with { FocusCoverZoom = value },
            nameof(ConsoleAnimateBackgroundToggle) => _consoleAccessibilitySettings with { AnimateBackground = value },
            nameof(ConsoleEntryAnimationToggle) => _consoleAccessibilitySettings with { EntryAnimation = value },
            _ => _consoleAccessibilitySettings
        };
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveSettingPreferenceAsync(key, value ? "true" : "false"), "Settings");
    }

    internal async void NotificationToggle_Changed(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            if (!IsLoaded || _loadingSettings || sender is not CheckBox checkBox) return;
            var key = checkBox.Name switch
            {
                nameof(NotifySessionSummaryToggle) => NotificationPreferences.SessionSummary,
                nameof(NotifySoundToggle) => NotificationPreferences.Sound,
                nameof(NotifyReconnectToggle) => "notifications.reconnect",
                nameof(NotifyPriceAlertsToggle) => "notifications.priceAlerts",
                nameof(NotifyDownloadsCompletedToggle) => "notifications.downloadCompleted",
                nameof(NotifyDownloadsFailedToggle) => "notifications.downloadFailed",
                _ => null
            };
            if (key is null) return;
            await SaveSettingPreferenceAsync(key, checkBox.IsChecked == true ? "true" : "false");
            if (key == NotificationPreferences.Sound) await _viewModel.RefreshNotificationPreferencesAsync(_exitCancellation.Token);
        }, "Notifications", _viewModel.SetStatusMessage, _exitCancellation.Token);
}
