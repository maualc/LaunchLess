using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private IReadOnlyList<NewsArticle>? _cachedNewsArticles;
    private IReadOnlyList<string> _cachedNewsFeeds = [];

    private async void NewsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var initialArticles = _cachedNewsArticles ?? [];
            var initialFeeds = _cachedNewsFeeds;
            var hasCache = _cachedNewsArticles is not null;

            var dialog = new VisualNewsReaderWindow(
                heading: Loc.T("UiNewsHeading", "News"),
                subtitle: Loc.T("UiNewsSubtitle", "Latest articles from your feeds."),
                articles: initialArticles,
                configuredFeeds: initialFeeds,
                store: library.Store,
                allowFeedManagement: true,
                emptyMessage: hasCache
                    ? "No articles are available right now. Click Manage feeds to select or add RSS/Atom feeds."
                    : "Loading latest articles from your feeds…",
                reloadAsync: token => FetchConfiguredNewsAsync(library.Store, token),
                isEmbedded: UseEmbeddedDesktopSections,
                ownerWindow: this,
                openArticleUrl: url => _ = OpenBrowserAsync(url));

            if (UseEmbeddedDesktopSections)
            {
                EmbedSectionWindow("more", dialog, onCleanup: () => dialog.DeactivateEmbedded());
                if (!hasCache)
                    _ = dialog.RefreshAsync();
                return;
            }

            if (!hasCache)
                _ = dialog.RefreshAsync();

            _gamepadBaseline = true;
            try { await dialog.ShowDialog(this); }
            finally { if (!_closed) _gamesView.Focus(); }
        });
    }

    private async void GameNewsClicked(object? sender, RoutedEventArgs e)
    {
        if (_gamesView.SelectedItem is not LibraryEntry entry || !TryGetNewsAppId(entry, out var appId)) return;
        await RunLibraryOperationAsync(async () =>
        {
            _status.Text = "Loading Steam news…";
            using var reader = new SteamGameNewsService();
            var articles = await reader.GetAsync(appId, LocalizationService.SteamLanguage, _closing.Token);
            _status.Text = $"Steam news refreshed · {articles.Count:N0} articles";
            var dialog = new VisualNewsReaderWindow(
                heading: entry.Title,
                subtitle: "Recent Steam news and announcements.",
                articles: articles,
                configuredFeeds: [],
                store: _session?.Store,
                allowFeedManagement: false,
                emptyMessage: "Steam has no recent news for this game.",
                reloadAsync: null,
                isEmbedded: false,
                ownerWindow: this,
                openArticleUrl: url => _ = OpenBrowserAsync(url));
            _gamepadBaseline = true;
            try { await dialog.ShowDialog(this); }
            finally { if (!_closed) _gamesView.Focus(); }
        });
    }

    private async Task<(IReadOnlyList<NewsArticle> Articles, IReadOnlyList<string> Feeds)> FetchConfiguredNewsAsync(LibraryStore store, CancellationToken ct)
    {
        var saved = await store.GetPreferenceAsync(NewsFeedCatalog.PreferenceKey, ct);
        var feeds = saved is null ? NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode)
            : NewsFeedService.ParseFeedUrls(saved);
        _status.Text = "Loading news…";
        using var reader = new NewsFeedService();
        var articles = await reader.RefreshAsync(feeds, ct);
        _cachedNewsArticles = articles;
        _cachedNewsFeeds = feeds;
        _status.Text = $"News refreshed · {articles.Count:N0} articles";
        return (articles, feeds);
    }

    private static bool TryGetNewsAppId(LibraryEntry entry, out uint appId) =>
        uint.TryParse(entry.SteamAppId ?? entry.SteamMediaId, NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId > 0;

    /// <summary>
    /// 1:1 Windows DesktopNewsView parity: header (26px title + muted subtitle + Manage feeds & Refresh news),
    /// horizontal wrapping source filter pills ("Latest" + per-feed), responsive 2–4 column 16:9 image-overlay cards
    /// with deterministic HSL source gradient fallback + newspaper SVG, 4-stop vertical scrim, top-left floating source badge,
    /// and shared disk+LRU AvaloniaArtworkCache image loading.
    /// </summary>
    private sealed class VisualNewsReaderWindow : Window
    {
        private const double GridGap = 16;
        private const double TargetCardWidth = 316;
        private const int MinColumns = 2;
        private const int MaxColumns = 4;
        private const int MaximumRenderedCards = 60;
        private const int CardImageDecodeWidth = 720;

        private static readonly IBrush CardScrimBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(0x48, 0, 0, 0), 0.00),
                new GradientStop(Color.FromArgb(0x18, 0, 0, 0), 0.30),
                new GradientStop(Color.FromArgb(0xA8, 0, 0, 0), 0.64),
                new GradientStop(Color.FromArgb(0xEE, 0, 0, 0), 1.00)
            ]
        };

        private static readonly IBrush SourceBadgeBackground = new SolidColorBrush(Color.FromArgb(176, 0, 0, 0));
        private static readonly IBrush SummaryTextBrush = new SolidColorBrush(Color.Parse("#DCDCDC"));

        private readonly LibraryStore? _store;
        private readonly Func<CancellationToken, Task<(IReadOnlyList<NewsArticle> Articles, IReadOnlyList<string> Feeds)>>? _reloadAsync;
        private readonly Window? _ownerWindow;
        private readonly Action<string>? _openArticleUrl;
        private readonly bool _allowFeedManagement;
        private readonly bool _isEmbedded;
        private readonly string _defaultSubtitle;
        private readonly string _emptyMessage;
        private readonly TextBlock _subtitleText;
        private readonly Button? _refreshButton;
        private readonly WrapPanel _filterPillsPanel;
        private readonly ScrollViewer _cardsScroll;
        private readonly WrapPanel _cardsWrap;
        private readonly Border _emptyStateCard;
        private readonly TextBlock _emptyStateText;
        private readonly DispatcherTimer _resizeTimer;
        private readonly CancellationTokenSource _closing = new();
        private IReadOnlyList<NewsArticle> _articles;
        private IReadOnlyList<string> _configuredFeeds;
        private string? _selectedFeedKey;
        private double _lastLayoutWidth = -1;
        private bool _refreshing;
        private bool _closed;

        public VisualNewsReaderWindow(
            string heading,
            string subtitle,
            IReadOnlyList<NewsArticle> articles,
            IReadOnlyList<string> configuredFeeds,
            LibraryStore? store,
            bool allowFeedManagement,
            string emptyMessage,
            Func<CancellationToken, Task<(IReadOnlyList<NewsArticle> Articles, IReadOnlyList<string> Feeds)>>? reloadAsync,
            bool isEmbedded,
            Window? ownerWindow = null,
            Action<string>? openArticleUrl = null)
        {
            _articles = articles;
            _configuredFeeds = configuredFeeds;
            _store = store;
            _allowFeedManagement = allowFeedManagement;
            _reloadAsync = reloadAsync;
            _isEmbedded = isEmbedded;
            _ownerWindow = ownerWindow;
            _openArticleUrl = openArticleUrl;
            _defaultSubtitle = subtitle;
            _emptyMessage = emptyMessage;

            Title = heading;
            Width = 1140;
            Height = 760;
            MinWidth = 720;
            MinHeight = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
            this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

            _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _resizeTimer.Tick += (_, _) =>
            {
                _resizeTimer.Stop();
                if (!_closed) RebuildCards();
            };

            // Header: Left (26px SemiBold title + 13px Muted subtitle) | Right (Manage feeds + Refresh news SecondaryButtons)
            _subtitleText = new TextBlock
            {
                Text = subtitle,
                FontSize = 13,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            _subtitleText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var headerLeft = new StackPanel
            {
                Margin = new Thickness(0, 0, 16, 0),
                Children =
                {
                    new TextBlock
                    {
                        Text = heading,
                        FontSize = 26,
                        FontWeight = FontWeight.SemiBold
                    },
                    _subtitleText
                }
            };

            var headerButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (allowFeedManagement && _store is not null)
            {
                var manageBtn = new Button
                {
                    Content = Loc.T("UiNewsManageFeeds", "Manage feeds"),
                    Padding = new Thickness(14, 7),
                    MinHeight = 36,
                    FontWeight = FontWeight.SemiBold
                };
                manageBtn.Click += async (_, _) => await OpenFeedManagerAsync();
                headerButtons.Children.Add(manageBtn);
            }
            if (_reloadAsync is not null)
            {
                _refreshButton = new Button
                {
                    Content = Loc.T("UiNewsRefresh", "Refresh news"),
                    Padding = new Thickness(14, 7),
                    MinHeight = 36,
                    FontWeight = FontWeight.SemiBold
                };
                _refreshButton.Click += async (_, _) => await RefreshAsync();
                headerButtons.Children.Add(_refreshButton);
            }

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(0, 0, 0, 16)
            };
            headerGrid.Children.Add(headerLeft);
            Grid.SetColumn(headerButtons, 1);
            headerGrid.Children.Add(headerButtons);

            // Row 1: Source filter pills ("Latest" + per-feed pills)
            _filterPillsPanel = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 16),
                IsVisible = false
            };

            // Row 2: Responsive 2-4 column 16:9 cards grid + Windows empty state card
            _cardsWrap = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                ItemSpacing = GridGap,
                LineSpacing = GridGap
            };

            _emptyStateText = new TextBlock
            {
                Text = emptyMessage,
                FontSize = 14,
                MaxWidth = 480,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 12, 0, 0)
            };
            _emptyStateText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var emptyStack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    WindowsParityIcons.CreateStrokeBound(this, WindowsParityIcons.News, 42, "MutedBrush", strokeThickness: 1.5, opacity: 0.55),
                    _emptyStateText
                }
            };
            if (allowFeedManagement && _store is not null)
            {
                var emptyManageBtn = new Button
                {
                    Content = Loc.T("UiNewsManageFeeds", "Manage feeds"),
                    Classes = { "accent" },
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Padding = new Thickness(14, 8),
                    Margin = new Thickness(0, 18, 0, 0)
                };
                emptyManageBtn.Click += async (_, _) => await OpenFeedManagerAsync();
                emptyStack.Children.Add(emptyManageBtn);
            }

            _emptyStateCard = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(28, 42),
                Margin = new Thickness(0, 8, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                IsVisible = false,
                Child = emptyStack
            };
            _emptyStateCard[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
            _emptyStateCard[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

            var contentStack = new StackPanel { Children = { _cardsWrap, _emptyStateCard } };
            _cardsScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = contentStack
            };
            _cardsScroll.PropertyChanged += (_, args) =>
            {
                if (args.Property == BoundsProperty && !_closed)
                {
                    var w = _cardsScroll.Bounds.Width;
                    if (w > 100 && Math.Abs(w - _lastLayoutWidth) >= 12)
                    {
                        _resizeTimer.Stop();
                        _resizeTimer.Start();
                    }
                }
            };

            var root = new Grid
            {
                Margin = new Thickness(28, 22, 28, 20),
                RowDefinitions = _isEmbedded
                    ? new RowDefinitions("Auto,Auto,*")
                    : new RowDefinitions("Auto,Auto,*,Auto")
            };
            root.Children.Add(headerGrid);
            Grid.SetRow(_filterPillsPanel, 1);
            root.Children.Add(_filterPillsPanel);
            Grid.SetRow(_cardsScroll, 2);
            root.Children.Add(_cardsScroll);

            if (!_isEmbedded)
            {
                var closeBtn = new Button
                {
                    Content = Loc.T("UiClose", "Close"),
                    IsCancel = true,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    MinWidth = 96,
                    Margin = new Thickness(0, 12, 0, 0)
                };
                closeBtn.Click += (_, _) => Close();
                Grid.SetRow(closeBtn, 3);
                root.Children.Add(closeBtn);
            }

            Content = root;
            RebuildFilterPills();
            RebuildCards();
        }

        internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

        protected override void OnClosed(EventArgs e)
        {
            if (_closed) return;
            _closed = true;
            _resizeTimer.Stop();
            try { _closing.Cancel(); _closing.Dispose(); } catch { }
            base.OnClosed(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !_isEmbedded)
            {
                e.Handled = true;
                Close();
                return;
            }
            base.OnKeyDown(e);
        }

        internal async Task RefreshAsync()
        {
            if (_reloadAsync is null || _refreshing || _closed) return;
            _refreshing = true;
            if (_refreshButton is not null) _refreshButton.IsEnabled = false;
            _subtitleText.Text = "Refreshing news feeds…";
            try
            {
                var (articles, feeds) = await _reloadAsync(_closing.Token);
                if (_closed) return;
                _articles = articles;
                _configuredFeeds = feeds;
                _subtitleText.Text = _defaultSubtitle;
                RebuildFilterPills();
                RebuildCards();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!_closed)
                    _subtitleText.Text = $"Could not refresh news: {ex.Message}";
            }
            finally
            {
                _refreshing = false;
                if (!_closed && _refreshButton is not null)
                    _refreshButton.IsEnabled = true;
            }
        }

        private async Task OpenFeedManagerAsync()
        {
            if (_store is null || _closed) return;
            try
            {
                // When embedded inside LibraryWindow, `this` is a detached Window that was never shown,
                // so calling ShowDialog(this) throws InvalidOperationException. Resolve the real host Window
                // from the attached visual tree (`_cardsScroll`) or the explicit `_ownerWindow`.
                var owner = TopLevel.GetTopLevel(_cardsScroll) as Window
                    ?? _ownerWindow
                    ?? (IsVisible ? this : null);
                var manager = new NewsFeedManagerWindow(_store);
                if (owner is not null && owner.IsVisible)
                    await manager.ShowDialog(owner);
                else
                    manager.Show();
                if (manager.Changed && !_closed)
                    await RefreshAsync();
            }
            catch (Exception ex)
            {
                if (!_closed)
                    _subtitleText.Text = $"Could not open feed manager: {ex.Message}";
            }
        }

        private void RebuildFilterPills()
        {
            _filterPillsPanel.Children.Clear();
            var sources = _articles
                .Select(a => a.FeedTitle)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (sources.Length <= 1)
            {
                _selectedFeedKey = null;
                _filterPillsPanel.IsVisible = false;
                return;
            }

            if (_selectedFeedKey is not null && !sources.Contains(_selectedFeedKey, StringComparer.OrdinalIgnoreCase))
                _selectedFeedKey = null;

            _filterPillsPanel.Children.Add(BuildFilterPill(Loc.T("UiNewsLatest", "Latest"), null));
            foreach (var source in sources)
                _filterPillsPanel.Children.Add(BuildFilterPill(source, source));
            _filterPillsPanel.IsVisible = true;
        }

        private Button BuildFilterPill(string label, string? feedKey)
        {
            var active = string.Equals(_selectedFeedKey, feedKey, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(12, 6),
                Margin = new Thickness(0, 0, 8, 6),
                MinHeight = 32,
                FontSize = 12.5,
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                CornerRadius = new CornerRadius(3),
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            if (active)
            {
                btn[!BackgroundProperty] = this.GetResourceObservable("SelectedBrush").ToBinding();
                btn[!ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                btn[!BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            }
            else
            {
                btn[!BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
                btn[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();
                btn[!BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            }

            btn.Click += (_, _) =>
            {
                if (string.Equals(_selectedFeedKey, feedKey, StringComparison.OrdinalIgnoreCase)) return;
                _selectedFeedKey = feedKey;
                RebuildFilterPills();
                RebuildCards();
            };
            return btn;
        }

        private void RebuildCards()
        {
            if (_closed) return;
            _cardsWrap.Children.Clear();

            var filtered = (string.IsNullOrWhiteSpace(_selectedFeedKey)
                ? _articles
                : _articles.Where(a => string.Equals(a.FeedTitle, _selectedFeedKey, StringComparison.OrdinalIgnoreCase)))
                .Take(MaximumRenderedCards)
                .ToArray();

            if (filtered.Length == 0)
            {
                _cardsWrap.IsVisible = false;
                _emptyStateText.Text = _refreshing
                    ? "Loading latest articles from your feeds…"
                    : _emptyMessage;
                _emptyStateCard.IsVisible = true;
                return;
            }

            _emptyStateCard.IsVisible = false;
            _cardsWrap.IsVisible = true;

            var viewportWidth = _cardsScroll.Bounds.Width > 120
                ? _cardsScroll.Bounds.Width - 18
                : Math.Max(680, Bounds.Width > 120 ? Bounds.Width - 76 : 1120);
            _lastLayoutWidth = _cardsScroll.Bounds.Width;

            var columns = Math.Clamp((int)Math.Floor((viewportWidth + GridGap) / (TargetCardWidth + GridGap)), MinColumns, MaxColumns);
            var cardWidth = Math.Max(220, Math.Floor((viewportWidth - GridGap * (columns - 1)) / columns));
            var cardHeight = Math.Max(184, Math.Round(cardWidth * 9.0 / 16.0));
            var now = DateTimeOffset.UtcNow;

            foreach (var article in filtered)
                _cardsWrap.Children.Add(BuildArticleCard(article, cardWidth, cardHeight, now));
        }

        private Control BuildArticleCard(NewsArticle article, double width, double height, DateTimeOffset now)
        {
            var tintBrush = NewsSourceTint(article.FeedTitle, article.FeedUrl, _configuredFeeds);

            var placeholderStack = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 16, 36),
                Spacing = 8,
                IsHitTestVisible = false,
                Children =
                {
                    WindowsParityIcons.CreateStroke(WindowsParityIcons.News, 32, Brushes.White, strokeThickness: 1.6, opacity: 0.48),
                    new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(article.FeedTitle) ? "News" : article.FeedTitle,
                        FontSize = 17,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brushes.White,
                        Opacity = 0.86,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            var placeholderPlate = new Border
            {
                Background = tintBrush,
                IsHitTestVisible = false,
                Child = placeholderStack
            };

            var image = new Image
            {
                Stretch = Stretch.UniformToFill,
                IsHitTestVisible = false
            };

            if (!string.IsNullOrWhiteSpace(article.ImageUrl)
                && Uri.TryCreate(article.ImageUrl, UriKind.Absolute, out var imgUri)
                && imgUri.Scheme == Uri.UriSchemeHttps)
            {
                AvaloniaArtworkCache.LoadIntoImage(image, [imgUri.AbsoluteUri], CardImageDecodeWidth, loaded =>
                {
                    if (loaded && !_closed)
                        placeholderPlate.IsVisible = false;
                }, _closing.Token);
            }

            var ageText = article.AgeLabel(now);
            var badgeLabel = string.IsNullOrWhiteSpace(ageText)
                ? article.FeedTitle
                : $"{article.FeedTitle} · {ageText}";

            var sourceBadge = new Border
            {
                Background = SourceBadgeBackground,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 3),
                Margin = new Thickness(12, 11, 12, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                MaxWidth = Math.Min(260, width - 24),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = badgeLabel,
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };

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
                FontWeight = FontWeight.SemiBold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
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
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxHeight = 32,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }

            var surface = new Grid
            {
                Children =
                {
                    placeholderPlate,
                    image,
                    new Border { Background = CardScrimBrush, IsHitTestVisible = false },
                    sourceBadge,
                    textStack
                }
            };

            var innerClip = new Border
            {
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = surface
            };

            var cardBorder = new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = innerClip
            };
            cardBorder[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
            cardBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

            cardBorder.PointerEntered += (_, _) =>
                cardBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
            cardBorder.PointerExited += (_, _) =>
                cardBorder[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

            if (NewsFeedService.TryValidateArticleUrl(article.ArticleUrl, out var validatedUri) && validatedUri is not null)
            {
                var uri = validatedUri;
                cardBorder.PointerPressed += async (_, args) =>
                {
                    if (!args.GetCurrentPoint(cardBorder).Properties.IsLeftButtonPressed) return;
                    if (_openArticleUrl is not null)
                    {
                        _openArticleUrl(uri.AbsoluteUri);
                        return;
                    }
                    if (!await Launcher.LaunchUriAsync(uri) && !_closed)
                        _subtitleText.Text = "Could not open the system browser.";
                };
            }

            return cardBorder;
        }

        private static IBrush NewsSourceTint(string source, string? feedUrl, IReadOnlyList<string> feeds)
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
            if (index >= 0)
            {
                hue = (210 + index * 137.5) % 360;
            }
            else
            {
                var hash = 17;
                unchecked
                {
                    foreach (var letter in (source ?? "").ToLowerInvariant())
                        hash = hash * 31 + letter;
                }
                hue = Math.Abs(hash % 360);
            }

            return new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(HslColor(hue, 0.42, 0.27), 0.0),
                    new GradientStop(HslColor((hue + 28) % 360, 0.46, 0.14), 1.0)
                ]
            };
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
            return Color.FromRgb(
                (byte)Math.Round((red + match) * 255),
                (byte)Math.Round((green + match) * 255),
                (byte)Math.Round((blue + match) * 255));
        }
    }
}
