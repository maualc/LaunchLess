using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LauncherLess.Desktop;

// The bands below the first screen of a game's page.
public sealed partial class ControllerWindow
{
    private const double GameShelfCardHeight = 236;
    private const double GameOfferCardWidth = 320;

    private Border CreateGameBandSection(double topMargin = 34) => new() { Margin = new Thickness(0, topMargin, 0, 0) };

    // ---- screenshots ----

    private void AddGameScreenshotsBand(StackPanel page, Game game, Func<bool> current, CancellationToken token)
    {
        if (_mediaGalleryService is null) return;
        var heading = GameBandHeading("Capturas");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 12, 12, 12) };
        var scroller = CreateGameCarousel(row, 197 + 28);
        var band = new GameBand("screenshots", heading) { Scroller = scroller };
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(scroller);
        var section = CreateGameBandSection();
        section.Child = content;
        section.Visibility = Visibility.Collapsed;
        page.Children.Add(section);
        _gameBands.Add(band);
        _ = Safe(() => LoadGameScreenshotsAsync(game, band, row, section, current, token));
    }

    private async Task LoadGameScreenshotsAsync(Game game, GameBand band, StackPanel row, FrameworkElement section,
        Func<bool> current, CancellationToken token)
    {
        var service = _mediaGalleryService!;
        var cards = new Dictionary<string, Border>(StringComparer.Ordinal);
        async Task RenderAsync(MediaGalleryLoadResult result)
        {
            if (!current()) return;
            var official = result.Entries.Where(item => item.Asset.Kind == GameMediaKind.PromotionalScreenshot
                && MediaGalleryService.IsPromotionalProvider(item.Link.Provider)
                && item.Asset.Availability == MediaAvailability.LocalReady).ToList();
            // a game whose background comes from its pictures lists them in the provider's own order, the first one being that background
            var backgroundFollowsRow = _previewGame is { BackgroundFollowsPromotionalPictures: true };
            if (backgroundFollowsRow)
                official = [.. official.OrderByDescending(item => item.Link.IsPinned).ThenBy(item => item.Link.SortOrder).ThenBy(item => item.Link.Id)];
            var ordered = new List<Border>();
            foreach (var entry in official)
            {
                if (!cards.TryGetValue(entry.Asset.Id, out var card))
                {
                    try
                    {
                        var thumbnail = await service.GetThumbnailPathAsync(entry.Asset, 600, token);
                        if (!current()) return;
                        if (ResolveArtwork(thumbnail, 600) is not { } source) continue;
                        card = CreateGameScreenshotCard(game, entry, source, entry.Asset.LocalPath ?? thumbnail, ordered.Count);
                        cards[entry.Asset.Id] = card;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { continue; }
                }
                ordered.Add(card);
            }
            if (!current()) return;
            var focusedIndex = System.Windows.Input.Keyboard.FocusedElement is Border focused ? ordered.IndexOf(focused) : -1;
            row.Children.Clear();
            band.Items.Clear();
            foreach (var card in ordered)
            {
                row.Children.Add(card);
                band.Items.Add(card);
            }
            section.Visibility = ordered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (backgroundFollowsRow && official.FirstOrDefault()?.Asset.LocalPath is { } backgroundPath) UseHomePromotionalBackground(backgroundPath);
            if (focusedIndex >= 0) ordered[focusedIndex].Focus();
        }
        try
        {
            await RenderAsync(await service.GetCachedAsync(game.Id, token));
            if (!current()) return;
            var settings = await _vm.MediaPolicy.LoadAsync(token);
            if (!current() || settings.Images.NetworkMode != MediaNetworkMode.OnSelection || !settings.Images.AllowPersistentDownloads) return;
            var copy = game.SourceCopies.FirstOrDefault(item => item.Store == "Steam" && !item.IsRetired)
                ?? game.SourceCopies.FirstOrDefault(item => !item.IsRetired);
            await RenderAsync(await service.LoadAsync(game, copy, MediaRequestTrigger.Selection, token, RenderAsync, includeEpicStore: true));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private Border CreateGameScreenshotCard(Game game, GameMediaEntry entry, ImageSource source, string path, int index) =>
        CreateScreenshotCard(source, path, entry.Link.Provider + " · " + game.Title, index);

    // A thumbnail of a row of pictures (the page of a game, the detail of an offer): Accept, or a click, opens the viewer on the
    // stored file.
    private Border CreateScreenshotCard(ImageSource source, string path, string description, int index)
    {
        var image = new System.Windows.Controls.Image { Source = source, Stretch = Stretch.Uniform, IsHitTestVisible = false };
        var card = new Border
        {
            Width = 350, Height = 197, Margin = new Thickness(0, 0, 16, 0), CornerRadius = new CornerRadius(4), ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), Focusable = true, Child = image
        };
        KeyboardNavigation.SetIsTabStop(card, true);
        AutomationProperties.SetName(card, description);
        card.Tag = new ConsoleViewerPicture(path, description);
        card.PreviewMouseDown += (_, _) => card.Focus();
        card.MouseLeftButtonUp += (_, e) => { if (OpenScreenshotFromCard(card)) e.Handled = true; };
        AnimateHomeScreenshotEntrance(image, index);
        return card;
    }

    // ---- logros and activity ----

    private void AddGameProgressBand(StackPanel page, Game game)
    {
        var hasAchievements = game.SourceCopies.Any(copy => copy.Store is "Steam" or "Epic");
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var heading = GameBandHeading("Logros");
        var band = new GameBand("progress", heading);
        var activityPanel = new StackPanel();
        Action<bool>? progressArrange = null;
        if (hasAchievements)
        {
            var left = new StackPanel();
            Button? summaryCard = null;
            void ArrangeProgress(bool showAchievements)
            {
                var hadFocus = !showAchievements && summaryCard?.IsKeyboardFocused == true;
                left.Visibility = showAchievements ? Visibility.Visible : Visibility.Collapsed;
                Grid.SetColumn(activityPanel, showAchievements ? 2 : 0);
                Grid.SetColumnSpan(activityPanel, showAchievements ? 1 : 3);
                // a hidden button cannot keep the focus: the band above takes it
                if (hadFocus && _gameBands.IndexOf(band) is > 0 and var index
                    && _gameBands.Take(index).Reverse().Select(previous => (Band: previous, Item: previous.Items.FirstOrDefault(IsUsableGameItem)))
                        .FirstOrDefault(candidate => candidate.Item is not null) is { Item: { } rescue } target)
                    FocusGameItem(target.Band, rescue);
            }
            left.Children.Add(heading);
            var summary = CreateAchievementSummary(game, false, ArrangeProgress);
            summary.Margin = new Thickness(0, 8, 0, 0);
            left.Children.Add(summary);
            if (summary.Children.OfType<Button>().FirstOrDefault() is { } card)
            {
                summaryCard = card;
                card.SetResourceReference(StyleProperty, "ConsoleKeyboardKey");
                card.Padding = new Thickness(16, 12, 16, 12);
                card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                band.Items.Add(card);
            }
            left.Visibility = Visibility.Collapsed;
            layout.Children.Add(left);
            progressArrange = ArrangeProgress;
        }

        var activity = activityPanel;
        var activityHeading = GameBandHeading("Tu actividad");
        activity.Children.Add(activityHeading);
        var facts = new WrapPanel { Margin = new Thickness(4, 12, 0, 0) };
        var storeSeconds = game.SourceCopies.Where(copy => copy.PlaytimeState is "Available" or "Stale").Sum(copy => copy.PlaytimeSeconds);
        facts.Children.Add(GameFact("Tiempo de juego", GameText(game.PlaytimeLabel, 18)));
        if (_vm.LocalGameActivityById.TryGetValue(game.Id, out var local))
        {
            facts.Children.Add(GameFact("Sesiones", GameText(local.SessionCount.ToString(System.Globalization.CultureInfo.CurrentCulture), 18)));
            facts.Children.Add(GameFact("Tiempo en LauncherLess", GameText(Game.FormatDuration(local.TrackedSeconds), 18)));
        }
        else if (storeSeconds > 0)
            facts.Children.Add(GameFact("Tiempo en las tiendas", GameText(Game.FormatDuration(storeSeconds), 18)));
        else
            facts.Children.Add(GameFact("Sesiones", GameText(LocalizationService.TranslateKey("ActivityNoLocalSessions"), 18)));
        activity.Children.Add(facts);
        layout.Children.Add(activity);
        // until the achievements have loaded the activity has the whole width
        Grid.SetColumnSpan(activity, 3);
        if (hasAchievements) progressArrange?.Invoke(false);

        var section = CreateGameBandSection();
        section.Child = layout;
        page.Children.Add(section);
        _gameBands.Add(band);
    }

    // ---- patch notes and news of a Steam game ----

    private const double GameNewsCardWidth = 320;
    private SteamGameNewsService? _steamGameNews;

    // A Steam game lists what its developers published about it (patch notes and news), before the games like it. Other games have no band.
    private void AddGameNewsBand(StackPanel page, Game game, Func<bool> current, CancellationToken token)
    {
        var copy = game.SourceCopies.FirstOrDefault(item => item.Store == "Steam" && !item.IsRetired && uint.TryParse(item.ExternalId, out _));
        if (copy is null || !uint.TryParse(copy.ExternalId, out var appId)) return;
        if (_mediaPolicySettings.Images.NetworkMode == MediaNetworkMode.Off) return;
        var heading = GameBandHeading("Parches y noticias");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 12, 12, 12) };
        var scroller = CreateGameCarousel(row, GameNewsCardWidth / 1.78 + 28);
        var band = new GameBand("news", heading) { Scroller = scroller };
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(scroller);
        var section = CreateGameBandSection();
        section.Child = content;
        section.Visibility = Visibility.Collapsed;
        page.Children.Add(section);
        _gameBands.Add(band);
        _ = Safe(() => LoadGameNewsAsync(appId, band, row, section, current, token));
    }

    private async Task LoadGameNewsAsync(uint appId, GameBand band, StackPanel row, FrameworkElement section, Func<bool> current, CancellationToken token)
    {
        try
        {
            // a test window carries a handler of its own for the network, so it never reaches Steam
            var service = _steamGameNews ??= new SteamGameNewsService(_offersMediaHandler is null ? null
                : new NewsFeedService(new System.Net.Http.HttpClient(_offersMediaHandler, disposeHandler: false)));
            var articles = await service.GetAsync(appId, LocalizationService.SteamLanguage, token);
            if (!current() || articles.Count == 0) return;
            var pictures = new List<(NewsArticle Article, Image Image)>();
            foreach (var article in articles)
            {
                var card = CreateGameNewsCard(article, GameNewsCardWidth, out var image);
                row.Children.Add(card);
                band.Items.Add(card);
                pictures.Add((article, image));
            }
            section.Visibility = Visibility.Visible;
            if (!NewsImagesAllowed) return;
            // the pictures arrive one by one, as they are downloaded
            await Task.WhenAll(pictures.Where(item => item.Article.ImageUrl is not null && item.Image.Source is null).Select(async item =>
            {
                var path = await GetNewsImageCache().GetOrDownloadAsync(item.Article.ImageUrl, token);
                if (path is null || !current() || LoadLocalBitmap(path, 640) is not { } source) return;
                SetHomeTileCardImage(item.Image, source);
            }));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private Button CreateGameNewsCard(NewsArticle article, double width, out Image image)
    {
        var age = article.AgeLabel(DateTimeOffset.UtcNow);
        var name = LocalizationService.Format("{0}, {1}", article.Title, age);
        var button = RawButton(name, () => OpenConsoleNewsArticle(article.ArticleUrl));
        ConsoleComponents.StyleCardButton(button, true);
        button.Width = width;
        button.Height = width / 1.78;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 16, 0);
        button.BorderThickness = new Thickness(1);
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(button, name);

        var card = new Grid { ClipToBounds = true };
        card.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        var glyph = ControllerIcons.Create("Noticias", 34);
        glyph.Opacity = .5;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        card.Children.Add(glyph);
        image = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        if (NewsImagesAllowed && NewsArticleImage(article, 640) is { } cached) SetHomeTileCardImage(image, cached);
        card.Children.Add(image);
        var foot = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(11, 24, 11, 9), IsHitTestVisible = false,
            Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 0, 0, 0), 0), new(Color.FromArgb(210, 0, 0, 0), .35), new(Color.FromArgb(245, 0, 0, 0), 1)
            }, new Point(0, 0), new Point(0, 1))
        };
        var info = new StackPanel();
        info.Children.Add(new TextBlock
        {
            Text = article.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 40
        });
        info.Children.Add(new TextBlock { Text = age, FontSize = 12, Foreground = Brushes.White, Opacity = .7, Margin = new Thickness(0, 3, 0, 0) });
        foot.Child = info;
        card.Children.Add(foot);
        button.Content = card;
        return button;
    }

    // ---- similar games in the library ----

    private StackPanel? _gameSimilarLibraryRow;
    private TextBlock? _gameSimilarLibraryEmpty;
    private GameBand? _gameSimilarLibraryBand;

    private void AddGameSimilarLibraryBand(StackPanel page, Game game)
    {
        var heading = GameBandHeading("Juegos similares en tu biblioteca");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 12, 12, 12) };
        var scroller = CreateGameCarousel(row, GameShelfCardHeight + 28);
        var empty = GameText(LocalizationService.TranslateKey("SimilarGamesEmpty"), 17, muted: true);
        empty.Margin = new Thickness(4, 8, 0, 0);
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(empty);
        content.Children.Add(scroller);
        var section = CreateGameBandSection();
        section.Child = content;
        page.Children.Add(section);
        _gameSimilarLibraryRow = row;
        _gameSimilarLibraryEmpty = empty;
        _gameSimilarLibraryBand = new GameBand("library", heading) { Scroller = scroller };
        _gameBands.Add(_gameSimilarLibraryBand);
        scroller.Visibility = Visibility.Collapsed;
        PopulateGameSimilarLibrary();
    }

    // The recommendations arrive after the page has been drawn; they fill the band whenever they change.
    private void PopulateGameSimilarLibrary()
    {
        if (_closed || !GamePageActive || _gameSimilarLibraryRow is not { } row || _gameSimilarLibraryBand is not { } band
            || _gameSimilarLibraryEmpty is not { } empty || _vm.SelectedGame?.Id != _detail?.Id) return;
        row.Children.Clear();
        band.Items.Clear();
        foreach (var recommendation in _vm.SimilarGames.ToArray())
        {
            var game = recommendation.Game;
            var card = CreateGameShelfCard(game.Title, game.ArtworkSource, game.Initials, GameShelfCardHeight / 1.42, GameShelfCardHeight,
                recommendation.Reason, () => OpenSimilarLibraryGame(game));
            card.Tag = game.Id;
            row.Children.Add(card);
            band.Items.Add(card);
        }
        var any = band.Items.Count > 0;
        empty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        band.Scroller!.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenSimilarLibraryGame(Game game)
    {
        _detail = game;
        _detailPlayCopyId = null;
        _vm.SelectLibraryGameCommand.Execute(game);
        Render();
    }

    // A cover with its title over the foot, for the shelves of games.
    private Button CreateGameShelfCard(string title, string? artwork, string initials, double width, double height, string description, Action open)
    {
        var button = RawButton(title, open);
        ConsoleComponents.StyleCardButton(button, true);
        button.Width = width;
        button.Height = height;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 16, 0);
        button.BorderThickness = new Thickness(1);
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(button, title);
        AutomationProperties.SetHelpText(button, description);
        var card = new Grid { ClipToBounds = true };
        card.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        var placeholder = RawText(initials, 34);
        placeholder.HorizontalAlignment = HorizontalAlignment.Center;
        placeholder.VerticalAlignment = VerticalAlignment.Center;
        card.Children.Add(placeholder);
        card.Children.Add(new System.Windows.Controls.Image { Source = ResolveArtwork(artwork, 420), Stretch = Stretch.UniformToFill });
        var band = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(10, 22, 10, 9),
            Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 0, 0, 0), 0), new(Color.FromArgb(200, 0, 0, 0), .5), new(Color.FromArgb(240, 0, 0, 0), 1)
            }, new Point(0, 0), new Point(0, 1)),
            Child = new TextBlock
            {
                Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
            }
        };
        card.Children.Add(band);
        button.Content = card;
        return button;
    }

    // ---- offers for similar games ----

    private async void AddGameSimilarOffersBand(StackPanel page, Game game, Func<bool> current, CancellationToken token)
    {
        var heading = GameBandHeading("Ofertas de juegos similares");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 12, 12, 12) };
        var scroller = CreateGameCarousel(row, GameOfferCardWidth / 1.78 + 40);
        var message = GameText(LocalizationService.Translate("Buscando ofertas de juegos parecidos…"), 17, muted: true);
        message.Margin = new Thickness(4, 8, 0, 0);
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(message);
        content.Children.Add(scroller);
        scroller.Visibility = Visibility.Collapsed;
        var section = CreateGameBandSection();
        section.Child = content;
        page.Children.Add(section);
        var band = new GameBand("offers", heading) { Scroller = scroller };
        _gameBands.Add(band);
        try
        {
            await _vm.EnsureControllerOfferCatalogAsync(token);
            if (!current()) return;
            var listings = _vm.ControllerOfferListings;
            var ownedTitles = _vm.Games.Select(item => item.Title).ToArray();
            var metadata = await Task.Run(() => _store.GetMetadataSnapshotAsync(game.Id, token), token);
            if (!current()) return;
            var genres = GameOfferSimilarity.ReadList(metadata.GetValue(GameMetadataField.Genres));
            var companies = GameOfferSimilarity.ReadList(metadata.GetValue(GameMetadataField.Developers))
                .Concat(GameOfferSimilarity.ReadList(metadata.GetValue(GameMetadataField.Publishers))).ToArray();
            var similar = await Task.Run(() => GameOfferSimilarity.Find(game.Title, genres, companies,
                listings.Select(listing => listing.Offer), ownedTitles, DateTimeOffset.UtcNow), token);
            if (!current()) return;
            var byKey = listings.GroupBy(listing => listing.Offer.StableKey, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var item in similar)
            {
                if (!byKey.TryGetValue(item.Offer.StableKey, out var listing)) continue;
                var card = CreateSimilarOfferCard(listing, GameOfferCardWidth);
                row.Children.Add(card);
                band.Items.Add(card);
            }
            message.Text = LocalizationService.Translate("No hay ofertas de juegos parecidos ahora mismo.");
            message.Visibility = band.Items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            scroller.Visibility = band.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (current()) message.Text = LocalizationService.Translate("No hay ofertas de juegos parecidos ahora mismo.");
        }
    }

    private Button CreateSimilarOfferCard(OfferListing listing, double width)
    {
        var offer = listing.Offer;
        var price = offer.CardPriceLabel;
        var oldPrice = offer.OriginalPrice?.ToDisplayString();
        var name = string.Join(" · ", new[] { offer.Title, offer.StoreAndPlatformLabel, StoreDiscountText(offer), price, oldPrice }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        var button = RawButton(name, () => OpenSimilarOffer(offer));
        ConsoleComponents.StyleCardButton(button, true);
        button.Width = width;
        button.Height = width / 1.78;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 16, 0);
        button.BorderThickness = new Thickness(1);
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(button, name);

        button.Content = SimilarOfferArt(listing, width);
        return button;
    }

    // The picture of an offer card: its wide art (or its cover while that is missing) with the title and the price along the foot.
    private Grid SimilarOfferArt(OfferListing listing, double width)
    {
        var offer = listing.Offer;
        var price = offer.CardPriceLabel;
        var oldPrice = offer.OriginalPrice?.ToDisplayString();
        var card = new Grid { ClipToBounds = true };
        card.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        var placeholder = StorePlaceholder(offer.Title, 34);
        card.Children.Add(placeholder);
        var wide = StoreOfferWideImage(listing.HeroImageSources, (int)Math.Clamp(width * 2.4, 640, 1600));
        card.Children.Add(wide);
        var cover = new OfferArtworkImage
        {
            SourceConverter = _images, DecodePixelWidth = 640, Stretch = Stretch.Uniform,
            ExpectedOrientation = OfferArtworkOrientation.PortraitOrSquare, Width = Math.Min(width * .42, 176),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Sources = listing.CoverImageSources
        };
        var fallbackStyle = new Style(typeof(OfferArtworkImage));
        var wideLoaded = new DataTrigger
        {
            Binding = new System.Windows.Data.Binding(nameof(OfferArtworkImage.HasLoadedImage)) { Source = wide }, Value = true
        };
        wideLoaded.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        fallbackStyle.Triggers.Add(wideLoaded);
        cover.Style = fallbackStyle;
        card.Children.Add(cover);

        var foot = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(11, 14, 11, 9),
            Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(0, 0, 0, 0), 0), new(Color.FromArgb(210, 0, 0, 0), .3), new(Color.FromArgb(245, 0, 0, 0), 1)
            }, new Point(0, 0), new Point(0, 1))
        };
        var info = new StackPanel();
        var titleRow = new DockPanel();
        if (CreateOfferStoreLogo(offer.Store, 17) is { } storeLogo)
        {
            DockPanel.SetDock(storeLogo, Dock.Left);
            titleRow.Children.Add(storeLogo);
        }
        var title = new TextBlock
        {
            Text = offer.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = Math.Max(80, width - 56)
        };
        titleRow.Children.Add(title);
        info.Children.Add(titleRow);
        var priceRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        priceRow.Children.Add(new TextBlock { Text = price, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrWhiteSpace(oldPrice))
            priceRow.Children.Add(new TextBlock
            {
                Text = oldPrice, FontSize = 12, Foreground = Brushes.White, Opacity = .65, TextDecorations = TextDecorations.Strikethrough,
                Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
            });
        var discount = new TextBlock { Text = StoreDiscountText(offer), FontSize = 14, FontWeight = FontWeights.Bold, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        discount.SetResourceReference(TextBlock.ForegroundProperty, "OfferDiscountBrush");
        priceRow.Children.Add(discount);
        info.Children.Add(priceRow);
        foot.Child = info;
        card.Children.Add(foot);
        return card;
    }

    private string? _storePendingOfferKey;

    // The offers screen shows the offer in its own page; it opens it as soon as its catalog is loaded.
    private void OpenSimilarOffer(GameOffer offer)
    {
        _storePendingOfferKey = offer.StableKey;
        Go("Ofertas");
    }
}
