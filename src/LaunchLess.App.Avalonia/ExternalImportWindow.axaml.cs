using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Import;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class ExternalImportWindow : Window
{
    private const string LastRollbackPreferenceKey = "import.lastRollbackBackupPath";

    private readonly LibraryStore _store;
    private readonly Func<string> _buildDiagnostics;
    private readonly ListBox _list;
    private readonly Button[] _actions;
    private IReadOnlyList<LinuxDiscoveredExternalGame> _discovered;
    private ImportPreviewReport? _playnitePreview;
    private string? _lastRollbackBackupPath;
    private bool _busy;
    private bool _importedAny;

    public ExternalImportWindow(LibraryStore store, IReadOnlyList<LinuxDiscoveredExternalGame> discovered, Func<string> buildDiagnostics)
    {
        (_store, _discovered, _buildDiagnostics) = (store, discovered, buildDiagnostics);
        AvaloniaXamlLoader.Load(this);
        _list = Find<ListBox>("GamesList");
        _actions =
        [
            Find<Button>("ImportAllButton"),
            Find<Button>("ImportSelectedButton"),
            Find<Button>("RollbackImportButton"),
            Find<Button>("ExportDiagnosticsButton"),
            Find<Button>("CloseButton")
        ];
        _list.ItemsSource = _discovered;
        if (_discovered.Count > 0) _list.SelectedIndex = 0;
        Find<TextBlock>("SummaryText").Text = _discovered.Count == 0
            ? "No installed Heroic or Lutris games were detected on this machine. You can still import from Playnite or export a sanitized diagnostics report."
            : $"Found {_discovered.Count} installed game(s) from Heroic and Lutris. Existing games are skipped automatically.";
        UpdateButtons();
        Opened += async (_, _) =>
        {
            await LoadRollbackStateAsync();
            (_discovered.Count > 0 ? (Control)_list : Find<Button>("ExportDiagnosticsButton")).Focus();
        };
    }

    internal bool ImportedAny => _importedAny;

    private async Task LoadRollbackStateAsync()
    {
        try
        {
            var saved = await _store.GetPreferenceAsync(LastRollbackPreferenceKey);
            if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved))
                _lastRollbackBackupPath = saved;
            else
                _lastRollbackBackupPath = null;
            UpdateButtons();
        }
        catch
        {
            // Ignore preference read errors.
        }
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(_importedAny); return; }
        var tabs = Find<TabControl>("ImportTabs");
        if (action == GamepadNavigationAction.NextTab)
        {
            tabs.SelectedIndex = (tabs.SelectedIndex + 1) % tabs.ItemCount;
            return;
        }
        if (action == GamepadNavigationAction.PrevTab)
        {
            tabs.SelectedIndex = (tabs.SelectedIndex - 1 + tabs.ItemCount) % tabs.ItemCount;
            return;
        }
        var actions = _actions.Where(button => button.IsEnabled && button.IsEffectivelyVisible).ToArray();
        var index = Array.FindIndex(actions, button => button.IsKeyboardFocusWithin);
        if (action is GamepadNavigationAction.Right or GamepadNavigationAction.Left)
        {
            var next = index + (action == GamepadNavigationAction.Right ? 1 : -1);
            if (next < 0 && _list.ItemCount > 0) _list.Focus();
            else if (actions.Length > 0) actions[Math.Clamp(next, 0, actions.Length - 1)].Focus();
        }
        else if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down && _list.ItemCount > 0)
        {
            _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _list.ItemCount - 1);
            _list.ScrollIntoView(_list.SelectedIndex);
            _list.Focus();
        }
        else if (action == GamepadNavigationAction.Play && index >= 0)
            actions[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_list is not null) UpdateButtons();
    }

    private void UpdateButtons()
    {
        Find<Button>("ImportAllButton").IsEnabled = !_busy && _discovered.Count > 0;
        Find<Button>("ImportSelectedButton").IsEnabled = !_busy && _list.SelectedItem is LinuxDiscoveredExternalGame;
        Find<Button>("PreviewPlayniteButton").IsEnabled = !_busy;
        Find<Button>("ImportPlayniteButton").IsEnabled = !_busy;
        Find<Button>("BrowsePlayniteFolderButton").IsEnabled = !_busy;
        Find<Button>("BrowsePlayniteZipButton").IsEnabled = !_busy;
        Find<Button>("AutoDetectPlayniteButton").IsEnabled = !_busy;
        Find<Button>("RollbackImportButton").IsEnabled = !_busy && !string.IsNullOrWhiteSpace(_lastRollbackBackupPath) && File.Exists(_lastRollbackBackupPath);
        Find<Button>("ExportDiagnosticsButton").IsEnabled = !_busy;
        Find<Button>("CloseButton").IsEnabled = !_busy;
    }

    private async void ImportAllClicked(object? sender, RoutedEventArgs e) =>
        await RunImportAsync(_discovered);

    private async void ImportSelectedClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is LinuxDiscoveredExternalGame selected)
            await RunImportAsync([selected]);
    }

    private async Task RunImportAsync(IReadOnlyList<LinuxDiscoveredExternalGame> items)
    {
        if (_busy || items.Count == 0) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var backupPath = await CreateRollbackSnapshotAsync("external");
            var summary = await LinuxExternalLauncherDiscovery.ImportAsync(_store, items);
            if (summary.Imported > 0)
            {
                _importedAny = true;
                await RecordRollbackBackupAsync(backupPath);
            }
            Find<TextBlock>("StatusText").Text = summary.Imported > 0
                ? $"Imported {summary.Imported} game(s) ({summary.Skipped} skipped). Rollback snapshot saved."
                : $"No new games were imported ({summary.Skipped} already in library or unavailable).";
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "External launcher import failed.", error);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(error.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void BrowsePlayniteFolderClicked(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose Playnite library folder (or Playnite data directory)",
            AllowMultiple = false
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            Find<TextBox>("PlaynitePathBox").Text = path;
            _playnitePreview = null;
        }
    }

    private async void BrowsePlayniteZipClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose Playnite library .zip backup",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Playnite backup archive") { Patterns = ["*.zip"] },
                FilePickerFileTypes.All
            ]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            Find<TextBox>("PlaynitePathBox").Text = path;
            _playnitePreview = null;
        }
    }

    private void AutoDetectPlayniteClicked(object? sender, RoutedEventArgs e)
    {
        var found = DetectPlayniteFolder();
        if (found is null)
        {
            Find<TextBlock>("StatusText").Text = "No Playnite library folder was automatically detected. Browse to a Playnite folder or .zip backup.";
            return;
        }
        Find<TextBox>("PlaynitePathBox").Text = found;
        _playnitePreview = null;
        Find<TextBlock>("StatusText").Text = $"Detected Playnite library at {found}.";
    }

    private static string? DetectPlayniteFolder()
    {
        if (PlayniteLibraryReader.TryDetectDefaultLibraryFolder() is { } defaultPath)
            return defaultPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return null;

        var candidates = new List<string>
        {
            Path.Combine(home, ".local", "share", "Playnite", "library"),
            Path.Combine(home, ".config", "Playnite", "library"),
            Path.Combine(home, "Playnite", "library"),
            Path.Combine(home, "Games", "Playnite", "library")
        };

        var wineUsers = Path.Combine(home, ".wine", "drive_c", "users");
        if (Directory.Exists(wineUsers))
        {
            try
            {
                foreach (var userDir in Directory.EnumerateDirectories(wineUsers))
                    candidates.Add(Path.Combine(userDir, "AppData", "Roaming", "Playnite", "library"));
            }
            catch { }
        }

        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) && (File.Exists(Path.Combine(dir, "games.db")) || Directory.Exists(Path.Combine(dir, "games"))))
                return dir;
        }
        return null;
    }

    private ImportOptions BuildPlayniteImportOptions()
    {
        var importFav = Find<CheckBox>("FieldFavoritesCheck").IsChecked == true;
        var importHidden = Find<CheckBox>("FieldHiddenCheck").IsChecked == true;
        var importPlaytime = Find<CheckBox>("FieldPlaytimeCheck").IsChecked == true;

        return new ImportOptions(
            ImportCompletionStatus: Find<CheckBox>("FieldCompletionCheck").IsChecked == true,
            ImportTags: Find<CheckBox>("FieldTagsCheck").IsChecked == true,
            ImportCollections: true,
            ImportFavoritesAndHidden: importFav || importHidden,
            ImportNotes: Find<CheckBox>("FieldNotesCheck").IsChecked == true,
            ImportLocalCovers: true,
            PlaytimePolicy: importPlaytime ? ImportPlaytimePolicy.LocalOrEmptyOnly : ImportPlaytimePolicy.OrganizationOnly,
            CollisionPolicy: ImportCollisionPolicy.FillEmptyOnly,
            CreateRecoveryBackup: true);
    }

    private ImportedLibraryPackage FilterPackageByFieldSelection(ImportedLibraryPackage package)
    {
        var importTitle = Find<CheckBox>("FieldTitleCheck").IsChecked == true;
        var importFav = Find<CheckBox>("FieldFavoritesCheck").IsChecked == true;
        var importHidden = Find<CheckBox>("FieldHiddenCheck").IsChecked == true;
        var importTags = Find<CheckBox>("FieldTagsCheck").IsChecked == true;
        var importNotes = Find<CheckBox>("FieldNotesCheck").IsChecked == true;
        var importCompletion = Find<CheckBox>("FieldCompletionCheck").IsChecked == true;
        var importPlaytime = Find<CheckBox>("FieldPlaytimeCheck").IsChecked == true;

        var adjusted = package.Games.Select(g => g with
        {
            Title = importTitle ? g.Title : (string.IsNullOrWhiteSpace(g.ExternalId) ? g.Title : g.ExternalId),
            IsFavorite = importFav && g.IsFavorite,
            IsHidden = importHidden && g.IsHidden,
            Tags = importTags ? g.Tags : [],
            Notes = importNotes ? g.Notes : "",
            CompletionStatus = importCompletion ? g.CompletionStatus : GameCompletionStatus.None,
            PlaytimeSeconds = importPlaytime ? g.PlaytimeSeconds : null
        }).ToArray();

        return package with { Games = adjusted };
    }

    private async Task<ImportPreviewReport?> AnalyzePlayniteAsync()
    {
        var path = Find<TextBox>("PlaynitePathBox").Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            Find<TextBlock>("StatusText").Text = "Select a Playnite library folder or .zip backup first.";
            return null;
        }
        Find<TextBlock>("StatusText").Text = "Reading Playnite library…";
        var rawPackage = await PlayniteLibraryReader.ReadAsync(path);
        var filteredPackage = FilterPackageByFieldSelection(rawPackage);
        var options = BuildPlayniteImportOptions();
        var engine = new LibraryImportEngine(_store);
        var report = await engine.AnalyzeAsync(filteredPackage, options);
        _playnitePreview = report;

        Find<TextBlock>("PlayniteSummaryText").Text =
            $"{report.Package.FormatVersion} · {report.Items.Count} game(s): {report.NewCount} new, {report.MatchedCount} matched existing, {report.MergeableDuplicatesCount} potential duplicate(s).";

        Find<ListBox>("PlaynitePreviewList").ItemsSource = report.Items
            .Take(500)
            .Select(item => $"[{item.Resolution}] {item.Record.Title} ({item.Record.Store}) — {item.DetailText}")
            .ToArray();

        return report;
    }

    private async void PreviewPlayniteClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var report = await AnalyzePlayniteAsync();
            if (report is not null)
                Find<TextBlock>("StatusText").Text = $"Preview ready: {report.Items.Count} game(s) analyzed.";
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("PlayniteImport", "Playnite preview failed.", ex);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(ex.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void ImportPlayniteClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var report = await AnalyzePlayniteAsync();
            if (report is null || report.Items.Count == 0)
            {
                Find<TextBlock>("StatusText").Text = "No Playnite games found to import.";
                return;
            }

            var options = BuildPlayniteImportOptions();
            var engine = new LibraryImportEngine(_store);
            var result = await engine.CommitAsync(report, options);
            if (!string.IsNullOrWhiteSpace(result.RollbackBackupPath))
                await RecordRollbackBackupAsync(result.RollbackBackupPath);
            if (result.AddedGames > 0 || result.UpdatedGames > 0)
                _importedAny = true;

            Find<TextBlock>("StatusText").Text =
                $"Playnite import complete: {result.AddedGames} added, {result.UpdatedGames} updated, {result.SkippedGames} skipped ({result.ElapsedMs} ms). You can rollback if needed.";
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("PlayniteImport", "Playnite import failed.", ex);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(ex.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task<string> CreateRollbackSnapshotAsync(string slug)
    {
        var backupsDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!, "Backups");
        Directory.CreateDirectory(backupsDir);
        var path = Path.Combine(backupsDir, $"before-import-{slug}-{DateTime.UtcNow:yyyyMMddHHmmssfff}.llbackup");
        await new LibraryBackupService(_store).ExportAsync(path);
        return path;
    }

    private async Task RecordRollbackBackupAsync(string backupPath)
    {
        _lastRollbackBackupPath = backupPath;
        await _store.SetPreferenceAsync(LastRollbackPreferenceKey, backupPath);
    }

    private async void RollbackImportClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || string.IsNullOrWhiteSpace(_lastRollbackBackupPath) || !File.Exists(_lastRollbackBackupPath))
            return;

        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            "Rollback last import",
            "Restore the library database to the snapshot saved right before the last import? Any changes made since that import will be reverted.",
            "Rollback import",
            "Cancel",
            isDestructive: true);
        if (!confirmed) return;

        _busy = true;
        UpdateButtons();
        try
        {
            await new LibraryBackupService(_store).RestoreReplaceAsync(_lastRollbackBackupPath);
            _importedAny = true;
            _lastRollbackBackupPath = null;
            await _store.SetPreferenceAsync(LastRollbackPreferenceKey, "");
            Find<TextBlock>("StatusText").Text = "Last import rolled back successfully.";
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("ExternalImport", "Import rollback failed.", ex);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(ex.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async void ExportDiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export sanitized diagnostics",
                SuggestedFileName = $"launchless-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmm}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("Text report") { Patterns = ["*.txt"] }]
            });
            if (file?.TryGetLocalPath() is not { } path) return;
            var report = _buildDiagnostics();
            await File.WriteAllTextAsync(path, report);
            Find<TextBlock>("StatusText").Text = $"Sanitized diagnostics saved to {path}.";
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Diagnostics", "Could not export Linux diagnostics.", error);
            Find<TextBlock>("StatusText").Text = AppDiagnosticsLog.Sanitize(error.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close(_importedAny);
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
