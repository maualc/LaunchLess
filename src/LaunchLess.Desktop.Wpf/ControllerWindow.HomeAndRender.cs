using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private void RenderCore()
    {
        var home = ShowingHome;
        var returningHome = home && _body != _homeBody;
        if (!home && _body == _homeBody)
        {
            ++_previewRequest;
            ++_previewArtworkGeneration;
            _previewArtworkPending = false;
            StopHomeCoverScrollAnimation();
            ResetHomeStrip();
            CancelSteamTrailerPreview(stopAnyTrailer: true);
        }
        _body = home ? _homeBody : _pageBody;
        _covers = home ? _homeCovers : _pageCovers;
        if (!ReferenceEquals(_bodyViewport.Child, _body)) _bodyViewport.Child = _body;
        _achievementSummaryCancellation?.Cancel();
        _libraryPager.HorizontalAlignment = HorizontalAlignment.Right;
        // the paged grid of the Library never scrolls, but the page of a game opened from it glides through its bands
        _bodyScroll.VerticalScrollBarVisibility = _screen == "Biblioteca" && _detail is null ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
        ApplyConsoleShellPresentation();
        _achievementListScroll.Content = null;
        _achievementSurface.Children.Clear();
        _achievementSurface.Visibility = Visibility.Collapsed;
        CancelGamePageWork();
        ClearBindings();
        _pageBody.Children.Clear();
        _pageCovers.Clear();
        UpdateHomeBottomFade();
        _libraryPager.Children.Clear(); _libraryPager.Visibility = Visibility.Collapsed;
        _utilities.Visibility = _screen == "Ofertas" ? Visibility.Collapsed : Visibility.Visible;
        _searchButton.Visibility = _screen == "Ajustes" ? Visibility.Collapsed : Visibility.Visible;
        _bodyScroll.Visibility = _achievementPage || _screen is "Ofertas" or "Navegador" or "Tiendas" ? Visibility.Collapsed : Visibility.Visible;
        _storeRoot.Visibility = _screen == "Ofertas" ? Visibility.Visible : Visibility.Collapsed;
        _storeBackgroundSurface.Visibility = _storeRoot.Visibility;
        _storefrontRoot.Visibility = _screen == "Tiendas" ? Visibility.Visible : Visibility.Collapsed;
        _browserRoot.Visibility = _screen == "Navegador" ? Visibility.Visible : Visibility.Collapsed;
        HideConsoleFocus();
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        foreach (var (name, button) in _navButtons)
        {
            var isActive = string.Equals(name, _screen, StringComparison.OrdinalIgnoreCase);
            button.BorderThickness = new Thickness(0);
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            if (isActive) button.SetResourceReference(ForegroundProperty, "AccentBrush");
            else button.SetResourceReference(ForegroundProperty, "TextBrush");
        }
        if (_screen == "Tiendas") { _background.Opacity = .12; _scrim.Opacity = 0; UpdateAmbientBackground(); _utilities.Visibility = Visibility.Collapsed; UpdateControllerHints(browser: true); return; }
        if (_screen == "Navegador")
        {
            _background.Opacity = .12; _scrim.Opacity = 0; UpdateAmbientBackground();
            UpdateControllerHints(browser: true);
            UpdateBrowserStatus();
            return;
        }
        if (_detail is not null)
        {
            _background.Opacity = (_accessibilitySettings.HighContrast || SystemParameters.HighContrast) ? 0 : .84;
            _scrim.Opacity = (_accessibilitySettings.HighContrast || SystemParameters.HighContrast) ? 0 : .62;
            UpdateAmbientBackground();
            if (_achievementPage) Achievements(); else Details(_detail);
            return;
        }
        _background.Opacity = home ? 1 : .12; _scrim.Opacity = home ? 1 : 0; UpdateAmbientBackground();
        if (_screen == "Ajustes") { Settings(); return; }
        if (_screen == ConnectionsScreen) { RenderConnectionsPage(); return; }
        if (_screen == "Perfil") { Profile(); return; }
        if (_screen == "Logros") { TrophyLibrary(); return; }
        if (_screen == "Ofertas") { RenderControllerStore(); return; }
        if (_screen == "Descargas") { RenderDownloads(); return; }
        if (_screen == "Capturas") { RenderPersonalCaptures(); return; }
        if (_screen == ActivityScreen) { RenderActivityPage(); return; }
        if (_screen == SurpriseScreen) { RenderSurprisePage(); return; }
        if (_screen == NewsScreen) { RenderNewsPage(); return; }
        if (_screen == FriendsScreen) { RenderFriendsPage(); return; }
        if (_screen == EmulationScreen) { RenderEmulationPage(); return; }
        var games = home ? GetVisibleGames("Inicio") : _screen == "Biblioteca"
            ? GetConsoleLibraryGames()
            : _games;
        if (home)
        {
            var focusedInHome = System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused
                && HasUsableConsoleFocus(focused) && (IsNavigationButton(focused) || focused.IsDescendantOf(_homeBody));
            if (TryReuseHomeRail(games))
            {
                if (returningHome)
                {
                    _homeRailSnapNext = true;
                    if (_focusedHomeTile is null) RestoreHomeGameBackground();
                    else ShowHomePageBackground(null);
                    QueueVisibleHomeCoverArtwork();
                }
                if (!focusedInHome || returningHome) QueueHomeFocus(returningHome);
                else if (_homePreviewStale && _focusedHomeTile is null && _homePreviewGame is { } preview && _focusedGame == preview.Id
                    && _homeCoverArtwork.Values.FirstOrDefault(artwork => artwork.Game.Id == preview.Id) is { } updated)
                    Preview(updated.Game);
                return;
            }
            if (_renderedHomeSize != new Size(Width, Height)) _homePreviewStale = true;
            ClearHomeRail();
            _renderedHomeGames = games;
            _renderedHomeFilter = _filter;
            _renderedHomeIncludesPartial = _partial;
            _renderedHomeCompatibility = _libraryCompatibleOnly;
            _renderedHomeSize = new Size(Width, Height);
            if (returningHome && _focusedHomeTile is null) RestoreHomeGameBackground();
        }
        var pageSize = home ? Math.Max(1, games.Count) : LibraryPageSize;
        var pageCount = Math.Max(1, (games.Count + pageSize - 1) / pageSize);
        _page = Math.Clamp(_page, 0, pageCount - 1);
        Button? libraryFilterButton = _screen == "Biblioteca" ? RenderLibraryPager(games.Count, pageCount) : null;
        Grid? libraryLayout = null;
        var libraryCardsRow = 0;
        if (_screen == "Biblioteca" && games.Count > 0)
        {
            libraryLayout = new Grid { Height = LibraryViewportHeight, ClipToBounds = true };
            libraryLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var title = Text(_screen, 36);
            Grid.SetRow(title, 0);
            libraryLayout.Children.Add(title);
            if (_activeConsolePreset is not null || _filter.Id != "current")
            {
                libraryLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var filterTitle = Text(_activeConsolePreset?.Name ?? _filter.Name, 20);
                filterTitle.TextWrapping = TextWrapping.NoWrap;
                filterTitle.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetRow(filterTitle, libraryLayout.RowDefinitions.Count - 1);
                libraryLayout.Children.Add(filterTitle);
            }
            libraryCardsRow = libraryLayout.RowDefinitions.Count;
            libraryLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _body.Children.Add(libraryLayout);
        }
        else
        {
            if (!home && _screen is not "Ofertas" and not "Logros" and not "Descargas" and not "Ajustes") _body.Children.Add(Text(_screen, 36));
            if (!home && _filter.Id != "current") _body.Children.Add(Text(_filter.Name, 20));
        }
        if (games.Count == 0)
        {
            _body.Children.Add(Text(_screen == "Biblioteca" && !_libraryCompatibleOnly
                ? "No hay juegos que coincidan"
                : "No hay juegos compatibles para este filtro."));
            _body.Children.Add(Button("Biblioteca completa", () => Go("Biblioteca")));
            _body.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); GoWithFilter("Biblioteca"); }));
            _body.Children.Add(Button("Revisar juegos en el escritorio", () => _desktop(0)));
            if (libraryFilterButton is not null)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!_closed && _screen == "Biblioteca" && _games.Count == 0 && _modal is null)
                        libraryFilterButton.Focus();
                }));
            else FocusFirst(_body);
            return;
        }
        // Home keeps its full horizontal rail; the library materializes one page at a time.
        var homeCoverBase = Math.Clamp(Width * .066, 84, 130) * HomeCoverSizeFactor;
        var coverExpansion = home ? homeCoverBase * (HomeCoverSelectionScale - 1) : 0;
        var railVerticalMargin = Height < 820 ? 6 : 12;
        Panel row = _screen == "Inicio" ? new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10 + coverExpansion, railVerticalMargin, 10 + coverExpansion, railVerticalMargin + coverExpansion) } : new UniformGrid { Columns = LibraryColumns, Rows = LibraryRows, Margin = new Thickness(8, 5, 8, 15) };
        if (home)
        {
            _homeRailSnapNext = true;
            _homeInfo.Visibility = Visibility.Visible;
            foreach (var tile in CreateHomeTiles(homeCoverBase)) { row.Children.Add(tile); _homeTiles.Add(tile); }
        }
        var tileCount = home ? _homeTiles.Count : 0;
        foreach (var game in games.Skip(_page * pageSize).Take(pageSize))
        {
            HomeCoverArtwork? homeArtwork = null;
            var card = RawButton(game.Title, () => OpenGameDetails(homeArtwork?.Game ?? game));
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleCardButton(card, !home && UsesModernConsolePresentation);
            card.Padding = new Thickness(4); card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            if (!home) { card.Margin = new Thickness(4); card.VerticalContentAlignment = VerticalAlignment.Stretch; }
            card.Tag = game.Id;
            if (home) card.Width = homeCoverBase;
            var cardContent = home ? (Panel)new StackPanel() : new Grid { ClipToBounds = true };
            var cardLayout = cardContent as Grid;
            if (cardLayout is not null)
            {
                cardLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                cardLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                cardLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            var art = new Grid { Height = home ? homeCoverBase - 9 : double.NaN, ClipToBounds = true };
            art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
            var initials = RawText(game.Initials, 40); initials.HorizontalAlignment = HorizontalAlignment.Center; initials.VerticalAlignment = VerticalAlignment.Center; art.Children.Add(initials);
            var coverImage = CreateConsoleCover(320, home ? null : game);
            art.Children.Add(coverImage);
            if (home)
            {
                var background = new Image { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
                var fallbackScrim = new Border { Background = Brushes.Black, Opacity = .2, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                var fallbackLogo = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(8), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                art.Children.Add(background);
                art.Children.Add(fallbackScrim);
                art.Children.Add(fallbackLogo);
                var artwork = new HomeCoverArtwork(game, coverImage, background, fallbackScrim, fallbackLogo, initials);
                coverImage.ImageLoaded += (_, _) =>
                {
                    if (artwork.Game.IsEpicArtwork && coverImage.Source is { } source)
                        CoverSquareCrop.Show(coverImage, source);
                    ShowHomeCoverFallback(artwork);
                };
                coverImage.SourcesExhausted += (_, _) => ShowHomeCoverFallback(artwork);
                background.ImageFailed += (_, _) =>
                {
                    background.Source = null;
                    fallbackScrim.Visibility = Visibility.Collapsed;
                    if (fallbackLogo.Source is null) initials.Visibility = Visibility.Visible;
                };
                fallbackLogo.ImageFailed += (_, _) =>
                {
                    fallbackLogo.Source = null;
                    if (background.Source is null) initials.Visibility = Visibility.Visible;
                };
                _homeCoverArtwork[card] = homeArtwork = artwork;
            }
            Border? homeCoverDimmer = null;
            if (home)
            {
                homeCoverDimmer = new Border { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
                art.Children.Add(homeCoverDimmer);
            }
            if (cardLayout is null) cardContent.Children.Add(LaunchLess.Desktop.Presentation.ConsoleComponents.Raise(art));
            else { Grid.SetRow(art, 0); cardLayout.Children.Add(art); }
            if (!home)
            {
                var title = new TextBlock { Text = game.Title, FontSize = 21, MinHeight = 32, MaxHeight = 32 * LibraryTextScale, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 8, 4, 2) };
                Grid.SetRow(title, 1); cardLayout!.Children.Add(title);
                var metadataLabel = string.IsNullOrWhiteSpace(game.CopiesLabel)
                    ? game.PlaytimeLabel
                    : game.CopiesLabel + " · " + game.PlaytimeLabel;
                var metadata = new TextBlock { Text = metadataLabel, FontSize = 15, MaxHeight = 22 * LibraryTextScale, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 4, 6) };
                metadata.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                Grid.SetRow(metadata, 2); cardLayout.Children.Add(metadata);
            }
            card.Content = cardContent;
            if (homeCoverDimmer is not null) _homeCoverDimmers[card] = homeCoverDimmer;
            if (home) card.RequestBringIntoView += (_, e) => e.Handled = true;
            card.GotKeyboardFocus += (_, _) =>
            {
                if (home) HideHomeTilePanel();
                Preview(homeArtwork?.Game ?? game);
                if (!home) QueueVisibleHomeCoverArtwork();
            };
            var column = home ? tileCount + _covers.Count : _covers.Count % LibraryColumns;
            var columns = home ? tileCount + Math.Min(pageSize, games.Count) : LibraryColumns;
            card.RenderTransformOrigin = new Point(column == 0 ? 0 : column == columns - 1 ? 1 : .5, 0);
            card.GotKeyboardFocus += (_, _) =>
            {
                Panel.SetZIndex(card, 1);
                if (home) AnimateHomeCoverSelection(card);
                else AnimateCover(card, 1);
            };
            card.LostKeyboardFocus += (_, e) =>
            {
                if (e.NewFocus is null) return;
                Panel.SetZIndex(card, 0);
                if (home)
                {
                    // The next cover's GotKeyboardFocus animates both cards together.
                    // Reset only when focus moves to another control inside Console outside the cover row.
                    if (e.NewFocus is not Button next || !_homeRailItems.Contains(next)) AnimateHomeCoverSelection(null);
                }
                else AnimateCover(card, 1);
                card.BorderBrush = Brushes.Transparent;
            };
            row.Children.Add(card); _covers.Add(card);
        }
        if (home)
        {
            // the tiles and the covers make up the rail, in this order
            _homeRailItems.Clear();
            _homeRailItems.AddRange(_homeTiles);
            _homeRailItems.AddRange(_covers);
            for (var index = 0; index < _homeTiles.Count; index++)
                _homeTiles[index].RenderTransformOrigin = new Point(index == 0 ? 0 : index == _homeRailItems.Count - 1 ? 1 : .5, 0);
        }
        if (_screen == "Inicio")
        {
            _homeGamesScrollViewer = new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, RenderTransform = _homeStripShift };
            _homeGamesScrollViewer.ScrollChanged += (_, _) => QueueVisibleHomeCoverArtwork();
            _homeGamesScrollViewer.Loaded += (_, _) => QueueVisibleHomeCoverArtwork();
            _homeGamesScrollViewer.PreviewMouseWheel += HomeRail_PreviewMouseWheel;
            _homeWheelRemainder = 0;
            _body.Children.Add(_homeGamesScrollViewer);
        }
        else if (libraryLayout is not null) { Grid.SetRow(row, libraryCardsRow); libraryLayout.Children.Add(row); }
        else _body.Children.Add(row);
        if (home)
        {
            _homeInfo.Margin = new Thickness(22, HomeInfoResolvedTopMargin, 0, 0);
            _homeInfo.MaxWidth = Math.Max(400, Width * .48);
            _homeInfo.HorizontalAlignment = HorizontalAlignment.Left;
            _homeInfo.SetResourceReference(TextElement.ForegroundProperty, "TextBrush");
            _homeInfo.RenderTransform = _homeLowerShift;
            _body.Children.Add(_homeInfo);
            _homeScreenshotsRoot = CreateHomeScreenshotsPanel();
            _body.Children.Add(_homeScreenshotsRoot);
            _body.Children.Add(CreateHomeTilePanel());
        }
        if (home)
        {
            var initialSelected = _focusedHomeTile is { } tileKind
                ? _homeTiles.FirstOrDefault(tile => tile.Tag is HomeTileKind kind && kind == tileKind)
                : _covers.FirstOrDefault(c => c.Tag is long id && id == _focusedGame) ?? _covers.FirstOrDefault();
            if (initialSelected is not null)
            {
                Panel.SetZIndex(initialSelected, 1);
                AnimateHomeCoverSelection(initialSelected, instant: true);
            }
            QueueHomeFocus(returningHome);
            return;
        }
        var chosen = _covers.FirstOrDefault(c => (long)c.Tag == _focusedGame) ?? _covers[0];
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && _screen == "Biblioteca" && _detail is null && _modal is null
                && _pendingViewPosition is null && chosen.IsVisible)
            {
                var pagingDirection = _libraryPagingFocus;
                _libraryPagingFocus = 0;
                var pagingTarget = _libraryPager.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Button>())
                    .FirstOrDefault(button => Equals(button.Tag, pagingDirection < 0 ? "library-previous" : "library-next") && button.IsEnabled)
                    ?? _libraryPager.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Button>())
                        .FirstOrDefault(button => button.IsEnabled && button.Tag is string tag && tag.StartsWith("library-"));
                if (_screen == "Biblioteca" && pagingDirection != 0 && pagingTarget is not null) pagingTarget.Focus();
                else chosen.Focus();
            }
        }));
    }

    private Button RenderLibraryPager(int gameCount, int pageCount)
    {
        var paging = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var filters = IconButton("Filtros", ShowControllerLibraryFilters);
        filters.Tag = "console-library-compatibility-filter";
        if (_libraryCompatibleOnly) filters.SetResourceReference(BackgroundProperty, "SelectedBrush");
        AutomationProperties.SetItemStatus(filters, LocalizationService.Translate(_libraryCompatibleOnly ? "Compatible con mando" : "Todos los juegos"));
        paging.Children.Add(filters);

        var previous = IconButton("Página anterior", () => ChangeLibraryPage(-1));
        previous.Tag = "library-previous";
        previous.IsEnabled = _page > 0;
        paging.Children.Add(previous);

        var pageLabel = Text($"{_page + 1}/{pageCount}", 19);
        pageLabel.VerticalAlignment = VerticalAlignment.Center;
        pageLabel.Margin = new Thickness(8, 0, 18, 8);
        AutomationProperties.SetName(pageLabel, LocalizationService.Format("{0} juegos · página {1} / {2}", gameCount, _page + 1, pageCount));
        paging.Children.Add(pageLabel);

        var next = IconButton("Página siguiente", () => ChangeLibraryPage(1));
        next.Tag = "library-next";
        next.IsEnabled = _page + 1 < pageCount;
        paging.Children.Add(next);
        _libraryPager.Children.Add(paging);
        _libraryPager.Visibility = Visibility.Visible;
        return filters;
    }

    private sealed class HomeCoverArtwork(Game game, OfferArtworkImage image, Image background, Border scrim, Image logo, TextBlock initials)
    {
        public Game Game { get; set; } = game;
        public OfferArtworkImage Image { get; } = image;
        public Image Background { get; } = background;
        public Border Scrim { get; } = scrim;
        public Image Logo { get; } = logo;
        public TextBlock Initials { get; } = initials;
        public bool PrimaryLoadQueued { get; set; }
    }

    private readonly Dictionary<Button, HomeCoverArtwork> _homeCoverArtwork = new();
    private bool _homeCoverArtworkQueued;
    private List<Game>? _renderedHomeGames;
    private ControllerFilter? _renderedHomeFilter;
    private bool _renderedHomeIncludesPartial;
    private bool _renderedHomeCompatibility;
    private Size _renderedHomeSize;

    private bool TryReuseHomeRail(List<Game> games)
    {
        if (_homeGamesScrollViewer is null || _renderedHomeSize != new Size(Width, Height)
            || _renderedHomeGames?.Count != games.Count
            || !_homeTiles.Select(tile => tile.Tag).SequenceEqual(
                HomeTileOrder.Where(IsHomeTileEnabled).Select(kind => (object)HomeTileTag(kind))))
            return false;

        for (var index = 0; index < games.Count; index++)
        {
            var previous = _renderedHomeGames[index];
            if (previous.Id != games[index].Id || previous.Title != games[index].Title)
                return false;
        }
        var activityChanged = false;
        for (var index = 0; index < games.Count; index++)
        {
            var game = games[index];
            var artwork = _homeCoverArtwork[_homeCovers[index]];
            var previous = artwork.Game;
            if (ReferenceEquals(previous, game)) continue;
            activityChanged |= previous.PlaytimeSeconds != game.PlaytimeSeconds || previous.LastPlayedAtUtc != game.LastPlayedAtUtc;
            if (game.MediaSteamAppId is null && _homeMediaSteamIds.TryGetValue(game.Id, out var mediaId))
                game = game with { MediaSteamAppId = mediaId };
            if (_homePromotionalBackgrounds.TryGetValue(game.Id, out var background))
                game = game with { PromotionalBackgroundPath = background };
            UpdateHomeCoverArtwork(artwork, game);
            if (_homePreviewGame?.Id == game.Id)
                _homePreviewStale |= previous with { AvailableCopies = null, AllCopies = null }
                    != game with { AvailableCopies = null, AllCopies = null }
                    || !previous.Copies.SequenceEqual(game.Copies) || !previous.SourceCopies.SequenceEqual(game.SourceCopies);
        }
        _renderedHomeGames = games;
        _renderedHomeFilter = _filter;
        _renderedHomeIncludesPartial = _partial;
        _renderedHomeCompatibility = _libraryCompatibleOnly;
        if (activityChanged && _homeTilePanelKind == HomeTileKind.Activity) RefreshHomeTilePanel();
        return true;
    }

    private void ClearHomeRail()
    {
        _homeBody.Children.Clear();
        _homeCovers.Clear();
        _homeCoverArtwork.Clear();
        _homeCoverDimmers.Clear();
        StopHomeCoverScrollAnimation();
        ResetHomeStrip();
        _homeGamesScrollViewer = null;
        _renderedHomeGames = null;
        ClearHomeTiles();
    }

    private void InvalidateHome()
    {
        ++_previewRequest;
        _homePreviewGame = null;
        _homePreviewBackground = null;
        _homePreviewStale = true;
        _homeInfo.Children.Clear();
        CancelHomeScreenshots();
        ClearHomeRail();
    }

    private void QueueHomeFocus(bool returningHome)
    {
        var previousFocus = System.Windows.Input.Keyboard.FocusedElement;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !ShowingHome || _modal is not null || _consoleProfileSigningIn) return;
            if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused && HasUsableConsoleFocus(focused)
                && (focused.IsDescendantOf(_homeBody)
                    || IsNavigationButton(focused) && (!returningHome || !ReferenceEquals(focused, previousFocus)))) return;
            if (!FocusHomeRailSelection()) FocusFirst(_homeBody);
        }));
    }

    private void ShowHomeCoverFallback(HomeCoverArtwork artwork)
    {
        var loaded = artwork.Image.HasLoadedImage;
        var background = loaded ? null : ResolveArtwork(artwork.Game.HeroArtworkSource, 320);
        var logo = loaded ? null : ResolveArtwork(GetPreviewLogoSource(artwork.Game), 256);
        artwork.Background.Source = background;
        artwork.Scrim.Visibility = background is null ? Visibility.Collapsed : Visibility.Visible;
        artwork.Logo.Source = logo;
        artwork.Logo.Visibility = logo is null ? Visibility.Collapsed : Visibility.Visible;
        artwork.Initials.Visibility = !loaded && background is null && logo is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateHomeCoverArtwork(HomeCoverArtwork artwork, Game game)
    {
        var previous = artwork.Game;
        artwork.Game = game;
        if (!artwork.PrimaryLoadQueued) return;
        var sources = game.ArtworkCandidates.ToArray();
        if (artwork.Image.Sources is not { } current || !current.SequenceEqual(sources))
            artwork.Image.Sources = sources;
        else if (artwork.Image.AreSourcesExhausted
            && (previous.HeroArtworkSource != game.HeroArtworkSource || previous.LogoSource != game.LogoSource))
            ShowHomeCoverFallback(artwork);
    }

    private void QueueVisibleHomeCoverArtwork()
    {
        if (_homeCoverArtworkQueued || _closed) return;
        _homeCoverArtworkQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            _homeCoverArtworkQueued = false;
            if (_closed || !ShowingHome || _homeGamesScrollViewer is not { IsVisible: true } viewport) return;
            foreach (var (card, artwork) in _homeCoverArtwork)
            {
                if (artwork.PrimaryLoadQueued || !card.IsLoaded || !card.IsDescendantOf(viewport)) continue;
                var bounds = card.TransformToAncestor(viewport).TransformBounds(new Rect(card.RenderSize));
                if (bounds.Right < -320 || bounds.Left > viewport.ActualWidth + 320) continue;
                artwork.PrimaryLoadQueued = true;
                artwork.Image.Sources = artwork.Game.ArtworkCandidates.ToArray();
            }
        }));
    }

    private int _previewRequest;
    private bool _homeMediaRefreshRequired;
    private bool _homePreviewStale;
    // how long the focus has to rest on a game of Home before its background, pictures and trailer are asked for
    private const int HomePreviewDelayMilliseconds = 250;
    private void Preview(Game game) => _ = Safe(() => PreviewDeferredAsync(game));
    private async Task PreviewDeferredAsync(Game game)
    {
        var request = ++_previewRequest;
        var screen = _screen;
        var homePreview = screen == "Inicio" && _detail is null;
        _focusedGame = game.Id;
        if (homePreview && _homePreviewGame?.Id != game.Id)
        {
            ++_previewArtworkGeneration;
            // Retain the displayed media, but prevent further work for it during browsing.
            _homeMediaRefreshRequired |= _homeScreenshotsCancellation is not null;
            _homeScreenshotsCancellation?.Cancel();
            _steamTrailerPreviewTimer.Stop();
            _steamTrailerPreviewCancellation?.Cancel();
        }
        await Task.Delay(HomePreviewDelayMilliseconds);
        if (_closed || request != _previewRequest || _screen != screen || _detail is not null
            || _modal is not null || _consoleProfileEntryRequired || _consoleProfileSigningIn) return;
        QueueVisibleHomeCoverArtwork();
        var trailerCopy = game.SourceCopies.FirstOrDefault(copy => copy.Store == "Steam" && !copy.IsRetired)
            ?? game.SourceCopies.FirstOrDefault(copy => !copy.IsRetired);
        if (homePreview && !_homePreviewStale && _homePreviewGame?.Id == game.Id && _homeInfo.Children.Count > 0)
        {
            if (_previewArtworkPending) ApplyPreviewArtwork(_homePreviewGame);
            if (_homeMediaRefreshRequired) ScheduleHomeScreenshots(game, preserveContent: true);
            _homeMediaRefreshRequired = false;
            ScheduleSteamTrailerPreview(game, trailerCopy);
            return;
        }
        var focusWasInHomeInfo = homePreview && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused
            && focused.IsDescendantOf(_homeInfo);
        PreviewGame(game);
        if (focusWasInHomeInfo) QueueHomeFocus(returningHome: false);
        if (homePreview) ScheduleSteamTrailerPreview(game, trailerCopy);
    }

    private async Task LaunchAsync(Game game, GameCopy copy, bool bypassFilter = false)
    {
        if (_launching) return;
        var current = bypassFilter ? null : (await _library.LoadForConsoleAsync(_partial, _filter, _libraryCompatibleOnly)).FirstOrDefault(g => g.Id == game.Id);
        current ??= (await _store.GetGamesAsync(string.Empty, "All", "Title")).FirstOrDefault(g => g.Id == game.Id);
        var target = current?.Copies.FirstOrDefault(c => c.Id == copy.Id);
        if (current is null || target is null) throw new InvalidOperationException("La copia ha cambiado. Actualiza la biblioteca.");
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        if (_detail is null) SaveCurrentViewPosition();
        CaptureLaunchReturnContext(current, target);
        _vm.SelectedGame = current; _vm.SelectedGameCopy = target; _launching = true;
        var previousConflictResolver = _vm.ResolveCloudSaveConflictAsync;
        _vm.ResolveCloudSaveConflictAsync = ShowConsoleCloudSaveConflictAsync;
        try { await _vm.LaunchGameCommand.ExecuteAsync(); _notice.Text = _vm.StatusMessage; }
        finally { _vm.ResolveCloudSaveConflictAsync = previousConflictResolver; _launching = false; }
    }
    private void Details(Game game) { CancelSteamTrailerPreview(stopAnyTrailer: true); RenderGameDetails(game); }
    private void OpenGameDetails(Game game)
    {
        SaveCurrentViewPosition();
        _vm.SelectLibraryGameCommand.Execute(game);
        _detail = game;
        _achievementPage = false;
        _achievementFromHome = false;
        _achievementFromTrophyLibrary = false;
        Render();
    }
    private void Achievements()
    {
        RenderGameAchievements();
    }
    private void Profile() => RenderConsoleProfile();

}
