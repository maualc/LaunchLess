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
    internal async void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_resettingSettings) return;
        var resetMessage = _savedLibraryPresentations.Count > 0
            ? "¿Restaurar todos los ajustes? También se eliminarán las presentaciones de biblioteca guardadas."
            : "¿Restaurar los ajustes predeterminados de la aplicación?";
        if (!DialogService.Confirm(this, LocalizationService.Translate(resetMessage), "Restaurar ajustes", "Restaurar ajustes")) return;

        _resettingSettings = true;
        try
        {
            await using (var lease = await _libraryOperationGate.EnterAsync(_exitCancellation.Token))
            {
                try
                {
                    await Task.Run(() => _settingsResetService.ResetAsync(_exitCancellation.Token), _exitCancellation.Token);
                }
                catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    _viewModel.SetStatusMessage("No se restauraron los ajustes porque no se pudieron guardar de forma segura.");
                    DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudieron restaurar los ajustes"), AppDialogButtons.OK, AppDialogKind.Warning);
                    return;
                }

                try { await _viewModel.MediaPolicy.ReloadAsync(_viewModel.MediaJobs, _exitCancellation.Token); }
                catch (Exception error)
                {
                    _viewModel.SetStatusMessage("Los ajustes multimedia no se pudieron volver a cargar.");
                    DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("MediaSettingsSaveError"),
                        AppDialogButtons.OK, AppDialogKind.Warning);
                    return;
                }
            }

            _loadingSettings = true;
            try
            {
                _viewModel.ApplyDefaultSettingsInMemory();
                _libraryHomeStart = "home"; _libraryViewOnOpen = "remember"; _rememberLibraryFilters = _rememberLibrarySearch = false;
                SelectComboItemByTag(LibraryHomeStartCombo, "home"); SelectComboItemByTag(LibraryViewOnOpenCombo, "remember");
                LibraryRememberFiltersToggle.IsChecked = false; LibraryRememberSearchToggle.IsChecked = false;
                SelectComboItemByTag(LibraryPresentationPresetCombo, "actual");
                AppearancePaletteService.ApplyInMemory("charcoal", "neutral", false);
                RefreshAppearancePalettePanel();
                DesktopHighContrastToggle.IsChecked = false;
                _desktopTextScale = 100; _desktopBoldText = _desktopStrongFocus = false;
                SelectComboItemByTag(DesktopTextScaleCombo, "100");
                DesktopBoldTextToggle.IsChecked = false; DesktopStrongFocusToggle.IsChecked = false;
                ApplyDesktopAccessibility();
                DesktopSidebarContentModeCombo.SelectedValue = "all";
                SetDesktopSidebarContentMode("all");
                SetDesktopSidebarCollapsed(false);
                AutoSyncToggle.IsChecked = true; SyncIntervalCombo.SelectedItem = "4";
                StartWithWindowsToggle.IsChecked = false; StartInTrayToggle.IsChecked = false;
                CloseToTrayToggle.IsChecked = true; _closeToTrayOnWindowClose = true;
                _syncCoordinator.IsPaused = false;
                SyncPauseToggle.IsChecked = false;
                ConsoleStartupToggle.IsChecked = false;
                _consoleAccessibilitySettings = new ConsoleAccessibilitySettings();
                SelectComboItemByTag(ControllerLabelsCombo, "automatic");
                SelectComboItemByTag(NavigationRepeatCombo, "normal");
                SelectComboItemByTag(ConsoleTextScaleCombo, "100");
                SelectComboItemByTag(ConsoleFocusStyleCombo, "frame");
                SelectComboItemByTag(ConsoleFocusColorCombo, "accent");
                ConsoleBoldTextToggle.IsChecked = false;
                ConsoleHighContrastToggle.IsChecked = false;
                ConsoleStrongFocusToggle.IsChecked = false;
                ConsoleFocusTransitionToggle.IsChecked = true;
                ConsoleReducedMotionToggle.IsChecked = false;
                ConsoleFocusCoverZoomToggle.IsChecked = true;
                ConsoleAnimateBackgroundToggle.IsChecked = true;
                ConsoleEntryAnimationToggle.IsChecked = true;
                LaunchAudioReadinessToggle.IsChecked = true;
                _launchWindowBehavior = LaunchWindowBehavior.Minimize;
                SelectComboItemByTag(LaunchWindowBehaviorCombo, LaunchWindowBehaviorPolicy.DefaultPreferenceValue);
                _autoHdrMode = AutoHdrMode.Off;
                SelectComboItemByTag(AutoHdrModeCombo, DisplayProfileService.DefaultAutoHdrValue);
                _consoleDisplayMonitor = DisplayProfileService.AutoMonitorValue;
                PopulateConsoleDisplayMonitors(_consoleDisplayMonitor);
                ApplyPerformanceHudSettingsToUiAndOverlay(PerformanceHudSettings.Default);
                await LoadQuickWinSettingsAsync();
                SetGameOverlaySettings(true, GameOverlayShortcut.Default);
                NotifySessionSummaryToggle.IsChecked = true;
                NotifySoundToggle.IsChecked = true;
                NotifyReconnectToggle.IsChecked = true;
                NotifyPriceAlertsToggle.IsChecked = true;
                NotifyDownloadsCompletedToggle.IsChecked = true;
                NotifyDownloadsFailedToggle.IsChecked = true;
                await _viewModel.RefreshNotificationPreferencesAsync(_exitCancellation.Token);
                InstallFolderInput.Text = Services.Downloads.DownloadQueueManager.DefaultInstallRoot;
                MediaFolderInput.Text = MediaStorageSettings.DefaultRoot(_store);
                GogContentLanguageCombo.SelectedItem = DownloadContentLanguage.DefaultCode;
                _savedLibraryPresentations.Clear();
                SavedLibraryPresentationCombo.ItemsSource = null;
            }
            catch (Exception error)
            {
                _viewModel.SetStatusMessage("Los ajustes predeterminados se guardaron, pero la interfaz no pudo aplicarlos todos.");
                DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudieron aplicar todos los ajustes"), AppDialogButtons.OK, AppDialogKind.Warning);
                return;
            }
            finally { _loadingSettings = false; }

            var additionalErrors = new List<string>();
            try { if (!Infrastructure.AppDataPaths.IsPortable) StartupRegistryService.SetEnabled(false, false); }
            catch (Exception error)
            {
                additionalErrors.Add("No se pudo cambiar el inicio de Windows: " + error.Message);
                _loadingSettings = true;
                try
                {
                    try { StartWithWindowsToggle.IsChecked = StartupRegistryService.IsEnabled(); }
                    catch { StartWithWindowsToggle.IsChecked = null; }
                }
                finally { _loadingSettings = false; }
            }
            try
            {
                await _viewModel.Downloads.SetQueuePausedAsync(false, _exitCancellation.Token, persistPreference: false);
                await _viewModel.Downloads.SetMaxDownloadBytesPerSecondAsync(0, _exitCancellation.Token, persistPreference: false);
            }
            catch (Exception error) { additionalErrors.Add("No se pudo reanudar completamente la cola de descargas: " + error.Message); }
            if (SettingsCategoryList.SelectedItem is ListBoxItem { Tag: "storage" })
            {
                try { await RefreshStorageInventoryAsync(); }
                catch (Exception error) { additionalErrors.Add("No se pudo actualizar el inventario de almacenamiento: " + error.Message); }
            }
            else if (SettingsCategoryList.SelectedItem is ListBoxItem { Tag: "media" })
            {
                try { await RefreshMediaInventoryAsync(); }
                catch (Exception error) { additionalErrors.Add("No se pudo actualizar el inventario multimedia: " + error.Message); }
            }
            _viewModel.SetStatusMessage(additionalErrors.Count == 0
                ? "Se restauraron los ajustes predeterminados."
                : "Se guardaron los ajustes predeterminados con excepciones en una operación externa.");
            if (additionalErrors.Count > 0)
                DialogService.Show(this, string.Join(Environment.NewLine, additionalErrors), LocalizationService.Translate("Ajustes restaurados parcialmente"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        finally { _resettingSettings = false; }
    }

    internal async void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "LaunchLess backup (*.llbackup)|*.llbackup", DefaultExt = ".llbackup", AddExtension = true, FileName = $"LaunchLess-{DateTime.Now:yyyy-MM-dd}.llbackup" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await using var maintenance = await EnterBackupMaintenanceAsync(_exitCancellation.Token);
            await Task.Run(() => _backupService.ExportAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
            _viewModel.SetStatusMessage("Copia de seguridad exportada. Incluye juegos, sesiones, logros, preferencias e imágenes personalizadas manuales; las cuentas deben volver a conectarse al restaurarla.");
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo exportar la copia"), AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    internal void OpenExternalLibraryImport_Click(object sender, RoutedEventArgs e)
    {
        var window = new LibraryImportWindow(_store, async () =>
        {
            await _viewModel.RefreshAsync(_exitCancellation.Token);
            ScheduleLibraryCoverPreload();
        })
        { Owner = this };
        window.ShowDialog();
    }

    internal async void ExportExchangeJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "LaunchLess exchange (*.json)|*.json",
            DefaultExt = ".json",
            AddExtension = true,
            FileName = $"launchless-exchange-{DateTime.Now:yyyy-MM-dd}.json"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var count = await Services.Import.LibraryExchangeService.ExportAsync(_store, dialog.FileName, relativePaths: false, cancellationToken: _exitCancellation.Token);
            _viewModel.SetStatusMessage(LocalizationService.FormatKey("ExportExchangeJsonSuccess", count));
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.TranslateKey("ExportExchangeJsonButton"), AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    internal async void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "LaunchLess backup (*.llbackup)|*.llbackup", CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var preview = await Task.Run(() => _backupService.InspectAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested) return;
            var details = LocalizationService.Format("Copia {0} · {1}\n{2} juegos · {3} copias · {4} sesiones · {5} logros · esquema {6}.\n\nElige si quieres reemplazar la biblioteca actual o combinarla con esta copia.",
                preview.ApplicationVersion, preview.CreatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                preview.Games.ToString("N0", CultureInfo.CurrentCulture), preview.Copies.ToString("N0", CultureInfo.CurrentCulture),
                preview.Sessions.ToString("N0", CultureInfo.CurrentCulture), preview.Achievements.ToString("N0", CultureInfo.CurrentCulture), preview.SchemaVersion);
            var choice = DialogService.Show(this, details, LocalizationService.Translate("Restaurar copia de seguridad"), AppDialogButtons.ReplaceMergeCancel, AppDialogKind.Question);
            if (choice is not (AppDialogResult.Replace or AppDialogResult.Merge)) return;
            if (choice == AppDialogResult.Merge)
            {
                var merge = await Task.Run(() => _backupService.InspectMergeAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
                if (_exitCancellation.IsCancellationRequested) return;
                if (merge.GroupingConflicts > 0)
                {
                    DialogService.Show(this, LocalizationService.Format("La copia contiene {0} juego(s) cuyas copias corresponden a varios grupos de esta biblioteca. No se han cambiado datos; separa o agrupa esas copias y vuelve a revisar el respaldo.", merge.GroupingConflicts), LocalizationService.Translate("Hay grupos incompatibles"), AppDialogButtons.OK, AppDialogKind.Warning);
                    return;
                }
                var conflictExamples = merge.ExampleTitleConflicts.Count == 0 ? "" : "\n\n" + LocalizationService.Format("Títulos distintos:\n{0}", string.Join("\n", merge.ExampleTitleConflicts));
                var mergeDetails = LocalizationService.Format("Juegos nuevos: {0} · coincidentes: {1}\nConflictos de título: {2} · de portada: {3}\nConflictos manuales de metadatos e imágenes: {4}\nSesiones nuevas: {5}\n\nSe conservarán títulos, portadas y grupos actuales en los juegos coincidentes. Se unirán etiquetas, colecciones y favoritos; las horas de tienda tomarán la observación más reciente.{6}\n\n¿Combinar esta copia?",
                    merge.NewGames.ToString("N0", CultureInfo.CurrentCulture), merge.MatchingGames.ToString("N0", CultureInfo.CurrentCulture),
                    merge.TitleConflicts.ToString("N0", CultureInfo.CurrentCulture), merge.CoverConflicts.ToString("N0", CultureInfo.CurrentCulture),
                    merge.MetadataConflicts.ToString("N0", CultureInfo.CurrentCulture), merge.NewSessions.ToString("N0", CultureInfo.CurrentCulture), conflictExamples);
                if (!DialogService.Confirm(this, mergeDetails, "Vista previa de la combinación", "Combinar")) return;
            }
            await _viewModel.StopDownloadsForLibraryMaintenanceAsync();
            try
            {
                await using var maintenance = await EnterBackupMaintenanceAsync(_exitCancellation.Token);
                if (choice == AppDialogResult.Replace)
                {
                    await Task.Run(() => _backupService.RestoreReplaceAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
                    await _viewModel.InvalidateEpicSessionAfterLibraryReplaceAsync(CancellationToken.None);
                }
                else await Task.Run(() => _backupService.RestoreMergeAsync(dialog.FileName, _exitCancellation.Token), _exitCancellation.Token);
                await _viewModel.LoadAsync();
                await LoadSettingsControlsAsync();
                _viewModel.SetStatusMessage(choice == AppDialogResult.Replace
                    ? "Biblioteca restaurada. Las cuentas están desconectadas; vuelve a conectarlas y verifica las rutas instaladas. Se creó una copia automática anterior a la restauración."
                    : "Biblioteca combinada. Se conservaron tus cuentas y agrupaciones actuales; se creó una copia automática anterior al cambio.");
            }
            finally { await _viewModel.RestartDownloadsAfterLibraryMaintenanceAsync(CancellationToken.None); }
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo restaurar la copia", AppDialogButtons.OK, AppDialogKind.Warning); }
    }
}
