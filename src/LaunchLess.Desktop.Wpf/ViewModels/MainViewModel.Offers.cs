using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Infrastructure;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Data;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private const string GamePassOfferStoreFilter = "gamepass";
    private readonly OffersCatalogService? _offersService;
    private IReadOnlyDictionary<string, long> _offerProductLinks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    private bool _loadingOfferSettings;
    private bool _isRefreshingOffers;
    private bool _itadKeyConfigured;
    private bool _offersAutoRefresh = true;
    private bool _offerSteamEnabled = true;
    private bool _offerEpicEnabled = true;
    private bool _offerGogEnabled = true;
    private bool _offerGmgEnabled = true;
    private bool _offerHumbleEnabled = true;
    private bool _offerXboxEnabled = true;
    private bool _offerPlayStationEnabled;
    private string _selectedOfferCountry = GetDefaultOfferCountry();
    private readonly ObservableCollection<OfferCountry> _offerCountries = CreateOfferCountries();
    private CancellationTokenSource? _offerCountryChange;
    private bool _offerCountrySelectedByUser;
    private string _selectedOfferKind = "all";
    private string _selectedOfferStore = "all";
    private string _offerSearchText = string.Empty;
    private string? _offersStatus;
    private bool _isOfferListView;
    private int _offerPageSize = 50;
    private int _offerPage = 1;
    private CancellationTokenSource? _offerFilterSaveCancellation;
    private CancellationTokenSource? _offerSearchCancellation;
    private OfferListing[] _filteredOfferMatches = [];
    private OfferFeedSnapshot? _lastOfferFeed;
    private IReadOnlyList<Game>? _indexedOfferLibrary;
    private Dictionary<long, Game> _offerLibraryById = [];
    private ILookup<string, Game> _offerLibraryByTitle = Array.Empty<Game>().ToLookup(game => game.Title);
    private ILookup<string, Game> _offerLibraryBySteam = Array.Empty<Game>().ToLookup(game => game.Title);
    private OfferPopularityCatalog _offerPopularity = null!;
    private OfferEditorialSelector _offerEditorialSelector = null!;
    private OfferListing? _selectedFeaturedOffer;
    private long _controllerOfferRevision;
    private OfferRefreshProgress? _offersRefreshProgress;
    private bool _applyingOffersFeed;
    private OfferFeedSnapshot? _pendingOfferFeed;

    public ResettableObservableCollection<OfferListing> OfferListings { get; } = [];
    public ResettableObservableCollection<OfferListing> VisibleOfferListings { get; } = [];
    public ResettableObservableCollection<OfferListing> FeaturedOfferListings { get; } = [];
    public OfferEditorialShelf PopularOfferShelf { get; private set; } = null!;
    public OfferEditorialShelf HighDiscountOfferShelf { get; private set; } = null!;
    public OfferEditorialShelf FreeOfferShelf { get; private set; } = null!;
    public IReadOnlyList<OfferStoreShelf> OfferStoreShelves { get; private set; } = [];
    public OfferListing? SelectedFeaturedOffer
    {
        get => _selectedFeaturedOffer;
        set
        {
            if (value is not null && !FeaturedOfferListings.Contains(value)) return;
            if (ReferenceEquals(_selectedFeaturedOffer, value)) return;
            _selectedFeaturedOffer = value;
            OnPropertyChanged();
            NotifyFeaturedSelection();
        }
    }
    public string FeaturedProgressLabel => LocalizationService.Format("{0} de {1}", FeaturedOfferListings.Count == 0
        ? 0 : Math.Max(1, FeaturedOfferListings.IndexOf(SelectedFeaturedOffer!) + 1), FeaturedOfferListings.Count);
    public bool CanMoveFeaturedOffers => FeaturedOfferListings.Count > 1;
    public bool HasFeaturedOffers => FeaturedOfferListings.Count > 0;
    public string FeaturedOffersNotice => LocalizationService.TranslateKey(IsRefreshingOffers
        ? "OfferFeaturedUpdating"
        : _lastOfferFeed?.IsStale == true ? "OfferFeaturedStale" : "OfferFeaturedEmpty");
    public OfferListing? PreviousFeaturedOffer => GetAdjacentFeaturedOffer(-1);
    public OfferListing? NextFeaturedOffer => GetAdjacentFeaturedOffer(1);

    private OfferListing? GetAdjacentFeaturedOffer(int direction)
    {
        var count = FeaturedOfferListings.Count;
        if (count < 2 || SelectedFeaturedOffer is not { } selected) return null;
        var index = FeaturedOfferListings.IndexOf(selected);
        return index < 0 ? null : FeaturedOfferListings[(index + direction + count) % count];
    }

    private void NotifyFeaturedSelection()
    {
        OnPropertyChanged(nameof(FeaturedProgressLabel));
        OnPropertyChanged(nameof(PreviousFeaturedOffer));
        OnPropertyChanged(nameof(NextFeaturedOffer));
    }
    public bool HasEditorialContent => SelectedOfferStore != GamePassOfferStoreFilter && string.IsNullOrWhiteSpace(OfferSearchText);
    public string OfferCatalogHeading => !string.IsNullOrWhiteSpace(OfferSearchText)
        ? LocalizationService.Format("Resultados para «{0}»", OfferSearchText.Trim())
        : SelectedOfferStore == GamePassOfferStoreFilter
            ? GameOffer.GamePassStoreSection
            : LocalizationService.Translate("Todas las ofertas");
    public ICollectionView FilteredOfferListings { get; private set; } = null!;
    public bool HasVisibleOffers => _filteredOfferMatches.Length > 0;
    public string OfferEmptyState => LocalizationService.Translate(OfferListings.Count == 0
        ? "No hay ofertas guardadas para este país y estas tiendas. Actualiza el catálogo para buscar promociones."
        : "No hay ofertas que coincidan con estos filtros.");
    public IReadOnlyList<Game> OfferLinkCandidates => _libraryGames.Where(game => !game.IsHidden).OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    public string CurrentOfferCountry => SelectedOfferCountry;
    public IReadOnlySet<string> CurrentOfferStoreIds => SelectedOfferStores();
    public IReadOnlyList<LocalizedOption> OfferKindFilters { get; private set; } =
    [
        new("all", LocalizationService.TranslateKey("OfferToolbarAllCategories")),
        new("free", LocalizationService.Translate("Gratis")),
        new("upcoming", LocalizationService.Translate("Gratis próximamente")),
        new("soon", LocalizationService.Translate("Próximamente")),
        new("discounts", LocalizationService.Translate("Descuentos")),
        new("following", LocalizationService.Translate("Seguimiento"))
    ];
    public IReadOnlyList<LocalizedOption> OfferStoreFilters { get; } = CreateOfferStoreFilters();

    private static IReadOnlyList<LocalizedOption> CreateOfferStoreFilters() =>
    [
        new("all", LocalizationService.Translate("Todas las tiendas")),
        new("steam", "Steam"),
        new("epic", "Epic Games Store"),
        new("gog", "GOG"),
        new("humble", "Humble"),
        new("gmg", "GMG"),
        new("xbox", "Xbox"),
        new(GamePassOfferStoreFilter, GameOffer.GamePassStoreSection),
        new("playstation", "PlayStation")
    ];
    public IReadOnlyList<int> OfferPageSizeOptions { get; } = [20, 50, 100];
    public int FilteredOfferCount => _filteredOfferMatches.Length;
    public string OfferPageLabel => FilteredOfferCount == 0
        ? LocalizationService.Translate("0 ofertas")
        : LocalizationService.Format("{0}–{1} de {2}", ((_offerPage - 1) * _offerPageSize) + 1, Math.Min(_offerPage * _offerPageSize, FilteredOfferCount), FilteredOfferCount);
    public bool CanGoToPreviousOfferPage => _offerPage > 1;
    public bool CanGoToNextOfferPage => _offerPage < Math.Max(1, (int)Math.Ceiling(FilteredOfferCount / (double)_offerPageSize));
    public IReadOnlyList<OfferListing> PreviousOfferPageListings => CanGoToPreviousOfferPage
        ? _filteredOfferMatches.Skip((_offerPage - 2) * _offerPageSize).Take(_offerPageSize).ToArray()
        : [];
    public IReadOnlyList<OfferListing> NextOfferPageListings => CanGoToNextOfferPage
        ? _filteredOfferMatches.Skip(_offerPage * _offerPageSize).Take(_offerPageSize).ToArray()
        : [];
    public IReadOnlyList<OfferCountry> OfferCountries => _offerCountries;
    public OfferCountry SelectedOfferMarket => _offerCountries.First(country => country.Code == _selectedOfferCountry);
    internal bool IsChangingOfferCurrency => _offerCountryChange is not null;

    public RelayCommand<OfferListing> ToggleOfferTrackedCommand { get; private set; } = null!;
    public RelayCommand PreviousOfferPageCommand { get; private set; } = null!;
    public RelayCommand NextOfferPageCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshOffersCommand { get; private set; } = null!;
    public event Action<int>? OffersManuallyRefreshed;
    public event Action<string>? OfferEditorialViewAllRequested;
    public event Action<long>? ControllerOfferCatalogChanged;
    public event EventHandler? OfferCatalogPageChanged;
    public IReadOnlyList<OfferListing> ControllerOfferListings => OfferListings.ToArray();
    public bool ControllerOfferFeedIsPartial => _lastOfferFeed?.IsPartial == true;
    public bool ControllerOfferFeedIsStale => _lastOfferFeed?.IsStale == true;
    public string ControllerOfferFeedStatus => LocalizationService.Translate(_lastOfferFeed?.StatusMessage ?? "");
    public IReadOnlyDictionary<string, DateTimeOffset> ControllerOfferSourceFetchedAtUtc =>
        _lastOfferFeed?.SourceFetchedAtUtc ?? new Dictionary<string, DateTimeOffset>();

    public IReadOnlyList<OfferSourceCard> OfferSourceCards => (_lastOfferFeed?.Sources ?? [])
        .Select(source => new OfferSourceCard(
            source.Provider switch
            {
                "GamerPower" => "GamerPower",
                "IsThereAnyDeal" => "IsThereAnyDeal",
                "EpicStore" => LocalizationService.TranslateKey("OfferSourceEpicDiscounts"),
                "EpicPromotions" => LocalizationService.TranslateKey("OfferSourceEpicFree"),
                "SteamComingSoon" => LocalizationService.TranslateKey("OfferSourceSteamComingSoon"),
                _ => source.Label
            },
            source.StoreId switch { "steam" => "Steam", "epic" => "Epic", "gog" => "GOG", "xbox" => "Xbox", "playstation" => "PlayStation", _ => null },
            source.Count?.ToString("N0", CultureInfo.CurrentCulture),
            source.FetchedAtUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            GetOfferSourceNotice(source))).ToArray();

    public sealed record OfferSourceCard(string Title, string? Store, string? Count, string? Updated, string? Notice);

    private string? GetOfferSourceNotice(OfferSourceSnapshot source)
    {
        if (source.Provider == "IsThereAnyDeal" ? !IsThereAnyDealApiKeyConfigured : source.State == OfferProviderState.RequiresConfiguration)
            return LocalizationService.TranslateKey("OfferSourceNeedsKey");
        if (source.State == OfferProviderState.Failed)
            return source.Message is { Length: > 0 } message ? LocalizationService.Translate(message) : LocalizationService.TranslateKey("OfferSourceRefreshFailed");
        if (source.IsPartial) return LocalizationService.TranslateKey("OfferSourcePartial");
        return source.Count is null ? LocalizationService.TranslateKey("OfferSourceNotUpdated") : null;
    }

    public bool IsRefreshingOffers
    {
        get => _isRefreshingOffers || IsChangingOfferCurrency;
        private set
        {
            if (_isRefreshingOffers == value) return;
            _isRefreshingOffers = value;
            NotifyOfferRefreshState();
        }
    }

    private void NotifyOfferRefreshState()
    {
        OnPropertyChanged(nameof(IsRefreshingOffers));
        OnPropertyChanged(nameof(FeaturedOffersNotice));
        OnPropertyChanged(nameof(OffersRefreshProgressText));
        OnPropertyChanged(nameof(HasOffersRefreshProgress));
        RefreshOffersCommand?.NotifyCanExecuteChanged();
    }

    public string? OffersRefreshProgressText
    {
        get
        {
            if (!IsRefreshingOffers) return null;
            if (IsChangingOfferCurrency) return LocalizationService.FormatKey("OfferCurrencyLoading", SelectedOfferMarket.Label);
            if (_offersRefreshProgress is { TotalSources: > 0 } progress)
            {
                return progress.LoadedOffers > 0
                    ? LocalizationService.FormatKey("OffersRefreshingProgress", progress.CompletedSources, progress.TotalSources, progress.LoadedOffers)
                    : LocalizationService.FormatKey("OffersRefreshingSources", progress.CompletedSources, progress.TotalSources);
            }
            return LocalizationService.TranslateKey("OffersRefreshingGeneric");
        }
    }

    public bool HasOffersRefreshProgress => !string.IsNullOrWhiteSpace(OffersRefreshProgressText);

    public void UpdateOffersRefreshProgress(OfferRefreshProgress? progress)
    {
        _offersRefreshProgress = progress;
        OnPropertyChanged(nameof(OffersRefreshProgressText));
        OnPropertyChanged(nameof(HasOffersRefreshProgress));
    }

    public bool IsThereAnyDealApiKeyConfigured
    {
        get => _itadKeyConfigured;
        private set { if (_itadKeyConfigured == value) return; _itadKeyConfigured = value; OnPropertyChanged(); OnPropertyChanged(nameof(OfferSourceCards)); }
    }

    public string OffersStatus
    {
        get => _offersStatus is { } status ? LocalizationService.Translate(status)
            : _lastOfferFeed is { } feed ? FormatOffersStatus(feed) : LocalizationService.Translate("Las promociones y descuentos aparecerán aquí.");
        private set { if (_offersStatus == value) return; _offersStatus = value; OnPropertyChanged(); }
    }

    private void RefreshOfferLocalization()
    {
        OnPropertyChanged(nameof(OfferSourceCards));
        OnPropertyChanged(nameof(FeaturedOffersNotice));
        OnPropertyChanged(nameof(OffersRefreshProgressText));
        OnPropertyChanged(nameof(HasOffersRefreshProgress));
        RefreshWishlistLocalization();
        foreach (var country in OfferCountries) country.RefreshLocalization();
        RefreshOptionLabels(OfferKindFilters,
        [
            new("all", LocalizationService.TranslateKey("OfferToolbarAllCategories")), new("free", LocalizationService.Translate("Gratis")),
            new("upcoming", LocalizationService.Translate("Gratis próximamente")), new("soon", LocalizationService.Translate("Próximamente")),
            new("discounts", LocalizationService.Translate("Descuentos")), new("following", LocalizationService.Translate("Seguimiento"))
        ]);
        var previousStore = _selectedOfferStore;
        RefreshOptionLabels(OfferStoreFilters, CreateOfferStoreFilters());
        SelectedOfferStore = OfferStoreFilters.Any(option => option.Id == previousStore) ? previousStore : "all";
        foreach (var listing in OfferListings) listing.RefreshLocalization();
        foreach (var listing in FeaturedOfferListings) listing.RefreshLocalization();
        foreach (var listing in VisibleOfferListings) listing.RefreshLocalization();
    }

    private static ObservableCollection<OfferCountry> CreateOfferCountries()
    {
        string[] markets = ["ES", "US", "GB", "MX", "CA", "BR", "AU", "JP", "PL", "KR", "CL", "CO", "CH", "NZ", "DE", "FR"];
        return new(markets.Append(GetDefaultOfferCountry()).Distinct().Select(code => new OfferCountry(code)));
    }

    public string SelectedOfferCountry
    {
        get => _selectedOfferCountry;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var normalized = IsThereAnyDealOffersProvider.NormalizeCountry(value);
            if (_selectedOfferCountry == normalized) return;
            _offerCountrySelectedByUser = true;
            SetOfferCountry(normalized);
            _ = ChangeOfferCountryAsync(normalized);
        }
    }

    private void SetOfferCountry(string country)
    {
        if (_selectedOfferCountry == country) return;
        if (!_offerCountries.Any(option => option.Code == country))
            _offerCountries.Add(new OfferCountry(country));
        _selectedOfferCountry = country;
        OnPropertyChanged(nameof(SelectedOfferCountry));
        OnPropertyChanged(nameof(SelectedOfferMarket));
        OnPropertyChanged(nameof(CurrentOfferCountry));
    }

    public string SelectedOfferKind
    {
        get => _selectedOfferKind;
        set { if (string.IsNullOrWhiteSpace(value)) return; var normalized = NormalizeOfferKindFilter(value); if (_selectedOfferKind == normalized) return; _selectedOfferKind = normalized; OnPropertyChanged(); RefreshOfferFilters(); SaveOfferFilterPreferences(); }
    }

    public string SelectedOfferStore
    {
        get => _selectedOfferStore;
        set
        {
            var normalized = NormalizeOfferStoreFilter(value);
            if (_selectedOfferStore == normalized) return;
            _selectedOfferStore = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedOfferStoreOption));
            OnPropertyChanged(nameof(OfferCatalogHeading));
            RefreshOfferFilters(refreshEditorial: true);
            SaveOfferFilterPreferences();
        }
    }

    public LocalizedOption SelectedOfferStoreOption
    {
        get => OfferStoreFilters.First(option => option.Id == SelectedOfferStore);
        set
        {
            // Replacing the localized items temporarily clears WPF's selection.
            if (value is not null) SelectedOfferStore = value.Id;
        }
    }

    public string OfferSearchText
    {
        get => _offerSearchText;
        set
        {
            value ??= string.Empty;
            if (_offerSearchText == value) return;
            _offerSearchText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasEditorialContent));
            OnPropertyChanged(nameof(OfferCatalogHeading));
            ScheduleOfferSearch(debounce: !string.IsNullOrWhiteSpace(value));
            SaveOfferFilterPreferences();
        }
    }

    public bool IsOfferListView
    {
        get => _isOfferListView;
        set
        {
            if (_isOfferListView == value) return;
            _isOfferListView = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOfferGridView));
            SaveOfferFilterPreferences();
        }
    }

    public int OfferPageSize
    {
        get => _offerPageSize;
        set
        {
            var normalized = OfferPageSizeOptions.Contains(value) ? value : 50;
            if (_offerPageSize == normalized) return;
            _offerPageSize = normalized;
            _offerPage = 1;
            OnPropertyChanged();
            UpdateVisibleOfferListings();
            SaveOfferFilterPreferences();
        }
    }

    public bool IsOfferGridView
    {
        get => !IsOfferListView;
        set
        {
            if (value) IsOfferListView = false;
            else OnPropertyChanged(nameof(IsOfferGridView));
        }
    }

    public bool OffersAutoRefreshEnabled
    {
        get => _offersAutoRefresh;
        set
        {
            if (_offersAutoRefresh == value) return;
            _offersAutoRefresh = value;
            OnPropertyChanged();
            if (!_loadingOfferSettings) _ = SaveSettingAsync("offers.autoRefresh", value ? "true" : "false");
        }
    }

    public bool OfferSteamEnabled { get => _offerSteamEnabled; set => SetOfferStore("steam", value); }
    public bool OfferEpicEnabled { get => _offerEpicEnabled; set => SetOfferStore("epic", value); }
    public bool OfferGogEnabled { get => _offerGogEnabled; set => SetOfferStore("gog", value); }
    public bool OfferGmgEnabled { get => _offerGmgEnabled; set => SetOfferStore("gmg", value); }
    public bool OfferHumbleEnabled { get => _offerHumbleEnabled; set => SetOfferStore("humble", value); }
    public bool OfferXboxEnabled { get => _offerXboxEnabled; set => SetOfferStore("xbox", value); }
    // PlayStation sells console games: it is only on when it has been chosen
    public bool OfferPlayStationEnabled { get => _offerPlayStationEnabled; set => SetOfferStore("playstation", value); }

    private void InitializeOffers()
    {
        _offerPopularity = OfferPopularityCatalog.LoadBuiltIn();
        _offerEditorialSelector = new OfferEditorialSelector(_offerPopularity);
        PopularOfferShelf = new OfferEditorialShelf("Grandes juegos en oferta", "discounts", () => OfferEditorialViewAllRequested?.Invoke("discounts"));
        HighDiscountOfferShelf = new OfferEditorialShelf("Descuentos destacados", "discounts", () => OfferEditorialViewAllRequested?.Invoke("discounts"));
        FreeOfferShelf = new OfferEditorialShelf("Gratis por tiempo limitado", "free", () => OfferEditorialViewAllRequested?.Invoke("free"));
        FilteredOfferListings = new ListCollectionView(_filteredOfferMatches);
        RefreshOffersCommand = new AsyncRelayCommand(() => RefreshOffersAsync(forceRefresh: true, CancellationToken.None),
            () => _offersService is not null && !IsRefreshingOffers);
        ToggleOfferTrackedCommand = new RelayCommand<OfferListing>(listing => _ = ToggleOfferTrackedAsync(listing));
        PreviousOfferPageCommand = new RelayCommand(() => { if (CanGoToPreviousOfferPage) { _offerPage--; UpdateVisibleOfferListings(); } }, () => CanGoToPreviousOfferPage);
        NextOfferPageCommand = new RelayCommand(() => { if (CanGoToNextOfferPage) { _offerPage++; UpdateVisibleOfferListings(); } }, () => CanGoToNextOfferPage);
    }

    private Task? _offersLoadTask;

    internal Task EnsureOffersLoadedAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        if (_offersService is null || _lastOfferFeed is not null) return Task.CompletedTask;
        if (_offersLoadTask is { IsCompleted: false } running) return running.WaitAsync(cancellationToken);
        return TrackOffersLoadAsync(cancellationToken, prefetchedPreferences);
    }

    private async Task TrackOffersLoadAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? prefetchedPreferences)
    {
        var task = LoadOffersAsync(cancellationToken, prefetchedPreferences);
        _offersLoadTask = task;
        try { await task; }
        finally { if (ReferenceEquals(_offersLoadTask, task)) _offersLoadTask = null; }
    }

    private async Task LoadOffersAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        if (_offersService is null) return;
        try
        {
            async Task<string?> ReadPrefAsync(string key) =>
                prefetchedPreferences is not null
                    ? prefetchedPreferences.GetValueOrDefault(key)
                    : await _store.GetPreferenceAsync(key, cancellationToken);

            await Task.Run(() => _offersService.InitializeAsync(cancellationToken), cancellationToken);
            _loadingOfferSettings = true;
            try
            {
                var savedCountry = await ReadPrefAsync("offers.country");
                if (!_offerCountrySelectedByUser && !string.IsNullOrWhiteSpace(savedCountry))
                    SetOfferCountry(IsThereAnyDealOffersProvider.NormalizeCountry(savedCountry));
                OffersAutoRefreshEnabled = !string.Equals(await ReadPrefAsync("offers.autoRefresh"), "false", StringComparison.OrdinalIgnoreCase);
                var storesJson = await ReadPrefAsync("offers.stores");
                var storeSettingsVersion = await ReadPrefAsync("offers.storesVersion");
                var needsStoreUpgrade = !string.Equals(storeSettingsVersion, "1", StringComparison.Ordinal) && !string.Equals(storeSettingsVersion, "2", StringComparison.Ordinal);
                // version 2 adds Xbox and PlayStation as shelves of their own: they are switched on once for people who saved their stores before
                var needsConsoleStoresUpgrade = !string.Equals(storeSettingsVersion, "2", StringComparison.Ordinal);
                HashSet<string> stores;
                try { stores = JsonSerializer.Deserialize<HashSet<string>>(storesJson ?? "[]") ?? []; }
                catch (JsonException) { stores = []; }
                OfferSteamEnabled = storesJson is null || stores.Contains("steam");
                OfferEpicEnabled = storesJson is null || stores.Contains("epic");
                OfferGogEnabled = storesJson is null || stores.Contains("gog");
                OfferHumbleEnabled = storesJson is null || stores.Contains("humble");
                OfferXboxEnabled = storesJson is null || stores.Contains("xbox") || needsConsoleStoresUpgrade;
                OfferPlayStationEnabled = storesJson is null || stores.Contains("playstation") || needsConsoleStoresUpgrade;
                var hasRemovedFanaticalStore = stores.Contains("fanatical");
                OfferGmgEnabled = storesJson is null || stores.Contains("gmg") || needsStoreUpgrade;
                if (needsStoreUpgrade || needsConsoleStoresUpgrade || hasRemovedFanaticalStore)
                {
                    await _store.SetPreferenceAsync("offers.stores", JsonSerializer.Serialize(
                        SelectedOfferStores().OrderBy(value => value, StringComparer.Ordinal)), cancellationToken);
                    await _store.SetPreferenceAsync("offers.storesVersion", "2", cancellationToken);
                }
                var savedFilters = await ReadPrefAsync("offers.filters");
                if (!string.IsNullOrWhiteSpace(savedFilters))
                {
                    try
                    {
                        var filters = JsonSerializer.Deserialize<OfferFilterPreferences>(savedFilters);
                        if (filters is not null)
                        {
                            _offerSearchText = filters.SearchText ?? string.Empty;
                            _selectedOfferKind = NormalizeOfferKindFilter(filters.Kind);
                            _selectedOfferStore = NormalizeOfferStoreFilter(filters.Store);
                            _offerPageSize = OfferPageSizeOptions.Contains(filters.PageSize) ? filters.PageSize : 50;
                            _isOfferListView = filters.IsListView;
                        }
                    }
                    catch (JsonException) { }
                }
                OnPropertyChanged(nameof(OfferSearchText));
                OnPropertyChanged(nameof(HasEditorialContent));
                OnPropertyChanged(nameof(OfferCatalogHeading));
                OnPropertyChanged(nameof(SelectedOfferKind));
                OnPropertyChanged(nameof(SelectedOfferStore));
                OnPropertyChanged(nameof(SelectedOfferStoreOption));
                OnPropertyChanged(nameof(OfferPageSize));
                OnPropertyChanged(nameof(IsOfferListView));
                OnPropertyChanged(nameof(IsOfferGridView));
            }
            finally { _loadingOfferSettings = false; }

            await ReloadOffersFromCacheAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            OffersStatus = LocalizationService.Format("No se pudo abrir la caché de ofertas: {0}", LocalizationService.Translate(error.Message));
        }
    }

    public Task<OfferRefreshResult> RefreshOffersInBackgroundAsync(CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        if (_offersService is null) throw new InvalidOperationException("El catálogo de ofertas no está disponible.");
        var country = SelectedOfferCountry;
        var stores = SelectedOfferStores();
        return Task.Run(() => _offersService.RefreshAsync(country, stores, cancellationToken, forceRefresh), cancellationToken);
    }

    public void ApplyOffersFeed(OfferFeedSnapshot feed)
    {
        if (_disposed || !IsSelectedOfferFeed(feed)) return;
        _lastOfferFeed = feed;
        _lastOfferExpiryFeed = feed;
        _lastOfferExpiryRefreshUtc = DateTimeOffset.UtcNow;
        OnPropertyChanged(nameof(FeaturedOffersNotice));
        var listings = feed.Offers.Where(IsSupportedOfferDestination).Select(CreateOfferListing).ToArray();
        OfferListings.ReplaceWith(listings);
        OnPropertyChanged(nameof(OfferEmptyState));
        _offersStatus = null;
        OnPropertyChanged(nameof(OffersStatus));
        OnPropertyChanged(nameof(OfferSourceCards));
        RefreshOfferFilters(refreshEditorial: true);
        RefreshOfferWishlist();
        PublishControllerOfferCatalog();
    }

    internal async Task ApplyOffersFeedAsync(OfferFeedSnapshot feed, CancellationToken cancellationToken = default)
    {
        if (_disposed || !IsSelectedOfferFeed(feed)) return;
        if (_applyingOffersFeed)
        {
            _pendingOfferFeed = feed;
            return;
        }
        _applyingOffersFeed = true;
        try
        {
            var current = feed;
            while (!_disposed)
            {
                _pendingOfferFeed = null;
                EnsureOfferLibraryIndex();
                var libraryById = _offerLibraryById;
                var libraryByTitle = _offerLibraryByTitle;
                var libraryBySteam = _offerLibraryBySteam;
                var productLinks = _offerProductLinks;
                var tracked = _trackedOfferProducts;
                var popularity = _offerPopularity;
                var selector = _offerEditorialSelector;
                var selectedStore = SelectedOfferStore;
                var now = DateTimeOffset.UtcNow;

                var prepared = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var builtListings = current.Offers
                        .Where(IsSupportedOfferDestination)
                        .Select(offer => CreateOfferListingCore(offer, popularity, productLinks, tracked, libraryById, libraryByTitle, libraryBySteam))
                        .ToArray();
                    var eligible = builtListings
                        .Where(listing => listing.Offer.GetPromotionState(now) != OfferPromotionState.Ended)
                        .Where(listing => MatchesSelectedStore(listing.Offer.StoreSection, selectedStore))
                        .ToLookup(listing => listing.Offer);
                    var snapshot = selector?.Select(eligible.Select(group => group.Key), current.SourceFetchedAtUtc, now);
                    return (Listings: builtListings, Eligible: eligible, Snapshot: snapshot);
                }, cancellationToken);

                if (_disposed) return;
                if (!IsSelectedOfferFeed(current))
                {
                    if (_pendingOfferFeed is not { } pending) break;
                    current = pending;
                    continue;
                }
                _lastOfferFeed = current;
                _lastOfferExpiryFeed = current;
                _lastOfferExpiryRefreshUtc = DateTimeOffset.UtcNow;
                OnPropertyChanged(nameof(FeaturedOffersNotice));
                OfferListings.ReplaceWith(prepared.Listings);
                OnPropertyChanged(nameof(OfferEmptyState));
                _offersStatus = null;
                OnPropertyChanged(nameof(OffersStatus));
                OnPropertyChanged(nameof(OfferSourceCards));
                if (prepared.Snapshot is not null && selectedStore == SelectedOfferStore)
                    ApplyOfferEditorialSnapshot(prepared.Eligible, prepared.Snapshot);
                else
                    RefreshOfferEditorial();
                ScheduleOfferSearch();
                RefreshOfferWishlist();
                PublishControllerOfferCatalog();

                if (_pendingOfferFeed is not { } next) break;
                current = next;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { _applyingOffersFeed = false; }
    }

    private bool IsSelectedOfferFeed(OfferFeedSnapshot feed) =>
        feed.CountryCode is null || feed.CountryCode == SelectedOfferCountry;

    internal async Task PrepareConsoleOffersAsync(CancellationToken cancellationToken)
    {
        if (_offersService is null) return;
        await EnsureOffersLoadedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureControllerOfferCatalogAsync(cancellationToken);
    }

    public async Task EnsureControllerOfferCatalogAsync(CancellationToken cancellationToken = default)
    {
        if (_lastOfferFeed is not null) return;
        if (_offersService is null) throw new InvalidOperationException("El catálogo de ofertas no está disponible.");
        var feed = await _offersService.ReadCachedAsync(SelectedOfferCountry, SelectedOfferStores(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ApplyOffersFeed(feed);
    }

    public async Task RefreshControllerOfferCatalogAsync(CancellationToken cancellationToken = default)
    {
        var result = await RefreshOffersInBackgroundAsync(cancellationToken, forceRefresh: true);
        cancellationToken.ThrowIfCancellationRequested();
        ApplyOffersFeed(result.Feed);
        if (IsSelectedOfferFeed(result.Feed) && result.SuccessfulProviders > 0)
            OffersManuallyRefreshed?.Invoke(result.Feed.Offers.Count);
    }

    public Task SetControllerOfferTrackedAsync(GameOffer offer, bool tracked, CancellationToken cancellationToken = default) =>
        SetOfferTrackingAsync(offer, tracked, cancellationToken);

    private void PublishControllerOfferCatalog() => ControllerOfferCatalogChanged?.Invoke(++_controllerOfferRevision);

    public void SetIsThereAnyDealApiKeyConfigured(bool configured) => IsThereAnyDealApiKeyConfigured = configured;

    internal Task RefreshStartupOffersAsync(CancellationToken cancellationToken) =>
        RefreshOffersAsync(forceRefresh: false, cancellationToken);

    private async Task RefreshOffersAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (_offersService is null || IsRefreshingOffers) return;
        IsRefreshingOffers = true;
        UpdateOffersRefreshProgress(null);
        OffersStatus = "Buscando promociones y descuentos…";
        try
        {
            var result = await RefreshOffersInBackgroundAsync(cancellationToken, forceRefresh);
            cancellationToken.ThrowIfCancellationRequested();
            await ApplyOffersFeedAsync(result.Feed, cancellationToken);
            if (forceRefresh && IsSelectedOfferFeed(result.Feed) && result.SuccessfulProviders > 0)
                OffersManuallyRefreshed?.Invoke(result.Feed.Offers.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            OffersStatus = LocalizationService.Format("No se pudieron actualizar las ofertas: {0}", LocalizationService.Translate(error.Message));
        }
        finally
        {
            IsRefreshingOffers = false;
            UpdateOffersRefreshProgress(null);
        }
    }

    private async Task ReloadOffersFromCacheAsync(CancellationToken cancellationToken = default)
    {
        if (_offersService is null) return;
        try
        {
            var country = SelectedOfferCountry;
            var stores = SelectedOfferStores();
            var loaded = await Task.Run(async () =>
            {
                var links = await _store.GetOfferProductLinksAsync("IsThereAnyDeal", cancellationToken).ConfigureAwait(false);
                var feed = await _offersService.ReadCachedAsync(country, stores, cancellationToken).ConfigureAwait(false);
                return (Links: links, Feed: feed);
            }, cancellationToken);
            await LoadOfferTrackingAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSelectedOfferFeed(loaded.Feed)) return;
            _offerProductLinks = loaded.Links;
            ApplyOffersFeed(loaded.Feed);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            OffersStatus = LocalizationService.Format("No se pudo leer la caché de ofertas: {0}", LocalizationService.Translate(error.Message));
        }
    }

    public async Task LinkOfferToGameAsync(OfferListing listing, Game game, CancellationToken cancellationToken = default)
    {
        if (listing.Offer.Provider != "IsThereAnyDeal" || !Guid.TryParse(listing.Offer.OfferId, out _))
            throw new InvalidOperationException("Solo se pueden vincular ofertas de juego con un identificador confirmado de IsThereAnyDeal.");
        await _store.LinkOfferToGameAsync(game.Id, listing.Offer.Provider, listing.Offer.OfferId, cancellationToken);
        _offerProductLinks = await _store.GetOfferProductLinksAsync("IsThereAnyDeal", cancellationToken);
        if (_offersService is not null)
            ApplyOffersFeed(await _offersService.ReadCachedAsync(SelectedOfferCountry, SelectedOfferStores(), cancellationToken));
    }

    public async Task RemoveOfferLinkAsync(OfferListing listing, CancellationToken cancellationToken = default)
    {
        if (listing.LinkedGameId is not { } gameId) return;
        await _store.RemoveOfferProductLinkAsync(gameId, listing.Offer.Provider, listing.Offer.OfferId, cancellationToken);
        _offerProductLinks = await _store.GetOfferProductLinksAsync("IsThereAnyDeal", cancellationToken);
        if (_offersService is not null)
            ApplyOffersFeed(await _offersService.ReadCachedAsync(SelectedOfferCountry, SelectedOfferStores(), cancellationToken));
    }

    private async Task ToggleOfferTrackedAsync(OfferListing listing)
    {
        if (_disposed) return;
        try
        {
            var tracked = !listing.IsTracked;
            await SetOfferTrackingAsync(listing.Offer, tracked);
            OffersStatus = LocalizationService.FormatKey(tracked ? "OfferWishlistAddedStatus" : "OfferWishlistRemovedStatus", listing.Offer.Title);
        }
        catch (Exception error)
        {
            listing.RefreshLocalization();
            OffersStatus = LocalizationService.Format("No se pudo guardar el seguimiento: {0}", LocalizationService.Translate(error.Message));
        }
    }

    private void SetOfferStore(string store, bool value)
    {
        switch (store)
        {
            case "steam": SetOfferStoreValue(ref _offerSteamEnabled, value, nameof(OfferSteamEnabled)); break;
            case "epic": SetOfferStoreValue(ref _offerEpicEnabled, value, nameof(OfferEpicEnabled)); break;
            case "gog": SetOfferStoreValue(ref _offerGogEnabled, value, nameof(OfferGogEnabled)); break;
            case "gmg": SetOfferStoreValue(ref _offerGmgEnabled, value, nameof(OfferGmgEnabled)); break;
            case "humble": SetOfferStoreValue(ref _offerHumbleEnabled, value, nameof(OfferHumbleEnabled)); break;
            case "xbox": SetOfferStoreValue(ref _offerXboxEnabled, value, nameof(OfferXboxEnabled)); break;
            case "playstation": SetOfferStoreValue(ref _offerPlayStationEnabled, value, nameof(OfferPlayStationEnabled)); break;
            default: throw new ArgumentOutOfRangeException(nameof(store));
        }
        if (!_loadingOfferSettings) _ = SaveOfferStoresAsync();
    }

    private void SetOfferStoreValue(ref bool field, bool value, string propertyName)
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(propertyName);
    }

    private async Task SaveOfferStoresAsync()
    {
        var stores = SelectedOfferStores();
        try
        {
            await _store.SetPreferenceAsync("offers.stores", JsonSerializer.Serialize(stores.OrderBy(value => value, StringComparer.Ordinal)));
            await ReloadOffersFromCacheAsync();
        }
        catch (Exception error) { OffersStatus = LocalizationService.Format("No se pudo guardar la selección de tiendas: {0}", LocalizationService.Translate(error.Message)); }
    }

    private async Task ChangeOfferCountryAsync(string country)
    {
        _offerCountryChange?.Cancel();
        using var change = new CancellationTokenSource();
        _offerCountryChange = change;
        var token = change.Token;
        NotifyOfferRefreshState();
        try
        {
            if (_offersService is not null)
            {
                _filteredOfferMatches = [];
                UpdateVisibleOfferListings();
                ApplyOffersFeed(new OfferFeedSnapshot([], null, false, "", CountryCode: country));
            }

            await _store.SetPreferenceAsync("offers.country", country, token);
            if (_offersService is null) return;
            token.ThrowIfCancellationRequested();
            await ReloadOffersFromCacheAsync(token);
            token.ThrowIfCancellationRequested();
            var result = await RefreshOffersInBackgroundAsync(token);
            token.ThrowIfCancellationRequested();
            await ApplyOffersFeedAsync(result.Feed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
                OffersStatus = LocalizationService.FormatKey("OfferCurrencyChangeFailed", LocalizationService.Translate(error.Message));
        }
        finally
        {
            if (ReferenceEquals(_offerCountryChange, change))
            {
                _offerCountryChange = null;
                if (!_disposed)
                {
                    NotifyOfferRefreshState();
                    PublishControllerOfferCatalog();
                }
            }
        }
    }

    private void RefreshOfferFilters(bool refreshEditorial = false)
    {
        ScheduleOfferSearch();
        if (refreshEditorial) RefreshOfferEditorial();
    }

    public void RefreshOfferEditorial()
    {
        if (FilteredOfferListings is null || _offerEditorialSelector is null) return;
        var now = DateTimeOffset.UtcNow;
        var eligibleListings = OfferListings
            .Where(listing => listing.Offer.GetPromotionState(now) != OfferPromotionState.Ended)
            .Where(listing => MatchesSelectedStore(listing.Offer.StoreSection, SelectedOfferStore))
            .ToLookup(listing => listing.Offer);
        var snapshot = _offerEditorialSelector.Select(eligibleListings.Select(group => group.Key), _lastOfferFeed?.SourceFetchedAtUtc, now);
        ApplyOfferEditorialSnapshot(eligibleListings, snapshot);
    }

    private void ApplyOfferEditorialSnapshot(ILookup<GameOffer, OfferListing> eligibleListings, OfferEditorialSnapshot snapshot)
    {
        if (FilteredOfferListings is null) return;
        var previousKey = SelectedFeaturedOffer?.EditorialIdentityKey;
        IEnumerable<OfferListing> Resolve(IEnumerable<GameOffer> offers) => offers.Select(offer => eligibleListings[offer].First());
        var featured = Resolve(snapshot.Featured).ToArray();
        if (!FeaturedOfferListings.SequenceEqual(featured))
            FeaturedOfferListings.ReplaceWith(featured);
        PopularOfferShelf.SetOffers(Resolve(snapshot.PopularDiscounts));
        HighDiscountOfferShelf.SetOffers(Resolve(snapshot.HighestDiscounts));
        FreeOfferShelf.SetOffers(Resolve(snapshot.TemporaryGiveaways));
        SelectedFeaturedOffer = FeaturedOfferListings.FirstOrDefault(listing => listing.EditorialIdentityKey.Equals(previousKey, StringComparison.OrdinalIgnoreCase))
            ?? FeaturedOfferListings.FirstOrDefault();
        OnPropertyChanged(nameof(HasFeaturedOffers));
        OnPropertyChanged(nameof(HasEditorialContent));
        OnPropertyChanged(nameof(CanMoveFeaturedOffers));
        NotifyFeaturedSelection();
    }

    public void SetOfferEditorialLayout(int columns)
    {
        PopularOfferShelf.SetResponsiveLayout(columns);
        HighDiscountOfferShelf.SetResponsiveLayout(columns);
        FreeOfferShelf.SetResponsiveLayout(columns);
    }

    private DateTimeOffset _lastOfferExpiryRefreshUtc;
    private OfferFeedSnapshot? _lastOfferExpiryFeed;

    public void RefreshOfferExpiry(bool force = false)
    {
        if (FilteredOfferListings is null) return;
        var now = DateTimeOffset.UtcNow;
        if (!force
            && ReferenceEquals(_lastOfferExpiryFeed, _lastOfferFeed)
            && _lastOfferExpiryRefreshUtc != default
            && now - _lastOfferExpiryRefreshUtc < TimeSpan.FromMinutes(1)
            && !OfferListings.Any(listing => listing.Offer.EndsAtUtc is { } ends
                && ends > _lastOfferExpiryRefreshUtc && ends <= now))
        {
            return;
        }
        _lastOfferExpiryRefreshUtc = now;
        _lastOfferExpiryFeed = _lastOfferFeed;
        ScheduleOfferSearch(resetPage: false);
        RefreshOfferEditorial();
        RefreshOfferWishlist();
    }

    public void MoveFeaturedOffer(int direction)
    {
        if (GetAdjacentFeaturedOffer(direction) is { } adjacent)
            SelectedFeaturedOffer = adjacent;
    }

    private void UpdateVisibleOfferListings()
    {
        if (FilteredOfferListings is null) return;
        var matches = _filteredOfferMatches;
        var pageCount = Math.Max(1, (int)Math.Ceiling(matches.Length / (double)_offerPageSize));
        _offerPage = Math.Clamp(_offerPage, 1, pageCount);
        VisibleOfferListings.ReplaceWith(matches.Skip((_offerPage - 1) * _offerPageSize).Take(_offerPageSize));
        OnPropertyChanged(nameof(HasVisibleOffers));
        OnPropertyChanged(nameof(FilteredOfferCount));
        OnPropertyChanged(nameof(OfferPageLabel));
        OnPropertyChanged(nameof(CanGoToPreviousOfferPage));
        OnPropertyChanged(nameof(CanGoToNextOfferPage));
        PreviousOfferPageCommand?.NotifyCanExecuteChanged();
        NextOfferPageCommand?.NotifyCanExecuteChanged();
        OfferCatalogPageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SaveOfferFilterPreferences()
    {
        if (_loadingOfferSettings) return;
        _offerFilterSaveCancellation?.Cancel();
        _offerFilterSaveCancellation?.Dispose();
        _offerFilterSaveCancellation = new CancellationTokenSource();
        var token = _offerFilterSaveCancellation.Token;
        _ = SaveOfferFilterPreferencesAsync(token);
    }

    private async Task SaveOfferFilterPreferencesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(250, cancellationToken);
            var filters = new OfferFilterPreferences(_offerSearchText, _selectedOfferKind, _selectedOfferStore, _offerPageSize, _isOfferListView);
            await _store.SetPreferenceAsync("offers.filters", JsonSerializer.Serialize(filters), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) { OffersStatus = LocalizationService.Format("No se pudieron guardar los filtros de ofertas: {0}", LocalizationService.Translate(error.Message)); }
    }

    private HashSet<string> SelectedOfferStores()
    {
        var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (OfferSteamEnabled) stores.Add("steam");
        if (OfferEpicEnabled) stores.Add("epic");
        if (OfferGogEnabled) stores.Add("gog");
        if (OfferGmgEnabled) stores.Add("gmg");
        if (OfferHumbleEnabled) stores.Add("humble");
        if (OfferXboxEnabled) stores.Add("xbox");
        if (OfferPlayStationEnabled) stores.Add("playstation");
        return stores;
    }

    private void ScheduleOfferSearch(bool debounce = false, bool resetPage = true)
    {
        if (_disposed) return;
        _offerSearchCancellation?.Cancel();
        _offerSearchCancellation?.Dispose();
        _offerSearchCancellation = new CancellationTokenSource();
        _ = ApplyOfferSearchAsync(_offerSearchCancellation.Token, debounce, resetPage);
    }

    private async Task ApplyOfferSearchAsync(CancellationToken cancellationToken, bool debounce, bool resetPage)
    {
        try
        {
            // Let typing and caret rendering finish before taking a catalog snapshot.
            if (debounce) await Task.Delay(200, cancellationToken);
            else await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return;
            var query = _offerSearchText.Trim();
            var kind = _selectedOfferKind;
            var store = _selectedOfferStore;
            var now = DateTimeOffset.UtcNow;
            var comparison = CultureInfo.CurrentCulture.CompareInfo;
            // Capture mutable tracking state on the UI thread; workers only read snapshots.
            var source = OfferListings.Select(listing => (Listing: listing, Tracked: listing.IsTracked)).ToArray();
            var matches = await Task.Run(() =>
            {
                var results = new List<OfferListing>();
                foreach (var entry in source)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var offer = entry.Listing.Offer;
                    if (offer.GetPromotionState(now) == OfferPromotionState.Ended) continue;
                    // the unreleased games (no price yet) have a filter of their own and stay out of the others
                    if (kind != "soon" && offer.IsComingSoon) continue;
                    if (kind == "soon" && !offer.IsComingSoon && !(offer.Kind == GameOfferKind.Giveaway && offer.IsUpcoming)) continue;
                    if (kind == "free" && (offer.Kind != GameOfferKind.Giveaway || offer.IsUpcoming)) continue;
                    if (kind == "upcoming" && (offer.Kind != GameOfferKind.Giveaway || !offer.IsUpcoming)) continue;
                    if (kind == "discounts" && offer.Kind != GameOfferKind.Discount) continue;
                    if (kind == "following" && !entry.Tracked) continue;
                    if (!MatchesSelectedStore(offer.StoreSection, store)) continue;
                    if (query.Length > 0 && comparison.IndexOf(offer.Title, query, CompareOptions.IgnoreCase) < 0) continue;
                    results.Add(entry.Listing);
                }
                return results.ToArray();
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed) return;
            _filteredOfferMatches = matches;
            var existingShelves = OfferStoreShelves.ToDictionary(shelf => shelf.Store, StringComparer.OrdinalIgnoreCase);
            OfferStoreShelves = (HasEditorialContent ? matches : [])
                .Where(listing => !IsKeyGiveaway(listing.Offer))
                .GroupBy(listing => listing.Offer.StoreSection, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Key == GameOffer.GamePassStoreSection)
                .ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(group =>
                {
                    var shelf = existingShelves.GetValueOrDefault(group.Key) ?? new OfferStoreShelf(group.Key);
                    shelf.SetOffers(group.DistinctBy(listing => listing.EditorialIdentityKey, StringComparer.OrdinalIgnoreCase).ToArray());
                    return shelf;
                }).ToArray();
            OnPropertyChanged(nameof(OfferStoreShelves));
            FilteredOfferListings = new ListCollectionView(matches);
            OnPropertyChanged(nameof(FilteredOfferListings));
            if (resetPage) _offerPage = 1;
            UpdateVisibleOfferListings();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_disposed && !cancellationToken.IsCancellationRequested)
                OffersStatus = error.Message;
        }
    }

    private static bool IsKeyGiveaway(GameOffer offer) =>
        offer.Kind == GameOfferKind.Giveaway
        && (offer.AccessType == OfferAccessType.Key
            || offer.Title.Contains("key giveaway", StringComparison.OrdinalIgnoreCase));

    private static bool IsSupportedOfferDestination(GameOffer offer) =>
        !string.Equals(offer.Store, "Fanatical", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(offer.ActivationPlatform, "Fanatical", StringComparison.OrdinalIgnoreCase)
        && !OfferDiscountPolicy.IsArtificiallyInflatedDiscount(offer);

    private static string FormatOffersStatus(OfferFeedSnapshot feed)
    {
        var updated = feed.LastUpdatedAtUtc is { } time
            ? LocalizationService.Format("Último catálogo guardado: {0}.", time.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)) + " "
            : LocalizationService.Translate("Aún no hay resultados guardados.") + " ";
        var progress = feed.IsPartial ? " " + LocalizationService.Translate("Hay catálogos pendientes; se reanudarán en la próxima actualización.") : string.Empty;
        var status = feed.Sources is null ? LocalizationService.Translate(feed.StatusMessage)
            : feed.IsStale ? LocalizationService.Translate("Los resultados guardados pueden haber cambiado.") : string.Empty;
        return (updated + status + progress).Trim();
    }

    private static string OfferTrackingKey(string provider, string product, string country) => $"{provider}:{product}:{country}";
    private void EnsureOfferLibraryIndex()
    {
        if (ReferenceEquals(_indexedOfferLibrary, _libraryGames)) return;
        _offerLibraryById = _libraryGames.ToDictionary(game => game.Id);
        _offerLibraryByTitle = _libraryGames.ToLookup(game => OfferPopularityCatalog.NormalizeTitle(game.Title), StringComparer.Ordinal);
        _offerLibraryBySteam = _libraryGames.SelectMany(game => game.Copies
            .Where(copy => copy.Store.Equals("Steam", StringComparison.OrdinalIgnoreCase))
            .Select(copy => (copy.ExternalId, Game: game)))
            .ToLookup(item => item.ExternalId, item => item.Game, StringComparer.Ordinal);
        _indexedOfferLibrary = _libraryGames;
    }

    private OfferListing CreateOfferListing(GameOffer offer)
    {
        EnsureOfferLibraryIndex();
        return CreateOfferListingCore(offer, _offerPopularity, _offerProductLinks, _trackedOfferProducts,
            _offerLibraryById, _offerLibraryByTitle, _offerLibraryBySteam);
    }

    private static OfferListing CreateOfferListingCore(
        GameOffer offer,
        OfferPopularityCatalog? popularity,
        IReadOnlyDictionary<string, long> offerProductLinks,
        IReadOnlyDictionary<string, OfferTrackedProduct> trackedOfferProducts,
        Dictionary<long, Game> offerLibraryById,
        ILookup<string, Game> offerLibraryByTitle,
        ILookup<string, Game> offerLibraryBySteam)
    {
        var identity = popularity?.Find(offer);
        long? linkedGameId = offerProductLinks.TryGetValue(offer.OfferId, out var value) ? value : null;
        var linkedTitle = linkedGameId is { } id ? offerLibraryById.GetValueOrDefault(id)?.Title : null;
        if (linkedGameId is null)
        {
            var matchedIdentity = identity;
            var steamAppId = offer.Provider == "SteamStore" && offer.StoreProductType == "app" ? offer.StoreProductId : null;
            IEnumerable<string> knownTitles = matchedIdentity is null
                ? Enumerable.Empty<string>()
                : new[] { matchedIdentity.Title }.Concat(matchedIdentity.Aliases);
            var normalizedTitles = knownTitles
                .Append(offer.Title)
                .Select(OfferPopularityCatalog.NormalizeTitle)
                .ToHashSet(StringComparer.Ordinal);
            var matches = steamAppId is null
                ? Array.Empty<Game>()
                : offerLibraryBySteam[steamAppId].DistinctBy(game => game.Id).Take(2).ToArray();
            if (matches.Length != 1)
                matches = normalizedTitles.SelectMany(title => offerLibraryByTitle[title])
                    .DistinctBy(game => game.Id).Take(2).ToArray();
            if (matches.Length == 1)
            {
                linkedGameId = matches[0].Id;
                linkedTitle = matches[0].Title;
            }
        }
        var editorialKey = identity is not null
            ? $"popular:{identity.SteamAppId}"
            : !string.IsNullOrWhiteSpace(offer.CanonicalGameId)
                ? $"canonical:{offer.CanonicalGameId}"
                : $"title:{OfferPopularityCatalog.NormalizeTitle(offer.Title)}";
        return new OfferListing(offer, trackedOfferProducts.ContainsKey(OfferTrackingKey(offer.Provider, offer.OfferId, offer.CountryCode)),
            linkedGameId, linkedTitle, identity?.ReviewRank, editorialKey, identity?.SteamAppId);
    }
    private static bool MatchesSelectedStore(string offerStore, string filter) => filter switch
    {
        "all" => true,
        "steam" => offerStore.Equals("Steam", StringComparison.OrdinalIgnoreCase),
        "epic" => offerStore.Equals("Epic Games Store", StringComparison.OrdinalIgnoreCase),
        "gog" => offerStore.Equals("GOG", StringComparison.OrdinalIgnoreCase) || offerStore.Equals("GOG.com", StringComparison.OrdinalIgnoreCase),
        "humble" => offerStore.Contains("Humble", StringComparison.OrdinalIgnoreCase),
        "gmg" => offerStore.Equals("Green Man Gaming", StringComparison.OrdinalIgnoreCase) || offerStore.Equals("GMG", StringComparison.OrdinalIgnoreCase),
        "xbox" => offerStore.Equals("Xbox", StringComparison.OrdinalIgnoreCase),
        GamePassOfferStoreFilter => offerStore.Equals(GameOffer.GamePassStoreSection, StringComparison.OrdinalIgnoreCase),
        "playstation" => offerStore.Equals("PlayStation", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static string NormalizeOfferKindFilter(string? value) => value?.Trim() switch
    {
        "all" or "Todas" or "All" or "全部" or "すべて" => "all",
        "free" or "Gratis" or "Free" or "Gratuit" or "免費" or "無料" => "free",
        "upcoming" or "Gratis próximamente" or "Free upcoming" or "Gratuit bientôt" or "即将免费" or "近日無料" => "upcoming",
        "soon" or "Próximamente" or "Coming soon" => "soon",
        "discounts" or "Descuentos" or "Discounts" or "Remises" or "折扣" or "割引" => "discounts",
        "following" or "Seguimiento" or "Following" or "Suivi" or "跟踪" or "フォロー中" => "following",
        _ => "all"
    };

    private static string NormalizeOfferStoreFilter(string? value) => value?.Trim() switch
    {
        "all" or "Todas las tiendas" or "All stores" or "Alle Stores" or "Todas as lojas" or "所有商店" or "すべてのストア" => "all",
        "steam" or "Steam" => "steam",
        "epic" or "Epic Games Store" => "epic",
        "gog" or "GOG" => "gog",
        "humble" or "Humble" => "humble",
        "gmg" or "GMG" or "Green Man Gaming" => "gmg",
        "xbox" or "Xbox" => "xbox",
        GamePassOfferStoreFilter or GameOffer.GamePassStoreSection => GamePassOfferStoreFilter,
        "playstation" or "PlayStation" => "playstation",
        _ => "all"
    };
    private static string GetDefaultOfferCountry()
    {
        try { return IsThereAnyDealOffersProvider.NormalizeCountry(LocalizationService.ProviderRegion.TwoLetterISORegionName); }
        catch { return "ES"; }
    }
}

internal sealed record OfferFilterPreferences(string SearchText, string Kind, string Store, int PageSize, bool IsListView);

public sealed class OfferCountry(string code) : INotifyPropertyChanged
{
    public string Code { get; } = code;
    private readonly RegionInfo? _region = GetRegion(code);
    public string Currency => _region?.ISOCurrencySymbol ?? Code;
    public string Name => Localize("OfferMarket" + Code, _region?.EnglishName ?? Code);
    public string CurrencyName => Localize("OfferCurrencyName" + Currency, _region?.CurrencyEnglishName ?? Currency);
    public string Label => $"{Currency} · {Name}";
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshLocalization()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrencyName)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }

    private static RegionInfo? GetRegion(string code)
    {
        try { return new RegionInfo(code); }
        catch (ArgumentException) { return null; }
    }

    private static string Localize(string key, string fallback)
    {
        var text = LocalizationService.TranslateKey(key);
        return text == key ? fallback : text;
    }
}

