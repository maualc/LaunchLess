using System.Collections.Concurrent;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private async void NewsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } library) return;
        await RunLibraryOperationAsync(async () =>
        {
            var ct = _closing.Token;
            var articles = await FetchConfiguredNewsAsync(library.Store, ct);
            _status.Text = $"News refreshed · {articles.Count:N0} articles";
            await ShowVisualNewsAsync("Gaming news", articles, library.Store, allowFeedManagement: true,
                emptyMessage: "No articles are available right now. Click Manage Feeds to select or add RSS/Atom feeds.");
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
            await ShowVisualNewsAsync(entry.Title, articles, _session?.Store, allowFeedManagement: false,
                emptyMessage: "Steam has no recent news for this game.");
        });
    }

    private async Task<IReadOnlyList<NewsArticle>> FetchConfiguredNewsAsync(LibraryStore store, CancellationToken ct)
    {
        var saved = await store.GetPreferenceAsync(NewsFeedCatalog.PreferenceKey, ct);
        var feeds = saved is null ? NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode)
            : NewsFeedService.ParseFeedUrls(saved);
        _status.Text = "Loading news…";
        using var reader = new NewsFeedService();
        return await reader.RefreshAsync(feeds, ct);
    }

    private async Task ShowVisualNewsAsync(
        string heading,
        IReadOnlyList<NewsArticle> articles,
        LibraryStore? store,
        bool allowFeedManagement,
        string emptyMessage)
    {
        var dialog = new VisualNewsReaderWindow(
            heading,
            articles,
            store,
            allowFeedManagement,
            emptyMessage,
            store is not null && allowFeedManagement ? ct => FetchConfiguredNewsAsync(store, ct) : null);
        if (UseEmbeddedDesktopSections && allowFeedManagement)
        {
            EmbedSectionWindow("more", dialog);
            return;
        }
        _gamepadBaseline = true;
        try { await dialog.ShowDialog(this); }
        finally { if (!_closed) _gamesView.Focus(); }
    }

    private static bool TryGetNewsAppId(LibraryEntry entry, out uint appId) =>
        uint.TryParse(entry.SteamAppId ?? entry.SteamMediaId, NumberStyles.None, CultureInfo.InvariantCulture, out appId) && appId > 0;

    private sealed class VisualNewsReaderWindow : Window
    {
        private static readonly HttpClient ThumbHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
        private readonly LibraryStore? _store;
        private readonly Func<CancellationToken, Task<IReadOnlyList<NewsArticle>>>? _reloadAsync;
        private readonly string _emptyMessage;
        private readonly ComboBox _sourceFilter;
        private readonly TextBox _searchBox;
        private readonly StackPanel _cardsHost;
        private readonly TextBlock _statusText;
        private readonly ConcurrentDictionary<string, Bitmap?> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _thumbGate = new(4, 4);
        private readonly CancellationTokenSource _closing = new();
        private IReadOnlyList<NewsArticle> _articles;
        private bool _closed;

        public VisualNewsReaderWindow(
            string heading,
            IReadOnlyList<NewsArticle> articles,
            LibraryStore? store,
            bool allowFeedManagement,
            string emptyMessage,
            Func<CancellationToken, Task<IReadOnlyList<NewsArticle>>>? reloadAsync)
        {
            _articles = articles;
            _store = store;
            _reloadAsync = reloadAsync;
            _emptyMessage = emptyMessage;

            Title = "News";
            Width = 960;
            Height = 680;
            MinWidth = 640;
            MinHeight = 460;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
            this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

            _sourceFilter = new ComboBox { MinWidth = 170 };
            _sourceFilter.SelectionChanged += (_, _) => RebuildCards();
            _searchBox = new TextBox { PlaceholderText = "Filter headlines or summary…", MinWidth = 220 };
            _searchBox.TextChanged += (_, _) => RebuildCards();
            _cardsHost = new StackPanel { Spacing = 10 };
            _statusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var topBar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 12
            };
            topBar.Children.Add(new TextBlock { Text = heading, FontSize = 24, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });

            var topButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (allowFeedManagement && _store is not null)
            {
                var manageBtn = new Button { Content = "Manage Feeds", Classes = { "accent" } };
                manageBtn.Click += async (_, _) => await OpenFeedManagerAsync();
                topButtons.Children.Add(manageBtn);
            }
            if (_reloadAsync is not null)
            {
                var refreshBtn = new Button { Content = "Refresh" };
                refreshBtn.Click += async (_, _) => await ReloadArticlesAsync();
                topButtons.Children.Add(refreshBtn);
            }
            Grid.SetColumn(topButtons, 1);
            topBar.Children.Add(topButtons);

            var filterBar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 10
            };
            filterBar.Children.Add(_sourceFilter);
            Grid.SetColumn(_searchBox, 1);
            filterBar.Children.Add(_searchBox);

            var closeBtn = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 96 };
            closeBtn.Click += (_, _) => Close();
            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
            footer.Children.Add(_statusText);
            Grid.SetColumn(closeBtn, 1);
            footer.Children.Add(closeBtn);

            var root = new Grid
            {
                Margin = new Thickness(20),
                RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
                RowSpacing = 12
            };
            root.Children.Add(topBar);
            Grid.SetRow(filterBar, 1);
            root.Children.Add(filterBar);
            var scroll = new ScrollViewer { Content = _cardsHost };
            Grid.SetRow(scroll, 2);
            root.Children.Add(scroll);
            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            Content = root;
            PopulateSources();
            RebuildCards();
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            _closing.Cancel();
            _closing.Dispose();
            foreach (var bmp in _thumbCache.Values) bmp?.Dispose();
            _thumbCache.Clear();
            _thumbGate.Dispose();
            base.OnClosed(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
            base.OnKeyDown(e);
        }

        private async Task OpenFeedManagerAsync()
        {
            if (_store is null) return;
            var manager = new NewsFeedManagerWindow(_store);
            await manager.ShowDialog(this);
            if (manager.Changed && !_closed)
                await ReloadArticlesAsync();
        }

        private async Task ReloadArticlesAsync()
        {
            if (_reloadAsync is null || _closed) return;
            _statusText.Text = "Refreshing news feeds…";
            try
            {
                _articles = await _reloadAsync(_closing.Token);
                if (_closed) return;
                PopulateSources();
                RebuildCards();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!_closed) _statusText.Text = $"Could not refresh news: {ex.Message}";
            }
        }

        private void PopulateSources()
        {
            var sources = new List<string> { "All sources" };
            sources.AddRange(_articles.Select(a => a.FeedTitle)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
            _sourceFilter.ItemsSource = sources;
            _sourceFilter.SelectedIndex = 0;
        }

        private void RebuildCards()
        {
            _cardsHost.Children.Clear();
            var selectedSource = _sourceFilter.SelectedIndex > 0 ? _sourceFilter.SelectedItem as string : null;
            var search = _searchBox.Text?.Trim();

            var filtered = _articles.Where(a =>
                (string.IsNullOrWhiteSpace(selectedSource) || string.Equals(a.FeedTitle, selectedSource, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(search)
                    || a.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                    || a.Summary.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                    || a.FeedTitle.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
                .ToArray();

            if (filtered.Length == 0)
            {
                var empty = new TextBlock
                {
                    Text = _emptyMessage,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(8, 24)
                };
                empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
                _cardsHost.Children.Add(empty);
                _statusText.Text = "0 articles displayed.";
                return;
            }

            foreach (var article in filtered)
                _cardsHost.Children.Add(BuildArticleCard(article));
            _statusText.Text = $"Showing {filtered.Length:N0} of {_articles.Count:N0} articles.";
        }

        private Control BuildArticleCard(NewsArticle article)
        {
            var card = new Border
            {
                Classes = { "card" },
                Padding = new Thickness(12)
            };

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("168,*,Auto"),
                ColumnSpacing = 14
            };

            var image = new Image { Stretch = Stretch.UniformToFill };
            var fallbackBadge = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(article.FeedTitle) ? "NEWS" : article.FeedTitle,
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(6)
            };
            fallbackBadge[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var thumbBorder = new Border
            {
                Width = 168,
                Height = 96,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = new Grid { Children = { fallbackBadge, image } }
            };
            thumbBorder[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
            grid.Children.Add(thumbBorder);

            if (!string.IsNullOrWhiteSpace(article.ImageUrl))
            {
                _ = LoadThumbnailAsync(article.ImageUrl, bitmap =>
                {
                    if (bitmap is not null)
                    {
                        image.Source = bitmap;
                        fallbackBadge.IsVisible = false;
                    }
                });
            }

            var sourcePill = new Border
            {
                Classes = { "pill" },
                Padding = new Thickness(8, 2),
                Child = new TextBlock { Text = article.FeedTitle, FontSize = 11, FontWeight = FontWeight.SemiBold }
            };
            var dateLabel = new TextBlock
            {
                Text = article.PublishedLabel,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            dateLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

            var metaRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 4, Children = { sourcePill, dateLabel } };
            var body = new StackPanel
            {
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    metaRow,
                    new TextBlock { Text = article.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap }
                }
            };
            if (!string.IsNullOrWhiteSpace(article.Summary))
            {
                var summaryText = new TextBlock
                {
                    Text = article.Summary,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 3,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                summaryText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
                body.Children.Add(summaryText);
            }
            Grid.SetColumn(body, 1);
            grid.Children.Add(body);

            var openBtn = new Button
            {
                Content = "Open in browser",
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = NewsFeedService.TryValidateArticleUrl(article.ArticleUrl, out var validatedUri)
            };
            if (validatedUri is not null)
            {
                var uri = validatedUri;
                openBtn.Click += async (_, _) =>
                {
                    if (!await Launcher.LaunchUriAsync(uri) && !_closed)
                        _statusText.Text = "Could not open the system browser.";
                };
            }
            Grid.SetColumn(openBtn, 2);
            grid.Children.Add(openBtn);

            card.Child = grid;
            return card;
        }

        private async Task LoadThumbnailAsync(string url, Action<Bitmap?> apply)
        {
            if (_closed) return;
            if (_thumbCache.TryGetValue(url, out var cached))
            {
                if (cached is not null) Dispatcher.UIThread.Post(() => { if (!_closed) apply(cached); });
                return;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
            var ct = _closing.Token;
            try
            {
                await _thumbGate.WaitAsync(ct);
                try
                {
                    if (_closed || _thumbCache.TryGetValue(url, out cached))
                    {
                        if (cached is not null && !_closed) Dispatcher.UIThread.Post(() => { if (!_closed) apply(cached); });
                        return;
                    }
                    using var resp = await ThumbHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength is > 5L * 1024 * 1024)
                    {
                        _thumbCache.TryAdd(url, null);
                        return;
                    }
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length == 0 || bytes.Length > 5 * 1024 * 1024 || _closed) return;
                    using var ms = new MemoryStream(bytes, writable: false);
                    var bmp = Bitmap.DecodeToWidth(ms, 240);
                    if (_thumbCache.TryAdd(url, bmp))
                        Dispatcher.UIThread.Post(() => { if (!_closed) apply(bmp); });
                    else
                        bmp.Dispose();
                }
                finally { _thumbGate.Release(); }
            }
            catch { }
        }
    }
}
