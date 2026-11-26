using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public sealed class DesktopNewsView : UserControl, IDisposable
{
    private const double GridGap = 16;
    private const double TargetCardWidth = 316;
    private const int MinColumns = 2;
    private const int MaxColumns = 4;
    private const int CardImageDecodeWidth = 720;
    private const int MaximumRenderedCards = 60;

    private static readonly Brush CardScrimBrush = Freeze(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(72, 0, 0, 0), 0.0),
            new GradientStop(Color.FromArgb(24, 0, 0, 0), 0.30),
            new GradientStop(Color.FromArgb(168, 0, 0, 0), 0.64),
            new GradientStop(Color.FromArgb(238, 0, 0, 0), 1.0)
        }
    });

    private static readonly Brush SourceBadgeBackground = Freeze(new SolidColorBrush(Color.FromArgb(176, 0, 0, 0)));
    private static readonly Brush SummaryTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(220, 220, 220)));

    private readonly MainViewModel _viewModel;
    private readonly string _databasePath;
    private readonly Action<string> _openArticle;
    private readonly Action _openManageFeeds;

    private readonly TextBlock _headerTitle = new() { FontSize = 26, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _headerSubtitle = new() { FontSize = 13, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Button _manageFeedsButton = new();
    private readonly Button _refreshButton = new();

    private readonly WrapPanel _sourceFiltersPanel = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
    private readonly ScrollViewer _cardsScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly Grid _cardsGrid = new() { VerticalAlignment = VerticalAlignment.Top };

    private readonly Border _emptyState = new()
    {
        Visibility = Visibility.Collapsed,
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(28, 42, 28, 42),
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 8, 0, 0)
    };
    private readonly TextBlock _emptyText = new()
    {
        FontSize = 14,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 480,
        Margin = new Thickness(0, 12, 0, 0)
    };
    private readonly Button _emptyManageButton = new() { Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };

    private readonly DispatcherTimer _resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly List<CardVisual> _cards = [];
    private readonly Dictionary<string, string?> _resolvedPagePictures = new(StringComparer.OrdinalIgnoreCase);

    private NewsImageCache? _imageCache;
    private NewsArticlePictureFinder? _pictureFinder;
    private MediaSettingsSnapshot _mediaPolicySettings = MediaSettingsSnapshot.Defaults;
    private CancellationTokenSource? _imageLoadCancellation;
    private string? _selectedFeedFilter;
    private DateTimeOffset _lastAutoRefreshUtc;
    private int _columns = 3;
    private double _cardWidth = 340;
    private double _cardHeight = 192;
    private int _renderGeneration;
    private bool _rebuildQueued;
    private bool _disposed;

    public DesktopNewsView(MainViewModel viewModel, string databasePath, Action<string> openArticle, Action openManageFeeds)
    {
        _viewModel = viewModel;
        _databasePath = databasePath;
        _openArticle = openArticle;
        _openManageFeeds = openManageFeeds;

        BuildLayout();
        ApplyLocalization();

        _manageFeedsButton.Click += (_, _) => _openManageFeeds();
        _emptyManageButton.Click += (_, _) => _openManageFeeds();
        _refreshButton.Click += async (_, _) => await RefreshNewsAsync();
        _cardsScroll.SizeChanged += CardsScroll_SizeChanged;
        _resizeTimer.Tick += ResizeTimer_Tick;

        _viewModel.NewsArticles.CollectionChanged += NewsArticles_CollectionChanged;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.MediaPolicy.Changed += MediaPolicy_Changed;
        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        Loaded += View_Loaded;
    }

    internal int CurrentColumns => _columns;
    internal int VisibleCardCount => _cards.Count;
    internal string? SelectedSourceFilter => _selectedFeedFilter;
    internal bool HasAnyLoadedCardImage => _cards.Any(card => card.Image.Source is not null);
    internal IReadOnlyList<Button> CardButtons => _cards.Select(card => card.Button).ToArray();

    public static (int Columns, double CardWidth, double CardHeight) CalculateGridMetrics(double availableWidth, double gap = GridGap)
    {
        var width = Math.Max(320, availableWidth);
        var columns = Math.Clamp((int)Math.Floor((width + gap) / (TargetCardWidth + gap)), MinColumns, MaxColumns);
        var cardWidth = Math.Max(220, (width - gap * (columns - 1)) / columns);
        var cardHeight = Math.Max(184, Math.Round(cardWidth * 9d / 16d));
        return (columns, cardWidth, cardHeight);
    }

    public async Task OnNavigatedToAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        try
        {
            _mediaPolicySettings = await _viewModel.MediaPolicy.LoadAsync(cancellationToken);
            await _viewModel.LoadNewsConfigurationAsync(cancellationToken);
            if (_disposed) return;
            Render();
            if (!_viewModel.HasNewsFeeds || _viewModel.IsRefreshingNews) return;
            var stale = DateTimeOffset.UtcNow - _lastAutoRefreshUtc > TimeSpan.FromMinutes(15);
            if (!stale && _viewModel.NewsArticles.Count > 0) return;
            _lastAutoRefreshUtc = DateTimeOffset.UtcNow;
            await _viewModel.RefreshNewsAsync(cancellationToken);
        }
        catch (OperationCanceledException) { }
    }

    internal void SetNewsImageCacheForTesting(NewsImageCache cache)
    {
        _imageCache?.Dispose();
        _imageCache = cache;
    }

    private bool NewsImagesAllowed =>
        _mediaPolicySettings.Images is { NetworkMode: not MediaNetworkMode.Off, AllowPersistentDownloads: true };

    private NewsImageCache GetImageCache() =>
        _imageCache ??= new NewsImageCache(NewsImageCache.DefaultFolder(_databasePath));

    private void BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(28, 22, 28, 20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 16) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        StyleActionButton(_manageFeedsButton, primary: false);
        _manageFeedsButton.Margin = new Thickness(0, 0, 8, 0);
        StyleActionButton(_refreshButton, primary: false);
        actions.Children.Add(_manageFeedsButton);
        actions.Children.Add(_refreshButton);
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Add(actions);

        var titleStack = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        _headerSubtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titleStack.Children.Add(_headerTitle);
        titleStack.Children.Add(_headerSubtitle);
        header.Children.Add(titleStack);
        root.Children.Add(header);

        Grid.SetRow(_sourceFiltersPanel, 1);
        root.Children.Add(_sourceFiltersPanel);

        _emptyState.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        _emptyState.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _emptyText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        StyleActionButton(_emptyManageButton, primary: true);
        var emptyStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var emptyIcon = ControllerIcons.Create("Noticias", 42);
        emptyIcon.Opacity = 0.55;
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        emptyIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MutedBrush");
        emptyStack.Children.Add(emptyIcon);
        emptyStack.Children.Add(_emptyText);
        emptyStack.Children.Add(_emptyManageButton);
        _emptyState.Child = emptyStack;

        var contentHost = new Grid();
        contentHost.Children.Add(_cardsGrid);
        contentHost.Children.Add(_emptyState);
        _cardsScroll.Content = contentHost;
        Grid.SetRow(_cardsScroll, 2);
        root.Children.Add(_cardsScroll);

        Content = root;
    }

    private void StyleActionButton(Button button, bool primary)
    {
        button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        button.Padding = new Thickness(14, 7, 14, 7);
        button.MinHeight = 36;
    }

    private void ApplyLocalization()
    {
        _headerTitle.Text = LocalizationService.TranslateKey("NewsHomeHeading");
        var manageText = LocalizationService.TranslateKey("NewsManageFeeds");
        _manageFeedsButton.Content = manageText;
        AutomationProperties.SetName(_manageFeedsButton, manageText);
        _emptyManageButton.Content = manageText;
        AutomationProperties.SetName(_emptyManageButton, manageText);
        var refreshText = LocalizationService.TranslateKey("NewsRefresh");
        _refreshButton.Content = refreshText;
        AutomationProperties.SetName(_refreshButton, refreshText);
        UpdateHeaderState();
    }

    private void UpdateHeaderState()
    {
        _refreshButton.IsEnabled = _viewModel.CanRefreshNews;
        _headerSubtitle.Text = !string.IsNullOrWhiteSpace(_viewModel.NewsStatus)
            ? _viewModel.NewsStatus
            : LocalizationService.TranslateKey("DesktopNewsSubtitle");
    }

    private void View_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateMetrics();
        Render();
    }

    private void CardsScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsLoaded || _disposed || Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 2) return;
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void ResizeTimer_Tick(object? sender, EventArgs e)
    {
        _resizeTimer.Stop();
        if (_disposed) return;
        var previousColumns = _columns;
        var previousHeight = _cardHeight;
        UpdateMetrics();
        if (_columns != previousColumns)
            Render();
        else if (Math.Abs(_cardHeight - previousHeight) > 0.5)
        {
            foreach (var card in _cards) card.Button.Height = _cardHeight;
        }
    }

    private void UpdateMetrics()
    {
        var width = _cardsScroll.ViewportWidth > 0 ? _cardsScroll.ViewportWidth
            : _cardsScroll.ActualWidth > 0 ? _cardsScroll.ActualWidth - 18
            : ActualWidth > 0 ? ActualWidth - 74 : 1040;
        var metrics = CalculateGridMetrics(width);
        _columns = metrics.Columns;
        _cardWidth = metrics.CardWidth;
        _cardHeight = metrics.CardHeight;
    }

    private async Task RefreshNewsAsync()
    {
        if (_disposed || !_viewModel.CanRefreshNews) return;
        _lastAutoRefreshUtc = DateTimeOffset.UtcNow;
        try { await _viewModel.RefreshNewsAsync(); }
        catch (OperationCanceledException) { }
    }

    private void NewsArticles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRender();

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.HasNewsFeeds) or nameof(MainViewModel.IsRefreshingNews)
            or nameof(MainViewModel.CanRefreshNews) or nameof(MainViewModel.NewsStatus) or nameof(MainViewModel.NewsFeedUrlsText))
        {
            QueueRender();
        }
    }

    private void MediaPolicy_Changed(MediaSettingsSnapshot settings)
    {
        _mediaPolicySettings = settings;
        QueueRender();
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e)));
            return;
        }
        ApplyLocalization();
        Render();
    }

    private void QueueRender()
    {
        if (_disposed || _rebuildQueued) return;
        _rebuildQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _rebuildQueued = false;
            if (!_disposed) Render();
        }));
    }

    private IReadOnlyList<string> CurrentNewsFeeds()
    {
        try { return NewsFeedService.ParseFeedUrls(_viewModel.NewsFeedUrlsText); }
        catch (InvalidOperationException) { return []; }
    }

    private void Render()
    {
        if (_disposed) return;
        var generation = ++_renderGeneration;
        CancelPendingImageLoads();
        UpdateHeaderState();
        UpdateMetrics();

        var feeds = CurrentNewsFeeds();
        var allArticles = _viewModel.NewsArticles.ToArray();

        if (_selectedFeedFilter is not null
            && !feeds.Any(feed => string.Equals(NewsFeedService.Normalize(feed), _selectedFeedFilter, StringComparison.OrdinalIgnoreCase))
            && !allArticles.Any(article => string.Equals(article.FeedUrl, _selectedFeedFilter, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedFeedFilter = null;
        }

        BuildSourceFilters(feeds, allArticles);

        var filtered = SelectArticles(allArticles);
        _cards.Clear();
        _cardsGrid.Children.Clear();
        _cardsGrid.RowDefinitions.Clear();
        _cardsGrid.ColumnDefinitions.Clear();

        if (!_viewModel.HasNewsFeeds)
        {
            ShowEmptyState(LocalizationService.TranslateKey("NewsPageNoFeeds"), showManageButton: true);
            return;
        }

        if (filtered.Count == 0)
        {
            var message = _viewModel.IsRefreshingNews
                ? LocalizationService.TranslateKey("NewsLoading")
                : LocalizationService.TranslateKey("NewsNoArticles");
            ShowEmptyState(message, showManageButton: false);
            return;
        }

        _emptyState.Visibility = Visibility.Collapsed;
        _cardsGrid.Visibility = Visibility.Visible;

        for (var col = 0; col < _columns; col++)
        {
            if (col > 0) _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GridGap) });
            _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var rows = (filtered.Count + _columns - 1) / _columns;
        for (var row = 0; row < rows; row++)
        {
            if (row > 0) _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(GridGap) });
            _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < filtered.Count; i++)
        {
            var visual = CreateNewsCard(filtered[i], feeds, now);
            var row = i / _columns;
            var col = i % _columns;
            Grid.SetRow(visual.Button, row * 2);
            Grid.SetColumn(visual.Button, col * 2);
            _cardsGrid.Children.Add(visual.Button);
            _cards.Add(visual);
        }

        LoadCardImages(generation);
    }

    private void ShowEmptyState(string message, bool showManageButton)
    {
        _cardsGrid.Visibility = Visibility.Collapsed;
        _emptyText.Text = message;
        _emptyManageButton.Visibility = showManageButton ? Visibility.Visible : Visibility.Collapsed;
        _emptyState.Visibility = Visibility.Visible;
    }

    private void BuildSourceFilters(IReadOnlyList<string> feeds, IReadOnlyList<NewsArticle> articles)
    {
        _sourceFiltersPanel.Children.Clear();
        if (!_viewModel.HasNewsFeeds || feeds.Count <= 1)
        {
            _sourceFiltersPanel.Visibility = Visibility.Collapsed;
            return;
        }

        _sourceFiltersPanel.Visibility = Visibility.Visible;
        _sourceFiltersPanel.Children.Add(CreateFilterPill(
            LocalizationService.TranslateKey("NewsRowLatest"),
            feedKey: null,
            active: _selectedFeedFilter is null));

        foreach (var feed in feeds)
        {
            var normalized = NewsFeedService.Normalize(feed);
            var label = articles.FirstOrDefault(article => string.Equals(article.FeedUrl, normalized, StringComparison.OrdinalIgnoreCase))?.FeedTitle
                ?? NewsFeedCatalog.DisplayName(feed);
            _sourceFiltersPanel.Children.Add(CreateFilterPill(
                label,
                feedKey: normalized,
                active: string.Equals(_selectedFeedFilter, normalized, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private Button CreateFilterPill(string label, string? feedKey, bool active)
    {
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 6),
            MinHeight = 32,
            FontSize = 12.5,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Cursor = Cursors.Hand
        };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        if (active)
        {
            button.SetResourceReference(Control.BackgroundProperty, "SelectedBrush");
            button.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            button.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
        }
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            if (string.Equals(_selectedFeedFilter, feedKey, StringComparison.OrdinalIgnoreCase)) return;
            _selectedFeedFilter = feedKey;
            _cardsScroll.ScrollToTop();
            Render();
        };
        return button;
    }

    private List<NewsArticle> SelectArticles(IReadOnlyList<NewsArticle> articles)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = new List<NewsArticle>(Math.Min(articles.Count, MaximumRenderedCards));
        foreach (var article in articles)
        {
            if (_selectedFeedFilter is not null
                && !string.Equals(article.FeedUrl, _selectedFeedFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!seen.Add(article.ArticleUrl)) continue;
            selected.Add(article);
            if (selected.Count >= MaximumRenderedCards) break;
        }
        return selected;
    }

    private CardVisual CreateNewsCard(NewsArticle article, IReadOnlyList<string> feeds, DateTimeOffset now)
    {
        var cardButton = new Button
        {
            Height = _cardHeight,
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Tag = article
        };
        cardButton.SetResourceReference(FocusVisualStyleProperty, "KeyboardFocus");
        AutomationProperties.SetName(cardButton, LocalizationService.Format("{0}, {1}", article.Title, article.FeedTitle));
        cardButton.Click += (_, _) => _openArticle(article.ArticleUrl);

        var surface = new Grid { ClipToBounds = true };
        surface.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
                surface.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 8, 8);
        };

        var placeholderTint = new Border { Background = NewsSourceTint(article.FeedTitle, article.FeedUrl, feeds) };
        var placeholderPlate = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16, 0, 16, 36)
        };
        var icon = ControllerIcons.Create("Noticias", 32);
        icon.Opacity = 0.48;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.Stroke = Brushes.White;
        placeholderPlate.Children.Add(icon);
        placeholderPlate.Children.Add(new TextBlock
        {
            Text = article.FeedTitle,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Opacity = 0.86,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 44,
            Margin = new Thickness(0, 8, 0, 0)
        });
        placeholderTint.Child = placeholderPlate;
        surface.Children.Add(placeholderTint);

        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        if (TryLoadCachedArticleImage(article) is { } cached)
        {
            image.Source = cached;
            image.Visibility = Visibility.Visible;
            placeholderPlate.Visibility = Visibility.Collapsed;
        }
        surface.Children.Add(image);

        surface.Children.Add(new Border
        {
            Background = CardScrimBrush,
            IsHitTestVisible = false
        });

        var sourceBadgeText = new TextBlock
        {
            Text = $"{article.FeedTitle} · {article.AgeLabel(now)}",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var sourceBadge = new Border
        {
            Background = SourceBadgeBackground,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(12, 11, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            MaxWidth = 260,
            IsHitTestVisible = false,
            Child = sourceBadgeText
        };
        surface.Children.Add(sourceBadge);

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(14, 0, 14, 12),
            IsHitTestVisible = false
        };
        textStack.Children.Add(new TextBlock
        {
            Text = article.Title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 42
        });
        if (!string.IsNullOrWhiteSpace(article.Summary))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = article.Summary,
                FontSize = 11.5,
                Foreground = SummaryTextBrush,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 32,
                Margin = new Thickness(0, 4, 0, 0)
            });
        }
        surface.Children.Add(textStack);

        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.Name = "CardBorder";
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        borderFactory.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        borderFactory.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        borderFactory.SetValue(UIElement.ClipToBoundsProperty, true);
        var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        borderFactory.AppendChild(presenterFactory);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("AccentBrush"), "CardBorder"));
        template.Triggers.Add(hoverTrigger);
        cardButton.Template = template;
        cardButton.Content = surface;

        return new CardVisual(article, cardButton, image, placeholderPlate);
    }

    private string? KnownPictureUrl(NewsArticle article) =>
        !string.IsNullOrEmpty(article.ImageUrl) ? article.ImageUrl
        : _resolvedPagePictures.TryGetValue(article.ArticleUrl, out var found) ? found : null;

    private ImageSource? TryLoadCachedArticleImage(NewsArticle article)
    {
        if (KnownPictureUrl(article) is not { } url) return null;
        return LoadLocalBitmap(GetImageCache().TryGetCached(url), CardImageDecodeWidth);
    }

    private void LoadCardImages(int generation)
    {
        if (!NewsImagesAllowed || _cards.Count == 0) return;
        var cts = new CancellationTokenSource();
        _imageLoadCancellation = cts;
        var work = _cards.ToArray();
        var downloads = new Dictionary<string, Task<string?>>(StringComparer.OrdinalIgnoreCase);

        bool IsCurrent() => !_disposed && generation == _renderGeneration && !cts.IsCancellationRequested;

        async Task LoadAsync(CardVisual card)
        {
            if (card.Image.Source is not null || !IsCurrent()) return;
            var url = await ResolvePictureUrlAsync(card.Article, cts.Token);
            if (url is null || !IsCurrent()) return;
            if (!downloads.TryGetValue(url, out var download))
                downloads[url] = download = GetImageCache().GetOrDownloadAsync(url, cts.Token);
            var path = await download;
            if (path is null || !IsCurrent()) return;
            var bitmap = await Task.Run(() => LoadLocalBitmap(path, CardImageDecodeWidth), cts.Token);
            if (bitmap is null || !IsCurrent()) return;
            card.Image.Source = bitmap;
            card.Image.Visibility = Visibility.Visible;
            card.PlaceholderPlate.Visibility = Visibility.Collapsed;
        }

        _ = LoadAllAsync();

        async Task LoadAllAsync()
        {
            try { await Task.WhenAll(work.Select(LoadAsync)); }
            catch (OperationCanceledException) { }
        }
    }

    private async Task<string?> ResolvePictureUrlAsync(NewsArticle article, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(article.ImageUrl)) return article.ImageUrl;
        if (_resolvedPagePictures.TryGetValue(article.ArticleUrl, out var known)) return known;
        if (!NewsImagesAllowed || !NewsArticlePictureFinder.CanLookInto(article.ArticleUrl)) return null;
        _pictureFinder ??= new NewsArticlePictureFinder();
        var found = await _pictureFinder.FindAsync(article.ArticleUrl, cancellationToken);
        _resolvedPagePictures[article.ArticleUrl] = found;
        return found;
    }

    private void CancelPendingImageLoads()
    {
        var previous = _imageLoadCancellation;
        _imageLoadCancellation = null;
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private static ImageSource? LoadLocalBitmap(string? path, int decodePixelWidth)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = decodePixelWidth;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is System.IO.IOException or UriFormatException or NotSupportedException
            or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Brush NewsSourceTint(string source, string? feedUrl, IReadOnlyList<string> feeds)
    {
        var index = -1;
        for (var position = 0; position < feeds.Count && index < 0; position++)
        {
            if (feedUrl is not null
                ? string.Equals(NewsFeedService.Normalize(feeds[position]), feedUrl, StringComparison.OrdinalIgnoreCase)
                : string.Equals(NewsFeedCatalog.DisplayName(feeds[position]), source, StringComparison.OrdinalIgnoreCase))
            {
                index = position;
            }
        }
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
            0 => (chroma, second, 0d),
            1 => (second, chroma, 0d),
            2 => (0d, chroma, second),
            3 => (0d, second, chroma),
            4 => (second, 0d, chroma),
            _ => (chroma, 0d, second)
        };
        var match = lightness - chroma / 2;
        return Color.FromRgb((byte)Math.Round((red + match) * 255), (byte)Math.Round((green + match) * 255), (byte)Math.Round((blue + match) * 255));
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _resizeTimer.Stop();
        CancelPendingImageLoads();
        _viewModel.NewsArticles.CollectionChanged -= NewsArticles_CollectionChanged;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.MediaPolicy.Changed -= MediaPolicy_Changed;
        LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        Loaded -= View_Loaded;
        _cardsScroll.SizeChanged -= CardsScroll_SizeChanged;
        _resizeTimer.Tick -= ResizeTimer_Tick;
        _imageCache?.Dispose();
        _imageCache = null;
        _pictureFinder?.Dispose();
        _pictureFinder = null;
    }

    private sealed record CardVisual(NewsArticle Article, Button Button, Image Image, FrameworkElement PlaceholderPlate);
}
