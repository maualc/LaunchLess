using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

internal sealed class CommandPaletteWindow : Window
{
    private readonly IReadOnlyList<Game> _games;
    private readonly IReadOnlyList<CommandPaletteAction> _actions;
    private readonly Action<Game, bool> _onGameSelected;
    private readonly TextBox _searchBox;
    private readonly ListBox _resultsList;
    private readonly TextBlock _emptyText;
    private readonly TextBlock _hintText;
    private bool _closing;

    public CommandPaletteWindow(
        IReadOnlyList<Game> games,
        IReadOnlyList<CommandPaletteAction> actions,
        Action<Game, bool> onGameSelected)
    {
        _games = games;
        _actions = actions;
        _onGameSelected = onGameSelected;

        Title = LocalizationService.TranslateKey("CommandPaletteTitle");
        Width = 640;
        Height = 470;
        MinWidth = 460;
        MinHeight = 320;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        UseLayoutRounding = true;

        var outer = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 12)
        };
        outer.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        outer.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top search bar
        var searchContainer = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        _searchBox = new TextBox
        {
            Height = 40,
            FontSize = 15,
            Padding = new Thickness(12, 8, 12, 8),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(_searchBox, LocalizationService.TranslateKey("CommandPalettePlaceholder"));
        _searchBox.TextChanged += (_, _) => RefreshResults();

        var placeholder = new TextBlock
        {
            Text = LocalizationService.TranslateKey("CommandPalettePlaceholder"),
            FontSize = 14,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 14, 0)
        };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _searchBox.TextChanged += (_, _) =>
            placeholder.Visibility = string.IsNullOrEmpty(_searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;

        searchContainer.Children.Add(_searchBox);
        searchContainer.Children.Add(placeholder);
        Grid.SetRow(searchContainer, 0);
        root.Children.Add(searchContainer);

        // Results area
        var resultsHost = new Grid();
        _resultsList = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_resultsList, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_resultsList, true);
        VirtualizingPanel.SetVirtualizationMode(_resultsList, VirtualizationMode.Recycling);
        AutomationProperties.SetName(_resultsList, LocalizationService.TranslateKey("CommandPaletteTitle"));
        _resultsList.ItemTemplate = BuildItemTemplate();
        _resultsList.ItemContainerStyle = BuildItemContainerStyle();
        _resultsList.MouseDoubleClick += (_, _) => ExecuteSelected(openDetailsOnly: false);

        _emptyText = new TextBlock
        {
            Text = LocalizationService.TranslateKey("CommandPaletteNoResults"),
            FontSize = 13.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _emptyText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        resultsHost.Children.Add(_resultsList);
        resultsHost.Children.Add(_emptyText);
        Grid.SetRow(resultsHost, 1);
        root.Children.Add(resultsHost);

        // Footer hint bar
        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(2, 9, 2, 0),
            Margin = new Thickness(0, 8, 0, 0)
        };
        footer.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _hintText = new TextBlock
        {
            Text = LocalizationService.TranslateKey("CommandPaletteFooterHint"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap
        };
        _hintText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Child = _hintText;
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        outer.Child = root;
        Content = outer;

        PreviewKeyDown += OnPalettePreviewKeyDown;
        Deactivated += (_, _) => SafeClose();
        Loaded += (_, _) =>
        {
            DialogWindowAppearance.Apply(this);
            RefreshResults();
            _searchBox.Focus();
            Keyboard.Focus(_searchBox);
        };
    }

    private void RefreshResults()
    {
        var matches = CommandPaletteService.Search(_searchBox.Text, _games, _actions);
        _resultsList.ItemsSource = matches;
        _emptyText.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (matches.Count > 0)
        {
            _resultsList.SelectedIndex = 0;
            _resultsList.ScrollIntoView(matches[0]);
        }
    }

    private void OnPalettePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SafeClose();
            return;
        }
        if (e.Key == Key.Down)
        {
            e.Handled = true;
            MoveSelection(1);
            return;
        }
        if (e.Key == Key.Up)
        {
            e.Handled = true;
            MoveSelection(-1);
            return;
        }
        if (e.Key == Key.PageDown)
        {
            e.Handled = true;
            MoveSelection(5);
            return;
        }
        if (e.Key == Key.PageUp)
        {
            e.Handled = true;
            MoveSelection(-5);
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var openDetailsOnly = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            ExecuteSelected(openDetailsOnly);
        }
    }

    private void MoveSelection(int delta)
    {
        var count = _resultsList.Items.Count;
        if (count == 0) return;
        var next = Math.Clamp(_resultsList.SelectedIndex + delta, 0, count - 1);
        _resultsList.SelectedIndex = next;
        _resultsList.ScrollIntoView(_resultsList.SelectedItem);
    }

    private void ExecuteSelected(bool openDetailsOnly)
    {
        if (_resultsList.SelectedItem is not CommandPaletteResult selected) return;
        SafeClose();
        if (selected.Kind == CommandPaletteEntryKind.Game && selected.Game is { } game)
            _onGameSelected(game, openDetailsOnly);
        else if (selected.Kind == CommandPaletteEntryKind.Action && selected.Action is { } action)
            action.Execute();
    }

    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); }
        catch (InvalidOperationException) { }
    }

    private static DataTemplate BuildItemTemplate()
    {
        var factory = new FrameworkElementFactory(typeof(Grid));
        factory.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 2, 4, 2));

        var colLeft = new FrameworkElementFactory(typeof(ColumnDefinition));
        colLeft.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        var colRight = new FrameworkElementFactory(typeof(ColumnDefinition));
        colRight.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        factory.AppendChild(colLeft);
        factory.AppendChild(colRight);

        var textStack = new FrameworkElementFactory(typeof(StackPanel));
        textStack.SetValue(Grid.ColumnProperty, 0);
        textStack.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(CommandPaletteResult.Title)));
        title.SetValue(TextBlock.FontSizeProperty, 13.5);
        title.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        title.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var sub = new FrameworkElementFactory(typeof(TextBlock));
        sub.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(CommandPaletteResult.Subtitle)));
        sub.SetValue(TextBlock.FontSizeProperty, 11.5);
        sub.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        sub.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 0));
        sub.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        textStack.AppendChild(title);
        textStack.AppendChild(sub);

        var badgeBorder = new FrameworkElementFactory(typeof(Border));
        badgeBorder.SetValue(Grid.ColumnProperty, 1);
        badgeBorder.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        badgeBorder.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 0, 0));
        badgeBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        badgeBorder.SetValue(Border.PaddingProperty, new Thickness(8, 3, 8, 3));
        badgeBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        badgeBorder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        badgeBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var badgeText = new FrameworkElementFactory(typeof(TextBlock));
        badgeText.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(CommandPaletteResult.Badge)));
        badgeText.SetValue(TextBlock.FontSizeProperty, 11.0);
        badgeText.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        badgeBorder.AppendChild(badgeText);

        factory.AppendChild(textStack);
        factory.AppendChild(badgeBorder);
        return new DataTemplate(typeof(CommandPaletteResult)) { VisualTree = factory };
    }

    private static Style BuildItemContainerStyle()
    {
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 1)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));

        var border = new FrameworkElementFactory(typeof(Border), "ItemSurface");
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("HoverBrush"), "ItemSurface"));
        template.Triggers.Add(hover);

        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("SelectedBrush"), "ItemSurface"));
        selected.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("AccentBrush"), "ItemSurface"));
        template.Triggers.Add(selected);

        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        return style;
    }
}
