using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record InstallGameSelection(
    string Folder,
    DownloadTargetPlatform Platform,
    string Operation,
    string? Language,
    DownloadDlcSelectionMode DlcSelectionMode = DownloadDlcSelectionMode.SkipAll,
    IReadOnlyList<string>? SelectedDlcIds = null);

internal sealed partial class InstallGameWindow : Window
{
    private sealed record PlatformChoice(DownloadTargetPlatform Platform, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record DlcModeChoice(DownloadDlcSelectionMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TextBox _folder;
    private readonly ComboBox _platform;
    private readonly ComboBox _operation;
    private readonly ComboBox _language;
    private readonly StackPanel _dlcPanel;
    private readonly ComboBox _dlcMode;
    private readonly StackPanel _dlcItemsPanel;
    private readonly StackPanel _dlcChecklist;
    private readonly TextBox _dlcCustomIds;
    private readonly TextBlock _dlcSummary;
    private readonly List<(string Id, CheckBox Box)> _dlcChecks = [];
    private readonly LinuxManagedInstallation? _installed;
    private readonly Button _queue;
    private readonly Button _close;

    public InstallGameWindow(
        string title,
        string folder,
        bool allowNative,
        LinuxManagedInstallation? installed = null,
        bool supportsDlc = false,
        IReadOnlyList<DownloadableContentItem>? availableDlcs = null)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("GameTitle")!.Text = title;
        _folder = this.FindControl<TextBox>("FolderBox")!;
        _folder.Text = folder;
        _installed = installed;
        if (installed is not null) Title = Loc.T("UiManageInstallation", "Manage installation");
        this.FindControl<StackPanel>("LocationOptions")!.IsVisible = installed is null;
        _platform = this.FindControl<ComboBox>("PlatformBox")!;
        var proton = new PlatformChoice(DownloadTargetPlatform.LinuxProton, "Windows with Proton");
        _platform.ItemsSource = allowNative ? new[] { proton, new(DownloadTargetPlatform.LinuxNative, "Native Linux") } : new[] { proton };
        _platform.SelectedIndex = 0;
        _language = this.FindControl<ComboBox>("LanguageBox")!;
        _language.IsVisible = allowNative;
        _language.ItemsSource = DownloadContentLanguage.SupportedCodes.Select(code => System.Globalization.CultureInfo.GetCultureInfo(code))
            .OrderBy(culture => culture.DisplayName).Select(culture => new LanguageChoice(culture.Name, culture.DisplayName)).ToArray();
        _language.SelectedItem = _language.Items.Cast<LanguageChoice>().FirstOrDefault(choice => choice.Code == DownloadContentLanguage.DefaultCode);
        _operation = this.FindControl<ComboBox>("OperationBox")!;
        _operation.IsVisible = installed is not null;
        _operation.ItemsSource = new[] { "Update", "Repair" };
        _operation.SelectedIndex = 0;

        _dlcPanel = this.FindControl<StackPanel>("DlcPanel")!;
        _dlcMode = this.FindControl<ComboBox>("DlcModeBox")!;
        _dlcItemsPanel = this.FindControl<StackPanel>("DlcItemsPanel")!;
        _dlcChecklist = this.FindControl<StackPanel>("DlcChecklist")!;
        _dlcCustomIds = this.FindControl<TextBox>("DlcCustomIdsBox")!;
        _dlcSummary = this.FindControl<TextBlock>("DlcSummaryText")!;

        var showDlc = supportsDlc || availableDlcs is { Count: > 0 };
        _dlcPanel.IsVisible = showDlc;
        _dlcMode.ItemsSource = new[]
        {
            new DlcModeChoice(DownloadDlcSelectionMode.SkipAll, Loc.T("UiDlcBaseOnly", "Base game only (skip DLCs)")),
            new DlcModeChoice(DownloadDlcSelectionMode.AllOwned, Loc.T("UiDlcAllOwned", "Include all owned DLCs")),
            new DlcModeChoice(DownloadDlcSelectionMode.SelectedOnly, Loc.T("UiDlcSelectedOnly", "Choose specific DLCs"))
        };
        if (availableDlcs is { Count: > 0 })
        {
            foreach (var dlc in availableDlcs)
            {
                var sizePart = dlc.DownloadBytes is > 0
                    ? $" ({dlc.DownloadBytes.Value / (1024d * 1024):0.#} MiB)"
                    : "";
                var box = new CheckBox
                {
                    Content = $"{dlc.Title}{sizePart}",
                    IsChecked = true
                };
                box.IsCheckedChanged += (_, _) => UpdateDlcSummary();
                _dlcChecks.Add((dlc.Id, box));
                _dlcChecklist.Children.Add(box);
            }
            _dlcMode.SelectedIndex = 2; // Choose specific DLCs when catalog items are provided
        }
        else
        {
            _dlcMode.SelectedIndex = 0;
        }
        _dlcCustomIds.TextChanged += (_, _) => UpdateDlcSummary();
        UpdateDlcVisibilityAndSummary();

        _queue = this.FindControl<Button>("QueueButton")!;
        _close = this.FindControl<Button>("CloseButton")!;
        _folder.TextChanged += (_, _) => UpdateFreeSpaceHint();
        UpdateFreeSpaceHint();
        Opened += (_, _) => _queue.Focus();
    }

    internal (DownloadDlcSelectionMode Mode, IReadOnlyList<string> SelectedIds) GetCurrentDlcSelection()
    {
        if (!_dlcPanel.IsVisible)
            return (DownloadDlcSelectionMode.SkipAll, Array.Empty<string>());

        var mode = (_dlcMode.SelectedItem as DlcModeChoice)?.Mode ?? DownloadDlcSelectionMode.SkipAll;
        if (mode != DownloadDlcSelectionMode.SelectedOnly)
            return (mode, Array.Empty<string>());

        var ids = new List<string>();
        foreach (var (id, box) in _dlcChecks)
        {
            if (box.IsChecked == true) ids.Add(id);
        }
        if (!string.IsNullOrWhiteSpace(_dlcCustomIds.Text))
        {
            foreach (var raw in _dlcCustomIds.Text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!ids.Contains(raw, StringComparer.OrdinalIgnoreCase))
                    ids.Add(raw);
            }
        }
        return ids.Count == 0
            ? (DownloadDlcSelectionMode.SkipAll, Array.Empty<string>())
            : (DownloadDlcSelectionMode.SelectedOnly, ids);
    }

