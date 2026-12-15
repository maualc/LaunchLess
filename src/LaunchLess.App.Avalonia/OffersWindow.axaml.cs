using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed class OfferRow : INotifyPropertyChanged
{
    private Bitmap? _coverBitmap;

    public OfferRow(
        string title,
        string store,
        string price,
        string? link,
        GameOffer? offer,
        OfferTrackedProduct? saved,
        string? imageUrl = null,
        string? originalPrice = null,
        string? discountBadge = null,
        string? historicalLowText = null)
    {
        Title = title;
        Store = store;
        Price = price;
        Link = link;
        Offer = offer;
        Saved = saved;
        ImageUrl = imageUrl;
        OriginalPrice = originalPrice ?? "";
        DiscountBadge = discountBadge ?? "";
        HistoricalLowText = historicalLowText ?? "";
    }

    public string Title { get; }
    public string Store { get; }
    public string Price { get; }
    public string OriginalPrice { get; }
    public string DiscountBadge { get; }
    public string HistoricalLowText { get; }
    public string? Link { get; }
    public string? ImageUrl { get; }
    public GameOffer? Offer { get; }
    public OfferTrackedProduct? Saved { get; }

    public string StoreBadge => Offer?.StoreBadgeLabel ?? (string.IsNullOrWhiteSpace(Store) ? "STORE" : Store.ToUpperInvariant());
    public bool HasOriginalPrice => !string.IsNullOrWhiteSpace(OriginalPrice) && !string.Equals(OriginalPrice, Price, StringComparison.Ordinal);
    public bool HasDiscountBadge => !string.IsNullOrWhiteSpace(DiscountBadge);
    public bool HasHistoricalLow => !string.IsNullOrWhiteSpace(HistoricalLowText);
    public bool IsWishlisted => Saved is not null;
    public string WishlistGlyph => IsWishlisted ? "★" : "☆";
    public bool HasTargetPrice => Saved?.TargetPrice is not null;
    public string TargetPriceBadge => Saved?.TargetPrice is { } target
        ? $"Alert ≤ {target.ToDisplayString()}{(Saved.NotificationsEnabled ? "" : " (muted)")}"
        : "";

    public Bitmap? CoverBitmap
    {
        get => _coverBitmap;
        set
        {
            if (ReferenceEquals(_coverBitmap, value)) return;
            _coverBitmap = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasNoImage));
        }
    }

    public bool HasNoImage => _coverBitmap is null;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

