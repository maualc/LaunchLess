using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Presentation;

namespace LaunchLess.Desktop;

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
    private ConsoleSearchOverlay? _searchOverlay;
    private IReadOnlyList<Game>? _searchGames;
    private List<string> _recentSearches = [];
    private const string RecentSearchesPreference = "controller.navigation.recentSearches";
    // (the column beside the search shows them all at once: two rows of five covers, a row of three offers, a row of four settings)
    private const int RecentSearchesKept = 8, SearchGamesShown = 10, SearchOffersShown = 3, SearchSettingsShown = 4;
    private const double SearchCoverWidth = (ConsoleSearchOverlay.BandInnerWidth - 4 * 12) / 5, SearchCoverHeight = SearchCoverWidth * 4 / 3;
    private const double SearchOfferCardWidth = (ConsoleSearchOverlay.BandInnerWidth - 2 * 12) / 3;
    private const double SearchSettingWidth = (ConsoleSearchOverlay.BandInnerWidth - 3 * 12) / 4, SearchSettingHeight = 88;
    private List<SettingsSearchEntry>? _settingsSearchIndex;
    private string? _searchPromptSignature;
    private int _searchGeneration;
    private bool _searchOpen;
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
        PreviewTextInput += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Text)) return;
            if (_modal is ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag } newsKeyboard)
            {
                newsKeyboard.UsePhysicalTyping();
                TypeNewsAddress(e.Text);
                e.Handled = true;
                return;
            }
            if (_modal is ConsoleVirtualKeyboard { Tag: FriendNicknameKeyboardTag } nicknameKeyboard)
            {
                nicknameKeyboard.UsePhysicalTyping();
                TypeFriendNickname(e.Text);
                e.Handled = true;
                return;
            }
            if (!_searchOpen || _searchOverlay is not { } overlay) return;
            overlay.TypeFromKeyboard(e.Text); e.Handled = true;
        };
        _root.PreviewMouseDown += (_, e) =>
        {
            if (_modal?.Tag is not ("console-actions" or "console-keyboard" or "console-quick-menu" or "console-selector" or NewsFeedKeyboardTag or FriendNicknameKeyboardTag) || _modal.IsMouseOver) return;
            Dismiss(); e.Handled = true;
        };
    }

    // The search of the screen in use: the offers in Offers, the settings in Settings, the achievements or the games to
    // download where those lists are open, and the games of the library everywhere else.
    private void OpenInlineSearch(bool offers = false)
    {
        if (_searchOpen) return;
        if (_achievementPage)
        {
            OpenConsoleSearch(FilterSearchOptions("ConsoleSearchAchievementsTitle", "ConsoleSearchAchievementsPlaceholder",
                _vm.SelectedAchievementSearchText ?? "", query => { _vm.SelectedAchievementSearchText = query; Render(); }));
            return;
        }
        if (_downloadSelectorOpen)
        {
            OpenConsoleSearch(FilterSearchOptions("ConsoleSearchDownloadsTitle", "ConsoleSearchGamesPlaceholder",
                _downloadSearch, query => { _downloadSearch = query; _downloadPage = 0; Render(); }));
            return;
        }
        if (offers || _screen == "Ofertas") { OpenOfferSearch(); return; }
        if (_screen == "Ajustes") { OpenSettingsSearch(); return; }
        OpenGameSearch();
    }

    private ConsoleSearchOptions FilterSearchOptions(string title, string placeholder, string current, Action<string> apply) => new()
    {
        Title = LocalizationService.TranslateKey(title),
        Placeholder = LocalizationService.TranslateKey(placeholder),
        EmptyNote = LocalizationService.TranslateKey("ConsoleSearchFilterNote"),
        DoneLabel = LocalizationService.TranslateKey("ConsoleSearchKeyFilter"),
        InitialText = current,
        Submit = query => { Dismiss(); apply(query); }
    };

    private void OpenConsoleSearch(ConsoleSearchOptions options)
    {
        DismissAllModals();
        _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        var overlay = new ConsoleSearchOverlay(options, CaptureSearchBackdrop(), CurrentConsoleFocusBrush, MotionEnabled);
        overlay.SoundRequested += PlayConsoleSound;
        overlay.CloseRequested += Dismiss;
        overlay.PromptsChanged += RefreshSearchOverlayInput;
        _searchOverlay = overlay; _searchOpen = true; _searchPromptSignature = null;
        _modal = overlay; _root.Children.Add(overlay); _shell.IsEnabled = false;
        RefreshSearchOverlayInput();
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        PlayConsoleSound(Services.Media.UiSound.OpenPanel);
        overlay.Focus();
    }

    // What the screen showed, small (it is blurred anyway), to lie behind the search.
    private ImageSource? CaptureSearchBackdrop()
    {
        if (_root.ActualWidth < 1 || _root.ActualHeight < 1) return null;
        const double scale = .5;
        var size = new Size(_root.ActualWidth, _root.ActualHeight);
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var frame = new DrawingVisual();
        using (var drawing = frame.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.Black, null, new Rect(size));
            drawing.DrawRectangle(new VisualBrush(_root) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size), ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(size) },
                null, new Rect(size));
        }
        bitmap.Render(frame);
        bitmap.Freeze();
        return bitmap;
    }

    // The hints of the search and the buttons on its keys, named for the device in use.
    private void RefreshSearchOverlayInput()
    {
        if (!_searchOpen || _searchOverlay is not { } overlay) return;
        var mode = _inputMode.Mode;
        var family = ControllerFamilyInUse;
        var forget = overlay.CanForget;
        var signature = $"{mode}|{family}|{LocalizationService.CurrentCode}|{forget}";
        if (signature == _searchPromptSignature) return;
        _searchPromptSignature = signature;
        var gamepad = mode == ConsoleInputMode.Gamepad;
        var left = new List<ConsoleHint> { new(ConsoleControl.Back, LocalizationService.TranslateKey("ConsoleSearchHintClose")) };
        var right = new List<ConsoleHint>();
        if (gamepad)
        {
            left.Add(new(ConsoleControl.Context, LocalizationService.TranslateKey("ConsoleSearchKeyErase")));
            right.Add(new(ConsoleControl.Search, LocalizationService.TranslateKey(forget ? "ConsoleSearchForget" : "ConsoleSearchKeySpace")));
            right.Add(new(ConsoleControl.Menu, LocalizationService.TranslateKey(_achievementPage || _downloadSelectorOpen || _screen == FriendsScreen ? "ConsoleSearchKeyFilter" : "ConsoleSearchHintOpenFirst")));
        }
        right.Add(new(ConsoleControl.Confirm, LocalizationService.TranslateKey("ConsoleSearchHintSelect")));
        var rightElements = right.Select(CreateHintElement).OfType<FrameworkElement>().ToList();
        if (forget && !gamepad) rightElements.Insert(0, CreateSearchForgetHint(overlay));
        overlay.SetPrompts(
            left.Select(CreateHintElement).OfType<FrameworkElement>(),
            rightElements,
            control => gamepad ? ConsoleButtonGlyphs.Create(control, mode, family, 20) : null);
        overlay.SetFocusBrush(CurrentConsoleFocusBrush);
    }

    // Delete on a keyboard (no button of the console's own stands for it): a keycap that also forgets the search when clicked.
    private static FrameworkElement CreateSearchForgetHint(ConsoleSearchOverlay overlay)
    {
        var label = LocalizationService.TranslateKey("ConsoleSearchForget");
        var group = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 5),
            Background = Brushes.Transparent, Cursor = Cursors.Hand
        };
        var key = ConsoleButtonGlyphs.Keycap(LocalizationService.TranslateKey("ConsoleKeyDelete"));
        key.VerticalAlignment = VerticalAlignment.Center;
        group.Children.Add(key);
        var forgetText = new TextBlock { Text = label, FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
        forgetText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        group.Children.Add(forgetText);
        AutomationProperties.SetName(group, label);
        group.MouseLeftButtonUp += (_, e) => { e.Handled = true; overlay.ForgetFocused(); };
        return group;
    }

    private void CloseInlineSearch()
    {
        if (!_searchOpen) return;
        _searchOpen = false;
        _searchGeneration++;
        _searchGames = null;
        _settingsSearchIndex = null;
        var overlay = _searchOverlay;
        _searchOverlay = null;
        if (overlay is null) return;
        overlay.Close(() => _root.Children.Remove(overlay));
        if (!ReferenceEquals(_modal, overlay)) return;
        _modal = null;
        if (_modalStack.Count == 0) _shell.IsEnabled = true;
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        var target = _returnFocus as FrameworkElement;
        _returnFocus = null;
        if (target is { IsVisible: true, IsEnabled: true } && target.IsDescendantOf(_root) && target.Focus()) return;
        RestoreScreenFocusFallback();
    }

    private bool HandleInlineSearchKey(KeyEventArgs e) => _searchOverlay?.HandleKey(e) == true;

    private bool HandleInlineSearchAction(ControllerAction action) => _searchOverlay?.HandleAction(action) == true;

    // ---- the games ----

    private void OpenGameSearch()
    {
        if (_settingsSearchIndex is null)
        {
            try { _settingsSearchIndex = BuildSettingsSearchIndex(); }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException or KeyNotFoundException) { _settingsSearchIndex = []; }
        }
        OpenConsoleSearch(new ConsoleSearchOptions
        {
            Title = LocalizationService.TranslateKey("ConsoleSearchAllTitle"),
            Placeholder = LocalizationService.TranslateKey("ConsoleSearchAllPlaceholder"),
            EmptyNote = LocalizationService.TranslateKey("ConsoleSearchGamesEmpty"),
            NoneNote = LocalizationService.TranslateKey("ConsoleSearchAllNone"),
            DoneLabel = LocalizationService.TranslateKey("ConsoleSearchKeyOpen"),
            FindBands = FindSearchBands,
            Suggest = SuggestSearches,
            Remember = RememberSearch,
            Forget = ForgetSearch
        });
        // (the screen's own games answer until the whole library is read; the offers join when ready)
        var generation = _searchGeneration;
        bool Current() => !_closed && _searchOpen && generation == _searchGeneration;
        var hadOffers = _vm.ControllerOfferListings.Count > 0;
        var initialGameIds = SearchableGames().Select(game => game.Id).ToArray();
        var initialRecent = _recentSearches.ToArray();
        _ = Safe(async () =>
        {
            var recentTask = _store.GetPreferenceAsync(RecentSearchesPreference);
            var gamesTask = _library.LoadForConsoleAsync(_partial, new ControllerFilter("search", ""), _libraryCompatibleOnly);
            var offersTask = hadOffers ? Task.CompletedTask : EnsureSearchOffersSafeAsync();
            await Task.WhenAll(recentTask, gamesTask, offersTask);
            if (!Current()) return;

            var parsedRecent = ParseRecentSearches(recentTask.Result);
            var recentChanged = !parsedRecent.SequenceEqual(initialRecent, StringComparer.OrdinalIgnoreCase);
            _recentSearches = parsedRecent;

            var loadedGames = gamesTask.Result;
            var gamesChanged = !loadedGames.Select(game => game.Id).SequenceEqual(initialGameIds);
            _searchGames = loadedGames;

            var offersChanged = !hadOffers && _vm.ControllerOfferListings.Count > 0;
            if (recentChanged || gamesChanged || offersChanged)
                _searchOverlay?.Refresh();
        });

        async Task EnsureSearchOffersSafeAsync()
        {
            try { await _vm.EnsureControllerOfferCatalogAsync(); }
            catch (Exception error) when (error is InvalidOperationException or IOException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException) { }
        }
    }

    // The column of the search of Inicio and Biblioteca: the games, the offers and the settings that match, each in its band.
    // Before typing: the games played last, the offers of the moment and the pages of the settings.
    private IReadOnlyList<ConsoleSearchBand> FindSearchBands(string query)
    {
        var typed = query.Length > 0;
        var games = typed
            ? MatchingSearchGames(query).Take(SearchGamesShown)
            : SearchableGames().Where(game => game.LastPlayedAtUtc is not null).OrderByDescending(game => game.LastPlayedAtUtc).Take(SearchGamesShown);
        var offers = (typed ? MatchingSearchOffers(query) : _vm.ControllerOfferListings).Take(SearchOffersShown);
        var settings = typed
            ? MatchingSearchSettings(query).Take(SearchSettingsShown)
            : (_settingsSearchIndex ?? []).Where(entry => entry.Id == "category-" + entry.Category).Take(SearchSettingsShown);
        return
        [
            new(LocalizationService.Translate(typed ? "Juegos" : "Jugados recientemente"),
                games.Select(game => new ConsoleSearchHit(game.Title, SearchCoverWidth, SearchCoverHeight, () => SearchGameCover(game), () => OpenSearchedGame(game))).ToArray()),
            new(LocalizationService.Translate("Ofertas"),
                offers.Select(listing => new ConsoleSearchHit(listing.Offer.Title, SearchOfferCardWidth, SearchOfferCardWidth / 1.78,
                    () => SimilarOfferArt(listing, SearchOfferCardWidth), () => OpenSimilarOffer(listing.Offer))).ToArray()),
            new(LocalizationService.Translate("Ajustes"),
                settings.Select(entry => new ConsoleSearchHit(entry.Name, SearchSettingWidth, SearchSettingHeight, () => SearchSettingCard(entry, compact: true), () => OpenSearchedSettingAnywhere(entry))).ToArray())
        ];
    }

    // Under the field: the recent searches (or some to try) before typing, and the names the typed text may be completing after.
    private ConsoleSearchSuggestions SuggestSearches(string query)
    {
        if (query.Length == 0)
        {
            if (_recentSearches.Count > 0)
                return new(LocalizationService.TranslateKey("ConsoleSearchRecentTitle"), "Recientes", _recentSearches.ToArray(), Removable: true);
            var tries = _vm.ControllerOfferListings.Select(listing => listing.Offer.Title)
                .Concat(SearchableGames().OrderByDescending(game => game.LastPlayedAtUtc).Select(game => game.Title));
            return new(LocalizationService.TranslateKey("ConsoleSearchSuggestedTitle"), "Buscar", tries.Take(8).ToArray());
        }
        var names = MatchingSearchGames(query).Select(game => game.Title)
            .Concat(MatchingSearchOffers(query).Select(listing => listing.Offer.Title))
            .Where(name => !string.Equals(name.Trim(), query, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(name => name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
            .Take(8)
            .ToArray();
        return new(LocalizationService.TranslateKey("ConsoleSearchSuggestionsTitle"), "Buscar", names);
    }

    private static List<string> ParseRecentSearches(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        try { return (System.Text.Json.JsonSerializer.Deserialize<List<string>>(value) ?? []).Where(text => !string.IsNullOrWhiteSpace(text)).Take(RecentSearchesKept).ToList(); }
        catch (System.Text.Json.JsonException) { return []; }
    }

    private void RememberSearch(string query)
    {
        _recentSearches.RemoveAll(text => string.Equals(text, query, StringComparison.CurrentCultureIgnoreCase));
        _recentSearches.Insert(0, query);
        if (_recentSearches.Count > RecentSearchesKept) _recentSearches.RemoveRange(RecentSearchesKept, _recentSearches.Count - RecentSearchesKept);
        var value = System.Text.Json.JsonSerializer.Serialize(_recentSearches);
        _ = Safe(() => _store.SetPreferenceAsync(RecentSearchesPreference, value));
    }

    private void ForgetSearch(string query)
    {
        if (_recentSearches.RemoveAll(text => string.Equals(text, query, StringComparison.CurrentCultureIgnoreCase)) == 0) return;
        var value = System.Text.Json.JsonSerializer.Serialize(_recentSearches);
        _ = Safe(() => _store.SetPreferenceAsync(RecentSearchesPreference, value));
    }

    private IEnumerable<Game> SearchableGames() =>
        ((IEnumerable<Game>?)_searchGames ?? _games).Where(game => !game.IsHidden && !string.IsNullOrWhiteSpace(game.Title));

    private IEnumerable<Game> MatchingSearchGames(string query)
    {
        var key = SearchKey(query);
        return SearchableGames()
            .Where(game => game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || key.Length > 0 && SearchKey(game.Title).Contains(key, StringComparison.Ordinal))
            .OrderBy(game => game.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
            .ThenBy(game => game.IsInstalled ? 0 : 1)
            .ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase);
    }

    private IEnumerable<ViewModels.OfferListing> MatchingSearchOffers(string query)
    {
        var key = SearchKey(query);
        return _vm.ControllerOfferListings
            .Where(listing => listing.Offer.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || key.Length > 0 && SearchKey(listing.Offer.Title).Contains(key, StringComparison.Ordinal))
            .DistinctBy(listing => listing.Offer.StableKey, StringComparer.Ordinal)
            .OrderBy(listing => listing.Offer.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
            .ThenBy(listing => listing.Offer.Title, StringComparer.CurrentCultureIgnoreCase);
    }

    // A setting found from Inicio or Biblioteca: Ajustes opens first, then the setting's page.
    private void OpenSearchedSettingAnywhere(SettingsSearchEntry entry)
    {
        if (_screen == "Ajustes") { OpenSearchedSetting(entry); return; }
        _ = Safe(async () =>
        {
            await GoCoreAsync("Ajustes", useCurrentFilter: false);
            if (!_closed && _screen == "Ajustes") OpenSearchedSetting(entry);
        });
    }

    private IReadOnlyList<ConsoleSearchHit> FindSearchGames(string query)
    {
        return MatchingSearchGames(query)
            .Take(8)
            .Select(game => new ConsoleSearchHit(game.Title, 140, 186, () => SearchGameCover(game), () => OpenSearchedGame(game)))
            .ToArray();
    }

    private FrameworkElement SearchGameCover(Game game)
    {
        var title = new TextBlock { Text = game.Title, FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(10), VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return new Grid { Children = { title, CreateConsoleCover(280, game) } };
    }

    private void OpenSearchedGame(Game game)
    {
        Dismiss();
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _focusedGame = game.Id;
        OpenGameDetails(game);
    }

    // Letters and digits only, without accents: "pokemon" finds "Pokémon" and "halflife" finds "Half-Life".
    private static string SearchKey(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var character in text.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    // ---- the offers ----

    private void OpenOfferSearch()
    {
        OpenConsoleSearch(new ConsoleSearchOptions
        {
            Title = LocalizationService.TranslateKey("ConsoleSearchOffersTitle"),
            Placeholder = LocalizationService.TranslateKey("ConsoleSearchOffersPlaceholder"),
            EmptyNote = LocalizationService.TranslateKey("ConsoleSearchOffersEmpty"),
            NoneNote = LocalizationService.TranslateKey("ConsoleSearchOffersNone"),
            DoneLabel = LocalizationService.TranslateKey("ConsoleSearchKeyOpen"),
            Find = FindSearchOffers
        });
    }

    private IReadOnlyList<ConsoleSearchHit> FindSearchOffers(string query)
    {
        if (_storeSnapshot is not { } snapshot) return [];
        var key = SearchKey(query);
        return snapshot.All.Concat(snapshot.ComingSoon)
            .Where(item => item.Offer.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || key.Length > 0 && SearchKey(item.Offer.Title).Contains(key, StringComparison.Ordinal)
                || item.Offer.Store.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .DistinctBy(item => item.OfferKey, StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item.Offer.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0
                : item.Offer.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ? 1 : 2)
            .ThenBy(item => item.Offer.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(8)
            .Select(item => new ConsoleSearchHit(item.Offer.Title, 140, 186, () => SearchOfferCover(item), () => { Dismiss(); OpenControllerStoreDetail(item); }))
            .ToArray();
    }

    private FrameworkElement SearchOfferCover(ControllerStoreItem item)
    {
        var tile = new Grid();
        tile.Children.Add(StoreOfferImage(item, 280, Stretch.UniformToFill));
        var price = new TextBlock { Text = item.Offer.CardPriceLabel, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis };
        tile.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(8, 14, 8, 6), Child = price,
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(220, 0, 0, 0), 90)
        });
        return tile;
    }

    // ---- the settings ----

    private sealed record SettingsSearchEntry(string Category, string Id, string Name, string Help, string Value, string Place);

    private void OpenSettingsSearch()
    {
        OpenConsoleSearch(new ConsoleSearchOptions
        {
            Title = LocalizationService.TranslateKey("ConsoleSearchSettingsTitle"),
            Placeholder = LocalizationService.TranslateKey("ConsoleSearchSettingsPlaceholder"),
            EmptyNote = LocalizationService.TranslateKey("ConsoleSearchSettingsEmpty"),
            NoneNote = LocalizationService.TranslateKey("ConsoleSearchSettingsNone"),
            DoneLabel = LocalizationService.TranslateKey("ConsoleSearchKeyOpen"),
            MaxResults = 4,
            Find = FindSearchSettings
        });
        _settingsSearchIndex = BuildSettingsSearchIndex();
    }

    private IReadOnlyList<ConsoleSearchHit> FindSearchSettings(string query) =>
        MatchingSearchSettings(query).Select(entry => new ConsoleSearchHit(entry.Name, 276, 132, () => SearchSettingCard(entry), () => OpenSearchedSetting(entry))).ToArray();

    private IEnumerable<SettingsSearchEntry> MatchingSearchSettings(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(SearchKey).Where(word => word.Length > 0).ToArray();
        if (words.Length == 0) return [];
        var first = SearchKey(query);
        return (_settingsSearchIndex ?? [])
            .Where(entry => words.All(word => SearchKey(entry.Name + " " + entry.Help + " " + entry.Place + " " + entry.Value).Contains(word, StringComparison.Ordinal)))
            .OrderBy(entry => SearchKey(entry.Name).StartsWith(first, StringComparison.Ordinal) ? 0 : SearchKey(entry.Name).Contains(first, StringComparison.Ordinal) ? 1 : 2);
    }

    // (compact: the small card of the search of Inicio, its name on one line and without the value)
    private FrameworkElement SearchSettingCard(SettingsSearchEntry entry, bool compact = false)
    {
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = compact ? new Thickness(14, 0, 12, 0) : new Thickness(18, 0, 18, 0) };
        var name = new TextBlock { Text = entry.Name, FontSize = compact ? 17 : 19, FontWeight = FontWeights.SemiBold, TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap, MaxHeight = 52, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        words.Children.Add(name);
        var place = new TextBlock { Text = entry.Place, FontSize = 14, Margin = new Thickness(0, 6, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        place.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        words.Children.Add(place);
        if (!compact && entry.Value.Length > 0)
        {
            var value = new TextBlock { Text = entry.Value, FontSize = 14, Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            value.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            words.Children.Add(value);
        }
        return words;
    }

    private void OpenSearchedSetting(SettingsSearchEntry entry)
    {
        Dismiss();
        StoreSettingsPagePosition();
        if (entry.Id == "category-" + entry.Category) { OpenSettingsCategory(entry.Category); return; }
        if (string.IsNullOrEmpty(_settingsCategory)) _settingsScrollOffsets["root"] = _bodyScroll.VerticalOffset;
        _settingsCategory = entry.Category;
        _settingsScrollOffsets[entry.Category] = 0;
        _settingsFocusId = entry.Id;
        Render();
    }

    // Every setting of every page, read from the pages themselves: a row's name, its description and its value.
    private List<SettingsSearchEntry> BuildSettingsSearchIndex()
    {
        var entries = new List<SettingsSearchEntry>();
        var category = _settingsCategory;
        var draft = _appearanceDraft;
        var draftImage = _appearanceOriginalLocalImage;
        var settingsRoot = LocalizationService.Translate("Ajustes");
        try
        {
            var rootPage = new StackPanel();
            _settingsCategory = "";
            BuildSettingsRoot(rootPage);
            Collect(rootPage, null, settingsRoot);
            foreach (var (id, title) in SettingsCategoryNames)
            {
                var page = new StackPanel();
                _settingsCategory = id;
                try { BuildSettingsCategory(page, id); }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException or KeyNotFoundException or System.ComponentModel.Win32Exception)
                { continue; }
                Collect(page, id, settingsRoot + " / " + LocalizationService.Translate(title));
            }
        }
        finally
        {
            _settingsCategory = category;
            if (draft is null && _appearanceDraft is not null) { _appearanceDraft = null; _appearanceOriginalLocalImage = draftImage; }
        }
        return entries;

        void Collect(Panel page, string? pageCategory, string place)
        {
            foreach (var control in LogicalDescendants(page).OfType<Control>())
            {
                if (control.Tag is not string rowId || !control.Focusable || !control.IsEnabled) continue;
                var name = AutomationProperties.GetName(control);
                if (string.IsNullOrWhiteSpace(name)) continue;
                var rowCategory = pageCategory ?? (rowId.StartsWith("category-", StringComparison.Ordinal) ? rowId["category-".Length..] : null);
                if (rowCategory is null || entries.Any(entry => entry.Category == rowCategory && entry.Id == rowId)) continue;
                entries.Add(new(rowCategory, rowId, name, AutomationProperties.GetHelpText(control) ?? "",
                    pageCategory is null ? "" : AutomationProperties.GetItemStatus(control) ?? "", place));
            }
        }
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in LogicalDescendants(child)) yield return nested;
        }
    }
}
