using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private readonly OffersCacheStore _offersCache;
    private readonly OfferPriceWatchService _offerPriceWatch;

    private async void SaveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e)
    {
        var apiKey = IsThereAnyDealApiKeyInput.Password;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            MessageBox.Show(this, "Escribe la clave antes de guardarla.", "Clave de IsThereAnyDeal", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _offersCredentials.SaveAsync(apiKey);
            IsThereAnyDealApiKeyInput.Clear();
            _viewModel.SetIsThereAnyDealApiKeyConfigured(true);
            _viewModel.SetStatusMessage("La clave de IsThereAnyDeal se guardó cifrada para esta cuenta de Windows.");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "No se pudo guardar la clave", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RemoveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _offersCredentials.RemoveAsync();
            _viewModel.SetIsThereAnyDealApiKeyConfigured(false);
            _viewModel.SetStatusMessage("Se eliminó la clave de IsThereAnyDeal.");
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "No se pudo eliminar la clave", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OpenOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string rawUrl }
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || !IsTrustedOfferUrl(uri))
        {
            MessageBox.Show(this, "El proveedor devolvió un enlace no válido.", "Enlace de oferta", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try { if (Services.Storefronts.StorefrontNavigationService.Resolve(uri) is { } storefront) await OpenStorefrontAsync(storefront.Id, uri); else Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "No se pudo abrir la oferta", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ResetOfferFilters_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.OfferSearchText = string.Empty;
        _viewModel.SelectedOfferKind = "all";
        _viewModel.SelectedOfferStore = "all";
    }

    private async Task RecordManualOfferRefreshAsync(int items)
    {
        try
        {
            await _syncCoordinator.RecordManualSyncSuccessAsync("offers-refresh", "Offers", items, TimeSpan.FromHours(4), _exitCancellation.Token);
            await CheckOfferPricesAndNotifyAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { }
    }

    private async Task CheckOfferPricesAndNotifyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _offerPriceWatch.CheckAsync(_viewModel.CurrentOfferCountry, _viewModel.CurrentOfferStoreIds, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            await Dispatcher.InvokeAsync(() => _viewModel.SetStatusMessage(LocalizationService.Format("No se pudieron revisar las alertas de precio: {0}", LocalizationService.Translate(error.Message))));
        }

        await DeliverPendingOfferNotificationsAsync(cancellationToken);
    }

    private async Task DeliverPendingOfferNotificationsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var pending = await _offerPriceWatch.GetPendingNotificationsAsync(cancellationToken);
            await Dispatcher.InvokeAsync(async () =>
            {
                foreach (var notification in pending)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var title = TruncateBalloon(notification.Title, 63);
                    var message = TruncateBalloon(notification.Message, 240);
                    _trayIcon.ShowBalloonTip(7000, title, message, Forms.ToolTipIcon.Info);
                    await _offerPriceWatch.MarkNotificationDeliveredAsync(notification, cancellationToken);
                }
            }).Task.Unwrap();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            await Dispatcher.InvokeAsync(() => _viewModel.SetStatusMessage(LocalizationService.Format("No se pudieron mostrar las alertas de precio: {0}", LocalizationService.Translate(error.Message))));
        }
    }

    private async void LinkOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ViewModels.OfferListing listing }) return;
        var dialog = new OfferGameLinkWindow(_viewModel.OfferLinkCandidates, listing.IsLinked) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            if (dialog.IsUnlinkRequested) await _viewModel.RemoveOfferLinkAsync(listing, _exitCancellation.Token);
            else if (dialog.SelectedGame is { } game) await _viewModel.LinkOfferToGameAsync(listing, game, _exitCancellation.Token);
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar el vínculo: {0}", LocalizationService.Translate(error.Message))); }
    }

    private async void ConfigureOfferWatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ViewModels.OfferListing listing }) return;
        try
        {
            if (listing.Offer.CurrentPrice is null || !Guid.TryParse(listing.Offer.CanonicalGameId, out _))
                throw new InvalidOperationException("Esta oferta no tiene un precio y una identidad verificables para crear una alerta.");

            var rules = await _store.GetOfferWatchRulesAsync(_exitCancellation.Token);
            var existing = rules.FirstOrDefault(rule => rule.Provider == listing.Offer.Provider
                && rule.ProductId == listing.Offer.CanonicalGameId
                && rule.CountryCode.Equals(listing.Offer.CountryCode, StringComparison.OrdinalIgnoreCase));
            var dialog = new OfferWatchSettingsWindow(listing.Offer, existing) { Owner = this };
            if (dialog.ShowDialog() != true) return;

            if (!listing.IsTracked)
            {
                await _store.SetOfferTrackedAsync(listing.Offer, true, _exitCancellation.Token);
                _viewModel.SetOfferTrackedState(listing, true);
            }
            await _store.SaveOfferWatchSettingsAsync(listing.Offer.Provider, listing.Offer.CanonicalGameId!, listing.Offer.CountryCode,
                dialog.TargetPrice, dialog.NotificationsEnabled, cancellationToken: _exitCancellation.Token);
            var updated = (await _store.GetOfferWatchRulesAsync(_exitCancellation.Token)).FirstOrDefault(rule => rule.Provider == listing.Offer.Provider
                && rule.ProductId == listing.Offer.CanonicalGameId
                && rule.CountryCode.Equals(listing.Offer.CountryCode, StringComparison.OrdinalIgnoreCase));
            if (updated is not null) await _offersCache.ClearPriceObservationAsync(updated.Id, _exitCancellation.Token);
            _viewModel.SetStatusMessage(dialog.NotificationsEnabled
                ? LocalizationService.Format("Alerta de precio guardada para {0}.", listing.Offer.Title)
                : LocalizationService.Format("Objetivo guardado para {0}; las notificaciones están desactivadas.", listing.Offer.Title));
        }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo guardar la alerta de precio: {0}", LocalizationService.Translate(error.Message))); }
    }

    private static string TruncateBalloon(string value, int maxLength)
    {
        var clean = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return clean.Length <= maxLength ? clean : clean[..(maxLength - 1)] + "…";
    }

    private static bool IsTrustedOfferUrl(Uri uri) => OfferUrlPolicy.IsTrustedOfferUrl(uri);

    private async void OpenTrustedOfferFromController(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) || !IsTrustedOfferUrl(uri))
        {
            _viewModel.SetStatusMessage("El proveedor devolvió un enlace de oferta no válido.");
            return;
        }
        try { if (Services.Storefronts.StorefrontNavigationService.Resolve(uri) is { } storefront) await OpenStorefrontAsync(storefront.Id, uri); else Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Format("No se pudo abrir la oferta: {0}", LocalizationService.Translate(error.Message))); }
    }
}
