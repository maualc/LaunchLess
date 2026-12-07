using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Win32;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public sealed partial class GameSaveManagerWindow
{
    private readonly ComboBox _cloudProviderBox = new() { MinHeight = 36, Margin = new Thickness(0, 4, 0, 8), DisplayMemberPath = "Label", SelectedValuePath = "Value" };
    private readonly TextBox _cloudTargetFolderBox = new() { MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox _cloudSlotBox = new() { MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 8) };
    private readonly CheckBox _cloudAutoBefore = new() { Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _cloudAutoAfter = new() { Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBlock _cloudStatusText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private readonly StackPanel _cloudHistoryHost = new() { Margin = new Thickness(0, 4, 0, 0) };
    private StackPanel? _cloudFolderRowContainer;
    private StackPanel? _cloudSlotContainer;
    private GameCloudSaveConfig? _currentCloudConfig;

    private UIElement BuildCloudSyncPanel()
    {
        var panel = new StackPanel();
        panel.Children.Add(Heading("CloudSaveSectionHeading"));
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("CloudSaveSectionExplanation"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8)
        });

        var providers = new List<object>
        {
            new { Value = CloudSaveProviderKind.None, Label = LocalizationService.TranslateKey("CloudSaveProviderNone") },
            new { Value = CloudSaveProviderKind.LocalFolder, Label = LocalizationService.TranslateKey("CloudSaveProviderLocalFolder") }
        };
        if (_game.Copies.Any(c => c.Store == "Epic" && !c.IsRetired))
            providers.Add(new { Value = CloudSaveProviderKind.EpicLegendary, Label = LocalizationService.TranslateKey("CloudSaveProviderEpic") });
        if (_game.Copies.Any(c => c.Store == "GOG" && !c.IsRetired))
            providers.Add(new { Value = CloudSaveProviderKind.GogGogdl, Label = LocalizationService.TranslateKey("CloudSaveProviderGog") });

        _cloudProviderBox.ItemsSource = providers;
        _cloudProviderBox.SelectedValue = CloudSaveProviderKind.None;
        _cloudProviderBox.SelectionChanged += (_, _) => UpdateCloudSyncFieldVisibility();
        AutomationProperties.SetName(_cloudProviderBox, LocalizationService.TranslateKey("CloudSaveProviderLabel"));
        panel.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("CloudSaveProviderLabel"), Margin = new Thickness(0, 2, 0, 2) });
        panel.Children.Add(_cloudProviderBox);

        _cloudFolderRowContainer = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
        _cloudFolderRowContainer.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("CloudSaveTargetFolderLabel"), Margin = new Thickness(0, 0, 0, 4) });
        var folderGrid = new Grid();
        folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        folderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _cloudTargetFolderBox.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _cloudTargetFolderBox.SetResourceReference(ForegroundProperty, "TextBrush");
        _cloudTargetFolderBox.Margin = new Thickness(0, 0, 6, 0);
        var browseFolderBtn = CreateButton("CloudSaveBrowseFolder", () =>
        {
            var picker = new OpenFolderDialog { Title = LocalizationService.TranslateKey("CloudSaveTargetFolderLabel") };
            if (Directory.Exists(_cloudTargetFolderBox.Text)) picker.InitialDirectory = _cloudTargetFolderBox.Text;
            if (picker.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(picker.FolderName))
                _cloudTargetFolderBox.Text = picker.FolderName;
            return Task.CompletedTask;
        });
        browseFolderBtn.Margin = new Thickness(0);
        browseFolderBtn.MinWidth = 90;
        folderGrid.Children.Add(_cloudTargetFolderBox);
        Grid.SetColumn(browseFolderBtn, 1);
        folderGrid.Children.Add(browseFolderBtn);
        _cloudFolderRowContainer.Children.Add(folderGrid);
        panel.Children.Add(_cloudFolderRowContainer);

        _cloudSlotContainer = new StackPanel();
        _cloudSlotContainer.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("CloudSaveRemoteSlotLabel"), Margin = new Thickness(0, 0, 0, 2) });
        _cloudSlotBox.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _cloudSlotBox.SetResourceReference(ForegroundProperty, "TextBrush");
        _cloudSlotContainer.Children.Add(_cloudSlotBox);
        panel.Children.Add(_cloudSlotContainer);

        _cloudAutoBefore.Content = LocalizationService.TranslateKey("CloudSaveAutoBeforeLaunch");
        _cloudAutoAfter.Content = LocalizationService.TranslateKey("CloudSaveAutoAfterExit");
        panel.Children.Add(_cloudAutoBefore);
        panel.Children.Add(_cloudAutoAfter);

        var buttons = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        buttons.Children.Add(CreateButton("CloudSaveSaveConfig", SaveCloudConfigAsync));
        buttons.Children.Add(CreateButton("CloudSaveCheckStatus", CheckCloudStatusAsync));
        buttons.Children.Add(CreateButton("CloudSaveSyncNow", SyncCloudNowAsync, primary: true));
        buttons.Children.Add(CreateButton("CloudSaveExportZip", ExportPortableSaveZipAsync));
        buttons.Children.Add(CreateButton("CloudSaveImportZip", ImportPortableSaveZipAsync));
        panel.Children.Add(buttons);

        _cloudStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(_cloudStatusText);
        panel.Children.Add(_cloudHistoryHost);

        UpdateCloudSyncFieldVisibility();

        var border = new Border { Child = panel, Padding = new Thickness(12), Margin = new Thickness(0, 12, 0, 0), CornerRadius = new CornerRadius(5) };
        border.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        return border;
    }

    private void UpdateCloudSyncFieldVisibility()
    {
        var provider = _cloudProviderBox.SelectedValue is CloudSaveProviderKind p ? p : CloudSaveProviderKind.None;
        if (_cloudFolderRowContainer is not null)
            _cloudFolderRowContainer.Visibility = provider == CloudSaveProviderKind.LocalFolder ? Visibility.Visible : Visibility.Collapsed;
        if (_cloudSlotContainer is not null)
            _cloudSlotContainer.Visibility = provider == CloudSaveProviderKind.GogGogdl ? Visibility.Visible : Visibility.Collapsed;
        _cloudAutoBefore.IsEnabled = provider != CloudSaveProviderKind.None;
        _cloudAutoAfter.IsEnabled = provider != CloudSaveProviderKind.None;
    }

    private async Task ReloadCloudSyncAsync()
    {
        var ct = GetOperationToken();
        var config = await _store.GetGameCloudSaveConfigAsync(_game.Id, ct);
        if (_isClosed) return;
        _currentCloudConfig = config;
        _cloudProviderBox.SelectedValue = config.Provider;
        if (_cloudProviderBox.SelectedValue is null) _cloudProviderBox.SelectedValue = CloudSaveProviderKind.None;
        _cloudTargetFolderBox.Text = config.TargetFolderRoot;
        _cloudSlotBox.Text = config.RemoteSlotName;
        _cloudAutoBefore.IsChecked = config.AutoSyncBeforeLaunch;
        _cloudAutoAfter.IsChecked = config.AutoSyncAfterExit;
        UpdateCloudSyncFieldVisibility();

        _cloudStatusText.Text = string.IsNullOrWhiteSpace(config.LastSyncSummary)
            ? LocalizationService.TranslateKey(config.Provider == CloudSaveProviderKind.None ? "CloudSaveDisabledSummary" : "CloudSaveReadyToCheck")
            : config.LastSyncSummary;

        var history = await _store.GetGameCloudSaveHistoryAsync(_game.Id, limit: 5, ct);
        if (_isClosed) return;
        _cloudHistoryHost.Children.Clear();
        foreach (var entry in history)
        {
            var line = new TextBlock
            {
                Text = $"[{entry.TimestampUtc.ToLocalTime():g}] {entry.Direction} ({entry.ResultState}) · {entry.Summary}",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 1)
            };
            line.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _cloudHistoryHost.Children.Add(line);
        }
    }

    private async Task SaveCloudConfigAsync()
    {
        var ct = GetOperationToken();
        var provider = _cloudProviderBox.SelectedValue is CloudSaveProviderKind p ? p : CloudSaveProviderKind.None;
        var targetFolder = _cloudTargetFolderBox.Text.Trim();
        var slotName = _cloudSlotBox.Text.Trim();
        var baseConfig = await _store.GetGameCloudSaveConfigAsync(_game.Id, ct);
        var destinationChanged = baseConfig.Provider != provider
            || !string.Equals(baseConfig.TargetFolderRoot, targetFolder, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(baseConfig.RemoteSlotName, slotName, StringComparison.OrdinalIgnoreCase);
        var updated = baseConfig with
        {
            Provider = provider,
            TargetFolderRoot = targetFolder,
            RemoteSlotName = slotName,
            AutoSyncBeforeLaunch = provider != CloudSaveProviderKind.None && _cloudAutoBefore.IsChecked == true,
            AutoSyncAfterExit = provider != CloudSaveProviderKind.None && _cloudAutoAfter.IsChecked == true,
            LastSyncedAtUtc = destinationChanged ? null : baseConfig.LastSyncedAtUtc,
            LastRemoteTimestampUnix = destinationChanged ? null : baseConfig.LastRemoteTimestampUnix,
            LastBaseManifestHash = destinationChanged ? null : baseConfig.LastBaseManifestHash,
            LastSyncState = destinationChanged ? "Idle" : baseConfig.LastSyncState,
            LastSyncSummary = destinationChanged ? "" : baseConfig.LastSyncSummary
        };
        await _store.SaveGameCloudSaveConfigAsync(updated, ct);
        if (_isClosed) return;
        _currentCloudConfig = updated;
        _cloudStatusText.Text = LocalizationService.TranslateKey("CloudSaveConfigSaved");
    }

    private async Task CheckCloudStatusAsync()
    {
        if (_cloudSync is null)
            throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveServiceUnavailable"));
        var ct = GetOperationToken();
        await SaveCloudConfigAsync();
        if (_isClosed) return;
        var comparison = await Task.Run(() => _cloudSync.InspectAsync(_game, ct: ct), ct);
        if (_isClosed) return;
        _cloudStatusText.Text = comparison.Summary;
    }

    private async Task SyncCloudNowAsync()
    {
        if (_cloudSync is null)
            throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveServiceUnavailable"));
        if (_isGameActive())
            throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));

        var ct = GetOperationToken();
        await SaveCloudConfigAsync();
        if (_isClosed) return;
        var comparison = await Task.Run(() => _cloudSync.InspectAsync(_game, ct: ct), ct);
        if (_isClosed) return;
        if (comparison.State is CloudSaveComparisonState.NotConfigured or CloudSaveComparisonState.Unavailable)
        {
            _cloudStatusText.Text = comparison.Summary;
            return;
        }
        if (comparison.State == CloudSaveComparisonState.UpToDate)
        {
            _cloudStatusText.Text = comparison.Summary;
            return;
        }

        CloudSaveResolution resolution;
        if (comparison.State == CloudSaveComparisonState.Conflict)
        {
            var conflictDialog = new GameSaveConflictWindow(this, _game.Title, comparison);
            conflictDialog.ShowDialog();
            if (_isClosed) return;
            resolution = conflictDialog.Resolution;
        }
        else if (comparison.State == CloudSaveComparisonState.UploadNeeded)
        {
            resolution = CloudSaveResolution.KeepLocalUpload;
        }
        else
        {
            resolution = CloudSaveResolution.UseRemoteDownload;
        }

        var result = await Task.Run(() => _cloudSync.SyncWithResolutionAsync(_game, resolution, ct: ct), ct);
        if (_isClosed) return;
        _cloudStatusText.Text = result.Summary;
        _status.Text = result.Summary;
        await ReloadAsync();
    }

    private async Task ExportPortableSaveZipAsync()
    {
        if (_cloudSync is null)
            throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveServiceUnavailable"));
        var ct = GetOperationToken();
        var dialog = new SaveFileDialog
        {
            Title = LocalizationService.TranslateKey("CloudSaveExportZip"),
            Filter = "ZIP archive|*.zip",
            FileName = $"{SanitizeFileName(_game.Title)}-saves.zip"
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName) || _isClosed) return;
        await Task.Run(() => _cloudSync.ExportPortableZipAsync(_game, dialog.FileName, ct), ct);
        if (_isClosed) return;
        _cloudStatusText.Text = LocalizationService.FormatKey("CloudSaveZipExportedSummary", Path.GetFileName(dialog.FileName));
        await ReloadCloudSyncAsync();
    }

    private async Task ImportPortableSaveZipAsync()
    {
        if (_cloudSync is null)
            throw new InvalidOperationException(LocalizationService.TranslateKey("CloudSaveServiceUnavailable"));
        var ct = GetOperationToken();
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.TranslateKey("CloudSaveImportZip"),
            Filter = "ZIP archive|*.zip",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName) || _isClosed) return;
        var (count, _) = await Task.Run(() => _cloudSync.ImportPortableZipAsync(_game, dialog.FileName, ct), ct);
        if (_isClosed) return;
        _cloudStatusText.Text = LocalizationService.FormatKey("CloudSaveZipImportedSummary", count, Path.GetFileName(dialog.FileName));
        await ReloadAsync();
    }

    private static string SanitizeFileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((title ?? "game").Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "game" : cleaned;
    }
}
