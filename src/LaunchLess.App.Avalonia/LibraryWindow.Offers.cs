using Avalonia.Interactivity;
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
            var profileDirectory = Path.GetDirectoryName(Path.GetFullPath(session.Store.DatabasePath))!;
            var cache = new OffersCacheStore(Path.Combine(profileDirectory, "offers.db"));
            var credentials = _secrets is { } protector ? new ProtectedOfferApiKey(session.Store, protector) : null;
            using var catalog = new OffersCatalogService(cache, credentials, new GamerPowerOffersProvider(),
                new IsThereAnyDealOffersProvider(), new GogOffersProvider(), new PartnerCatalogOffersProvider("gmg"),
                new PartnerCatalogOffersProvider("humble"), new SteamStoreOffersProvider(), new EpicStoreOffersProvider(),
                new EpicPromotionsOffersProvider(), new XboxStoreOffersProvider(), new XboxGamePassOffersProvider(),
                new PlayStationStoreOffersProvider(), new SteamComingSoonOffersProvider());
            var dialog = new OffersWindow(session.Store, catalog, credentials);
            _offersDialog = dialog;
            _gamepadBaseline = true;
            try { await dialog.ShowDialog(this); }
            finally
            {
                await dialog.FinishPendingWorkAsync();
                _offersDialog = null;
                if (!_closed) _gamesView.Focus();
            }
        });
    }
}
