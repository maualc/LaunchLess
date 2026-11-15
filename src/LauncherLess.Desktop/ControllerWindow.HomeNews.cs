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
// highlighted article big with its picture, a row of article cards, and tabs for the sources. Feeds are followed and unfollowed
// from the page. Pictures are only fetched while the media policy allows images, and are kept on disk.
public sealed partial class ControllerWindow
{
    private const int NewsPanelCards = 4;
    private const int NewsPageArticles = 40;
    private const double NewsCardWidth = 420;
    private const double NewsCardHeight = 236;
    private const double NewsCardMinimumHeight = 130;
    private const string NewsFeedKeyboardTag = "news-feed-keyboard";
    private static readonly (string Name, string Url)[] NewsStarterFeeds =
    [
        ("PC Gamer", "https://www.pcgamer.com/rss/"),
        ("Rock Paper Shotgun", "https://www.rockpapershotgun.com/feed"),
        ("PCGamesN", "https://www.pcgamesn.com/mainrss.xml")
    ];

    private NewsImageCache? _newsImages;
    private bool _newsManaging;
    private string _newsSourceFilter = "";
    private int _newsIndex;
    private DateTimeOffset _newsRefreshedAtUtc;
    private int _newsImageGeneration;
    private readonly List<Button> _newsCards = [];
    private readonly List<Image> _newsCardImages = [];
    private IReadOnlyList<NewsArticle> _newsShown = [];
    private TextBlock? _newsSourceText, _newsTitleText, _newsSummaryText, _newsCountText;
    private DispatcherTimer? _newsHeroTimer;
    private string _newsAddress = "https://";
    private TextBox? _newsAddressBox;

    // the news collection is already followed by the window (see its constructor); this only releases what the pages hold
    private void InitializeHomeTiles()
    {
        Closed += (_, _) =>
        {
            _newsHeroTimer?.Stop();
            _activityArtTimer?.Stop();
            _surpriseSpinTimer?.Stop();
            _newsImages?.Dispose();
        };
    }

    private bool NewsImagesAllowed => _mediaPolicySettings.Images is { NetworkMode: not MediaNetworkMode.Off, AllowPersistentDownloads: true };

    private NewsImageCache GetNewsImageCache() =>
        _newsImages ??= new NewsImageCache(NewsImageCache.DefaultFolder(_store.DatabasePath));

    private ImageSource? NewsArticleImage(NewsArticle article, int decodeWidth)
    {
        if (string.IsNullOrEmpty(article.ImageUrl)) return null;
        return LoadLocalBitmap(GetNewsImageCache().TryGetCached(article.ImageUrl), decodeWidth);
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
        _newsSourceFilter = "";
        _newsIndex = 0;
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

    private async Task FollowNewsFeedAsync(string url)
    {
        var address = url.Trim();
        if (!NewsFeedService.TryValidateFeedUrl(address, out var uri)) { _notice.Text = LocalizationService.TranslateKey("NewsFeedInvalid"); return; }
        var feeds = CurrentNewsFeeds().ToList();
        if (feeds.Contains(uri.AbsoluteUri, StringComparer.OrdinalIgnoreCase) || feeds.Contains(address, StringComparer.OrdinalIgnoreCase)) return;
        feeds.Add(address);
        if (await SetNewsFeedsAsync(feeds)) _notice.Text = LocalizationService.FormatKey("NewsFeedNowFollowing", NewsFeedName(address));
    }

    private async Task UnfollowNewsFeedAsync(string url)
    {
        var feeds = CurrentNewsFeeds().Where(feed => !string.Equals(feed, url, StringComparison.OrdinalIgnoreCase)).ToList();
        if (await SetNewsFeedsAsync(feeds)) _notice.Text = LocalizationService.FormatKey("NewsFeedStopped", NewsFeedName(url));
    }

    private static string NewsFeedName(string url)
    {
        var known = NewsStarterFeeds.FirstOrDefault(starter => string.Equals(starter.Url, url, StringComparison.OrdinalIgnoreCase));
        if (known.Name is not null) return known.Name;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? (uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host) : url;
    }

    private void OpenConsoleNewsArticle(string articleUrl)
    {
        if (!NewsFeedService.TryValidateArticleUrl(articleUrl, out var uri)) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { Fail(error); }
    }

    // ---- the panel under the rail ----

    private HomeTileContent BuildNewsTileContent()
    {
        EnsureNewsFresh(force: false);
        var dash = "—";
        if (!_vm.HasNewsFeeds)
        {
            var starters = NewsStarterFeeds.Select(starter => new HomeTileCardSpec(
                starter.Name, LocalizationService.TranslateKey("NewsFeedFollow"), "Noticias", null,
                () => _ = Safe(async () => { await FollowNewsFeedAsync(starter.Url); RefreshHomeTilePanel(); }))).ToArray();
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
            () => OpenConsoleNewsArticle(article.ArticleUrl), article.ImageUrl)).ToArray();
        return new HomeTileContent(LocalizationService.TranslateKey("NewsPanelHeadline"), about, stats, cards);
    }

