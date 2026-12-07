using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.SaveGames;
using LaunchLess.Desktop.Services.SaveGames.Cloud;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed partial class CloudSaveWindow : Window
{
    private readonly CloudSaveSyncCoordinator _cloud;
    private readonly GameSaveSnapshotService _snapshots;
    private readonly Game _game;
    private readonly GameCopy _copy;
    private readonly string? _prefix;
    private readonly bool _isEmulated;
    private readonly CancellationTokenSource _closing = new();
    private readonly Button[] _actions;
    private GameSaveRestorePreview? _review;
    private bool _busy;
    private bool _closeRequested;

    private sealed record SnapshotChoice(GameSaveSnapshotInfo Snapshot)
    {
        public override string ToString() => $"{Snapshot.CreatedAtUtc?.ToLocalTime():g} · {Snapshot.FileCount} files ({FormatBytes(Snapshot.TotalBytes)})";
    }

    public CloudSaveWindow(CloudSaveSyncCoordinator cloud, GameSaveSnapshotService snapshots, Game game, GameCopy copy,
        string? prefix, GameCloudSaveConfig config)
    {
        (_cloud, _snapshots, _game, _copy, _prefix) = (cloud, snapshots, game, copy, prefix);
        _isEmulated = string.Equals(copy.Store, "Emulador", StringComparison.OrdinalIgnoreCase);

        AvaloniaXamlLoader.Load(this);
        Find<TextBlock>("GameTitle").Text = game.Title + " · " + GameCopy.StoreLabel(copy.Store);

        // Phase 0 fix: Emulated games keep a dedicated TargetFolderRoot sync destination completely separate
        // from Wine/Proton prefix fields so emulator saves are never mixed with Wine prefixes.
        Find<TextBlock>("SaveFolderLabel").Text = _isEmulated
            ? "Emulator local save folder"
            : "Local save folder (in Proton/Wine prefix or native path)";
        Find<TextBlock>("ModeBanner").Text = _isEmulated
            ? "Emulator folder sync mode · Syncs the emulator save directory with a dedicated TargetFolderRoot."
            : copy.Store switch
            {
                "Epic" => "Epic Games Cloud Saves (Legendary) · Prefix-isolated save synchronization.",
                "GOG" => "GOG Galaxy Cloud Saves (gogdl) · Prefix-isolated save synchronization.",
                _ => "Local folder synchronization."
            };

        Find<TextBox>("SaveFolder").Text = config.LocalPathOverride;
        var targetPanel = Find<StackPanel>("TargetFolderPanel");
        var targetBox = Find<TextBox>("TargetFolderBox");
        targetPanel.IsVisible = _isEmulated || config.Provider == CloudSaveProviderKind.LocalFolder || copy.Store is not ("Epic" or "GOG");
        targetBox.Text = config.TargetFolderRoot;

        var slotPanel = Find<StackPanel>("RemoteSlotPanel");
        var slot = Find<TextBox>("RemoteSlot");
        slot.Text = config.RemoteSlotName;
        slotPanel.IsVisible = !_isEmulated && copy.Store == "GOG";

        Find<CheckBox>("AutoSyncBeforeBox").IsChecked = config.AutoSyncBeforeLaunch;
        Find<CheckBox>("AutoSyncAfterBox").IsChecked = config.AutoSyncAfterExit;

        _actions = new[]
        {
            "BrowseButton", "BrowseTargetButton", "InspectButton", "UploadButton",
            "DownloadButton", "ReviewButton", "RestoreButton", "CloseButton"
        }.Select(Find<Button>).ToArray();

        Opened += async (_, _) => await RunAsync(async ct =>
        {
            await RefreshSnapshotsAsync(ct);
            if (!_closeRequested) Find<Button>("BrowseButton").Focus();
        });
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || !_busy) return;
        e.Cancel = true;
        _closeRequested = true;
        _closing.Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        var buttons = _actions.Where(button => button.IsEnabled && button.IsVisible).ToArray();
        if (buttons.Length == 0) return;
        var index = Array.FindIndex(buttons, button => button.IsFocused);
        switch (action)
        {
            case GamepadNavigationAction.Left or GamepadNavigationAction.Up:
                buttons[Math.Max(0, index - 1)].Focus();
                break;
            case GamepadNavigationAction.Right or GamepadNavigationAction.Down:
                buttons[Math.Min(buttons.Length - 1, index + 1)].Focus();
                break;
            case GamepadNavigationAction.Play when index >= 0:
                buttons[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private async void BrowseClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var existing = Find<TextBox>("SaveFolder").Text;
        string? start;
        if (_isEmulated)
        {
            // Never inspect Wine prefixes for emulated games!
            start = Directory.Exists(existing) ? existing
                : (!string.IsNullOrWhiteSpace(_prefix) && Directory.Exists(_prefix) ? _prefix : null);
        }
        else
        {
            var resolvedPrefixSave = _prefix is not null && !string.IsNullOrWhiteSpace(existing)
                ? WinePrefixManager.ResolveWindowsSavePathInPrefix(_prefix, existing)
                : (_prefix is not null ? WinePrefixManager.ResolveWindowsSavePathInPrefix(_prefix, @"%USERPROFILE%\Saved Games") : null);
            var windowsRoot = _prefix is null ? null : Path.Combine(WinePrefixManager.GetDriveCDirectory(_prefix), "users");
            start = Directory.Exists(existing) ? existing
                : (resolvedPrefixSave is not null && Directory.Exists(resolvedPrefixSave) ? resolvedPrefixSave : windowsRoot);
        }

        var initial = start is not null && Directory.Exists(start)
            ? await StorageProvider.TryGetFolderFromPathAsync(start) : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = _isEmulated ? "Choose the emulator save folder" : "Choose the game's save folder",
            SuggestedStartLocation = initial
        });
        if (!_closeRequested && folders.FirstOrDefault()?.TryGetLocalPath() is { } folder)
            Find<TextBox>("SaveFolder").Text = folder;
    });

    private async void BrowseTargetClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var existing = Find<TextBox>("TargetFolderBox").Text?.Trim();
        var initial = !string.IsNullOrWhiteSpace(existing) && Directory.Exists(existing)
            ? await StorageProvider.TryGetFolderFromPathAsync(existing) : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = "Choose sync destination folder root (TargetFolderRoot)",
            SuggestedStartLocation = initial
        });
        if (!_closeRequested && folders.FirstOrDefault()?.TryGetLocalPath() is { } folder)
            Find<TextBox>("TargetFolderBox").Text = folder;
    });

    private async Task SaveSettingsAsync(CancellationToken ct)
    {
        var folder = Find<TextBox>("SaveFolder").Text?.Trim() ?? "";
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Choose the game's absolute local save folder.");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        SavePathSafety.EnsureNoReparsePoints(folder);

        var provider = _isEmulated
            ? CloudSaveProviderKind.LocalFolder
            : _copy.Store switch
            {
                "Epic" => CloudSaveProviderKind.EpicLegendary,
                "GOG" => CloudSaveProviderKind.GogGogdl,
                _ => CloudSaveProviderKind.LocalFolder
            };

        var targetRoot = "";
        if (provider == CloudSaveProviderKind.LocalFolder)
        {
            targetRoot = Find<TextBox>("TargetFolderBox").Text?.Trim() ?? "";
            if (!Path.IsPathFullyQualified(targetRoot))
                throw new ArgumentException("Choose an absolute sync destination folder root (TargetFolderRoot).");
            targetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetRoot));
            SavePathSafety.EnsureNoReparsePoints(targetRoot);
            if (SavePathSafety.IsWithin(targetRoot, folder) || SavePathSafety.IsWithin(folder, targetRoot))
                throw new ArgumentException("The sync destination folder root cannot overlap the local save folder.");
        }

        var slot = provider == CloudSaveProviderKind.GogGogdl ? Find<TextBox>("RemoteSlot").Text?.Trim() ?? "" : "";
        if (slot.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            throw new ArgumentException("Use letters, numbers, hyphens or underscores for the GOG slot.");

        var autoBefore = Find<CheckBox>("AutoSyncBeforeBox").IsChecked == true;
        var autoAfter = Find<CheckBox>("AutoSyncAfterBox").IsChecked == true;

        var config = await _cloud.GetConfigAsync(_game.Id, ct);
        if (config.Provider == provider
            && config.LocalPathOverride == folder
            && config.TargetFolderRoot == targetRoot
            && config.RemoteSlotName == slot
            && config.AutoSyncBeforeLaunch == autoBefore
            && config.AutoSyncAfterExit == autoAfter)
            return;

        var updated = config with
        {
            Provider = provider,
            RemoteSlotName = slot,
            LocalPathOverride = folder,
            TargetFolderRoot = targetRoot,
            AutoSyncBeforeLaunch = autoBefore,
            AutoSyncAfterExit = autoAfter
        };
        await _cloud.SaveConfigAsync(updated, ct);
    }

    private async void InspectClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        await SaveSettingsAsync(ct);
        var comparison = await _cloud.InspectAsync(_game, _copy, ct);
        Status.Text = comparison.Summary + Environment.NewLine
            + $"Local: {comparison.Local.FileCount} files ({FormatBytes(comparison.Local.TotalBytes)}) · Remote: {comparison.Remote.FileCount} files ({FormatBytes(comparison.Remote.TotalBytes)})";

        if (comparison.State == CloudSaveComparisonState.Conflict && !_closeRequested)
        {
            await PromptAndResolveConflictAsync(comparison, ct);
        }
    });

    private async Task PromptAndResolveConflictAsync(CloudSaveComparison comparison, CancellationToken ct)
    {
        var details = comparison.DifferingRelativePaths.Count == 0
            ? comparison.Summary
            : comparison.Summary + Environment.NewLine + Environment.NewLine
              + "Differing files:" + Environment.NewLine
              + string.Join(Environment.NewLine, comparison.DifferingRelativePaths.Take(25));

        var dialog = new GameSaveConflictWindow(
            _game.Title,
            details,
            comparison.Local.LatestModifiedUtc,
            comparison.Remote.LatestModifiedUtc);
        var choice = await dialog.ShowDialog<SaveConflictResolution>(this);
        if (_closeRequested || choice == SaveConflictResolution.Cancel) return;

        if (choice == SaveConflictResolution.KeepBothSnapshot)
        {
            Status.Text = "Creating safety snapshot before downloading cloud saves…";
            try { await _snapshots.CreateAsync(_game.Id, cancellationToken: ct); }
            catch (InvalidOperationException) { }
            var result = await _cloud.SyncWithResolutionAsync(_game, CloudSaveResolution.UseRemoteDownload, _copy, ct: ct);
            Status.Text = "Snapshot created. " + result.Summary;
            await RefreshSnapshotsAsync(ct);
        }
        else if (choice == SaveConflictResolution.KeepLocal)
        {
            var result = await _cloud.SyncWithResolutionAsync(_game, CloudSaveResolution.KeepLocalUpload, _copy, ct: ct);
            Status.Text = result.Summary;
            await RefreshSnapshotsAsync(ct);
        }
        else if (choice == SaveConflictResolution.UseCloud)
        {
            var result = await _cloud.SyncWithResolutionAsync(_game, CloudSaveResolution.UseRemoteDownload, _copy, ct: ct);
            Status.Text = result.Summary;
            await RefreshSnapshotsAsync(ct);
        }
    }

    private async void UploadClicked(object? sender, RoutedEventArgs e) => await SyncAsync(CloudSaveResolution.KeepLocalUpload);
    private async void DownloadClicked(object? sender, RoutedEventArgs e) => await SyncAsync(CloudSaveResolution.UseRemoteDownload);

    private Task SyncAsync(CloudSaveResolution resolution) => RunAsync(async ct =>
    {
        await SaveSettingsAsync(ct);
        var comparison = await _cloud.InspectAsync(_game, _copy, ct);
        if (comparison.State is CloudSaveComparisonState.Unavailable or CloudSaveComparisonState.NotConfigured
            || (resolution == CloudSaveResolution.KeepLocalUpload && comparison.Local.FileCount == 0))
        {
            Status.Text = comparison.Local.FileCount == 0 && resolution == CloudSaveResolution.KeepLocalUpload
                ? "There are no local saves to upload." : comparison.Summary;
            return;
        }
        if (comparison.State == CloudSaveComparisonState.Conflict)
        {
            await PromptAndResolveConflictAsync(comparison, ct);
            return;
        }
        Status.Text = "Synchronizing saves…";
        var result = await _cloud.SyncWithResolutionAsync(_game, resolution, _copy, ct: ct);
        Status.Text = result.Summary;
        await RefreshSnapshotsAsync(ct);
    });

    private async Task RefreshSnapshotsAsync(CancellationToken ct)
    {
        var items = (await _snapshots.ListAsync(_game.Id, ct)).Where(snapshot => snapshot.IsComplete)
            .Select(snapshot => new SnapshotChoice(snapshot)).ToArray();
        var list = Find<ComboBox>("SnapshotsBox");
        list.ItemsSource = items;
        if (items.Length > 0) list.SelectedIndex = 0;
    }

    private void SnapshotSelected(object? sender, SelectionChangedEventArgs e)
    {
        _review = null;
        UpdateButtons();
    }

    private async void ReviewClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Find<ComboBox>("SnapshotsBox").SelectedItem is not SnapshotChoice choice) return;
        _review = await _snapshots.PreviewRestoreAsync(_game.Id, choice.Snapshot.SnapshotId, ct);
        var changes = _review.Changes.Where(change => change.Kind != GameSaveRestoreChangeKind.Unchanged).ToArray();
        Status.Text = changes.Length == 0 ? "These files already match the backup."
            : $"{changes.Length} files to restore." + Environment.NewLine
                + string.Join(Environment.NewLine, changes.Take(12).Select(change => $"{change.Kind} · {change.RelativePath}"));
    });

    private async void RestoreClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_review is not { } review) return;
        _review = null;
        var result = await _snapshots.RestoreAsync(review, ct);
        Status.Text = $"Restored {result.RestoredFiles} files.";
        await RefreshSnapshotsAsync(ct);
    });

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try { await action(_closing.Token); }
        catch (OperationCanceledException) when (_closeRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Cloud saves", $"Operation failed ({error.GetType().Name}).");
            if (!_closeRequested) Status.Text = error is ArgumentException or IOException or InvalidOperationException
                ? error.Message : "The save operation failed.";
        }
        finally
        {
            _busy = false;
            if (_closeRequested) Close();
            else UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        if (_actions is null) return;
        foreach (var button in _actions[..^1]) button.IsEnabled = !_busy;
        Find<ComboBox>("SnapshotsBox").IsEnabled = !_busy;
        Find<Button>("ReviewButton").IsEnabled = !_busy && Find<ComboBox>("SnapshotsBox").SelectedItem is SnapshotChoice;
        Find<Button>("RestoreButton").IsEnabled = !_busy && _review is not null;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double v = Math.Max(0, bytes);
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.#} {units[u]}";
    }

    private TextBlock Status => Find<TextBlock>("StatusText");
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