public sealed class OfferListing(GameOffer offer, bool isTracked, long? linkedGameId, string? linkedGameTitle,
    int? popularityRank = null, string? editorialIdentityKey = null, string? artworkSteamAppId = null) : INotifyPropertyChanged
{
    private bool _isTracked = isTracked;
    private long? _linkedGameId = linkedGameId;
    private string? _linkedGameTitle = linkedGameTitle;
    private IReadOnlyList<string>? _featuredCapsuleSources;

    public GameOffer Offer { get; } = offer;
    public IReadOnlyList<string> CoverImageSources { get; } = OfferArtworkResolver.GetCoverSources(offer, artworkSteamAppId);
    public IReadOnlyList<string> HeroImageSources { get; } = OfferArtworkResolver.GetHeroSources(offer, artworkSteamAppId);
    internal uint SteamMediaAppId { get; } = uint.TryParse(offer.SteamAppId ?? artworkSteamAppId, NumberStyles.None,
        CultureInfo.InvariantCulture, out var appId) ? appId : 0;
    public IReadOnlyList<string> FeaturedCapsuleSources => _featuredCapsuleSources ??=
        (SteamMediaAppId > 0 ? new[] { GameArtworkResolver.ForSteamApp(SteamMediaAppId.ToString(CultureInfo.InvariantCulture), "capsule_616x353.jpg") } : [])
        .OfType<string>().Concat(HeroImageSources).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public int? PopularityRank { get; } = popularityRank;
    public string EditorialIdentityKey { get; } = editorialIdentityKey ?? OfferPopularityCatalog.NormalizeTitle(offer.Title);
    public string PopularityLabel => PopularityRank.HasValue
        ? LocalizationService.TranslateKey("OfferFeaturedPopularReviews")
        : LocalizationService.Translate("Juego recomendado");
    public string? FeaturedSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Offer.Description)) return null;
            var plainText = WebUtility.HtmlDecode(Regex.Replace(Offer.Description, "<[^>]+>", " "));
            plainText = Regex.Replace(plainText, "\\s+", " ").Trim();
            return plainText.Length switch { 0 => null, <= 220 => plainText, _ => plainText[..217].TrimEnd() + "…" };
        }
    }
    public string DiscountLabel => LocalizationService.Translate(Offer.Kind == GameOfferKind.Giveaway
        ? "GRATIS"
        : Offer.DiscountPercent is { } discount ? $"-{discount}%" : string.Empty);
    public bool IsAtHistoricalLow => Offer.IsAtOrBelowHistoricalLow;
    public string HistoricalLowBadgeLabel => Offer.HistoricalLowBadgeLabel;
    public string? HistoricalLowContextLabel => Offer.HistoricalLowContextLabel;
    public string OfferActionLabel => Offer.IsComingSoon || Offer.IsUpcoming && Offer.EffectivePromotionMode == OfferPromotionMode.TemporaryGiveaway
        ? LocalizationService.Translate("Próximamente")
        : LocalizationService.TranslateKey("OfferActionView");
    public bool CanWatchPrice => Offer.Provider == "IsThereAnyDeal" && Guid.TryParse(Offer.CanonicalGameId, out _);
    public bool CanLinkToGame => Offer.Provider == "IsThereAnyDeal" && Guid.TryParse(Offer.OfferId, out _);
    public long? LinkedGameId => _linkedGameId;
    public string? LinkedGameTitle => _linkedGameTitle;
    public bool IsLinked => _linkedGameId.HasValue;
    public string TrackingActionLabel => LocalizationService.TranslateKey(IsTracked ? "OfferWishlistRemove" : "OfferWishlistAdd");
    public string LibraryBadgeLabel => IsLinked ? LocalizationService.Translate("En tu biblioteca") : string.Empty;
    public bool IsTracked
    {
        get => _isTracked;
        set
        {
            if (_isTracked == value) return;
            _isTracked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTracked)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrackingActionLabel)));
        }
    }
    public string ExpirationLabel => Offer.EndsAtUtc is { } expiry
        ? LocalizationService.Format("Termina {0}", expiry.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture))
        : LocalizationService.Translate("Sin fecha de fin indicada");
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshLocalization() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public sealed class OfferStoreShelf : INotifyPropertyChanged
{
    private OfferListing[] _offers = [];
    private int _start;
    private int _pageSize = 1;

    public OfferStoreShelf(string store)
    {
        Store = store;
        PreviousCommand = new RelayCommand(() => Move(-_pageSize), () => HasPrevious);
        NextCommand = new RelayCommand(() => Move(_pageSize), () => HasNext);
    }

    public string Store { get; }
    public ResettableObservableCollection<OfferListing> Items { get; } = [];
    public int Columns => _pageSize;
    public bool HasPrevious => _start > 0;
    public bool HasNext => _start + _pageSize < _offers.Length;
    public IReadOnlyList<OfferListing> PreviousPageItems => HasPrevious
        ? _offers.Skip(Math.Max(0, _start - _pageSize)).Take(Math.Min(_pageSize, _start)).ToArray()
        : [];
    public IReadOnlyList<OfferListing> NextPageItems => HasNext
        ? _offers.Skip(_start + _pageSize).Take(_pageSize).ToArray()
        : [];
    public RelayCommand PreviousCommand { get; }
    public RelayCommand NextCommand { get; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? PageChanged;

    internal void SetOffers(OfferListing[] offers)
    {
        if (_offers.SequenceEqual(offers)) return;
        _offers = offers;
        Move(0);
    }

    internal void SetWidth(double width)
    {
        var pageSize = Math.Max(1, (int)(width / 248));
        if (_pageSize == pageSize) return;
        _pageSize = pageSize;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Columns)));
        Move(0);
    }

    private void Move(int offset)
    {
        var lastPageStart = Math.Max(0, _offers.Length - 1) / _pageSize * _pageSize;
        _start = Math.Clamp((_start + offset) / _pageSize * _pageSize, 0, lastPageStart);
        Items.ReplaceWith(_offers.Skip(_start).Take(_pageSize));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPrevious)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasNext)));
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        PageChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class OfferEditorialShelf : INotifyPropertyChanged
{
    private int _itemsPerPage;
    private readonly Action _viewAll;
    private readonly List<OfferListing> _allItems = [];
    private int _pageIndex;
    private readonly string _titleSource;

    public OfferEditorialShelf(string title, string kind, Action viewAll, int itemsPerPage = 10)
    {
        _titleSource = title;
        Kind = kind;
        _viewAll = viewAll;
        _itemsPerPage = Math.Clamp(itemsPerPage, 6, 10);
        PreviousPageCommand = new RelayCommand(() => SetPage(_pageIndex - 1), () => _pageIndex > 0);
        NextPageCommand = new RelayCommand(() => SetPage(_pageIndex + 1), () => _pageIndex + 1 < PageCount);
        ViewAllCommand = new RelayCommand(() => _viewAll());
    }

    public string Title => LocalizationService.Translate(_titleSource);
    public string Kind { get; }
    public ResettableObservableCollection<OfferListing> Items { get; } = [];
    public int Columns => _itemsPerPage / 2;
    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Title));
        foreach (var item in Items) item.RefreshLocalization();
        Items.Refresh();
    }
    private int PageSize => _itemsPerPage + 1;
    public OfferListing? SpotlightOffer => _allItems.Skip(_pageIndex * PageSize).FirstOrDefault();
    public (OfferListing? Spotlight, IReadOnlyList<OfferListing> Items) PreviousPageSnapshot =>
        _pageIndex > 0 ? GetPageSnapshot(_pageIndex - 1) : (null, []);
    public (OfferListing? Spotlight, IReadOnlyList<OfferListing> Items) NextPageSnapshot =>
        _pageIndex + 1 < PageCount ? GetPageSnapshot(_pageIndex + 1) : (null, []);
    public RelayCommand PreviousPageCommand { get; }
    public RelayCommand NextPageCommand { get; }
    public RelayCommand ViewAllCommand { get; }
    public int PageCount => Math.Max(1, (int)Math.Ceiling(_allItems.Count / (double)PageSize));
    public string PageLabel => $"{_pageIndex + 1} / {PageCount}";
    public bool HasItems => _allItems.Count > 0;
    public bool HasMultiplePages => _allItems.Count > PageSize;
    public event EventHandler? PageChanged;

    private (OfferListing? Spotlight, IReadOnlyList<OfferListing> Items) GetPageSnapshot(int pageIndex)
    {
        var start = pageIndex * PageSize;
        if (start < 0 || start >= _allItems.Count) return (null, []);
        return (_allItems[start], _allItems.Skip(start + 1).Take(_itemsPerPage).ToArray());
    }

    public void SetResponsiveLayout(int columns)
    {
        var normalizedItemsPerPage = Math.Clamp(columns, 3, 5) * 2;
        if (_itemsPerPage == normalizedItemsPerPage) return;
        var firstVisibleIndex = _pageIndex * PageSize;
        _itemsPerPage = normalizedItemsPerPage;
        _pageIndex = Math.Clamp(firstVisibleIndex / PageSize, 0, PageCount - 1);
        OnPropertyChanged(nameof(Columns));
        PublishPage();
    }

    public void SetOffers(IEnumerable<OfferListing> offers)
    {
        _allItems.Clear();
        _allItems.AddRange(offers);
        _pageIndex = Math.Clamp(_pageIndex, 0, PageCount - 1);
        PublishPage();
    }

    private void SetPage(int page)
    {
        if (page < 0 || page >= PageCount || page == _pageIndex) return;
        _pageIndex = page;
        PublishPage();
    }

    private void PublishPage()
    {
        Items.ReplaceWith(_allItems.Skip(_pageIndex * PageSize + 1).Take(_itemsPerPage));
        OnPropertyChanged(nameof(SpotlightOffer));
        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasMultiplePages));
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        PageChanged?.Invoke(this, EventArgs.Empty);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
