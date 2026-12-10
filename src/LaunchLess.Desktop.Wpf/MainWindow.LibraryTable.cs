using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private readonly List<LibraryTableColumnLayout> _tableColumnLayouts = [];
    private readonly Dictionary<string, GridViewColumn> _tableColumnsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _tableLayoutSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _tableInitialized;
    private bool _rebuildingTableColumns;
    private bool _syncingTableSelection;

    private void InitializeLibraryTable()
    {
        if (_tableInitialized) return;
        _tableInitialized = true;

        _tableLayoutSaveTimer.Tick += (_, _) =>
        {
            _tableLayoutSaveTimer.Stop();
            if (_exitCancellation.IsCancellationRequested) return;
            _ = _viewModel.SaveLibraryTableColumnsAsync(_tableColumnLayouts.ToArray());
        };

        _viewModel.PropertyChanged += LibraryTable_ViewModelPropertyChanged;
        _viewModel.LibrarySelection.Changed += LibrarySelection_Changed;
        LibraryTableGridView.Columns.CollectionChanged += LibraryTableColumns_CollectionChanged;

        _tableColumnLayouts.Clear();
        _tableColumnLayouts.AddRange(LibraryTableColumns.CreateDefaults());
        RebuildLibraryTableColumns();

        _ = LoadSavedLibraryTableColumnsAsync();
        _ = LoadQuickFiltersDrawerStateAsync();
    }

    private const string QuickFiltersExpandedPreferenceKey = "desktop.library.quickFiltersExpanded";
    private bool _quickFiltersExpanded;

    private async Task LoadQuickFiltersDrawerStateAsync()
    {
        try
        {
            var raw = await _store.GetPreferenceAsync(QuickFiltersExpandedPreferenceKey, _exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested) return;
            var expanded = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
            await Dispatcher.InvokeAsync(() => SetQuickFiltersDrawerExpanded(expanded, animate: false));
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception ex) { AppDiagnosticsLog.Warning("MainWindow", "Could not load quick filters drawer state", ex); }
    }

    private void DesktopQuickFiltersToggle_Click(object sender, RoutedEventArgs e)
    {
        var next = !_quickFiltersExpanded;
        SetQuickFiltersDrawerExpanded(next, animate: true);
        _ = _store.SetPreferenceAsync(QuickFiltersExpandedPreferenceKey, next ? "true" : "false");
    }

    private int _quickFiltersAnimationGeneration;

    private void SetQuickFiltersDrawerExpanded(bool expand, bool animate)
    {
        _quickFiltersExpanded = expand;
        if (DesktopQuickFilterDrawer is null || DesktopQuickFilterBar is null) return;

        var generation = ++_quickFiltersAnimationGeneration;
        var useAnimation = animate && SystemParameters.ClientAreaAnimation;
        var currentHeight = DesktopQuickFilterDrawer.Visibility == Visibility.Visible ? DesktopQuickFilterDrawer.ActualHeight : 0d;
        var currentOpacity = DesktopQuickFilterDrawer.Visibility == Visibility.Visible ? DesktopQuickFilterDrawer.Opacity : 0d;
        DesktopQuickFilterDrawer.BeginAnimation(HeightProperty, null);
        DesktopQuickFilterDrawer.BeginAnimation(OpacityProperty, null);

        var targetAngle = expand ? 180d : 0d;
        if (DesktopQuickFiltersChevronRotate is not null)
        {
            DesktopQuickFiltersChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            if (useAnimation)
            {
                DesktopQuickFiltersChevronRotate.BeginAnimation(RotateTransform.AngleProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                    });
            }
            else
            {
                DesktopQuickFiltersChevronRotate.Angle = targetAngle;
            }
        }

        UpdateQuickFiltersToggleAccessibility();

        if (expand)
        {
            DesktopQuickFilterDrawer.Visibility = Visibility.Visible;
            DesktopQuickFilterDrawer.Height = double.NaN;
            var availableWidth = LibraryHeader.ActualWidth > 0 ? LibraryHeader.ActualWidth : Math.Max(400, ActualWidth - 56);
            DesktopQuickFilterDrawer.Measure(new Size(availableWidth, double.PositiveInfinity));
            var targetHeight = DesktopQuickFilterDrawer.DesiredSize.Height > 0
                ? DesktopQuickFilterDrawer.DesiredSize.Height
                : 41d;

            if (!useAnimation)
            {
                DesktopQuickFilterDrawer.Height = double.NaN;
                DesktopQuickFilterDrawer.Opacity = 1;
                return;
            }

            var startHeight = Math.Clamp(currentHeight, 0, targetHeight);
            DesktopQuickFilterDrawer.Height = startHeight;
            DesktopQuickFilterDrawer.Opacity = currentOpacity;
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            var heightAnim = new System.Windows.Media.Animation.DoubleAnimation(startHeight, targetHeight, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = ease,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
            };
            heightAnim.Completed += (_, _) =>
            {
                if (generation == _quickFiltersAnimationGeneration && _quickFiltersExpanded)
                {
                    DesktopQuickFilterDrawer.Height = double.NaN;
                    DesktopQuickFilterDrawer.BeginAnimation(HeightProperty, null);
                }
            };
            var opacityAnim = new System.Windows.Media.Animation.DoubleAnimation(currentOpacity, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = ease,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
            };
            opacityAnim.Completed += (_, _) =>
            {
                if (generation == _quickFiltersAnimationGeneration && _quickFiltersExpanded)
                {
                    DesktopQuickFilterDrawer.Opacity = 1;
                    DesktopQuickFilterDrawer.BeginAnimation(OpacityProperty, null);
                }
            };
            DesktopQuickFilterDrawer.BeginAnimation(HeightProperty, heightAnim);
            DesktopQuickFilterDrawer.BeginAnimation(OpacityProperty, opacityAnim);
        }
        else
        {
            if (!useAnimation)
            {
                DesktopQuickFilterDrawer.Height = 0;
                DesktopQuickFilterDrawer.Opacity = 0;
                DesktopQuickFilterDrawer.Visibility = Visibility.Collapsed;
                return;
            }

            var startHeight = currentHeight > 0 ? currentHeight : 41d;
            DesktopQuickFilterDrawer.Height = startHeight;
            DesktopQuickFilterDrawer.Opacity = currentOpacity;
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            var heightAnim = new System.Windows.Media.Animation.DoubleAnimation(startHeight, 0, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = ease,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
            };
            heightAnim.Completed += (_, _) =>
            {
                if (generation == _quickFiltersAnimationGeneration && !_quickFiltersExpanded)
                {
                    DesktopQuickFilterDrawer.Height = 0;
                    DesktopQuickFilterDrawer.Visibility = Visibility.Collapsed;
                    DesktopQuickFilterDrawer.BeginAnimation(HeightProperty, null);
                }
            };
            var opacityAnim = new System.Windows.Media.Animation.DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = ease,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
            };
            opacityAnim.Completed += (_, _) =>
            {
                if (generation == _quickFiltersAnimationGeneration && !_quickFiltersExpanded)
                {
                    DesktopQuickFilterDrawer.Opacity = 0;
                    DesktopQuickFilterDrawer.BeginAnimation(OpacityProperty, null);
                }
            };
            DesktopQuickFilterDrawer.BeginAnimation(HeightProperty, heightAnim);
            DesktopQuickFilterDrawer.BeginAnimation(OpacityProperty, opacityAnim);
        }
    }

    private void UpdateQuickFiltersToggleAccessibility()
    {
        if (DesktopQuickFiltersToggleButton is null) return;
        var label = LocalizationService.TranslateKey(
            _quickFiltersExpanded ? "QuickFilterToggleHideTooltip" : "QuickFilterToggleShowTooltip");
        DesktopQuickFiltersToggleButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(DesktopQuickFiltersToggleButton, label);
    }

    private void DisposeLibraryTable()
    {
        if (!_tableInitialized) return;
        _tableLayoutSaveTimer.Stop();
        _viewModel.PropertyChanged -= LibraryTable_ViewModelPropertyChanged;
        _viewModel.LibrarySelection.Changed -= LibrarySelection_Changed;
        LibraryTableGridView.Columns.CollectionChanged -= LibraryTableColumns_CollectionChanged;
        DetachTableColumnWidthListeners();
    }

    private async Task LoadSavedLibraryTableColumnsAsync()
    {
        try
        {
            var saved = await _viewModel.GetLibraryTableColumnsAsync(_exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested) return;
            await Dispatcher.InvokeAsync(() =>
            {
                _tableColumnLayouts.Clear();
                _tableColumnLayouts.AddRange(saved);
                RebuildLibraryTableColumns();
            });
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception ex) { AppDiagnosticsLog.Warning("MainWindow", "Could not load library table column layout", ex); }
    }

    private void LibraryTable_ViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ActiveSortKey) or nameof(MainViewModel.SortDescending) or nameof(MainViewModel.SelectedSort) or "")
            RefreshLibraryTableHeaders();
        else if (e.PropertyName is nameof(MainViewModel.IsLibraryTableView) or nameof(MainViewModel.IsLibraryHome))
            SyncSelectionToTableListView();
    }

    private void LibrarySelection_Changed(object? sender, EventArgs e)
    {
        SyncSelectionToTableListView();
    }

    private void SyncSelectionToTableListView()
    {
        if (_syncingTableSelection || LibraryTableListView is null || !_viewModel.IsLibraryTableView) return;
        _syncingTableSelection = true;
        try
        {
            var selectedIds = _viewModel.LibrarySelection.SelectedIds;
            if (selectedIds.Count == 0)
            {
                if (LibraryTableListView.SelectedItems.Count > 0)
                    LibraryTableListView.UnselectAll();
                return;
            }

            if (selectedIds.Count == _viewModel.Games.Count && _viewModel.Games.Count > 0)
            {
                LibraryTableListView.SelectAll();
                return;
            }

            var currentSelected = new HashSet<long>();
            var toRemove = new List<object>();
            foreach (var obj in LibraryTableListView.SelectedItems)
            {
                if (obj is Game g && selectedIds.Contains(g.Id))
                    currentSelected.Add(g.Id);
                else
                    toRemove.Add(obj);
            }
            if (toRemove.Count == 0 && currentSelected.Count == selectedIds.Count)
                return;

            foreach (var obj in toRemove)
                LibraryTableListView.SelectedItems.Remove(obj);
            foreach (var game in _viewModel.Games)
            {
                if (selectedIds.Contains(game.Id) && !currentSelected.Contains(game.Id))
                    LibraryTableListView.SelectedItems.Add(game);
            }
        }
        finally
        {
            _syncingTableSelection = false;
        }
    }

    private void RebuildLibraryTableColumns()
    {
        _rebuildingTableColumns = true;
        try
        {
            DetachTableColumnWidthListeners();
            LibraryTableGridView.Columns.Clear();
            _tableColumnsById.Clear();

            var widthDescriptor = DependencyPropertyDescriptor.FromProperty(GridViewColumn.WidthProperty, typeof(GridViewColumn));
            foreach (var layout in _tableColumnLayouts.OrderBy(c => c.Order))
            {
                if (!layout.IsVisible) continue;
                var spec = LibraryTableColumns.FindSpec(layout.Id);
                if (spec is null) continue;

                var header = new GridViewColumnHeader
                {
                    Content = LibraryTableColumns.GetHeaderLabel(spec.Id, _viewModel.ActiveSortKey, _viewModel.SortDescending),
                    Tag = spec.Id,
                    Style = (Style)FindResource("LibraryTableColumnHeader")
                };
                header.ContextMenuOpening += LibraryTableHeader_ContextMenuOpening;

                var column = new GridViewColumn
                {
                    Header = header,
                    Width = layout.Width,
                    CellTemplate = BuildTableCellTemplate(spec.Id)
                };

                widthDescriptor?.AddValueChanged(column, LibraryTableColumn_WidthChanged);
                _tableColumnsById[spec.Id] = column;
                LibraryTableGridView.Columns.Add(column);
            }
        }
        finally
        {
            _rebuildingTableColumns = false;
        }
    }

    private void DetachTableColumnWidthListeners()
    {
        var widthDescriptor = DependencyPropertyDescriptor.FromProperty(GridViewColumn.WidthProperty, typeof(GridViewColumn));
        if (widthDescriptor is null) return;
        foreach (var col in _tableColumnsById.Values)
            widthDescriptor.RemoveValueChanged(col, LibraryTableColumn_WidthChanged);
    }

    private void LibraryTableColumn_WidthChanged(object? sender, EventArgs e)
    {
        if (_rebuildingTableColumns || sender is not GridViewColumn col || col.Header is not GridViewColumnHeader { Tag: string id }) return;
        var spec = LibraryTableColumns.FindSpec(id);
        if (spec is null || !double.IsFinite(col.Width)) return;
        var clamped = Math.Clamp(col.Width, spec.MinWidth, 900);
        for (var i = 0; i < _tableColumnLayouts.Count; i++)
        {
            if (string.Equals(_tableColumnLayouts[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                _tableColumnLayouts[i] = _tableColumnLayouts[i] with { Width = clamped };
                ScheduleSaveTableLayout();
                break;
            }
        }
    }

    private void LibraryTableColumns_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_rebuildingTableColumns || e.Action != NotifyCollectionChangedAction.Move) return;

        // Reconcile visible order while keeping hidden columns in their relative positions.
        var visibleOrder = new List<string>(LibraryTableGridView.Columns.Count);
        foreach (var col in LibraryTableGridView.Columns)
        {
            if (col.Header is GridViewColumnHeader { Tag: string id })
                visibleOrder.Add(id);
        }

        var nextOrder = new List<LibraryTableColumnLayout>(_tableColumnLayouts.Count);
        var byId = _tableColumnLayouts.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var orderIdx = 0;
        foreach (var id in visibleOrder)
        {
            if (byId.TryGetValue(id, out var entry))
                nextOrder.Add(entry with { Order = orderIdx++ });
        }
        foreach (var entry in _tableColumnLayouts)
        {
            if (!entry.IsVisible)
                nextOrder.Add(entry with { Order = orderIdx++ });
        }

        _tableColumnLayouts.Clear();
        _tableColumnLayouts.AddRange(nextOrder);
        ScheduleSaveTableLayout();
    }

    private void ScheduleSaveTableLayout()
    {
        _tableLayoutSaveTimer.Stop();
        _tableLayoutSaveTimer.Start();
    }

    private void RefreshLibraryTableHeaders()
    {
        foreach (var (id, column) in _tableColumnsById)
        {
            if (column.Header is GridViewColumnHeader header)
                header.Content = LibraryTableColumns.GetHeaderLabel(id, _viewModel.ActiveSortKey, _viewModel.SortDescending);
        }
    }

    private DataTemplate BuildTableCellTemplate(string columnId)
    {
        var template = new DataTemplate(typeof(Game));

        if (columnId == "checkbox")
        {
            var hitArea = new FrameworkElementFactory(typeof(Border));
            hitArea.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            hitArea.SetValue(FrameworkElement.TagProperty, "library-table-checkbox-cell");
            hitArea.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            hitArea.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
            hitArea.SetValue(FrameworkElement.MinHeightProperty, 38d);
            hitArea.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);

            var cb = new FrameworkElementFactory(typeof(CheckBox));
            cb.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            cb.SetValue(UIElement.FocusableProperty, false);
            cb.SetValue(UIElement.IsHitTestVisibleProperty, false);
            var mb = new MultiBinding { Converter = (IMultiValueConverter)FindResource("GameMultiSelected"), Mode = BindingMode.OneWay };
            mb.Bindings.Add(new Binding(nameof(Game.Id)));
            mb.Bindings.Add(new Binding("DataContext.LibrarySelection") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1) });
            mb.Bindings.Add(new Binding("DataContext.LibrarySelection.Version") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Window), 1) });
            cb.SetBinding(ToggleButton.IsCheckedProperty, mb);

            hitArea.AppendChild(cb);
            template.VisualTree = hitArea;
            return template;
        }

        if (columnId == "cover")
        {
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(FrameworkElement.WidthProperty, 28d);
            border.SetValue(FrameworkElement.HeightProperty, 38d);
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            border.SetValue(UIElement.ClipToBoundsProperty, true);
            border.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");

            var grid = new FrameworkElementFactory(typeof(Grid));
            var initials = new FrameworkElementFactory(typeof(TextBlock));
            initials.SetBinding(TextBlock.TextProperty, new Binding(nameof(Game.Initials)));
            initials.SetValue(TextBlock.FontSizeProperty, 10d);
            initials.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            initials.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            initials.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

            var img = new FrameworkElementFactory(typeof(Image));
            img.SetBinding(Image.SourceProperty, new Binding(nameof(Game.ArtworkSource))
            {
                Converter = (IValueConverter)FindResource("FileImage"),
                ConverterParameter = "96"
            });
            img.SetValue(Image.StretchProperty, Stretch.UniformToFill);

            grid.AppendChild(initials);
            grid.AppendChild(img);
            border.AppendChild(grid);
            template.VisualTree = border;
            return template;
        }

        if (columnId == "stores")
        {
            var icons = new FrameworkElementFactory(typeof(ItemsControl));
            icons.SetResourceReference(FrameworkElement.StyleProperty, "LibraryStoreIcons");
            icons.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 6, 0));
            template.VisualTree = icons;
            return template;
        }

        var tb = new FrameworkElementFactory(typeof(TextBlock));
        tb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        tb.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 6, 0));
        tb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        tb.SetValue(TextBlock.FontSizeProperty, 12.5d);

        var (bindingPath, bold, muted, accent) = columnId switch
        {
            "title" => (nameof(Game.Title), true, false, false),
            "installed" => (nameof(Game.InstalledStateLabel), false, false, false),
            "status" => (nameof(Game.CompletionStatusLabel), false, false, false),
            "playtime" => (nameof(Game.LibraryPlaytimeLabel), true, false, false),
            "lastPlayed" => (nameof(Game.LastPlayedShortLabel), false, true, false),
            "hltb" => (nameof(Game.HltbCompactSummary), false, true, false),
            "tags" => (nameof(Game.Tags), false, true, false),
            "collections" => (nameof(Game.Collections), false, true, false),
            "favorite" => (nameof(Game.FavoriteDisplayLabel), true, false, true),
            "platform" => (nameof(Game.Platform), false, true, false),
            "provenance" => (nameof(Game.PrimaryProvenanceLabel), false, true, false),
            _ => (nameof(Game.Title), false, false, false)
        };

        tb.SetBinding(TextBlock.TextProperty, new Binding(bindingPath));
        if (bold) tb.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        if (muted) tb.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        else if (accent) tb.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        template.VisualTree = tb;
        return template;
    }

    private void LibraryTableListView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<GridViewColumnHeader>(source) is not null) return;
        if (FindAncestor<ScrollBar>(source) is not null) return;

        var row = FindAncestor<ListViewItem>(source);
        if (row?.DataContext is not Game game) return;

        var clickedCheckboxCell = IsInsideTaggedElement(source, "library-table-checkbox-cell")
            || FindAncestor<CheckBox>(source) is not null;

        if (e.ClickCount >= 2 && !clickedCheckboxCell && !_viewModel.LibrarySelection.IsSelectionModeActive)
        {
            _viewModel.SelectLibraryGameCommand.Execute(game);
            e.Handled = true;
            return;
        }

        var modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Shift) != 0)
        {
            _viewModel.LibrarySelection.ExtendRange(game.Id, _viewModel.Games);
            e.Handled = true;
            return;
        }

        if (clickedCheckboxCell
            || (modifiers & ModifierKeys.Control) != 0
            || _viewModel.LibrarySelection.IsSelectionModeActive)
        {
            _viewModel.LibrarySelection.Toggle(game.Id);
            e.Handled = true;
            return;
        }

        // Plain row click outside selection mode: update single selection cleanly without fighting ListView.
        _viewModel.LibrarySelection.SelectSingle(game.Id);
        e.Handled = true;
    }

    private static bool IsInsideTaggedElement(DependencyObject? current, string tag)
    {
        while (current is not null)
        {
            if (current is FrameworkElement fe && Equals(fe.Tag, tag))
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void LibraryTableColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Tag: string id }) return;
        var spec = LibraryTableColumns.FindSpec(id);
        if (spec?.SortKey is null) return;
        _viewModel.ToggleSortByColumn(spec.SortKey);
    }

    private void LibraryTableHeader_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement anchor)
            ShowLibraryTableColumnsMenu(anchor, PlacementMode.MousePoint);
    }

    private void LibraryTableColumnsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor)
            ShowLibraryTableColumnsMenu(anchor, PlacementMode.Bottom);
    }

    private void ShowLibraryTableColumnsMenu(FrameworkElement anchor, PlacementMode placement)
    {
        var menu = new ContextMenu { Padding = new Thickness(1) };
        foreach (var layout in _tableColumnLayouts)
        {
            var spec = LibraryTableColumns.FindSpec(layout.Id);
            if (spec is null || !spec.CanHide) continue;
            var colId = spec.Id;
            var item = new MenuItem
            {
                Header = LocalizationService.TranslateKey(spec.HeaderKey),
                IsCheckable = true,
                IsChecked = layout.IsVisible,
                StaysOpenOnClick = true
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
                RebuildLibraryTableColumns();
                ScheduleSaveTableLayout();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var resetItem = new MenuItem { Header = LocalizationService.TranslateKey("LibraryTableResetColumns") };
        resetItem.Click += (_, _) =>
        {
            _tableColumnLayouts.Clear();
            _tableColumnLayouts.AddRange(LibraryTableColumns.CreateDefaults());
            RebuildLibraryTableColumns();
            ScheduleSaveTableLayout();
        };
        menu.Items.Add(resetItem);

        menu.PlacementTarget = anchor;
        menu.Placement = placement;
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void LibraryTableListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTableSelection) return;
        _syncingTableSelection = true;
        try
        {
            var ids = new List<long>(LibraryTableListView.SelectedItems.Count);
            foreach (var item in LibraryTableListView.SelectedItems)
            {
                if (item is Game game) ids.Add(game.Id);
            }
            var anchor = (LibraryTableListView.SelectedItem as Game)?.Id;
            if (ids.Count == 0)
            {
                if (!_viewModel.LibrarySelection.IsSelectionModeActive)
                    _viewModel.LibrarySelection.Clear();
                else
                    _viewModel.LibrarySelection.ReplaceWith([]);
            }
            else
            {
                _viewModel.LibrarySelection.ReplaceWith(ids, anchor);
            }
        }
        finally
        {
            _syncingTableSelection = false;
        }
    }

    private void LibraryTableListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<GridViewColumnHeader>(e.OriginalSource as DependencyObject) is not null) return;
        if (LibraryTableListView.SelectedItem is Game game)
        {
            _viewModel.SelectLibraryGameCommand.Execute(game);
            e.Handled = true;
        }
    }

    private void LibraryTableListView_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && LibraryTableListView.SelectedItem is Game game)
        {
            _viewModel.SelectLibraryGameCommand.Execute(game);
            e.Handled = true;
        }
    }

    private async void LibraryTableListView_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var row = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (row?.DataContext is not Game game) return;
        e.Handled = true;
        try
        {
            var menu = await BuildGameContextMenuAsync(game);
            if (_exitCancellation.IsCancellationRequested) return;
            menu.PlacementTarget = row;
            menu.Placement = PlacementMode.MousePoint;
            row.ContextMenu = menu;
            menu.IsOpen = true;
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception ex) { _viewModel.SetStatusMessage(LocalizationService.Translate(ex.Message)); }
    }

    internal void LibraryCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Game game }) return;
        var modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Shift) != 0)
        {
            _viewModel.LibrarySelection.ExtendRange(game.Id, _viewModel.Games);
            e.Handled = true;
        }
        else if ((modifiers & ModifierKeys.Control) != 0 || _viewModel.LibrarySelection.IsSelectionModeActive)
        {
            _viewModel.LibrarySelection.Toggle(game.Id);
            e.Handled = true;
        }
    }

    private bool HandleLibraryKeyboardShortcut(KeyEventArgs e)
    {
        if (_viewModel.SelectedPageIndex != 0 || !_viewModel.IsLibraryHome) return false;

        // Never hijack Undo/Redo/Select-All inside text inputs or editable combos.
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
            or PasswordBox
            or ComboBox { IsEditable: true })
            return false;

        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control && e.Key == Key.Z && _viewModel.CanUndoBulkEdit)
        {
            _ = _viewModel.UndoBulkEditAsync();
            return true;
        }
        if ((modifiers == ModifierKeys.Control && e.Key == Key.Y
            || modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z)
            && _viewModel.CanRedoBulkEdit)
        {
            _ = _viewModel.RedoBulkEditAsync();
            return true;
        }
        if (modifiers == ModifierKeys.Control && e.Key == Key.A && _viewModel.Games.Count > 0)
        {
            _viewModel.LibrarySelection.SelectAllVisible(_viewModel.Games);
            return true;
        }
        if (modifiers == ModifierKeys.None && e.Key == Key.Escape
            && (_viewModel.LibrarySelection.HasSelection || _viewModel.LibrarySelection.IsSelectionModeActive))
        {
            _viewModel.LibrarySelection.Clear();
            return true;
        }
        return false;
    }

    private void BulkSelectAllVisible_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LibrarySelection.SelectAllVisible(_viewModel.Games);
    }

    private void BulkClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.LibrarySelection.Clear();
    }

    private async void BulkUndo_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.UndoBulkEditAsync(); }
        catch (Exception ex) { _viewModel.SetStatusMessage(LocalizationService.Translate(ex.Message)); }
    }

    private async void BulkOpenEditor_Click(object sender, RoutedEventArgs e)
    {
        await OpenBulkEditorDialogAsync();
    }

    internal async Task OpenBulkEditorDialogAsync()
    {
        var ids = _viewModel.LibrarySelection.SnapshotIds();
        if (ids.Length == 0) return;

        var dialog = new BulkGameEditorWindow(ids, _viewModel.AvailableCollectionNames) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ResultCommand is not { HasAnyOperation: true } cmd) return;

        try
        {
            await _viewModel.ApplyBulkEditAsync(cmd);
        }
        catch (Exception ex)
        {
            _viewModel.SetStatusMessage(LocalizationService.Translate(ex.Message));
        }
    }

    private void BulkQuickStatus_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var ids = _viewModel.LibrarySelection.SnapshotIds();
        if (ids.Length == 0) return;

        var menu = new ContextMenu { Padding = new Thickness(1) };
        foreach (var status in GameCompletionStatus.AllIds)
        {
            var selectedStatus = status;
            var item = new MenuItem { Header = GameCompletionStatus.TranslateLabel(status) };
            item.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, SetCompletionStatus: selectedStatus));
            menu.Items.Add(item);
        }
        OpenQuickBulkMenu(anchor, menu);
    }

    private void BulkQuickFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var ids = _viewModel.LibrarySelection.SnapshotIds();
        if (ids.Length == 0) return;

        var menu = new ContextMenu { Padding = new Thickness(1) };
        var setFav = new MenuItem { Header = LocalizationService.TranslateKey("BulkOpSetFavorite") };
        setFav.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, SetFavorite: true));
        var unsetFav = new MenuItem { Header = LocalizationService.TranslateKey("BulkOpUnsetFavorite") };
        unsetFav.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, SetFavorite: false));
        menu.Items.Add(setFav);
        menu.Items.Add(unsetFav);
        OpenQuickBulkMenu(anchor, menu);
    }

    private void BulkQuickHidden_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var ids = _viewModel.LibrarySelection.SnapshotIds();
        if (ids.Length == 0) return;

        var menu = new ContextMenu { Padding = new Thickness(1) };
        var hideItem = new MenuItem { Header = LocalizationService.TranslateKey("BulkOpSetHidden") };
        hideItem.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, SetHidden: true));
        var showItem = new MenuItem { Header = LocalizationService.TranslateKey("BulkOpUnsetHidden") };
        showItem.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, SetHidden: false));
        menu.Items.Add(hideItem);
        menu.Items.Add(showItem);
        OpenQuickBulkMenu(anchor, menu);
    }

    private void BulkQuickCollections_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var ids = _viewModel.LibrarySelection.SnapshotIds();
        if (ids.Length == 0) return;

        var menu = new ContextMenu { Padding = new Thickness(1) };
        var collections = _viewModel.AvailableCollectionNames;
        if (collections.Count > 0)
        {
            var addSub = new MenuItem { Header = LocalizationService.TranslateKey("BulkQuickAddToCollection") };
            var remSub = new MenuItem { Header = LocalizationService.TranslateKey("BulkQuickRemoveFromCollection") };
            foreach (var col in collections)
            {
                var name = col;
                var addItem = new MenuItem { Header = name };
                addItem.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, AddToCollections: [name]));
                addSub.Items.Add(addItem);

                var remItem = new MenuItem { Header = name };
                remItem.Click += async (_, _) => await _viewModel.ApplyBulkEditAsync(new BulkEditCommand(ids, RemoveFromCollections: [name]));
                remSub.Items.Add(remItem);
            }
            menu.Items.Add(addSub);
            menu.Items.Add(remSub);
            menu.Items.Add(new Separator());
        }

        var openFull = new MenuItem { Header = LocalizationService.TranslateKey("BulkOpenFullEditor") };
        openFull.Click += async (_, _) => await OpenBulkEditorDialogAsync();
        menu.Items.Add(openFull);
        OpenQuickBulkMenu(anchor, menu);
    }

    private async void BulkQuickTags_Click(object sender, RoutedEventArgs e)
    {
        await OpenBulkEditorDialogAsync();
    }

    private static void OpenQuickBulkMenu(FrameworkElement anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Top;
        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void QuickFilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: QuickFilterChipItem chip }) return;
        try
        {
            await _viewModel.ApplyQuickFilterPresetAsync(chip.IsAll ? null : chip.Preset, _exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception ex) { _viewModel.SetStatusMessage(LocalizationService.Translate(ex.Message)); }
    }

    private async void QuickFilterSaveCurrent_Click(object sender, RoutedEventArgs e)
    {
        var defaultName = !string.IsNullOrWhiteSpace(_viewModel.SearchText)
            ? _viewModel.SearchText.Trim()
            : _viewModel.SelectedFilterLabel;
        var name = DialogService.PromptText(
            this,
            LocalizationService.TranslateKey("QuickFilterSavePromptMessage"),
            LocalizationService.TranslateKey("QuickFilterSavePromptTitle"),
            defaultName,
            maxLength: 80);
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            await _viewModel.SaveCurrentViewAsQuickPresetAsync(name, pin: true, _exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception ex) { _viewModel.SetStatusMessage(LocalizationService.Translate(ex.Message)); }
    }

    private void QuickFilterManage_Click(object sender, RoutedEventArgs e)
    {
        new SavedFiltersWindow(_store, _viewModel) { Owner = this }.ShowDialog();
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
