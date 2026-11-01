using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private int LibraryColumns => Math.Clamp((int)((Width - 80) / 250), 2, 7);
    private int LibraryRows => Height >= 700 ? 2 : 1;
    private int LibraryPageSize => LibraryColumns * LibraryRows;
    private readonly Grid _navigationContent = new();
    private Grid _headerOverlayHost = null!;
    private FrameworkElement _leftNavigationShoulder = null!;
    private FrameworkElement _rightNavigationShoulder = null!;
    private FrameworkElement _navigationItems = null!;
    private Button _searchButton = null!;
    private readonly TextBox _inlineSearch = new() { FontSize = 24, MinHeight = 56, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Border _searchExpansion = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true };
    private bool _searchOpen;
    private bool _searchingOffers;
    private bool _keepAcceptedSearch;
    private bool _searchShift;

    private void ChangeLibraryPage(int delta)
    {
        _page = Math.Clamp(_page + delta, 0, Math.Max(0, (_games.Count - 1) / LibraryPageSize));
        _focusedGame = _games.ElementAtOrDefault(_page * LibraryPageSize)?.Id;
        Render();
    }

    private Button MoreActionsButton(Game game)
    {
        Button button = null!;
        button = Button("Más acciones", () => Context(game, button));
        var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 3; i++)
        {
            var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(3) };
            dot.SetResourceReference(Shape.FillProperty, "TextBrush"); dots.Children.Add(dot);
        }
        button.Content = dots; button.Width = 68; button.MinHeight = 64;
        button.Tag = "console-game-actions";
        return button;
    }

    private void ShowActionMenu(Panel content, FrameworkElement? anchor)
    {
        if (anchor is null || !anchor.IsDescendantOf(_root)) { ShowModal(content); return; }
        var origin = anchor.TransformToAncestor(_root).Transform(new Point(0, anchor.ActualHeight));
        var anchorTop = origin.Y - anchor.ActualHeight;
        Dismiss(); _returnFocus = anchor;
        var menuWidth = Math.Min(440, Math.Max(240, ActualWidth - 48));
        var availableBelow = ActualHeight - origin.Y - 32;
        var availableAbove = anchorTop - 32;
        var openAbove = availableBelow < 320 && availableAbove > availableBelow;
        var scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var menu = new Border { Tag = "console-actions", Width = menuWidth, MaxHeight = Math.Max(100, openAbove ? availableAbove : availableBelow), Padding = new Thickness(16), BorderThickness = new Thickness(1), Child = scroll,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        menu.SetResourceReference(Border.BackgroundProperty, "CanvasBrush"); menu.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleSurface(menu, UsesModernConsolePresentation);
        foreach (var button in content.Children.OfType<Button>())
        { button.FontSize = 19; button.Margin = new Thickness(0, 0, 0, 8); button.HorizontalContentAlignment = HorizontalAlignment.Left; }
        menu.Measure(new Size(menuWidth, menu.MaxHeight));
        var left = Math.Clamp(origin.X, 24, Math.Max(24, ActualWidth - menuWidth - 24));
        var top = openAbove ? anchorTop - menu.DesiredSize.Height - 8 : origin.Y + 8;
        menu.Margin = new Thickness(left, Math.Max(24, top), 0, 0);
        _modal = menu; _root.Children.Add(menu); _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(menu, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(menu, KeyboardNavigationMode.Cycle);
        FocusFirst(content);
        ScheduleAccessibilityAppearance();
    }

    private void InitializeInlineSearch()
    {
        AutomationProperties.SetName(_inlineSearch, LocalizationService.Translate("Buscar juego"));
        _searchExpansion.Child = _inlineSearch;
        _searchExpansion.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        _searchExpansion.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _searchExpansion.BorderThickness = new Thickness(2);
        PreviewTextInput += (_, e) =>
        {
            if (!_searchOpen || _inlineSearch.IsKeyboardFocusWithin || string.IsNullOrEmpty(e.Text)) return;
            InsertSearchText(e.Text); e.Handled = true;
        };
        _root.PreviewMouseDown += (_, e) =>
        {
            if (_modal?.Tag is not ("console-actions" or "console-keyboard") || _modal.IsMouseOver || _searchOpen && _searchExpansion.IsMouseOver) return;
            Dismiss(); e.Handled = true;
        };
    }

    private void OpenInlineSearch(bool offers = false)
    {
        if (_searchOpen) { _inlineSearch.Focus(); return; }
        Dismiss(); _returnFocus = offers ? System.Windows.Input.Keyboard.FocusedElement : _searchButton;
        _searchOpen = true; _searchingOffers = offers;
        _inlineSearch.BorderThickness = new Thickness(0);
        _inlineSearch.Text = offers ? _storeQuery.Search : _filter.Search; _inlineSearch.Select(_inlineSearch.Text.Length, 0);
        AutomationProperties.SetName(_inlineSearch, LocalizationService.Translate(offers ? "Buscar ofertas" : "Buscar juego"));
        var searchBounds = _searchButton.TransformToAncestor(_headerOverlayHost).TransformBounds(new Rect(_searchButton.RenderSize));
        var navigationBounds = _navigationItems.TransformToAncestor(_headerOverlayHost).TransformBounds(new Rect(_navigationItems.RenderSize));
        var leftShoulderBounds = _leftNavigationShoulder.TransformToAncestor(_headerOverlayHost).TransformBounds(new Rect(_leftNavigationShoulder.RenderSize));
        var rightShoulderBounds = _rightNavigationShoulder.TransformToAncestor(_headerOverlayHost).TransformBounds(new Rect(_rightNavigationShoulder.RenderSize));
        var left = Math.Min(leftShoulderBounds.Left, navigationBounds.Left);
        var searchButtonVisible = _searchButton.IsVisible && searchBounds.Width > 0;
        var right = searchButtonVisible && !offers ? searchBounds.Right : rightShoulderBounds.Right;
        var searchTop = searchButtonVisible && !offers ? searchBounds.Top : navigationBounds.Top;
        var searchBottom = searchButtonVisible && !offers ? searchBounds.Bottom : navigationBounds.Bottom;
        var top = Math.Min(Math.Min(searchTop, navigationBounds.Top), Math.Min(leftShoulderBounds.Top, rightShoulderBounds.Top));
        var bottom = Math.Max(Math.Max(searchBottom, navigationBounds.Bottom), Math.Max(leftShoulderBounds.Bottom, rightShoulderBounds.Bottom));
        var width = Math.Max(searchBounds.Width, right - left);
        var headerWidth = _headerOverlayHost.ActualWidth;

        _navigationItems.Visibility = Visibility.Hidden;
        _leftNavigationShoulder.Visibility = Visibility.Hidden;
        _rightNavigationShoulder.Visibility = Visibility.Hidden;
        _searchButton.Visibility = Visibility.Hidden;
        _searchExpansion.Visibility = Visibility.Visible;
        _searchExpansion.Margin = new Thickness(0, top, Math.Max(0, headerWidth - right), 0);
        _searchExpansion.Height = Math.Max(56, bottom - top);
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(_inlineSearch, UsesModernConsolePresentation);
        var openingWidth = Math.Min(searchButtonVisible && !offers ? searchBounds.Width : rightShoulderBounds.Width, width);
        _searchExpansion.Width = width;
        if (MotionEnabled) _searchExpansion.BeginAnimation(WidthProperty, new DoubleAnimation(openingWidth, width, TimeSpan.FromMilliseconds(220))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");

        _searchShift = false;
        var panel = new Grid();
        RenderSearchKeyboard(panel);
        var keyboard = new Border { Tag = "console-keyboard", Child = panel, Padding = new Thickness(20), BorderThickness = new Thickness(1), Width = Math.Min(900, Math.Max(320, ActualWidth - 80)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 58) };
        keyboard.SetResourceReference(Border.BackgroundProperty, "CanvasBrush"); keyboard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleSurface(keyboard, UsesModernConsolePresentation);
        _modal = keyboard; _root.Children.Add(keyboard);
        KeyboardNavigation.SetTabNavigation(keyboard, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(keyboard, KeyboardNavigationMode.Contained);
        FocusFirst(panel);
        ScheduleAccessibilityAppearance();
    }

    private void RenderSearchKeyboard(Grid panel)
    {
        panel.Children.Clear(); panel.ColumnDefinitions.Clear(); panel.RowDefinitions.Clear();
        for (var i = 0; i < 15; i++) panel.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < 6; i++) panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        void Key(string label, Action action, int row, int column, int span = 1, int rows = 1, bool icon = false)
        {
            var button = Button(label, action);
            button.MinHeight = 42; button.FontSize = 20; button.Padding = new Thickness(4); button.Margin = new Thickness(2);
            if (icon) button.Content = LauncherLess.Desktop.Presentation.ControllerIcons.Create(label, 23);
            Grid.SetRow(button, row); Grid.SetColumn(button, column); Grid.SetColumnSpan(button, span); Grid.SetRowSpan(button, rows);
            panel.Children.Add(button);
        }
        void Characters(string characters, int row, int column)
        {
            foreach (var character in characters)
            {
                var text = character.ToString(); Key(text, () => InsertSearchText(text), row, column++);
            }
        }
        void Shift() { _searchShift = !_searchShift; RenderSearchKeyboard(panel); FocusFirst(panel); }
        var spanishKeyboard = LocalizationService.CurrentCode == "es-ES";
        Characters(spanishKeyboard ? "º1234567890" : "~1234567890", 0, 0);
        Key("Borrar", DeleteSearchCharacter, 0, 11, 4, icon: true);
        Key("Tabulación", () => _inlineSearch.Focus(), 1, 0, 2, icon: true);
        Characters(_searchShift ? "QWERTYUIOP" : "qwertyuiop", 1, 2);
        Key("Aceptar", AcceptInlineSearch, 1, 12, 3, 2, icon: true);
        Key("Mayús", Shift, 2, 0, 2, icon: true);
        Characters(spanishKeyboard ? (_searchShift ? "ASDFGHJKLÑ" : "asdfghjklñ") : (_searchShift ? "ASDFGHJKL" : "asdfghjkl"), 2, 2);
        Key("Mayús", Shift, 3, 0, 2, icon: true);
        Characters(_searchShift ? "<ZXCVBNM,.-" : "<zxcvbnm,.-", 3, 2);
        Key("Mayús", Shift, 3, 13, 2, icon: true);
        Characters(spanishKeyboard ? (_searchShift ? "ÁÉÍÓÚ@_/:?!&=+" : "áéíóú@_/:?!&=+") : "@_/:?!&=+", 4, 1);
        Key("Limpiar", () => _inlineSearch.Clear(), 5, 0, 2, icon: true);
        Key("Espacio", () => InsertSearchText(" "), 5, 2, 11, icon: true);
        Key("Volver", Dismiss, 5, 13, 2, icon: true);
    }

    private void InsertSearchText(string text)
    {
        var start = _inlineSearch.SelectionStart;
        _inlineSearch.SelectedText = text; _inlineSearch.Select(start + text.Length, 0);
    }

    private void DeleteSearchCharacter()
    {
        if (_inlineSearch.SelectionLength > 0) _inlineSearch.SelectedText = "";
        else if (_inlineSearch.SelectionStart > 0)
        { var start = _inlineSearch.SelectionStart - 1; _inlineSearch.Text = _inlineSearch.Text.Remove(start, 1); _inlineSearch.Select(start, 0); }
    }

    private void AcceptInlineSearch()
    {
        var query = _inlineSearch.Text.Trim(); Dismiss();
        if (_searchingOffers)
        { _storeQuery = _storeQuery with { Search = query }; _storePage = 0; RenderControllerStore(); return; }
        _filter = _filter with { Search = query }; _keepAcceptedSearch = true; Go("Biblioteca");
    }

    private void CloseInlineSearch()
    {
        if (!_searchOpen) return;
        _inlineSearch.Clear();
        if (_searchingOffers) _storeQuery = _storeQuery with { Search = "" };
        else _filter = _filter with { Search = "" };
        var generation = _generation;
        var offers = _searchingOffers;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            if (_closed || _searchOpen || _modal is not null || generation != _generation) return;
            if (offers && string.IsNullOrEmpty(_storeQuery.Search)) RenderControllerStore();
            else if (!offers && string.IsNullOrEmpty(_filter.Search)) await Safe(ReloadAsync);
        }));
        _searchOpen = false; _searchExpansion.BeginAnimation(WidthProperty, null);
        _searchExpansion.Visibility = Visibility.Collapsed;
        _navigationItems.Visibility = Visibility.Visible;
        _leftNavigationShoulder.Visibility = Visibility.Visible;
        _rightNavigationShoulder.Visibility = Visibility.Visible;
        _searchButton.Visibility = Visibility.Visible;
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
    }

    private bool HandleInlineSearchKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Dismiss(); e.Handled = true; return true; }
        if (e.Key == Key.Back && !_inlineSearch.IsKeyboardFocusWithin) { DeleteSearchCharacter(); e.Handled = true; return true; }
        if (e.Key == Key.Enter && _inlineSearch.IsKeyboardFocusWithin) { AcceptInlineSearch(); e.Handled = true; return true; }
        if (e.Key == Key.Down && _inlineSearch.IsKeyboardFocusWithin && _modal is not null)
        { FocusFirst(_modal); e.Handled = true; return true; }
        return false;
    }

    private bool HandleInlineSearchAction(ControllerAction action)
    {
        if (action == ControllerAction.Back) { Dismiss(); return true; }
        if (action == ControllerAction.Menu) { AcceptInlineSearch(); return true; }
        if (action == ControllerAction.Context) { DeleteSearchCharacter(); return true; }
        if (action == ControllerAction.Search) { _inlineSearch.Focus(); return true; }
        if (action is ControllerAction.Next or ControllerAction.Previous) return true;
        if (_inlineSearch.IsKeyboardFocusWithin)
        {
            if (action is ControllerAction.Down or ControllerAction.Confirm && _modal is not null) FocusFirst(_modal);
            else if (action is ControllerAction.Left or ControllerAction.Right)
                _inlineSearch.Select(Math.Clamp(_inlineSearch.SelectionStart + (action == ControllerAction.Right ? 1 : -1), 0, _inlineSearch.Text.Length), 0);
            return true;
        }
        if (action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
        {
            var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
            var focused = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
            var next = focused?.PredictFocus(direction) as FrameworkElement;
            if (next is not null && _modal is not null && IsInside(next, _modal)) next.Focus();
            else if (action == ControllerAction.Up) _inlineSearch.Focus();
            return true;
        }
        return false;
    }
}
