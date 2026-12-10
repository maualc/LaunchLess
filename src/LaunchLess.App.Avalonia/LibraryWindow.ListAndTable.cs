using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private const string TableColumnsPreferenceKey = "library.table.columns.v1";

    private sealed record AvaloniaTableColumnSpec(
        string Id,
        string HeaderKey,
        string FallbackLabel,
        LibrarySortField? SortField,
        double DefaultWidth,
        double MinWidth,
        bool DefaultVisible,
        bool CanHide = true,
        bool IsStar = false,
        double StarWeight = 1.0);

    private sealed record AvaloniaTableColumnLayout(
        string Id,
        bool IsVisible,
        double Width,
        int Order);

    private static readonly IReadOnlyList<AvaloniaTableColumnSpec> TableColumnCatalog =
    [
        new("checkbox", "LibraryTableColSelect", "✓", null, 40, 36, true, CanHide: false),
        new("cover", "LibraryTableColCover", "Cover", null, 48, 42, true, CanHide: true),
        new("title", "LibraryTableColTitle", "Title", LibrarySortField.Title, 270, 150, true, CanHide: false, IsStar: true, StarWeight: 2.6),
        new("stores", "LibraryTableColStores", "Stores", LibrarySortField.Store, 140, 90, true, IsStar: true, StarWeight: 1.3),
        new("installed", "LibraryTableColInstalled", "Installation", LibrarySortField.Installed, 114, 86, true),
        new("status", "LibraryTableColStatus", "Status", LibrarySortField.CompletionStatus, 118, 90, true),
        new("playtime", "LibraryTableColPlaytime", "Playtime", LibrarySortField.Playtime, 114, 84, true),
        new("lastPlayed", "LibraryTableColLastPlayed", "Last played", LibrarySortField.LastPlayed, 126, 95, true),
        new("hltb", "LibraryTableColHltb", "HLTB", LibrarySortField.HltbMain, 86, 66, true),
        new("tags", "LibraryTableColTags", "Tags", null, 150, 84, false),
        new("collections", "LibraryTableColCollections", "Collections", null, 150, 84, false),
        new("favorite", "LibraryTableColFavorite", "Favorite", null, 78, 60, false),
        new("platform", "LibraryTableColPlatform", "Platform", null, 108, 72, false),
        new("provenance", "LibraryTableColProvenance", "Provenance", null, 165, 110, false)
    ];

    private readonly List<AvaloniaTableColumnLayout> _tableColumnLayouts = CreateDefaultTableColumns();
    private bool _tableColumnsLoaded;
    private readonly HashSet<long> _selectedGameIds = [];
    private long? _selectionAnchorGameId;
    private bool _isSelectionModeActive;
    private LibraryBulkEditService? _bulkEditService;

    private readonly List<CoverCardSlot> _listCoverSlots = [];
    private readonly List<CoverCardSlot> _tableCoverSlots = [];
    private readonly Dictionary<long, Border> _listRowBorders = [];
    private readonly Dictionary<long, (Border RowBorder, CheckBox? CheckBox)> _tableRowControls = [];
    private readonly Dictionary<long, Border> _gridCardBorders = [];
    private CancellationTokenSource? _listLoadCts;
    private CancellationTokenSource? _tableLoadCts;

    private static List<AvaloniaTableColumnLayout> CreateDefaultTableColumns() =>
        TableColumnCatalog
            .Select((spec, index) => new AvaloniaTableColumnLayout(spec.Id, spec.DefaultVisible, spec.DefaultWidth, index))
            .ToList();

    private static AvaloniaTableColumnSpec? FindTableColumnSpec(string id) =>
        TableColumnCatalog.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

    private LibraryBulkEditService? GetOrCreateBulkEditService()
    {
        if (_session is not { } session) return null;
        return _bulkEditService ??= new LibraryBulkEditService(session.Store);
    }

    private async Task LoadSavedTableColumnsAsync()
    {
        if (_tableColumnsLoaded || _session is not { } session || _closed) return;
        _tableColumnsLoaded = true;
        try
        {
            var raw = await session.Store.GetPreferenceAsync(TableColumnsPreferenceKey, _closing.Token);
            if (_closed || string.IsNullOrWhiteSpace(raw)) return;
            var saved = JsonSerializer.Deserialize<List<AvaloniaTableColumnLayout>>(raw);
            if (saved is null || saved.Count == 0) return;

            var byId = new Dictionary<string, AvaloniaTableColumnLayout>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in saved)
            {
                if (string.IsNullOrWhiteSpace(entry.Id)) continue;
                var spec = FindTableColumnSpec(entry.Id);
                if (spec is null) continue;
                var width = double.IsFinite(entry.Width) ? Math.Clamp(entry.Width, spec.MinWidth, 900) : spec.DefaultWidth;
                var visible = !spec.CanHide || entry.IsVisible;
                byId[spec.Id] = new AvaloniaTableColumnLayout(spec.Id, visible, width, entry.Order);
            }

            var merged = new List<AvaloniaTableColumnLayout>(TableColumnCatalog.Count);
            var nextOrder = byId.Count > 0 ? byId.Values.Max(c => c.Order) + 1 : 0;
            foreach (var spec in TableColumnCatalog)
            {
                merged.Add(byId.TryGetValue(spec.Id, out var found)
                    ? found
                    : new AvaloniaTableColumnLayout(spec.Id, spec.DefaultVisible, spec.DefaultWidth, nextOrder++));
            }

            var ordered = merged.OrderBy(c => c.Order).Select((c, i) => c with { Order = i }).ToList();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closed) return;
                _tableColumnLayouts.Clear();
                _tableColumnLayouts.AddRange(ordered);
                if (_viewMode == LibraryViewMode.Table && _visibleEntries.Length > 0)
                    RebuildTableView();
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void SaveTableColumnsAsync()
    {
        if (_session is not { } session || _closed) return;
        var normalized = _tableColumnLayouts
            .OrderBy(item => item.Order)
            .Select((item, index) => item with { Order = index })
            .ToArray();
        var json = JsonSerializer.Serialize(normalized);
        _ = session.Store.SetPreferenceAsync(TableColumnsPreferenceKey, json, _closing.Token);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  WINDOWS-PARITY LIST VIEW (matches WPF LibraryListRow)
    // ════════════════════════════════════════════════════════════════════════

    private void RebuildWindowsListView()
    {
        if (this.FindControl<StackPanel>("WindowsListRowsHost") is not { } host) return;

        _listLoadCts?.Cancel();
        _listLoadCts?.Dispose();
        _listLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _listCoverSlots.Clear();
        _listRowBorders.Clear();
        host.Children.Clear();

        UpdateWindowsListHeaderIndicators();

        var active = AvaloniaAppearanceService.Current;
        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush");
        var favOverlayBg = new SolidColorBrush(Color.Parse("#DA151515"));
        var favOverlayFg = new SolidColorBrush(Color.Parse("#F2F2F2"));
        var favLabel = Loc.T("UiFavoriteShort", "Favorite");

        foreach (var entry in _visibleEntries)
        {
            var captured = entry;
            var game = captured.Game;
            var gameId = captured.GameId;
            var isSelected = gameId is { } gid && _selectedGameIds.Contains(gid);

            // Col 0: 44x60 portrait cover with initials fallback + Favorite badge
            var initialsText = new TextBlock
            {
                Text = BuildInitials(captured.Title),
                FontSize = 15,
                FontWeight = FontWeight.Light,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var coverImg = new Image
            {
                Stretch = Stretch.UniformToFill
            };
            var coverGrid = new Grid();
            coverGrid.Children.Add(initialsText);
            coverGrid.Children.Add(coverImg);
            if (game?.IsFavorite == true)
            {
                coverGrid.Children.Add(new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Background = favOverlayBg,
                    Padding = new Thickness(3, 1),
                    Child = new TextBlock
                    {
                        Text = favLabel,
                        Foreground = favOverlayFg,
                        FontSize = 9,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                });
            }
            var coverBorder = new Border
            {
                Width = 44,
                Height = 60,
                Background = raisedBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = coverGrid
            };
            _listCoverSlots.Add(new CoverCardSlot
            {
                Entry = captured,
                CoverImage = coverImg,
                Fallback = initialsText,
                DecodeWidth = AvaloniaArtworkCache.LibraryCoverDecodeWidth
            });

            // Col 1: Bold title + Last played subtitle
            var titleStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 18, 0),
                Children =
                {
                    new TextBlock
                    {
                        Text = captured.Title,
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 14,
                        Foreground = textBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = game?.LastPlayedLabel ?? Loc.T("UiNeverPlayed", "No last played recorded"),
                        Foreground = mutedBrush,
                        FontSize = 11,
                        Margin = new Thickness(0, 4, 0, 0),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            Grid.SetColumn(titleStack, 1);

            // Col 2: Stores (crisp storefront icons with tooltips)
            var listStores = game is { SourceCopies.Count: > 0 }
                ? game.SourceCopies.Where(c => !c.IsRetired).Select(c => c.DisplayLabel).ToArray()
                : new[] { captured.Source };
            var storesControl = StorefrontIconView.CreateStoreStrip(listStores, iconSize: 16, tint: mutedBrush, spacing: 7);
            storesControl.Margin = new Thickness(8, 0, 14, 0);
            Grid.SetColumn(storesControl, 2);

            // Col 3: Playtime (bold)
            var playtimeText = new TextBlock
            {
                Text = game?.PlaytimeLabel ?? "0 h",
                FontWeight = FontWeight.SemiBold,
                FontSize = 12.5,
                Foreground = textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 14, 0)
            };
            Grid.SetColumn(playtimeText, 3);

            // Col 4: ⋯ context menu button
            var dotsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Ellipse { Width = 3, Height = 3, Fill = mutedBrush },
                    new Ellipse { Width = 3, Height = 3, Fill = mutedBrush },
                    new Ellipse { Width = 3, Height = 3, Fill = mutedBrush }
                }
            };
            var menuBtn = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = dotsPanel
            };
            menuBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _gamesView.SelectedItem = captured;
                UpdateSelection();
                OpenContextMenuForEntry(menuBtn, captured);
            };
            Grid.SetColumn(menuBtn, 4);

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("52,3*,1.35*,1.35*,40")
            };
            rowGrid.Children.Add(coverBorder);
            rowGrid.Children.Add(titleStack);
            rowGrid.Children.Add(storesControl);
            rowGrid.Children.Add(playtimeText);
            rowGrid.Children.Add(menuBtn);

            var cardBorder = new Border
            {
                MinHeight = 82,
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 8),
                CornerRadius = new CornerRadius(4),
                Background = surfaceBrush,
                BorderBrush = isSelected ? accentBrush : lineBrush,
                BorderThickness = new Thickness(isSelected ? 2 : 1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = rowGrid,
                Tag = captured
            };

            if (gameId is { } rowGid)
                _listRowBorders[rowGid] = cardBorder;

            cardBorder.PointerEntered += (_, _) =>
            {
                cardBorder.Background = raisedBrush;
            };
            cardBorder.PointerExited += (_, _) =>
            {
                cardBorder.Background = surfaceBrush;
            };
            cardBorder.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(cardBorder).Properties.IsLeftButtonPressed) return;
                if (HandleMultiSelectClick(captured, args.KeyModifiers))
                {
                    args.Handled = true;
                    return;
                }
                OpenGameDetailView(captured);
            };
            cardBorder.ContextRequested += (_, args) =>
            {
                _gamesView.SelectedItem = captured;
                UpdateSelection();
                OpenContextMenuForEntry(cardBorder, captured);
                args.Handled = true;
            };

            host.Children.Add(cardBorder);
        }

        EnsureVisibleListCoversLoaded();
        Dispatcher.UIThread.Post(EnsureVisibleListCoversLoaded, DispatcherPriority.Loaded);
    }

    private void UpdateWindowsListHeaderIndicators()
    {
        if (this.FindControl<Grid>("WindowsListHeaderGrid") is not { } headerGrid) return;
        var arrow = _sortDescending ? " ▼" : " ▲";
        foreach (var child in headerGrid.Children.OfType<Button>())
        {
            var tag = child.Tag as string;
            if (tag == "title")
                child.Content = Loc.T("LibraryTableColTitle", "Title") + (_sortField == LibrarySortField.Title ? arrow : "");
            else if (tag == "stores")
                child.Content = Loc.T("LibraryTableColStores", "Stores") + (_sortField == LibrarySortField.Store ? arrow : "");
            else if (tag == "playtime")
                child.Content = Loc.T("LibraryTableColPlaytime", "Playtime") + (_sortField == LibrarySortField.Playtime ? arrow : "");
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  WINDOWS-PARITY TABLE VIEW + COLUMNS PICKER (matches WPF LibraryTable)
    // ════════════════════════════════════════════════════════════════════════

    private void RebuildTableView()
    {
        if (this.FindControl<Border>("TableHeaderBar") is not { } headerBar
            || this.FindControl<StackPanel>("TableRowsHost") is not { } rowsHost)
        {
            return;
        }

        _ = LoadSavedTableColumnsAsync();

        _tableLoadCts?.Cancel();
        _tableLoadCts?.Dispose();
        _tableLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _tableCoverSlots.Clear();
        _tableRowControls.Clear();
        rowsHost.Children.Clear();

        var visibleColumns = _tableColumnLayouts
            .Where(l => l.IsVisible)
            .OrderBy(l => l.Order)
            .Select(l => (Layout: l, Spec: FindTableColumnSpec(l.Id)))
            .Where(x => x.Spec is not null)
            .Select(x => (x.Layout, Spec: x.Spec!))
            .ToArray();

        ColumnDefinitions BuildColumnDefinitions()
        {
            var defs = new ColumnDefinitions();
            foreach (var (layout, spec) in visibleColumns)
            {
                defs.Add(spec.IsStar
                    ? new ColumnDefinition(new GridLength(spec.StarWeight, GridUnitType.Star)) { MinWidth = spec.MinWidth }
                    : new ColumnDefinition(new GridLength(layout.Width, GridUnitType.Pixel)) { MinWidth = spec.MinWidth });
            }
            return defs;
        }

        var active = AvaloniaAppearanceService.Current;
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush");
        var selectedBrush = AvaloniaAppearanceService.Brush(active, "SelectedBrush");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush");

        // Build Table Header Row
        var headerGrid = new Grid
        {
            ColumnDefinitions = BuildColumnDefinitions(),
            Height = 36
        };
        var arrow = _sortDescending ? " ▼" : " ▲";
        for (var c = 0; c < visibleColumns.Length; c++)
        {
            var (_, spec) = visibleColumns[c];
            var isLast = c == visibleColumns.Length - 1;
            Control headerContent;

            if (spec.Id == "checkbox")
            {
                var selectAllBtn = new Button
                {
                    Content = "✓",
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = _selectedGameIds.Count > 0 ? accentBrush : mutedBrush,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(0),
                    Cursor = new Cursor(StandardCursorType.Hand)
                };
                ToolTip.SetTip(selectAllBtn, Loc.T("LibraryTableSelectAllTooltip", "Select or deselect all"));
                selectAllBtn.Click += (_, _) =>
                {
                    var visibleIds = _visibleEntries.Where(e => e.GameId.HasValue).Select(e => e.GameId!.Value).ToArray();
                    if (visibleIds.Length > 0 && visibleIds.All(id => _selectedGameIds.Contains(id)))
                        ClearMultiSelection();
                    else
                        SelectAllVisibleGames();
                };
                headerContent = selectAllBtn;
            }
            else if (spec.SortField is { } sortField)
            {
                var label = LocalizationService.TranslateKey(spec.HeaderKey);
                if (string.IsNullOrWhiteSpace(label) || label == spec.HeaderKey)
                    label = spec.FallbackLabel;
                if (_sortField == sortField)
                    label += arrow;
                var sortBtn = new Button
                {
                    Content = label,
                    FontSize = 12,
                    FontWeight = _sortField == sortField ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = _sortField == sortField ? textBrush : mutedBrush,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(10, 0, 8, 0),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Tag = spec.Id
                };
                sortBtn.Click += TableHeaderSortClicked;
                headerContent = sortBtn;
            }
            else
            {
                var label = LocalizationService.TranslateKey(spec.HeaderKey);
                if (string.IsNullOrWhiteSpace(label) || label == spec.HeaderKey)
                    label = spec.FallbackLabel;
                headerContent = new TextBlock
                {
                    Text = label,
                    FontSize = 12,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 6, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
            }

            var cellBorder = new Border
            {
                BorderBrush = lineBrush,
                BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 1, 0),
                Child = headerContent
            };
            Grid.SetColumn(cellBorder, c);
            headerGrid.Children.Add(cellBorder);
        }

        headerBar.Child = headerGrid;
        headerBar.ContextRequested -= TableHeaderContextRequested;
        headerBar.ContextRequested += TableHeaderContextRequested;

        // Build Table Rows
        foreach (var entry in _visibleEntries)
        {
            var captured = entry;
            var game = captured.Game;
            var gameId = captured.GameId;
            var isChecked = gameId is { } gid && _selectedGameIds.Contains(gid);

            var rowGrid = new Grid
            {
                ColumnDefinitions = BuildColumnDefinitions(),
                Height = 52
            };

            CheckBox? rowCheckBox = null;
            for (var c = 0; c < visibleColumns.Length; c++)
            {
                var (_, spec) = visibleColumns[c];
                Control cell = spec.Id switch
                {
                    "checkbox" => BuildTableCheckboxCell(captured, isChecked, out rowCheckBox),
                    "cover" => BuildTableCoverCell(captured, raisedBrush, accentBrush),
                    "title" => BuildTableTextCell(captured.Title, textBrush, FontWeight.SemiBold),
                    "stores" => BuildTableStoresCell(captured, mutedBrush),
                    "installed" => BuildTableTextCell(ResolveTableInstalledLabel(captured), textBrush),
                    "status" => BuildTableTextCell(game?.CompletionStatusLabel ?? Loc.T("CompletionStatusNone", "No status"), textBrush),
                    "playtime" => BuildTableTextCell(game?.PlaytimeLabel ?? "0 h", textBrush, FontWeight.SemiBold),
                    "lastPlayed" => BuildTableTextCell(game?.LastPlayedShortLabel ?? "—", mutedBrush),
                    "hltb" => BuildTableTextCell(FormatTableHltb(captured), mutedBrush),
                    "tags" => BuildTableTextCell(string.IsNullOrWhiteSpace(game?.Tags) ? "—" : game.Tags, mutedBrush),
                    "collections" => BuildTableTextCell(string.IsNullOrWhiteSpace(game?.Collections) ? "—" : game.Collections, mutedBrush),
                    "favorite" => BuildTableTextCell(game?.FavoriteDisplayLabel ?? "", accentBrush, FontWeight.SemiBold),
                    "platform" => BuildTableTextCell(string.IsNullOrWhiteSpace(game?.Platform) ? captured.Source : game.Platform, mutedBrush),
                    "provenance" => BuildTableTextCell(string.IsNullOrWhiteSpace(game?.PrimaryProvenanceLabel) ? "—" : game.PrimaryProvenanceLabel, mutedBrush),
                    _ => BuildTableTextCell("", mutedBrush)
                };
                Grid.SetColumn(cell, c);
                rowGrid.Children.Add(cell);
            }

            var rowBorder = new Border
            {
                Background = isChecked ? selectedBrush : Brushes.Transparent,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = rowGrid,
                Tag = captured
            };

            if (gameId is { } rGid)
                _tableRowControls[rGid] = (rowBorder, rowCheckBox);

            rowBorder.PointerEntered += (_, _) =>
            {
                var checkedNow = gameId is { } id && _selectedGameIds.Contains(id);
                if (!checkedNow) rowBorder.Background = surfaceBrush;
            };
            rowBorder.PointerExited += (_, _) =>
            {
                var checkedNow = gameId is { } id && _selectedGameIds.Contains(id);
                rowBorder.Background = checkedNow ? selectedBrush : Brushes.Transparent;
            };
            rowBorder.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed) return;
                if (args.ClickCount >= 2 && !_isSelectionModeActive)
                {
                    OpenGameDetailView(captured);
                    args.Handled = true;
                    return;
                }
                if (HandleMultiSelectClick(captured, args.KeyModifiers))
                {
                    args.Handled = true;
                    return;
                }
                _gamesView.SelectedItem = captured;
                UpdateSelection();
            };
            rowBorder.ContextRequested += (_, args) =>
            {
                _gamesView.SelectedItem = captured;
                UpdateSelection();
                OpenContextMenuForEntry(rowBorder, captured);
                args.Handled = true;
            };

            rowsHost.Children.Add(rowBorder);
        }

        EnsureVisibleTableCoversLoaded();
        Dispatcher.UIThread.Post(EnsureVisibleTableCoversLoaded, DispatcherPriority.Loaded);
    }

    private Control BuildTableCheckboxCell(LibraryEntry entry, bool isChecked, out CheckBox checkBox)
    {
        var cb = new CheckBox
        {
            IsChecked = isChecked,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Focusable = false
        };
        checkBox = cb;

        var hitArea = new Border
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = cb
        };
        hitArea.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(hitArea).Properties.IsLeftButtonPressed) return;
            args.Handled = true;
            if (entry.GameId is not { } gid) return;
            if (args.KeyModifiers.HasFlag(KeyModifiers.Shift))
                ExtendMultiSelectionRange(gid);
            else
                ToggleGameSelection(gid);
        };
        return hitArea;
    }

    private Control BuildTableCoverCell(LibraryEntry entry, IBrush raisedBrush, IBrush accentBrush)
    {
        var initials = new TextBlock
        {
            Text = BuildInitials(entry.Title),
            FontSize = 10,
            Foreground = accentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var img = new Image
        {
            Stretch = Stretch.UniformToFill
        };
        var grid = new Grid();
        grid.Children.Add(initials);
        grid.Children.Add(img);

        _tableCoverSlots.Add(new CoverCardSlot
        {
            Entry = entry,
            CoverImage = img,
            Fallback = initials,
            DecodeWidth = AvaloniaArtworkCache.LibraryCoverDecodeWidth
        });

        return new Border
        {
            Width = 28,
            Height = 38,
            CornerRadius = new CornerRadius(2),
            ClipToBounds = true,
            Background = raisedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = grid
        };
    }

    private static Control BuildTableStoresCell(LibraryEntry entry, IBrush mutedBrush)
    {
        var stores = entry.Game is { SourceCopies.Count: > 0 } g
            ? g.SourceCopies.Where(c => !c.IsRetired).Select(c => c.DisplayLabel).ToArray()
            : new[] { entry.Source };
        var strip = StorefrontIconView.CreateStoreStrip(stores, iconSize: 15, tint: mutedBrush, spacing: 6);
        strip.Margin = new Thickness(10, 0, 8, 0);
        return strip;
    }

    private static TextBlock BuildTableTextCell(string text, IBrush foreground, FontWeight weight = FontWeight.Normal) => new()
    {
        Text = text,
        FontSize = 12.5,
        FontWeight = weight,
        Foreground = foreground,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10, 0, 8, 0),
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private string ResolveTableInstalledLabel(LibraryEntry entry)
    {
        if (entry.CanPlay)
            return LocalizationService.TranslateKey("LibraryTableInstalled");
        if (entry.Game is { } g)
            return g.InstalledStateLabel;
        return HasWindowsOnlyCopy(entry) ? "Windows" : LocalizationService.TranslateKey("LibraryTableInAccount");
    }

    private string FormatTableHltb(LibraryEntry entry)
    {
        var mins = GetEntryHltbMainMinutes(entry);
        return mins > 0 ? GameHowLongToBeat.FormatMinutes(mins) : "—";
    }

    private void TableHeaderSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string col }) return;
        var clickedField = col switch
        {
            "store" or "stores" => LibrarySortField.Store,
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

    private void TableColumnsButtonClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control anchor)
            ShowTableColumnsMenu(anchor);
    }

    private void TableHeaderContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control anchor)
            ShowTableColumnsMenu(anchor);
    }

    private void ShowTableColumnsMenu(Control anchor)
    {
        var menu = new ContextMenu();
        var items = new List<object>();
        foreach (var layout in _tableColumnLayouts.OrderBy(c => c.Order))
        {
            var spec = FindTableColumnSpec(layout.Id);
            if (spec is null || !spec.CanHide) continue;
            var colId = spec.Id;
            var label = LocalizationService.TranslateKey(spec.HeaderKey);
            if (string.IsNullOrWhiteSpace(label) || label == spec.HeaderKey)
                label = spec.FallbackLabel;

            var item = new MenuItem
            {
                Header = label,
                Icon = layout.IsVisible ? CreateMenuIcon("M4,12 L9,17 L20,6") : null
            };
            item.Click += (_, _) =>
            {
                for (var i = 0; i < _tableColumnLayouts.Count; i++)
                {
                    if (string.Equals(_tableColumnLayouts[i].Id, colId, StringComparison.OrdinalIgnoreCase))
                    {
                        _tableColumnLayouts[i] = _tableColumnLayouts[i] with { IsVisible = !_tableColumnLayouts[i].IsVisible };
                        break;
                    }
                }
                RebuildTableView();
                SaveTableColumnsAsync();
            };
            items.Add(item);
        }

        items.Add(new Separator());
        var resetLabel = LocalizationService.TranslateKey("LibraryTableResetColumns");
        if (string.IsNullOrWhiteSpace(resetLabel) || resetLabel == "LibraryTableResetColumns")
            resetLabel = "Reset columns";
        var resetItem = new MenuItem { Header = resetLabel };
        resetItem.Click += (_, _) =>
        {
            _tableColumnLayouts.Clear();
            _tableColumnLayouts.AddRange(CreateDefaultTableColumns());
            RebuildTableView();
            SaveTableColumnsAsync();
        };
        items.Add(resetItem);

        menu.ItemsSource = items;
        menu.Open(anchor);
    }

    // ════════════════════════════════════════════════════════════════════════
    //  VIEWPORT-AWARE LAZY COVER LOADING FOR LIST & TABLE VIEWS
    // ════════════════════════════════════════════════════════════════════════

    private void EnsureVisibleLibraryCoversLoaded()
    {
        switch (_viewMode)
        {
            case LibraryViewMode.Grid:
                EnsureVisibleGridCoversLoaded();
                break;
            case LibraryViewMode.List:
                EnsureVisibleListCoversLoaded();
                break;
            case LibraryViewMode.Table:
                EnsureVisibleTableCoversLoaded();
                break;
        }
    }

    private void EnsureVisibleListCoversLoaded()
    {
        if (_closed || _viewMode != LibraryViewMode.List || _listCoverSlots.Count == 0
            || _listLoadCts is not { IsCancellationRequested: false } cts)
            return;

        EnsureVisibleLinearSlotsLoaded(_listCoverSlots, "WindowsListViewContainer", rowStride: 90, cts.Token);
    }

    private void EnsureVisibleTableCoversLoaded()
    {
        if (_closed || _viewMode != LibraryViewMode.Table || _tableCoverSlots.Count == 0
            || _tableLoadCts is not { IsCancellationRequested: false } cts)
            return;

        EnsureVisibleLinearSlotsLoaded(_tableCoverSlots, "TableViewContainer", rowStride: 52, cts.Token);
    }

    private void EnsureVisibleLinearSlotsLoaded(
        List<CoverCardSlot> slots,
        string containerName,
        double rowStride,
        CancellationToken token)
    {
        var scroll = this.FindControl<ScrollViewer>("LibraryHomeScroll");
        var scrollY = scroll?.Offset.Y ?? 0;
        var viewportH = scroll is { Viewport.Height: > 100 } ? scroll.Viewport.Height : 900;
        double topOffset = 0;
        if (this.FindControl<Control>(containerName) is { Bounds.Top: > 0 } container)
            topOffset = container.Bounds.Top;

        var visibleTop = Math.Max(0, scrollY - topOffset);
        var visibleBottom = visibleTop + viewportH;
        var firstIdx = Math.Clamp((int)Math.Floor(visibleTop / rowStride) - 6, 0, slots.Count);
        var lastIdx = Math.Clamp((int)Math.Ceiling(visibleBottom / rowStride) + 12, firstIdx, slots.Count);

        for (var i = firstIdx; i < lastIdx; i++)
        {
            var slot = slots[i];
            if (slot.LoadStarted) continue;
            StartCoverSlotLoad(slot, token);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  MULTI-SELECTION & FLOATING BOTTOM ACTION BAR (1:1 WINDOWS PARITY)
    // ════════════════════════════════════════════════════════════════════════

    private void SelectionModeToggleClicked(object? sender, RoutedEventArgs e)
    {
        _isSelectionModeActive = !_isSelectionModeActive;
        if (!_isSelectionModeActive && _selectedGameIds.Count > 0)
            _selectedGameIds.Clear();
        SyncMultiSelectionUi();
    }

    private bool HandleMultiSelectClick(LibraryEntry entry, KeyModifiers modifiers)
    {
        if (entry.GameId is not { } gid) return false;
        if (modifiers.HasFlag(KeyModifiers.Shift))
        {
            ExtendMultiSelectionRange(gid);
            return true;
        }
        if (modifiers.HasFlag(KeyModifiers.Control) || _isSelectionModeActive)
        {
            ToggleGameSelection(gid);
            return true;
        }
        return false;
    }

    private void ToggleGameSelection(long gameId)
    {
        if (!_selectedGameIds.Remove(gameId))
            _selectedGameIds.Add(gameId);
        _selectionAnchorGameId = gameId;
        SyncMultiSelectionUi();
    }

    private void ExtendMultiSelectionRange(long targetGameId)
    {
        var anchorId = _selectionAnchorGameId ?? targetGameId;
        var ids = _visibleEntries.Where(e => e.GameId.HasValue).Select(e => e.GameId!.Value).ToArray();
        var startIdx = Array.IndexOf(ids, anchorId);
        var endIdx = Array.IndexOf(ids, targetGameId);
        if (startIdx < 0 || endIdx < 0)
        {
            ToggleGameSelection(targetGameId);
            return;
        }
        if (startIdx > endIdx) (startIdx, endIdx) = (endIdx, startIdx);
        for (var i = startIdx; i <= endIdx; i++)
            _selectedGameIds.Add(ids[i]);
        _selectionAnchorGameId = targetGameId;
        SyncMultiSelectionUi();
    }

    private void SelectAllVisibleGames()
    {
        foreach (var entry in _visibleEntries)
        {
            if (entry.GameId is { } gid)
                _selectedGameIds.Add(gid);
        }
        SyncMultiSelectionUi();
    }

    private void ClearMultiSelection()
    {
        _selectedGameIds.Clear();
        _selectionAnchorGameId = null;
        _isSelectionModeActive = false;
        SyncMultiSelectionUi();
    }

    private void SyncMultiSelectionUi()
    {
        if (this.FindControl<ToggleButton>("BulkEditButton") is { } selectBtn)
            selectBtn.IsChecked = _isSelectionModeActive || _selectedGameIds.Count > 0;

        var count = _selectedGameIds.Count;
        var showBar = count > 0 || (_bulkEditService?.CanUndo == true && _isSelectionModeActive);
        if (this.FindControl<Border>("LibrarySelectionBar") is { } bar)
            bar.IsVisible = showBar;
        if (this.FindControl<TextBlock>("LibrarySelectionCountText") is { } countText)
            countText.Text = count == 1 ? "1 game selected" : $"{count} games selected";
        if (this.FindControl<Button>("SelectionUndoButton") is { } undoBtn)
            undoBtn.IsEnabled = _bulkEditService?.CanUndo == true;

        var active = AvaloniaAppearanceService.Current;
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var selectedBrush = AvaloniaAppearanceService.Brush(active, "SelectedBrush");

        foreach (var (gid, border) in _listRowBorders)
        {
            var sel = _selectedGameIds.Contains(gid);
            border.BorderBrush = sel ? accentBrush : lineBrush;
            border.BorderThickness = new Thickness(sel ? 2 : 1);
        }

        foreach (var (gid, tuple) in _tableRowControls)
        {
            var sel = _selectedGameIds.Contains(gid);
            tuple.RowBorder.Background = sel ? selectedBrush : Brushes.Transparent;
            if (tuple.CheckBox is not null)
                tuple.CheckBox.IsChecked = sel;
        }

        foreach (var (gid, border) in _gridCardBorders)
        {
            var sel = _selectedGameIds.Contains(gid);
            border.BorderBrush = sel ? accentBrush : lineBrush;
            border.BorderThickness = new Thickness(sel ? 2 : 1);
        }
    }

    private void SelectionSelectAllClicked(object? sender, RoutedEventArgs e) => SelectAllVisibleGames();

    private void SelectionClearClicked(object? sender, RoutedEventArgs e) => ClearMultiSelection();

    private void SelectionStatusClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || _selectedGameIds.Count == 0) return;
        var menu = new ContextMenu();
        var items = new List<object>();
        foreach (var status in GameCompletionStatus.AllIds)
        {
            var captured = status;
            var item = new MenuItem { Header = GameCompletionStatus.TranslateLabel(captured) };
            item.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
                new BulkEditCommand(_selectedGameIds.ToArray(), SetCompletionStatus: captured));
            items.Add(item);
        }
        menu.ItemsSource = items;
        menu.Open(anchor);
    }

    private void SelectionFavoriteClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || _selectedGameIds.Count == 0) return;
        var menu = new ContextMenu();
        var addFav = new MenuItem { Header = Loc.T("UiFavorite", "Add to favorites") };
        addFav.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
            new BulkEditCommand(_selectedGameIds.ToArray(), SetFavorite: true));
        var remFav = new MenuItem { Header = Loc.T("UiRemoveFavorite", "Remove from favorites") };
        remFav.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
            new BulkEditCommand(_selectedGameIds.ToArray(), SetFavorite: false));
        menu.ItemsSource = new object[] { addFav, remFav };
        menu.Open(anchor);
    }

    private void SelectionVisibilityClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || _selectedGameIds.Count == 0) return;
        var menu = new ContextMenu();
        var hideItem = new MenuItem { Header = Loc.T("UiHide", "Hide selected") };
        hideItem.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
            new BulkEditCommand(_selectedGameIds.ToArray(), SetHidden: true));
        var showItem = new MenuItem { Header = Loc.T("UiUnhide", "Unhide selected") };
        showItem.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
            new BulkEditCommand(_selectedGameIds.ToArray(), SetHidden: false));
        menu.ItemsSource = new object[] { hideItem, showItem };
        menu.Open(anchor);
    }

    private void SelectionCollectionsClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor || _selectedGameIds.Count == 0) return;
        var menu = new ContextMenu();
        var items = new List<object>();
        if (_sidebarCollections.Count == 0)
        {
            items.Add(new MenuItem { Header = "No collections yet", IsEnabled = false });
        }
        else
        {
            foreach (var col in _sidebarCollections)
            {
                var capturedName = col.Name;
                var addItem = new MenuItem { Header = $"+ {capturedName}" };
                addItem.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
                    new BulkEditCommand(_selectedGameIds.ToArray(), AddToCollections: [capturedName]));
                items.Add(addItem);
            }
            items.Add(new Separator());
            foreach (var col in _sidebarCollections)
            {
                var capturedName = col.Name;
                var remItem = new MenuItem { Header = $"− {capturedName}" };
                remItem.Click += (_, _) => _ = ApplyQuickBulkCommandAsync(
                    new BulkEditCommand(_selectedGameIds.ToArray(), RemoveFromCollections: [capturedName]));
                items.Add(remItem);
            }
        }
        menu.ItemsSource = items;
        menu.Open(anchor);
    }

    private void SelectionTagsClicked(object? sender, RoutedEventArgs e)
    {
        if (_selectedGameIds.Count == 0) return;
        // Open BulkEditWindow scoped to selected games for adding/removing/replacing tags cleanly.
        BulkEditClicked(sender, e);
    }

    private async void SelectionUndoClicked(object? sender, RoutedEventArgs e)
    {
        if (_bulkEditService is not { CanUndo: true } svc || _closed) return;
        try
        {
            var undone = await svc.UndoAsync(_closing.Token);
            if (undone is not null && !_closed)
            {
                ShowToast($"Undone: {undone.Summary}");
                await RefreshLibraryAsync();
                SyncMultiSelectionUi();
            }
        }
        catch (Exception ex)
        {
            RecordError("BulkUndo", ex);
        }
    }

    private async Task ApplyQuickBulkCommandAsync(BulkEditCommand command)
    {
        if (GetOrCreateBulkEditService() is not { } svc || _closed) return;
        try
        {
            var result = await svc.ApplyAsync(command, _closing.Token);
            if (!_closed)
            {
                ShowToast(result.Summary);
                await RefreshLibraryAsync();
                SyncMultiSelectionUi();
            }
        }
        catch (Exception ex)
        {
            RecordError("BulkEdit", ex);
        }
    }
}
