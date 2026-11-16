using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;

namespace LauncherLess.Desktop;

// The offers are prepared while Console loads, so that the section opens complete: the catalog is read and laid out in its snapshot,
// and the first offers have their title logos and screenshots on disk and decoded. What the short budget of the loading does not
// finish is finished after the entry (see ContinueConsolePreloadAsync).
public sealed partial class ControllerWindow
{
    private const int StorePreloadBudgetMilliseconds = 2500;
    private const int StorePreloadOffers = 10;
    private const int StorePreloadScreenshotOffers = 3;
    private const int StorePreloadScreenshots = 3;

    // what the offers were prepared from: the changes of the catalog and of the library until then
    private long _storeCatalogChanges;
    private (long Catalog, long Library)? _storePreparedStamp;
    private HttpMessageHandler? _offersMediaHandler;

    // The client of one of the services of offers: the one of the tests when they bring theirs, its own otherwise.
    private HttpClient? NewOffersMediaClient() => _offersMediaHandler is null ? null : new HttpClient(_offersMediaHandler, disposeHandler: false);

    // The items of the catalog with what the library says of each (whether it is owned, whether it works with a controller).
    private async Task<ControllerStoreItem[]> BuildControllerStoreItemsAsync(CancellationToken token)
    {
        await _vm.EnsureControllerOfferCatalogAsync(token);
        await LoadControllerStoreFeaturedRotationAsync();
        var library = await Task.Run(async () =>
        {
            var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, token);
            var manualLinks = await _store.GetOfferProductLinksAsync("IsThereAnyDeal", token);
            var preferences = await _store.GetControllerPreferencesAsync();
            return (Games: games, ManualLinks: manualLinks, Preferences: preferences);
        }, token);
        return _vm.ControllerOfferListings.Select(listing =>
        {
            var offer = listing.Offer;
            var evidence = ControllerOfferCompatibilityResolver.Resolve(offer, library.Games, library.ManualLinks, library.Preferences);
            var identity = _storePopularity.Find(offer);
            var product = identity is not null ? "popular:" + identity.SteamAppId
                : !string.IsNullOrWhiteSpace(offer.CanonicalGameId) ? "canonical:" + offer.CanonicalGameId
                : offer.StableKey;
            return new ControllerStoreItem(offer, offer.StableKey, product, listing.IsTracked,
                evidence.OwnedGameId, evidence.Support, evidence.Description);
        }).ToArray();
    }

    // Reads the catalog and builds its snapshot before the section is open. The first visit uses it when nothing has changed since.
    private async Task PrepareControllerStoreAsync(CancellationToken token)
    {
        var stamp = (Interlocked.Read(ref _storeCatalogChanges), _libraryRevision);
        var items = await BuildControllerStoreItemsAsync(token);
        if (stamp != (Interlocked.Read(ref _storeCatalogChanges), _libraryRevision)) return;
        _storeItems = items;
        UpdateControllerStoreSnapshot(items);
        _storePreparedStamp = stamp;
    }

    // True once, when the section is opened for the first time with the catalog already read and nothing changed since.
    private bool TakePreparedControllerStore()
    {
        var prepared = _storePreparedStamp;
        _storePreparedStamp = null;
        return prepared == (Interlocked.Read(ref _storeCatalogChanges), _libraryRevision) && _storeSnapshot is not null && !_storeLoading;
    }

    // The first cards of the shelves, in the order the section shows them (the first one is the offer it opens previewing).
    private IReadOnlyList<ControllerStoreItem> FirstStoreOffers(int count)
    {
        if (_storeSnapshot is not { } snapshot) return [];
        var query = new ControllerStoreQuery();
        IEnumerable<ControllerStoreItem> Shelf(ControllerStoreCategory category, int take) =>
            ControllerStoreCatalogService.Query(snapshot, query with { Category = category }).Take(take);
        return Shelf(ControllerStoreCategory.Giveaways, 3).Concat(Shelf(ControllerStoreCategory.ComingSoon, 3)).Concat(Shelf(ControllerStoreCategory.Popular, 4))
            .Concat(Shelf(ControllerStoreCategory.Discounts, 3)).Concat(Shelf(ControllerStoreCategory.Featured, 4))
            .DistinctBy(item => item.OfferKey, StringComparer.OrdinalIgnoreCase).Take(count).ToArray();
    }

    // The part of the loading that belongs to the offers: the snapshot, and the logos and screenshots of the first ones for as long
    // as a short budget allows. Offers are not essential: whatever goes wrong here leaves the section to be read when it is opened.
    private async Task PrepareConsoleOffersSectionAsync(CancellationToken token)
    {
        try { await PrepareControllerStoreAsync(token); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Trace.WriteLine($"Console offers snapshot: {error.GetType().Name}");
            return;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(StorePreloadBudgetMilliseconds);
        try { await PreloadStoreOfferMediaAsync(budget.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OperationCanceledException) { Trace.WriteLine($"Console offers media: {error.GetType().Name}"); }
    }

    // Logos and screenshots of the first offers, downloaded when the Media settings allow it and decoded for the section. The
    // downloads are shared with the section, so what a budget cuts short keeps going and is there when the section asks.
    private async Task PreloadStoreOfferMediaAsync(CancellationToken token)
    {
        var offers = FirstStoreOffers(StorePreloadOffers);
        if (offers.Count == 0) return;
        var images = _mediaPolicySettings.Images;
        var canFetch = images.NetworkMode == MediaNetworkMode.OnSelection && images.AllowPersistentDownloads;
        await Task.WhenAll(offers.Select((item, index) =>
            PreloadStoreOfferMediaAsync(item, index < StorePreloadScreenshotOffers, canFetch, token))).WaitAsync(token);
    }

    private async Task PreloadStoreOfferMediaAsync(ControllerStoreItem item, bool screenshots, bool canFetch, CancellationToken token)
    {
        try
        {
            var appText = KnownStoreOfferSteamApp(item.Offer) ?? (canFetch ? await FindStoreOfferSteamAppAsync(item.Offer, token) : null);
            if (appText is null || !uint.TryParse(appText, NumberStyles.None, CultureInfo.InvariantCulture, out var app)) return;
            if (!_storeTitleLogos.ContainsKey(appText))
            {
                var logoPath = StoredStoreLogoPath(appText) ?? (canFetch ? await _storeLogos.LoadAsync(app, token) : null);
                if (logoPath is not null)
                {
                    await PreparedImageCache.PreloadAsync(logoPath, 700, token);
                    CachedStoreTitleLogo(appText);
                }
            }
            if (!screenshots) return;
            var pictures = canFetch ? await _storeScreenshots.LoadAsync(app, token) : _storeScreenshots.GetCached(app);
            foreach (var picture in pictures.Take(StorePreloadScreenshots))
                await PreparedImageCache.PreloadAsync(picture, 600, token);
        }
        catch (Exception error) when (error is not OperationCanceledException) { Trace.WriteLine($"Console offer media: {error.GetType().Name}"); }
    }
}
