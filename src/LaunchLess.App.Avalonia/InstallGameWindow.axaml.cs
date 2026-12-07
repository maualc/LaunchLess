using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record InstallGameSelection(
    string Folder,
    DownloadTargetPlatform Platform,
    string Operation,
    string? Language,
    DownloadDlcSelectionMode DlcSelectionMode = DownloadDlcSelectionMode.SkipAll,
    IReadOnlyList<string>? SelectedDlcIds = null);

[SupportedOSPlatform("linux")]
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

    private sealed record LanguageChoice(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TextBox _folder;
    private readonly ComboBox _platform;
    private readonly ComboBox _operation;
    private readonly ComboBox _language;
    private readonly Button _inspectButton;
    private readonly TextBlock _sizeBreakdown;
    private readonly TextBlock _storageSummary;
    private readonly StackPanel _dlcPanel;
    private readonly ComboBox _dlcMode;
    private readonly StackPanel _dlcItemsPanel;
    private readonly StackPanel _dlcChecklist;
    private readonly TextBox _dlcCustomIds;
    private readonly TextBlock _dlcSummary;
    private readonly TextBlock _status;
    private readonly List<(DownloadableContentItem Item, CheckBox Box)> _dlcChecks = [];
    private readonly LinuxManagedInstallation? _installed;
    private readonly LinuxDownloadQueue? _downloads;
    private readonly GameCopy? _copy;
    private readonly Button _queue;
    private readonly Button _close;
    private readonly CancellationTokenSource _closing = new();
    private DownloadContentInspection? _inspection;
    private CancellationTokenSource? _inspectCts;
    private bool _initializing = true;
    private bool _closed;

    public InstallGameWindow(
        string title,
        string folder,
        bool allowNative,
        LinuxManagedInstallation? installed = null,
        bool supportsDlc = false,
        IReadOnlyList<DownloadableContentItem>? availableDlcs = null,
        LinuxDownloadQueue? downloads = null,
        GameCopy? copy = null)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("GameTitle")!.Text = title;
        _folder = this.FindControl<TextBox>("FolderBox")!;
        _folder.Text = folder;
        _installed = installed;
        _downloads = downloads;
        _copy = copy;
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

        _inspectButton = this.FindControl<Button>("InspectButton")!;
        _sizeBreakdown = this.FindControl<TextBlock>("SizeBreakdownText")!;
        _storageSummary = this.FindControl<TextBlock>("StorageSummaryText")!;
        _status = this.FindControl<TextBlock>("StatusText")!;
        _inspectButton.IsVisible = _downloads is not null && _copy is not null;

        _dlcPanel = this.FindControl<StackPanel>("DlcPanel")!;
        _dlcMode = this.FindControl<ComboBox>("DlcModeBox")!;
        _dlcItemsPanel = this.FindControl<StackPanel>("DlcItemsPanel")!;
        _dlcChecklist = this.FindControl<StackPanel>("DlcChecklist")!;
        _dlcCustomIds = this.FindControl<TextBox>("DlcCustomIdsBox")!;
        _dlcSummary = this.FindControl<TextBlock>("DlcSummaryText")!;

        var showDlc = supportsDlc || availableDlcs is { Count: > 0 } || copy?.Store is "Epic" or "GOG";
        _dlcPanel.IsVisible = showDlc;
        _dlcMode.ItemsSource = new[]
        {
            new DlcModeChoice(DownloadDlcSelectionMode.SkipAll, Loc.T("UiDlcBaseOnly", "Base game only (skip DLCs)")),
            new DlcModeChoice(DownloadDlcSelectionMode.AllOwned, Loc.T("UiDlcAllOwned", "Include all owned DLCs")),
            new DlcModeChoice(DownloadDlcSelectionMode.SelectedOnly, Loc.T("UiDlcSelectedOnly", "Choose specific DLCs"))
        };

        if (availableDlcs is { Count: > 0 })
        {
            PopulateDlcChecklist(availableDlcs, selectAllByDefault: true);
            _dlcMode.SelectedIndex = 2; // Choose specific DLCs when catalog items are provided
        }
        else
        {
            _dlcMode.SelectedIndex = 0;
        }
        _dlcCustomIds.TextChanged += (_, _) => UpdateSizeAndDlcSummaries();

        _queue = this.FindControl<Button>("QueueButton")!;
        _close = this.FindControl<Button>("CloseButton")!;
        _folder.TextChanged += (_, _) => UpdateFreeSpaceHint();

        _initializing = false;
        UpdateDlcVisibilityAndSummary();
        UpdateSizeBreakdown();
        UpdateFreeSpaceHint();

        Opened += async (_, _) =>
        {
            _queue.Focus();
            if (_downloads is not null && _copy is not null && availableDlcs is not { Count: > 0 })
                await RunInspectionAsync();
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    private void PopulateDlcChecklist(IReadOnlyList<DownloadableContentItem> dlcs, bool selectAllByDefault)
    {
        var previousChecks = _dlcChecks.ToDictionary(x => x.Item.Id, x => x.Box.IsChecked == true, StringComparer.OrdinalIgnoreCase);
        _dlcChecks.Clear();
        _dlcChecklist.Children.Clear();
        foreach (var dlc in dlcs)
        {
            var sizeParts = new List<string>();
            if (dlc.DownloadBytes is > 0) sizeParts.Add($"↓ {FormatBytes(dlc.DownloadBytes.Value)}");
            if (dlc.InstalledBytes is > 0) sizeParts.Add($"disk {FormatBytes(dlc.InstalledBytes.Value)}");
            var suffix = sizeParts.Count > 0 ? $" ({string.Join(" · ", sizeParts)})" : "";
            var installedBadge = dlc.IsInstalled ? " [Installed]" : "";
            var isChecked = previousChecks.TryGetValue(dlc.Id, out var wasChecked)
                ? wasChecked
                : (selectAllByDefault || dlc.IsInstalled);
            var box = new CheckBox
            {
                Content = $"{dlc.Title}{suffix}{installedBadge}",
                IsChecked = isChecked
            };
            box.IsCheckedChanged += (_, _) => UpdateSizeAndDlcSummaries();
            _dlcChecks.Add((dlc, box));
            _dlcChecklist.Children.Add(box);
        }
    }

    private async Task RunInspectionAsync()
    {
        if (_downloads is null || _copy is null || _closed) return;
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var ct = _inspectCts.Token;

        _inspectButton.IsEnabled = false;
        _sizeBreakdown.Text = $"Inspecting {_copy.Store} manifest for download size and DLCs…";
        try
        {
            var platform = (_platform.SelectedItem as PlatformChoice)?.Platform ?? DownloadTargetPlatform.LinuxProton;
            var lang = _language.IsVisible ? (_language.SelectedItem as LanguageChoice)?.Code : null;
            var inspection = await _downloads.InspectContentAsync(_copy, lang, platform, ct);
            if (_closed || ct.IsCancellationRequested) return;
            _inspection = inspection;
            if (inspection.Dlcs.Count > 0)
            {
                _dlcPanel.IsVisible = true;
                PopulateDlcChecklist(inspection.Dlcs, selectAllByDefault: false);
                if (_dlcMode.SelectedIndex == 0 && inspection.SupportsSelectiveDlc)
                    _dlcMode.SelectedIndex = 2;
            }
            else if (inspection.SupportsSelectiveDlc)
            {
                _dlcPanel.IsVisible = true;
            }
            UpdateDlcVisibilityAndSummary();
            UpdateSizeBreakdown();
            UpdateFreeSpaceHint();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closed)
                _sizeBreakdown.Text = $"Pre-install inspection unavailable ({ex.Message}). The download engine will verify sizes before starting.";
        }
        finally
        {
            if (!_closed) _inspectButton.IsEnabled = true;
        }
    }

    internal (DownloadDlcSelectionMode Mode, IReadOnlyList<string> SelectedIds) GetCurrentDlcSelection()
    {
        if (!_dlcPanel.IsVisible)
            return (DownloadDlcSelectionMode.SkipAll, Array.Empty<string>());

        var mode = (_dlcMode.SelectedItem as DlcModeChoice)?.Mode ?? DownloadDlcSelectionMode.SkipAll;
        if (mode != DownloadDlcSelectionMode.SelectedOnly)
            return (mode, Array.Empty<string>());

        var ids = new List<string>();
        foreach (var (item, box) in _dlcChecks)
        {
            if (box.IsChecked == true) ids.Add(item.Id);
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

    private (long? DownloadBytes, long? InstalledBytes, long? DlcDownloadBytes, long? DlcInstalledBytes) ComputeTotals()
    {
        var baseDl = _inspection?.BaseEstimate.DownloadBytes;
        var baseInst = _inspection?.BaseEstimate.InstalledBytes;
        var (mode, selectedIds) = GetCurrentDlcSelection();

        long dlcDl = 0;
        long dlcInst = 0;
        var hasDlcDl = false;
        var hasDlcInst = false;

        IEnumerable<DownloadableContentItem> activeDlcs = mode switch
        {
            DownloadDlcSelectionMode.AllOwned => _dlcChecks.Select(x => x.Item),
            DownloadDlcSelectionMode.SelectedOnly => _dlcChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Item),
            _ => []
        };

        foreach (var dlc in activeDlcs)
        {
            if (dlc.DownloadBytes is > 0) { dlcDl += dlc.DownloadBytes.Value; hasDlcDl = true; }
            if (dlc.InstalledBytes is > 0) { dlcInst += dlc.InstalledBytes.Value; hasDlcInst = true; }
        }

        var totalDl = baseDl is not null || hasDlcDl ? (baseDl ?? 0) + dlcDl : (long?)null;
        var totalInst = baseInst is not null || hasDlcInst ? (baseInst ?? 0) + dlcInst : (long?)null;
        return (totalDl, totalInst, hasDlcDl ? dlcDl : null, hasDlcInst ? dlcInst : null);
    }

    private void UpdateSizeAndDlcSummaries()
    {
        UpdateDlcSummary();
        UpdateSizeBreakdown();
        UpdateFreeSpaceHint();
    }

    private void UpdateSizeBreakdown()
    {
        if (_sizeBreakdown is null) return;
        var (totalDl, totalInst, dlcDl, dlcInst) = ComputeTotals();
        var lines = new List<string>();
        if (_inspection is not null)
        {
            var baseDl = _inspection.BaseEstimate.DownloadBytes is { } bdl ? FormatBytes(bdl) : "Unknown";
            var baseInst = _inspection.BaseEstimate.InstalledBytes is { } bins ? FormatBytes(bins) : "Unknown";
            lines.Add($"Base game: ↓ {baseDl} download · {baseInst} installed");
        }
        if (dlcDl is > 0 || dlcInst is > 0)
        {
            var dlText = dlcDl is > 0 ? $"↓ {FormatBytes(dlcDl.Value)}" : "—";
            var instText = dlcInst is > 0 ? FormatBytes(dlcInst.Value) : "—";
            lines.Add($"Selected DLCs: {dlText} download · {instText} installed");
        }
        if (totalDl is > 0 || totalInst is > 0)
        {
            var parts = new List<string>();
            if (totalDl is > 0) parts.Add($"Total download: {FormatBytes(totalDl.Value)}");
            if (totalInst is > 0) parts.Add($"Estimated disk space: {FormatBytes(totalInst.Value)}");
            lines.Add(string.Join(" · ", parts));
        }
        if (!string.IsNullOrWhiteSpace(_inspection?.Note))
            lines.Add(_inspection.Note!);

        if (lines.Count == 0)
        {
            lines.Add(_downloads is not null && _copy is not null
                ? "Click 'Inspect sizes & DLCs' to query manifest sizes before downloading."
                : "Download and install sizes will be verified by the engine before starting.");
        }
        _sizeBreakdown.Text = string.Join(Environment.NewLine, lines);
    }

    private async void PlatformOrLanguageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _closed) return;
        if (_downloads is not null && _copy?.Store == "GOG")
            await RunInspectionAsync();
    }

    private async void InspectClicked(object? sender, RoutedEventArgs e) => await RunInspectionAsync();
    private void DlcModeChanged(object? sender, SelectionChangedEventArgs e) => UpdateDlcVisibilityAndSummary();

    private void DlcSelectAllClicked(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _dlcChecks) box.IsChecked = true;
        UpdateSizeAndDlcSummaries();
    }

    private void DlcClearClicked(object? sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _dlcChecks) box.IsChecked = false;
        _dlcCustomIds.Text = "";
        UpdateSizeAndDlcSummaries();
    }

    private void UpdateDlcVisibilityAndSummary()
    {
        if (_dlcMode is null || _dlcItemsPanel is null) return;
        var mode = (_dlcMode.SelectedItem as DlcModeChoice)?.Mode ?? DownloadDlcSelectionMode.SkipAll;
        _dlcItemsPanel.IsVisible = mode == DownloadDlcSelectionMode.SelectedOnly;
        UpdateSizeAndDlcSummaries();
    }

    private void UpdateDlcSummary()
    {
        if (_dlcSummary is null || !_dlcPanel.IsVisible) return;
        var (mode, ids) = GetCurrentDlcSelection();
        var (_, _, dlcDl, _) = ComputeTotals();
        var sizeSuffix = dlcDl is > 0 ? $" · +{FormatBytes(dlcDl.Value)}" : "";
        _dlcSummary.Text = mode switch
        {
            DownloadDlcSelectionMode.AllOwned => Loc.T("DownloadDlcAllOwned", "Includes all owned DLCs") + sizeSuffix,
            DownloadDlcSelectionMode.SelectedOnly => $"{ids.Count} DLC(s) selected{sizeSuffix}",
            _ => Loc.T("DownloadDlcBaseOnlySummary", "Base game only (no DLCs selected)")
        };
    }

    private void UpdateFreeSpaceHint()
    {
        try
        {
            var target = _installed?.InstallRoot ?? _folder.Text?.Trim();
            if (string.IsNullOrWhiteSpace(target)) return;
            var (totalDl, totalInst, _, _) = ComputeTotals();
            var required = Math.Max(totalInst ?? 0, totalDl ?? 0);

            if (_downloads is not null)
            {
                var eval = _downloads.EvaluateStorageForDestination(target, required);
                if (eval.AvailableFreeBytes is { } avail)
                {
                    var reservedText = eval.ReservedByQueueBytes > 0
                        ? $" ({FormatBytes(eval.ReservedByQueueBytes)} reserved by queue)"
                        : "";
                    _storageSummary.Text = $"Volume {eval.VolumeRoot}: {FormatBytes(eval.EffectiveFreeBytes ?? avail)} effective free{reservedText}.";
                }
                _status.Text = eval.WarningMessage ?? "";
                return;
            }

            var root = Path.GetPathRoot(target);
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            _storageSummary.Text = $"Target drive ({drive.Name}): {FormatBytes(drive.AvailableFreeSpace)} free of {FormatBytes(drive.TotalSize)}.";
            _status.Text = required > 0 && drive.AvailableFreeSpace < required
                ? $"Warning: target drive has {FormatBytes(drive.AvailableFreeSpace)} free, estimated {FormatBytes(required)} needed."
                : "";
        }
        catch { }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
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
        else _status.Text = "Choose an absolute installation folder.";
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
