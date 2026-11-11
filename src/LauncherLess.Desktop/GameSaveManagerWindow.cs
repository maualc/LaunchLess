using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.SaveGames;
using Microsoft.Win32;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LauncherLess.Desktop;

public sealed class GameSaveManagerWindow : Window
{
    private sealed record SnapshotRow(GameSaveSnapshotInfo Snapshot, string Label);

    private readonly LibraryStore _store;
    private readonly GameSaveSnapshotService _snapshots;
    private readonly LudusaviToolService _ludusavi;
    private readonly Game _game;
    private readonly Func<bool> _isGameActive;
    private readonly ListBox _targets = new() { MinHeight = 100, MaxHeight = 170 };
    private readonly ListBox _snapshotList = new() { MinHeight = 100 };
    private readonly CheckBox _automatic = new() { VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ComboBox _retention = new() { Width = 100, MinHeight = 36, IsTextSearchEnabled = true };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MinHeight = 24 };
    private readonly TextBlock _recoveryNotice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBox _ludusaviGameName = new() { MinHeight = 38, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly CheckBox _ludusaviRegistryConsent = new() { MinHeight = 48 };
    private readonly TextBlock _ludusaviStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 0), MinHeight = 36 };
    private readonly List<Button> _actionButtons = [];
    private readonly Button _backupButton;
    private readonly Button _restoreButton;
    private readonly Button _recoveryButton;
    private Button? _ludusaviInstallButton;
    private Button? _ludusaviManifestButton;
    private Button? _ludusaviFindButton;
    private Button? _ludusaviBackupButton;
    private Button? _removeButton;
    private bool _pendingRecovery;
    private bool _isBusy;
    private readonly CancellationTokenSource _operationCancellation = new();

    public GameSaveManagerWindow(Window owner, LibraryStore store, GameSaveSnapshotService snapshots,
        LudusaviToolService ludusavi, Game game, Func<bool> isGameActive)
    {
        Owner = owner;
        _store = store;
        _snapshots = snapshots;
        _ludusavi = ludusavi;
        _game = game;
        _isGameActive = isGameActive;
        _ludusaviGameName.Text = game.Title;
        _ludusaviRegistryConsent.Content = new TextBlock
        {
            Text = LocalizationService.TranslateKey("GameSaveLudusaviRegistryConsent"),
            TextWrapping = TextWrapping.Wrap
        };
        Title = LocalizationService.FormatKey("GameSaveWindowTitle", game.Title);
        Width = 940;
        Height = 690;
        MinWidth = 690;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        _backupButton = CreateButton("GameSaveBackupNow", CreateSnapshotAsync, primary: true);
        _restoreButton = CreateButton("GameSaveRestore", RestoreSelectedAsync);
        _recoveryButton = CreateButton("GameSaveRecoverPrevious", RecoverInterruptedAsync, primary: true);
        _recoveryButton.Visibility = Visibility.Collapsed;
        _retention.ItemsSource = Enumerable.Range(1, 100).ToArray();
        _snapshotList.SelectionChanged += (_, _) => UpdateActionAvailability();
        _targets.SelectionChanged += (_, _) => UpdateActionAvailability();
        _snapshots.AutomaticBackupStatusChanged += AutomaticBackupStatusChanged;
        Closed += (_, _) =>
        {
            _snapshots.AutomaticBackupStatusChanged -= AutomaticBackupStatusChanged;
            _operationCancellation.Cancel();
            _operationCancellation.Dispose();
        };
        Content = BuildContent();
        ApplyOwnerAppearance(this, owner);
        Loaded += async (_, _) => await ReloadAsync();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    internal static void ApplyOwnerAppearance(Window window, Window owner)
    {
        if (owner is ControllerWindow consoleOwner) consoleOwner.ApplyPopupAppearance(window);
        else DesktopAccessibilityService.ApplyToSecondaryWindow(window, owner);
    }

    private UIElement BuildContent()
    {
        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var close = new Button { Content = "×", Width = 42, Height = 38, IsCancel = true };
        close.SetResourceReference(StyleProperty, "CloseWindowButton");
        close.Click += (_, _) => Close();
        AutomationProperties.SetName(close, LocalizationService.TranslateKey("CloseWindowLabel"));
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(new TextBlock
        {
            Text = Title,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove();
        };
        root.Children.Add(header);

        var explanation = new TextBlock
        {
            Text = LocalizationService.TranslateKey("GameSaveManagerExplanation"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(explanation, 1);
        root.Children.Add(explanation);

        _recoveryNotice.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        Grid.SetRow(_recoveryNotice, 2);
        root.Children.Add(_recoveryNotice);

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        Grid.SetRow(columns, 3);
        root.Children.Add(columns);

        var folderPanel = new StackPanel();
        folderPanel.Children.Add(Heading("GameSaveFoldersHeading"));
        folderPanel.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("GameSaveFoldersExplanation"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8)
        });
        _targets.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _targets.SetResourceReference(ForegroundProperty, "TextBrush");
        _targets.SetResourceReference(BorderBrushProperty, "LineBrush");
        _targets.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ScrollViewer.SetHorizontalScrollBarVisibility(_targets, ScrollBarVisibility.Disabled);
        _targets.ItemTemplate = (DataTemplate)System.Windows.Markup.XamlReader.Parse(
            "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TextBlock Text=\"{Binding}\" TextWrapping=\"Wrap\" Margin=\"4\" /></DataTemplate>");
        AutomationProperties.SetName(_targets, LocalizationService.TranslateKey("GameSaveFoldersHeading"));
        folderPanel.Children.Add(_targets);
        var folderButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 12) };
        folderButtons.Children.Add(CreateButton("GameSaveAddFolder", AddFolderAsync));
        _removeButton = CreateButton("GameSaveRemoveFolder", RemoveFolderAsync);
        folderButtons.Children.Add(_removeButton);
        folderPanel.Children.Add(folderButtons);

        var policy = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(5) };
        policy.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        policy.Child = BuildBackupPolicy();
        folderPanel.Children.Add(policy);
        folderPanel.Children.Add(BuildLudusaviPanel());
        var folderScroll = new ScrollViewer
        {
            Content = folderPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(folderScroll, 0);
        columns.Children.Add(folderScroll);

        var snapshotsPanel = new Grid();
        snapshotsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        snapshotsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        snapshotsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        snapshotsPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        snapshotsPanel.Children.Add(Heading("GameSaveSnapshotsHeading"));
        var snapshotExplanation = new TextBlock
        {
            Text = LocalizationService.TranslateKey("GameSaveSnapshotsExplanation"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8)
        };
        Grid.SetRow(snapshotExplanation, 1);
        snapshotsPanel.Children.Add(snapshotExplanation);
        _snapshotList.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _snapshotList.SetResourceReference(ForegroundProperty, "TextBrush");
        _snapshotList.SetResourceReference(BorderBrushProperty, "LineBrush");
        _snapshotList.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        ScrollViewer.SetHorizontalScrollBarVisibility(_snapshotList, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(_snapshotList, LocalizationService.TranslateKey("GameSaveSnapshotsHeading"));
        _snapshotList.SelectionMode = SelectionMode.Single;
        _snapshotList.ItemTemplate = (DataTemplate)System.Windows.Markup.XamlReader.Parse(
            "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TextBlock Text=\"{Binding Label}\" TextWrapping=\"Wrap\" Margin=\"4\" /></DataTemplate>");
        Grid.SetRow(_snapshotList, 2);
        snapshotsPanel.Children.Add(_snapshotList);
        var snapshotButtons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        snapshotButtons.Children.Add(_backupButton);
        snapshotButtons.Children.Add(_restoreButton);
        snapshotButtons.Children.Add(_recoveryButton);
        Grid.SetRow(snapshotButtons, 3);
        snapshotsPanel.Children.Add(snapshotButtons);
        Grid.SetColumn(snapshotsPanel, 2);
        columns.Children.Add(snapshotsPanel);

        var footer = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        footer.Children.Add(_status);
        var closeFooter = CreateButton("CloseWindowLabel", () => { Close(); return Task.CompletedTask; });
        closeFooter.HorizontalAlignment = HorizontalAlignment.Right;
        closeFooter.MinWidth = 115;
        footer.Children.Add(closeFooter);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);
        return root;
    }

    private UIElement BuildBackupPolicy()
    {
        var panel = new StackPanel();
        panel.Children.Add(Heading("GameSaveAutomaticHeading"));
        _automatic.Content = LocalizationService.TranslateKey("GameSaveAutomaticDescription");
        _automatic.Margin = new Thickness(0, 8, 0, 8);
        _automatic.MinHeight = 40;
        AutomationProperties.SetName(_automatic, LocalizationService.TranslateKey("GameSaveAutomaticDescription"));
        panel.Children.Add(_automatic);
        var retention = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var retentionLabel = new TextBlock
        {
            Text = LocalizationService.TranslateKey("GameSaveRetentionLabel"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        AutomationProperties.SetName(_retention, LocalizationService.TranslateKey("GameSaveRetentionLabel"));
        retention.Children.Add(retentionLabel);
        DockPanel.SetDock(_retention, Dock.Right);
        retention.Children.Add(_retention);
        panel.Children.Add(retention);
        panel.Children.Add(CreateButton("GameSaveSettingsSave", SaveSettingsAsync));
        return panel;
    }

    private UIElement BuildLudusaviPanel()
    {
        var panel = new StackPanel();
        panel.Children.Add(Heading("GameSaveLudusaviHeading"));
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("GameSaveLudusaviExplanation"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8)
        });
        _ludusaviGameName.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _ludusaviGameName.SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(_ludusaviGameName, LocalizationService.TranslateKey("GameSaveLudusaviGameName"));
        panel.Children.Add(_ludusaviGameName);
        _ludusaviRegistryConsent.Margin = new Thickness(0, 8, 0, 8);
        AutomationProperties.SetName(_ludusaviRegistryConsent, LocalizationService.TranslateKey("GameSaveLudusaviRegistryConsent"));
        panel.Children.Add(_ludusaviRegistryConsent);
        var buttons = new WrapPanel();
        _ludusaviInstallButton = CreateButton("GameSaveLudusaviInstall", InstallLudusaviAsync, primary: true);
        _ludusaviManifestButton = CreateButton("GameSaveLudusaviUpdateManifest", UpdateLudusaviManifestAsync);
        _ludusaviFindButton = CreateButton("GameSaveLudusaviFind", FindLudusaviCandidatesAsync);
        _ludusaviBackupButton = CreateButton("GameSaveLudusaviBackup", PreviewAndBackupWithLudusaviAsync, primary: true);
        buttons.Children.Add(_ludusaviInstallButton);
        buttons.Children.Add(_ludusaviManifestButton);
        buttons.Children.Add(_ludusaviFindButton);
        buttons.Children.Add(_ludusaviBackupButton);
        panel.Children.Add(buttons);
        _ludusaviStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(_ludusaviStatus);
        var border = new Border { Child = panel, Padding = new Thickness(12), Margin = new Thickness(0, 12, 0, 12), CornerRadius = new CornerRadius(5) };
        border.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        return border;
    }

    private static TextBlock Heading(string key)
    {
        var heading = new TextBlock
        {
            Text = LocalizationService.TranslateKey(key),
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        return heading;
    }

    private Button CreateButton(string key, Func<Task> action, bool primary = false)
    {
        var button = new Button
        {
            Content = LocalizationService.TranslateKey(key),
            Tag = key,
            MinHeight = 38,
            MinWidth = 112,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 7, 6),
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        button.Click += async (_, _) => await RunActionAsync(action);
        AutomationProperties.SetName(button, button.Content?.ToString() ?? "");
        _actionButtons.Add(button);
        return button;
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        try
        {
            SetBusy(true);
            await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            DialogService.Show(this, LocalizationService.Translate(error.Message),
                Title, AppDialogButtons.OK, AppDialogKind.Warning);
        }
        finally { if (IsVisible) SetBusy(false); }
    }

    private async Task ReloadAsync()
    {
        try
        {
            var targets = await _store.GetGameSaveTargetsAsync(_game.Id);
            var settings = await _store.GetGameSaveSettingsAsync(_game.Id);
            var snapshots = await _snapshots.ListAsync(_game.Id);
            var recovery = await _snapshots.GetRecoveryPreviewAsync(_game.Id);
            _targets.ItemsSource = targets.Select(target => target.RootPath).ToArray();
            _automatic.IsChecked = settings.AutoBackup;
            _retention.SelectedItem = settings.RetentionCount;
            _snapshotList.ItemsSource = snapshots.Select(snapshot => new SnapshotRow(snapshot,
                FormatSnapshotRow(snapshot))).ToArray();
            _pendingRecovery = recovery is not null;
            _recoveryNotice.Visibility = _pendingRecovery ? Visibility.Visible : Visibility.Collapsed;
            _recoveryNotice.Text = recovery is null
                ? ""
                : LocalizationService.FormatKey("GameSaveInterruptedNotice", recovery.Changes.Count(change => change.Kind != GameSaveRestoreChangeKind.Unchanged));
            _recoveryButton.Visibility = _pendingRecovery ? Visibility.Visible : Visibility.Collapsed;
            _status.Text = FormatAutomaticStatus(_snapshots.LastAutomaticBackupStatus);
            _ludusaviStatus.Text = _ludusavi.IsInstalled
                ? LocalizationService.FormatKey("GameSaveLudusaviInstalled", LudusaviToolService.PinnedVersion)
                : LocalizationService.TranslateKey("GameSaveLudusaviNotInstalled");
            UpdateActionAvailability();
        }
        catch (Exception error)
        {
            _status.Text = LocalizationService.Translate(error.Message);
        }
    }

    private static string FormatSnapshotRow(GameSaveSnapshotInfo snapshot)
    {
        var time = snapshot.CreatedAtUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            ?? LocalizationService.TranslateKey("GameSaveSnapshotUnknownDate");
        var state = !snapshot.IsComplete
            ? LocalizationService.TranslateKey("GameSaveSnapshotCorrupt")
            : snapshot.PotentiallyInconsistent
                ? LocalizationService.TranslateKey("GameSaveSnapshotInconsistent")
                : snapshot.IsRecoveryCopy
                    ? LocalizationService.TranslateKey("GameSaveRecoveryCopy")
                    : LocalizationService.TranslateKey("GameSaveSnapshotReady");
        return LocalizationService.FormatKey("GameSaveSnapshotRow", time, snapshot.FileCount,
            FormatBytes(snapshot.TotalBytes), state);
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => LocalizationService.FormatKey("GameSaveBytes", bytes),
        < 1024 * 1024 => LocalizationService.FormatKey("GameSaveKilobytes", bytes / 1024d),
        < 1024L * 1024 * 1024 => LocalizationService.FormatKey("GameSaveMegabytes", bytes / (1024d * 1024)),
        _ => LocalizationService.FormatKey("GameSaveGigabytes", bytes / (1024d * 1024 * 1024))
    };

    private static string FormatAutomaticStatus(GameSaveAutomaticBackupStatus? status)
    {
        if (status is null) return LocalizationService.TranslateKey("GameSaveNoAutomaticBackupYet");
        var prefix = status.State switch
        {
            "Completed" => LocalizationService.TranslateKey("GameSaveAutomaticBackupComplete"),
            "PotentiallyInconsistent" => LocalizationService.TranslateKey("GameSaveAutomaticBackupInconsistent"),
            _ => LocalizationService.TranslateKey("GameSaveAutomaticBackupFailed")
        };
        var message = status.Detail is null ? prefix : prefix + " " + LocalizationService.Translate(status.Detail);
        return message + " " + status.UpdatedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    }

    private async Task AddFolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = LocalizationService.TranslateKey("GameSaveChooseFolder"),
            Multiselect = false,
            InitialDirectory = Directory.Exists(_targets.SelectedItem as string)
                ? (string)_targets.SelectedItem
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dialog.ShowDialog(this) != true) return;
        await _store.AddGameSaveTargetAsync(_game.Id, dialog.FolderName);
        await ReloadAsync();
    }

    private async Task RemoveFolderAsync()
    {
        if (_targets.SelectedItem is not string path) return;
        if (!DialogService.Confirm(this, LocalizationService.FormatKey("GameSaveRemoveFolderConfirm", path),
                LocalizationService.TranslateKey("GameSaveRemoveFolder"), LocalizationService.TranslateKey("CommonRemove"))) return;
        var target = (await _store.GetGameSaveTargetsAsync(_game.Id)).FirstOrDefault(item =>
            string.Equals(item.RootPath, path, StringComparison.OrdinalIgnoreCase));
        if (target is not null) await _store.RemoveGameSaveTargetAsync(_game.Id, target.Id);
        await ReloadAsync();
    }

    private async Task SaveSettingsAsync()
    {
        var retention = _retention.SelectedItem is int value ? value : 5;
        await _store.SetGameSaveSettingsAsync(_game.Id, new GameSaveSettings(_automatic.IsChecked == true, retention));
        _status.Text = LocalizationService.TranslateKey("GameSaveSettingsSaved");
        UpdateActionAvailability();
    }

    private async Task CreateSnapshotAsync()
    {
        if (_isGameActive()) throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));
        var snapshot = await Task.Run(() => _snapshots.CreateAsync(_game.Id, cancellationToken: _operationCancellation.Token), _operationCancellation.Token);
        _status.Text = LocalizationService.FormatKey("GameSaveSnapshotCreated", snapshot.Files.Count,
            FormatBytes(snapshot.Files.Sum(file => file.Length)));
        await ReloadAsync();
    }

    private async Task RestoreSelectedAsync()
    {
        if (_snapshotList.SelectedItem is not SnapshotRow row || !row.Snapshot.IsComplete) return;
        if (_pendingRecovery) throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveRecoverFirst"));
        if (_isGameActive()) throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));
        var preview = await Task.Run(() => _snapshots.PreviewRestoreAsync(_game.Id, row.Snapshot.SnapshotId, _operationCancellation.Token), _operationCancellation.Token);
        var targets = await _store.GetGameSaveTargetsAsync(_game.Id);
        var roots = targets.ToDictionary(item => item.Id, item => item.RootPath, StringComparer.OrdinalIgnoreCase);
        var summary = string.Join(Environment.NewLine, preview.Changes.Select(change =>
        {
            var kind = LocalizationService.TranslateKey("GameSaveChange" + change.Kind);
            var root = roots.TryGetValue(change.TargetId, out var path) ? path : change.TargetId;
            return kind + " · " + Path.Combine(root, change.RelativePath);
        }));
        var review = new GameSaveRestoreReviewWindow(this,
            LocalizationService.TranslateKey("GameSaveRestoreReviewTitle"),
            LocalizationService.FormatKey("GameSaveRestoreReviewSummary", preview.Changes.Count(change => change.Kind == GameSaveRestoreChangeKind.Added),
                preview.Changes.Count(change => change.Kind == GameSaveRestoreChangeKind.Replaced),
                preview.Changes.Count(change => change.Kind == GameSaveRestoreChangeKind.Unchanged)), summary,
            LocalizationService.TranslateKey("GameSaveRestore"));
        if (review.ShowDialog() != true) return;
        var result = await Task.Run(() => _snapshots.RestoreAsync(preview, _operationCancellation.Token), _operationCancellation.Token);
        _status.Text = LocalizationService.FormatKey("GameSaveRestoreCompleted", result.RestoredFiles,
            FormatBytes(preview.Changes.Where(change => change.Kind != GameSaveRestoreChangeKind.Unchanged).Sum(change => change.SnapshotBytes)));
        await ReloadAsync();
    }

    private async Task RecoverInterruptedAsync()
    {
        var preview = await Task.Run(() => _snapshots.GetRecoveryPreviewAsync(_game.Id, _operationCancellation.Token), _operationCancellation.Token)
            ?? throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveNoRecoveryPending"));
        var targets = await _store.GetGameSaveTargetsAsync(_game.Id);
        var roots = targets.ToDictionary(item => item.Id, item => item.RootPath, StringComparer.OrdinalIgnoreCase);
        var summary = string.Join(Environment.NewLine, preview.Changes.Select(change =>
        {
            var kind = LocalizationService.TranslateKey("GameSaveChange" + change.Kind);
            var root = roots.TryGetValue(change.TargetId, out var path) ? path : change.TargetId;
            return kind + " · " + Path.Combine(root, change.RelativePath);
        }));
        var review = new GameSaveRestoreReviewWindow(this,
            LocalizationService.TranslateKey("GameSaveRecoveryReviewTitle"),
            LocalizationService.TranslateKey("GameSaveRecoveryReviewSummary"), summary,
            LocalizationService.TranslateKey("GameSaveRecoverPrevious"));
        if (review.ShowDialog() != true) return;
        await Task.Run(() => _snapshots.RecoverInterruptedRestoreAsync(_game.Id, preview, _operationCancellation.Token), _operationCancellation.Token);
        _status.Text = LocalizationService.TranslateKey("GameSaveRecoveryCompleted");
        await ReloadAsync();
    }

    private void UpdateActionAvailability()
    {
        var hasTargets = _targets.Items.Count > 0;
        var isActive = _isGameActive();
        foreach (var button in _actionButtons) button.IsEnabled = !_isBusy;
        _backupButton.IsEnabled = !_isBusy && hasTargets && !isActive && !_pendingRecovery;
        _restoreButton.IsEnabled = !_isBusy && _snapshotList.SelectedItem is SnapshotRow { Snapshot.IsComplete: true } && !isActive && !_pendingRecovery;
        var targetRemove = _targets.SelectedItem is not null;
        if (_removeButton is not null) _removeButton.IsEnabled = !_isBusy && targetRemove && !_pendingRecovery;
        _recoveryButton.IsEnabled = !_isBusy && _pendingRecovery && !isActive;
        if (_ludusaviInstallButton is not null) _ludusaviInstallButton.Visibility = _ludusavi.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
        if (_ludusaviManifestButton is not null) _ludusaviManifestButton.IsEnabled = !_isBusy && _ludusavi.IsInstalled;
        if (_ludusaviFindButton is not null) _ludusaviFindButton.IsEnabled = !_isBusy && _ludusavi.IsInstalled && !_isGameActive();
        if (_ludusaviBackupButton is not null) _ludusaviBackupButton.IsEnabled = !_isBusy && _ludusavi.IsInstalled && !_isGameActive();
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        UpdateActionAvailability();
    }

    private async Task InstallLudusaviAsync()
    {
        var prompt = LocalizationService.FormatKey("GameSaveLudusaviInstallConsent", LudusaviToolService.PinnedVersion,
            (LudusaviToolService.MaximumReleaseBytes / (1024d * 1024)).ToString("N1", CultureInfo.CurrentCulture));
        if (!DialogService.Confirm(this, prompt, LocalizationService.TranslateKey("GameSaveLudusaviHeading"),
                LocalizationService.TranslateKey("GameSaveLudusaviInstall"))) return;
        await Task.Run(() => _ludusavi.InstallPinnedVersionAsync(_operationCancellation.Token), _operationCancellation.Token);
        _ludusaviStatus.Text = LocalizationService.FormatKey("GameSaveLudusaviInstalled", LudusaviToolService.PinnedVersion);
        UpdateActionAvailability();
    }

    private async Task UpdateLudusaviManifestAsync()
    {
        if (!DialogService.Confirm(this, LocalizationService.TranslateKey("GameSaveLudusaviManifestConsent"),
                LocalizationService.TranslateKey("GameSaveLudusaviHeading"),
                LocalizationService.TranslateKey("GameSaveLudusaviUpdateManifest"))) return;
        var result = await Task.Run(() => _ludusavi.UpdateManifestAsync(_operationCancellation.Token), _operationCancellation.Token);
        _ludusaviStatus.Text = result.ExitCode == 0
            ? LocalizationService.TranslateKey("GameSaveLudusaviManifestUpdated")
            : LocalizationService.TranslateKey("GameSaveLudusaviManifestFailed") + " " + result.StandardError;
    }

    private async Task FindLudusaviCandidatesAsync()
    {
        var result = await Task.Run(() => _ludusavi.FindCandidatesAsync(_ludusaviGameName.Text, _operationCancellation.Token), _operationCancellation.Token);
        var content = string.Join(Environment.NewLine, new[] { result.StandardOutput, result.StandardError }.Where(text => !string.IsNullOrWhiteSpace(text)));
        var review = new GameSaveRestoreReviewWindow(this, LocalizationService.TranslateKey("GameSaveLudusaviCandidatesTitle"),
            LocalizationService.FormatKey("GameSaveLudusaviExitCode", result.ExitCode), content,
            LocalizationService.TranslateKey("CloseWindowLabel"));
        _ = review.ShowDialog();
    }

    private async Task PreviewAndBackupWithLudusaviAsync()
    {
        if (_isGameActive()) throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));
        if (_ludusaviRegistryConsent.IsChecked != true)
            throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveLudusaviRegistryRequired"));
        var preview = await Task.Run(() => _ludusavi.PreviewBackupAsync(_game.Id, _ludusaviGameName.Text,
            _operationCancellation.Token), _operationCancellation.Token);
        var previewText = string.Join(Environment.NewLine, new[] { preview.StandardOutput, preview.StandardError }
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        var review = new GameSaveRestoreReviewWindow(this,
            LocalizationService.TranslateKey("GameSaveLudusaviPreviewTitle"),
            LocalizationService.TranslateKey("GameSaveLudusaviPreviewDisclosure"), previewText,
            LocalizationService.TranslateKey("GameSaveLudusaviBackup"), preview.PreviewExitCode == 0);
        if (review.ShowDialog() != true || preview.PreviewExitCode != 0) return;
        if (_isGameActive()) throw new InvalidOperationException(LocalizationService.TranslateKey("GameSaveCloseGameFirst"));
        var result = await Task.Run(() => _ludusavi.BackupReviewedAsync(preview, _operationCancellation.Token), _operationCancellation.Token);
        _ludusaviStatus.Text = LocalizationService.FormatKey("GameSaveLudusaviBackupCompleted", LudusaviToolService.PinnedVersion);
        if (!string.IsNullOrWhiteSpace(result.StandardError)) _ludusaviStatus.Text += " " + result.StandardError;
    }

    private void AutomaticBackupStatusChanged(GameSaveAutomaticBackupStatus status)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => AutomaticBackupStatusChanged(status)));
            return;
        }
        _status.Text = FormatAutomaticStatus(status);
        _ = ReloadAsync();
    }
}

