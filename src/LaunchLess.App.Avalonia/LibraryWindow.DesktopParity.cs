using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.App.Avalonia.Overlay;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private enum LibraryViewMode { List, Grid, Table }
    private LibraryViewMode _viewMode = LibraryViewMode.Grid;
    private string _sidebarFilter = "all";
    private LibraryEntry[] _visibleEntries = [];
    private LinuxStatusNotifierTray? _tray;
    private LinuxPlatform? _platform;
    private LinuxQuickControls? _quickControls;
    private GameOverlayWindow? _gameOverlayDialog;
    private bool _closeToTrayEnabled;
    private bool _forceExitRequested;
    private bool _syncingMusicVolume;
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _audioFocusTimer;
    private DispatcherTimer? _inlineNotesDebounceTimer;
    private Bitmap? _detailCoverBitmap;
    private Bitmap? _detailHeroBitmap;
    private readonly List<Bitmap> _galleryBitmaps = [];
    private readonly HttpClient _detailMediaHttp = new() { Timeout = TimeSpan.FromSeconds(12) };
    private CancellationTokenSource? _detailLoadCts;
    private bool _syncingInlineEdit;
    private bool _descriptionExpanded;
    private long? _inlineEditGameId;
    private string? _lastPcgwUrl;
    private IReadOnlyList<SidebarCollection> _sidebarCollections = [];

    // ---- Phase 0: Preference Key Alignment helpers ----
    internal static async Task MigrateAlignedPreferencesAsync(LibraryStore store, CancellationToken ct = default)
    {
        try
        {
            var prefs = await store.GetAllPreferencesAsync(ct);

            // 1. steam.id (read fallback from steam.openid.id, migrate on write)
            var steamId = prefs.GetValueOrDefault("steam.id");
            var legacySteamId = prefs.GetValueOrDefault("steam.openid.id");
            if (string.IsNullOrWhiteSpace(steamId) && !string.IsNullOrWhiteSpace(legacySteamId))
            {
                await store.SetPreferenceAsync("steam.id", legacySteamId.Trim(), ct);
                await store.DeletePreferencesAsync(["steam.openid.id"], ct);
            }

            // 2. downloads.speedLimitBytesPerSecond (read fallback from downloads.maxSpeedBytesPerSecond)
            var speedLimit = prefs.GetValueOrDefault("downloads.speedLimitBytesPerSecond");
            var legacySpeedLimit = prefs.GetValueOrDefault("downloads.maxSpeedBytesPerSecond");
            if ((string.IsNullOrWhiteSpace(speedLimit) || speedLimit == "0")
                && !string.IsNullOrWhiteSpace(legacySpeedLimit) && legacySpeedLimit != "0")
            {
                await store.SetPreferenceAsync("downloads.speedLimitBytesPerSecond", legacySpeedLimit.Trim(), ct);
            }

            // 3. controller.background.localImage / localVideo (fallback from legacy image / steamVideo)
            var localImg = prefs.GetValueOrDefault("controller.background.localImage");
            var legacyImg = prefs.GetValueOrDefault("controller.background.image");
            if (string.IsNullOrWhiteSpace(localImg) && !string.IsNullOrWhiteSpace(legacyImg))
            {
                await store.SetPreferenceAsync("controller.background.localImage", legacyImg, ct);
            }

            var localVid = prefs.GetValueOrDefault("controller.background.localVideo");
            var legacyVid = prefs.GetValueOrDefault("controller.background.steamVideo");
            if (string.IsNullOrWhiteSpace(localVid) && !string.IsNullOrWhiteSpace(legacyVid))
            {
                await store.SetPreferenceAsync("controller.background.localVideo", legacyVid, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("Preferences", "Preference key alignment check skipped.", ex);
        }
    }

    internal static async Task<string?> ReadSteamIdPreferenceAsync(LibraryStore store, CancellationToken ct = default)
    {
        var primary = await store.GetPreferenceAsync("steam.id", ct);
        if (!string.IsNullOrWhiteSpace(primary)) return primary.Trim();
        var legacy = await store.GetPreferenceAsync("steam.openid.id", ct);
        return string.IsNullOrWhiteSpace(legacy) ? null : legacy.Trim();
    }

    internal static async Task WriteSteamIdPreferenceAsync(LibraryStore store, string steamId, CancellationToken ct = default)
    {
        await store.SetPreferenceAsync("steam.id", steamId.Trim(), ct);
        await store.DeletePreferencesAsync(["steam.openid.id"], ct);
    }

    internal static async Task<long> ReadSpeedLimitPreferenceAsync(LibraryStore store, CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync("downloads.speedLimitBytesPerSecond", ct)
            ?? await store.GetPreferenceAsync("downloads.maxSpeedBytesPerSecond", ct);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : 0;
    }

    private async Task ApplyAlignedBackgroundPreferencesAsync(LibraryStore store, CancellationToken ct)
    {
        var localImage = await store.GetPreferenceAsync("controller.background.localImage", ct)
            ?? await store.GetPreferenceAsync("controller.background.image", ct);
        var localVideo = await store.GetPreferenceAsync("controller.background.localVideo", ct)
            ?? await store.GetPreferenceAsync("controller.background.steamVideo", ct);

        var normalizedImg = string.IsNullOrWhiteSpace(localImage) ? null : localImage;
        var normalizedVid = string.IsNullOrWhiteSpace(localVideo) ? null : localVideo;
        if (!string.Equals(_activeBackgroundImage, normalizedImg, StringComparison.Ordinal)
            || !string.Equals(_activeSteamBackgroundVideo, normalizedVid, StringComparison.Ordinal))
        {
            _activeBackgroundImage = normalizedImg;
            _activeSteamBackgroundVideo = normalizedVid;
            ApplyAppearanceToLibraryWindow(
                AvaloniaAppearanceService.Current,
                _activeBackgroundStyle,
                _activeBackgroundImage,
                _activeBackgroundShading,
                _activeSteamBackgroundVideo);
        }
    }

    private void InitializeInlineEditControls()
    {
        _syncingInlineEdit = true;
        try
        {
            if (this.FindControl<ComboBox>("InlineStatusCombo") is { } statusCombo)
            {
                statusCombo.ItemsSource = GameCompletionStatus.AllIds
                    .Select(GameCompletionStatus.TranslateLabel)
                    .ToArray();
                statusCombo.SelectedIndex = 0;
            }
            if (this.FindControl<ComboBox>("InlineRatingCombo") is { } ratingCombo)
            {
                var ratings = new List<string> { "—" };
                for (var i = 1; i <= 10; i++) ratings.Add($"★ {i} / 10");
                ratingCombo.ItemsSource = ratings;
                ratingCombo.SelectedIndex = 0;
            }
        }
        finally
        {
            _syncingInlineEdit = false;
        }
    }

    private void ToggleSidebarClicked(object? sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        ApplySidebarCollapsedState();
    }

    private void SidebarCategoryClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        _sidebarFilter = tag;
        if (tag is "all" or "favorites" or "installed" or "emulated")
        {
            _quickFilter = tag;
            UpdateQuickFilterPillsUi();
        }
        FilterGames();
        ShowToast($"Filter: {tag}");
    }

    private LibraryEntry[] ApplySidebarFilter(LibraryEntry[] entries) => _sidebarFilter switch
    {
        "favorites" => entries.Where(e => e.Game?.IsFavorite == true).ToArray(),
        "installed" => entries.Where(e => e.CanPlay).ToArray(),
        "emulated" => entries.Where(e => e.LocalCopy?.Store == "Emulador" || e.Game?.SourceCopies.Any(c => c.Store == "Emulador") == true).ToArray(),
        var s when s.StartsWith("store:", StringComparison.Ordinal) =>
            entries.Where(e => string.Equals(e.Source, s[6..], StringComparison.OrdinalIgnoreCase)).ToArray(),
        var c when c.StartsWith("collection:", StringComparison.Ordinal) && long.TryParse(c[11..], out var colId) =>
            _collectionsById.TryGetValue(colId, out var ids)
                ? entries.Where(e => e.GameId is { } gid && ids.Contains(gid)).ToArray()
                : entries,
        _ => entries
    };

    private async Task RefreshSidebarFacetsAsync()
    {
        if (_closed) return;
        if (this.FindControl<StackPanel>("SidebarStoresPanel") is { } storesPanel)
        {
            storesPanel.Children.Clear();
            foreach (var store in _entries.Select(e => e.Source).Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase))
            {
                var btn = new Button { Content = store, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "store:" + store };
                btn.Click += SidebarCategoryClicked;
                storesPanel.Children.Add(btn);
            }
        }
        if (_session is { } session && this.FindControl<StackPanel>("SidebarCollectionsPanel") is { } colPanel)
        {
            colPanel.Children.Clear();
            try
            {
                var collections = await session.Store.GetSidebarCollectionsAsync(_closing.Token);
                _sidebarCollections = collections;
                foreach (var col in collections)
                {
                    var btn = new Button { Content = col.Name, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "collection:" + col.Id };
                    btn.Click += SidebarCategoryClicked;
                    colPanel.Children.Add(btn);
                }
            }
            catch { }
        }
        SyncHeaderCombosFromState();
        RebuildSidebarGamesTree();
    }

    private void CycleViewModeClicked(object? sender, RoutedEventArgs e)
    {
        _viewMode = _viewMode switch
        {
            LibraryViewMode.List => LibraryViewMode.Grid,
            LibraryViewMode.Grid => LibraryViewMode.Table,
            _ => LibraryViewMode.List
        };
        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        var modeBtn = this.FindControl<Button>("ViewModeButton");
        var groupedScroll = this.FindControl<ScrollViewer>("GroupedListScroll");
        var gridScroll = this.FindControl<ScrollViewer>("CoverGridScroll");
        var tableContainer = this.FindControl<Grid>("TableViewContainer");
        var emptyState = this.FindControl<StackPanel>("LibraryEmptyState");

        SyncViewToggleButtons();

        if (modeBtn is not null)
            modeBtn.Content = _viewMode switch
            {
                LibraryViewMode.Grid => Loc.T("UiViewGrid", "View: Grid"),
                LibraryViewMode.Table => Loc.T("UiViewTable", "View: Table"),
                _ => Loc.T("UiViewList", "View: List")
            };

        var hasGames = _visibleEntries.Length > 0;
        var useGroupedList = hasGames && _viewMode == LibraryViewMode.List && _groupField != LibraryGroupField.None;
        _gamesView.IsVisible = hasGames && _viewMode == LibraryViewMode.List && !useGroupedList;
        if (groupedScroll is not null) groupedScroll.IsVisible = useGroupedList;
        if (gridScroll is not null) gridScroll.IsVisible = hasGames && _viewMode == LibraryViewMode.Grid;
        if (tableContainer is not null) tableContainer.IsVisible = hasGames && _viewMode == LibraryViewMode.Table;
        if (emptyState is not null) emptyState.IsVisible = !hasGames;

        if (!hasGames) return;
        if (useGroupedList) RebuildGroupedList();
        else if (_viewMode == LibraryViewMode.Grid) RebuildCoverGrid();
        else if (_viewMode == LibraryViewMode.Table) RebuildTableView();
    }

    private void RebuildGroupedList()
    {
        if (this.FindControl<StackPanel>("GroupedListHost") is not { } host) return;
        host.Children.Clear();
        var active = AvaloniaAppearanceService.Current;
        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var selectedBrush = AvaloniaAppearanceService.Brush(active, "SelectedBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var selectedKey = (_gamesView.SelectedItem as LibraryEntry)?.Key;

        var groups = _visibleEntries
            .GroupBy(GetGroupKey, StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);

        foreach (var group in groups)
        {
            var groupHeader = new TextBlock
            {
                Text = $"{group.Key}  ({group.Count()})",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = mutedBrush,
                Margin = new Thickness(4, 4, 4, 2)
            };
            host.Children.Add(groupHeader);

            var groupPanel = new StackPanel { Spacing = 3 };
            foreach (var entry in group)
            {
                var captured = entry;
                var row = new Border
                {
                    Background = captured.Key == selectedKey ? selectedBrush : surfaceBrush,
                    BorderBrush = lineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            new TextBlock { Text = captured.Title, TextTrimming = TextTrimming.CharacterEllipsis },
                            WithColumn(new TextBlock { Text = captured.Source, FontSize = 12, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center }, 1)
                        }
                    }
                };
                row.PointerPressed += (_, args) =>
                {
                    if (args.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                    {
                        _gamesView.SelectedItem = captured;
                        UpdateSelection();
                        if (args.ClickCount >= 2) PlayGame();
                        else RebuildGroupedList();
                    }
                };
                row.ContextRequested += (_, args) =>
                {
                    _gamesView.SelectedItem = captured;
                    UpdateSelection();
                    OpenContextMenuForEntry(row, captured);
                    args.Handled = true;
                };
                groupPanel.Children.Add(row);
            }
            host.Children.Add(groupPanel);
        }
    }

    private void RebuildCoverGrid()
    {
        if (this.FindControl<ContentControl>("CoverGridHost") is not { } host) return;
        var panel = new JustifiedCoverPanel
        {
            ItemWidth = 166,
            TargetRowHeight = 316,
            ItemSpacing = 16
        };
        foreach (var entry in _visibleEntries)
            panel.Children.Add(BuildWindowsCoverCard(entry, double.NaN, 244));
        host.Content = panel;
    }

    private void TableHeaderSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string col }) return;
        var clickedField = col switch
        {
            "store" => LibrarySortField.Store,
            "status" => LibrarySortField.CompletionStatus,
            "playtime" => LibrarySortField.Playtime,
            "lastPlayed" => LibrarySortField.LastPlayed,
            "hltb" => LibrarySortField.HltbMain,
            "rating" => LibrarySortField.Rating,
            "installed" => LibrarySortField.Installed,
            _ => LibrarySortField.Title
        };
        if (_sortField == clickedField)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortField = clickedField;
            _sortDescending = clickedField is LibrarySortField.Playtime or LibrarySortField.LastPlayed or LibrarySortField.Rating or LibrarySortField.Installed;
        }
        UpdateSortDirectionUi();
        FilterGames();
    }

    private void UpdateTableHeaderIndicators()
    {
        var arrow = _sortDescending ? " ▼" : " ▲";
        var headers = new (string Name, LibrarySortField Field, string Key, string Fallback)[]
        {
            ("TblHdrTitle", LibrarySortField.Title, "UiColTitle", "Title"),
            ("TblHdrStore", LibrarySortField.Store, "UiColStore", "Store"),
            ("TblHdrStatus", LibrarySortField.CompletionStatus, "UiColStatus", "Status"),
            ("TblHdrPlaytime", LibrarySortField.Playtime, "UiColPlaytime", "Playtime"),
            ("TblHdrLastPlayed", LibrarySortField.LastPlayed, "UiColLastPlayed", "Last played"),
            ("TblHdrHltb", LibrarySortField.HltbMain, "UiColHltb", "HLTB"),
            ("TblHdrRating", LibrarySortField.Rating, "UiColRating", "Rating"),
            ("TblHdrInstall", LibrarySortField.Installed, "UiColInstall", "Install / Size")
        };
        foreach (var (name, field, key, fallback) in headers)
        {
            if (this.FindControl<Button>(name) is { } btn)
                btn.Content = Loc.T(key, fallback) + (_sortField == field ? arrow : "");
        }
    }

    private void RebuildTableView()
    {
        if (this.FindControl<ListBox>("TableViewList") is not { } table) return;
        UpdateTableHeaderIndicators();
        var mutedBrush = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "MutedBrush");

        var rows = new Control[_visibleEntries.Length];
        for (var i = 0; i < _visibleEntries.Length; i++)
        {
            var entry = _visibleEntries[i];
            var playtime = entry.Game is { PlaytimeSeconds: > 0 } gPlay ? Game.FormatDuration(gPlay.PlaytimeSeconds) : "0 h";
            var status = entry.Game is { HasCompletionStatus: true } gStat ? gStat.CompletionStatusLabel : "—";
            var lastPlayed = entry.Game?.LastPlayedShortLabel ?? "—";
            var hltbMins = GetEntryHltbMainMinutes(entry);
            var hltbText = hltbMins > 0 ? GameHowLongToBeat.FormatMinutes(hltbMins) : "—";
            var ratingText = FormatRatingShort(entry);
            var installText = entry.CanPlay
                ? (entry.ManagedInstallation is { TargetPlatform: DownloadTargetPlatform.LinuxProton }
                    ? "Installed (Proton)"
                    : Loc.T("UiInstalled", "Installed"))
                : (HasWindowsOnlyCopy(entry) ? "Windows" : "—");
            var titleText = entry.Game?.IsFavorite == true ? $"★ {entry.Title}" : entry.Title;

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("24*,12*,11*,10*,13*,10*,8*,12*"),
                ColumnSpacing = 4,
                Tag = entry
            };
            grid.Children.Add(TableCell(titleText, null, FontWeight.Medium));
            grid.Children.Add(WithColumn(TableCell(entry.Source, mutedBrush), 1));
            grid.Children.Add(WithColumn(TableCell(status, mutedBrush), 2));
            grid.Children.Add(WithColumn(TableCell(playtime, mutedBrush), 3));
            grid.Children.Add(WithColumn(TableCell(lastPlayed, mutedBrush), 4));
            grid.Children.Add(WithColumn(TableCell(hltbText, mutedBrush), 5));
            grid.Children.Add(WithColumn(TableCell(ratingText, mutedBrush), 6));
            grid.Children.Add(WithColumn(TableCell(installText, mutedBrush), 7));
            rows[i] = grid;
        }

        table.ItemsSource = rows;
        var currentKey = (_gamesView.SelectedItem as LibraryEntry)?.Key;
        var idx = Array.FindIndex(_visibleEntries, e => e.Key == currentKey);
        if (idx >= 0) table.SelectedIndex = idx;
    }

    private static TextBlock TableCell(string text, IBrush? fg, FontWeight weight = FontWeight.Normal) => new()
    {
        Text = text,
        FontSize = 12,
        FontWeight = weight,
        Foreground = fg ?? AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "TextBrush"),
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center
    };

    private string FormatRatingShort(LibraryEntry entry)
    {
        if (entry.GameId is { } gid && _metadataSnapshots.TryGetValue(gid, out var snap))
        {
            var user = snap.GetValue(GameMetadataField.UserRating);
            if (!string.IsNullOrWhiteSpace(user)) return $"★{user}/10";
            var ext = snap.GetValue(GameMetadataField.ProviderRating);
            if (!string.IsNullOrWhiteSpace(ext)) return $"{ext}%";
        }
        return "—";
    }

    private static string FormatBytesShort(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.1} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0} MB";
        return Loc.T("UiInstalled", "Installed");
    }

    private void TableSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox lb && lb.SelectedIndex >= 0 && lb.SelectedIndex < _visibleEntries.Length)
        {
            _gamesView.SelectedItem = _visibleEntries[lb.SelectedIndex];
            UpdateSelection();
        }
    }

    // ---- Rich Context Menu ----
    private void LibraryItemContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control target) return;
        LibraryEntry? entry = null;
        if (e.Source is Visual v)
        {
            var item = v.FindAncestorOfType<ListBoxItem>();
            if (item?.DataContext is LibraryEntry directEntry)
                entry = directEntry;
            else if (item?.Content is Control { Tag: LibraryEntry taggedEntry })
                entry = taggedEntry;
        }
        entry ??= _gamesView.SelectedItem as LibraryEntry;
        if (entry is null) return;
        _gamesView.SelectedItem = entry;
        UpdateSelection();
        OpenContextMenuForEntry(target, entry);
        e.Handled = true;
    }

    private void OpenContextMenuForEntry(Control target, LibraryEntry entry)
    {
        var menu = new ContextMenu();
        var items = new List<object>();

        if (entry.CanPlay)
            items.Add(MenuAction(Loc.T("UiPlay", "Play"), PlayGame, enabled: !_busy && _gameSession is null));
        if (entry.DownloadCopy is not null)
            items.Add(MenuAction(
                entry.ManagedInstallation is null ? Loc.T("UiInstall", "Install") : Loc.T("UiManageInstallation", "Manage installation"),
                () => InstallClicked(null, new RoutedEventArgs()),
                enabled: !_busy && _downloads is not null));
        if (entry.ManagedInstallation is not null)
            items.Add(MenuAction(Loc.T("UiUninstall", "Uninstall"), () => UninstallClicked(null, new RoutedEventArgs()), enabled: !_busy && _gameSession is null));

        items.Add(new Separator());

        if (entry.Game is { } game)
        {
            items.Add(MenuAction(Loc.T("UiEditGame", "Edit metadata"), () => EditGameClicked(null, new RoutedEventArgs()), enabled: !_busy && _gameSession is null));
            items.Add(MenuAction(Loc.T("UiRefreshMetadata", "Refresh metadata & images"), () => _ = RefreshSelectedGameMetadataAsync(entry), enabled: !_busy));
            items.Add(MenuAction(Loc.T("UiManageGroup", "Manage game group / duplicates"), () => _ = OpenGameGroupManagerAsync(game.Id)));
        }

        if (ResolveStorePageUrl(entry) is { } storeUrl)
            items.Add(MenuAction(Loc.T("UiOpenStorePage", "Open store page in Integrated Browser"), () => _ = OpenBrowserAsync(storeUrl)));

        if (entry.GameId is > 0)
        {
            items.Add(new Separator());
            items.Add(MenuAction(Loc.T("UiBackUpSaves", "Back up saves"), () => SaveBackupClicked(null, new RoutedEventArgs()), enabled: !_busy && _gameSession is null && entry.CanPlay));
            if (Control<Button>("CloudSavesButton").IsVisible)
                items.Add(MenuAction(Loc.T("UiCloudSaves", "Cloud saves"), () => CloudSavesClicked(null, new RoutedEventArgs()), enabled: !_busy && _gameSession is null));
            items.Add(MenuAction(Loc.T("UiAchievements", "View achievements"), () => AchievementsClicked(null, new RoutedEventArgs()), enabled: !_busy));
        }

        if (entry.Game is { } orgGame)
        {
            items.Add(new Separator());
            if (_sidebarCollections.Count > 0)
            {
                var colMenu = new MenuItem { Header = Loc.T("UiAddToCollection", "Add to collection") };
                var colChildren = new List<object>();
                foreach (var col in _sidebarCollections)
                {
                    var included = _collectionsById.TryGetValue(col.Id, out var members) && members.Contains(orgGame.Id);
                    var capturedCol = col;
                    var capturedIncluded = included;
                    colChildren.Add(MenuAction(
                        (included ? "✓ " : "   ") + col.Name,
                        () => _ = ToggleGameCollectionAsync(orgGame.Id, capturedCol.Id, !capturedIncluded)));
                }
                colMenu.ItemsSource = colChildren;
                items.Add(colMenu);
            }
            items.Add(MenuAction(
                orgGame.IsFavorite ? Loc.T("UiRemoveFavorite", "Remove favorite") : Loc.T("UiFavorite", "Add favorite"),
                () => FavoriteClicked(null, new RoutedEventArgs())));
            items.Add(MenuAction(
                orgGame.IsHidden ? Loc.T("UiUnhideGame", "Unhide game") : Loc.T("UiHideGame", "Hide game"),
                () => _ = ToggleHiddenAsync(orgGame.Id, !orgGame.IsHidden)));
        }

        if (ResolveInstallFolder(entry) is { } folder)
        {
            items.Add(new Separator());
            items.Add(MenuAction(Loc.T("UiOpenInstallFolder", "Open install folder"), () => OpenFolderOnLinux(folder)));
        }

        menu.ItemsSource = items;
        target.ContextMenu = menu;
        menu.Open(target);
    }

    private static MenuItem MenuAction(string header, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private async Task ToggleGameCollectionAsync(long gameId, long collectionId, bool include)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            await session.Store.SetGameCollectionMembershipAsync(gameId, collectionId, include, _closing.Token);
            await RefreshLibraryAsync();
            await RefreshSidebarFacetsAsync();
        });
    }

    private async Task ToggleHiddenAsync(long gameId, bool hide)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            await session.Store.SetHiddenAsync(gameId, hide, _closing.Token);
            await RefreshLibraryAsync();
            ShowToast(hide ? "Game hidden." : "Game restored to library.");
        });
    }

    private static string? ResolveStorePageUrl(LibraryEntry entry)
    {
        var steamId = entry.SteamAppId ?? entry.SteamMediaId
            ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId;
        if (!string.IsNullOrWhiteSpace(steamId) && uint.TryParse(steamId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
            return $"https://store.steampowered.com/app/{appId}/";

        var store = entry.LocalCopy?.Store ?? entry.DownloadCopy?.Store ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired)?.Store;
        return store switch
        {
            "Epic" => $"https://store.epicgames.com/browse?q={Uri.EscapeDataString(entry.Title)}",
            "GOG" => $"https://www.gog.com/en/games?query={Uri.EscapeDataString(entry.Title)}",
            "Itch" => $"https://itch.io/search?q={Uri.EscapeDataString(entry.Title)}",
            "Xbox" => $"https://www.xbox.com/search?q={Uri.EscapeDataString(entry.Title)}",
            _ => $"https://store.steampowered.com/search/?term={Uri.EscapeDataString(entry.Title)}"
        };
    }

    private static string? ResolveInstallFolder(LibraryEntry entry)
    {
        if (entry.ManagedInstallation is { InstallPath.Length: > 0 } managed && Directory.Exists(managed.InstallPath))
            return managed.InstallPath;
        if (entry.LocalCopy is { } copy)
        {
            if (!string.IsNullOrWhiteSpace(copy.WorkingDirectory) && Directory.Exists(copy.WorkingDirectory))
                return copy.WorkingDirectory;
            if (!string.IsNullOrWhiteSpace(copy.LaunchTarget) && File.Exists(copy.LaunchTarget))
                return Path.GetDirectoryName(copy.LaunchTarget);
        }
        return null;
    }

    private void OpenFolderOnLinux(string folderPath)
    {
        try
        {
            var uri = new Uri(folderPath).AbsoluteUri;
            _ = XdgPortalClient.TryOpenUriAsync(uri);
            ShowToast($"Opened {folderPath}");
        }
        catch (Exception ex)
        {
            RecordError("Folder", ex);
        }
    }

    private void OpenStorePageClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is not LibraryEntry entry) return;
        if (ResolveStorePageUrl(entry) is { } url)
            _ = OpenBrowserAsync(url);
    }

    private void RefreshGameMetadataClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is LibraryEntry entry)
            _ = RefreshSelectedGameMetadataAsync(entry);
    }

    private async Task RefreshSelectedGameMetadataAsync(LibraryEntry entry)
    {
        if (_session is not { } session || entry.Game is not { } game) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            _status.Text = $"Refreshing metadata & images for {game.Title}…";
            var updated = false;

            if (_coreServices is { } core)
            {
                // 1) Try Steam / Store details
                var steamCopy = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam");
                var steamIdText = entry.SteamAppId ?? entry.SteamMediaId ?? steamCopy?.ExternalId;
                if (uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                {
                    var details = await core.StoreDetails.GetSteamDetailsAsync(appId, ct);
                    if (details is not null && details.Fields.Count > 0)
                    {
                        var fieldEdits = new Dictionary<GameMetadataField, MetadataFieldEdit>();
                        foreach (var (f, val) in details.Fields)
                        {
                            if (!string.IsNullOrWhiteSpace(val))
                                fieldEdits[f] = new MetadataFieldEdit(MetadataChangeAction.Set, val, MetadataFieldSource.Steam, steamIdText);
                        }
                        if (fieldEdits.Count > 0)
                        {
                            var preview = await session.Store.CreateMetadataPreviewAsync([new GameMetadataEdit(game.Id, fieldEdits, new Dictionary<MetadataImageRole, MetadataImageEdit>())], ct);
                            if (preview.Items.Count > 0)
                            {
                                await session.Store.SaveMetadataPreviewItemAsync(preview.Items[0], preview.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>(), ct);
                                updated = true;
                            }
                        }
                    }
                }

                // 2) Try IGDB enrichment (if configured)
                if (await core.IgdbEnrichment.IsConfiguredAsync(ct))
                {
                    var outcome = await core.IgdbEnrichment.EnsureIgdbMetadataForGameAsync(
                        game, entry.LocalCopy, forceRetry: true, trigger: MediaRequestTrigger.Manual, includePromotionalMedia: true, ct: ct);
                    updated |= outcome.Updated || outcome.ImagesUpdated;
                }
            }

            await RefreshLibraryAsync();
            ShowToast(updated ? $"Refreshed metadata for {game.Title}." : $"Metadata checked for {game.Title}.");
        });
    }

    internal static bool HasWindowsOnlyCopy(LibraryEntry? entry) =>
        entry is { CanPlay: false, Game: { } game }
        && game.SourceCopies.Any(c => !c.IsRetired && !string.IsNullOrWhiteSpace(c.LaunchTarget)
            && c.LaunchTarget.Length >= 3 && char.IsLetter(c.LaunchTarget[0]) && c.LaunchTarget[1] == ':');

    // ---- Enriched Game Detail Panel ----
    private void UpdateRichDetailPanel(LibraryEntry? entry)
    {
        var heroBanner = this.FindControl<Border>("GameHeroBanner");
        var heroImage = this.FindControl<Image>("GameHeroImage");
        var coverFrame = this.FindControl<Border>("GameCoverFrame");
        var coverImage = this.FindControl<Image>("GameCoverImage");
        var metaSummary = this.FindControl<TextBlock>("GameMetaSummary");
        var genresText = this.FindControl<TextBlock>("GameGenresText");
        var descSection = this.FindControl<Border>("DescriptionSection");
        var descText = this.FindControl<TextBlock>("GameDescriptionText");
        var toggleDescBtn = this.FindControl<Button>("ToggleDescriptionButton");
        var gallerySection = this.FindControl<Border>("MediaGallerySection");
        var galleryStrip = this.FindControl<StackPanel>("MediaGalleryStrip");
        var externalGrid = this.FindControl<Grid>("ExternalInfoGrid");
        var hltbText = this.FindControl<TextBlock>("HltbSummaryText");
        var pcgwText = this.FindControl<TextBlock>("PcgwSummaryText");
        var inlineSection = this.FindControl<Border>("InlineQuickEditSection");
        var pcgwBtn = this.FindControl<Button>("PcGamingWikiButton");
        var storePageBtn = this.FindControl<Button>("OpenStorePageButton");
        var refreshMetaBtn = this.FindControl<Button>("RefreshGameMetadataButton");
        var groupBtn = this.FindControl<Button>("ManageGameGroupButton");
        var uninstallBtn = this.FindControl<Button>("UninstallButton");

        _detailLoadCts?.Cancel();
        _detailLoadCts?.Dispose();
        _detailLoadCts = null;
        _lastPcgwUrl = null;
        _descriptionExpanded = false;

        // Dispose previous bitmaps safely
        if (heroImage is not null) heroImage.Source = null;
        _detailHeroBitmap?.Dispose();
        _detailHeroBitmap = null;

        if (coverImage is not null) coverImage.Source = null;
        _detailCoverBitmap?.Dispose();
        _detailCoverBitmap = null;

        ClearGalleryBitmaps(galleryStrip);

        // Hero banner (always visible so Back to Library button stays accessible)
        if (heroBanner is not null && heroImage is not null)
        {
            heroBanner.IsVisible = true;
            var heroCandidates = AvaloniaArtworkCache.GetHeroCandidates(entry?.Game, entry?.SteamAppId);
            if (heroCandidates.Count > 0)
                AvaloniaArtworkCache.LoadIntoImage(heroImage, heroCandidates, 1280, null, _closing.Token);
        }

        // Cover art
        if (coverImage is not null && coverFrame is not null)
        {
            var coverCandidates = AvaloniaArtworkCache.GetCoverCandidates(entry?.Game, entry?.SteamAppId);
            if (coverCandidates.Count > 0)
            {
                coverFrame.IsVisible = true;
                AvaloniaArtworkCache.LoadIntoImage(coverImage, coverCandidates, 320, loaded =>
                {
                    coverFrame.IsVisible = loaded;
                }, _closing.Token);
            }
            else
            {
                coverFrame.IsVisible = false;
            }
        }

        GameMetadataSnapshot? snapshot = null;
        if (entry?.GameId is { } gid) _metadataSnapshots.TryGetValue(gid, out snapshot);

        if (metaSummary is not null)
        {
            if (entry?.Game is { } g)
            {
                var bits = new List<string>();
                if (g.PlaytimeSeconds > 0) bits.Add($"{g.PlaytimeSeconds / 3600d:0.1} h played");
                if (g.HasCompletionStatus) bits.Add(g.CompletionStatusLabel);
                if (!string.IsNullOrWhiteSpace(g.Platform)) bits.Add(g.Platform);
                if (snapshot?.GetDisplayValue(GameMetadataField.ReleaseDate) is { Length: > 0 } rel) bits.Add(rel);
                if (snapshot?.GetValue(GameMetadataField.UserRating) is { Length: > 0 } ur) bits.Add($"★ {ur}/10");
                else if (snapshot?.GetValue(GameMetadataField.ProviderRating) is { Length: > 0 } pr) bits.Add($"Critic {pr}%");
                if (g.IsFavorite) bits.Add("★ Favorite");
                metaSummary.Text = string.Join(" · ", bits);
                metaSummary.IsVisible = bits.Count > 0;
            }
            else metaSummary.IsVisible = false;
        }

        if (genresText is not null)
        {
            var metaBits = new List<string>();
            if (snapshot?.GetDisplayValue(GameMetadataField.Genres) is { Length: > 0 } genres) metaBits.Add(genres);
            if (snapshot?.GetDisplayValue(GameMetadataField.Developers) is { Length: > 0 } devs) metaBits.Add(devs);
            if (!string.IsNullOrWhiteSpace(entry?.Game?.Collections)) metaBits.Add($"Collections: {entry.Game.Collections}");
            genresText.Text = string.Join(" · ", metaBits);
            genresText.IsVisible = metaBits.Count > 0;
        }

        // Description
        var savedDesc = snapshot?.GetDisplayValue(GameMetadataField.Description);
        ApplyDescriptionText(descSection, descText, toggleDescBtn, savedDesc);

        // Action buttons visibility
        if (pcgwBtn is not null) { pcgwBtn.IsVisible = entry is not null; pcgwBtn.IsEnabled = !_busy && entry is not null; }
        if (storePageBtn is not null) { storePageBtn.IsVisible = entry is not null; storePageBtn.IsEnabled = !_busy && entry is not null; }
        if (refreshMetaBtn is not null) { refreshMetaBtn.IsVisible = entry?.Game is not null; refreshMetaBtn.IsEnabled = !_busy && entry?.Game is not null; }
        if (groupBtn is not null) { groupBtn.IsVisible = entry?.Game is not null; groupBtn.IsEnabled = !_busy && entry?.Game is not null; }
        if (uninstallBtn is not null)
        {
            uninstallBtn.IsVisible = entry?.ManagedInstallation is not null;
            uninstallBtn.IsEnabled = !_busy && _gameSession is null && uninstallBtn.IsVisible;
        }

        // HLTB & PCGamingWiki cards
        if (externalGrid is not null)
        {
            externalGrid.IsVisible = entry is not null;
            if (hltbText is not null)
            {
                if (entry?.GameId is { } hltbGid && _hltbByGameId.TryGetValue(hltbGid, out var cachedHltb) && cachedHltb.HasAnyEstimate)
                    hltbText.Text = FormatHltbMultiline(cachedHltb);
                else
                    hltbText.Text = entry is null ? "" : "No HLTB estimate cached yet. Click Lookup HLTB to fetch.";
            }
            if (pcgwText is not null)
                pcgwText.Text = entry is null ? "" : "Looking up PCGamingWiki…";
        }

        // Inline Quick Edit (Notes, Completion Status, Rating, Tags)
        PopulateInlineQuickEdit(entry, snapshot, inlineSection);

        if (gallerySection is not null) gallerySection.IsVisible = false;

        // Kick off asynchronous enrichment (description if missing, screenshots/trailers, PCGamingWiki, notes, achievements)
        if (entry is not null && !_closed)
        {
            _detailLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            var ct = _detailLoadCts.Token;
            _ = LoadEnrichedGameDetailsAsync(entry, snapshot, ct);
            _ = LoadInlineGameAchievementsAsync(entry, ct);
        }
        else if (this.FindControl<Border>("AchievementsSection") is { } achSec)
        {
            achSec.IsVisible = false;
        }
    }

    private void ApplyDescriptionText(Border? section, TextBlock? text, Button? toggleBtn, string? description)
    {
        if (section is null || text is null) return;
        var cleaned = description?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            section.IsVisible = false;
            return;
        }
        text.Text = cleaned;
        text.MaxLines = _descriptionExpanded ? 0 : 5;
        section.IsVisible = true;
        if (toggleBtn is not null)
        {
            toggleBtn.IsVisible = cleaned.Length > 260;
            toggleBtn.Content = _descriptionExpanded ? "Show less" : "Show more";
        }
    }

    private void ToggleDescriptionClicked(object? sender, RoutedEventArgs e)
    {
        _descriptionExpanded = !_descriptionExpanded;
        if (this.FindControl<TextBlock>("GameDescriptionText") is { } text)
            text.MaxLines = _descriptionExpanded ? 0 : 5;
        if (this.FindControl<Button>("ToggleDescriptionButton") is { } btn)
            btn.Content = _descriptionExpanded ? "Show less" : "Show more";
    }

    private void PopulateInlineQuickEdit(LibraryEntry? entry, GameMetadataSnapshot? snapshot, Border? inlineSection)
    {
        if (inlineSection is null) return;
        _inlineNotesDebounceTimer?.Stop();
        if (entry?.Game is not { } game)
        {
            _inlineEditGameId = null;
            inlineSection.IsVisible = false;
            return;
        }

        _inlineEditGameId = game.Id;
        inlineSection.IsVisible = true;
        _syncingInlineEdit = true;
        try
        {
            if (this.FindControl<ComboBox>("InlineStatusCombo") is { } statusCombo)
            {
                var idx = GameCompletionStatus.AllIds.ToList().IndexOf(GameCompletionStatus.Normalize(game.CompletionStatus));
                statusCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            if (this.FindControl<ComboBox>("InlineRatingCombo") is { } ratingCombo)
            {
                var ratingVal = snapshot?.GetValue(GameMetadataField.UserRating);
                if (int.TryParse(ratingVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 10)
                    ratingCombo.SelectedIndex = parsed;
                else
                    ratingCombo.SelectedIndex = 0;
            }
            if (this.FindControl<TextBox>("InlineTagsBox") is { } tagsBox)
                tagsBox.Text = game.Tags ?? "";
            if (this.FindControl<TextBox>("InlineNotesBox") is { } notesBox)
                notesBox.Text = "";
            if (this.FindControl<TextBlock>("InlineSavedIndicator") is { } savedInd)
                savedInd.Text = "";
        }
        finally
        {
            _syncingInlineEdit = false;
        }
    }

    private async Task LoadEnrichedGameDetailsAsync(LibraryEntry entry, GameMetadataSnapshot? snapshot, CancellationToken ct)
    {
        try
        {
            // 1. Load personal note from SQLite
            if (_session is { } session && entry.GameId is { } gameId)
            {
                try
                {
                    var note = await session.Store.GetGameNoteAsync(gameId, ct);
                    if (!ct.IsCancellationRequested && _inlineEditGameId == gameId
                        && this.FindControl<TextBox>("InlineNotesBox") is { } notesBox)
                    {
                        _syncingInlineEdit = true;
                        try { notesBox.Text = note.Content ?? ""; }
                        finally { _syncingInlineEdit = false; }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch { }
            }

            // 1b. Load cropped transparent game title logo into GameHeroLogoImage
            _ = LoadDetailHeroLogoAsync(entry, ct);

            // 2. Fetch description from Steam Store / IGDB if missing
            if (string.IsNullOrWhiteSpace(snapshot?.GetDisplayValue(GameMetadataField.Description))
                && _coreServices is { } core)
            {
                _ = LoadLiveDescriptionAsync(entry, core, ct);
            }

            // 3. Load Screenshots & Trailers gallery
            _ = LoadMediaGalleryAsync(entry, ct);

            // 4. Live PCGamingWiki lookup
            _ = LoadPcGamingWikiDetailsAsync(entry, ct);
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadDetailHeroLogoAsync(LibraryEntry entry, CancellationToken ct)
    {
        var logoImg = this.FindControl<Image>("GameHeroLogoImage");
        if (logoImg is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            logoImg.Source = null;
            logoImg.IsVisible = false;
        });

        var candidates = AvaloniaArtworkCache.GetLogoCandidates(entry.Game, entry.SteamAppId);
        if (candidates.Count > 0)
        {
            var loaded = false;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed) { tcs.TrySetResult(false); return; }
                AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, candidates, 680, ok =>
                {
                    loaded = ok;
                    if (!ct.IsCancellationRequested && !_closed) logoImg.IsVisible = ok;
                    tcs.TrySetResult(ok);
                }, ct);
            });
            try { await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch { }
            if (loaded || ct.IsCancellationRequested || _closed) return;
        }

        if (entry.Game is { } game && _coreServices?.MediaGallery is { } gallery)
        {
            try
            {
                var foundPath = await gallery.FindTitleLogoAsync(game, ct);
                if (!string.IsNullOrWhiteSpace(foundPath) && !ct.IsCancellationRequested && !_closed)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ct.IsCancellationRequested || _closed) return;
                        AvaloniaArtworkCache.LoadLogoIntoImage(logoImg, [foundPath], 680, ok =>
                        {
                            if (!ct.IsCancellationRequested && !_closed) logoImg.IsVisible = ok;
                        }, ct);
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }
    }

    private async Task LoadLiveDescriptionAsync(LibraryEntry entry, AvaloniaCoreServices core, CancellationToken ct)
    {
        try
        {
            string? fetchedDesc = null;
            var steamIdText = entry.SteamAppId ?? entry.SteamMediaId
                ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId;
            if (uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
            {
                var details = await core.StoreDetails.GetSteamDetailsAsync(appId, ct);
                if (details?.Fields.TryGetValue(GameMetadataField.Description, out var d) == true && !string.IsNullOrWhiteSpace(d))
                {
                    fetchedDesc = d;
                    if (_session is { } session && entry.GameId is { } gid)
                    {
                        try
                        {
                            var edits = new Dictionary<GameMetadataField, MetadataFieldEdit>
                            {
                                [GameMetadataField.Description] = new(MetadataChangeAction.Set, d, MetadataFieldSource.Steam, steamIdText)
                            };
                            var preview = await session.Store.CreateMetadataPreviewAsync([new GameMetadataEdit(gid, edits, new Dictionary<MetadataImageRole, MetadataImageEdit>())], ct);
                            if (preview.Items.Count > 0)
                            {
                                await session.Store.SaveMetadataPreviewItemAsync(preview.Items[0], preview.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>(), ct);
                                var refreshedSnap = await session.Store.GetMetadataSnapshotAsync(gid, ct);
                                if (_metadataSnapshots is Dictionary<long, GameMetadataSnapshot> dict) dict[gid] = refreshedSnap;
                            }
                        }
                        catch { }
                    }
                }
            }
            else if (entry.Game is { } game && await core.IgdbEnrichment.IsConfiguredAsync(ct))
            {
                var outcome = await core.IgdbEnrichment.EnsureIgdbMetadataForGameAsync(game, entry.LocalCopy, trigger: MediaRequestTrigger.Selection, ct: ct);
                if (outcome.Updated && _session is { } session)
                {
                    var snap = await session.Store.GetMetadataSnapshotAsync(game.Id, ct);
                    fetchedDesc = snap.GetDisplayValue(GameMetadataField.Description);
                }
            }

            if (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(fetchedDesc))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || _closed) return;
                    ApplyDescriptionText(
                        this.FindControl<Border>("DescriptionSection"),
                        this.FindControl<TextBlock>("GameDescriptionText"),
                        this.FindControl<Button>("ToggleDescriptionButton"),
                        fetchedDesc);
                });
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task LoadMediaGalleryAsync(LibraryEntry entry, CancellationToken ct)
    {
        try
        {
            var localScreenshots = new List<string>();
            var remoteScreenshots = new List<string>();
            var trailers = new List<(string Label, string Source)>();

            if (_session is { } session && entry.GameId is { } gid)
            {
                var savedMedia = await session.Store.GetGameMediaPageAsync(gid, 0, 24, ct);
                foreach (var item in savedMedia)
                {
                    var asset = item.Asset;
                    if (asset.Kind is GameMediaKind.Trailer or GameMediaKind.PersonalClip)
                    {
                        var src = !string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath)
                            ? asset.LocalPath
                            : asset.SourceUri?.AbsoluteUri;
                        if (!string.IsNullOrWhiteSpace(src))
                        {
                            var label = !string.IsNullOrWhiteSpace(asset.LocalPath) ? Path.GetFileNameWithoutExtension(asset.LocalPath) : "Trailer";
                            trailers.Add((string.IsNullOrWhiteSpace(label) ? "Trailer" : label, src));
                        }
                    }
                    else if (asset.Kind is GameMediaKind.PromotionalScreenshot or GameMediaKind.PersonalScreenshot)
                    {
                        if (!string.IsNullOrWhiteSpace(asset.LocalPath) && File.Exists(asset.LocalPath))
                            localScreenshots.Add(asset.LocalPath);
                        else if (asset.SourceUri?.AbsoluteUri is { Length: > 0 } remoteUrl)
                            remoteScreenshots.Add(remoteUrl);
                    }
                }
            }

            // Unified cross-store official screenshot import & cache (Steam, Xbox, Epic, Battle.net, title-matched)
            if (entry.Game is { } galleryGame && _coreServices?.MediaGallery is { } mediaGallery)
            {
                try
                {
                    var importedShots = await mediaGallery.LoadScreenshotsAsync(galleryGame, entry.LocalCopy ?? entry.DownloadCopy, ct);
                    foreach (var shot in importedShots)
                    {
                        var shotAsset = shot.Asset;
                        if (!string.IsNullOrWhiteSpace(shotAsset.LocalPath) && File.Exists(shotAsset.LocalPath))
                        {
                            if (!localScreenshots.Contains(shotAsset.LocalPath, StringComparer.OrdinalIgnoreCase))
                                localScreenshots.Add(shotAsset.LocalPath);
                        }
                        else if (shotAsset.SourceUri?.AbsoluteUri is { Length: > 0 } shotUrl)
                        {
                            if (!remoteScreenshots.Contains(shotUrl, StringComparer.OrdinalIgnoreCase))
                                remoteScreenshots.Add(shotUrl);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            // Steam screenshots & trailers
            var steamIdText = entry.SteamAppId ?? entry.SteamMediaId
                ?? entry.Game?.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Steam")?.ExternalId;
            if ((!uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var resolvedAppId) || resolvedAppId == 0)
                && entry.Game is { } titleGame && _coreServices?.MediaGallery is { } idGallery)
            {
                var foundId = await idGallery.ResolveSteamAppIdAsync(titleGame, ct);
                if (!string.IsNullOrWhiteSpace(foundId)) steamIdText = foundId;
            }
            if (uint.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
            {
                if (remoteScreenshots.Count == 0)
                {
                    try
                    {
                        using var search = new SteamStoreAppSearchService();
                        var mediaMatch = await search.GetFeaturedOfferMediaAsync(appId, "US", ct);
                        if (mediaMatch?.StoreScreenshotUrls is { Count: > 0 } urls)
                            remoteScreenshots.AddRange(urls.Take(6));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
                if (trailers.Count == 0)
                {
                    try
                    {
                        using var trailerProvider = new SteamStoreTrailerProvider();
                        var foundTrailers = await trailerProvider.FindCandidatesForAppAsync(appId, ct);
                        foreach (var t in foundTrailers.Take(3))
                        {
                            if (t.SourceUri is not null)
                                trailers.Add((t.DisplayName ?? "Trailer", t.SourceUri.AbsoluteUri));
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }

            if (ct.IsCancellationRequested || (localScreenshots.Count == 0 && remoteScreenshots.Count == 0 && trailers.Count == 0))
                return;

            // Load local + remote thumbnail bitmaps off the UI thread
            var loadedThumbs = new List<(string Label, string FullSource, Bitmap? Thumb, bool IsTrailer)>();
            foreach (var (label, src) in trailers.Take(3))
                loadedThumbs.Add((label, src, null, true));

            foreach (var path in localScreenshots.Take(6))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var fs = File.OpenRead(path);
                    loadedThumbs.Add((Path.GetFileName(path), path, Bitmap.DecodeToWidth(fs, 220), false));
                }
                catch { }
            }

            foreach (var url in remoteScreenshots.Take(6))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var resp = await _detailMediaHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode) continue;
                    if (resp.Content.Headers.ContentLength is > 4 * 1024 * 1024) continue;
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length > 4 * 1024 * 1024) continue;
                    using var ms = new MemoryStream(bytes);
                    loadedThumbs.Add(("Screenshot", url, Bitmap.DecodeToWidth(ms, 220), false));
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            if (ct.IsCancellationRequested)
            {
                foreach (var item in loadedThumbs) item.Thumb?.Dispose();
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed)
                {
                    foreach (var item in loadedThumbs) item.Thumb?.Dispose();
                    return;
                }
                var section = this.FindControl<Border>("MediaGallerySection");
                var strip = this.FindControl<StackPanel>("MediaGalleryStrip");
                if (section is null || strip is null)
                {
                    foreach (var item in loadedThumbs) item.Thumb?.Dispose();
                    return;
                }
                ClearGalleryBitmaps(strip);
                var active = AvaloniaAppearanceService.Current;
                var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
                var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");

                foreach (var (label, source, thumb, isTrailer) in loadedThumbs)
                {
                    if (thumb is not null) _galleryBitmaps.Add(thumb);
                    if (isTrailer)
                    {
                        var capturedSrc = source;
                        var capturedLabel = label;
                        var btn = new Button
                        {
                            Width = 176,
                            Height = 104,
                            Padding = new Thickness(10),
                            Background = surfaceBrush,
                            BorderBrush = lineBrush,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(8),
                            Content = new StackPanel
                            {
                                Spacing = 6,
                                VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Children =
                                {
                                    new TextBlock { Text = "▶", FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center },
                                    new TextBlock { Text = capturedLabel, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center }
                                }
                            }
                        };
                        btn.Click += async (_, _) => await PlayMediaSourceAsync(entry.Title, capturedSrc);
                        strip.Children.Add(btn);
                    }
                    else if (thumb is not null)
                    {
                        var capturedThumb = thumb;
                        var capturedSrc = source;
                        var frame = new Border
                        {
                            Width = 176,
                            Height = 104,
                            CornerRadius = new CornerRadius(8),
                            ClipToBounds = true,
                            BorderBrush = lineBrush,
                            BorderThickness = new Thickness(1),
                            Cursor = new Cursor(StandardCursorType.Hand),
                            Child = new Image { Source = capturedThumb, Stretch = Stretch.UniformToFill }
                        };
                        frame.PointerPressed += (_, _) => ShowScreenshotPreview(entry.Title, capturedSrc, capturedThumb);
                        strip.Children.Add(frame);
                    }
                }
                section.IsVisible = strip.Children.Count > 0;
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task PlayMediaSourceAsync(string title, string source)
    {
        if (_closed) return;
        var dialog = new VideoWindow(title, source);
        _videoDialog = dialog;
        UpdateConsoleMusic();
        _gamepadBaseline = true;
        try { await dialog.ShowDialog(this); }
        finally
        {
            _videoDialog = null;
            UpdateConsoleMusic();
        }
    }

    private void ShowScreenshotPreview(string title, string source, Bitmap fallbackThumb)
    {
        if (_closed) return;
        var active = AvaloniaAppearanceService.Current;
        var previewImg = new Image { Source = fallbackThumb, Stretch = Stretch.Uniform };
        var closeBtn = new Button { Content = Loc.T("UiClose", "Close"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var win = new Window
        {
            Title = $"{title} — Screenshot",
            Width = 960,
            Height = 620,
            MinWidth = 520,
            MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        AvaloniaAppearanceService.ApplyToWindow(win, active);
        closeBtn.Click += (_, _) => win.Close();
        win.KeyDown += (_, e) => { if (e.Key == Key.Escape) { win.Close(); e.Handled = true; } };

        var grid = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 10 };
        grid.Children.Add(previewImg);
        Grid.SetRow(closeBtn, 1);
        grid.Children.Add(closeBtn);
        win.Content = grid;

        Bitmap? fullBitmap = null;
        win.Closed += (_, _) => fullBitmap?.Dispose();
        win.Opened += async (_, _) =>
        {
            try
            {
                if (File.Exists(source))
                {
                    await using var fs = File.OpenRead(source);
                    fullBitmap = new Bitmap(fs);
                    previewImg.Source = fullBitmap;
                }
                else if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
                {
                    var bytes = await _detailMediaHttp.GetByteArrayAsync(uri);
                    using var ms = new MemoryStream(bytes);
                    fullBitmap = new Bitmap(ms);
                    previewImg.Source = fullBitmap;
                }
            }
            catch { }
        };
        _ = win.ShowDialog(this);
    }

    private async Task LoadPcGamingWikiDetailsAsync(LibraryEntry entry, CancellationToken ct)
    {
        try
        {
            var lookupTitle = entry.Game is not null
                ? PcGamingWikiService.GetLookupTitle(entry.Game, entry.LocalCopy) ?? entry.Title
                : entry.Title;
            var details = await PcGamingWikiService.GetDetailsAsync(lookupTitle, ct);
            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (ct.IsCancellationRequested || _closed) return;
                var pcgwText = this.FindControl<TextBlock>("PcgwSummaryText");
                if (pcgwText is null) return;
                if (details is null)
                {
                    _lastPcgwUrl = $"https://www.pcgamingwiki.com/w/index.php?search={Uri.EscapeDataString(entry.Title)}";
                    pcgwText.Text = "No direct PCGamingWiki article matched. Click Open wiki to search.";
                    return;
                }
                _lastPcgwUrl = details.Article.AbsoluteUri;
                var lines = new List<string>();
                foreach (var tech in details.Technical.Take(4))
                {
                    var pair = tech.ToDisplay();
                    lines.Add($"{pair.Key}: {pair.Value}");
                }
                if (details.GetSavePaths(entry.LocalCopy?.Store) is { Length: > 0 } savePath)
                    lines.Add($"Saves: {savePath}");
                pcgwText.Text = lines.Count > 0 ? string.Join("\n", lines) : $"Article available: {details.Article.AbsoluteUri}";
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!ct.IsCancellationRequested && !_closed && this.FindControl<TextBlock>("PcgwSummaryText") is { } pcgwText)
                    pcgwText.Text = "PCGamingWiki lookup unavailable offline.";
            });
        }
    }

    private async void RefreshHltbClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _gamesView.SelectedItem is not LibraryEntry entry) return;
        var hltbText = this.FindControl<TextBlock>("HltbSummaryText");
        var btn = this.FindControl<Button>("RefreshHltbButton");
        if (btn is not null) btn.IsEnabled = false;
        if (hltbText is not null) hltbText.Text = $"Querying HowLongToBeat for {entry.Title}…";
        try
        {
            using var hltb = new HowLongToBeatService(session.Store);
            if (entry.GameId is { } gid)
            {
                var result = await hltb.GetOrFetchAsync(gid, entry.Title, forceRefresh: true, ct: _closing.Token);
                if (result is not null && result.HasAnyEstimate)
                {
                    if (_hltbByGameId is Dictionary<long, GameHowLongToBeat> map) map[gid] = result;
                    else _hltbByGameId = new Dictionary<long, GameHowLongToBeat>(_hltbByGameId) { [gid] = result };
                    if (hltbText is not null) hltbText.Text = FormatHltbMultiline(result);
                    if (_viewMode == LibraryViewMode.Table) RebuildTableView();
                }
                else if (hltbText is not null)
                {
                    hltbText.Text = "No HowLongToBeat match found for this title.";
                }
            }
            else
            {
                var matches = await hltb.SearchAsync(entry.Title, _closing.Token);
                var best = matches.FirstOrDefault();
                if (best is not null && hltbText is not null)
                {
                    hltbText.Text = $"Main: {GameHowLongToBeat.FormatMinutes(best.MainStoryMinutes)}\n"
                        + $"Main + Extras: {GameHowLongToBeat.FormatMinutes(best.MainExtraMinutes)}\n"
                        + $"Completionist: {GameHowLongToBeat.FormatMinutes(best.CompletionistMinutes)}";
                }
                else if (hltbText is not null)
                {
                    hltbText.Text = "No HowLongToBeat match found for this title.";
                }
            }
        }
        catch (Exception ex)
        {
            if (hltbText is not null) hltbText.Text = $"HLTB lookup failed: {ex.Message}";
        }
        finally
        {
            if (btn is not null) btn.IsEnabled = true;
        }
    }

    private static string FormatHltbMultiline(GameHowLongToBeat hltb) =>
        $"Main: {hltb.MainStoryLabel}\nMain + Extras: {hltb.MainExtraLabel}\nCompletionist: {hltb.CompletionistLabel}";

    // ---- Inline Quick Edit handlers (auto-save to LibraryStore) ----
    private async void InlineStatusChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingInlineEdit || _session is not { } session || _inlineEditGameId is not { } gameId) return;
        if (sender is not ComboBox combo || combo.SelectedIndex < 0 || combo.SelectedIndex >= GameCompletionStatus.AllIds.Count) return;
        var nextStatus = GameCompletionStatus.AllIds[combo.SelectedIndex];
        try
        {
            await session.Store.SetGameCompletionStatusAsync(gameId, nextStatus, _closing.Token);
            UpdateCachedGameInEntries(gameId, g => g with { CompletionStatus = nextStatus });
            ShowInlineSavedBadge();
        }
        catch (Exception ex) { RecordError("Status", ex); }
    }

    private async void InlineRatingChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingInlineEdit || _session is not { } session || _inlineEditGameId is not { } gameId) return;
        if (sender is not ComboBox combo || combo.SelectedIndex < 0) return;
        try
        {
            var edit = combo.SelectedIndex == 0
                ? new MetadataFieldEdit(MetadataChangeAction.Clear, null, MetadataFieldSource.Manual)
                : new MetadataFieldEdit(MetadataChangeAction.Set, combo.SelectedIndex.ToString(CultureInfo.InvariantCulture), MetadataFieldSource.Manual);
            var preview = await session.Store.CreateMetadataPreviewAsync(
                [new GameMetadataEdit(gameId, new Dictionary<GameMetadataField, MetadataFieldEdit> { [GameMetadataField.UserRating] = edit }, new Dictionary<MetadataImageRole, MetadataImageEdit>())],
                _closing.Token);
            if (preview.Items.Count > 0)
            {
                await session.Store.SaveMetadataPreviewItemAsync(preview.Items[0], preview.LibraryIdentity, new Dictionary<MetadataImageRole, PreparedMetadataImage>(), _closing.Token);
                var updatedSnap = await session.Store.GetMetadataSnapshotAsync(gameId, _closing.Token);
                _metadataSnapshots = new Dictionary<long, GameMetadataSnapshot>(_metadataSnapshots) { [gameId] = updatedSnap };
                ShowInlineSavedBadge();
                if (_viewMode == LibraryViewMode.Table) RebuildTableView();
            }
        }
        catch (Exception ex) { RecordError("Rating", ex); }
    }

    private void InlineTagsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SaveInlineTagsAsync();
        }
    }

    private void InlineTagsLostFocus(object? sender, RoutedEventArgs e) => _ = SaveInlineTagsAsync();

    private async Task SaveInlineTagsAsync()
    {
        if (_syncingInlineEdit || _session is not { } session || _inlineEditGameId is not { } gameId) return;
        if (this.FindControl<TextBox>("InlineTagsBox") is not { } tagsBox) return;
        var entry = _entries.FirstOrDefault(e => e.GameId == gameId);
        if (entry?.Game is not { } game) return;
        var nextTags = tagsBox.Text?.Trim() ?? "";
        if (string.Equals(nextTags, game.Tags ?? "", StringComparison.Ordinal)) return;
        try
        {
            var cols = _collectionsById.Where(c => c.Value.Contains(game.Id)).Select(c => c.Key).ToArray();
            await session.Store.SaveGameDetailsAsync(new GameDetailsUpdate(
                game.Id, game.Title, game.Platform, nextTags, game.IsFavorite, game.IsHidden, cols, [], null, game.CompletionStatus, null), _closing.Token);
            UpdateCachedGameInEntries(gameId, g => g with { Tags = nextTags });
            ShowInlineSavedBadge();
        }
        catch (Exception ex) { RecordError("Tags", ex); }
    }

    private void InlineNotesChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingInlineEdit || _inlineEditGameId is null) return;
        _inlineNotesDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _inlineNotesDebounceTimer.Stop();
        _inlineNotesDebounceTimer.Tick -= InlineNotesDebounceTick;
        _inlineNotesDebounceTimer.Tick += InlineNotesDebounceTick;
        _inlineNotesDebounceTimer.Start();
    }

    private void InlineNotesDebounceTick(object? sender, EventArgs e)
    {
        _inlineNotesDebounceTimer?.Stop();
        _ = SaveInlineNotesAsync();
    }

    private void InlineNotesLostFocus(object? sender, RoutedEventArgs e)
    {
        _inlineNotesDebounceTimer?.Stop();
        _ = SaveInlineNotesAsync();
    }

    private async Task SaveInlineNotesAsync()
    {
        if (_syncingInlineEdit || _session is not { } session || _inlineEditGameId is not { } gameId) return;
        if (this.FindControl<TextBox>("InlineNotesBox") is not { } notesBox) return;
        try
        {
            await session.Store.SaveGameNoteAsync(gameId, notesBox.Text ?? "", _closing.Token);
            ShowInlineSavedBadge();
        }
        catch (Exception ex) { RecordError("Notes", ex); }
    }

    private void ShowInlineSavedBadge()
    {
        if (this.FindControl<TextBlock>("InlineSavedIndicator") is { } ind)
            ind.Text = $"✓ {Loc.T("UiSaved", "Saved")} · {DateTime.Now:HH:mm}";
    }

    private void UpdateCachedGameInEntries(long gameId, Func<Game, Game> mutator)
    {
        for (var i = 0; i < _entries.Length; i++)
        {
            if (_entries[i].GameId == gameId && _entries[i].Game is { } g)
                _entries[i] = _entries[i] with { Game = mutator(g) };
        }
        for (var i = 0; i < _visibleEntries.Length; i++)
        {
            if (_visibleEntries[i].GameId == gameId && _visibleEntries[i].Game is { } g)
                _visibleEntries[i] = _visibleEntries[i] with { Game = mutator(g) };
        }
        if (_viewMode == LibraryViewMode.Table) RebuildTableView();
    }

    private static string? ResolveLocalCoverPath(LibraryEntry? entry)
    {
        if (entry?.Game is not { } g) return null;
        if (!string.IsNullOrWhiteSpace(g.CoverPath) && File.Exists(g.CoverPath)) return g.CoverPath;
        if (!string.IsNullOrWhiteSpace(g.MetadataCoverPath) && File.Exists(g.MetadataCoverPath)) return g.MetadataCoverPath;
        var art = g.ArtworkSource;
        return !string.IsNullOrWhiteSpace(art) && File.Exists(art) ? art : null;
    }

    private static string? ResolveLocalHeroPath(LibraryEntry? entry)
    {
        if (entry?.Game is not { } g) return null;
        if (!string.IsNullOrWhiteSpace(g.MetadataBackgroundPath) && File.Exists(g.MetadataBackgroundPath)) return g.MetadataBackgroundPath;
        if (!string.IsNullOrWhiteSpace(g.PromotionalBackgroundPath) && File.Exists(g.PromotionalBackgroundPath)) return g.PromotionalBackgroundPath;
        var hero = g.HeroArtworkSource;
        return !string.IsNullOrWhiteSpace(hero) && File.Exists(hero) ? hero : null;
    }

    private void ClearGalleryBitmaps(StackPanel? strip)
    {
        strip?.Children.Clear();
        foreach (var bmp in _galleryBitmaps)
        {
            try { bmp.Dispose(); } catch { }
        }
        _galleryBitmaps.Clear();
    }

    private static T WithColumn<T>(T control, int col) where T : Control
    {
        Grid.SetColumn(control, col);
        return control;
    }

    private void ShowHoverPreview(LibraryEntry entry)
    {
        if (this.FindControl<Border>("HoverPreviewBanner") is not { } banner
            || this.FindControl<TextBlock>("HoverPreviewText") is not { } text)
            return;
        var hours = (entry.Game?.PlaytimeSeconds ?? 0) / 3600d;
        var status = entry.CanPlay ? "Ready to play" : (HasWindowsOnlyCopy(entry) ? "Installed on Windows" : "Not installed locally");
        text.Text = $"Preview: {entry.Title} · {entry.Source} · {hours:0.1} h · {status}";
        banner.IsVisible = true;
    }

    private void HideHoverPreview()
    {
        if (this.FindControl<Border>("HoverPreviewBanner") is { } banner)
            banner.IsVisible = false;
    }

    private async void PcGamingWikiClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is not LibraryEntry entry) return;
        var url = _lastPcgwUrl ?? $"https://www.pcgamingwiki.com/w/index.php?search={Uri.EscapeDataString(entry.Title)}";
        if (_coreServices is not null)
        {
            await OpenBrowserAsync(url);
            return;
        }
        if (!await XdgPortalClient.TryOpenUriAsync(url))
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
        ShowToast($"Opened PCGamingWiki for {entry.Title}");
    }

    internal void ShowToast(string message)
    {
        if (_closed || string.IsNullOrWhiteSpace(message)) return;
        if (_notificationHost is not null)
        {
            EnqueueNotice($"toast:{message}", message);
            return;
        }
        if (this.FindControl<Border>("ToastBanner") is not { } banner
            || this.FindControl<TextBlock>("ToastBannerText") is not { } text)
            return;
        text.Text = message;
        banner.IsVisible = true;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Stop();
        _toastTimer.Tick -= HideToastTick;
        _toastTimer.Tick += HideToastTick;
        _toastTimer.Start();
    }

    private void HideToastTick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        if (this.FindControl<Border>("ToastBanner") is { } banner)
            banner.IsVisible = false;
    }

    private void UpdateSyncStatusBadge(CoreSyncCoordinatorStatus status)
    {
        if (_closed || this.FindControl<TextBlock>("SyncStatusBadge") is not { } badge) return;
        if (status.IsRunning)
            badge.Text = string.IsNullOrWhiteSpace(status.ActiveProvider)
                ? $"↻ {Loc.T("UiSyncRunning", "Syncing…")}"
                : $"↻ Syncing {status.ActiveProvider}…";
        else if (status.IsPausedForGame)
            badge.Text = $"⏸ {Loc.T("UiSyncPausedGame", "Sync paused (in game)")}";
        else if (status.Connectivity == CoreConnectivityState.Unavailable)
            badge.Text = $"○ {Loc.T("UiSyncOffline", "Sync offline")}";
        else if (status.LastCompletedUtc is { } last)
            badge.Text = $"✓ Synced {last.ToLocalTime():HH:mm}";
        else
            badge.Text = Loc.T("UiSyncIdle", "Sync ready");
    }

    private async Task RefreshConnectivityAndPreferencesAsync()
    {
        if (_closed) return;
        if (_session is { } session)
        {
            var prefs = await session.Store.GetAllPreferencesAsync(_closing.Token);
            _closeToTrayEnabled = string.Equals(prefs.GetValueOrDefault("startup.closeToTray"), "true", StringComparison.OrdinalIgnoreCase);
            ApplyAccessibilityPreferences(prefs);
            ApplyBlock4Preferences(prefs);
        }
        if (_quickControls is { } controls && this.FindControl<TextBlock>("ConnectivityBadge") is { } badge)
        {
            try
            {
                var state = await controls.GetConnectivityStateAsync(_closing.Token);
                if (!_closed) badge.Text = state == "Online" ? "● Online" : $"○ {state}";
            }
            catch
            {
                if (!_closed) badge.Text = "";
            }
        }
    }

    internal void ApplyAccessibilityPreferences(IReadOnlyDictionary<string, string> prefs)
    {
        var scaleText = prefs.GetValueOrDefault("desktop.accessibility.textScale")
            ?? prefs.GetValueOrDefault("console.accessibility.textScale");
        if (double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale)
            && double.IsFinite(scale))
        {
            var factor = scale > 3 ? scale / 100d : scale;
            if (factor is >= 0.8 and <= 1.8)
                FontSize = Math.Round(14 * factor, 1);
        }
        var reducedMotion = string.Equals(prefs.GetValueOrDefault("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);
        Classes.Set("reduced-motion", reducedMotion);
    }

    private async Task MaybePromptStartupProfileAsync()
    {
        if (_closed || _session is not { } session || _paths is not { } paths) return;
        try
        {
            var prefs = await session.Store.GetAllPreferencesAsync(_closing.Token);
            if (!string.Equals(prefs.GetValueOrDefault("startup.profilePicker"), "true", StringComparison.OrdinalIgnoreCase))
                return;
            if (session.Store.Profiles is not { } directory) return;
            var profiles = await directory.GetProfilesAsync(_closing.Token);
            var activeId = await directory.GetActiveProfileIdAsync(_closing.Token);
            if (profiles.Count <= 1) return;
            var isConsoleStartup = _startupRequest.ConsoleMode == true || Classes.Contains("console");
            var picker = new StartupProfileWindow(profiles, activeId, consoleMode: isConsoleStartup);
            await picker.ShowDialog(this);
            if (picker.SelectedProfile is { } chosen && chosen.Id != activeId)
            {
                await session.SwitchProfileAsync(chosen.Id, _closing.Token);
                await RefreshLibraryAsync();
            }
        }
        catch { }
    }

    private void InitializePlatformAndOverlayHooks()
    {
        if (_paths is not { } paths) return;
        _platform ??= new LinuxPlatform(paths);
        _quickControls ??= new LinuxQuickControls(_launcher);
        _audioFocusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _audioFocusTimer.Tick -= AudioFocusTick;
        _audioFocusTimer.Tick += AudioFocusTick;
        _audioFocusTimer.Start();

        _ = _platform.GameOverlay.RegisterGlobalShortcutAsync(
            "toggle-overlay",
            "Toggle LaunchLess In-Game Overlay",
            "Shift+Tab",
            () => Dispatcher.UIThread.Post(ShowGameOverlayOrQuickMenu),
            _closing.Token);
    }

    private void AudioFocusTick(object? sender, EventArgs e)
    {
        if (_gameSession is not null)
            _ = RefreshGameAudioFocusAsync();
    }

    private async void ShowGameOverlayOrQuickMenu()
    {
        if (_closed) return;
        try
        {
            if (_session is { } library && _quickControls is { } controls
                && (_gameSession is not null || _detectedExternalGame is not null))
            {
                if (_gameOverlayDialog is not null)
                {
                    _gameOverlayDialog.Close();
                    return;
                }
                var session = _gameSession;
                var external = session is null ? _detectedExternalGame : null;
                var matchedGame = session is not null
                    ? (_entries.FirstOrDefault(e => e.GameId == session.GameId)?.Game ?? (_gamesView.SelectedItem as LibraryEntry)?.Game)
                    : (external?.GameId is { } extGameId ? FindCachedGameById(extGameId) : null);
                var overlay = new GameOverlayWindow(
                    library.Store,
                    controls,
                    matchedGame,
                    session,
                    _coreServices,
                    ApplyPerformanceHudLive,
                    external,
                    external is not null ? _detectedExternalGameUtc : null);
                _gameOverlayDialog = overlay;
                try { await ShowOwnedDialogAsync(overlay); }
                finally { if (ReferenceEquals(_gameOverlayDialog, overlay)) _gameOverlayDialog = null; }
                return;
            }
            ShowQuickMenu();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("Linux quick menu", "Failed to open game overlay or quick menu.", ex);
        }
    }

    private async void OpenConsoleShellClicked(object? sender, RoutedEventArgs e)
    {
        await OpenConsoleShellAsync();
    }

    private Task OpenConsoleShellAsync() => EnterUnifiedConsoleModeAsync();

    private async void AddGameDialogClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths || _closed) return;
        var dialog = new AddGameWindow(session.Store, paths, _coreServices?.MetadataImages, _coreServices?.StoreDetails);
        await dialog.ShowDialog(this);
        if (dialog.Added && !_closed) await RefreshLibraryAsync();
    }

    private async void BulkEditClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        var games = await session.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var dialog = new BulkEditWindow(session.Store, games);
        await dialog.ShowDialog(this);
        if (dialog.AppliedChanges && !_closed) await RefreshLibraryAsync();
    }

    private async void SettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths || _compatibility is not { } compat || _closed) return;
        var dialog = new SettingsWindow(session.Store, paths, compat, _downloads, _secrets);
        dialog.SettingsChanged += () =>
        {
            _ = RefreshLibraryAsync();
            _ = RefreshConnectivityAndPreferencesAsync();
            _ = LoadConsoleMusicAsync();
        };
        if (UseEmbeddedDesktopSections)
        {
            dialog.EmbeddedHostWindow = this;
            EmbedSectionWindow("settings", dialog,
                onActivate: () => dialog.ActivateEmbedded(),
                onCleanup: () => dialog.DeactivateEmbedded());
            return;
        }
        await ShowOwnedDialogAsync(dialog);
    }

    private async void FriendsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        var dialog = new FriendsAndAchievementsWindow(session.Store, _coreServices);
        await ShowOwnedDialogAsync(dialog);
    }

    private void EmulationManagerClicked(object? sender, RoutedEventArgs e) => _ = ShowEmulationManagementAsync();
    private void MetadataSourcesClicked(object? sender, RoutedEventArgs e) => _ = ShowMetadataSourcesAsync();

    private async void YouTubeClicked(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        var selected = (_gamesView.SelectedItem as LibraryEntry)?.Game;
        var initial = selected?.Title;
        var dialog = new YouTubeSearchWindow(
            initial is { Length: > 0 } t ? $"{t} trailer" : null,
            _session?.Store,
            _secrets,
            _paths,
            selected);
        await dialog.ShowDialog(this);
    }

    private async void UninstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _downloads is not { } downloads || _paths is not { } paths) return;
        if (_gamesView.SelectedItem is not LibraryEntry { LocalCopy: { } copy } entry) return;
        var installs = await session.Store.GetLinuxInstallationsAsync();
        if (!installs.TryGetValue(copy.Id, out var installed))
        {
            _status.Text = "Only LaunchLess-managed store downloads can be uninstalled here.";
            return;
        }
        var dialog = new UninstallConfirmationWindow(entry.Title, installed.InstallPath, downloads, copy, paths);
        await dialog.ShowDialog(this);
        if (dialog.Uninstalled && !_closed) await RefreshLibraryAsync();
    }

    private async void MinimizeToTrayClicked(object? sender, RoutedEventArgs e)
    {
        await MinimizeToTrayAsync();
    }

    private async Task MinimizeToTrayAsync()
    {
        if (_tray is null)
        {
            _tray = new LinuxStatusNotifierTray();
            _tray.ActivateRequested += () => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                _tray?.SetMinimizedToTray(false);
                WindowState = WindowState.Normal;
                Show();
                Activate();
            });
            _tray.ConsoleModeRequested += () => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                _tray?.SetMinimizedToTray(false);
                _ = EnterUnifiedConsoleModeAsync();
            });
            _tray.RecentGameLaunchRequested += gameId => Dispatcher.UIThread.Post(() => LaunchRecentGameFromTray(gameId));
            _tray.CheckUpdatesRequested += () => Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                _tray?.SetMinimizedToTray(false);
                WindowState = WindowState.Normal;
                Show();
                Activate();
                _ = OpenUpdatesDialogAsync();
            });
            _tray.QuitRequested += () => Dispatcher.UIThread.Post(() =>
            {
                _forceExitRequested = true;
                Close();
            });
        }
        UpdateTrayRecentGames();
        var registered = await _tray.TryRegisterAsync();
        _tray.SetMinimizedToTray(true);
        if (_coreServices is { } core)
            _ = core.ReleaseMemoryForTrayAsync();
        WindowState = WindowState.Minimized;
        if (registered) Hide();
        _status.Text = registered
            ? "Minimized to system tray (CEF & working set memory released)."
            : "Minimized (CEF & working set memory released).";
    }

    private void DesktopMusicToggleClicked(object? sender, RoutedEventArgs e)
    {
        var current = _musicSettings ?? ConsoleMusicSettings.FromPreferences(new Dictionary<string, string>());
        if (!_desktopMusicEnabled)
        {
            _desktopMusicEnabled = true;
            SetConsoleMusic(current with { Enabled = true, Muted = false });
        }
        else
        {
            SetConsoleMusic(current with { Muted = !current.Muted });
        }
        if (_session is { } session)
            _ = session.Store.SetPreferenceAsync("audio.desktop.enabled", _desktopMusicEnabled ? "true" : "false", _closing.Token);
    }

    private void DesktopMusicVolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingMusicVolume) return;
        var current = _musicSettings ?? ConsoleMusicSettings.FromPreferences(new Dictionary<string, string>());
        SetConsoleMusic(current with { Volume = Math.Clamp(e.NewValue, 0, 100), Muted = e.NewValue <= 0.5 });
    }

    private void UpdateDesktopMusicBarUi()
    {
        if (this.FindControl<Button>("MusicToggleButton") is { } btn)
        {
            var playing = _desktopMusicEnabled && _musicSettings is { Enabled: true, Muted: false };
            btn.Content = playing ? $"♪ {_musicSettings?.Track.Id ?? "Playing"}" : Loc.T("UiMusic", "♪ Music");
        }
        if (this.FindControl<Slider>("DesktopMusicVolumeSlider") is { } slider && _musicSettings is { } m)
        {
            _syncingMusicVolume = true;
            try { slider.Value = m.Volume; }
            finally { _syncingMusicVolume = false; }
        }
    }
}
