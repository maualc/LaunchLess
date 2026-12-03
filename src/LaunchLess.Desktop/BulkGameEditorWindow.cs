using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

/// <summary>
/// Themed Desktop multi-field bulk editor dialog allowing combined status, tags, collections,
/// favorite, and visibility changes with live preview summary.
/// </summary>
public sealed class BulkGameEditorWindow : Window
{
    private readonly IReadOnlyList<long> _gameIds;
    private readonly ComboBox _statusCombo;
    private readonly TextBox _addTagsBox;
    private readonly TextBox _removeTagsBox;
    private readonly CheckBox _replaceTagsCheck;
    private readonly TextBox _addCollectionsBox;
    private readonly TextBox _removeCollectionsBox;
    private readonly ComboBox _favoriteCombo;
    private readonly ComboBox _hiddenCombo;
    private readonly TextBlock _previewText;
    private readonly Button _applyButton;

    public BulkEditCommand? ResultCommand { get; private set; }

    public BulkGameEditorWindow(IReadOnlyList<long> gameIds, IReadOnlyList<string> existingCollections)
    {
        _gameIds = gameIds.Distinct().ToArray();

        Title = LocalizationService.TranslateKey("BulkEditorTitle");
        Width = 600;
        MinWidth = 520;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 760;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        FontFamily = new FontFamily("Segoe UI");

        var root = new Grid { Margin = new Thickness(24, 20, 24, 20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.FormatKey("BulkEditorSubtitle", _gameIds.Count),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold
        });
        var hint = new TextBlock
        {
            Text = LocalizationService.TranslateKey("BulkEditorHint"),
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        header.Children.Add(hint);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var form = new StackPanel();

        // 1. Completion status
        form.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldStatus")));
        _statusCombo = new ComboBox { Height = 34, Margin = new Thickness(0, 4, 0, 12) };
        _statusCombo.Items.Add(new ComboItem(null, LocalizationService.TranslateKey("BulkKeepUnchanged")));
        foreach (var status in GameCompletionStatus.AllIds)
            _statusCombo.Items.Add(new ComboItem(status, GameCompletionStatus.TranslateLabel(status)));
        _statusCombo.DisplayMemberPath = nameof(ComboItem.Label);
        _statusCombo.SelectedIndex = 0;
        _statusCombo.SelectionChanged += (_, _) => UpdatePreview();
        form.Children.Add(_statusCombo);

        // 2. Tags
        var tagsGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        tagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        tagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var addTagsPanel = new StackPanel();
        addTagsPanel.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldAddTags")));
        _addTagsBox = new TextBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        _addTagsBox.TextChanged += (_, _) => UpdatePreview();
        addTagsPanel.Children.Add(_addTagsBox);
        Grid.SetColumn(addTagsPanel, 0);
        tagsGrid.Children.Add(addTagsPanel);

        var remTagsPanel = new StackPanel();
        remTagsPanel.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldRemoveTags")));
        _removeTagsBox = new TextBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        _removeTagsBox.TextChanged += (_, _) => UpdatePreview();
        remTagsPanel.Children.Add(_removeTagsBox);
        Grid.SetColumn(remTagsPanel, 2);
        tagsGrid.Children.Add(remTagsPanel);
        form.Children.Add(tagsGrid);

        _replaceTagsCheck = new CheckBox
        {
            Content = LocalizationService.TranslateKey("BulkReplaceTagsCheckbox"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        _replaceTagsCheck.Checked += (_, _) => UpdatePreview();
        _replaceTagsCheck.Unchecked += (_, _) => UpdatePreview();
        form.Children.Add(_replaceTagsCheck);

        // 3. Collections
        var colsGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        colsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        colsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var addColsPanel = new StackPanel();
        addColsPanel.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldAddCollections")));
        _addCollectionsBox = new TextBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        _addCollectionsBox.TextChanged += (_, _) => UpdatePreview();
        addColsPanel.Children.Add(_addCollectionsBox);
        Grid.SetColumn(addColsPanel, 0);
        colsGrid.Children.Add(addColsPanel);

        var remColsPanel = new StackPanel();
        remColsPanel.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldRemoveCollections")));
        _removeCollectionsBox = new TextBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        _removeCollectionsBox.TextChanged += (_, _) => UpdatePreview();
        remColsPanel.Children.Add(_removeCollectionsBox);
        Grid.SetColumn(remColsPanel, 2);
        colsGrid.Children.Add(remColsPanel);
        form.Children.Add(colsGrid);

        if (existingCollections.Count > 0)
        {
            var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 12) };
            foreach (var col in existingCollections.Take(10))
            {
                var chip = new Button
                {
                    Content = "+ " + col,
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 6, 6),
                    FontSize = 11
                };
                chip.SetResourceReference(StyleProperty, "SecondaryButton");
                chip.Click += (_, _) => AppendCsvValue(_addCollectionsBox, col);
                chips.Children.Add(chip);
            }
            form.Children.Add(chips);
        }

        // 4. Favorite & Hidden
        var flagsGrid = new Grid { Margin = new Thickness(0, 4, 0, 12) };
        flagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        flagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        flagsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var favPanel = new StackPanel();
        favPanel.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldFavorite")));
        _favoriteCombo = new ComboBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), DisplayMemberPath = nameof(BoolChoice.Label) };
        _favoriteCombo.Items.Add(new BoolChoice(null, LocalizationService.TranslateKey("BulkKeepUnchanged")));
        _favoriteCombo.Items.Add(new BoolChoice(true, LocalizationService.TranslateKey("BulkOpSetFavorite")));
        _favoriteCombo.Items.Add(new BoolChoice(false, LocalizationService.TranslateKey("BulkOpUnsetFavorite")));
        _favoriteCombo.SelectedIndex = 0;
        _favoriteCombo.SelectionChanged += (_, _) => UpdatePreview();
        favPanel.Children.Add(_favoriteCombo);
        Grid.SetColumn(favPanel, 0);
        flagsGrid.Children.Add(favPanel);

        var hidPanel = new StackPanel();
        hidPanel.Children.Add(CreateFieldLabel(LocalizationService.TranslateKey("BulkFieldVisibility")));
        _hiddenCombo = new ComboBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), DisplayMemberPath = nameof(BoolChoice.Label) };
        _hiddenCombo.Items.Add(new BoolChoice(null, LocalizationService.TranslateKey("BulkKeepUnchanged")));
        _hiddenCombo.Items.Add(new BoolChoice(true, LocalizationService.TranslateKey("BulkOpSetHidden")));
        _hiddenCombo.Items.Add(new BoolChoice(false, LocalizationService.TranslateKey("BulkOpUnsetHidden")));
        _hiddenCombo.SelectedIndex = 0;
        _hiddenCombo.SelectionChanged += (_, _) => UpdatePreview();
        hidPanel.Children.Add(_hiddenCombo);
        Grid.SetColumn(hidPanel, 2);
        flagsGrid.Children.Add(hidPanel);
        form.Children.Add(flagsGrid);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = form
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        // Live preview card
        var previewBorder = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 6, 0, 16)
        };
        previewBorder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        previewBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _previewText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        previewBorder.Child = _previewText;
        Grid.SetRow(previewBorder, 2);
        root.Children.Add(previewBorder);

        // Footer buttons
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelBtn = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            MinWidth = 96,
            Height = 34,
            Margin = new Thickness(0, 0, 10, 0),
            IsCancel = true
        };
        cancelBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        cancelBtn.Click += (_, _) => { DialogResult = false; Close(); };

        _applyButton = new Button
        {
            Content = LocalizationService.TranslateKey("BulkEditorApplyButton"),
            MinWidth = 132,
            Height = 34,
            IsDefault = true
        };
        _applyButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _applyButton.Click += (_, _) =>
        {
            var cmd = BuildCommand();
            if (!cmd.HasAnyOperation) return;
            ResultCommand = cmd;
            DialogResult = true;
            Close();
        };

        footer.Children.Add(cancelBtn);
        footer.Children.Add(_applyButton);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
        };

        UpdatePreview();
    }

    private BulkEditCommand BuildCommand()
    {
        var status = (_statusCombo.SelectedItem as ComboItem)?.Value;
        var addTags = ParseCsv(_addTagsBox.Text);
        var remTags = ParseCsv(_removeTagsBox.Text);
        IReadOnlyList<string>? replaceTags = _replaceTagsCheck.IsChecked == true ? addTags : null;
        var effectiveAddTags = _replaceTagsCheck.IsChecked == true ? null : (addTags.Count > 0 ? addTags : null);
        var addCols = ParseCsv(_addCollectionsBox.Text);
        var remCols = ParseCsv(_removeCollectionsBox.Text);
        var fav = (_favoriteCombo.SelectedItem as BoolChoice)?.Value;
        var hid = (_hiddenCombo.SelectedItem as BoolChoice)?.Value;

        return new BulkEditCommand(
            _gameIds,
            SetCompletionStatus: status,
            AddTags: effectiveAddTags,
            RemoveTags: remTags.Count > 0 ? remTags : null,
            ReplaceTags: replaceTags,
            SetFavorite: fav,
            SetHidden: hid,
            AddToCollections: addCols.Count > 0 ? addCols : null,
            RemoveFromCollections: remCols.Count > 0 ? remCols : null);
    }

    private void UpdatePreview()
    {
        var cmd = BuildCommand();
        _previewText.Text = LibraryBulkEditService.BuildPreviewSummary(cmd);
        _applyButton.IsEnabled = cmd.HasAnyOperation;
    }

    private static TextBlock CreateFieldLabel(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return tb;
    }

    private static IReadOnlyList<string> ParseCsv(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    private static void AppendCsvValue(TextBox box, string value)
    {
        var items = ParseCsv(box.Text).ToList();
        if (!items.Contains(value, StringComparer.OrdinalIgnoreCase))
            items.Add(value);
        box.Text = string.Join(", ", items);
    }

    private sealed record ComboItem(string? Value, string Label);
    private sealed record BoolChoice(bool? Value, string Label);
}
