using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class SaveBackupWindow : Window
{
    private const string SnapshotLabelPrefix = "saves.snapshot.label.";

    private sealed record SnapshotListEntry(GameSaveSnapshotInfo Info, string? Label)
    {
        public override string ToString()
        {
            var title = string.IsNullOrWhiteSpace(Label)
                ? (Info.IsRecoveryCopy ? "Automatic recovery copy" : $"Snapshot {Info.SnapshotId[..Math.Min(8, Info.SnapshotId.Length)]}")
                : Label;
            var timestamp = Info.CreatedAtUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "Corrupt/Unknown";
            var flags = new List<string>();
            if (Info.IsRecoveryCopy) flags.Add("Recovery");
            if (Info.PotentiallyInconsistent) flags.Add("Potentially inconsistent");
            if (!Info.IsComplete) flags.Add("Incomplete");
            var flagSuffix = flags.Count > 0 ? $" · [{string.Join(", ", flags)}]" : "";
            return $"{title} · {timestamp} · {Info.FileCount} files · {FormatBytes(Info.TotalBytes)}{flagSuffix}";
        }
    }

    private readonly LudusaviToolService _tool;
    private readonly long _gameId;
    private readonly LibraryStore? _store;
    private readonly GameSaveSnapshotService? _snapshots;
    private readonly CancellationTokenSource _closing = new();
    private readonly TextBox _gameTitle;
    private readonly TextBox _output;
    private readonly TextBlock _status;
    private readonly Button _scan;
    private readonly Button _backup;
    private readonly Button _close;
    private readonly ListBox _targetsList;
    private readonly ListBox _snapshotsList;
    private readonly TextBox _snapshotNameBox;
    private readonly TextBox _snapshotDetailBox;
    private readonly CheckBox _autoBackupBox;
    private readonly NumericUpDown _retentionBox;
    private IReadOnlyList<GameSaveTarget> _targets = [];
    private IReadOnlyList<SnapshotListEntry> _snapshotItems = [];
    private GameSaveRestorePreview? _snapshotRestorePreview;
    private LudusaviBackupReview? _review;
    private bool _busy;
    private bool _closed;

    public SaveBackupWindow(
        LudusaviToolService tool,
        long gameId,
        string title,
        LibraryStore? store = null,
        GameSaveSnapshotService? snapshots = null)
    {
        _tool = tool;
        _gameId = gameId;
        _store = store ?? TryResolveStoreFromTool(tool);
        _snapshots = snapshots ?? (_store is not null ? new GameSaveSnapshotService(_store, _ => false) : null);

        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("WindowHeading")!.Text = string.IsNullOrWhiteSpace(title)
            ? "Back up game saves"
            : $"Save backups · {title}";
        _gameTitle = this.FindControl<TextBox>("GameTitleBox")!;
        _output = this.FindControl<TextBox>("ReviewText")!;
        _status = this.FindControl<TextBlock>("BackupStatus")!;
        _scan = this.FindControl<Button>("ScanButton")!;
        _backup = this.FindControl<Button>("BackupButton")!;
        _close = this.FindControl<Button>("CloseButton")!;
        _targetsList = this.FindControl<ListBox>("TargetsList")!;
        _snapshotsList = this.FindControl<ListBox>("SnapshotsList")!;
        _snapshotNameBox = this.FindControl<TextBox>("SnapshotNameBox")!;
        _snapshotDetailBox = this.FindControl<TextBox>("SnapshotDetailBox")!;
        _autoBackupBox = this.FindControl<CheckBox>("AutoBackupBox")!;
        _retentionBox = this.FindControl<NumericUpDown>("RetentionBox")!;

        _gameTitle.Text = title;
        _gameTitle.TextChanged += (_, _) => InvalidateReview();
        _scan.Content = _tool.IsInstalled ? "Scan saves" : "Install Ludusavi and scan";

        Opened += async (_, _) =>
        {
            if (_store is not null && _snapshots is not null)
                await RunAsync(RefreshSnapshotsAndSettingsAsync);
            else
                _snapshotDetailBox.Text = "Snapshot storage is unavailable for this game session. Use the Ludusavi tab to scan and back up saves.";
            UpdateSnapshotButtons();
        };
    }

    private static LibraryStore? TryResolveStoreFromTool(LudusaviToolService tool)
    {
        try
        {
            var parent = Directory.GetParent(tool.BackupPath)?.Parent?.FullName;
            if (string.IsNullOrWhiteSpace(parent)) return null;
            var dbPath = Path.Combine(parent, "library.db");
            return File.Exists(dbPath) ? new LibraryStore(dbPath) : null;
        }
        catch { return null; }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back)
        {
            Close();
            return;
        }
        var tabs = this.FindControl<TabControl>("MainTabs");
        if (tabs is not null && action is GamepadNavigationAction.Left or GamepadNavigationAction.Right)
        {
            var next = Math.Clamp(tabs.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, tabs.ItemCount - 1);
            if (next != tabs.SelectedIndex) { tabs.SelectedIndex = next; return; }
        }
        var actions = new[] { _scan, _backup, _close }.Where(button => button.IsEnabled).ToArray();
        var index = Array.FindIndex(actions, button => button.IsFocused);
        switch (action)
        {
            case GamepadNavigationAction.Up:
                if (actions.Length > 0) actions[Math.Max(0, index - 1)].Focus();
                break;
            case GamepadNavigationAction.Down:
                if (actions.Length > 0) actions[Math.Min(actions.Length - 1, index + 1)].Focus();
                break;
            case GamepadNavigationAction.Play when index >= 0:
                actions[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private async Task RefreshSnapshotsAndSettingsAsync(CancellationToken ct)
    {
        if (_store is null || _snapshots is null) return;
        _targets = await _store.GetGameSaveTargetsAsync(_gameId, ct);
        _targetsList.ItemsSource = _targets.Select(t => t.RootPath).ToArray();

        var settings = await _store.GetGameSaveSettingsAsync(_gameId, ct);
        _autoBackupBox.IsChecked = settings.AutoBackup;
        _retentionBox.Value = Math.Clamp(settings.RetentionCount, 1, 100);

        var list = await _snapshots.ListAsync(_gameId, ct);
        var entries = new List<SnapshotListEntry>(list.Count);
        foreach (var snap in list)
        {
            var label = await _store.GetPreferenceAsync(SnapshotLabelPrefix + snap.SnapshotId, ct);
            entries.Add(new SnapshotListEntry(snap, label));
        }
        _snapshotItems = entries;
        _snapshotsList.ItemsSource = _snapshotItems;
        _snapshotRestorePreview = null;
        if (_snapshotItems.Count > 0 && _snapshotsList.SelectedIndex < 0)
            _snapshotsList.SelectedIndex = 0;

        _status.Text = _targets.Count == 0
            ? "Add at least one save folder to create and restore snapshots."
            : $"{_targets.Count} save folder(s) · {_snapshotItems.Count} snapshot(s) · Retention: {settings.RetentionCount}";
        UpdateSnapshotButtons();
    }

    private void TargetSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateSnapshotButtons();

    private void SnapshotSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        _snapshotRestorePreview = null;
        if (_snapshotsList.SelectedItem is SnapshotListEntry entry)
        {
            var info = entry.Info;
            _snapshotDetailBox.Text =
                $"Snapshot ID: {info.SnapshotId}\n" +
                $"Label: {(string.IsNullOrWhiteSpace(entry.Label) ? "(none)" : entry.Label)}\n" +
                $"Created: {info.CreatedAtUtc?.ToLocalTime().ToString("F", CultureInfo.CurrentCulture) ?? "Unknown"}\n" +
                $"Files: {info.FileCount} · Total size: {FormatBytes(info.TotalBytes)} · Complete: {(info.IsComplete ? "Yes" : "No")}";
        }
        else
        {
            _snapshotDetailBox.Text = "";
        }
        UpdateSnapshotButtons();
    }

    private async void AddTargetClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_store is null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose a game save folder to snapshot",
            AllowMultiple = false
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        await _store.AddGameSaveTargetAsync(_gameId, path, ct);
        await RefreshSnapshotsAndSettingsAsync(ct);
        _status.Text = $"Added save folder: {path}";
    });

    private async void RemoveTargetClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_store is null || _targetsList.SelectedIndex < 0 || _targetsList.SelectedIndex >= _targets.Count) return;
        var target = _targets[_targetsList.SelectedIndex];
        if (!await ConfirmDialog.ShowAsync(this, "Remove save folder",
                $"Stop tracking save folder '{target.RootPath}'? Existing snapshots will remain on disk.",
                "Remove", "Cancel", isDestructive: true))
            return;
        await _store.RemoveGameSaveTargetAsync(_gameId, target.Id, ct);
        await RefreshSnapshotsAndSettingsAsync(ct);
        _status.Text = $"Removed save folder: {target.RootPath}";
    });

    private async void SaveSnapshotSettingsClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_store is null) return;
        var retention = Math.Clamp((int)Math.Round((double)(_retentionBox.Value ?? 10)), 1, 100);
        var auto = _autoBackupBox.IsChecked == true;
        await _store.SetGameSaveSettingsAsync(_gameId, new GameSaveSettings(auto, retention), ct);
        _status.Text = $"Saved snapshot settings (Retention: {retention}, Auto-backup: {(auto ? "On" : "Off")}).";
    });

    private async void CreateSnapshotClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_store is null || _snapshots is null) return;
        _status.Text = "Creating verified save snapshot…";
        var manifest = await _snapshots.CreateAsync(_gameId, potentiallyInconsistent: false, ct);
        var label = _snapshotNameBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(label))
        {
            await _store.SetPreferenceAsync(SnapshotLabelPrefix + manifest.SnapshotId, label, ct);
            _snapshotNameBox.Text = "";
        }
        await RefreshSnapshotsAndSettingsAsync(ct);
        _status.Text = $"Created snapshot ({manifest.Files.Count} files).";
    });

    private async void RefreshSnapshotsClicked(object? sender, RoutedEventArgs e) => await RunAsync(RefreshSnapshotsAndSettingsAsync);

    private async void VerifySnapshotClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_snapshots is null || _snapshotsList.SelectedItem is not SnapshotListEntry entry) return;
        _status.Text = "Verifying SHA-256 checksums…";
        var ok = await _snapshots.VerifyAsync(_gameId, entry.Info.SnapshotId, ct);
        _status.Text = ok
            ? $"Snapshot {entry.Info.SnapshotId[..8]} passed SHA-256 integrity verification."
            : $"Snapshot {entry.Info.SnapshotId[..8]} failed integrity verification!";
    });

    private async void PreviewRestoreClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_snapshots is null || _snapshotsList.SelectedItem is not SnapshotListEntry entry) return;
        _snapshotRestorePreview = await _snapshots.PreviewRestoreAsync(_gameId, entry.Info.SnapshotId, ct);
        var changes = _snapshotRestorePreview.Changes.Where(c => c.Kind != GameSaveRestoreChangeKind.Unchanged).ToArray();
        _snapshotDetailBox.Text = changes.Length == 0
            ? "Current save files already match this snapshot identically."
            : $"{changes.Length} file(s) will be updated on restore (a safety recovery snapshot is created first):\n"
              + string.Join(Environment.NewLine, changes.Take(20).Select(c => $"  [{c.Kind}] {c.RelativePath}"));
        _status.Text = changes.Length == 0
            ? "No differences found."
            : $"Preview ready: {changes.Length} file(s) to restore. Click 'Restore snapshot' to apply.";
        UpdateSnapshotButtons();
    });

    private async void RestoreSnapshotClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_snapshots is null || _snapshotsList.SelectedItem is not SnapshotListEntry entry) return;
        var preview = _snapshotRestorePreview ?? await _snapshots.PreviewRestoreAsync(_gameId, entry.Info.SnapshotId, ct);
        var changedCount = preview.Changes.Count(c => c.Kind != GameSaveRestoreChangeKind.Unchanged);
        if (changedCount == 0)
        {
            _status.Text = "Current save files already match this snapshot.";
            return;
        }
        if (!await ConfirmDialog.ShowAsync(
                this,
                "Restore save snapshot",
                $"Restore {changedCount} file(s) from this snapshot? LaunchLess will automatically create a recovery snapshot of your current saves first.",
                "Restore",
                "Cancel"))
            return;

        _snapshotRestorePreview = null;
        _status.Text = "Restoring save snapshot…";
        var result = await _snapshots.RestoreAsync(preview, ct);
        await RefreshSnapshotsAndSettingsAsync(ct);
        _status.Text = $"Restored {result.RestoredFiles} file(s) ({result.AddedFiles} added, {result.ReplacedFiles} replaced). Recovery snapshot: {result.RecoverySnapshotId[..8]}.";
    });

    private async void DeleteSnapshotClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_store is null || _snapshotsList.SelectedItem is not SnapshotListEntry entry) return;
        var id = entry.Info.SnapshotId;
        if (!Guid.TryParseExact(id, "N", out _)) return;
        if (!await ConfirmDialog.ShowAsync(
                this,
                "Delete save snapshot",
                $"Permanently delete snapshot '{entry}'? This cannot be undone.",
                "Delete",
                "Cancel",
                isDestructive: true))
            return;

        var identity = await _store.GetSaveGameIdentityAsync(_gameId, ct);
        var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        var gameRoot = Path.Combine(dataRoot, "GameSaveBackups", identity);
        var snapshotDir = Path.Combine(gameRoot, "snapshot-" + id);
        if (SavePathSafety.IsWithin(snapshotDir, gameRoot) && Directory.Exists(snapshotDir))
        {
            SavePathSafety.EnsureNoReparsePoints(snapshotDir);
            Directory.Delete(snapshotDir, recursive: true);
        }
        await _store.DeletePreferencesAsync([SnapshotLabelPrefix + id], ct);
        await RefreshSnapshotsAndSettingsAsync(ct);
        _status.Text = $"Deleted snapshot {id[..8]}.";
    });

    private void UpdateSnapshotButtons()
    {
        var hasStore = _store is not null && _snapshots is not null;
        var hasSnap = _snapshotsList?.SelectedItem is SnapshotListEntry;
        var isComplete = (_snapshotsList?.SelectedItem as SnapshotListEntry)?.Info.IsComplete == true;

        this.FindControl<Button>("AddTargetButton")!.IsEnabled = !_busy && hasStore;
        this.FindControl<Button>("RemoveTargetButton")!.IsEnabled = !_busy && hasStore && _targetsList.SelectedIndex >= 0;
        this.FindControl<Button>("SaveSettingsButton")!.IsEnabled = !_busy && hasStore;
        this.FindControl<Button>("CreateSnapshotButton")!.IsEnabled = !_busy && hasStore && _targets.Count > 0;
        this.FindControl<Button>("RefreshSnapshotsButton")!.IsEnabled = !_busy && hasStore;
        this.FindControl<Button>("VerifySnapshotButton")!.IsEnabled = !_busy && hasSnap;
        this.FindControl<Button>("PreviewRestoreButton")!.IsEnabled = !_busy && isComplete;
        this.FindControl<Button>("RestoreSnapshotButton")!.IsEnabled = !_busy && isComplete;
        this.FindControl<Button>("DeleteSnapshotButton")!.IsEnabled = !_busy && hasSnap;
    }

    private void InvalidateReview()
    {
        _review = null;
        _backup.IsEnabled = false;
        _output.Text = "";
    }

    private async void ScanClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        InvalidateReview();
        var title = _gameTitle.Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            _status.Text = "Enter a game title to scan for saves.";
            return;
        }

        if (!_tool.IsInstalled)
        {
            _status.Text = "Installing the verified Ludusavi release…";
            await _tool.InstallPinnedVersionAsync(ct);
            if (_closed) return;
            _scan.Content = "Scan saves";
        }
        if (!_tool.HasManifest)
        {
            _status.Text = "Downloading the save-location manifest…";
            if ((await _tool.UpdateManifestAsync(ct)).ExitCode != 0)
            {
                if (!_closed) _status.Text = "Ludusavi could not download its save-location manifest.";
                return;
            }
        }
        if (_closed) return;
        _status.Text = "Scanning saves…";
        var result = await _tool.PreviewBackupAsync(_gameId, title, ct);
        if (_closed) return;
        _output.Text = string.Join(Environment.NewLine, new[] { result.StandardOutput, result.StandardError }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        if (result.PreviewExitCode == 0) _review = result;
        _status.Text = _review is not null ? "Review the scan before creating a backup." : "Ludusavi could not scan this game.";
    });

    private async void BackupClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_review is not { } reviewed) return;
        _review = null;
        _status.Text = "Backing up saves…";
        await _tool.BackupReviewedAsync(reviewed, ct);
        if (!_closed) _status.Text = $"Backup saved to {_tool.BackupPath}.";
    });

    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_busy || _closed) return;
        _busy = true;
        _scan.IsEnabled = _backup.IsEnabled = _gameTitle.IsEnabled = false;
        UpdateSnapshotButtons();
        try { await operation(_closing.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            if (!_closed) _status.Text = "Ludusavi could not start. Check its Linux runtime dependencies.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException
            or InvalidOperationException or ArgumentException or Win32Exception or OperationCanceledException or InvalidDataException)
        {
            if (!_closed) _status.Text = error.Message;
        }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                _scan.IsEnabled = _gameTitle.IsEnabled = true;
                _backup.IsEnabled = _review is not null;
                UpdateSnapshotButtons();
            }
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double v = Math.Max(0, bytes);
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.#} {units[u]}";
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
