using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

// News: the latest headlines of the feeds the profile follows. A panel under the rail shows a few of them; the page shows the
// article in focus at the top and rows of article cards under it: the latest of every feed first, then one row per followed
// website. Two rows show at a time. Feeds are followed and unfollowed from a page of their own, with the sources of the language
// in use at hand, each with the logo of its site (its initial on the colour of the source until the logo arrives, or when pictures
// may not be fetched). Pictures are only fetched while the media policy allows images, and are kept on disk.
public sealed partial class ControllerWindow
{
    private const int NewsPanelCards = 4;
    private const int NewsStarterCards = 3;
    private const int NewsLatestRowArticles = 20;
    private const int NewsFeedRowArticles = 12;
    private const int NewsRowsShown = 2;
    private const double NewsEdge = 72;
    private const double NewsCardGap = 14;
    private const string NewsFeedKeyboardTag = "news-feed-keyboard";

    private NewsImageCache? _newsImages;
    private NewsArticlePictureFinder? _newsPictureFinder;
    // the picture that the page of an article names (null: it names none), by the address of the article
    private readonly Dictionary<string, string?> _newsPagePictures = new(StringComparer.OrdinalIgnoreCase);
    private bool _newsManaging;
    private DateTimeOffset _newsRefreshedAtUtc;
    private int _newsImageGeneration;
    private readonly ConsoleCardRows _newsRows = new();
    private readonly Dictionary<Button, (NewsArticle Article, Image Image)> _newsCards = [];
    private TextBlock? _newsSourceText, _newsTitleText, _newsSummaryText;
    private Button? _newsManageButton, _newsRefreshButton;
    private FrameworkElement? _newsRowsHost;
    private string? _newsLastCardTag;
    private DispatcherTimer? _newsHeroTimer;
    private bool _newsFollowActive;
    private long _newsFollowUntil;
    private string _newsAddress = "https://";
    private TextBox? _newsAddressBox;
    // the logo found for each site (by its home page), so a page drawn again shows it at once
    private readonly Dictionary<string, string> _newsSiteIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _newsFeedIconHosts = new(StringComparer.OrdinalIgnoreCase);

    // the news collection is already followed by the window (see its constructor); this only releases what the pages hold
    private void InitializeHomeTiles()
    {
        InitializeActivityPage();
        Closed += (_, _) =>
        {
            _newsHeroTimer?.Stop();
            StopNewsFollow();
            _activityArtTimer?.Stop();
            CancelSurpriseSpin();
            _newsImages?.Dispose();
            _newsPictureFinder?.Dispose();
        };
    }

    private bool NewsImagesAllowed => _mediaPolicySettings.Images is { NetworkMode: not MediaNetworkMode.Off, AllowPersistentDownloads: true };

    private NewsImageCache GetNewsImageCache() =>
        _newsImages ??= new NewsImageCache(NewsImageCache.DefaultFolder(_store.DatabasePath));

    // The address of an article's picture: the feed's, else the one its page names once that was asked for.
    private string? NewsPictureUrl(NewsArticle article) =>
        !string.IsNullOrEmpty(article.ImageUrl) ? article.ImageUrl
        : _newsPagePictures.TryGetValue(article.ArticleUrl, out var found) ? found : null;

    private ImageSource? NewsArticleImage(NewsArticle article, int decodeWidth)
    {
        if (NewsPictureUrl(article) is not { } url) return null;
        return LoadLocalBitmap(GetNewsImageCache().TryGetCached(url), decodeWidth);
    }

