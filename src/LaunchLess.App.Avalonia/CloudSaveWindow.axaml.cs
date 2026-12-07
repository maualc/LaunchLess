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
    private readonly CancellationTokenSource _closing = new();
    private readonly Button[] _actions;
    private GameSaveRestorePreview? _review;
    private bool _busy;
    private bool _closeRequested;

    private sealed record SnapshotChoice(GameSaveSnapshotInfo Snapshot)
    {
        public override string ToString() => $"{Snapshot.CreatedAtUtc?.ToLocalTime():g} · {Snapshot.FileCount} files";
    }

    public CloudSaveWindow(CloudSaveSyncCoordinator cloud, GameSaveSnapshotService snapshots, Game game, GameCopy copy,
        string? prefix, GameCloudSaveConfig config)
    {
        (_cloud, _snapshots, _game, _copy, _prefix) = (cloud, snapshots, game, copy, prefix);
        AvaloniaXamlLoader.Load(this);
        Find<TextBlock>("GameTitle").Text = game.Title + " · " + GameCopy.StoreLabel(copy.Store);
        Find<TextBox>("SaveFolder").Text = config.LocalPathOverride;
        var slot = Find<TextBox>("RemoteSlot");
        slot.Text = config.RemoteSlotName;
        slot.IsVisible = copy.Store == "GOG";
        _actions = new[] { "BrowseButton", "InspectButton", "UploadButton", "DownloadButton", "ReviewButton", "RestoreButton", "CloseButton" }
            .Select(Find<Button>).ToArray();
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
        var buttons = _actions.Where(button => button.IsEnabled).ToArray();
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
        var resolvedPrefixSave = _prefix is not null && !string.IsNullOrWhiteSpace(existing)
            ? WinePrefixManager.ResolveWindowsSavePathInPrefix(_prefix, existing)
            : (_prefix is not null ? WinePrefixManager.ResolveWindowsSavePathInPrefix(_prefix, @"%USERPROFILE%\Saved Games") : null);
        var windowsRoot = _prefix is null ? null : Path.Combine(WinePrefixManager.GetDriveCDirectory(_prefix), "users");
        var start = Directory.Exists(existing) ? existing
            : (resolvedPrefixSave is not null && Directory.Exists(resolvedPrefixSave) ? resolvedPrefixSave : windowsRoot);
        var initial = start is not null && Directory.Exists(start)
            ? await StorageProvider.TryGetFolderFromPathAsync(start) : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose the game's save folder", SuggestedStartLocation = initial });
        if (!_closeRequested && folders.FirstOrDefault()?.TryGetLocalPath() is { } folder)
            Find<TextBox>("SaveFolder").Text = folder;
    });

    private async Task SaveSettingsAsync(CancellationToken ct)
    {
        var folder = Find<TextBox>("SaveFolder").Text?.Trim() ?? "";
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Choose the game's absolute save folder.");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        SavePathSafety.EnsureNoReparsePoints(folder);
        var slot = _copy.Store == "GOG" ? Find<TextBox>("RemoteSlot").Text?.Trim() ?? "" : "";
        if (slot.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            throw new ArgumentException("Use letters, numbers, hyphens or underscores for the GOG slot.");
        var provider = _copy.Store switch
        {
            "Epic" => CloudSaveProviderKind.EpicLegendary,
            "GOG" => CloudSaveProviderKind.GogGogdl,
            _ => CloudSaveProviderKind.LocalFolder
        };
        var config = await _cloud.GetConfigAsync(_game.Id, ct);
        if (config.Provider == provider && config.LocalPathOverride == folder && config.RemoteSlotName == slot) return;
        await _cloud.SaveConfigAsync(new(_game.Id, provider, RemoteSlotName: slot, LocalPathOverride: folder), ct);
    }

    private async void InspectClicked(object? sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        await SaveSettingsAsync(ct);
        var comparison = await _cloud.InspectAsync(_game, _copy, ct);
        Status.Text = comparison.Summary + Environment.NewLine + $"{comparison.Local.FileCount} local files";
    });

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

    private TextBlock Status => Find<TextBlock>("StatusText");
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
