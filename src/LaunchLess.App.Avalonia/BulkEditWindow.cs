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
    private readonly LibraryBulkEditService _bulk;
    private readonly ListBox _gamesList;
    private readonly ComboBox _completionBox;
    private readonly TextBox _addTagsBox;
    private readonly TextBox _addCollectionBox;
    private readonly ComboBox _favoriteBox;
    private readonly ComboBox _hiddenBox;
    private readonly TextBlock _status;
    private readonly IReadOnlyList<Game> _games;

    public bool AppliedChanges { get; private set; }

    public BulkEditWindow(LibraryStore store, IReadOnlyList<Game> games)
    {
        _bulk = new LibraryBulkEditService(store);
        _games = games;

        Title = "Bulk edit library";
        Width = 680;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _gamesList = new ListBox
        {
            SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle,
            ItemsSource = games.Select(g => g.Title).ToArray(),
            MinHeight = 200
        };
        _completionBox = new ComboBox
        {
            ItemsSource = new[] { "(Unchanged)", "NotStarted", "Playing", "Completed", "Beaten", "OnHold", "Dropped" },
            SelectedIndex = 0
        };
        _addTagsBox = new TextBox { PlaceholderText = "Comma-separated tags to add" };
        _addCollectionBox = new TextBox { PlaceholderText = "Collection name to add" };
        _favoriteBox = new ComboBox { ItemsSource = new[] { "(Unchanged)", "Mark favorite", "Unmark favorite" }, SelectedIndex = 0 };
        _hiddenBox = new ComboBox { ItemsSource = new[] { "(Unchanged)", "Hide", "Unhide" }, SelectedIndex = 0 };
        _status = new TextBlock { Text = "Select one or more games, choose changes, then apply.", TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

        var selectAllBtn = new Button { Content = "Select all" };
        selectAllBtn.Click += (_, _) => _gamesList.SelectAll();
        var applyBtn = new Button { Content = "Apply to selected", Classes = { "accent" } };
        applyBtn.Click += async (_, _) => await ApplyAsync();
        var undoBtn = new Button { Content = "Undo last batch" };
        undoBtn.Click += async (_, _) => await UndoAsync();
        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        var form = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Completion status" }, _completionBox,
                new TextBlock { Text = "Add tags" }, _addTagsBox,
                new TextBlock { Text = "Add to collection" }, _addCollectionBox,
                new TextBlock { Text = "Favorite" }, _favoriteBox,
                new TextBlock { Text = "Visibility" }, _hiddenBox,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { selectAllBtn, applyBtn, undoBtn, closeBtn } },
                _status
            }
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 16, Margin = new Thickness(18) };
        Grid.SetColumn(_gamesList, 0);
        Grid.SetColumn(form, 1);
        grid.Children.Add(_gamesList);
        grid.Children.Add(form);
        Content = grid;
    }

    private async Task ApplyAsync()
    {
        var selectedIds = new List<long>();
        if (_gamesList.SelectedItems is not null)
        {
            for (var i = 0; i < _games.Count; i++)
            {
                if (_gamesList.Selection.IsSelected(i))
                    selectedIds.Add(_games[i].Id);
            }
        }
        if (selectedIds.Count == 0)
        {
            _status.Text = "Select at least one game first.";
            return;
        }
        var status = _completionBox.SelectedIndex > 0 ? _completionBox.SelectedItem as string : null;
        var tags = (_addTagsBox.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var collections = string.IsNullOrWhiteSpace(_addCollectionBox.Text) ? null : new[] { _addCollectionBox.Text.Trim() };
        bool? fav = _favoriteBox.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        bool? hidden = _hiddenBox.SelectedIndex switch { 1 => true, 2 => false, _ => null };

        var cmd = new BulkEditCommand(selectedIds, status, tags.Length > 0 ? tags : null, null, null, fav, hidden, collections, null);
        if (!cmd.HasAnyOperation)
        {
            _status.Text = "Choose at least one field to update.";
            return;
        }
        var result = await _bulk.ApplyAsync(cmd);
        AppliedChanges = true;
        _status.Text = $"Updated {result.AffectedCount} game(s): {result.Summary}";
    }

    private async Task UndoAsync()
    {
        var undone = await _bulk.UndoAsync();
        _status.Text = undone is null ? "Nothing to undo." : $"Reverted {undone.AffectedCount} game(s).";
        if (undone is not null) AppliedChanges = true;
    }
}