    // Many feeds carry no pictures: the article's page says which one it is shown with. That is asked for once per article, and only
    // while pictures may be downloaded at all.
    private async Task<string?> ResolveNewsPictureAsync(string articleUrl, string? imageUrl, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(imageUrl)) return imageUrl;
        if (_newsPagePictures.TryGetValue(articleUrl, out var known)) return known;
        if (!NewsImagesAllowed || !NewsArticlePictureFinder.CanLookInto(articleUrl)) return null;
        _newsPictureFinder ??= new NewsArticlePictureFinder();
        var found = await _newsPictureFinder.FindAsync(articleUrl, cancellationToken);
        _newsPagePictures[articleUrl] = found;
        return found;
    }

    // Each source has a colour of its own for the articles that come without a picture: the sources that are followed take
    // hues far apart from one another (by their place in the list), any other one takes a hue from its name.
    private Brush NewsSourceTint(string source, string? feedUrl = null)
    {
        var feeds = CurrentNewsFeeds();
        var index = -1;
        for (var position = 0; position < feeds.Count && index < 0; position++)
            if (feedUrl is not null ? string.Equals(NewsFeedService.Normalize(feeds[position]), feedUrl, StringComparison.OrdinalIgnoreCase)
                : string.Equals(NewsFeedCatalog.DisplayName(feeds[position]), source, StringComparison.OrdinalIgnoreCase)) index = position;
        double hue;
        if (index >= 0) hue = (210 + index * 137.5) % 360;
        else
        {
            var hash = 17;
            unchecked { foreach (var letter in source.ToLowerInvariant()) hash = hash * 31 + letter; }
            hue = Math.Abs(hash % 360);
        }
        var brush = new LinearGradientBrush(HslColor(hue, .42, .27), HslColor((hue + 28) % 360, .46, .14), 45);
        brush.Freeze();
        return brush;
    }

    private static Color HslColor(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var section = hue / 60;
        var second = chroma * (1 - Math.Abs(section % 2 - 1));
        var (red, green, blue) = (int)section switch
        {
            0 => (chroma, second, 0d), 1 => (second, chroma, 0d), 2 => (0d, chroma, second),
            3 => (0d, second, chroma), 4 => (second, 0d, chroma), _ => (chroma, 0d, second)
        };
        var match = lightness - chroma / 2;
        return Color.FromRgb((byte)Math.Round((red + match) * 255), (byte)Math.Round((green + match) * 255), (byte)Math.Round((blue + match) * 255));
    }

    private void NewsArticles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OnNewsChanged));
            return;
        }
        OnNewsChanged();
    }

    // the feeds were read (or changed) while Console shows something that follows them
    private void OnNewsChanged()
    {
        if (_closed || _modal is not null) return;
        if (_screen == "Inicio" && _detail is null) RefreshHomeTilePanel();
        else if (_screen == NewsScreen && !_newsManaging && _detail is null) Render();
    }

    private void PrepareNewsPage()
    {
        _notice.Text = "";
        _newsManaging = false;
        _newsLastCardTag = null;
        _homePageFocusTag = null;
        EnsureNewsFresh(force: false);
    }

    private void EnsureNewsFresh(bool force)
    {
        _ = Safe(async () =>
        {
            try
            {
                await _vm.LoadNewsConfigurationAsync(_discoveryCancellation.Token);
                if (!_vm.HasNewsFeeds || _vm.IsRefreshingNews) return;
                var stale = DateTimeOffset.UtcNow - _newsRefreshedAtUtc > TimeSpan.FromMinutes(15);
                if (!force && !stale && _vm.NewsArticles.Count > 0) return;
                _newsRefreshedAtUtc = DateTimeOffset.UtcNow;
                await _vm.RefreshNewsAsync(_discoveryCancellation.Token);
            }
            catch (OperationCanceledException) { }
        });
    }

    private IReadOnlyList<string> CurrentNewsFeeds()
    {
        try { return NewsFeedService.ParseFeedUrls(_vm.NewsFeedUrlsText); }
        catch (InvalidOperationException) { return []; }
    }

    private async Task<bool> SetNewsFeedsAsync(IEnumerable<string> urls)
    {
        try
        {
            await _vm.SetNewsFeedsAsync(urls, _discoveryCancellation.Token);
            _newsRefreshedAtUtc = DateTimeOffset.UtcNow;
            return true;
        }
        catch (InvalidOperationException error) { _notice.Text = error.Message; return false; }
        catch (OperationCanceledException) { return false; }
    }

    private static string NewsFeedName(string url) => NewsFeedCatalog.DisplayName(url);

    private async Task<bool> FollowNewsFeedAsync(string url)
    {
        var address = url.Trim();
        if (!NewsFeedService.TryValidateFeedUrl(address, out var uri)) { _notice.Text = LocalizationService.TranslateKey("NewsFeedInvalid"); return false; }
        var feeds = CurrentNewsFeeds().ToList();
        if (feeds.Contains(uri.AbsoluteUri, StringComparer.OrdinalIgnoreCase) || feeds.Contains(address, StringComparer.OrdinalIgnoreCase)) return true;
        feeds.Add(address);
        if (!await SetNewsFeedsAsync(feeds)) return false;
        _notice.Text = LocalizationService.FormatKey("NewsFeedNowFollowing", NewsFeedName(address));
        return true;
    }

    // A source of the catalog is only unfollowed (it goes back to the suggestions); an address the person added is removed.
    private async Task UnfollowNewsFeedAsync(string url)
    {
        var feeds = CurrentNewsFeeds().Where(feed => !string.Equals(feed, url, StringComparison.OrdinalIgnoreCase)).ToList();
        if (await SetNewsFeedsAsync(feeds))
            _notice.Text = LocalizationService.FormatKey(NewsFeedCatalog.Find(url) is null ? "NewsFeedRemoved" : "NewsFeedStopped", NewsFeedName(url));
    }

    private void OpenConsoleNewsArticle(string articleUrl)
    {
        if (!NewsFeedService.TryValidateArticleUrl(articleUrl, out var uri)) return;
        // the article opens in a tab of the Console browser, not in the system browser
        OpenControllerBrowserAddress(uri);
    }

    // ---- the panel under the rail ----

    private HomeTileContent BuildNewsTileContent()
    {
        EnsureNewsFresh(force: false);
        var dash = "—";
        if (!_vm.HasNewsFeeds)
        {
            var starters = NewsFeedCatalog.For(LocalizationService.CurrentCode)
                .Where(source => source.Group != NewsFeedGroup.Official).Take(NewsStarterCards)
                .Select(source => new HomeTileCardSpec(
                    source.Name, LocalizationService.TranslateKey("NewsFeedFollow"), "Noticias", null,
                    () => _ = Safe(async () => { await FollowNewsFeedAsync(source.Url); RefreshHomeTilePanel(); }))).ToArray();
            return new HomeTileContent(LocalizationService.TranslateKey("NewsPanelHeadlineStarters"),
                LocalizationService.TranslateKey("NewsPanelAboutStarters"), [], starters);
        }
        var articles = _vm.NewsArticles.ToArray();
        if (articles.Length == 0)
            return new HomeTileContent(LocalizationService.TranslateKey("NewsPanelHeadlineNone"), _vm.NewsStatus, [], []);

        var now = DateTimeOffset.UtcNow;
        var today = NewsDigest.CountSince(articles, now, TimeSpan.FromHours(24));
        var week = NewsDigest.CountSince(articles, now, TimeSpan.FromDays(7));
        var sources = articles.Select(article => article.FeedTitle).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var newest = NewsDigest.Newest(articles);
        string Count(int count) => count == 0 ? LocalizationService.TranslateKey("NewsStatNothing")
            : count == 1 ? LocalizationService.TranslateKey("NewsStatOneArticle")
            : LocalizationService.FormatKey("NewsStatArticles", count);
        var stats = new List<(string Value, string Label)>
        {
            (Count(today), LocalizationService.TranslateKey("NewsStatToday")),
            (Count(week), LocalizationService.TranslateKey("NewsStatWeek")),
            (sources.ToString(CultureInfo.CurrentCulture), LocalizationService.TranslateKey("NewsStatSources")),
            (newest is { } latest ? new NewsArticle("", "", "", "", latest).AgeLabel(now) : dash, LocalizationService.TranslateKey("NewsStatLatest"))
        };
        var about = LocalizationService.FormatKey(sources == 1 ? "NewsPanelAboutOne" : "NewsPanelAboutMany", sources);
        var cards = NewsDigest.Pick(articles, NewsPanelCards).Select(article => new HomeTileCardSpec(
            article.Title, article.FeedTitle, "Noticias", () => NewsArticleImage(article, 800),
            () => OpenConsoleNewsArticle(article.ArticleUrl), NewsPictureUrl(article), article.ArticleUrl)).ToArray();
        return new HomeTileContent(LocalizationService.TranslateKey("NewsPanelHeadline"), about, stats, cards);
    }

    // The pictures not on disk yet are fetched one after another and shown as each arrives.
    private void StartNewsTileImages(IReadOnlyList<HomeTileCardSpec> cards)
    {
        if (!NewsImagesAllowed) return;
        var generation = _homeTileGeneration;
        // the cards without a picture address yet ask the page of their article
        var work = cards.Select((spec, index) => (spec.ImageUrl, spec.PageUrl, Tag: $"home-tile-card:news:{index}"))
            .Where(item => item.ImageUrl is null ? item.PageUrl is not null : GetNewsImageCache().TryGetCached(item.ImageUrl) is null).ToArray();
        if (work.Length == 0) return;
        _ = Safe(async () =>
        {
            try
            {
                foreach (var (imageUrl, pageUrl, tag) in work)
                {
                    var url = await ResolveNewsPictureAsync(pageUrl ?? "", imageUrl, _discoveryCancellation.Token);
                    if (_closed || generation != _homeTileGeneration) return;
                    if (url is null) continue;
                    var path = await GetNewsImageCache().GetOrDownloadAsync(url, _discoveryCancellation.Token);
                    if (_closed || generation != _homeTileGeneration) return;
                    if (path is not null && _homeTileCardImages.TryGetValue(tag, out var image) && LoadLocalBitmap(path, 800) is { } source)
                        SetHomeTileCardImage(image, source);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    // ---- the page ----

    private void RenderNewsPage()
    {
        if (_newsManaging) { RenderNewsFeedsPage(); return; }
        _newsHeroTimer?.Stop();
        StopNewsFollow();
        _newsRows.Clear();
        _newsCards.Clear();
        _newsManageButton = _newsRefreshButton = null;
        _newsSourceText = _newsTitleText = _newsSummaryText = null;
        var generation = _generation;

        // the rows: the latest of every feed, then the articles of each feed that is followed
        var articles = _vm.NewsArticles.ToArray();
        var definitions = new List<(string Key, string Title, IReadOnlyList<NewsArticle> Articles)>();
        var newest = articles.OrderByDescending(article => article.PublishedAtUtc.HasValue).ThenByDescending(article => article.PublishedAtUtc).Take(NewsLatestRowArticles).ToArray();
        if (newest.Length > 0) definitions.Add(("latest", LocalizationService.TranslateKey("NewsRowLatest"), newest));
        foreach (var feed in CurrentNewsFeeds())
        {
            var address = NewsFeedService.Normalize(feed);
            var own = articles.Where(article => string.Equals(article.FeedUrl, address, StringComparison.OrdinalIgnoreCase)).Take(NewsFeedRowArticles).ToArray();
            if (own.Length > 0) definitions.Add(("feed:" + address, NewsFeedCatalog.DisplayName(feed), own));
        }

        var viewport = LibraryViewportHeight;
        var pageWidth = Math.Max(480, (_bodyScroll.ViewportWidth > 0 ? _bodyScroll.ViewportWidth : Width - 80) - FocusOutlineClearance * 2);
        var headerHeight = Math.Clamp(viewport * .34, 150, 250);
        var page = new Grid { Height = viewport, Width = pageWidth, HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true };
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(headerHeight) });
        var rowsHeight = viewport - headerHeight - 8;
        page.RowDefinitions.Add(new RowDefinition { Height = new GridLength(rowsHeight) });

        // the header: the article in focus at the left, the buttons at the right
        var header = new Grid { Margin = new Thickness(NewsEdge, 6, NewsEdge, 0), ClipToBounds = true };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var summaryLines = headerHeight < 190 ? 2 : 3;
        var info = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, MaxWidth = Math.Max(420, pageWidth * .6) };
        _newsSourceText = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, Opacity = .85 };
        _newsSourceText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        _newsTitleText = new TextBlock
        {
            FontSize = headerHeight < 190 ? 30 : 40, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = Math.Max(44, headerHeight - 22 - 8 - summaryLines * 24 - 12), Margin = new Thickness(0, 4, 0, 6)
        };
        _newsSummaryText = new TextBlock { FontSize = 18, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.WordEllipsis, MaxHeight = summaryLines * 24, Opacity = .85 };
        info.Children.Add(_newsSourceText);
        info.Children.Add(_newsTitleText);
        info.Children.Add(_newsSummaryText);
        header.Children.Add(info);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        Grid.SetColumn(actions, 1);
        _newsManageButton = CreateNewsManageButton();
        _newsRefreshButton = CreateNewsRefreshButton();
        actions.Children.Add(_newsManageButton);
        actions.Children.Add(_newsRefreshButton);
        header.Children.Add(actions);
        page.Children.Add(header);

        if (definitions.Count == 0)
        {
            // nothing to show: the reason, and the buttons to follow a feed or read again
            ShowHomePageBackground(null);
            _newsTitleText.Text = !_vm.HasNewsFeeds ? LocalizationService.TranslateKey("NewsPageNoFeeds") : _vm.NewsStatus;
            _newsTitleText.FontSize = 26;
            _body.Children.Add(page);
            FocusNewsTarget(_vm.HasNewsFeeds ? _newsRefreshButton : _newsManageButton, generation);
            return;
        }

        const double headingHeight = 28;
        // two rows show in full, and the heading and the top of the cards of the third peek in from below
        var cardHeight = ConsoleCardRows.CardHeightFor(rowsHeight, NewsRowsShown, headingHeight, 0, 92, 230);
        var cardWidth = Math.Round(cardHeight * 16 / 9);
        _newsRows.Pitch = ConsoleCardRows.PitchFor(cardHeight, headingHeight, 0);
        _newsRows.ItemPitch = cardWidth + NewsCardGap;
        _newsRows.Edge = NewsEdge;
        _newsRows.Gap = NewsCardGap;
        _newsRows.RowsShown = NewsRowsShown;
        _newsRows.EstimatedWidth = pageWidth;
        _newsRows.HostWidth = () => _newsRowsHost?.ActualWidth ?? 0;
        _newsRows.MotionEnabled = () => MotionEnabled;
        _newsRows.Follow = BeginNewsFollow;

        var rowsHost = new Grid { ClipToBounds = true };
        Grid.SetRow(rowsHost, 1);
        _newsRowsHost = rowsHost;
        var rowsCanvas = new Canvas { RenderTransform = _newsRows.PageShift };
        rowsHost.Children.Add(rowsCanvas);
        page.Children.Add(rowsHost);
        _newsRows.AddBottomFade(rowsHost, Math.Min(80, _newsRows.Pitch * .3));

        Button? firstCard = null, restoredCard = null;
        for (var rowIndex = 0; rowIndex < definitions.Count; rowIndex++)
        {
            var (key, title, rowArticles) = definitions[rowIndex];
            var view = _newsRows.AddRow(key, title);
            var rowPanel = new StackPanel { Width = pageWidth };
            Canvas.SetTop(rowPanel, rowIndex * _newsRows.Pitch + 4);
            rowPanel.Children.Add(new TextBlock
            {
                Text = title, FontSize = 21, FontWeight = FontWeights.SemiBold, Height = headingHeight,
                Margin = new Thickness(NewsEdge + 6, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis
            });
            var strip = new StackPanel { Orientation = Orientation.Horizontal, RenderTransform = view.Shift };
            var lane = new Canvas { Height = cardHeight + ConsoleCardRows.LaneClearance };
            Canvas.SetLeft(strip, NewsEdge);
            Canvas.SetTop(strip, 4);
            lane.Children.Add(strip);
            _newsRows.AddEdgeFades(lane, view, pageWidth, lane.Height);
            rowPanel.Children.Add(lane);
            rowsCanvas.Children.Add(rowPanel);
            foreach (var article in rowArticles)
            {
                var card = CreateNewsCard(article, cardWidth, cardHeight, out var image);
                card.Tag = $"news-card:{key}:{view.Cards.Count}";
                _newsRows.Add(view, card);
                _newsCards[card] = (article, image);
                strip.Children.Add(card);
                firstCard ??= card;
                if (_homePageFocusTag is not null && Equals(card.Tag, _homePageFocusTag)) restoredCard = card;
            }
        }
        page.PreviewMouseWheel += (sender, e) =>
        {
            if (System.Windows.Input.Keyboard.FocusedElement is Button focused && _newsRows.TryGet(focused, out _))
                MoveNewsFocus(focused, e.Delta < 0 ? ControllerAction.Down : ControllerAction.Up);
            e.Handled = true;
        };
        _body.Children.Add(page);

        var target = restoredCard ?? firstCard!;
        _newsRows.TryGet(target, out var at);
        _newsRows.ScrollTo(at.Row, at.Column, animate: false);
        _newsRows.RefreshAllEdges();
        ShowNewsArticle(_newsCards[target].Article);
        ScheduleNewsHero(_newsCards[target].Article, immediate: true);
        LoadNewsPageImages(generation);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _modal is not null || _screen != NewsScreen || generation != _generation) return;
            if (_homePageFocusTag is "news-manage" or "news-refresh") { (_homePageFocusTag == "news-manage" ? _newsManageButton : _newsRefreshButton)?.Focus(); return; }
            target.Focus();
            _newsRows.ScrollTo(at.Row, at.Column, animate: false);
            _newsRows.RefreshAllEdges();
        }));
    }

    private void FocusNewsTarget(Button? target, int generation)
    {
        if (target is null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _modal is not null || _screen != NewsScreen || generation != _generation) return;
            target.Focus();
            BringConsoleFocusIntoView(target);
        }));
    }

    private Button CreateNewsManageButton()
    {
        var button = Button(LocalizationService.TranslateKey("NewsManageFeeds"), () =>
        {
            _newsManaging = true;
            _homePageFocusTag = null;
            Render();
        }, translate: false);
        button.Tag = "news-manage";
        button.FontSize = 19;
        button.MinHeight = 46;
        button.Margin = new Thickness(0, 0, 10, 0);
        button.GotKeyboardFocus += (_, _) => _homePageFocusTag = "news-manage";
        return button;
    }

    private Button CreateNewsRefreshButton()
    {
        var button = Button(LocalizationService.TranslateKey("NewsRefresh"), () =>
        {
            _homePageFocusTag = "news-refresh";
            EnsureNewsFresh(force: true);
            _notice.Text = LocalizationService.TranslateKey("NewsLoading");
        }, translate: false);
        button.Tag = "news-refresh";
        button.FontSize = 19;
        button.MinHeight = 46;
        button.Margin = new Thickness(0);
        button.GotKeyboardFocus += (_, _) => _homePageFocusTag = "news-refresh";
        return button;
    }

    private Button CreateNewsCard(NewsArticle article, double width, double height, out Image image)
    {
        var card = RawButton(article.Title, () => OpenConsoleNewsArticle(article.ArticleUrl));
        ConsoleComponents.StyleCardButton(card, false);
        card.Width = width;
        card.Height = height;
        card.MinHeight = 0;
        card.Padding = new Thickness(0);
        card.Margin = new Thickness(0, 0, NewsCardGap, 0);
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Stretch;
        // the row slides by itself: nothing may scroll the page to a card
        card.RequestBringIntoView += (_, e) => e.Handled = true;
        AutomationProperties.SetName(card, LocalizationService.Format("{0}, {1}", article.Title, article.FeedTitle));

        var surface = new Grid { Width = width, Height = height, ClipToBounds = true };
        // without a picture the card shows the name of its source on the colour of that source
        var placeholder = new Border { Background = NewsSourceTint(article.FeedTitle, article.FeedUrl) };
        var glyph = ControllerIcons.Create("Noticias", 34);
        glyph.Opacity = .5;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        var plate = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 22) };
        plate.Children.Add(glyph);
        plate.Children.Add(new TextBlock
        {
            Text = article.FeedTitle, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, Opacity = .88, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 52, MaxWidth = Math.Max(80, width - 28), Margin = new Thickness(0, 8, 0, 0)
        });
        placeholder.Child = plate;
        surface.Children.Add(placeholder);
        image = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        if (NewsArticleImage(article, 800) is { } cached) SetHomeTileCardImage(image, cached);
        surface.Children.Add(image);
        surface.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Height = Math.Min(height, 92), IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(215, 0, 0, 0), 90)
        });
        surface.Children.Add(new TextBlock
        {
            Text = article.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 38, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 10, 8)
        });
        card.Content = ConsoleComponents.Raise(surface);
        card.GotKeyboardFocus += (_, _) => NewsCardFocused(card);
        return card;
    }

    private void NewsCardFocused(Button card)
    {
        if (!_newsCards.TryGetValue(card, out var entry) || !_newsRows.TryGet(card, out var at)) return;
        _homePageFocusTag = _newsLastCardTag = card.Tag as string;
        _newsRows.ScrollTo(at.Row, at.Column, animate: true);
        ShowNewsArticle(entry.Article);
        ScheduleNewsHero(entry.Article, immediate: false);
    }

    private void ShowNewsArticle(NewsArticle article)
    {
        if (_newsSourceText is not null) _newsSourceText.Text = article.FeedTitle.ToUpper(CultureInfo.CurrentCulture) + "  ·  " + article.AgeLabel(DateTimeOffset.UtcNow);
        if (_newsTitleText is not null) _newsTitleText.Text = article.Title;
        if (_newsSummaryText is not null) _newsSummaryText.Text = article.Summary;
    }

    // the picture behind follows once the focus rests on an article
    private void ScheduleNewsHero(NewsArticle article, bool immediate)
    {
        _newsHeroTimer?.Stop();
        void Show()
        {
            if (_closed || _screen != NewsScreen || _newsManaging) return;
            ShowHomePageBackground(NewsArticleImage(article, 1920));
        }
        if (immediate) { Show(); return; }
        var timer = _newsHeroTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        timer.Tick += (_, _) => { timer.Stop(); if (ReferenceEquals(_newsHeroTimer, timer)) Show(); };
        timer.Start();
    }

    private void LoadNewsPageImages(int generation)
    {
        if (!NewsImagesAllowed) return;
        var imageGeneration = ++_newsImageGeneration;
        var work = _newsCards.Values.ToArray();
        // an article often sits on the page twice (in the latest and in the row of its source): its picture is fetched once
        var downloads = new Dictionary<string, Task<string?>>(StringComparer.OrdinalIgnoreCase);
        bool Current() => !_closed && generation == _generation && imageGeneration == _newsImageGeneration && _screen == NewsScreen;

        async Task Load((NewsArticle Article, Image Image) entry)
        {
            var (article, image) = entry;
            if (image.Source is not null) return;
            var url = await ResolveNewsPictureAsync(article.ArticleUrl, article.ImageUrl, _discoveryCancellation.Token);
            if (url is null || !Current()) return;
            if (!downloads.TryGetValue(url, out var download))
                downloads[url] = download = GetNewsImageCache().GetOrDownloadAsync(url, _discoveryCancellation.Token);
            var path = await download;
            if (path is null || !Current() || LoadLocalBitmap(path, 800) is not { } source) return;
            SetHomeTileCardImage(image, source);
            // the picture behind the page, when it is the article in focus
            if (System.Windows.Input.Keyboard.FocusedElement is Button focused && _newsCards.TryGetValue(focused, out var current) && NewsPictureUrl(current.Article) == url)
                ShowHomePageBackground(LoadLocalBitmap(path, 1920));
        }

        _ = Safe(async () =>
        {
            try { await Task.WhenAll(work.Select(Load)); }
            catch (OperationCanceledException) { }
        });
    }

    // ---- moving through the rows ----

    private bool HandleNewsInput(FrameworkElement? focused, ControllerAction action)
    {
        if (_screen != NewsScreen || _detail is not null || _newsManaging || focused is not Button button) return false;
        if (action is not (ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)) return false;
        if (_newsRows.TryGet(button, out _))
        {
            MoveNewsFocus(button, action);
            return true;
        }
        if (!ReferenceEquals(button, _newsManageButton) && !ReferenceEquals(button, _newsRefreshButton)) return false;
        switch (action)
        {
            case ControllerAction.Left: _newsManageButton?.Focus(); break;
            case ControllerAction.Right: _newsRefreshButton?.Focus(); break;
            case ControllerAction.Down:
                // back to the article the focus left
                (_newsRows.Find(_newsLastCardTag) ?? _newsRows.Rows.FirstOrDefault()?.Cards.FirstOrDefault())?.Focus();
                break;
        }
        return true;
    }

    // up from the first row goes to the buttons of the header, not to the bar of sections: this page does not show it
    private void MoveNewsFocus(Button card, ControllerAction action)
    {
        if (_newsRows.Move(card, action) == ConsoleCardMove.UpOutOfTop) (_newsManageButton ?? _newsRefreshButton)?.Focus();
    }

    // The focus frame sits on its own layer, so it has to follow the rows while they slide.
    private void BeginNewsFollow(int milliseconds)
    {
        _newsFollowUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * milliseconds / 1000;
        if (_newsFollowActive) return;
        _newsFollowActive = true;
        CompositionTarget.Rendering += NewsFollow_Rendering;
    }

    private void NewsFollow_Rendering(object? sender, EventArgs e)
    {
        if (_closed || _screen != NewsScreen) { StopNewsFollow(); return; }
        UpdateConsoleFocus(animateTransition: false);
        if (Stopwatch.GetTimestamp() >= _newsFollowUntil) StopNewsFollow();
    }

    private void StopNewsFollow()
    {
        if (!_newsFollowActive) return;
        CompositionTarget.Rendering -= NewsFollow_Rendering;
        _newsFollowActive = false;
    }

    // ---- the feeds ----

    private void CloseNewsFeedsPage()
    {
        _newsManaging = false;
        _homePageFocusTag = "news-manage";
        Render();
    }

    private void RenderNewsFeedsPage()
    {
        ShowHomePageBackground(null);
        _newsAddressBox = null;
        _newsFeedIconHosts.Clear();
        var generation = _generation;
        var feeds = CurrentNewsFeeds();
        _body.Children.Add(Text(LocalizationService.TranslateKey("NewsFeedsTitle"), 34));
        _body.Children.Add(RawText(feeds.Count == 0
            ? LocalizationService.TranslateKey("NewsFeedsNone")
            : LocalizationService.FormatKey(feeds.Count == 1 ? "NewsFeedsOne" : "NewsFeedsMany", feeds.Count), 19));

        if (feeds.Count > 0)
        {
            _body.Children.Add(CreateNewsFeedsHeading(LocalizationService.FormatKey("NewsFeedsYours", feeds.Count)));
            var yours = new WrapPanel();
            foreach (var feed in feeds)
                yours.Children.Add(CreateNewsFeedCard(feed, following: true, () => _ = Safe(async () =>
                {
                    await UnfollowNewsFeedAsync(feed);
                    _homePageFocusTag = null;
                    Render();
                })));
            _body.Children.Add(yours);
        }

        // the sources of the language in use that are not followed: media and esports first, then the official ones
        var suggested = NewsFeedCatalog.For(LocalizationService.CurrentCode)
            .Where(source => !feeds.Contains(source.Url, StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (var (official, headingKey) in new[] { (false, "NewsFeedsSuggested"), (true, "NewsFeedsOfficial") })
        {
            var group = suggested.Where(source => (source.Group == NewsFeedGroup.Official) == official).ToArray();
            if (group.Length == 0) continue;
            _body.Children.Add(CreateNewsFeedsHeading(LocalizationService.TranslateKey(headingKey)));
            var panel = new WrapPanel();
            foreach (var source in group)
                panel.Children.Add(CreateNewsFeedCard(source.Url, following: false, () => _ = Safe(async () =>
                {
                    await FollowNewsFeedAsync(source.Url);
                    _homePageFocusTag = null;
                    Render();
                })));
            _body.Children.Add(panel);
        }

        // the field of the address: pressing it opens the keyboard (the pad's keys or the desk keyboard type into it)
        _body.Children.Add(CreateNewsFeedsHeading(LocalizationService.TranslateKey("NewsFeedsAdd")));
        var add = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var type = RawButton(LocalizationService.TranslateKey("NewsFeedType"), OpenNewsFeedKeyboard);
        type.Tag = "news-feed-type";
        type.Width = 560;
        type.MinHeight = 56;
        type.Margin = new Thickness(0, 0, 14, 0);
        type.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        type.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        var placeholder = new Grid();
        placeholder.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        placeholder.ColumnDefinitions.Add(new ColumnDefinition());
        placeholder.Children.Add(new TextBlock { Text = "https://", FontSize = 22, VerticalAlignment = VerticalAlignment.Center });
        var prompt = new TextBlock { Text = LocalizationService.TranslateKey("NewsFeedType"), FontSize = 17, Opacity = .55, Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(prompt, 1);
        placeholder.Children.Add(prompt);
        type.Content = placeholder;
        AutomationProperties.SetName(type, LocalizationService.TranslateKey("NewsFeedType"));
        var paste = RawButton(LocalizationService.TranslateKey("NewsFeedPaste"), () => _ = Safe(PasteNewsFeedAsync));
        paste.Tag = "news-feed-paste";
        add.Children.Add(type);
        add.Children.Add(paste);
        _body.Children.Add(add);
        LoadNewsFeedIcons(generation);

        Button? target = _homePageFocusTag is { } tag
            ? Descendants(_body).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, tag)) : null;
        FocusNewsTarget(target ?? Descendants(_body).OfType<Button>().FirstOrDefault(button => button.IsEnabled), generation);
    }

    private TextBlock CreateNewsFeedsHeading(string text) =>
        new() { Text = text.ToUpper(CultureInfo.CurrentCulture), FontSize = 14, FontWeight = FontWeights.SemiBold, Opacity = .65, Margin = new Thickness(2, 16, 0, 6) };

    private static string NewsGroupLabel(NewsFeedGroup group) => LocalizationService.TranslateKey(group switch
    {
        NewsFeedGroup.Official => "NewsGroupOfficial",
        NewsFeedGroup.Esports => "NewsGroupEsports",
        _ => "NewsGroupMedia"
    });

    private Button CreateNewsFeedCard(string url, bool following, Action toggle)
    {
        var name = NewsFeedCatalog.DisplayName(url);
        var known = NewsFeedCatalog.Find(url);
        var card = RawButton(name, toggle);
        card.Tag = "news-feed:" + url;
        card.Width = 330;
        card.MinHeight = 96;
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.Margin = new Thickness(0, 0, 14, 14);
        card.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        // a source of the catalog says what kind it is; any other says where it comes from, and is removed rather than unfollowed
        var detail = known is not null ? NewsGroupLabel(known.Group)
            : Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
        var action = LocalizationService.TranslateKey(!following ? "NewsFeedFollow" : known is null ? "NewsFeedRemove" : "NewsFeedStopFollowing");
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.Children.Add(CreateNewsFeedIcon(url, name));
        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new TextBlock { Text = name, FontSize = 21, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(new TextBlock { Text = detail, FontSize = 14, Opacity = .7, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 6) });
        content.Children.Add(new TextBlock { Text = action, FontSize = 14, FontWeight = FontWeights.SemiBold, Opacity = following ? .9 : 1 });
        Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        card.Content = layout;
        AutomationProperties.SetName(card, name + ", " + action);
        return card;
    }

    // The logo of a feed: its site's own when it is known, else the initial of its name on the colour of the source.
    private Border CreateNewsFeedIcon(string url, string name)
    {
        var host = new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        var site = NewsFeedCatalog.SiteOf(url)?.AbsoluteUri;
        if (site is not null && _newsSiteIcons.TryGetValue(site, out var path) && LoadLocalBitmap(path, 128) is { } logo) ShowNewsFeedLogo(host, logo);
        else
        {
            host.Background = NewsSourceTint(name, NewsFeedService.Normalize(url));
            var initial = name.FirstOrDefault(char.IsLetterOrDigit);
            host.Child = new TextBlock
            {
                Text = initial == default ? "?" : char.ToUpper(initial, CultureInfo.CurrentCulture).ToString(), FontSize = 24, FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            if (site is not null) _newsFeedIconHosts[url] = host;
        }
        return host;
    }

    // (on white: most logos are drawn for a light page, and a dark one would vanish on the cards)
    private static void ShowNewsFeedLogo(Border host, ImageSource logo)
    {
        host.Background = Brushes.White;
        host.Child = new Border { CornerRadius = host.CornerRadius, Background = new ImageBrush(logo) { Stretch = Stretch.Uniform } };
    }

    // The logos not found yet are looked for on the home page of each site, one site after another, and shown as each arrives.
    private void LoadNewsFeedIcons(int generation)
    {
        if (!NewsImagesAllowed || _newsFeedIconHosts.Count == 0) return;
        var work = _newsFeedIconHosts.ToArray();
        bool Current() => !_closed && generation == _generation && _screen == NewsScreen && _newsManaging;
        _ = Safe(async () =>
        {
            try
            {
                foreach (var (url, host) in work)
                {
                    if (NewsFeedCatalog.SiteOf(url) is not { } site) continue;
                    if (!_newsSiteIcons.TryGetValue(site.AbsoluteUri, out var path))
                    {
                        _newsPictureFinder ??= new NewsArticlePictureFinder();
                        foreach (var candidate in await _newsPictureFinder.FindSiteIconsAsync(site, _discoveryCancellation.Token))
                            if (await GetNewsImageCache().GetOrDownloadAsync(candidate, _discoveryCancellation.Token) is { } found) { path = found; break; }
                        if (path is null) continue;
                        _newsSiteIcons[site.AbsoluteUri] = path;
                    }
                    if (!Current()) return;
                    if (LoadLocalBitmap(path, 128) is { } logo) ShowNewsFeedLogo(host, logo);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task PasteNewsFeedAsync()
    {
        string text;
        try { text = Clipboard.GetText().Trim(); }
        catch (System.Runtime.InteropServices.ExternalException) { text = ""; }
        if (text.Length == 0) { _notice.Text = LocalizationService.TranslateKey("NewsFeedClipboardEmpty"); return; }
        await FollowNewsFeedAsync(text);
        _homePageFocusTag = null;
        Render();
    }

    private void SetNewsAddress(string address)
    {
        _newsAddress = address.Length > 2048 ? address[..2048] : address;
        if (_newsAddressBox is null) return;
        _newsAddressBox.Text = _newsAddress;
        _newsAddressBox.CaretIndex = _newsAddress.Length;
        _newsAddressBox.ScrollToEnd();
    }

    // The keyboard shows the address it types above its keys: the field of the page sits under it.
    private void OpenNewsFeedKeyboard()
    {
        DismissAllModals();
        _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        _newsAddressBox = new TextBox
        {
            IsReadOnly = true, FontSize = 24, MinHeight = 56, Focusable = false, IsTabStop = false, TextWrapping = TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ConsoleComponents.StyleTextBox(_newsAddressBox, UsesModernConsolePresentation);
        AutomationProperties.SetName(_newsAddressBox, LocalizationService.TranslateKey("NewsFeedKeyboardTitle"));
        SetNewsAddress("https://");
        var keyboard = new ConsoleVirtualKeyboard
        {
            Width = Math.Min(900, Math.Max(320, ActualWidth - 80)),
            Margin = new Thickness(0, 0, 0, 58),
            Tag = NewsFeedKeyboardTag,
            Focusable = true
        };
        keyboard.Open(LocalizationService.TranslateKey("NewsFeedKeyboardTitle"), LocalizationService.TranslateKey("NewsFeedKeyboardSubmit"), PlayStationControllerLabels);
        keyboard.SetField(_newsAddressBox);
        keyboard.TextEntered += TypeNewsAddress;
        keyboard.BackspaceRequested += EraseNewsAddress;
        keyboard.ClearRequested += () => SetNewsAddress("");
        keyboard.SubmitRequested += SubmitNewsFeedKeyboard;
        keyboard.DismissRequested += Dismiss;
        keyboard.LayoutChanged += ScheduleAccessibilityAppearance;
        _modal = keyboard;
        _root.Children.Add(keyboard);
        _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(keyboard, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(keyboard, KeyboardNavigationMode.Contained);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && ReferenceEquals(_modal, keyboard)) keyboard.Focus();
        }));
        ScheduleAccessibilityAppearance();
    }

    private void TypeNewsAddress(string text)
    {
        var printable = string.Concat(text.Where(character => !char.IsControl(character)));
        if (printable.Length > 0 && _newsAddress.Length + printable.Length <= 2048) SetNewsAddress(_newsAddress + printable);
    }

    private void EraseNewsAddress()
    {
        if (_newsAddress.Length > 0) SetNewsAddress(_newsAddress[..^1]);
    }

    // An address that is not a valid one keeps the keyboard open, so it can be put right.
    private void SubmitNewsFeedKeyboard()
    {
        var address = _newsAddress.Trim();
        if (!NewsFeedService.TryValidateFeedUrl(address, out _))
        {
            _notice.Text = LocalizationService.TranslateKey("NewsFeedInvalid");
            return;
        }
        Dismiss();
        _ = Safe(async () =>
        {
            await FollowNewsFeedAsync(address);
            _homePageFocusTag = "news-feed-type";
            Render();
        });
    }

    private bool HandleNewsFeedKeyboardKey(KeyEventArgs e)
    {
        if (_modal is not ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag } keyboard) return false;
        switch (e.Key)
        {
            case Key.Escape:
                Dismiss();
                e.Handled = true;
                return true;
            case Key.Back:
                EraseNewsAddress();
                e.Handled = true;
                return true;
            case Key.V when System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control:
                string clipboard;
                try { clipboard = Clipboard.GetText().Trim(); }
                catch (System.Runtime.InteropServices.ExternalException) { clipboard = ""; }
                TypeNewsAddress(clipboard);
                e.Handled = true;
                return true;
            case Key.Enter:
                SubmitNewsFeedKeyboard();
                e.Handled = true;
                return true;
            case Key.Up:
            case Key.Down:
            case Key.Left:
            case Key.Right:
                var action = e.Key switch
                {
                    Key.Up => ControllerAction.Up,
                    Key.Down => ControllerAction.Down,
                    Key.Left => ControllerAction.Left,
                    _ => ControllerAction.Right
                };
                if (keyboard.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search)))
                {
                    e.Handled = true;
                    return true;
                }
                return false;
            default:
                return false;
        }
    }
}