[SupportedOSPlatform("linux")]
internal sealed partial class OffersWindow : Window
{
    private const string CountryPreference = "offers.country";
    private const string CurrencyPreference = "offers.currency";
    private const string FiltersPreference = "offers.filters";
    private const string AutoRefreshPreference = "offers.autoRefresh";
    private const int AsyncFilterThreshold = 250;
    private const int GridCoverDecodeWidth = 320;
    private const int ListCoverDecodeWidth = 260;
    private const int HeroDecodeWidth = 960;
    private const int FeaturedScreenshotDecodeWidth = 340;
    private readonly SteamStoreAppSearchService _featuredSteamSearch = new();
    private readonly Dictionary<string, SteamStoreSearchMatch?> _featuredMediaCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _featuredMediaCts;
    private IReadOnlyList<string> _currentFeaturedHeroCandidates = [];
    private string? _lockedFeaturedScreenshotUrl;
    private string? _activeFeaturedOfferKey;
    internal static readonly int[] PageSizeOptions = [20, 50, 100];
    private static readonly IReadOnlySet<string> Stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "steam", "epic", "gog", "gmg", "humble", "xbox", "playstation" };

    private sealed record PersistedOfferFilters(int PageSize = 50, bool IsListView = false);
    private readonly record struct CatalogMatch(GameOffer? Offer, OfferTrackedProduct? Saved);

    internal sealed record CurrencyMarketChoice(string Code, string? DefaultCountry, string Label)
    {
        public override string ToString() => Label;
    }

    internal sealed record StoreFilterChoice(string? StoreKey, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly CurrencyMarketChoice[] CurrencyChoices =
    [
        new("AUTO", null, Loc.T("UiOffersCurrencyAuto", "Currency: Auto")),
        new("USD", "US", "USD · United States"),
        new("EUR", "ES", "EUR · Europe"),
        new("GBP", "GB", "GBP · United Kingdom"),
        new("CAD", "CA", "CAD · Canada"),
        new("AUD", "AU", "AUD · Australia"),
        new("BRL", "BR", "BRL · Brazil"),
        new("MXN", "MX", "MXN · Mexico"),
        new("JPY", "JP", "JPY · Japan"),
        new("PLN", "PL", "PLN · Poland")
    ];

    private static readonly StoreFilterChoice[] StoreFilterChoices =
    [
        new(null, Loc.T("UiOffersAllStores", "All stores")),
        new("steam", "Steam"),
        new("epic", "Epic Games"),
        new("gog", "GOG"),
        new("humble", "Humble"),
        new("gmg", "Green Man Gaming"),
        new("playstation", "PlayStation"),
        new("xbox", "Xbox")
    ];

    private readonly LibraryStore? _store;
    private readonly OffersCatalogService? _catalog;
    private readonly ProtectedOfferApiKey? _credentials;
    private readonly CoreOfferPriceWatchService? _priceWatch;
    private readonly AvaloniaCoreServices? _coreServices;
    private OfferEditorialSelector? _editorialSelector;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _filterCts;
    private CancellationTokenSource? _pageArtworkCts;
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _feedCoalesceTimer;
    private readonly DispatcherTimer _featuredAutoTimer;
    private static readonly TimeSpan FeaturedCarouselDuration = TimeSpan.FromSeconds(12);
    private TimeSpan _featuredElapsed = TimeSpan.Zero;
    private DateTime _featuredLastTickUtc;
    private bool _featuredPointerHovering;
    private Border? _featuredActiveDotFill;
    private int _catalogGridColumns = 5;
    private readonly ScrollViewer _contentScroller;
    private readonly ListBox _list;
    private readonly ItemsControl _grid;
    private readonly ComboBox _filter;
    private readonly ComboBox _storeFilter;
    private readonly ComboBox _currencyBox;
    private readonly ComboBox _pageSizeBox;
    private readonly TextBlock _status;
    private readonly Border _featuredSection;
    private readonly StackPanel _editorialShelvesHost;
    private readonly TextBox _targetPriceBox;
    private readonly CheckBox _alertEnabledBox;
    private readonly ToggleButton _gridViewToggle;
    private readonly ToggleButton _listViewToggle;
    private readonly Border _priceWatchBar;
    private readonly Border _offersEmptyNotice;
    private readonly TextBlock _offersEmptyNoticeText;
    private readonly TextBlock _wishlistCountBadge;
    private readonly TextBlock _offersHeaderTitle;
    private readonly TextBlock _catalogHeading;
    private readonly TextBlock _offerPageRangeText;
    private readonly TextBlock _bottomPageRangeText;
    private readonly TextBlock _pageIndicatorText;
    private readonly TextBlock _bottomPageIndicatorText;
    private readonly Button _prevPageButton;
    private readonly Button _nextPageButton;
    private readonly Button _bottomPrevPageButton;
    private readonly Button _bottomNextPageButton;
    private readonly StackPanel _topPaginationPanel;
    private readonly Border _bottomPaginationBar;
    private readonly Button _wishlistBackButton;
    private readonly StackPanel _modalFooterRow;
    private IReadOnlyList<GameOffer> _offers = [];
    private IReadOnlyList<OfferTrackedProduct> _saved = [];
    private IReadOnlyList<GameOffer> _featuredOffers = [];
    private OfferEditorialSnapshot? _cachedEditorial;
    private CatalogMatch[] _filteredMatches = [];
    private OfferRow[] _currentPageRows = [];
    private OfferRow? _selectedRow;
    private OfferFeedSnapshot? _pendingFeed;
    private int _filterGeneration;
    private int _pageSize = 50;
    private int _currentPage = 1;
    private int _featuredIndex;
    private int _previousFilterIndex;
    private bool _isGridView = true;
    private bool _autoRefreshTriggered;
    private Task _operation = Task.CompletedTask;
    private bool _busy;
    private bool _closed;
    private bool _syncingCurrency;
    private bool _syncingPageSize;

    public OffersWindow() : this(null, null) { }

    internal OffersWindow(
        LibraryStore? store,
        OffersCatalogService? catalog,
        ProtectedOfferApiKey? credentials = null,
        CoreOfferPriceWatchService? priceWatch = null,
        AvaloniaCoreServices? coreServices = null)
    {
        (_store, _catalog) = (store, catalog);
        _credentials = credentials;
        _priceWatch = priceWatch;
        _coreServices = coreServices;
        _editorialSelector = coreServices?.OfferEditorialSelector;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RebuildRows(resetPage: true);
        };

        _feedCoalesceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _feedCoalesceTimer.Tick += (_, _) => FlushPendingFeedUpdate();

        _featuredAutoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _featuredAutoTimer.Tick += (_, _) => OnFeaturedAutoTick();

        AvaloniaXamlLoader.Load(this);
        ((Control)Content!).AddHandler(KeyDownEvent, SectionKeyDown, RoutingStrategies.Tunnel);
        _contentScroller = Find<ScrollViewer>("OffersContentScroller");
        _list = Find<ListBox>("OffersList");
        _grid = Find<ItemsControl>("OffersGrid");
        _grid.Margin = new Thickness(0, 0, -12, 0);
        _contentScroller.PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty && !_closed)
                UpdateCatalogGridColumns();
        };
        _grid.LayoutUpdated += (_, _) =>
        {
            if (!_closed) ApplyCatalogGridColumns();
        };
        _filter = Find<ComboBox>("FilterBox");
        _storeFilter = Find<ComboBox>("StoreFilterBox");
        _currencyBox = Find<ComboBox>("CurrencyBox");
        _pageSizeBox = Find<ComboBox>("PageSizeBox");
        _status = Find<TextBlock>("OfferStatus");
        _featuredSection = Find<Border>("FeaturedSection");
        _featuredSection.PointerEntered += (_, _) => _featuredPointerHovering = true;
        _featuredSection.PointerExited += (_, _) =>
        {
            _featuredPointerHovering = false;
            _featuredLastTickUtc = DateTime.UtcNow;
        };
        _editorialShelvesHost = Find<StackPanel>("EditorialShelvesHost");
        _targetPriceBox = Find<TextBox>("TargetPriceBox");
        _alertEnabledBox = Find<CheckBox>("AlertEnabledBox");
        _gridViewToggle = Find<ToggleButton>("GridViewToggle");
        _listViewToggle = Find<ToggleButton>("ListViewToggle");
        _priceWatchBar = Find<Border>("PriceWatchBar");
        _offersEmptyNotice = Find<Border>("OffersEmptyNotice");
        _offersEmptyNoticeText = Find<TextBlock>("OffersEmptyNoticeText");
        _wishlistCountBadge = Find<TextBlock>("WishlistCountBadge");
        _offersHeaderTitle = Find<TextBlock>("OffersHeaderTitle");
        _catalogHeading = Find<TextBlock>("CatalogHeading");
        _offerPageRangeText = Find<TextBlock>("OfferPageRangeText");
        _bottomPageRangeText = Find<TextBlock>("BottomPageRangeText");
        _pageIndicatorText = Find<TextBlock>("PageIndicatorText");
        _bottomPageIndicatorText = Find<TextBlock>("BottomPageIndicatorText");
        _prevPageButton = Find<Button>("PrevPageButton");
        _nextPageButton = Find<Button>("NextPageButton");
        _bottomPrevPageButton = Find<Button>("BottomPrevPageButton");
        _bottomNextPageButton = Find<Button>("BottomNextPageButton");
        _topPaginationPanel = Find<StackPanel>("TopPaginationPanel");
        _bottomPaginationBar = Find<Border>("BottomPaginationBar");
        _wishlistBackButton = Find<Button>("WishlistBackButton");
        _modalFooterRow = Find<StackPanel>("ModalFooterRow");

        _filter.ItemsSource = new[] { "All offers", "Discounts", "Free games", "Coming soon", "Wishlist" };
        _filter.SelectedIndex = 0;
        _storeFilter.ItemsSource = StoreFilterChoices;
        _storeFilter.SelectedIndex = 0;
        _currencyBox.ItemsSource = CurrencyChoices;
        _currencyBox.SelectedIndex = 0;
        _syncingPageSize = true;
        try
        {
            _pageSizeBox.ItemsSource = PageSizeOptions;
            _pageSizeBox.SelectedItem = _pageSize;
        }
        finally { _syncingPageSize = false; }
        Find<Expander>("CredentialsPanel").IsVisible = credentials is not null;
        UpdateQuickTabStyles();
        UpdateViewModeVisuals();
        Opened += (_, _) => _list.Focus();
    }

    internal Task FinishPendingWorkAsync() => _operation;

    internal string SelectedCurrencyCode => (_currencyBox.SelectedItem as CurrencyMarketChoice)?.Code ?? "AUTO";
    internal string? SelectedStoreFilterKey => (_storeFilter.SelectedItem as StoreFilterChoice)?.StoreKey;
    internal int PageSize => _pageSize;
    internal int CurrentPage => _currentPage;
    internal int TotalFilteredCount => _filteredMatches.Length;
    internal int TotalPages => _filteredMatches.Length == 0 ? 1 : (int)Math.Ceiling(_filteredMatches.Length / (double)_pageSize);
    internal int CurrentPageItemCount => _currentPageRows.Length;
    internal OfferRow? SelectedOfferRow => _selectedRow;

    internal void SetPageSize(int pageSize)
    {
        var normalized = PageSizeOptions.Contains(pageSize) ? pageSize : 50;
        _pageSizeBox.SelectedItem = normalized;
    }

    internal void GoToNextPage()
    {
        if (_currentPage < TotalPages)
        {
            _currentPage++;
            RenderCurrentPage(scrollToCatalog: false);
        }
    }

    internal void GoToPreviousPage()
    {
        if (_currentPage > 1)
        {
            _currentPage--;
            RenderCurrentPage(scrollToCatalog: false);
        }
    }

    internal void ApplyTestFeed(OfferFeedSnapshot feed) => ApplyFeed(feed, precomputedEditorial: null, forceSyncFilter: true);

    internal void SelectCurrency(string currencyCode)
    {
        var match = CurrencyChoices.FirstOrDefault(c => c.Code.Equals(currencyCode, StringComparison.OrdinalIgnoreCase)) ?? CurrencyChoices[0];
        _currencyBox.SelectedItem = match;
    }

    internal void SelectStoreFilter(string? storeKey)
    {
        var match = StoreFilterChoices.FirstOrDefault(s => string.Equals(s.StoreKey, storeKey, StringComparison.OrdinalIgnoreCase)) ?? StoreFilterChoices[0];
        _storeFilter.SelectedItem = match;
    }

    internal Window? EmbeddedHostWindow { get; set; }
    internal void ActivateEmbedded()
    {
        _modalFooterRow.IsVisible = false;
        OnOpened(EventArgs.Empty);
    }
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _modalFooterRow.IsVisible = EmbeddedHostWindow is null;
        if (_catalog is not null)
        {
            _catalog.FeedUpdated -= OnCatalogFeedUpdated;
            _catalog.RefreshProgressChanged -= OnCatalogRefreshProgress;
            _catalog.FeedUpdated += OnCatalogFeedUpdated;
            _catalog.RefreshProgressChanged += OnCatalogRefreshProgress;
        }

        // Instant zero-latency paint when startup preload already cached the Offers snapshot in memory.
        var preloaded = _coreServices?.CachedOffersState;
        if (preloaded is not null && preloaded.Feed.Offers.Count > 0)
        {
            _saved = preloaded.TrackedOffers;
            ApplyFeed(preloaded.Feed, preloaded.Editorial, forceSyncFilter: false);
        }

        _ = StartAsync(async ct =>
        {
            await _catalog!.InitializeAsync(ct);
            var stored = await _store!.GetPreferenceAsync(CountryPreference, ct);
            var storedCurrency = await _store.GetPreferenceAsync(CurrencyPreference, ct);
            var storedFilters = await _store.GetPreferenceAsync(FiltersPreference, ct);
            var autoRefreshPref = await _store.GetPreferenceAsync(AutoRefreshPreference, ct);
            var country = IsThereAnyDealOffersProvider.NormalizeCountry(stored ?? LocalizationService.ProviderRegion.TwoLetterISORegionName);
            if (_closed) return;
            _syncingCurrency = true;
            _syncingPageSize = true;
            try
            {
                Find<TextBox>("CountryBox").Text = country;
                if (!string.IsNullOrWhiteSpace(storedCurrency))
                    SelectCurrency(storedCurrency);
                ApplyPersistedFilters(storedFilters);
            }
            finally
            {
                _syncingCurrency = false;
                _syncingPageSize = false;
            }

            // Reuse in-memory preloaded snapshot if country matches; otherwise read SQLite off the UI thread.
            var latestPreloaded = _coreServices?.CachedOffersState;
            OfferFeedSnapshot cached;
            OfferEditorialSnapshot? editorial;
            if (latestPreloaded is not null
                && string.Equals(latestPreloaded.Country, country, StringComparison.OrdinalIgnoreCase)
                && latestPreloaded.Feed.Offers.Count > 0)
            {
                _saved = await _store.GetTrackedOffersAsync(ct);
                _coreServices?.UpdateCachedTrackedOffers(_saved);
                cached = latestPreloaded.Feed;
                editorial = latestPreloaded.Editorial;
            }
            else
            {
                _saved = await _store.GetTrackedOffersAsync(ct);
                var loaded = await Task.Run(async () =>
                {
                    var feed = await _catalog.ReadCachedAsync(country, Stores, ct).ConfigureAwait(false);
                    OfferEditorialSnapshot? ed = null;
                    if (feed.Offers.Count > 0)
                    {
                        var selector = GetOrCreateEditorialSelector();
                        if (selector is not null)
                        {
                            try { ed = selector.Select(feed.Offers, null, DateTimeOffset.UtcNow); }
                            catch { ed = null; }
                        }
                    }
                    return (feed, ed);
                }, ct);
                if (_closed) return;
                cached = loaded.feed;
                editorial = loaded.ed;
                _coreServices?.UpdateCachedOffersFeed(country, cached, _saved);
            }

            if (_closed) return;
            ApplyFeed(cached, editorial, forceSyncFilter: cached.Offers.Count <= AsyncFilterThreshold);
            if (_credentials is not null)
                await LoadKeyStatusAsync(ct);

            // Auto-import offers in the background when cache is empty or missing store feeds,
            // without blocking FinishPendingWorkAsync() for fast headless checks.
            var autoRefreshEnabled = !string.Equals(autoRefreshPref, "false", StringComparison.OrdinalIgnoreCase);
            if (!_autoRefreshTriggered && !_closed && autoRefreshEnabled)
            {
                var needsAutoFetch = cached.Offers.Count == 0
                    || await Task.Run(() => _catalog.HasMissingStoreSourceCacheAsync(country, Stores, ct), ct);
                if (needsAutoFetch)
                {
                    _autoRefreshTriggered = true;
                    _ = TriggerBackgroundAutoRefreshAsync(country);
                }
            }
        });
    }

    private OfferEditorialSelector? GetOrCreateEditorialSelector()
    {
        if (_editorialSelector is not null) return _editorialSelector;
        try { _editorialSelector = new OfferEditorialSelector(OfferPopularityCatalog.LoadBuiltIn()); }
        catch { _editorialSelector = null; }
        return _editorialSelector;
    }

    private void ApplyPersistedFilters(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("PageSize", out var pageSizeEl) && pageSizeEl.TryGetInt32(out var ps) && PageSizeOptions.Contains(ps))
            {
                _pageSize = ps;
                _pageSizeBox.SelectedItem = ps;
            }
            if (root.TryGetProperty("IsListView", out var listEl) && (listEl.ValueKind == JsonValueKind.True || listEl.ValueKind == JsonValueKind.False))
            {
                _isGridView = !listEl.GetBoolean();
            }
        }
        catch { }
    }

    private void PersistOfferFilterPreferences()
    {
        if (_store is null || _closed) return;
        var payload = JsonSerializer.Serialize(new PersistedOfferFilters(_pageSize, !_isGridView));
        _ = Task.Run(async () =>
        {
            try { await _store.SetPreferenceAsync(FiltersPreference, payload, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        });
    }

    private async Task TriggerBackgroundAutoRefreshAsync(string country)
    {
        if (_closed || _catalog is null) return;
        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                if (_offers.Count == 0)
                {
                    _status.Text = "Importing store offers…";
                    _offersEmptyNoticeText.Text = "Importing store offers from Steam, Epic, GOG, Xbox, PlayStation, Humble and GMG…";
                    _offersEmptyNotice.IsVisible = true;
                }
            });
            var result = await Task.Run(
                () => _catalog.RefreshAsync(country, Stores, _lifetime.Token, forceRefresh: false),
                _lifetime.Token);
            var prepared = _coreServices?.UpdateCachedOffersFeed(country, result.Feed, _saved);
            if (!_closed)
                Dispatcher.UIThread.Post(() => { if (!_closed) ApplyFeed(result.Feed, prepared?.Editorial); });
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Offers", "Background offer auto-import failed.", error);
            if (!_closed)
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && _offers.Count == 0)
                        _status.Text = "Could not load store offers right now. Select Refresh to try again.";
                });
        }
    }

    private void OnCatalogFeedUpdated(OfferFeedSnapshot feed)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _pendingFeed = feed;
            if (!_feedCoalesceTimer.IsEnabled)
                _feedCoalesceTimer.Start();
        });
    }

    private void FlushPendingFeedUpdate()
    {
        _feedCoalesceTimer.Stop();
        var feed = _pendingFeed;
        _pendingFeed = null;
        if (_closed || feed is null) return;

        var ct = _lifetime.Token;
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested) return;
            OfferEditorialSnapshot? editorial = null;
            if (feed.Offers.Count > 0)
            {
                var selector = GetOrCreateEditorialSelector();
                if (selector is not null)
                {
                    try { editorial = selector.Select(feed.Offers, null, DateTimeOffset.UtcNow); }
                    catch { editorial = null; }
                }
            }
            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed) ApplyFeed(feed, editorial);
            });
        }, ct);
    }

    private void OnCatalogRefreshProgress(OfferRefreshProgress progress)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            _status.Text = progress.TotalSources > 0
                ? $"Importing offers ({progress.CompletedSources}/{progress.TotalSources} sources · {progress.LoadedOffers} found)…"
                : "Importing offers…";
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _searchDebounceTimer.Stop();
        _feedCoalesceTimer.Stop();
        _featuredAutoTimer.Stop();
        if (_catalog is not null)
        {
            _catalog.FeedUpdated -= OnCatalogFeedUpdated;
            _catalog.RefreshProgressChanged -= OnCatalogRefreshProgress;
        }
        try { _filterCts?.Cancel(); _filterCts?.Dispose(); } catch { }
        try { _pageArtworkCts?.Cancel(); _pageArtworkCts?.Dispose(); } catch { }
        try { _featuredMediaCts?.Cancel(); _featuredMediaCts?.Dispose(); } catch { }
        try { _featuredSteamSearch.Dispose(); } catch { }
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Play: OpenClicked(null, new()); break;
            case GamepadNavigationAction.Search: RefreshClicked(null, new()); break;
            case GamepadNavigationAction.QuickMenu: WishlistClicked(null, new()); break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                _filter.SelectedIndex = Math.Clamp(_filter.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, _filter.ItemCount - 1);
                _list.Focus();
                break;
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down when _currentPageRows.Length > 0:
                if (_list.IsVisible && _list.ItemCount > 0)
                {
                    _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _list.ItemCount - 1);
                    _list.ScrollIntoView(_list.SelectedIndex);
                    _list.Focus();
                }
                else
                {
                    var curIdx = _selectedRow is null ? 0 : Array.IndexOf(_currentPageRows, _selectedRow);
                    if (curIdx < 0) curIdx = 0;
                    var nextIdx = Math.Clamp(curIdx + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _currentPageRows.Length - 1);
                    _selectedRow = _currentPageRows[nextIdx];
                    UpdateButtons();
                }
                break;
        }
    }

    private void SectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && (EmbeddedHostWindow is null || _filter.SelectedIndex == 4))
        {
            e.Handled = true;
            if (_filter.SelectedIndex == 4 && EmbeddedHostWindow is not null)
                _filter.SelectedIndex = _previousFilterIndex is >= 0 and < 4 ? _previousFilterIndex : 0;
            else
                Close();
        }
        else if (e.Key == Key.Enter && _list.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            OpenClicked(null, new());
        }
        base.OnKeyDown(e);
    }

    private void ApplyFeed(OfferFeedSnapshot feed, OfferEditorialSnapshot? precomputedEditorial = null, bool forceSyncFilter = false)
    {
        if (_closed) return;
        _offers = feed.Offers;
        _cachedEditorial = precomputedEditorial;
        _status.Text = feed.Offers.Count == 0
            ? "No cached offers for this region. Select Refresh to fetch them."
            : LocalizationService.Translate(feed.StatusMessage);
        _offersEmptyNotice.IsVisible = feed.Offers.Count == 0 && _filter.SelectedIndex != 4;
        if (feed.Offers.Count == 0)
            _offersEmptyNoticeText.Text = _status.Text;

        if (precomputedEditorial is not null || feed.Offers.Count <= AsyncFilterThreshold || forceSyncFilter)
        {
            RebuildEditorialContent();
        }
        else
        {
            var offersRef = feed.Offers;
            var ct = _lifetime.Token;
            _ = Task.Run(() =>
            {
                if (ct.IsCancellationRequested) return;
                OfferEditorialSnapshot? ed = null;
                var selector = GetOrCreateEditorialSelector();
                if (selector is not null)
                {
                    try { ed = selector.Select(offersRef, null, DateTimeOffset.UtcNow); }
                    catch { ed = null; }
                }
                if (ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed || !ReferenceEquals(_offers, offersRef)) return;
                    _cachedEditorial = ed;
                    RebuildEditorialContent();
                });
            }, ct);
        }

        RebuildRows(resetPage: false, forceSync: forceSyncFilter);
    }

    private void RebuildEditorialContent()
    {
        if (_featuredSection is null || _editorialShelvesHost is null || _closed) return;
        _editorialShelvesHost.Children.Clear();

        var showEditorial = _offers.Count > 0
            && _filter.SelectedIndex == 0
            && string.IsNullOrWhiteSpace(SelectedStoreFilterKey)
            && string.IsNullOrWhiteSpace(Find<TextBox>("SearchBox").Text);

        if (!showEditorial)
        {
            _featuredSection.IsVisible = false;
            _editorialShelvesHost.IsVisible = false;
            return;
        }

        IReadOnlyList<GameOffer> featured = [];
        IReadOnlyList<GameOffer> popular = [];
        IReadOnlyList<GameOffer> highDiscount = [];
        IReadOnlyList<GameOffer> freeGames = [];
        var subtitle = "";

        var editorial = _cachedEditorial;
        if (editorial is null && _offers.Count <= AsyncFilterThreshold)
        {
            var selector = GetOrCreateEditorialSelector();
            if (selector is not null)
            {
                try { editorial = _cachedEditorial = selector.Select(_offers, null, DateTimeOffset.UtcNow); }
                catch { editorial = null; }
            }
        }

        if (editorial is not null)
        {
            featured = editorial.Featured
                .Concat(editorial.TemporaryGiveaways.Take(2))
                .Concat(editorial.PopularDiscounts.Take(4))
                .DistinctBy(o => o.StableKey, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
            popular = editorial.PopularDiscounts.Take(10).ToArray();
            highDiscount = editorial.HighestDiscounts.Take(10).ToArray();
            freeGames = editorial.TemporaryGiveaways.Take(10).ToArray();
            subtitle = $"{editorial.Featured.Count} featured · {editorial.TemporaryGiveaways.Count} free · {editorial.PopularDiscounts.Count} popular";
        }

        if (featured.Count == 0)
        {
            featured = _offers
                .Where(o => o.IsDiscount || o.Kind == GameOfferKind.Giveaway)
                .OrderByDescending(o => o.DiscountPercent ?? (o.Kind == GameOfferKind.Giveaway ? 100 : 0))
                .Take(6)
                .ToArray();
            subtitle = $"{featured.Count} top deals";
        }
        if (highDiscount.Count == 0)
            highDiscount = _offers.Where(o => o.DiscountPercent >= 50).OrderByDescending(o => o.DiscountPercent).Take(10).ToArray();
        if (freeGames.Count == 0)
            freeGames = _offers.Where(o => o.Kind == GameOfferKind.Giveaway && !o.IsComingSoon).Take(10).ToArray();

        _featuredOffers = featured;
        if (_featuredIndex >= _featuredOffers.Count) _featuredIndex = 0;

        if (_featuredOffers.Count > 0)
        {
            Find<TextBlock>("FeaturedSubtitle").Text = subtitle;
            _featuredSection.IsVisible = true;
            RenderFeaturedHero();
        }
        else
        {
            _featuredSection.IsVisible = false;
        }

        AddEditorialShelf("Popular deals", popular);
        AddEditorialShelf("High discounts", highDiscount);
        AddEditorialShelf("Free games & giveaways", freeGames);
        _editorialShelvesHost.IsVisible = _editorialShelvesHost.Children.Count > 0;
    }

    private void RenderFeaturedHero()
    {
        if (_featuredOffers.Count == 0 || _closed) return;
        _featuredIndex = Math.Clamp(_featuredIndex, 0, _featuredOffers.Count - 1);
        var offer = _featuredOffers[_featuredIndex];
        var currency = SelectedCurrencyCode;
        var saved = _saved.FirstOrDefault(s =>
            string.Equals(s.Provider, offer.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.ProductId, offer.OfferId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(s.CountryCode, offer.CountryCode, StringComparison.OrdinalIgnoreCase));

        Find<TextBlock>("FeaturedHeroFallbackTitle").Text = offer.Title;
        Find<TextBlock>("FeaturedHeroTitle").Text = offer.Title;
        Find<TextBlock>("FeaturedHeroStore").Text = offer.StoreAndPlatformLabel;
        Find<StoreBadgeIcon>("FeaturedHeroStoreIcon").Store = offer.Store;
        Find<TextBlock>("FeaturedHeroPopularity").Text = offer.DiscountPercent is > 0
            ? $"Save {offer.DiscountPercent}% on {offer.Store}"
            : offer.Kind == GameOfferKind.Giveaway ? "Free to claim" : $"Featured on {offer.Store}";
        Find<TextBlock>("FeaturedHeroSummary").Text = !string.IsNullOrWhiteSpace(offer.Description)
            ? offer.Description
            : offer.IsComingSoon ? "Upcoming release" : $"Available now on {offer.Store}.";

        var lowText = Find<TextBlock>("FeaturedHeroLowText");
        lowText.Text = offer.HistoricalLowContextLabel ?? "";
        lowText.IsVisible = !string.IsNullOrWhiteSpace(offer.HistoricalLowContextLabel);

        var discountPill = Find<Border>("FeaturedHeroDiscountPill");
        var discountLabel = offer.ShortKindLabel;
        discountPill.IsVisible = !string.IsNullOrWhiteSpace(discountLabel);
        Find<TextBlock>("FeaturedHeroDiscountText").Text = discountLabel;

        var origPrice = Find<TextBlock>("FeaturedHeroOriginalPrice");
        origPrice.Text = offer.OriginalPriceLabel ?? "";
        origPrice.IsVisible = !string.IsNullOrWhiteSpace(offer.OriginalPriceLabel);
        Find<TextBlock>("FeaturedHeroPrice").Text = FormatOfferPrice(offer, currency);

        var wishBtn = Find<Button>("FeaturedHeroWishlistButton");
        wishBtn.Content = saved is not null ? "★" : "☆";
        if (saved is not null) wishBtn.Classes.Add("accent"); else wishBtn.Classes.Remove("accent");

        var heroImg = Find<Image>("FeaturedHeroImage");
        var previewImg = Find<Image>("FeaturedHeroPreviewImage");
        previewImg.Opacity = 0;
        previewImg.Source = null;
        var heroCandidates = AvaloniaCoreServices.GetOfferHeroImageCandidates(offer);
        _currentFeaturedHeroCandidates = heroCandidates;
        _lockedFeaturedScreenshotUrl = null;
        _activeFeaturedOfferKey = offer.StableKey;
        ShowFeaturedHeroCandidates(heroImg, heroCandidates);

        // Load 2x2 Steam screenshots & review summary (matching Windows MainWindow.OffersFeatured.cs).
        var screenshotsGrid = Find<UniformGrid>("FeaturedScreenshotsGrid");
        var reviewsText = Find<TextBlock>("FeaturedHeroReviews");
        screenshotsGrid.Children.Clear();
        screenshotsGrid.IsVisible = false;
        reviewsText.IsVisible = false;
        LoadFeaturedScreenshotsForOffer(offer, heroImg, screenshotsGrid, reviewsText);

        // Populate left/right side peek previews and preload adjacent featured hero banners + Steam screenshots/reviews in the background.
        var prevPeekCard = this.FindControl<Border>("FeaturedPrevPeekCard");
        var nextPeekCard = this.FindControl<Border>("FeaturedNextPeekCard");
        if (_featuredOffers.Count > 1)
        {
            var nextHero = _featuredOffers[(_featuredIndex + 1) % _featuredOffers.Count];
            var prevHero = _featuredOffers[(_featuredIndex - 1 + _featuredOffers.Count) % _featuredOffers.Count];
            if (prevPeekCard is not null) prevPeekCard.IsVisible = true;
            if (nextPeekCard is not null) nextPeekCard.IsVisible = true;

            var nextCands = AvaloniaCoreServices.GetOfferHeroImageCandidates(nextHero);
            var prevCands = AvaloniaCoreServices.GetOfferHeroImageCandidates(prevHero);

            if (this.FindControl<Image>("FeaturedPrevPeekImage") is { } prevPeekImg)
                ShowFeaturedHeroCandidates(prevPeekImg, prevCands);
            if (this.FindControl<Image>("FeaturedNextPeekImage") is { } nextPeekImg)
                ShowFeaturedHeroCandidates(nextPeekImg, nextCands);

            var adjacentHeroBatch = new List<(IReadOnlyList<string>, int, bool)>(2);
            if (nextCands.Count > 0) adjacentHeroBatch.Add((nextCands, HeroDecodeWidth, false));
            if (prevCands.Count > 0) adjacentHeroBatch.Add((prevCands, HeroDecodeWidth, false));
            if (adjacentHeroBatch.Count > 0)
                _ = AvaloniaArtworkCache.PreloadBatchAsync(adjacentHeroBatch, allowNetwork: true, _lifetime.Token);

            PreloadFeaturedOfferMediaInBackground(nextHero);
            PreloadFeaturedOfferMediaInBackground(prevHero);
        }
        else
        {
            if (prevPeekCard is not null) prevPeekCard.IsVisible = false;
            if (nextPeekCard is not null) nextPeekCard.IsVisible = false;
        }

        // Pagination dots with 12-second active progress bar (matches Windows FeaturedOfferDot)
        var dots = Find<StackPanel>("FeaturedDotsPanel");
        dots.Children.Clear();
        _featuredActiveDotFill = null;
        var canMove = _featuredOffers.Count > 1;
        Find<Button>("FeaturedPrevButton").IsVisible = canMove;
        Find<Button>("FeaturedNextButton").IsVisible = canMove;
        dots.IsVisible = canMove;
        for (var i = 0; i < _featuredOffers.Count; i++)
        {
            var idx = i;
            var isActive = idx == _featuredIndex;
            if (isActive)
            {
                var fillBar = new Border
                {
                    Width = 0,
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                fillBar[!Border.BackgroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                _featuredActiveDotFill = fillBar;

                var track = new Border
                {
                    Width = 44,
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    ClipToBounds = true,
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = fillBar
                };
                track[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();
                track.PointerPressed += (_, _) =>
                {
                    _featuredIndex = idx;
                    RenderFeaturedHero();
                };
                dots.Children.Add(track);
            }
            else
            {
                var dot = new Border
                {
                    Width = 18,
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Opacity = 0.45
                };
                dot[!Border.BackgroundProperty] = this.GetResourceObservable("LineBrush").ToBinding();
                dot.PointerPressed += (_, _) =>
                {
                    _featuredIndex = idx;
                    RenderFeaturedHero();
                };
                dots.Children.Add(dot);
            }
        }

        ResetFeaturedAutoAdvanceTimer();
    }

    private void ResetFeaturedAutoAdvanceTimer()
    {
        _featuredElapsed = TimeSpan.Zero;
        _featuredLastTickUtc = DateTime.UtcNow;
        if (_featuredActiveDotFill is not null)
            _featuredActiveDotFill.Width = 0;
        if (_featuredOffers.Count > 1 && _featuredSection.IsVisible && !_closed)
        {
            if (!_featuredAutoTimer.IsEnabled)
                _featuredAutoTimer.Start();
        }
        else
        {
            _featuredAutoTimer.Stop();
        }
    }

    private void OnFeaturedAutoTick()
    {
        if (_closed || !_featuredSection.IsVisible || _featuredOffers.Count <= 1)
        {
            _featuredAutoTimer.Stop();
            return;
        }
        var now = DateTime.UtcNow;
        if (_featuredPointerHovering || _lockedFeaturedScreenshotUrl is not null || _contentScroller.Offset.Y >= 24)
        {
            _featuredLastTickUtc = now;
            return;
        }
        var delta = now - _featuredLastTickUtc;
        _featuredLastTickUtc = now;
        if (delta <= TimeSpan.Zero || delta > TimeSpan.FromSeconds(1))
            delta = TimeSpan.FromMilliseconds(50);

        _featuredElapsed += delta;
        var progress = Math.Clamp(_featuredElapsed.TotalMilliseconds / FeaturedCarouselDuration.TotalMilliseconds, 0, 1);
        if (_featuredActiveDotFill is not null)
            _featuredActiveDotFill.Width = 44.0 * progress;

        if (_featuredElapsed >= FeaturedCarouselDuration)
        {
            _featuredIndex = (_featuredIndex + 1) % _featuredOffers.Count;
            RenderFeaturedHero();
        }
    }

    private void UpdateCatalogGridColumns()
    {
        var width = _contentScroller.Bounds.Width - 16;
        if (width < 120) return;
        var cols = Math.Clamp((int)Math.Floor((width + 12) / 220.0), 2, 7);
        if (cols != _catalogGridColumns)
        {
            _catalogGridColumns = cols;
            ApplyCatalogGridColumns();
        }
    }

    private void ApplyCatalogGridColumns()
    {
        if (_grid.ItemsPanelRoot is UniformGrid ug && ug.Columns != _catalogGridColumns)
            ug.Columns = _catalogGridColumns;
    }

    private void ShowFeaturedPreviewImage(string imageUrl)
    {
        var previewImg = Find<Image>("FeaturedHeroPreviewImage");
        if (AvaloniaArtworkCache.TryGetCachedBitmap([imageUrl], HeroDecodeWidth, out var cached))
        {
            previewImg.Source = cached;
            previewImg.Opacity = 1;
        }
        else
        {
            AvaloniaArtworkCache.LoadIntoImage(
                previewImg,
                [imageUrl],
                HeroDecodeWidth,
                loaded =>
                {
                    if (loaded && !_closed)
                        previewImg.Opacity = 1;
                },
                _lifetime.Token);
        }
    }

    private void HideFeaturedPreviewImage()
    {
        var previewImg = Find<Image>("FeaturedHeroPreviewImage");
        previewImg.Opacity = 0;
    }

    private void ShowFeaturedHeroCandidates(Image heroImg, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0)
        {
            heroImg.Source = null;
            return;
        }
        if (AvaloniaArtworkCache.TryGetCachedBitmap(candidates, HeroDecodeWidth, out var cachedHero))
            heroImg.Source = cachedHero;
        else
            AvaloniaArtworkCache.LoadIntoImage(heroImg, candidates, HeroDecodeWidth, null, _lifetime.Token);
    }

    private void FeaturedPrevPeekClicked(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _featuredOffers.Count <= 1) return;
        _featuredIndex = (_featuredIndex - 1 + _featuredOffers.Count) % _featuredOffers.Count;
        RenderFeaturedHero();
        e.Handled = true;
    }

    private void FeaturedNextPeekClicked(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _featuredOffers.Count <= 1) return;
        _featuredIndex = (_featuredIndex + 1) % _featuredOffers.Count;
        RenderFeaturedHero();
        e.Handled = true;
    }

    private void PreloadFeaturedOfferMediaInBackground(GameOffer offer)
    {
        if (_closed) return;
        var ct = _lifetime.Token;
        var country = !string.IsNullOrWhiteSpace(offer.CountryCode) ? offer.CountryCode : "US";
        var cacheKey = $"{offer.SteamAppId ?? offer.Title}|{country}";
        if (_featuredMediaCache.ContainsKey(cacheKey)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                uint? appId = null;
                if (uint.TryParse(offer.SteamAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    appId = parsed;
                else if (!string.IsNullOrWhiteSpace(offer.Title))
                    appId = await _featuredSteamSearch.FindAppIdByTitlesAsync([offer.Title], ct).ConfigureAwait(false);

                SteamStoreSearchMatch? media = null;
                if (appId is > 0 && !ct.IsCancellationRequested)
                    media = await _featuredSteamSearch.GetFeaturedOfferMediaAsync(appId.Value, country, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && !_featuredMediaCache.ContainsKey(cacheKey))
                        _featuredMediaCache[cacheKey] = media;
                });

                if (media is not null)
                {
                    var preloadBatch = new List<(IReadOnlyList<string>, int, bool)>();
                    if (media.StoreCapsuleUrls is { Count: > 0 } capsules)
                        preloadBatch.Add((capsules, HeroDecodeWidth, false));
                    foreach (var shotUrl in (media.StoreScreenshotUrls ?? []).Take(4))
                        preloadBatch.Add(([shotUrl], FeaturedScreenshotDecodeWidth, false));
                    if (preloadBatch.Count > 0)
                        await AvaloniaArtworkCache.PreloadBatchAsync(preloadBatch, allowNetwork: true, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private void LoadFeaturedScreenshotsForOffer(
        GameOffer offer,
        Image heroImg,
        UniformGrid screenshotsGrid,
        TextBlock reviewsText)
    {
        try { _featuredMediaCts?.Cancel(); _featuredMediaCts?.Dispose(); } catch { }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _featuredMediaCts = cts;
        var ct = cts.Token;
        var offerKey = offer.StableKey;
        var country = !string.IsNullOrWhiteSpace(offer.CountryCode) ? offer.CountryCode : "US";
        var cacheKey = $"{offer.SteamAppId ?? offer.Title}|{country}";

        if (_featuredMediaCache.TryGetValue(cacheKey, out var cached))
        {
            if (cached is not null)
                ApplyFeaturedSteamMedia(offerKey, cached, heroImg, screenshotsGrid, reviewsText, ct);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                uint? appId = null;
                if (uint.TryParse(offer.SteamAppId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    appId = parsed;
                else if (!string.IsNullOrWhiteSpace(offer.Title))
                    appId = await _featuredSteamSearch.FindAppIdByTitlesAsync([offer.Title], ct).ConfigureAwait(false);

                SteamStoreSearchMatch? media = null;
                if (appId is > 0 && !ct.IsCancellationRequested)
                    media = await _featuredSteamSearch.GetFeaturedOfferMediaAsync(appId.Value, country, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed || ct.IsCancellationRequested) return;
                    _featuredMediaCache[cacheKey] = media;
                    if (media is not null && string.Equals(_activeFeaturedOfferKey, offerKey, StringComparison.Ordinal))
                        ApplyFeaturedSteamMedia(offerKey, media, heroImg, screenshotsGrid, reviewsText, ct);
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private void ApplyFeaturedSteamMedia(
        string offerKey,
        SteamStoreSearchMatch media,
        Image heroImg,
        UniformGrid screenshotsGrid,
        TextBlock reviewsText,
        CancellationToken ct)
    {
        if (_closed || !string.Equals(_activeFeaturedOfferKey, offerKey, StringComparison.Ordinal)) return;

        // Upgrade hero banner to high-res Steam store capsules when available (matching Windows).
        if (media.StoreCapsuleUrls is { Count: > 0 } capsules)
        {
            var merged = capsules.Concat(_currentFeaturedHeroCandidates).Distinct(StringComparer.Ordinal).ToArray();
            _currentFeaturedHeroCandidates = merged;
            if (_lockedFeaturedScreenshotUrl is null)
                ShowFeaturedHeroCandidates(heroImg, merged);
        }

        if (media.ReviewSummary is { Count: > 0 } reviews)
        {
            reviewsText.Text = $"{reviews.Label} ({reviews.Count:N0})";
            reviewsText.IsVisible = true;
        }

        var shots = (media.StoreScreenshotUrls ?? []).Take(4).ToArray();
        if (shots.Length == 0) return;

        screenshotsGrid.Children.Clear();
        var active = AvaloniaAppearanceService.Current;
        var raisedBrush = AvaloniaAppearanceService.Brush(active, "RaisedBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var accentBrush = AvaloniaAppearanceService.Brush(active, "AccentBrush");

        foreach (var shotUrl in shots)
        {
            var capturedUrl = shotUrl;
            var thumbImg = new Image { Stretch = Stretch.UniformToFill };
            AvaloniaArtworkCache.LoadIntoImage(thumbImg, [capturedUrl], FeaturedScreenshotDecodeWidth, null, ct);

            var thumbBorder = new Border
            {
                Height = 64,
                Margin = new Thickness(0, 0, 5, 5),
                CornerRadius = new CornerRadius(3),
                Background = raisedBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = thumbImg
            };

            thumbBorder.PointerEntered += (_, _) =>
            {
                thumbBorder.BorderBrush = accentBrush;
                ShowFeaturedPreviewImage(capturedUrl);
            };
            thumbBorder.PointerExited += (_, _) =>
            {
                thumbBorder.BorderBrush = string.Equals(_lockedFeaturedScreenshotUrl, capturedUrl, StringComparison.Ordinal)
                    ? accentBrush
                    : lineBrush;
                if (_lockedFeaturedScreenshotUrl is { } locked)
                    ShowFeaturedPreviewImage(locked);
                else
                    HideFeaturedPreviewImage();
            };
            thumbBorder.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(thumbBorder).Properties.IsLeftButtonPressed) return;
                args.Handled = true;
                _lockedFeaturedScreenshotUrl = string.Equals(_lockedFeaturedScreenshotUrl, capturedUrl, StringComparison.Ordinal)
                    ? null
                    : capturedUrl;
                foreach (var child in screenshotsGrid.Children.OfType<Border>())
                    child.BorderBrush = ReferenceEquals(child, thumbBorder) && _lockedFeaturedScreenshotUrl is not null
                        ? accentBrush
                        : lineBrush;
                if (_lockedFeaturedScreenshotUrl is { } locked)
                    ShowFeaturedPreviewImage(locked);
                else
                    HideFeaturedPreviewImage();
            };

            screenshotsGrid.Children.Add(thumbBorder);
        }
        screenshotsGrid.IsVisible = true;
    }

    private void AddEditorialShelf(string heading, IReadOnlyList<GameOffer> items)
    {
        if (items.Count == 0) return;
        const int pageSize = 5;
        var totalPages = Math.Max(1, (int)Math.Ceiling(items.Count / (double)pageSize));
        var currentPage = 0;

        var pageLabel = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            IsVisible = totalPages > 1
        };
        pageLabel[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        Button MakeArrowButton(string pathData, string name)
        {
            var path = new global::Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(pathData),
                Width = 9,
                Height = 14,
                Margin = new Thickness(0),
                Stretch = Stretch.Uniform,
                StrokeThickness = 2,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            path[!global::Avalonia.Controls.Shapes.Shape.StrokeProperty] = this.GetResourceObservable("TextBrush").ToBinding();
            return new Button
            {
                Width = 34,
                Height = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = path,
                IsVisible = totalPages > 1
            };
        }

        var prevBtn = MakeArrowButton("M9,2 L3,8 L9,14", $"Previous {heading}");
        var nextBtn = MakeArrowButton("M3,2 L9,8 L3,14", $"Next {heading}");

        var headerControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { pageLabel, prevBtn, nextBtn }
        };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(new TextBlock { Text = heading, FontSize = 20, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(headerControls, 1);
        header.Children.Add(headerControls);

        var cardsGrid = new UniformGrid
        {
            Columns = pageSize,
            Rows = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, -12, 0),
            RenderTransform = new TranslateTransform(0, 0)
        };
        var slideViewport = new Border
        {
            ClipToBounds = true,
            Child = cardsGrid
        };

        DispatcherTimer? slideTimer = null;

        void RenderShelfPage(int direction)
        {
            cardsGrid.Children.Clear();
            var start = currentPage * pageSize;
            var slice = items.Skip(start).Take(pageSize).ToArray();
            foreach (var offer in slice)
            {
                var card = BuildShelfCard(offer);
                cardsGrid.Children.Add(card);
            }
            for (var pad = slice.Length; pad < pageSize; pad++)
                cardsGrid.Children.Add(new Border { IsHitTestVisible = false });

            pageLabel.Text = $"{currentPage + 1} / {totalPages}";
            prevBtn.IsEnabled = totalPages > 1;
            nextBtn.IsEnabled = totalPages > 1;

            if (direction != 0 && cardsGrid.RenderTransform is TranslateTransform tt)
            {
                slideTimer?.Stop();
                var startX = direction > 0 ? 54.0 : -54.0;
                tt.X = startX;
                cardsGrid.Opacity = 0.4;
                var startUtc = DateTime.UtcNow;
                const double durationMs = 210.0;
                slideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                slideTimer.Tick += (_, _) =>
                {
                    if (_closed) { slideTimer?.Stop(); return; }
                    var t = Math.Clamp((DateTime.UtcNow - startUtc).TotalMilliseconds / durationMs, 0.0, 1.0);
                    var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                    tt.X = startX * (1.0 - eased);
                    cardsGrid.Opacity = 0.4 + 0.6 * eased;
                    if (t >= 1.0)
                    {
                        tt.X = 0;
                        cardsGrid.Opacity = 1.0;
                        slideTimer?.Stop();
                    }
                };
                slideTimer.Start();
            }
        }

        prevBtn.Click += (_, _) =>
        {
            currentPage = (currentPage - 1 + totalPages) % totalPages;
            RenderShelfPage(direction: -1);
        };
        nextBtn.Click += (_, _) =>
        {
            currentPage = (currentPage + 1) % totalPages;
            RenderShelfPage(direction: 1);
        };

        RenderShelfPage(direction: 0);

        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(header);
        section.Children.Add(slideViewport);
        _editorialShelvesHost.Children.Add(section);
    }

    private Control BuildShelfCard(GameOffer offer)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var coverCandidates = AvaloniaCoreServices.GetOfferCoverImageCandidates(offer);
        if (coverCandidates.Count > 0)
            AvaloniaArtworkCache.LoadIntoImage(image, coverCandidates, GridCoverDecodeWidth, null, _lifetime.Token);

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, 12, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        var shelfMuted = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "MutedBrush");
        var shelfFallbackIcon = StorefrontIconView.Create(offer.Store, 26, shelfMuted);
        shelfFallbackIcon.Opacity = 0.55;
        shelfFallbackIcon.HorizontalAlignment = HorizontalAlignment.Center;
        shelfFallbackIcon.VerticalAlignment = VerticalAlignment.Center;

        var shelfStoreIcon = StorefrontIconView.Create(offer.Store, 15, Brushes.White);

        var thumb = new Border
        {
            Height = 108,
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    shelfFallbackIcon,
                    image,
                    new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(6),
                        Background = new SolidColorBrush(Color.Parse("#C80E1117")),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(5, 4),
                        Child = shelfStoreIcon
                    }
                }
            }
        };
        thumb[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var badgeText = offer.ShortKindLabel;
        var priceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            priceRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#A8D891")),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = new SolidColorBrush(Color.Parse("#142519"))
                }
            });
        }

        var priceStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!string.IsNullOrWhiteSpace(offer.OriginalPriceLabel))
        {
            var orig = new TextBlock
            {
                Text = offer.OriginalPriceLabel,
                FontSize = 10,
                TextDecorations = TextDecorations.Strikethrough,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            orig[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            priceStack.Children.Add(orig);
        }
        priceStack.Children.Add(new TextBlock
        {
            Text = FormatOfferPrice(offer, SelectedCurrencyCode),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right
        });
        Grid.SetColumn(priceStack, 1);
        priceRow.Children.Add(priceStack);

        var body = new StackPanel
        {
            Margin = new Thickness(10, 8, 10, 10),
            Spacing = 6,
            Children =
            {
                new TextBlock
                {
                    Text = offer.Title,
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 13,
                    MaxLines = 2,
                    Height = 36,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                priceRow
            }
        };

        card.Child = new StackPanel { Children = { thumb, body } };
        card.PointerPressed += (_, _) => OpenOfferUrl(offer.Url);
        return card;
    }

    private void RebuildRows(bool resetPage = false, bool forceSync = false)
    {
        if (_list is null || _closed) return;
        UpdateQuickTabStyles();
        UpdateViewModeVisuals();

        var filter = _filter.SelectedIndex;
        var storeKey = SelectedStoreFilterKey;
        var search = Find<TextBox>("SearchBox").Text?.Trim() ?? "";
        var offersSnapshot = _offers;
        var savedSnapshot = _saved;
        var generation = Interlocked.Increment(ref _filterGeneration);

        if (resetPage)
            _currentPage = 1;

        try { _filterCts?.Cancel(); _filterCts?.Dispose(); } catch { }
        _filterCts = null;

        if (forceSync || filter == 4 || offersSnapshot.Count <= AsyncFilterThreshold)
        {
            var matches = ComputeFilteredMatches(offersSnapshot, savedSnapshot, filter, storeKey, search, CancellationToken.None);
            ApplyFilteredMatches(matches, filter, generation);
            return;
        }

        var filterCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _filterCts = filterCts;
        var ct = filterCts.Token;

        _ = Task.Run(() =>
        {
            var matches = ComputeFilteredMatches(offersSnapshot, savedSnapshot, filter, storeKey, search, ct);
            if (ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed || ct.IsCancellationRequested || generation != _filterGeneration) return;
                ApplyFilteredMatches(matches, filter, generation);
            });
        }, ct);
    }

    private static CatalogMatch[] ComputeFilteredMatches(
        IReadOnlyList<GameOffer> offers,
        IReadOnlyList<OfferTrackedProduct> saved,
        int filter,
        string? storeKey,
        string search,
        CancellationToken ct)
    {
        var hasStore = !string.IsNullOrWhiteSpace(storeKey);
        var hasSearch = !string.IsNullOrEmpty(search);

        if (filter == 4)
        {
            var offersByKey = offers.ToLookup(offer => (offer.Provider, offer.OfferId, offer.CountryCode));
            var list = new List<CatalogMatch>(saved.Count);
            foreach (var s in saved)
            {
                if (ct.IsCancellationRequested) return [];
                if (hasStore && !MatchesStore(s.Store, storeKey!)) continue;
                if (hasSearch && !s.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)) continue;
                var matching = offersByKey[(s.Provider, s.ProductId, s.CountryCode)].FirstOrDefault();
                list.Add(new CatalogMatch(matching, s));
            }
            return list.ToArray();
        }

        Dictionary<(string Provider, string ProductId, string CountryCode), OfferTrackedProduct>? savedByKey = null;
        if (saved.Count > 0)
        {
            savedByKey = new Dictionary<(string, string, string), OfferTrackedProduct>(saved.Count);
            foreach (var s in saved)
                savedByKey.TryAdd((s.Provider, s.ProductId, s.CountryCode), s);
        }

        var matches = new List<CatalogMatch>(Math.Min(offers.Count, 256));
        foreach (var offer in offers)
        {
            if (ct.IsCancellationRequested) return [];
            var kindOk = filter switch
            {
                1 => offer.IsDiscount,
                2 => offer.Kind == GameOfferKind.Giveaway && !offer.IsComingSoon,
                3 => offer.IsComingSoon,
                _ => true
            };
            if (!kindOk) continue;
            if (hasStore && !MatchesStore(offer.Store, storeKey!)) continue;
            if (hasSearch && !offer.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)) continue;

            OfferTrackedProduct? tracked = null;
            savedByKey?.TryGetValue((offer.Provider, offer.OfferId, offer.CountryCode), out tracked);
            matches.Add(new CatalogMatch(offer, tracked));
        }
        return matches.ToArray();
    }

    private void ApplyFilteredMatches(CatalogMatch[] matches, int filter, int generation)
    {
        if (_closed || generation != _filterGeneration) return;
        _filteredMatches = matches;

        var totalPages = TotalPages;
        _currentPage = Math.Clamp(_currentPage, 1, totalPages);

        var countText = matches.Length.ToString("N0", CultureInfo.CurrentCulture);
        _catalogHeading.Text = filter switch
        {
            4 => $"Wishlist ({countText})",
            1 => $"Discounts ({countText})",
            2 => $"Free games ({countText})",
            3 => $"Coming soon ({countText})",
            _ => matches.Length > 0 ? $"Catalog ({countText})" : "Catalog"
        };

        RenderCurrentPage(scrollToCatalog: false);

        if (_featuredOffers.Count > 0 && _featuredSection.IsVisible)
            RenderFeaturedHero();
    }

    private void RenderCurrentPage(bool scrollToCatalog)
    {
        if (_closed) return;
        var total = _filteredMatches.Length;
        var totalPages = TotalPages;
        _currentPage = Math.Clamp(_currentPage, 1, totalPages);

        var old = GetSelectedRow();
        var currency = SelectedCurrencyCode;
        var isWishlist = _filter.SelectedIndex == 4;
        var showList = isWishlist || !_isGridView;
        var decodeWidth = showList ? ListCoverDecodeWidth : GridCoverDecodeWidth;

        var startIdx = (_currentPage - 1) * _pageSize;
        var count = Math.Clamp(total - startIdx, 0, _pageSize);
        var pageRows = new OfferRow[count];
        for (var i = 0; i < count; i++)
        {
            var match = _filteredMatches[startIdx + i];
            var row = CreateOfferRow(match, currency);
            var candidates = AvaloniaCoreServices.GetOfferCoverImageCandidates(match.Offer, match.Saved);
            if (candidates.Count > 0 && AvaloniaArtworkCache.TryGetCachedBitmap(candidates, decodeWidth, out var cachedBmp))
                row.CoverBitmap = cachedBmp;
            pageRows[i] = row;
        }

        _currentPageRows = pageRows;

        // Bind ONLY the active container so hidden visual trees are never materialized.
        if (showList)
        {
            _grid.ItemsSource = null;
            _list.ItemsSource = pageRows;
            var restored = pageRows.FirstOrDefault(row => old is not null && row.Title == old.Title && row.Store == old.Store)
                ?? pageRows.FirstOrDefault();
            _list.SelectedItem = restored;
            _selectedRow = restored;
        }
        else
        {
            _list.ItemsSource = null;
            _grid.ItemsSource = pageRows;
            _selectedRow = pageRows.FirstOrDefault(row => old is not null && row.Title == old.Title && row.Store == old.Store)
                ?? pageRows.FirstOrDefault();
        }

        UpdatePaginationUi(total, startIdx, count, totalPages);
        UpdateButtons();
        SchedulePageAndAdjacentArtworkLoad(pageRows, startIdx, decodeWidth);

        if (scrollToCatalog)
            _contentScroller.Offset = new Vector(_contentScroller.Offset.X, 0);
    }

    private static OfferRow CreateOfferRow(CatalogMatch match, string currency)
    {
        if (match.Offer is { } offer)
        {
            return new OfferRow(
                offer.Title,
                offer.Store,
                FormatOfferPrice(offer, currency),
                offer.Url,
                offer,
                match.Saved,
                ResolveOfferImageUrl(offer, match.Saved),
                offer.OriginalPriceLabel,
                offer.ShortKindLabel,
                offer.HistoricalLowContextLabel);
        }

        var saved = match.Saved!;
        return new OfferRow(
            saved.Title,
            saved.Store,
            "",
            saved.Presentation?.Url,
            null,
            saved,
            ResolveOfferImageUrl(null, saved));
    }

    private void UpdatePaginationUi(int total, int startIdx, int pageCount, int totalPages)
    {
        var hasItems = total > 0;
        var hasMultiplePages = totalPages > 1;
        var canPrev = _currentPage > 1;
        var canNext = _currentPage < totalPages;

        var rangeLabel = hasItems
            ? $"Showing {(startIdx + 1).ToString("N0", CultureInfo.CurrentCulture)}–{(startIdx + pageCount).ToString("N0", CultureInfo.CurrentCulture)} of {total.ToString("N0", CultureInfo.CurrentCulture)}"
            : "";
        var pageLabel = $"Page {_currentPage.ToString(CultureInfo.InvariantCulture)} / {totalPages.ToString(CultureInfo.InvariantCulture)}";

        _offerPageRangeText.Text = rangeLabel;
        _bottomPageRangeText.Text = rangeLabel;
        _pageIndicatorText.Text = pageLabel;
        _bottomPageIndicatorText.Text = pageLabel;

        _topPaginationPanel.IsVisible = hasItems;
        _bottomPaginationBar.IsVisible = hasMultiplePages;

        _prevPageButton.IsEnabled = canPrev;
        _nextPageButton.IsEnabled = canNext;
        _bottomPrevPageButton.IsEnabled = canPrev;
        _bottomNextPageButton.IsEnabled = canNext;
    }

    private void SchedulePageAndAdjacentArtworkLoad(OfferRow[] pageRows, int startIdx, int decodeWidth)
    {
        try { _pageArtworkCts?.Cancel(); _pageArtworkCts?.Dispose(); } catch { }
        var pageCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _pageArtworkCts = pageCts;
        var ct = pageCts.Token;

        // Collect missing images on the current page first.
        var missingRows = new List<(OfferRow Row, IReadOnlyList<string> Candidates)>();
        foreach (var row in pageRows)
        {
            if (row.CoverBitmap is not null) continue;
            var candidates = AvaloniaCoreServices.GetOfferCoverImageCandidates(row.Offer, row.Saved);
            if (candidates.Count > 0)
                missingRows.Add((row, candidates));
        }

        // Collect adjacent pages (Next page first, then Previous page — matching Windows OfferPageArtworkPreloader).
        var adjacentBatch = new List<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)>();
        var matches = _filteredMatches;
        var pageSize = _pageSize;

        void CollectSlice(int sliceStart)
        {
            if (sliceStart < 0 || sliceStart >= matches.Length) return;
            var sliceEnd = Math.Min(matches.Length, sliceStart + pageSize);
            for (var i = sliceStart; i < sliceEnd; i++)
            {
                var cands = AvaloniaCoreServices.GetOfferCoverImageCandidates(matches[i].Offer, matches[i].Saved);
                if (cands.Count > 0)
                    adjacentBatch.Add((cands, decodeWidth, false));
            }
        }

        CollectSlice(startIdx + pageSize);
        CollectSlice(startIdx - pageSize);

        if (missingRows.Count == 0 && adjacentBatch.Count == 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (missingRows.Count > 0)
                {
                    var tasks = new List<Task>(missingRows.Count);
                    foreach (var (targetRow, candidates) in missingRows)
                    {
                        if (ct.IsCancellationRequested) break;
                        tasks.Add(Task.Run(async () =>
                        {
                            if (ct.IsCancellationRequested) return;
                            var bmp = await AvaloniaArtworkCache.LoadBitmapAsync(candidates, decodeWidth, ct).ConfigureAwait(false);
                            if (bmp is not null && !ct.IsCancellationRequested)
                            {
                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (!_closed && !ct.IsCancellationRequested)
                                        targetRow.CoverBitmap = bmp;
                                });
                            }
                        }, ct));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                if (!ct.IsCancellationRequested && adjacentBatch.Count > 0)
                {
                    await AvaloniaArtworkCache.PreloadBatchAsync(adjacentBatch, allowNetwork: true, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private OfferRow? GetSelectedRow() =>
        (_list.IsVisible ? _list.SelectedItem as OfferRow : null)
        ?? _selectedRow
        ?? _currentPageRows.FirstOrDefault();

    private void UpdateViewModeVisuals()
    {
        var isWishlist = _filter.SelectedIndex == 4;
        _wishlistBackButton.IsVisible = isWishlist;
        _offersHeaderTitle.Text = isWishlist ? "Wishlist" : Loc.T("UiOffersHeading", "Offers");
        Find<Button>("CheckAlertsButton").IsVisible = isWishlist && _priceWatch is not null;

        var showList = isWishlist || !_isGridView;
        _grid.IsVisible = !showList;
        _list.IsVisible = showList;
        _priceWatchBar.IsVisible = isWishlist || !_isGridView;
        _gridViewToggle.IsChecked = _isGridView;
        _listViewToggle.IsChecked = !_isGridView;
        _gridViewToggle.IsVisible = !isWishlist;
        _listViewToggle.IsVisible = !isWishlist;

        var showEditorial = _offers.Count > 0
            && _filter.SelectedIndex == 0
            && string.IsNullOrWhiteSpace(SelectedStoreFilterKey)
            && string.IsNullOrWhiteSpace(Find<TextBox>("SearchBox").Text);
        _featuredSection.IsVisible = showEditorial && _featuredOffers.Count > 0;
        _editorialShelvesHost.IsVisible = showEditorial && _editorialShelvesHost.Children.Count > 0;
    }

    private static string? ResolveOfferImageUrl(GameOffer? offer, OfferTrackedProduct? saved)
    {
        var candidate = offer?.CoverImageUrl ?? offer?.ImageUrl ?? offer?.HeroImageUrl
            ?? saved?.Presentation?.CoverImageUrl ?? saved?.Presentation?.ImageUrl ?? saved?.Presentation?.HeroImageUrl;
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri.AbsoluteUri
            : null;
    }

    private void UpdateQuickTabStyles()
    {
        _wishlistCountBadge.Text = _saved.Count.ToString(CultureInfo.InvariantCulture);
        var headerWishlistBtn = Find<Button>("OfferWishlistHeaderButton");
        if (_filter.SelectedIndex == 4) headerWishlistBtn.Classes.Add("accent");
        else headerWishlistBtn.Classes.Remove("accent");
    }

    private void GridViewToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_isGridView) return;
        _isGridView = true;
        UpdateViewModeVisuals();
        RenderCurrentPage(scrollToCatalog: false);
        PersistOfferFilterPreferences();
    }

    private void ListViewToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (!_isGridView) return;
        _isGridView = false;
        UpdateViewModeVisuals();
        RenderCurrentPage(scrollToCatalog: false);
        PersistOfferFilterPreferences();
    }

    private void PageSizeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingPageSize || _pageSizeBox is null || _closed) return;
        if (_pageSizeBox.SelectedItem is not int size || !PageSizeOptions.Contains(size) || size == _pageSize)
            return;
        _pageSize = size;
        _currentPage = 1;
        RenderCurrentPage(scrollToCatalog: false);
        PersistOfferFilterPreferences();
    }

    private void PreviousPageClicked(object? sender, RoutedEventArgs e)
    {
        if (_currentPage <= 1) return;
        _currentPage--;
        RenderCurrentPage(scrollToCatalog: true);
    }

    private void NextPageClicked(object? sender, RoutedEventArgs e)
    {
        if (_currentPage >= TotalPages) return;
        _currentPage++;
        RenderCurrentPage(scrollToCatalog: true);
    }

    private void WishlistHeaderClicked(object? sender, RoutedEventArgs e)
    {
        if (_filter.SelectedIndex == 4)
            _filter.SelectedIndex = _previousFilterIndex is >= 0 and < 4 ? _previousFilterIndex : 0;
        else
        {
            _previousFilterIndex = _filter.SelectedIndex;
            _filter.SelectedIndex = 4;
        }
    }

    private void WishlistBackClicked(object? sender, RoutedEventArgs e) =>
        _filter.SelectedIndex = _previousFilterIndex is >= 0 and < 4 ? _previousFilterIndex : 0;

    private void FeaturedPrevClicked(object? sender, RoutedEventArgs e)
    {
        if (_featuredOffers.Count <= 1) return;
        _featuredIndex = (_featuredIndex - 1 + _featuredOffers.Count) % _featuredOffers.Count;
        RenderFeaturedHero();
    }

    private void FeaturedNextClicked(object? sender, RoutedEventArgs e)
    {
        if (_featuredOffers.Count <= 1) return;
        _featuredIndex = (_featuredIndex + 1) % _featuredOffers.Count;
        RenderFeaturedHero();
    }

    private void FeaturedHeroClicked(object? sender, PointerPressedEventArgs e)
    {
        if (_featuredOffers.Count == 0) return;
        OpenOfferUrl(_featuredOffers[Math.Clamp(_featuredIndex, 0, _featuredOffers.Count - 1)].Url);
    }

    private void FeaturedOpenClicked(object? sender, RoutedEventArgs e)
    {
        if (_featuredOffers.Count == 0) return;
        OpenOfferUrl(_featuredOffers[Math.Clamp(_featuredIndex, 0, _featuredOffers.Count - 1)].Url);
    }

    private async void FeaturedWishlistClicked(object? sender, RoutedEventArgs e)
    {
        if (_featuredOffers.Count == 0) return;
        var offer = _featuredOffers[Math.Clamp(_featuredIndex, 0, _featuredOffers.Count - 1)];
        await ToggleOfferWishlistAsync(offer, null);
    }

    private void GridCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: OfferRow row })
        {
            _selectedRow = row;
            if (_list.IsVisible)
                _list.SelectedItem = row;
            UpdateButtons();
            if (e.ClickCount >= 2)
                OpenOfferUrl(row.Link);
        }
    }

    private void RowOpenClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: OfferRow row })
            OpenOfferUrl(row.Link);
    }

    private async void RowWishlistClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: OfferRow row })
            await ToggleOfferWishlistAsync(row.Offer, row.Saved);
    }

    internal Action<string>? OpenInIntegratedBrowser { get; set; }

    private void OpenOfferUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !OfferUrlPolicy.IsTrustedOfferUrl(uri))
            return;
        if (OpenInIntegratedBrowser is { } openInternal)
        {
            openInternal(uri.AbsoluteUri);
            return;
        }
        _ = Launcher.LaunchUriAsync(uri);
    }

    private async Task ToggleOfferWishlistAsync(GameOffer? offer, OfferTrackedProduct? saved)
    {
        if (_store is null) return;
        await StartAsync(async ct =>
        {
            if (saved is null && offer is not null)
            {
                saved = _saved.FirstOrDefault(s =>
                    string.Equals(s.Provider, offer.Provider, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.ProductId, offer.OfferId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(s.CountryCode, offer.CountryCode, StringComparison.OrdinalIgnoreCase));
            }
            if (saved is not null)
                await _store.RemoveTrackedOfferAsync(saved.Provider, saved.ProductId, saved.CountryCode, ct);
            else if (offer is not null)
                await _store.SetOfferTrackedAsync(offer, true, ct);
            _saved = await _store.GetTrackedOffersAsync(ct);
            _coreServices?.UpdateCachedTrackedOffers(_saved);
            RebuildRows(resetPage: false, forceSync: _filter.SelectedIndex == 4);
        });
    }

    private static string FormatOfferPrice(GameOffer offer, string preferredCurrency)
    {
        var baseLabel = offer.CardPriceLabel;
        if (string.Equals(preferredCurrency, "AUTO", StringComparison.OrdinalIgnoreCase)
            || offer.CurrentPrice is not { } price
            || string.Equals(price.Currency, preferredCurrency, StringComparison.OrdinalIgnoreCase))
            return baseLabel;
        return string.IsNullOrEmpty(baseLabel) ? price.Currency : $"{baseLabel} ({price.Currency})";
    }

    private static bool MatchesStore(string? storeLabel, string storeKey)
    {
        if (string.IsNullOrWhiteSpace(storeLabel)) return false;
        var s = storeLabel.Trim();
        return storeKey switch
        {
            "steam" => s.Contains("Steam", StringComparison.OrdinalIgnoreCase),
            "epic" => s.Contains("Epic", StringComparison.OrdinalIgnoreCase),
            "gog" => s.Contains("GOG", StringComparison.OrdinalIgnoreCase),
            "humble" => s.Contains("Humble", StringComparison.OrdinalIgnoreCase),
            "gmg" => s.Contains("Green Man", StringComparison.OrdinalIgnoreCase) || s.Equals("GMG", StringComparison.OrdinalIgnoreCase),
            "playstation" => s.Contains("PlayStation", StringComparison.OrdinalIgnoreCase),
            "xbox" => s.Contains("Xbox", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private async void CurrencyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingCurrency || _currencyBox is null || _closed) return;
        if (_currencyBox.SelectedItem is not CurrencyMarketChoice choice) return;
        if (choice.DefaultCountry is { Length: 2 } country)
            Find<TextBox>("CountryBox").Text = country;
        if (_store is not null)
        {
            try
            {
                await _store.SetPreferenceAsync(CurrencyPreference, choice.Code, _lifetime.Token);
                if (choice.DefaultCountry is { Length: 2 } c)
                    await _store.SetPreferenceAsync(CountryPreference, c, _lifetime.Token);
            }
            catch (OperationCanceledException) { }
        }
        RenderCurrentPage(scrollToCatalog: false);
        if (_featuredOffers.Count > 0 && _featuredSection.IsVisible)
            RenderFeaturedHero();
    }

    private async void RefreshClicked(object? sender, RoutedEventArgs e) => await StartAsync(async ct =>
    {
        var entered = Find<TextBox>("CountryBox").Text?.Trim() ?? "";
        var country = entered.Length == 2 && entered.All(char.IsAsciiLetter)
            ? entered.ToUpperInvariant()
            : IsThereAnyDealOffersProvider.NormalizeCountry(LocalizationService.ProviderRegion.TwoLetterISORegionName);
        Find<TextBox>("CountryBox").Text = country;
        await _store!.SetPreferenceAsync(CountryPreference, country, ct);
        await _store.SetPreferenceAsync(CurrencyPreference, SelectedCurrencyCode, ct);
        _status.Text = "Refreshing store offers…";
        var result = await Task.Run(() => _catalog!.RefreshAsync(country, Stores, ct, forceRefresh: true), ct);
        var prepared = _coreServices?.UpdateCachedOffersFeed(country, result.Feed, _saved);
        ApplyFeed(result.Feed, prepared?.Editorial);
    });

    private async void WishlistClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedRow() is not { } row) return;
        await ToggleOfferWishlistAsync(row.Offer, row.Saved);
    }

    private async void SaveTargetClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedRow() is not { } row || _store is null) return;
        await StartAsync(async ct =>
        {
            var provider = row.Saved?.Provider ?? row.Offer?.Provider;
            var productId = row.Saved?.ProductId ?? row.Offer?.OfferId;
            var country = row.Saved?.CountryCode ?? row.Offer?.CountryCode ?? (Find<TextBox>("CountryBox").Text?.Trim().ToUpperInvariant() ?? "US");
            if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(productId)) return;

            if (row.Saved is null && row.Offer is not null)
                await _store.SetOfferTrackedAsync(row.Offer, true, ct);

            var currencyRef = row.Offer?.CurrentPrice ?? row.Saved?.TargetPrice ?? new OfferMoney(0, SelectedCurrencyCode == "AUTO" ? "USD" : SelectedCurrencyCode, 2);
            var rawText = _targetPriceBox.Text?.Trim() ?? "";
            OfferMoney? parsedTarget = null;
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                if (!CoreOfferTargetPriceParser.TryParse(rawText, currencyRef, CultureInfo.CurrentCulture, out parsedTarget, out var err))
                {
                    _status.Text = err;
                    return;
                }
            }

            var notify = _alertEnabledBox.IsChecked == true && parsedTarget is not null;
            await _store.SaveOfferWatchSettingsAsync(provider, productId, country, parsedTarget, notify, isEnabled: true, ct);
            _saved = await _store.GetTrackedOffersAsync(ct);
            _coreServices?.UpdateCachedTrackedOffers(_saved);
            RebuildRows(resetPage: false, forceSync: _filter.SelectedIndex == 4);
            _status.Text = parsedTarget is not null
                ? $"Price alert saved for '{row.Title}': notify at ≤ {parsedTarget.ToDisplayString()}."
                : $"Cleared target price alert for '{row.Title}'.";
        });
    }

    private async void CheckAlertsClicked(object? sender, RoutedEventArgs e)
    {
        if (_priceWatch is null) return;
        await StartAsync(async ct =>
        {
            var country = IsThereAnyDealOffersProvider.NormalizeCountry(Find<TextBox>("CountryBox").Text?.Trim() ?? "US");
            _status.Text = "Checking active Price Watch target alerts…";
            var result = await _priceWatch.CheckAsync(country, Stores, ct);
            if (result.TriggeredNotifications is { Count: > 0 } triggered)
            {
                var summary = string.Join(" · ", triggered.Take(3).Select(n => $"{n.Title}: {n.Message}"));
                _status.Text = $"{result.StatusMessage} {summary}";
            }
            else
            {
                _status.Text = result.StatusMessage;
            }
        });
    }

    private async Task LoadKeyStatusAsync(CancellationToken ct)
    {
        var configured = await _credentials!.GetApiKeyAsync(ct) is not null;
        if (!_closed)
            Find<TextBlock>("KeyStatus").Text = configured ? "API key saved for this profile." : "No API key saved for this profile.";
    }

    private async void SaveKeyClicked(object? sender, RoutedEventArgs e) => await StartAsync(async ct =>
    {
        if (_credentials is null) return;
        var input = Find<TextBox>("ApiKeyBox");
        var key = input.Text ?? "";
        input.Clear();
        await _credentials.SaveAsync(key, ct);
        await LoadKeyStatusAsync(ct);
    });

    private async void RemoveKeyClicked(object? sender, RoutedEventArgs e) => await StartAsync(async ct =>
    {
        if (_credentials is null) return;
        Find<TextBox>("ApiKeyBox").Clear();
        await _credentials.RemoveAsync(ct);
        await LoadKeyStatusAsync(ct);
    });

    private async void OpenClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || !TryGetSelectedLink(out var link)) return;
        await StartAsync(async _ =>
        {
            if (!await Launcher.LaunchUriAsync(link) && !_closed) _status.Text = "Could not open the system browser.";
        });
    }

    private bool TryGetSelectedLink(out Uri link)
    {
        link = null!;
        if (GetSelectedRow() is not { } row || !Uri.TryCreate(row.Link, UriKind.Absolute, out var uri)
            || !OfferUrlPolicy.IsTrustedOfferUrl(uri)) return false;
        link = uri;
        return true;
    }

    private Task StartAsync(Func<CancellationToken, Task> work)
    {
        if (_busy || _closed || _store is null || _catalog is null) return Task.CompletedTask;
        return _operation = RunAsync(work);
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        _busy = true;
        UpdateButtons();
        try { await work(_lifetime.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("Offers", "Could not complete the catalog operation.", error);
            if (!_closed) _status.Text = error.Message;
        }
        finally
        {
            _busy = false;
            if (!_closed) UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        var row = GetSelectedRow();
        var wishlist = Find<Button>("WishlistButton");
        wishlist.Content = row?.Saved is null
            ? Loc.T("UiOffersAddWishlist", "Add to wishlist")
            : Loc.T("UiOffersRemoveWishlist", "Remove from wishlist");
        wishlist.IsEnabled = !_busy && row is not null && (row.Offer is not null || row.Saved is not null);
        Find<Button>("RefreshButton").IsEnabled = !_busy;
        Find<Button>("CheckAlertsButton").IsEnabled = !_busy && _priceWatch is not null;
        Find<Button>("OpenButton").IsEnabled = !_busy && TryGetSelectedLink(out _);
        Find<Button>("SaveTargetButton").IsEnabled = !_busy && _store is not null && row is not null && (row.Offer is not null || row.Saved is not null);
        if (row?.Saved?.TargetPrice is { } target)
        {
            _targetPriceBox.Text = target.Amount.ToString($"F{target.FractionDigits}", CultureInfo.CurrentCulture);
            _alertEnabledBox.IsChecked = row.Saved.NotificationsEnabled;
        }
        else if (row is not null)
        {
            _targetPriceBox.Text = "";
        }
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        var text = Find<TextBox>("SearchBox").Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _searchDebounceTimer.Stop();
            RebuildRows(resetPage: true);
            return;
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void FilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_filter.SelectedIndex is >= 0 and < 4)
            _previousFilterIndex = _filter.SelectedIndex;
        RebuildRows(resetPage: true);
    }

    private void StoreFilterChanged(object? sender, SelectionChangedEventArgs e) => RebuildRows(resetPage: true);
    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_list is null) return;
        if (_list.SelectedItem is OfferRow row) _selectedRow = row;
        UpdateButtons();
    }
    private void OfferDoubleTapped(object? sender, TappedEventArgs e) => OpenClicked(null, new());
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
