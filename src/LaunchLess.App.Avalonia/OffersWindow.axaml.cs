using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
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
    private const int MaxCachedImages = 96;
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
    private readonly SemaphoreSlim _imageGate = new(4, 4);
    private readonly ListBox _list;
    private readonly ComboBox _filter;
    private readonly ComboBox _storeFilter;
    private readonly ComboBox _currencyBox;
    private readonly TextBlock _status;
    private readonly Border _featuredSection;
    private readonly StackPanel _featuredStrip;
    private readonly TextBox _targetPriceBox;
    private readonly CheckBox _alertEnabledBox;
    private readonly Button[] _quickTabButtons;
    private IReadOnlyList<GameOffer> _offers = [];
    private IReadOnlyList<OfferTrackedProduct> _saved = [];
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
        _filter = Find<ComboBox>("FilterBox");
        _storeFilter = Find<ComboBox>("StoreFilterBox");
        _currencyBox = Find<ComboBox>("CurrencyBox");
        _status = Find<TextBlock>("OfferStatus");
        _featuredSection = Find<Border>("FeaturedSection");
        _featuredStrip = Find<StackPanel>("FeaturedStrip");
        _targetPriceBox = Find<TextBox>("TargetPriceBox");
        _alertEnabledBox = Find<CheckBox>("AlertEnabledBox");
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
        Find<Button>("CheckAlertsButton").IsVisible = priceWatch is not null;
        UpdateQuickTabStyles();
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

    internal void ActivateEmbedded() => OnOpened(EventArgs.Empty);
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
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
            ApplyFeed(await _catalog.ReadCachedAsync(country, Stores, ct));
            if (_credentials is not null)
                await LoadKeyStatusAsync(ct);
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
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
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.Key == Key.Enter && _list.IsKeyboardFocusWithin) { e.Handled = true; OpenClicked(null, new()); }
        base.OnKeyDown(e);
    }

    private void ApplyFeed(OfferFeedSnapshot feed)
    {
        if (_closed) return;
        _offers = feed.Offers;
        _status.Text = feed.Offers.Count == 0 ? "No cached offers for this region. Select Refresh to fetch them."
            : LocalizationService.Translate(feed.StatusMessage);
        RebuildEditorialStrip();
        RebuildRows();
    }

    private void RebuildEditorialStrip()
    {
        if (_featuredSection is null || _featuredStrip is null || _closed) return;
        _featuredStrip.Children.Clear();
        if (_offers.Count == 0 || _filter.SelectedIndex == 4)
        {
            _featuredSection.IsVisible = false;
            return;
        }

        IReadOnlyList<GameOffer> picks = [];
        var subtitle = "";
        if (_editorialSelector is not null)
        {
            var editorial = _editorialSelector.Select(_offers, null, DateTimeOffset.UtcNow);
            var combined = editorial.Featured
                .Concat(editorial.TemporaryGiveaways.Take(2))
                .Concat(editorial.PopularDiscounts.Take(4))
                .DistinctBy(o => o.StableKey, StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();
            picks = combined;
            subtitle = $"{editorial.Featured.Count} featured · {editorial.TemporaryGiveaways.Count} giveaways · {editorial.PopularDiscounts.Count} popular";
        }
        if (picks.Count == 0)
        {
            picks = _offers
                .Where(o => o.IsDiscount || o.Kind == GameOfferKind.Giveaway)
                .OrderByDescending(o => o.DiscountPercent ?? (o.Kind == GameOfferKind.Giveaway ? 100 : 0))
                .Take(6)
                .ToArray();
            subtitle = $"{picks.Count} top deals";
        }

        if (picks.Count == 0)
        {
            _featuredSection.IsVisible = false;
            return;
        }

        Find<TextBlock>("FeaturedSubtitle").Text = subtitle;
        foreach (var offer in picks)
            _featuredStrip.Children.Add(BuildFeaturedCard(offer));
        _featuredSection.IsVisible = true;
    }

    private Control BuildFeaturedCard(GameOffer offer)
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var imageUrl = ResolveOfferImageUrl(offer, null);
        if (!string.IsNullOrWhiteSpace(imageUrl))
            _ = LoadImageIntoAsync(imageUrl, bitmap => image.Source = bitmap);

        var badgeText = offer.ShortKindLabel;
        var card = new Border
        {
            Width = 216,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        var thumb = new Border
        {
            Height = 86,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Child = image
        };
        thumb[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var badge = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(7, 2),
            Child = new TextBlock { Text = badgeText, FontSize = 10, FontWeight = FontWeight.Bold }
        };
        badge[!Border.BackgroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();

        var priceText = new TextBlock
        {
            Text = offer.CardPriceLabel,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };

        var bottomRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
        bottomRow.Children.Add(badge);
        Grid.SetColumn(priceText, 1);
        priceText.HorizontalAlignment = HorizontalAlignment.Right;
        bottomRow.Children.Add(priceText);

        var storeCaption = new TextBlock { Text = offer.StoreBadgeLabel, FontSize = 10 };
        storeCaption[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        card.Child = new StackPanel
        {
            Spacing = 5,
            Children =
            {
                thumb,
                new TextBlock { Text = offer.Title, FontWeight = FontWeight.SemiBold, FontSize = 12, MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis },
                storeCaption,
                bottomRow
            }
        };

        card.PointerPressed += (_, _) =>
        {
            if (_list.ItemsSource is IEnumerable<OfferRow> rows)
            {
                var match = rows.FirstOrDefault(r => r.Offer?.StableKey == offer.StableKey);
                if (match is not null)
                {
                    _list.SelectedItem = match;
                    _list.ScrollIntoView(match);
                    return;
                }
            }
            if (Uri.TryCreate(offer.Url, UriKind.Absolute, out var uri) && OfferUrlPolicy.IsTrustedOfferUrl(uri))
                _ = Launcher.LaunchUriAsync(uri);
        };
        return card;
    }

    private void RebuildRows()
    {
        if (_list is null || _closed) return;
        UpdateQuickTabStyles();
        if (_featuredSection is not null)
            _featuredSection.IsVisible = _filter.SelectedIndex != 4 && _featuredStrip.Children.Count > 0;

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
        _list.SelectedItem = visible.FirstOrDefault(row => old is not null && row.Title == old.Title && row.Store == old.Store) ?? visible.FirstOrDefault();
        UpdateButtons();

        // Kick off bounded async cover loading for visible rows (first 40 to keep UI crisp)
        foreach (var row in visible.Take(40))
        {
            if (string.IsNullOrWhiteSpace(row.ImageUrl)) continue;
            var targetRow = row;
            _ = LoadImageIntoAsync(row.ImageUrl, bitmap => targetRow.CoverBitmap = bitmap);
        }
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

    private async Task LoadImageIntoAsync(string url, Action<Bitmap?> apply)
    {
        if (_closed) return;
        if (_imageCache.TryGetValue(url, out var cached))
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
                if (_closed || _imageCache.TryGetValue(url, out cached))
                {
                    if (cached is not null && !_closed) Dispatcher.UIThread.Post(() => { if (!_closed) apply(cached); });
                    return;
                }
                using var resp = await SharedImageHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength is > MaxImageBytes)
                {
                    _imageCache.TryAdd(url, null);
                    return;
                }
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length == 0 || bytes.Length > MaxImageBytes || _closed) return;
                using var ms = new MemoryStream(bytes, writable: false);
                var bitmap = Bitmap.DecodeToWidth(ms, 220);
                if (_imageCache.Count >= MaxCachedImages)
                {
                    bitmap.Dispose();
                    return;
                }
                if (_imageCache.TryAdd(url, bitmap))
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
        _quickTabButtons[4].Content = _saved.Count > 0 ? $"Wishlist ({_saved.Count})" : "Wishlist";
        for (var i = 0; i < _quickTabButtons.Length; i++)
        {
            if (i == _filter.SelectedIndex) _quickTabButtons[i].Classes.Add("accent");
            else _quickTabButtons[i].Classes.Remove("accent");
        }
    }

    private void QuickTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string raw } && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            _filter.SelectedIndex = Math.Clamp(index, 0, _filter.ItemCount - 1);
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
            try { await _store.SetPreferenceAsync(CurrencyPreference, choice.Code, _lifetime.Token); }
            catch (OperationCanceledException) { }
        }
        RebuildRows();
    }

    private async void RefreshClicked(object? sender, RoutedEventArgs e) => await StartAsync(async ct =>
    {
        var entered = Find<TextBox>("CountryBox").Text?.Trim() ?? "";
        if (entered.Length != 2 || !entered.All(char.IsAsciiLetter))
        {
            _status.Text = "Use a two-letter store country code.";
            return;
        }
        var country = entered.ToUpperInvariant();
        await _store!.SetPreferenceAsync(CountryPreference, country, ct);
        await _store.SetPreferenceAsync(CurrencyPreference, SelectedCurrencyCode, ct);
        _status.Text = "Refreshing store offers…";
        ApplyFeed((await _catalog!.RefreshAsync(country, Stores, ct, forceRefresh: true)).Feed);
    });

    private async void WishlistClicked(object? sender, RoutedEventArgs e)
    {
        if (_list.SelectedItem is not OfferRow row) return;
        await StartAsync(async ct =>
        {
            if (row.Saved is { } saved)
                await _store!.RemoveTrackedOfferAsync(saved.Provider, saved.ProductId, saved.CountryCode, ct);
            else if (row.Offer is { } offer)
                await _store!.SetOfferTrackedAsync(offer, true, ct);
            _saved = await _store!.GetTrackedOffersAsync(ct);
            RebuildRows();
        });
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

            // Ensure the item is tracked in Wishlist before saving a target price watch rule.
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
    private void FilterChanged(object? sender, SelectionChangedEventArgs e) => RebuildRows();
    private void StoreFilterChanged(object? sender, SelectionChangedEventArgs e) => RebuildRows();
    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_list is not null) UpdateButtons(); }
    private void OfferDoubleTapped(object? sender, TappedEventArgs e) => OpenClicked(null, new());
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