internal sealed class GameSaveRestoreReviewWindow : Window
{
    internal GameSaveRestoreReviewWindow(Window owner, string title, string summary, string details, string confirmLabel,
        bool confirmEnabled = true)
    {
        Owner = owner;
        Title = title;
        Width = 760;
        Height = 590;
        MinWidth = 520;
        MinHeight = 390;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = DialogWindowAppearance.CreateHeader(title, Close);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove();
        };
        root.Children.Add(header);
        var summaryText = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(summaryText, 1);
        root.Children.Add(summaryText);
        var detailsText = new TextBox
        {
            Text = details,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            Padding = new Thickness(10)
        };
        detailsText.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        detailsText.SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(detailsText, LocalizationService.TranslateKey("GameSaveReviewDetailsLabel"));
        Grid.SetRow(detailsText, 2);
        root.Children.Add(detailsText);
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = LocalizationService.TranslateKey("CommonCancel"), MinWidth = 110, MinHeight = 40, Margin = new Thickness(6, 0, 0, 0), IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        AutomationProperties.SetName(cancel, cancel.Content.ToString());
        cancel.Click += (_, _) => DialogResult = false;
        var confirm = new Button { Content = confirmLabel, MinWidth = 140, MinHeight = 40, Margin = new Thickness(6, 0, 0, 0), IsDefault = true, IsEnabled = confirmEnabled };
        confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetName(confirm, confirmLabel);
        confirm.Click += (_, _) => DialogResult = true;
        footer.Children.Add(cancel);
        footer.Children.Add(confirm);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);
        Content = root;
        GameSaveManagerWindow.ApplyOwnerAppearance(this, owner);
        Loaded += (_, _) => detailsText.Focus();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; DialogResult = false; } };
    }
}
