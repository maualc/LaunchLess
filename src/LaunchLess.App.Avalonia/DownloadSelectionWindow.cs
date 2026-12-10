using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class DownloadSelectionWindow : Window
{
    private sealed record CandidateRow(Game Game, GameCopy Copy, long? EstimatedBytes)
    {
        public string DisplayLabel => EstimatedBytes is > 0
            ? $"{Game.Title}  [{Copy.Store}]  (~{FormatBytes(EstimatedBytes.Value)})"
            : $"{Game.Title}  [{Copy.Store}]";
    }

    private readonly LinuxDownloadQueue _downloads;
    private readonly LibraryStore _store;
    private readonly TextBox _searchBox;
    private readonly ComboBox _storeFilterBox;
    private readonly ListBox _candidatesList;
    private readonly TextBox _installRootBox;
    private readonly ComboBox _platformBox;
    private readonly TextBlock _summaryText;
    private readonly TextBlock _statusText;
    private readonly Button _queueButton;

    private List<CandidateRow> _allCandidates = [];
    private List<CandidateRow> _visibleCandidates = [];
    private readonly HashSet<long> _selectedCopyIds = [];
    private bool _syncingSelection;
    private bool _busy;

    public int QueuedCount { get; private set; }

    public DownloadSelectionWindow(LinuxDownloadQueue downloads, LibraryStore store)
    {
        _downloads = downloads ?? throw new ArgumentNullException(nameof(downloads));
        _store = store ?? throw new ArgumentNullException(nameof(store));

        Title = "Batch install downloads";
        Width = 760;
        Height = 600;
        MinWidth = 560;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _searchBox = new TextBox { PlaceholderText = "Search uninstalled Epic, GOG, or itch.io games…", MinWidth = 240 };
        _searchBox.TextChanged += (_, _) => ApplyFilter();

        _storeFilterBox = new ComboBox
        {
            ItemsSource = new[] { "All Stores", "Epic", "GOG", "Itch" },
            SelectedIndex = 0,
            MinWidth = 130
        };
        _storeFilterBox.SelectionChanged += (_, _) => ApplyFilter();

        _candidatesList = new ListBox
        {
            SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle
        };
        _candidatesList[!BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _candidatesList.SelectionChanged += (_, _) =>
        {
            if (_syncingSelection) return;
            for (var i = 0; i < _visibleCandidates.Count; i++)
            {
                var id = _visibleCandidates[i].Copy.Id;
                if (_candidatesList.Selection.IsSelected(i)) _selectedCopyIds.Add(id);
                else _selectedCopyIds.Remove(id);
            }
            UpdateSummary();
        };

        var selectAllBtn = new Button { Content = "Select all" };
        selectAllBtn.Click += (_, _) =>
        {
            foreach (var row in _visibleCandidates) _selectedCopyIds.Add(row.Copy.Id);
            _candidatesList.SelectAll();
            UpdateSummary();
        };

        var selectNoneBtn = new Button { Content = "Select none" };
        selectNoneBtn.Click += (_, _) =>
        {
            foreach (var row in _visibleCandidates) _selectedCopyIds.Remove(row.Copy.Id);
            _candidatesList.UnselectAll();
            UpdateSummary();
        };

        var filterBar = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { _searchBox, _storeFilterBox, selectAllBtn, selectNoneBtn }
        };

        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games");
        _installRootBox = new TextBox
        {
            Text = defaultRoot,
            PlaceholderText = "Install root folder (e.g. /home/user/Games)"
        };
        _installRootBox.TextChanged += (_, _) => UpdateSummary();

        var browseRootBtn = new Button { Content = "Browse…" };
        browseRootBtn.Click += async (_, _) => await BrowseInstallRootAsync();

        var rootRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_installRootBox, 0);
        Grid.SetColumn(browseRootBtn, 1);
        rootRow.Children.Add(_installRootBox);
        rootRow.Children.Add(browseRootBtn);

        _platformBox = new ComboBox
        {
            ItemsSource = new[] { "Proton / Wine (Windows)", "Linux Native (GOG only, falls back to Proton)" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        _summaryText = new TextBlock
        {
            Text = "Loading downloadable games…",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        _statusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        _queueButton = new Button { Content = "Queue Selected Downloads", Classes = { "accent" }, IsEnabled = false };
        _queueButton.Click += async (_, _) => await QueueSelectedAsync();

        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close(QueuedCount);

        var footer = new DockPanel();
        var footerButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _queueButton, closeBtn }
        };
        DockPanel.SetDock(footerButtons, Dock.Right);
        footer.Children.Add(footerButtons);
        footer.Children.Add(_statusText);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto,Auto,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(20)
        };

        var heading = new TextBlock { Text = "Batch Install (Epic, GOG, itch.io)", FontSize = 20, FontWeight = FontWeight.SemiBold };
        Grid.SetRow(heading, 0);
        Grid.SetRow(filterBar, 1);
        Grid.SetRow(_candidatesList, 2);

        var destSection = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Install root folder" },
                rootRow,
                new TextBlock { Text = "Target runtime" },
                _platformBox
            }
        };
        Grid.SetRow(destSection, 3);
        Grid.SetRow(_summaryText, 4);
        Grid.SetRow(footer, 5);

        root.Children.Add(heading);
        root.Children.Add(filterBar);
        root.Children.Add(_candidatesList);
        root.Children.Add(destSection);
        root.Children.Add(_summaryText);
        root.Children.Add(footer);
        Content = root;

        Opened += async (_, _) => await LoadCandidatesAsync();
    }

    private async Task LoadCandidatesAsync()
    {
        try
        {
            var savedRoot = await _store.GetPreferenceAsync("downloads.defaultInstallRoot");
            if (!string.IsNullOrWhiteSpace(savedRoot))
                _installRootBox.Text = savedRoot;

            var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            var existingJobs = await _downloads.GetJobsAsync();
            var activeCopyIds = existingJobs
                .Where(j => j.State is not ("Canceled" or "Failed" or "Completed"))
                .Select(j => j.GameCopyId)
                .ToHashSet();

            var rows = new List<CandidateRow>();
            foreach (var game in games.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                foreach (var copy in game.SourceCopies)
                {
                    if (copy.Store is not ("Epic" or "GOG" or "Itch")) continue;
                    if (!LinuxDownloadQueue.CanDownload(copy)) continue;
                    if (copy.IsInstalled || string.Equals(copy.InstallState, "Installed", StringComparison.OrdinalIgnoreCase)) continue;
                    if (activeCopyIds.Contains(copy.Id)) continue;
                    rows.Add(new CandidateRow(game, copy, null));
                }
            }

            _allCandidates = rows;
            ApplyFilter();
            if (_allCandidates.Count == 0)
                _statusText.Text = "No uninstalled downloadable Epic, GOG, or itch.io games found in your library.";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Could not load downloadable games: {ex.Message}";
        }
    }

    private void ApplyFilter()
    {
        var query = _searchBox.Text?.Trim() ?? "";
        var storeFilter = _storeFilterBox.SelectedItem as string ?? "All Stores";

        _visibleCandidates = _allCandidates.Where(row =>
        {
            if (storeFilter != "All Stores" && !row.Copy.Store.Equals(storeFilter, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(query) && !row.Game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                return false;
            return true;
        }).ToList();

        _syncingSelection = true;
        try
        {
            _candidatesList.ItemsSource = _visibleCandidates.Select(r => r.DisplayLabel).ToArray();
            for (var i = 0; i < _visibleCandidates.Count; i++)
            {
                if (_selectedCopyIds.Contains(_visibleCandidates[i].Copy.Id))
                    _candidatesList.Selection.Select(i);
            }
        }
        finally
        {
            _syncingSelection = false;
        }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var selectedRows = _allCandidates.Where(r => _selectedCopyIds.Contains(r.Copy.Id)).ToList();
        var knownBytes = selectedRows.Where(r => r.EstimatedBytes is > 0).Sum(r => r.EstimatedBytes!.Value);
        var sizePart = knownBytes > 0
            ? $"Estimated size: ~{FormatBytes(knownBytes)}"
            : "Estimated size: calculated when each download starts";

        var freePart = "";
        var root = _installRootBox.Text?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
        {
            try
            {
                var eval = _downloads.EvaluateStorageForDestination(root, knownBytes);
                if (eval.EffectiveFreeBytes is { } free)
                    freePart = $" · Available disk space: {FormatBytes(free)}";
            }
            catch { }
        }

        _summaryText.Text = $"{selectedRows.Count} of {_allCandidates.Count} game(s) selected · {sizePart}{freePart}";
        _queueButton.IsEnabled = !_busy && selectedRows.Count > 0 && !string.IsNullOrWhiteSpace(root);
    }

    private async Task BrowseInstallRootAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose install root folder",
            AllowMultiple = false
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            _installRootBox.Text = path;
    }

    private async Task QueueSelectedAsync()
    {
        if (_busy) return;
        var root = _installRootBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
        {
            _statusText.Text = "Choose a valid absolute install root folder.";
            return;
        }

        var selectedRows = _allCandidates.Where(r => _selectedCopyIds.Contains(r.Copy.Id)).ToList();
        if (selectedRows.Count == 0)
        {
            _statusText.Text = "Select at least one game to queue.";
            return;
        }

        var preferNativeGog = _platformBox.SelectedIndex == 1;
        _busy = true;
        _queueButton.IsEnabled = false;
        var queued = 0;
        var errors = new List<string>();
        try
        {
            await _store.SetPreferenceAsync("downloads.defaultInstallRoot", root);
            foreach (var row in selectedRows)
            {
                var platform = preferNativeGog && row.Copy.Store == "GOG"
                    ? DownloadTargetPlatform.LinuxNative
                    : DownloadTargetPlatform.LinuxProton;
                try
                {
                    await _downloads.EnqueueAsync(row.Copy, row.Game.Title, root, platform);
                    queued++;
                    _selectedCopyIds.Remove(row.Copy.Id);
                }
                catch (Exception ex)
                {
                    errors.Add($"{row.Game.Title}: {ex.Message}");
                }
            }

            QueuedCount += queued;
            if (errors.Count == 0)
            {
                _statusText.Text = $"Queued {queued} download(s).";
                Close(QueuedCount);
            }
            else
            {
                _statusText.Text = $"Queued {queued} download(s), {errors.Count} failed: {errors[0]}";
                await LoadCandidatesAsync();
            }
        }
        finally
        {
            _busy = false;
            UpdateSummary();
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024d;
        if (kb < 1024) return $"{kb:0.#} KiB";
        double mb = kb / 1024d;
        if (mb < 1024) return $"{mb:0.#} MiB";
        double gb = mb / 1024d;
        return $"{gb:0.##} GiB";
    }
}