    // The pictures not on disk yet are fetched one after another and shown as each arrives.
    private void StartNewsTileImages(IReadOnlyList<HomeTileCardSpec> cards)
    {
        if (!NewsImagesAllowed) return;
        var generation = _homeTileGeneration;
        var work = cards.Select((spec, index) => (spec.ImageUrl, Tag: $"home-tile-card:news:{index}"))
            .Where(item => item.ImageUrl is not null && GetNewsImageCache().TryGetCached(item.ImageUrl) is null).ToArray();
        if (work.Length == 0) return;
        _ = Safe(async () =>
        {
            try
            {
                foreach (var (url, tag) in work)
                {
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
        _newsCards.Clear();
        _newsCardImages.Clear();
        var generation = _generation;
        _body.Children.Add(Text(LocalizationService.TranslateKey("HomeTileNewsTitle"), 34));

        var all = _vm.NewsArticles.Take(NewsPageArticles).ToArray();
        var sources = NewsDigest.Sources(all, 5);
        if (_newsSourceFilter.Length > 0 && !sources.Contains(_newsSourceFilter, StringComparer.OrdinalIgnoreCase)) _newsSourceFilter = "";
        _newsShown = _newsSourceFilter.Length == 0 ? all
            : all.Where(article => string.Equals(article.FeedTitle, _newsSourceFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (_newsShown.Count == 0)
        {
            ShowHomePageBackground(null);
            _body.Children.Add(RawText(!_vm.HasNewsFeeds ? LocalizationService.TranslateKey("NewsAddFeeds") : _vm.NewsStatus, 21));
            var empty = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            if (_vm.HasNewsFeeds) empty.Children.Add(CreateNewsRefreshButton());
            empty.Children.Add(CreateNewsManageButton());
            _body.Children.Add(empty);
            FocusNewsTarget(empty.Children[0] as Button, generation);
            return;
        }

        // the headline, its words and the row of cards share the page: a short window gets a smaller headline and smaller cards
        var viewport = LibraryViewportHeight;
        var infoHeight = Math.Clamp(viewport * .34, 150, 250);
        var summaryLines = viewport < 620 ? 2 : 4;
        var info = new StackPanel { MaxWidth = 900, Height = infoHeight, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(4, 4, 0, 10) };
        _newsSourceText = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, Opacity = .85 };
        _newsSourceText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        _newsTitleText = new TextBlock
        {
            FontSize = viewport < 620 ? 34 : 44, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = Math.Max(48, infoHeight - 24 - 14 - summaryLines * 24), Margin = new Thickness(0, 6, 0, 8)
        };
        _newsSummaryText = new TextBlock
        {
            FontSize = 19, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.WordEllipsis, MaxHeight = summaryLines * 25, Opacity = .85
        };
        info.Children.Add(_newsSourceText);
        info.Children.Add(_newsTitleText);
        info.Children.Add(_newsSummaryText);
        _body.Children.Add(info);

        var strip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 6, 6, 10) };
        KeyboardNavigation.SetDirectionalNavigation(strip, KeyboardNavigationMode.Contained);
        var cardHeight = Math.Clamp(viewport - 55 - infoHeight - 14 - 72 - 40, NewsCardMinimumHeight, NewsCardHeight);
        var cardWidth = Math.Round(cardHeight * NewsCardWidth / NewsCardHeight);
        for (var index = 0; index < _newsShown.Count; index++)
        {
            var card = CreateNewsCard(_newsShown[index], index, cardWidth, cardHeight, out var image);
            strip.Children.Add(card);
            _newsCards.Add(card);
            _newsCardImages.Add(image);
        }
        _body.Children.Add(new ScrollViewer
        {
            Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, PanningMode = PanningMode.HorizontalOnly
        });

        var controls = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var names = new List<string> { "" };
        names.AddRange(sources);
        foreach (var name in names)
        {
            var selected = string.Equals(name, _newsSourceFilter, StringComparison.OrdinalIgnoreCase);
            var label = name.Length == 0 ? LocalizationService.TranslateKey("NewsSourcesAll") : name;
            var pill = RawButton(label, () =>
            {
                _newsSourceFilter = name;
                _newsIndex = 0;
                _homePageFocusTag = "news-source:" + name;
                Render();
            });
            pill.Tag = "news-source:" + name;
            pill.FontSize = 19;
            pill.MinHeight = 46;
            if (selected) pill.SetResourceReference(BackgroundProperty, "SelectedBrush");
            controls.Children.Add(pill);
        }
        controls.Children.Add(CreateNewsManageButton());
        controls.Children.Add(CreateNewsRefreshButton());
        _newsCountText = new TextBlock { FontSize = 16, Opacity = .65, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 12) };
        controls.Children.Add(_newsCountText);
        _body.Children.Add(controls);

        _newsIndex = Math.Clamp(_newsIndex, 0, _newsShown.Count - 1);
        ShowNewsArticleText(_newsIndex);
        ScheduleNewsHero(_newsIndex, immediate: true);
        LoadNewsPageImages(generation);

        Button? target = _homePageFocusTag is { } tag
            ? Descendants(_body).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, tag)) : null;
        FocusNewsTarget(target ?? _newsCards[_newsIndex], generation);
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
        return button;
    }

