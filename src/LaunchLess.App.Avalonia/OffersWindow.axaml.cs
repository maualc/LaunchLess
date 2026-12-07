using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record OfferRow(string Title, string Store, string Price, string? Link, GameOffer? Offer, OfferTrackedProduct? Saved);

internal sealed partial class OffersWindow : Window
{
    private const string CountryPreference = "offers.country";
    private const string CurrencyPreference = "offers.currency";
    private static readonly IReadOnlySet<string> Stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "steam", "epic", "gog", "gmg", "humble", "xbox", "playstation" };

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
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ListBox _list;
    private readonly ComboBox _filter;
    private readonly ComboBox _storeFilter;
    private readonly ComboBox _currencyBox;
    private readonly TextBlock _status;
    private IReadOnlyList<GameOffer> _offers = [];
    private IReadOnlyList<OfferTrackedProduct> _saved = [];
    private Task _operation = Task.CompletedTask;
    private bool _busy;
    private bool _closed;
    private bool _syncingCurrency;

    public OffersWindow() : this(null, null) { }

    internal OffersWindow(LibraryStore? store, OffersCatalogService? catalog, ProtectedOfferApiKey? credentials = null)
    {
        (_store, _catalog) = (store, catalog);
        _credentials = credentials;
        AvaloniaXamlLoader.Load(this);
        _list = Find<ListBox>("OffersList");
        _filter = Find<ComboBox>("FilterBox");
        _storeFilter = Find<ComboBox>("StoreFilterBox");
        _currencyBox = Find<ComboBox>("CurrencyBox");
        _status = Find<TextBlock>("OfferStatus");
        _filter.ItemsSource = new[] { "All offers", "Discounts", "Free games", "Coming soon", "Wishlist" };
        _filter.SelectedIndex = 0;
        _storeFilter.ItemsSource = StoreFilterChoices;
        _storeFilter.SelectedIndex = 0;
        _currencyBox.ItemsSource = CurrencyChoices;
        _currencyBox.SelectedIndex = 0;
        Find<Expander>("CredentialsPanel").IsVisible = credentials is not null;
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
        RebuildRows();
    }

    private void RebuildRows()
    {
        if (_list is null || _closed) return;
        var old = _list.SelectedItem as OfferRow;
        var filter = _filter.SelectedIndex;
        var storeKey = SelectedStoreFilterKey;
        var currency = SelectedCurrencyCode;
        var savedByKey = _saved.ToLookup(saved => (saved.Provider, saved.ProductId, saved.CountryCode));
        var offersByKey = _offers.ToLookup(offer => (offer.Provider, offer.OfferId, offer.CountryCode));
        var rows = filter == 4 ? _saved.Select(saved =>
            {
                var matching = offersByKey[(saved.Provider, saved.ProductId, saved.CountryCode)].FirstOrDefault();
                return new OfferRow(saved.Title, saved.Store, matching?.CurrentPriceLabel ?? "",
                    matching?.Url ?? saved.Presentation?.Url, matching, saved);
            })
            : _offers.Where(offer => filter switch
            {
                1 => offer.IsDiscount,
                2 => offer.Kind == GameOfferKind.Giveaway && !offer.IsComingSoon,
                3 => offer.IsComingSoon,
                _ => true
            }).Select(offer => new OfferRow(offer.Title, offer.Store,
                FormatOfferPrice(offer, currency),
                offer.Url, offer, savedByKey[(offer.Provider, offer.OfferId, offer.CountryCode)].FirstOrDefault()));

        if (!string.IsNullOrWhiteSpace(storeKey))
            rows = rows.Where(row => MatchesStore(row.Store, storeKey));

        var search = Find<TextBox>("SearchBox").Text?.Trim();
        var visible = rows.Where(row => string.IsNullOrEmpty(search) || row.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        _list.ItemsSource = visible;
        _list.SelectedItem = visible.FirstOrDefault(row => old is not null && row.Title == old.Title && row.Store == old.Store) ?? visible.FirstOrDefault();
        UpdateButtons();
    }

    private static string FormatOfferPrice(GameOffer offer, string preferredCurrency)
    {
        var baseLabel = string.Join(" · ", new[] { offer.CurrentPriceLabel, offer.ShortKindLabel }.Where(text => !string.IsNullOrEmpty(text)));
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
        Find<Button>("OpenButton").IsEnabled = !_busy && TryGetSelectedLink(out _);
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e) => RebuildRows();
    private void FilterChanged(object? sender, SelectionChangedEventArgs e) => RebuildRows();
    private void StoreFilterChanged(object? sender, SelectionChangedEventArgs e) => RebuildRows();
    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_list is not null) UpdateButtons(); }
    private void OfferDoubleTapped(object? sender, TappedEventArgs e) => OpenClicked(null, new());
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
