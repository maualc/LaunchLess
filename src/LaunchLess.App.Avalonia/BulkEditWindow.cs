using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class BulkEditWindow : Window
{
    private readonly LibraryStore _store;
    private readonly LibraryBulkEditService _bulk;
    private readonly List<Game> _games;
    private readonly Dictionary<long, HashSet<string>> _collectionsByGame = [];
    private readonly Stack<int> _undoBatchCounts = new();
    private readonly Stack<int> _redoBatchCounts = new();

    private readonly TextBox _gameSearchBox;
    private readonly ListBox _gamesList;
    private readonly ComboBox _completionBox;
    private readonly TextBox _addTagsBox;
    private readonly TextBox _removeTagsBox;
    private readonly TextBox _replaceOldTagBox;
    private readonly TextBox _replaceNewTagBox;
    private readonly TextBox _addCollectionBox;
    private readonly TextBox _removeCollectionBox;
    private readonly ComboBox _existingCollectionsBox;
    private readonly ComboBox _favoriteBox;
    private readonly ComboBox _hiddenBox;
    private readonly TextBlock _previewSummary;
    private readonly ListBox _previewList;
    private readonly Button _applyBtn;
    private readonly Button _undoBtn;
    private readonly Button _redoBtn;
    private readonly TextBlock _status;

    private List<Game> _visibleGames;
    private bool _busy;

    public bool AppliedChanges { get; private set; }

    public BulkEditWindow(LibraryStore store, IReadOnlyList<Game> games)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _bulk = new LibraryBulkEditService(store);
        _games = games.ToList();
        _visibleGames = _games.ToList();

        Title = "Bulk edit library";
        Width = 980;
        Height = 680;
        MinWidth = 760;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _gameSearchBox = new TextBox { PlaceholderText = "Filter games…" };
        _gameSearchBox.TextChanged += (_, _) => FilterGamesList();

        _gamesList = new ListBox
        {
            SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle,
            ItemsSource = _visibleGames.Select(g => g.Title).ToArray()
        };
        _gamesList.SelectionChanged += (_, _) => UpdatePreview();

        var selectAllBtn = new Button { Content = "Select all" };
        selectAllBtn.Click += (_, _) => { _gamesList.SelectAll(); UpdatePreview(); };
        var selectNoneBtn = new Button { Content = "Select none" };
        selectNoneBtn.Click += (_, _) => { _gamesList.UnselectAll(); UpdatePreview(); };

        var leftPanel = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 8
        };
        var gamesHeader = new TextBlock { Text = $"Games ({_games.Count})", FontWeight = FontWeight.SemiBold };
        Grid.SetRow(gamesHeader, 0);
        Grid.SetRow(_gameSearchBox, 1);
        Grid.SetRow(_gamesList, 2);
        var selectRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { selectAllBtn, selectNoneBtn } };
        Grid.SetRow(selectRow, 3);
        leftPanel.Children.Add(gamesHeader);
        leftPanel.Children.Add(_gameSearchBox);
        leftPanel.Children.Add(_gamesList);
        leftPanel.Children.Add(selectRow);

        _completionBox = new ComboBox
        {
            ItemsSource = new[] { "(Unchanged)", "None", "PlanToPlay", "Playing", "OnHold", "Beaten", "Completed", "Abandoned" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _completionBox.SelectionChanged += (_, _) => UpdatePreview();

        _addTagsBox = new TextBox { PlaceholderText = "Comma-separated tags to add" };
        _addTagsBox.TextChanged += (_, _) => UpdatePreview();

        _removeTagsBox = new TextBox { PlaceholderText = "Comma-separated tags to remove" };
        _removeTagsBox.TextChanged += (_, _) => UpdatePreview();

        _replaceOldTagBox = new TextBox { PlaceholderText = "Old tag" };
        _replaceOldTagBox.TextChanged += (_, _) => UpdatePreview();

        _replaceNewTagBox = new TextBox { PlaceholderText = "New tag" };
        _replaceNewTagBox.TextChanged += (_, _) => UpdatePreview();

        _addCollectionBox = new TextBox { PlaceholderText = "Comma-separated collections to add" };
        _addCollectionBox.TextChanged += (_, _) => UpdatePreview();

        _removeCollectionBox = new TextBox { PlaceholderText = "Comma-separated collections to remove" };
        _removeCollectionBox.TextChanged += (_, _) => UpdatePreview();

        _existingCollectionsBox = new ComboBox
        {
            PlaceholderText = "Quick-pick existing collection…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var addPickBtn = new Button { Content = "+ Add" };
        addPickBtn.Click += (_, _) => AppendPickedCollection(_addCollectionBox);
        var removePickBtn = new Button { Content = "− Remove" };
        removePickBtn.Click += (_, _) => AppendPickedCollection(_removeCollectionBox);

        _favoriteBox = new ComboBox
        {
            ItemsSource = new[] { "(Unchanged)", "Mark favorite", "Unmark favorite" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _favoriteBox.SelectionChanged += (_, _) => UpdatePreview();

        _hiddenBox = new ComboBox
        {
            ItemsSource = new[] { "(Unchanged)", "Hide", "Unhide" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _hiddenBox.SelectionChanged += (_, _) => UpdatePreview();

        var replaceGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), ColumnSpacing = 6 };
        Grid.SetColumn(_replaceOldTagBox, 0);
        var arrow = new TextBlock { Text = "→", VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1);
        Grid.SetColumn(_replaceNewTagBox, 2);
        replaceGrid.Children.Add(_replaceOldTagBox);
        replaceGrid.Children.Add(arrow);
        replaceGrid.Children.Add(_replaceNewTagBox);

        var colPickerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        Grid.SetColumn(_existingCollectionsBox, 0);
        Grid.SetColumn(addPickBtn, 1);
        Grid.SetColumn(removePickBtn, 2);
        colPickerGrid.Children.Add(_existingCollectionsBox);
        colPickerGrid.Children.Add(addPickBtn);
        colPickerGrid.Children.Add(removePickBtn);

        var formStack = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(0, 0, 8, 0),
            Children =
            {
                new TextBlock { Text = "Changes to apply", FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = "Completion status" }, _completionBox,
                new TextBlock { Text = "Add tags" }, _addTagsBox,
                new TextBlock { Text = "Remove tags" }, _removeTagsBox,
                new TextBlock { Text = "Replace tag (old → new)" }, replaceGrid,
                new TextBlock { Text = "Collections" }, colPickerGrid,
                new TextBlock { Text = "Add to collections" }, _addCollectionBox,
                new TextBlock { Text = "Remove from collections" }, _removeCollectionBox,
                new TextBlock { Text = "Favorite" }, _favoriteBox,
                new TextBlock { Text = "Visibility" }, _hiddenBox
            }
        };
        var formScroll = new ScrollViewer { Content = formStack };

        _previewSummary = new TextBlock
        {
            Text = "Select games and edit fields to preview exact changes.",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        _previewList = new ListBox
        {
            MinHeight = 160
        };
        var previewPanel = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            RowSpacing = 8
        };
        var previewHeader = new TextBlock { Text = "Live preview", FontWeight = FontWeight.SemiBold };
        Grid.SetRow(previewHeader, 0);
        Grid.SetRow(_previewSummary, 1);
        Grid.SetRow(_previewList, 2);
        previewPanel.Children.Add(previewHeader);
        previewPanel.Children.Add(_previewSummary);
        previewPanel.Children.Add(_previewList);

        _applyBtn = new Button { Content = "Apply to selected", Classes = { "accent" } };
        _applyBtn.Click += async (_, _) => await ApplyAsync();
        _undoBtn = new Button { Content = "Undo", IsEnabled = false };
        _undoBtn.Click += async (_, _) => await UndoAsync();
        _redoBtn = new Button { Content = "Redo", IsEnabled = false };
        _redoBtn.Click += async (_, _) => await RedoAsync();
        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        _status = new TextBlock
        {
            Text = "Select one or more games, review the live preview, then apply.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        var mainColumns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("240,*,280"),
            ColumnSpacing = 14
        };
        Grid.SetColumn(leftPanel, 0);
        Grid.SetColumn(formScroll, 1);
        Grid.SetColumn(previewPanel, 2);
        mainColumns.Children.Add(leftPanel);
        mainColumns.Children.Add(formScroll);
        mainColumns.Children.Add(previewPanel);

        var footer = new DockPanel();
        var actionButtons = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { _applyBtn, _undoBtn, _redoBtn, closeBtn }
        };
        DockPanel.SetDock(actionButtons, Dock.Right);
        footer.Children.Add(actionButtons);
        footer.Children.Add(_status);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 12,
            Margin = new Thickness(18)
        };
        Grid.SetRow(mainColumns, 0);
        Grid.SetRow(footer, 1);
        root.Children.Add(mainColumns);
        root.Children.Add(footer);
        Content = root;

        Opened += async (_, _) => await LoadCollectionMetadataAsync();
    }

    private async Task LoadCollectionMetadataAsync()
    {
        try
        {
            var collections = await _store.GetCollectionsAsync();
            _existingCollectionsBox.ItemsSource = collections;
            if (collections.Count > 0) _existingCollectionsBox.SelectedIndex = 0;

            var memberships = await _store.GetCollectionMembershipsAsync();
            _collectionsByGame.Clear();
            foreach (var (colName, gameIds) in memberships)
            {
                foreach (var gid in gameIds)
                {
                    if (!_collectionsByGame.TryGetValue(gid, out var set))
                        _collectionsByGame[gid] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(colName);
                }
            }
            UpdatePreview();
        }
        catch
        {
            // Keep working even if collections fail to load.
        }
    }

    private void AppendPickedCollection(TextBox target)
    {
        if (_existingCollectionsBox.SelectedItem is not string picked || string.IsNullOrWhiteSpace(picked))
            return;
        var existing = SplitCsv(target.Text);
        if (!existing.Contains(picked, StringComparer.OrdinalIgnoreCase))
            existing.Add(picked);
        target.Text = string.Join(", ", existing);
    }

    private void FilterGamesList()
    {
        var query = _gameSearchBox.Text?.Trim() ?? "";
        var previouslySelected = GetSelectedGames().Select(g => g.Id).ToHashSet();
        _visibleGames = string.IsNullOrWhiteSpace(query)
            ? _games.ToList()
            : _games.Where(g => g.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _gamesList.ItemsSource = _visibleGames.Select(g => g.Title).ToArray();
        for (var i = 0; i < _visibleGames.Count; i++)
        {
            if (previouslySelected.Contains(_visibleGames[i].Id))
                _gamesList.Selection.Select(i);
        }
        UpdatePreview();
    }

    private List<Game> GetSelectedGames()
    {
        var selected = new List<Game>();
        for (var i = 0; i < _visibleGames.Count; i++)
        {
            if (_gamesList.Selection.IsSelected(i))
                selected.Add(_visibleGames[i]);
        }
        return selected;
    }

    private static List<string> SplitCsv(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private (string? Status, List<string> AddTags, List<string> RemoveTags, string OldTag, string NewTag,
        List<string> AddCols, List<string> RemoveCols, bool? Fav, bool? Hidden) ReadOperations()
    {
        var status = _completionBox.SelectedIndex > 0 ? _completionBox.SelectedItem as string : null;
        var addTags = SplitCsv(_addTagsBox.Text);
        var removeTags = SplitCsv(_removeTagsBox.Text);
        var oldTag = _replaceOldTagBox.Text?.Trim() ?? "";
        var newTag = _replaceNewTagBox.Text?.Trim() ?? "";
        var addCols = SplitCsv(_addCollectionBox.Text);
        var removeCols = SplitCsv(_removeCollectionBox.Text);
        bool? fav = _favoriteBox.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        bool? hidden = _hiddenBox.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        return (status, addTags, removeTags, oldTag, newTag, addCols, removeCols, fav, hidden);
    }

    private void UpdatePreview()
    {
        var selected = GetSelectedGames();
        if (selected.Count == 0)
        {
            _previewSummary.Text = "No games selected.";
            _previewList.ItemsSource = Array.Empty<string>();
            return;
        }

        var ops = ReadOperations();
        var hasReplace = !string.IsNullOrWhiteSpace(ops.OldTag) && !string.IsNullOrWhiteSpace(ops.NewTag);
        var hasAnyOp = ops.Status is not null || ops.AddTags.Count > 0 || ops.RemoveTags.Count > 0 || hasReplace
            || ops.AddCols.Count > 0 || ops.RemoveCols.Count > 0 || ops.Fav.HasValue || ops.Hidden.HasValue;

        if (!hasAnyOp)
        {
            _previewSummary.Text = $"{selected.Count} game(s) selected · no changes configured yet.";
            _previewList.ItemsSource = Array.Empty<string>();
            return;
        }

        var lines = new List<string>(selected.Count);
        var changedCount = 0;

        foreach (var game in selected)
        {
            var diffs = new List<string>();
            if (ops.Status is not null && !string.Equals(game.CompletionStatus, ops.Status, StringComparison.OrdinalIgnoreCase))
                diffs.Add($"Status: {game.CompletionStatus} → {ops.Status}");

            var currentTags = SplitCsv(game.Tags);
            var nextTags = new List<string>(currentTags);
            if (hasReplace && nextTags.RemoveAll(t => t.Equals(ops.OldTag, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                if (!nextTags.Contains(ops.NewTag, StringComparer.OrdinalIgnoreCase))
                    nextTags.Add(ops.NewTag);
            }
            foreach (var t in ops.AddTags)
            {
                if (!nextTags.Contains(t, StringComparer.OrdinalIgnoreCase))
                    nextTags.Add(t);
            }
            if (ops.RemoveTags.Count > 0)
            {
                var rem = new HashSet<string>(ops.RemoveTags, StringComparer.OrdinalIgnoreCase);
                nextTags.RemoveAll(t => rem.Contains(t));
            }
            var oldTagsStr = string.Join(", ", currentTags);
            var newTagsStr = string.Join(", ", nextTags);
            if (!string.Equals(oldTagsStr, newTagsStr, StringComparison.OrdinalIgnoreCase))
                diffs.Add($"Tags: [{(oldTagsStr.Length == 0 ? "none" : oldTagsStr)}] → [{(newTagsStr.Length == 0 ? "none" : newTagsStr)}]");

            var currentCols = _collectionsByGame.TryGetValue(game.Id, out var set) ? set.OrderBy(c => c).ToList() : [];
            var nextCols = new List<string>(currentCols);
            foreach (var c in ops.AddCols)
            {
                if (!nextCols.Contains(c, StringComparer.OrdinalIgnoreCase))
                    nextCols.Add(c);
            }
            if (ops.RemoveCols.Count > 0)
            {
                var rem = new HashSet<string>(ops.RemoveCols, StringComparer.OrdinalIgnoreCase);
                nextCols.RemoveAll(c => rem.Contains(c));
            }
            var oldColsStr = string.Join(", ", currentCols);
            var newColsStr = string.Join(", ", nextCols.OrderBy(c => c));
            if (!string.Equals(oldColsStr, newColsStr, StringComparison.OrdinalIgnoreCase))
                diffs.Add($"Collections: [{(oldColsStr.Length == 0 ? "none" : oldColsStr)}] → [{(newColsStr.Length == 0 ? "none" : newColsStr)}]");

            if (ops.Fav.HasValue && ops.Fav.Value != game.IsFavorite)
                diffs.Add($"Favorite: {(game.IsFavorite ? "Yes" : "No")} → {(ops.Fav.Value ? "Yes" : "No")}");
            if (ops.Hidden.HasValue && ops.Hidden.Value != game.IsHidden)
                diffs.Add($"Hidden: {(game.IsHidden ? "Yes" : "No")} → {(ops.Hidden.Value ? "Yes" : "No")}");

            if (diffs.Count > 0)
            {
                changedCount++;
                lines.Add($"{game.Title}: {string.Join(" · ", diffs)}");
            }
            else
            {
                lines.Add($"{game.Title}: (no change)");
            }
        }

        _previewSummary.Text = $"{changedCount} of {selected.Count} selected game(s) will change:";
        _previewList.ItemsSource = lines;
    }

    private async Task ApplyAsync()
    {
        if (_busy) return;
        var selected = GetSelectedGames();
        if (selected.Count == 0)
        {
            _status.Text = "Select at least one game first.";
            return;
        }

        var ops = ReadOperations();
        var hasReplace = !string.IsNullOrWhiteSpace(ops.OldTag) && !string.IsNullOrWhiteSpace(ops.NewTag);
        var hasBaseOps = ops.Status is not null || ops.AddTags.Count > 0 || ops.RemoveTags.Count > 0
            || ops.AddCols.Count > 0 || ops.RemoveCols.Count > 0 || ops.Fav.HasValue || ops.Hidden.HasValue;

        if (!hasBaseOps && !hasReplace)
        {
            _status.Text = "Choose at least one field to update.";
            return;
        }

        _busy = true;
        UpdateActionButtons();
        try
        {
            var batchesApplied = 0;
            var totalAffected = 0;
            var allSnapshots = new List<BulkEditGameSnapshot>();

            if (hasReplace)
            {
                var withOldTag = selected.Where(g => SplitCsv(g.Tags).Contains(ops.OldTag, StringComparer.OrdinalIgnoreCase)).ToList();
                var withoutOldTag = selected.Where(g => !SplitCsv(g.Tags).Contains(ops.OldTag, StringComparer.OrdinalIgnoreCase)).ToList();

                if (withOldTag.Count > 0)
                {
                    var addWithReplace = ops.AddTags.Append(ops.NewTag).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var removeWithReplace = ops.RemoveTags.Append(ops.OldTag).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var cmd = new BulkEditCommand(
                        withOldTag.Select(g => g.Id).ToArray(),
                        ops.Status,
                        addWithReplace,
                        removeWithReplace,
                        null,
                        ops.Fav,
                        ops.Hidden,
                        ops.AddCols.Count > 0 ? ops.AddCols : null,
                        ops.RemoveCols.Count > 0 ? ops.RemoveCols : null);
                    var res = await _bulk.ApplyAsync(cmd);
                    batchesApplied++;
                    totalAffected += res.AffectedCount;
                    allSnapshots.AddRange(res.AppliedSnapshots);
                }

                if (withoutOldTag.Count > 0 && hasBaseOps)
                {
                    var cmd = new BulkEditCommand(
                        withoutOldTag.Select(g => g.Id).ToArray(),
                        ops.Status,
                        ops.AddTags.Count > 0 ? ops.AddTags : null,
                        ops.RemoveTags.Count > 0 ? ops.RemoveTags : null,
                        null,
                        ops.Fav,
                        ops.Hidden,
                        ops.AddCols.Count > 0 ? ops.AddCols : null,
                        ops.RemoveCols.Count > 0 ? ops.RemoveCols : null);
                    var res = await _bulk.ApplyAsync(cmd);
                    batchesApplied++;
                    totalAffected += res.AffectedCount;
                    allSnapshots.AddRange(res.AppliedSnapshots);
                }
            }
            else
            {
                var cmd = new BulkEditCommand(
                    selected.Select(g => g.Id).ToArray(),
                    ops.Status,
                    ops.AddTags.Count > 0 ? ops.AddTags : null,
                    ops.RemoveTags.Count > 0 ? ops.RemoveTags : null,
                    null,
                    ops.Fav,
                    ops.Hidden,
                    ops.AddCols.Count > 0 ? ops.AddCols : null,
                    ops.RemoveCols.Count > 0 ? ops.RemoveCols : null);
                var res = await _bulk.ApplyAsync(cmd);
                batchesApplied = 1;
                totalAffected = res.AffectedCount;
                allSnapshots.AddRange(res.AppliedSnapshots);
            }

            if (batchesApplied == 0)
            {
                _status.Text = $"None of the selected games had tag '{ops.OldTag}'.";
                return;
            }

            _undoBatchCounts.Push(batchesApplied);
            _redoBatchCounts.Clear();
            ApplySnapshotsLocally(allSnapshots);
            AppliedChanges = true;
            _status.Text = $"Updated {totalAffected} game(s).";
            await LoadCollectionMetadataAsync();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
        }
    }

    private async Task UndoAsync()
    {
        if (_busy || !_bulk.CanUndo) return;
        _busy = true;
        UpdateActionButtons();
        try
        {
            var count = _undoBatchCounts.Count > 0 ? _undoBatchCounts.Pop() : 1;
            var totalReverted = 0;
            var snapshots = new List<BulkEditGameSnapshot>();
            for (var i = 0; i < count; i++)
            {
                var undone = await _bulk.UndoAsync();
                if (undone is null) break;
                totalReverted += undone.AffectedCount;
                snapshots.AddRange(undone.AppliedSnapshots);
            }
            _redoBatchCounts.Push(count);
            ApplySnapshotsLocally(snapshots);
            AppliedChanges = true;
            _status.Text = $"Reverted {totalReverted} game(s).";
            await LoadCollectionMetadataAsync();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
        }
    }

    private async Task RedoAsync()
    {
        if (_busy || !_bulk.CanRedo) return;
        _busy = true;
        UpdateActionButtons();
        try
        {
            var count = _redoBatchCounts.Count > 0 ? _redoBatchCounts.Pop() : 1;
            var totalRedone = 0;
            var snapshots = new List<BulkEditGameSnapshot>();
            for (var i = 0; i < count; i++)
            {
                var redone = await _bulk.RedoAsync();
                if (redone is null) break;
                totalRedone += redone.AffectedCount;
                snapshots.AddRange(redone.AppliedSnapshots);
            }
            _undoBatchCounts.Push(count);
            ApplySnapshotsLocally(snapshots);
            AppliedChanges = true;
            _status.Text = $"Re-applied changes to {totalRedone} game(s).";
            await LoadCollectionMetadataAsync();
        }
        catch (Exception ex)
        {
            _status.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateActionButtons();
        }
    }

    private void ApplySnapshotsLocally(IEnumerable<BulkEditGameSnapshot> snapshots)
    {
        var byId = snapshots.ToDictionary(s => s.GameId);
        for (var i = 0; i < _games.Count; i++)
        {
            if (byId.TryGetValue(_games[i].Id, out var snap))
            {
                _games[i] = _games[i] with
                {
                    Tags = snap.Tags,
                    IsFavorite = snap.IsFavorite,
                    IsHidden = snap.IsHidden,
                    CompletionStatus = snap.CompletionStatus
                };
                _collectionsByGame[snap.GameId] = new HashSet<string>(snap.Collections, StringComparer.OrdinalIgnoreCase);
            }
        }
        for (var i = 0; i < _visibleGames.Count; i++)
        {
            if (byId.TryGetValue(_visibleGames[i].Id, out var snap))
            {
                _visibleGames[i] = _visibleGames[i] with
                {
                    Tags = snap.Tags,
                    IsFavorite = snap.IsFavorite,
                    IsHidden = snap.IsHidden,
                    CompletionStatus = snap.CompletionStatus
                };
            }
        }
        UpdatePreview();
    }

    private void UpdateActionButtons()
    {
        _applyBtn.IsEnabled = !_busy;
        _undoBtn.IsEnabled = !_busy && _bulk.CanUndo;
        _redoBtn.IsEnabled = !_busy && _bulk.CanRedo;
        ToolTip.SetTip(_undoBtn, _bulk.NextUndoSummary ?? "Undo last batch");
        ToolTip.SetTip(_redoBtn, _bulk.NextRedoSummary ?? "Redo reverted batch");
    }
}