    private Button CreateNewsCard(NewsArticle article, int index, double width, double height, out Image image)
    {
        var card = RawButton(article.Title, () => { _homePageFocusTag = "news-card:" + index; OpenConsoleNewsArticle(article.ArticleUrl); });
        ConsoleComponents.StyleCardButton(card, false);
        card.Tag = "news-card:" + index;
        card.Width = width;
        card.Height = height;
        card.MinHeight = 0;
        card.Padding = new Thickness(0);
        card.Margin = new Thickness(0, 0, 18, 0);
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(card, LocalizationService.Format("{0}, {1}", article.Title, article.FeedTitle));

        var surface = new Grid { Width = width, Height = height, ClipToBounds = true };
        var placeholder = new Border();
        placeholder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        var glyph = ControllerIcons.Create("Noticias", 46);
        glyph.Opacity = .5;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        placeholder.Child = glyph;
        surface.Children.Add(placeholder);
        image = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        if (NewsArticleImage(article, 800) is { } cached) SetHomeTileCardImage(image, cached);
        surface.Children.Add(image);
        surface.Children.Add(new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom, Height = 90, IsHitTestVisible = false,
            Background = new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Color.FromArgb(215, 0, 0, 0), 90)
        });
        surface.Children.Add(new TextBlock
        {
            Text = article.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 40, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12, 0, 12, 10)
        });
        card.Content = surface;
        card.GotKeyboardFocus += (_, _) => NewsCardFocused(index);
        return card;
    }

    private void NewsCardFocused(int index)
    {
        if (index < 0 || index >= _newsShown.Count) return;
        _homePageFocusTag = "news-card:" + index;
        _newsIndex = index;
        ShowNewsArticleText(index);
        ScheduleNewsHero(index, immediate: false);
    }

    private void ShowNewsArticleText(int index)
    {
        if (index < 0 || index >= _newsShown.Count) return;
        var article = _newsShown[index];
        if (_newsSourceText is not null) _newsSourceText.Text = article.FeedTitle.ToUpper(CultureInfo.CurrentCulture) + "  ·  " +article.AgeLabel(DateTimeOffset.UtcNow);
        if (_newsTitleText is not null) _newsTitleText.Text = article.Title;
        if (_newsSummaryText is not null) _newsSummaryText.Text = article.Summary;
        if (_newsCountText is not null) _newsCountText.Text = $"{index + 1} / {_newsShown.Count}";
    }

    // the picture behind follows once the focus rests on an article
    private void ScheduleNewsHero(int index, bool immediate)
    {
        _newsHeroTimer?.Stop();
        void Show()
        {
            if (_closed || _screen != NewsScreen || _newsManaging || index >= _newsShown.Count) return;
            ShowHomePageBackground(NewsArticleImage(_newsShown[index], 1920));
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
        var shown = _newsShown;
        _ = Safe(async () =>
        {
            try
            {
                for (var index = 0; index < shown.Count; index++)
                {
                    var article = shown[index];
                    if (string.IsNullOrEmpty(article.ImageUrl) || GetNewsImageCache().TryGetCached(article.ImageUrl) is not null) continue;
                    var path = await GetNewsImageCache().GetOrDownloadAsync(article.ImageUrl, _discoveryCancellation.Token);
                    if (_closed || generation != _generation || imageGeneration != _newsImageGeneration || _screen != NewsScreen) return;
                    if (path is null || index >= _newsCardImages.Count || LoadLocalBitmap(path, 800) is not { } source) continue;
                    SetHomeTileCardImage(_newsCardImages[index], source);
                    if (index == _newsIndex) ShowHomePageBackground(LoadLocalBitmap(path, 1920));
                }
            }
            catch (OperationCanceledException) { }
        });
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
                yours.Children.Add(CreateNewsFeedCard(NewsFeedName(feed), feed, following: true, () => _ = Safe(async () =>
                {
                    await UnfollowNewsFeedAsync(feed);
                    _homePageFocusTag = null;
                    Render();
                })));
            _body.Children.Add(yours);
        }

        var suggested = NewsStarterFeeds.Where(starter => !feeds.Contains(starter.Url, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (suggested.Length > 0)
        {
            _body.Children.Add(CreateNewsFeedsHeading(LocalizationService.TranslateKey("NewsFeedsSuggested")));
            var panel = new WrapPanel();
            foreach (var starter in suggested)
                panel.Children.Add(CreateNewsFeedCard(starter.Name, starter.Url, following: false, () => _ = Safe(async () =>
                {
                    await FollowNewsFeedAsync(starter.Url);
                    _homePageFocusTag = null;
                    Render();
                })));
            _body.Children.Add(panel);
        }

        _body.Children.Add(CreateNewsFeedsHeading(LocalizationService.TranslateKey("NewsFeedsAdd")));
        _newsAddressBox = new TextBox
        {
            Text = _newsAddress, IsReadOnly = true, FontSize = 22, MinHeight = 52, MinWidth = 560, MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 0, 10), Focusable = false, IsTabStop = false, TextWrapping = TextWrapping.NoWrap
        };
        ConsoleComponents.StyleTextBox(_newsAddressBox, UsesModernConsolePresentation);
        _body.Children.Add(_newsAddressBox);
        var add = new WrapPanel();
        var type = RawButton(LocalizationService.TranslateKey("NewsFeedType"), OpenNewsFeedKeyboard);
        type.Tag = "news-feed-type";
        var paste = RawButton(LocalizationService.TranslateKey("NewsFeedPaste"), () => _ = Safe(PasteNewsFeedAsync));
        paste.Tag = "news-feed-paste";
        var back = RawButton(LocalizationService.TranslateKey("NewsFeedsBack"), CloseNewsFeedsPage);
        back.Tag = "news-feeds-back";
        add.Children.Add(type);
        add.Children.Add(paste);
        add.Children.Add(back);
        _body.Children.Add(add);

        Button? target = _homePageFocusTag is { } tag
            ? Descendants(_body).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, tag)) : null;
        FocusNewsTarget(target ?? Descendants(_body).OfType<Button>().FirstOrDefault(button => button.IsEnabled), generation);
    }

    private TextBlock CreateNewsFeedsHeading(string text) =>
        new() { Text = text.ToUpper(CultureInfo.CurrentCulture), FontSize = 14, FontWeight = FontWeights.SemiBold, Opacity = .65, Margin = new Thickness(2, 16, 0, 6) };

    private Button CreateNewsFeedCard(string name, string url, bool following, Action toggle)
    {
        var card = RawButton(name, toggle);
        card.Tag = "news-feed:" + url;
        card.Width = 330;
        card.MinHeight = 96;
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.Margin = new Thickness(0, 0, 14, 14);
        card.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = name, FontSize = 21, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(new TextBlock { Text = host, FontSize = 14, Opacity = .7, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 6) });
        content.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey(following ? "NewsFeedStopFollowing" : "NewsFeedFollow"), FontSize = 14, FontWeight = FontWeights.SemiBold,
            Opacity = following ? .9 : 1
        });
        card.Content = content;
        AutomationProperties.SetName(card, name + ", " + LocalizationService.TranslateKey(following ? "NewsFeedStopFollowing" : "NewsFeedFollow"));
        return card;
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

    private void OpenNewsFeedKeyboard()
    {
        Dismiss();
        _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        _newsAddress = "https://";
        if (_newsAddressBox is not null) _newsAddressBox.Text = _newsAddress;
        var keyboard = new ConsoleVirtualKeyboard
        {
            Width = Math.Min(900, Math.Max(320, ActualWidth - 80)),
            Margin = new Thickness(0, 0, 0, 58),
            Tag = NewsFeedKeyboardTag
        };
        keyboard.Open(LocalizationService.TranslateKey("NewsFeedKeyboardTitle"), LocalizationService.TranslateKey("NewsFeedKeyboardSubmit"), PlayStationControllerLabels);
        keyboard.TextEntered += text =>
        {
            if (_newsAddress.Length + text.Length > 2048) return;
            _newsAddress += text;
            if (_newsAddressBox is not null) _newsAddressBox.Text = _newsAddress;
        };
        keyboard.BackspaceRequested += () =>
        {
            if (_newsAddress.Length > 0) _newsAddress = _newsAddress[..^1];
            if (_newsAddressBox is not null) _newsAddressBox.Text = _newsAddress;
        };
        keyboard.ClearRequested += () =>
        {
            _newsAddress = "";
            if (_newsAddressBox is not null) _newsAddressBox.Text = _newsAddress;
        };
        keyboard.SubmitRequested += () =>
        {
            var address = _newsAddress;
            Dismiss();
            _ = Safe(async () =>
            {
                await FollowNewsFeedAsync(address);
                _newsAddress = "https://";
                _homePageFocusTag = "news-feed-type";
                Render();
            });
        };
        keyboard.DismissRequested += Dismiss;
        keyboard.LayoutChanged += ScheduleAccessibilityAppearance;
        _modal = keyboard;
        _root.Children.Add(keyboard);
        KeyboardNavigation.SetTabNavigation(keyboard, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(keyboard, KeyboardNavigationMode.Contained);
        ScheduleAccessibilityAppearance();
    }
}
