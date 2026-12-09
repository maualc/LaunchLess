using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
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

internal sealed partial class OffersWindow : Window
{
    private const string CountryPreference = "offers.country";
    private const string CurrencyPreference = "offers.currency";
    private const int MaxCachedImages = 160;
    private const long MaxImageBytes = 6L * 1024 * 1024;
    private static readonly IReadOnlySet<string> Stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "steam", "epic", "gog", "gmg", "humble", "xbox", "playstation" };
    private static readonly HttpClient SharedImageHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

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
    private readonly OfferEditorialSelector? _editorialSelector;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, Bitmap?> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _imageGate = new(5, 5);
    private readonly ListBox _list;
    private readonly ItemsControl _grid;
    private readonly ComboBox _filter;
    private readonly ComboBox _storeFilter;
    private readonly ComboBox _currencyBox;
    private readonly TextBlock _status;
    private readonly Border _featuredSection;
    private readonly StackPanel _featuredStrip;
    private readonly StackPanel _editorialShelvesHost;
    private readonly TextBox _targetPriceBox;
    private readonly CheckBox _alertEnabledBox;
    private readonly Button[] _quickTabButtons;
    private readonly ToggleButton _gridViewToggle;
    private readonly ToggleButton _listViewToggle;
    private readonly Border _priceWatchBar;
    private readonly Border _offersEmptyNotice;
    private readonly TextBlock _offersEmptyNoticeText;
    private readonly TextBlock _wishlistCountBadge;
    private readonly TextBlock _offersHeaderTitle;
    private readonly TextBlock _catalogHeading;
    private readonly Button _wishlistBackButton;
    private readonly StackPanel _modalFooterRow;
    private IReadOnlyList<GameOffer> _offers = [];
    private IReadOnlyList<OfferTrackedProduct> _saved = [];
    private IReadOnlyList<GameOffer> _featuredOffers = [];
    private int _featuredIndex;
    private int _previousFilterIndex;
    private bool _isGridView = true;
    private bool _autoRefreshTriggered;
    private Task _operation = Task.CompletedTask;
    private bool _busy;
    private bool _closed;
    private bool _syncingCurrency;

    public OffersWindow() : this(null, null) { }

    internal OffersWindow(
        LibraryStore? store,
        OffersCatalogService? catalog,
        ProtectedOfferApiKey? credentials = null,
        CoreOfferPriceWatchService? priceWatch = null)
    {
        (_store, _catalog) = (store, catalog);
        _credentials = credentials;
        _priceWatch = priceWatch;
        try { _editorialSelector = new OfferEditorialSelector(OfferPopularityCatalog.LoadBuiltIn()); }
        catch { _editorialSelector = null; }

        AvaloniaXamlLoader.Load(this);
        _list = Find<ListBox>("OffersList");
        _grid = Find<ItemsControl>("OffersGrid");
        _filter = Find<ComboBox>("FilterBox");
        _storeFilter = Find<ComboBox>("StoreFilterBox");
        _currencyBox = Find<ComboBox>("CurrencyBox");
        _status = Find<TextBlock>("OfferStatus");
        _featuredSection = Find<Border>("FeaturedSection");
        _featuredStrip = Find<StackPanel>("FeaturedStrip");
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
        _wishlistBackButton = Find<Button>("WishlistBackButton");
        _modalFooterRow = Find<StackPanel>("ModalFooterRow");
        _quickTabButtons =
        [
            Find<Button>("TabAllButton"),
            Find<Button>("TabDiscountsButton"),
            Find<Button>("TabFreeButton"),
            Find<Button>("TabComingSoonButton"),
            Find<Button>("TabWishlistButton")
        ];

        _filter.ItemsSource = new[] { "All offers", "Discounts", "Free games", "Coming soon", "Wishlist" };
        _filter.SelectedIndex = 0;
        _storeFilter.ItemsSource = StoreFilterChoices;
        _storeFilter.SelectedIndex = 0;
        _currencyBox.ItemsSource = CurrencyChoices;
        _currencyBox.SelectedIndex = 0;
        Find<Expander>("CredentialsPanel").IsVisible = credentials is not null;
        UpdateQuickTabStyles();
        UpdateViewModeVisuals();
        Opened += (_, _) => _list.Focus();
    }

    internal Task FinishPendingWorkAsync() => _operation;

    internal string SelectedCurrencyCode => (_currencyBox.SelectedItem as CurrencyMarketChoice)?.Code ?? "AUTO";
    internal string? SelectedStoreFilterKey => (_storeFilter.SelectedItem as StoreFilterChoice)?.StoreKey;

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

        _ = StartAsync(async ct =>
        {
            await _catalog!.InitializeAsync(ct);
            var stored = await _store!.GetPreferenceAsync(CountryPreference, ct);
            var storedCurrency = await _store.GetPreferenceAsync(CurrencyPreference, ct);
            var country = IsThereAnyDealOffersProvider.NormalizeCountry(stored ?? LocalizationService.ProviderRegion.TwoLetterISORegionName);
            if (_closed) return;
            _syncingCurrency = true;
            try
            {
                Find<TextBox>("CountryBox").Text = country;
                if (!string.IsNullOrWhiteSpace(storedCurrency))
                    SelectCurrency(storedCurrency);
            }
            finally { _syncingCurrency = false; }
            _saved = await _store.GetTrackedOffersAsync(ct);
            var cached = await _catalog.ReadCachedAsync(country, Stores, ct);
            ApplyFeed(cached);
            if (_credentials is not null)
                await LoadKeyStatusAsync(ct);

            // Auto-import offers in the background when cache is empty or missing store feeds,
            // without blocking FinishPendingWorkAsync() for fast headless checks.
            if (!_autoRefreshTriggered && !_closed)
            {
                var needsAutoFetch = cached.Offers.Count == 0
                    || await _catalog.HasMissingStoreSourceCacheAsync(country, Stores, ct);
                if (needsAutoFetch)
                {
                    _autoRefreshTriggered = true;
                    _ = TriggerBackgroundAutoRefreshAsync(country);
                }
            }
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
            if (!_closed)
                Dispatcher.UIThread.Post(() => { if (!_closed) ApplyFeed(result.Feed); });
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
            if (!_closed) ApplyFeed(feed);
        });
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
        if (_catalog is not null)
        {
            _catalog.FeedUpdated -= OnCatalogFeedUpdated;
            _catalog.RefreshProgressChanged -= OnCatalogRefreshProgress;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
        foreach (var bitmap in _imageCache.Values)
            bitmap?.Dispose();
        _imageCache.Clear();
        _imageGate.Dispose();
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
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down when _list.ItemCount > 0:
                _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _list.ItemCount - 1);
                _list.ScrollIntoView(_list.SelectedIndex);
                _list.Focus();
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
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

    private void ApplyFeed(OfferFeedSnapshot feed)
    {
        if (_closed) return;
        _offers = feed.Offers;
        _status.Text = feed.Offers.Count == 0
            ? "No cached offers for this region. Select Refresh to fetch them."
            : LocalizationService.Translate(feed.StatusMessage);
        _offersEmptyNotice.IsVisible = feed.Offers.Count == 0 && _filter.SelectedIndex != 4;
        if (feed.Offers.Count == 0)
            _offersEmptyNoticeText.Text = _status.Text;
        RebuildEditorialContent();
        RebuildRows();
    }

    private void RebuildEditorialContent()
    {
        if (_featuredSection is null || _editorialShelvesHost is null || _closed) return;
        _editorialShelvesHost.Children.Clear();
        _featuredStrip.Children.Clear();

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

        if (_editorialSelector is not null)
        {
            var editorial = _editorialSelector.Select(_offers, null, DateTimeOffset.UtcNow);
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
        Find<TextBlock>("FeaturedHeroStoreBadge").Text = offer.StoreBadgeLabel;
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
        heroImg.Source = null;
        var heroUrl = offer.HeroImageUrl ?? offer.ImageUrl ?? offer.CoverImageUrl;
        if (!string.IsNullOrWhiteSpace(heroUrl)
            && Uri.TryCreate(heroUrl, UriKind.Absolute, out var heroUri)
            && heroUri.Scheme == Uri.UriSchemeHttps)
        {
            var expectedIndex = _featuredIndex;
            _ = LoadImageIntoAsync(heroUri.AbsoluteUri, bitmap =>
            {
                if (_featuredIndex == expectedIndex && !_closed)
                    heroImg.Source = bitmap;
            }, decodeWidth: 960);
        }

        // Pagination dots
        var dots = Find<StackPanel>("FeaturedDotsPanel");
        dots.Children.Clear();
        var canMove = _featuredOffers.Count > 1;
        Find<Button>("FeaturedPrevButton").IsVisible = canMove;
        Find<Button>("FeaturedNextButton").IsVisible = canMove;
        dots.IsVisible = canMove;
        for (var i = 0; i < _featuredOffers.Count; i++)
        {
            var idx = i;
            var isActive = idx == _featuredIndex;
            var dot = new Border
            {
                Width = isActive ? 22 : 8,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Cursor = new Cursor(StandardCursorType.Hand),
                Opacity = isActive ? 1.0 : 0.35
            };
            dot[!Border.BackgroundProperty] = this.GetResourceObservable(isActive ? "AccentBrush" : "TextBrush").ToBinding();
            dot.PointerPressed += (_, _) =>
            {
                _featuredIndex = idx;
                RenderFeaturedHero();
            };
            dots.Children.Add(dot);
        }
    }

    private void AddEditorialShelf(string heading, IReadOnlyList<GameOffer> items)
    {
        if (items.Count == 0) return;
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (var offer in items)
            strip.Children.Add(BuildShelfCard(offer));

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = strip
        };

        var section = new StackPanel { Spacing = 10 };
        section.Children.Add(new TextBlock { Text = heading, FontSize = 20, FontWeight = FontWeight.SemiBold });
        section.Children.Add(scroller);
        _editorialShelvesHost.Children.Add(section);
    }

    private Control BuildShelfCard(GameOffer offer)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var imageUrl = ResolveOfferImageUrl(offer, null);
        if (!string.IsNullOrWhiteSpace(imageUrl))
            _ = LoadImageIntoAsync(imageUrl, bitmap => image.Source = bitmap, decodeWidth: 320);

        var card = new Border
        {
            Width = 212,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        var thumb = new Border
        {
            Height = 108,
            ClipToBounds = true,
            Child = new Grid
            {
                Children =
                {
                    new TextBlock
                    {
                        Text = offer.StoreBadgeLabel,
                        FontSize = 11,
                        FontWeight = FontWeight.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Opacity = 0.55
                    },
                    image,
                    new Border
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(6),
                        Background = new SolidColorBrush(Color.Parse("#C80E1117")),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 2),
                        Child = new TextBlock
                        {
                            Text = offer.StoreBadgeLabel,
                            FontSize = 10,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = Brushes.White
                        }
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

    private void RebuildRows()
    {
        if (_list is null || _closed) return;
        UpdateQuickTabStyles();
        UpdateViewModeVisuals();

        var old = _list.SelectedItem as OfferRow;
        var filter = _filter.SelectedIndex;
        var storeKey = SelectedStoreFilterKey;
        var currency = SelectedCurrencyCode;
        var savedByKey = _saved.ToLookup(saved => (saved.Provider, saved.ProductId, saved.CountryCode));
        var offersByKey = _offers.ToLookup(offer => (offer.Provider, offer.OfferId, offer.CountryCode));

        IEnumerable<OfferRow> rows = filter == 4
            ? _saved.Select(saved =>
            {
                var matching = offersByKey[(saved.Provider, saved.ProductId, saved.CountryCode)].FirstOrDefault();
                return new OfferRow(
                    saved.Title,
                    saved.Store,
                    matching is not null ? FormatOfferPrice(matching, currency) : "",
                    matching?.Url ?? saved.Presentation?.Url,
                    matching,
                    saved,
                    ResolveOfferImageUrl(matching, saved),
                    matching?.OriginalPriceLabel,
                    matching?.ShortKindLabel,
                    matching?.HistoricalLowContextLabel);
            })
            : _offers.Where(offer => filter switch
            {
                1 => offer.IsDiscount,
                2 => offer.Kind == GameOfferKind.Giveaway && !offer.IsComingSoon,
                3 => offer.IsComingSoon,
                _ => true
            }).Select(offer =>
            {
                var saved = savedByKey[(offer.Provider, offer.OfferId, offer.CountryCode)].FirstOrDefault();
                return new OfferRow(
                    offer.Title,
                    offer.Store,
                    FormatOfferPrice(offer, currency),
                    offer.Url,
                    offer,
                    saved,
                    ResolveOfferImageUrl(offer, saved),
                    offer.OriginalPriceLabel,
                    offer.ShortKindLabel,
                    offer.HistoricalLowContextLabel);
            });

        if (!string.IsNullOrWhiteSpace(storeKey))
            rows = rows.Where(row => MatchesStore(row.Store, storeKey));

        var search = Find<TextBox>("SearchBox").Text?.Trim();
        var visible = rows.Where(row => string.IsNullOrEmpty(search) || row.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();

        _list.ItemsSource = visible;
        _grid.ItemsSource = visible;
        _list.SelectedItem = visible.FirstOrDefault(row => old is not null && row.Title == old.Title && row.Store == old.Store) ?? visible.FirstOrDefault();

        _catalogHeading.Text = filter switch
        {
            4 => $"Wishlist ({visible.Length})",
            1 => $"Discounts ({visible.Length})",
            2 => $"Free games ({visible.Length})",
            3 => $"Coming soon ({visible.Length})",
            _ => visible.Length > 0 ? $"Catalog ({visible.Length})" : "Catalog"
        };

        UpdateButtons();
        if (_featuredOffers.Count > 0 && _featuredSection.IsVisible)
            RenderFeaturedHero();

        foreach (var row in visible.Take(60))
        {
            if (string.IsNullOrWhiteSpace(row.ImageUrl)) continue;
            var targetRow = row;
            _ = LoadImageIntoAsync(row.ImageUrl, bitmap => targetRow.CoverBitmap = bitmap, decodeWidth: 320);
        }
    }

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

    private async Task LoadImageIntoAsync(string url, Action<Bitmap?> apply, int decodeWidth = 320)
    {
        if (_closed) return;
        var cacheKey = $"{decodeWidth}:{url}";
        if (_imageCache.TryGetValue(cacheKey, out var cached))
        {
            if (cached is not null) Dispatcher.UIThread.Post(() => { if (!_closed) apply(cached); });
            return;
        }
        var ct = _lifetime.Token;
        try
        {
            await _imageGate.WaitAsync(ct);
            try
            {
                if (_closed || _imageCache.TryGetValue(cacheKey, out cached))
                {
                    if (cached is not null && !_closed) Dispatcher.UIThread.Post(() => { if (!_closed) apply(cached); });
                    return;
                }
                using var resp = await SharedImageHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength is > MaxImageBytes)
                {
                    _imageCache.TryAdd(cacheKey, null);
                    return;
                }
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes || _closed) return;
                using var ms = new MemoryStream(bytes, writable: false);
                var bitmap = Bitmap.DecodeToWidth(ms, decodeWidth);
                if (_imageCache.Count >= MaxCachedImages)
                {
                    bitmap.Dispose();
                    return;
                }
                if (_imageCache.TryAdd(cacheKey, bitmap))
                    Dispatcher.UIThread.Post(() => { if (!_closed) apply(bitmap); });
                else
                    bitmap.Dispose();
            }
            finally { _imageGate.Release(); }
        }
        catch { }
    }

    private void UpdateQuickTabStyles()
    {
        if (_quickTabButtons is null) return;
        _wishlistCountBadge.Text = _saved.Count.ToString(CultureInfo.InvariantCulture);
        _quickTabButtons[4].Content = _saved.Count > 0 ? $"Wishlist ({_saved.Count})" : "Wishlist";
        for (var i = 0; i < _quickTabButtons.Length; i++)
        {
            if (i == _filter.SelectedIndex) _quickTabButtons[i].Classes.Add("accent");
            else _quickTabButtons[i].Classes.Remove("accent");
        }
        var headerWishlistBtn = Find<Button>("OfferWishlistHeaderButton");
        if (_filter.SelectedIndex == 4) headerWishlistBtn.Classes.Add("accent");
        else headerWishlistBtn.Classes.Remove("accent");
    }

    private void QuickTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string raw } && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            _filter.SelectedIndex = Math.Clamp(index, 0, _filter.ItemCount - 1);
    }

    private void GridViewToggleClicked(object? sender, RoutedEventArgs e)
    {
        _isGridView = true;
        UpdateViewModeVisuals();
    }

    private void ListViewToggleClicked(object? sender, RoutedEventArgs e)
    {
        _isGridView = false;
        UpdateViewModeVisuals();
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
            _list.SelectedItem = row;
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

    private void OpenOfferUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !OfferUrlPolicy.IsTrustedOfferUrl(uri))
            return;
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
            RebuildRows();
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
        RebuildRows();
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
        ApplyFeed((await _catalog!.RefreshAsync(country, Stores, ct, forceRefresh: true)).Feed);
    });

    private async void WishlistClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not OfferRow row) return;
        await ToggleOfferWishlistAsync(row.Offer, row.Saved);
    }

    private async void SaveTargetClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not OfferRow row || _store is null) return;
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
            RebuildRows();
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
        if (_list.SelectedItem is not OfferRow row || !Uri.TryCreate(row.Link, UriKind.Absolute, out var uri)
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
        var row = _list.SelectedItem as OfferRow;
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

    private void SearchChanged(object? sender, TextChangedEventArgs e) => RebuildRows();
    private void FilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_filter.SelectedIndex is >= 0 and < 4)
            _previousFilterIndex = _filter.SelectedIndex;
        RebuildRows();
    }
    private void StoreFilterChanged(object? sender, SelectionChangedEventArgs e) => RebuildRows();
    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_list is not null) UpdateButtons(); }
    private void OfferDoubleTapped(object? sender, TappedEventArgs e) => OpenClicked(null, new());
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
