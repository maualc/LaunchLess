using System.Globalization;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim _offerTrackingGate = new(1);
    private IReadOnlyDictionary<string, OfferTrackedProduct> _trackedOfferProducts =
        new Dictionary<string, OfferTrackedProduct>(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<OfferWishlistEntry> _offerWishlist = [];
    private string _offerWishlistSearchText = string.Empty;
    private string _offerWishlistFilter = "all";
    private string _offerWishlistSort = "recent";
    private bool _isOfferWishlistOpen;
    private string? _offerWishlistError;

    public bool IsOfferWishlistOpen
    {
        get => _isOfferWishlistOpen;
        set
        {
            if (_isOfferWishlistOpen == value) return;
            _isOfferWishlistOpen = value;
            if (value) RefreshOfferWishlist();
            OnPropertyChanged();
        }
    }

    public int OfferWishlistCount => _trackedOfferProducts.Count;
    public IReadOnlyList<OfferWishlistEntry> VisibleOfferWishlist { get; private set; } = [];
    public bool HasOfferWishlistResults => VisibleOfferWishlist.Count > 0;
    public string OfferWishlistCountLabel => VisibleOfferWishlist.Count != OfferWishlistCount
        ? LocalizationService.FormatKey("OfferWishlistFilteredCount", VisibleOfferWishlist.Count, OfferWishlistCount)
        : LocalizationService.FormatKey(OfferWishlistCount == 1 ? "OfferWishlistSingleCount" : "OfferWishlistCount", OfferWishlistCount);
    public string OfferWishlistEmptyText => LocalizationService.TranslateKey(
        OfferWishlistCount == 0 ? "OfferWishlistEmpty" : "OfferWishlistNoMatches");

    public IReadOnlyList<LocalizedOption> OfferWishlistFilters { get; } =
    [
        new("all", LocalizationService.TranslateKey("OfferWishlistAll")),
        new("discounted", LocalizationService.TranslateKey("OfferWishlistDiscounted"))
    ];

    public IReadOnlyList<LocalizedOption> OfferWishlistSortOptions { get; } =
    [
        new("recent", LocalizationService.TranslateKey("OfferWishlistSortRecent")),
        new("discount", LocalizationService.TranslateKey("OfferWishlistSortDiscount")),
        new("name", LocalizationService.TranslateKey("OfferWishlistSortName"))
    ];

    public string OfferWishlistSearchText
    {
        get => _offerWishlistSearchText;
        set
        {
            if (_offerWishlistSearchText == value) return;
            _offerWishlistSearchText = value;
            OnPropertyChanged();
            UpdateVisibleOfferWishlist();
        }
    }

    public string OfferWishlistFilter
    {
        get => _offerWishlistFilter;
        set
        {
            if (value is null || _offerWishlistFilter == value) return;
            _offerWishlistFilter = value;
            OnPropertyChanged();
            UpdateVisibleOfferWishlist();
        }
    }

    public string OfferWishlistSort
    {
        get => _offerWishlistSort;
        set
        {
            if (value is null || _offerWishlistSort == value) return;
            _offerWishlistSort = value;
            OnPropertyChanged();
            UpdateVisibleOfferWishlist();
        }
    }

    public string? OfferWishlistError
    {
        get => _offerWishlistError;
        set
        {
            if (_offerWishlistError == value) return;
            _offerWishlistError = value;
            OnPropertyChanged();
        }
    }

    private Task LoadOfferTrackingAsync(CancellationToken cancellationToken) =>
        SynchronizeOfferTrackingAsync(null, false, cancellationToken);

    internal Task SetOfferTrackingAsync(GameOffer offer, bool tracked, CancellationToken cancellationToken = default) =>
        SynchronizeOfferTrackingAsync(offer, tracked, cancellationToken);

    private async Task SynchronizeOfferTrackingAsync(GameOffer? offer, bool tracked, CancellationToken cancellationToken)
    {
        await _offerTrackingGate.WaitAsync(cancellationToken);
        try
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MainViewModel));
            if (offer is not null)
                await _store.SetOfferTrackedAsync(offer, tracked, cancellationToken);
            // A committed change must be reflected in the open views even if the caller has left the page.
            var saved = await _store.GetTrackedOffersAsync(offer is null ? cancellationToken : CancellationToken.None);
            if (_disposed) return;
            _trackedOfferProducts = saved
                .GroupBy(item => OfferTrackingKey(item.Provider, item.ProductId, item.CountryCode), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var listing in OfferListings)
                listing.IsTracked = _trackedOfferProducts.ContainsKey(OfferTrackingKey(listing.Offer.Provider, listing.Offer.OfferId, listing.Offer.CountryCode));
            OnPropertyChanged(nameof(OfferWishlistCount));
            if (offer is not null)
            {
                RefreshOfferFilters();
                RefreshOfferWishlist();
                PublishControllerOfferCatalog();
            }
        }
        finally { _offerTrackingGate.Release(); }
    }

    internal IReadOnlyList<OfferWishlistEntry> GetOfferWishlistSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        var catalog = OfferListings.Where(listing => listing.Offer.GetPromotionState(now) != OfferPromotionState.Ended)
            .ToLookup(listing => OfferTrackingKey(listing.Offer.Provider, listing.Offer.OfferId, listing.Offer.CountryCode),
                StringComparer.OrdinalIgnoreCase);
        return _trackedOfferProducts.Select(pair =>
            new OfferWishlistEntry(pair.Value, catalog[pair.Key].FirstOrDefault(), _offerPopularity)).ToArray();
    }

    private void RefreshOfferWishlist()
    {
        if (!IsOfferWishlistOpen) return;

        var now = DateTimeOffset.UtcNow;
        var catalog = OfferListings.Where(listing => listing.Offer.GetPromotionState(now) != OfferPromotionState.Ended)
            .ToLookup(listing => OfferTrackingKey(listing.Offer.Provider, listing.Offer.OfferId, listing.Offer.CountryCode),
                StringComparer.OrdinalIgnoreCase);
        var previous = _offerWishlist.ToDictionary(entry => OfferTrackingKey(entry.Saved.Provider, entry.Saved.ProductId, entry.Saved.CountryCode),
            StringComparer.OrdinalIgnoreCase);
        _offerWishlist = _trackedOfferProducts.Select(pair =>
        {
            var listing = catalog[pair.Key].FirstOrDefault();
            if (previous.TryGetValue(pair.Key, out var existing) && existing.Saved == pair.Value
                && ReferenceEquals(existing.CurrentListing, listing))
                return existing;
            return new OfferWishlistEntry(pair.Value, listing, _offerPopularity);
        }).ToArray();
        UpdateVisibleOfferWishlist();
    }

    private void UpdateVisibleOfferWishlist()
    {
        var query = OfferWishlistSearchText.Trim();
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        var matches = _offerWishlist.Where(entry => (OfferWishlistFilter != "discounted" || entry.DiscountPercent > 0)
            && (query.Length == 0 || compare.IndexOf(entry.Offer.Title, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0
                || compare.IndexOf(entry.Offer.Store, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0));
        var ordered = OfferWishlistSort switch
        {
            "discount" => matches.OrderByDescending(entry => entry.DiscountPercent).ThenByDescending(entry => entry.Saved.AddedAtUtc),
            "name" => matches.OrderBy(entry => entry.Offer.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => matches.OrderByDescending(entry => entry.Saved.AddedAtUtc)
        };
        var visible = ordered.ToArray();
        if (!VisibleOfferWishlist.SequenceEqual(visible))
        {
            VisibleOfferWishlist = visible;
            OnPropertyChanged(nameof(VisibleOfferWishlist));
        }
        OnPropertyChanged(nameof(HasOfferWishlistResults));
        OnPropertyChanged(nameof(OfferWishlistCountLabel));
        OnPropertyChanged(nameof(OfferWishlistEmptyText));
    }

    private void RefreshWishlistLocalization()
    {
        OfferWishlistFilters[0].RefreshLabel(LocalizationService.TranslateKey("OfferWishlistAll"));
        OfferWishlistFilters[1].RefreshLabel(LocalizationService.TranslateKey("OfferWishlistDiscounted"));
        OfferWishlistSortOptions[0].RefreshLabel(LocalizationService.TranslateKey("OfferWishlistSortRecent"));
        OfferWishlistSortOptions[1].RefreshLabel(LocalizationService.TranslateKey("OfferWishlistSortDiscount"));
        OfferWishlistSortOptions[2].RefreshLabel(LocalizationService.TranslateKey("OfferWishlistSortName"));
        foreach (var entry in _offerWishlist) entry.RefreshLocalization();
        if (IsOfferWishlistOpen) UpdateVisibleOfferWishlist();
    }
}

public sealed class OfferWishlistEntry : System.ComponentModel.INotifyPropertyChanged
{
    internal OfferWishlistEntry(OfferTrackedProduct saved, OfferListing? currentListing, OfferPopularityCatalog popularity)
    {
        Saved = saved;
        CurrentListing = currentListing;
        Offer = currentListing?.Offer ?? CreateSavedOffer(saved);
        var steamApp = Offer.SteamAppId ?? popularity.Find(Offer)?.SteamAppId;
        ArtworkSources = new[] { GameArtworkResolver.ForSteamApp(steamApp, "header.jpg"), Offer.HeroImageUrl, Offer.ImageUrl }
            .OfType<string>()
            .Concat(OfferArtworkResolver.GetHeroSources(Offer, steamApp))
            .Concat(OfferArtworkResolver.GetCoverSources(Offer, steamApp))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        OpenUrl = new[] { Offer.Url, saved.Presentation?.Url, LegacySteamProduct(saved).Url }
            .FirstOrDefault(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && OfferUrlPolicy.IsTrustedOfferUrl(uri));
    }

    public OfferTrackedProduct Saved { get; }
    public OfferListing? CurrentListing { get; }
    public GameOffer Offer { get; }
    public string? OpenUrl { get; }
    public IReadOnlyList<string> ArtworkSources { get; }
    public bool CanOpen => OpenUrl is not null;
    public bool CanWatchPrice => CurrentListing is { CanWatchPrice: true, Offer.CurrentPrice: not null };
    public int DiscountPercent => Offer.IsDiscount && !Offer.IsUpcoming ? Offer.DiscountPercent.GetValueOrDefault() : 0;
    public string? DiscountLabel => DiscountPercent > 0 ? $"-{DiscountPercent}%" : null;
    public string? OriginalPriceLabel => DiscountPercent > 0 && Offer.OriginalPrice is { } original
        && Offer.CurrentPrice is { } current && original.Currency == current.Currency && original.Amount > current.Amount
        ? Offer.OriginalPriceLabel : null;
    public string PriceLabel => Offer.IsComingSoon && Offer.ReleaseDate is not null
        ? LocalizationService.Translate("Próximamente") : Offer.CardPriceLabel;
    public string AddedLabel => LocalizationService.FormatKey("OfferWishlistAddedDate", Saved.AddedAtUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
    public string? ReleaseLabel => (Offer.ReleaseDate ?? Saved.Presentation?.ReleaseDate) is { } date
        ? LocalizationService.FormatKey("OfferWishlistReleaseDate", date.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)) : null;
    public string StoreLabel => $"{Offer.Store} · {Offer.CountryCode}";

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLocalization() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));

    private static GameOffer CreateSavedOffer(OfferTrackedProduct saved)
    {
        var steam = LegacySteamProduct(saved);
        var art = saved.Presentation;
        return new GameOffer(saved.Provider, saved.ProductId, saved.Title, GameOfferKind.Discount,
            art?.ProductKind ?? OfferProductKind.Unknown, saved.Store, saved.CountryCode, null, null, null,
            art?.Url ?? steam.Url, art?.ImageUrl, null, null, null, saved.CanonicalGameId, saved.Provider, null, saved.AddedAtUtc,
            ReleaseDate: art?.ReleaseDate, StoreProductType: steam.Type, StoreProductId: steam.Id,
            HeroImageUrl: art?.HeroImageUrl, CoverImageUrl: art?.CoverImageUrl);
    }

    private static (string? Type, string? Id, string? Url) LegacySteamProduct(OfferTrackedProduct saved)
    {
        if (saved.Provider is "SteamStore" or "SteamComingSoon"
            && saved.ProductId.Split(':', 2) is [var type, var id] && type is "app" or "sub" or "bundle"
            && uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId) && numericId > 0)
            return (type, id, $"https://store.steampowered.com/{type}/{id}/");
        return default;
    }
}
