using Avalonia.Interactivity;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.Offers;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private OffersWindow? _offersDialog;

    private async void OffersClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            if (_coreServices is { } core)
            {
                if (UseEmbeddedDesktopSections)
                {
                    var dialog = new OffersWindow(session.Store, core.OffersCatalog, core.OfferCredentials, core.OfferPriceWatch, core)
                    {
                        EmbeddedHostWindow = this,
                        OpenInIntegratedBrowser = url => _ = OpenBrowserAsync(url)
                    };
                    EmbedSectionWindow("offers", dialog,
                        onActivate: () => dialog.ActivateEmbedded(),
                        onCleanup: () => dialog.DeactivateEmbedded());
                    return;
                }
                var modalDialog = new OffersWindow(session.Store, core.OffersCatalog, core.OfferCredentials, core.OfferPriceWatch, core)
                {
                    OpenInIntegratedBrowser = url => _ = OpenBrowserAsync(url)
                };
                _offersDialog = modalDialog;
                _gamepadBaseline = true;
                try { await ShowOwnedDialogAsync(modalDialog); }
                finally
                {
                    await modalDialog.FinishPendingWorkAsync();
                    _offersDialog = null;
                    if (!_closed) _gamesView.Focus();
                }
                return;
            }

            var profileDirectory = Path.GetDirectoryName(Path.GetFullPath(session.Store.DatabasePath))!;
            var cache = new OffersCacheStore(Path.Combine(profileDirectory, "offers.db"));
            var credentials = _secrets is { } protector ? new ProtectedOfferApiKey(session.Store, protector) : null;
            var itadProvider = new IsThereAnyDealOffersProvider();
            if (UseEmbeddedDesktopSections)
            {
                var catalog = new OffersCatalogService(cache, credentials, new GamerPowerOffersProvider(),
                    itadProvider, new GogOffersProvider(), new PartnerCatalogOffersProvider("gmg"),
                    new PartnerCatalogOffersProvider("humble"), new SteamStoreOffersProvider(), new EpicStoreOffersProvider(),
                    new EpicPromotionsOffersProvider(), new XboxStoreOffersProvider(), new XboxGamePassOffersProvider(),
                    new PlayStationStoreOffersProvider(), new SteamComingSoonOffersProvider());
                var priceWatch = credentials is not null
                    ? new CoreOfferPriceWatchService(session.Store, cache, credentials, itadProvider, ownsProvider: false)
                    : null;
                var dialog = new OffersWindow(session.Store, catalog, credentials, priceWatch)
                {
                    EmbeddedHostWindow = this,
                    OpenInIntegratedBrowser = url => _ = OpenBrowserAsync(url)
                };
                EmbedSectionWindow("offers", dialog,
                    onActivate: () => dialog.ActivateEmbedded(),
                    onCleanup: () =>
                    {
                        dialog.DeactivateEmbedded();
                        priceWatch?.Dispose();
                        catalog.Dispose();
                    });
                return;
            }
            using var modalCatalog = new OffersCatalogService(cache, credentials, new GamerPowerOffersProvider(),
                itadProvider, new GogOffersProvider(), new PartnerCatalogOffersProvider("gmg"),
                new PartnerCatalogOffersProvider("humble"), new SteamStoreOffersProvider(), new EpicStoreOffersProvider(),
                new EpicPromotionsOffersProvider(), new XboxStoreOffersProvider(), new XboxGamePassOffersProvider(),
                new PlayStationStoreOffersProvider(), new SteamComingSoonOffersProvider());
            using var modalPriceWatch = credentials is not null
                ? new CoreOfferPriceWatchService(session.Store, cache, credentials, itadProvider, ownsProvider: false)
                : null;
            var fallbackDialog = new OffersWindow(session.Store, modalCatalog, credentials, modalPriceWatch)
            {
                OpenInIntegratedBrowser = url => _ = OpenBrowserAsync(url)
            };
            _offersDialog = fallbackDialog;
            _gamepadBaseline = true;
            try { await ShowOwnedDialogAsync(fallbackDialog); }
            finally
            {
                await fallbackDialog.FinishPendingWorkAsync();
                _offersDialog = null;
                if (!_closed) _gamesView.Focus();
            }
        });
    }
}
