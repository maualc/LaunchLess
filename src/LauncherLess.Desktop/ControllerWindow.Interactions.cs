using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Presentation;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private int LibraryColumns => Math.Clamp((int)((Width - 80) / 250) + (_consoleGridSize switch { "more" => 1, "large" => -1, _ => 0 }), 3, 10);
    private double LibraryTextScale => _accessibilitySettings.TextScale / 100d;
    private double LibraryViewportHeight
    {
        get
        {
            var height = _bodyScroll.ViewportHeight;
            if (!double.IsFinite(height) || height <= 0) height = _bodyScroll.ActualHeight;
            if (!double.IsFinite(height) || height <= 0) height = Height - 300;
            // The scroll content reserves clearance for the exterior focus outline.
            return Math.Max(1, height - FocusOutlineClearance * 2);
        }
    }
    private double LibraryHeadingHeight => 36 * 1.25 * LibraryTextScale + 23
        + (_filter.Id != "current" ? 20 * 1.25 * LibraryTextScale + 23 : 0);
    private double LibraryCardAreaHeight => Math.Max(0, LibraryViewportHeight - LibraryHeadingHeight - 20);
    private double MinimumLibraryCardHeight => 48 + 54 * LibraryTextScale + 32;
    private int LibraryRows => LibraryCardAreaHeight >= MinimumLibraryCardHeight * 2 ? 2 : 1;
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

    private void BodyScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_screen != "Biblioteca" || _closed || _modal is not null || _libraryViewportRefreshPending) return;
        _libraryViewportRefreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _libraryViewportRefreshPending = false;
            if (!_closed && _modal is null && _screen == "Biblioteca") Render();
        }));
    }

    private int _libraryPagingFocus;

    private void ChangeLibraryPage(int delta)
    {
        _libraryPagingFocus = delta;
        _page = Math.Clamp(_page + delta, 0, Math.Max(0, (_games.Count - 1) / LibraryPageSize));
        _focusedGame = _games.ElementAtOrDefault(_page * LibraryPageSize)?.Id;
        Render();
    }

    private Button MoreActionsButton(Game game)
    {
        Button button = null!;
        button = Button("Más acciones", () => OpenGameDetails(game));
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
        ApplyConsoleOverlayStyles(content);
        var menuWidth = Math.Min(440, Math.Max(240, ActualWidth - 48));
        var availableBelow = ActualHeight - origin.Y - 32;
        var availableAbove = anchorTop - 32;
        var openAbove = availableBelow < 320 && availableAbove > availableBelow;
        var scroll = new ScrollViewer { Content = FocusOutlineViewport(content), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var menu = new Border { Tag = "console-actions", Width = menuWidth, MaxHeight = Math.Max(100, openAbove ? availableAbove : availableBelow), Padding = new Thickness(16), BorderThickness = new Thickness(1), Child = scroll,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        menu.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        menu.BorderThickness = new Thickness(1);
        foreach (var button in content.Children.OfType<Button>())
        { button.FontSize = 21; button.Margin = new Thickness(0, 0, 0, 6); button.HorizontalContentAlignment = HorizontalAlignment.Left; }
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
            if (string.IsNullOrEmpty(e.Text)) return;
            if (_modal is ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag })
            {
                var printable = string.Concat(e.Text.Where(ch => !char.IsControl(ch)));
                if (printable.Length > 0 && _newsAddress.Length + printable.Length <= 2048)
                {
                    _newsAddress += printable;
                    if (_newsAddressBox is not null) _newsAddressBox.Text = _newsAddress;
                }
                e.Handled = true;
                return;
            }
            if (!_searchOpen || _inlineSearch.IsKeyboardFocusWithin) return;
            InsertSearchText(e.Text); e.Handled = true;
        };
        _root.PreviewMouseDown += (_, e) =>
        {
            if (_modal?.Tag is not ("console-actions" or "console-keyboard" or "console-quick-menu" or "console-selector" or NewsFeedKeyboardTag) || _modal.IsMouseOver || _searchOpen && _searchExpansion.IsMouseOver) return;
            Dismiss(); e.Handled = true;
        };
    }

    private void OpenInlineSearch(bool offers = false)
    {
        if (_searchOpen) { _inlineSearch.Focus(); return; }
        DismissAllModals(); _returnFocus = offers ? System.Windows.Input.Keyboard.FocusedElement : _searchButton;
        _searchOpen = true; _searchingOffers = offers;
        _contentHost.IsEnabled = false;
        _storeInlineSearchOriginalQuery = offers ? _storeQuery : null;
        _inlineSearch.BorderThickness = new Thickness(0);
        _inlineSearch.Text = _achievementPage ? _vm.SelectedAchievementSearchText : _downloadSelectorOpen ? _downloadSearch : offers ? _storeQuery.Search : _filter.Search; _inlineSearch.Select(_inlineSearch.Text.Length, 0);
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
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleTextBox(_inlineSearch, modern: true);
        var openingWidth = Math.Min(searchButtonVisible && !offers ? searchBounds.Width : rightShoulderBounds.Width, width);
        _searchExpansion.Width = width;
        if (MotionEnabled) _searchExpansion.BeginAnimation(WidthProperty, new DoubleAnimation(openingWidth, width, TimeSpan.FromMilliseconds(220))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");

        var keyboard = new ConsoleVirtualKeyboard
        {
            Width = Math.Min(900, Math.Max(320, ActualWidth - 80)),
            Margin = new Thickness(0, 0, 0, 58)
        };
        keyboard.Open(offers ? "Search Offers" : "Search game", "Search", PlayStationControllerLabels);
        keyboard.TextEntered += InsertSearchText;
        keyboard.BackspaceRequested += DeleteSearchCharacter;
        keyboard.CursorLeftRequested += () => MoveSearchCaret(-1);
        keyboard.CursorRightRequested += () => MoveSearchCaret(1);
        keyboard.ClearRequested += _inlineSearch.Clear;
        keyboard.SubmitRequested += AcceptInlineSearch;
        keyboard.DismissRequested += Dismiss;
        keyboard.LayoutChanged += ScheduleAccessibilityAppearance;
        keyboard.ShowBadges = _inputMode.Mode == ConsoleInputMode.Gamepad;
        _modal = keyboard; _root.Children.Add(keyboard);
        KeyboardNavigation.SetTabNavigation(keyboard, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(keyboard, KeyboardNavigationMode.Contained);
        UpdateSearchKeyboardVisibility();
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        ScheduleAccessibilityAppearance();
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

    private void MoveSearchCaret(int delta)
    {
        var caret = Math.Clamp(_inlineSearch.SelectionStart + delta, 0, _inlineSearch.Text.Length);
        _inlineSearch.Select(caret, 0);
    }

    private void AcceptInlineSearch()
    {
        var query = _inlineSearch.Text.Trim();
        if (_achievementPage) { Dismiss(); _vm.SelectedAchievementSearchText = query; Render(); return; }
        if (_downloadSelectorOpen) { Dismiss(); _downloadSearch = query; _downloadPage = 0; Render(); return; }
        var searchingOffers = _searchingOffers;
        var offerBaseline = searchingOffers ? _storeInlineSearchOriginalQuery ?? _storeQuery : null;
        var offerBaselineWasListing = _storeShowFullListing;
        var offerBaselineFocusKey = _storeReturnFocusKey;
        var offerBaselineShelfKey = _storeReturnShelfKey;
        var offerBaselineOffset = _storeScroller.VerticalOffset;
        Dismiss();
        if (searchingOffers)
        {
            if (!string.IsNullOrWhiteSpace(query) && offerBaseline is not null)
            {
                _storeSearchReturnQuery = offerBaseline;
                _storeSearchReturnShowFullListing = offerBaselineWasListing;
                _storeSearchReturnFocusKey = offerBaselineFocusKey;
                _storeSearchReturnShelfKey = offerBaselineShelfKey;
                _storeSearchReturnOffset = offerBaselineOffset;
                var category = !offerBaselineWasListing && offerBaseline.Category == ControllerStoreCategory.Featured
                    ? ControllerStoreCategory.All : offerBaseline.Category;
                _storeQuery = offerBaseline with { Category = category, Search = query };
                _storeShowFullListing = true;
            }
            else
            {
                _storeQuery = (offerBaseline ?? _storeQuery) with { Search = query };
                _storeShowFullListing = offerBaselineWasListing;
                ClearControllerStoreSearchReturnState();
            }
            _storePreviewItem = _storeSnapshot is null ? null
                : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
            _storeReturnFocusKey = _storePreviewItem?.OfferKey ?? "store:store:all";
            _storeReturnShelfKey = null;
            RenderControllerStore(); return;
        }
        _filter = _filter with { Search = query }; _keepAcceptedSearch = true; Go("Biblioteca");
    }

    private void CloseInlineSearch()
    {
        if (!_searchOpen) return;
        _contentHost.IsEnabled = true;
        _inlineSearch.Clear();
        if (_downloadSelectorOpen || _achievementPage)
        {
            _searchOpen = false; _searchExpansion.BeginAnimation(WidthProperty, null);
            _searchExpansion.Visibility = Visibility.Collapsed;
            _navigationItems.Visibility = Visibility.Visible; _leftNavigationShoulder.Visibility = Visibility.Visible;
            _rightNavigationShoulder.Visibility = Visibility.Visible; _searchButton.Visibility = Visibility.Visible;
            UpdateControllerHints(browser: false);
            return;
        }
        if (_searchingOffers)
        {
            if (_storeInlineSearchOriginalQuery is { } originalQuery) _storeQuery = originalQuery;
            _storeInlineSearchOriginalQuery = null;
        }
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
        if (e.Key == Key.Enter && (_inlineSearch.IsKeyboardFocusWithin || _modal is null || !_modal.IsKeyboardFocusWithin))
        { AcceptInlineSearch(); e.Handled = true; return true; }
        if (e.Key == Key.Down && _inlineSearch.IsKeyboardFocusWithin && _modal is not null)
        { FocusFirst(_modal); e.Handled = true; return true; }
        if (!_inlineSearch.IsKeyboardFocusWithin && (_modal is null || !_modal.IsKeyboardFocusWithin)
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            var action = e.Key switch
            {
                Key.Up => ControllerAction.Up,
                Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left,
                _ => ControllerAction.Right
            };
            if (HandleInlineSearchAction(action)) { e.Handled = true; return true; }
        }
        return false;
    }

    private bool HandleInlineSearchAction(ControllerAction action)
    {
        return _modal is ConsoleVirtualKeyboard keyboard
            && keyboard.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search));
    }
}