    private void DlcModeChanged(object? sender, SelectionChangedEventArgs e) => UpdateDlcVisibilityAndSummary();

    private void DlcSelectAllClicked(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _dlcChecks) box.IsChecked = true;
        UpdateDlcSummary();
    }

    private void DlcClearClicked(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _dlcChecks) box.IsChecked = false;
        _dlcCustomIds.Text = "";
        UpdateDlcSummary();
    }

    private void UpdateDlcVisibilityAndSummary()
    {
        if (_dlcMode is null || _dlcItemsPanel is null) return;
        var mode = (_dlcMode.SelectedItem as DlcModeChoice)?.Mode ?? DownloadDlcSelectionMode.SkipAll;
        _dlcItemsPanel.IsVisible = mode == DownloadDlcSelectionMode.SelectedOnly;
        UpdateDlcSummary();
    }

    private void UpdateDlcSummary()
    {
        if (_dlcSummary is null || !_dlcPanel.IsVisible) return;
        var (mode, ids) = GetCurrentDlcSelection();
        _dlcSummary.Text = mode switch
        {
            DownloadDlcSelectionMode.AllOwned => Loc.T("DownloadDlcAllOwned", "Includes all owned DLCs"),
            DownloadDlcSelectionMode.SelectedOnly => $"{ids.Count} DLC(s) selected",
            _ => Loc.T("DownloadDlcBaseOnlySummary", "Base game only (no DLCs selected)")
        };
    }

    private void UpdateFreeSpaceHint()
    {
        try
        {
            var target = _folder.Text?.Trim();
            if (string.IsNullOrWhiteSpace(target)) return;
            var root = Path.GetPathRoot(target);
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (this.FindControl<TextBlock>("StatusText") is { } status)
                status.Text = $"Target drive ({drive.Name}): {drive.AvailableFreeSpace / (1024d * 1024 * 1024):0.1} GiB free of {drive.TotalSize / (1024d * 1024 * 1024):0.1} GiB.";
        }
        catch { }
    }

    private sealed record LanguageChoice(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var selectorList = new List<ComboBox>();
        if (_installed is not null) selectorList.Add(_operation);
        else
        {
            selectorList.Add(_platform);
            if (_language.IsVisible) selectorList.Add(_language);
        }
        if (_dlcPanel.IsVisible) selectorList.Add(_dlcMode);
        var selectors = selectorList.ToArray();
        var focused = Array.FindIndex(selectors, selector => selector.IsKeyboardFocusWithin);
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up: selectors[focused < 0 ? selectors.Length - 1 : Math.Max(0, focused - 1)].Focus(); break;
            case GamepadNavigationAction.Down when focused >= 0 && focused + 1 < selectors.Length: selectors[focused + 1].Focus(); break;
            case GamepadNavigationAction.Down: _queue.Focus(); break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when focused >= 0:
                var selector = selectors[focused];
                selector.SelectedIndex = Math.Clamp(selector.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, selector.ItemCount - 1);
                break;
            case GamepadNavigationAction.Left: _queue.Focus(); break;
            case GamepadNavigationAction.Right: _close.Focus(); break;
            case GamepadNavigationAction.Play when _close.IsFocused: Close(); break;
            case GamepadNavigationAction.Play when _queue.IsFocused: QueueClicked(null, new RoutedEventArgs()); break;
        }
    }

    private async void BrowseClicked(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose an installation folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } folder) _folder.Text = folder;
    }

    private void QueueClicked(object? sender, RoutedEventArgs e)
    {
        var (dlcMode, dlcIds) = GetCurrentDlcSelection();
        if (_installed is { } installed && _operation.SelectedItem is string operation)
            Close(new InstallGameSelection(installed.InstallRoot, installed.TargetPlatform, operation, null, dlcMode, dlcIds));
        else if (_folder.Text?.Trim() is { Length: > 0 } path && Path.IsPathFullyQualified(path) && _platform.SelectedItem is PlatformChoice platform)
            Close(new InstallGameSelection(path, platform.Platform, "Install", (_language.SelectedItem as LanguageChoice)?.Code, dlcMode, dlcIds));
        else this.FindControl<TextBlock>("StatusText")!.Text = "Choose an absolute installation folder.";
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
