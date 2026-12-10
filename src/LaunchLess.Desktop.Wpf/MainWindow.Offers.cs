using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.ViewModels;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private const int OfferStoreCardDecodeWidth = 640;
    private const int OfferEditorialSpotlightDecodeWidth = 640;
    private const int OfferEditorialCompactDecodeWidth = 320;
    private const int OfferCatalogGridDecodeWidth = 480;
    private const int OfferCatalogListDecodeWidth = 320;

    private OfferPageArtworkPreloader? _offerPagePreloader;
    internal FileImageConverter? OfferPagePreloaderConverter => _offerPagePreloader?.Converter;
    private OfferStoreShelf[] _subscribedOfferStoreShelves = [];
    private DispatcherTimer? _offerScrollPreloadTimer;
    private bool _offerPreloadQueued;
    private bool _offerPreloadDisposed;

    private void InitializeOfferPagePreloading()
    {
        var converter = TryFindResource("FileImage") as FileImageConverter
            ?? Application.Current?.TryFindResource("FileImage") as FileImageConverter
            ?? new FileImageConverter();
        _offerPagePreloader = new OfferPageArtworkPreloader(converter);
        _offerScrollPreloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _offerScrollPreloadTimer.Tick += (_, _) =>
        {
            _offerScrollPreloadTimer.Stop();
            RefreshOfferAdjacentPagePreload();
        };
        _viewModel.PopularOfferShelf.PageChanged += OfferShelf_PageChanged;
        _viewModel.HighDiscountOfferShelf.PageChanged += OfferShelf_PageChanged;
        _viewModel.FreeOfferShelf.PageChanged += OfferShelf_PageChanged;
        _viewModel.OfferCatalogPageChanged += OfferShelf_PageChanged;
        OffersContentScroller.IsVisibleChanged += OffersContentScroller_IsVisibleChanged;
        SyncOfferStoreShelfSubscriptions();
    }

    private void DisposeOfferPagePreloading()
    {
        _offerPreloadDisposed = true;
        _offerScrollPreloadTimer?.Stop();
        OffersContentScroller.IsVisibleChanged -= OffersContentScroller_IsVisibleChanged;
        _viewModel.PopularOfferShelf.PageChanged -= OfferShelf_PageChanged;
        _viewModel.HighDiscountOfferShelf.PageChanged -= OfferShelf_PageChanged;
        _viewModel.FreeOfferShelf.PageChanged -= OfferShelf_PageChanged;
        _viewModel.OfferCatalogPageChanged -= OfferShelf_PageChanged;
        foreach (var shelf in _subscribedOfferStoreShelves)
            shelf.PageChanged -= OfferShelf_PageChanged;
        _subscribedOfferStoreShelves = [];
        _offerPagePreloader?.Clear();
    }

    private void OffersContentScroller_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        ScheduleOfferAdjacentPagePreload();

    private void SyncOfferStoreShelfSubscriptions()
    {
        foreach (var shelf in _subscribedOfferStoreShelves)
            shelf.PageChanged -= OfferShelf_PageChanged;
        _subscribedOfferStoreShelves = _offerPreloadDisposed ? [] : _viewModel.OfferStoreShelves.ToArray();
        foreach (var shelf in _subscribedOfferStoreShelves)
            shelf.PageChanged += OfferShelf_PageChanged;
    }

    private void OfferShelf_PageChanged(object? sender, EventArgs e) => ScheduleOfferAdjacentPagePreload();

    private void ScheduleOfferAdjacentPagePreload(bool throttled = false)
    {
        if (_offerPreloadDisposed || _offerPagePreloader is null || !IsInitialized || _exitCancellation.IsCancellationRequested) return;
        if (!OffersContentScroller.IsVisible || !OffersTab.IsSelected || _viewModel.IsOfferWishlistOpen)
        {
            _offerScrollPreloadTimer?.Stop();
            _offerPagePreloader.Clear();
            return;
        }

        if (throttled && _offerScrollPreloadTimer is not null)
        {
            _offerScrollPreloadTimer.Stop();
            _offerScrollPreloadTimer.Start();
            return;
        }

        _offerScrollPreloadTimer?.Stop();
        if (_offerPreloadQueued) return;
        _offerPreloadQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _offerPreloadQueued = false;
            RefreshOfferAdjacentPagePreload();
        }));
    }

    private void RefreshOfferAdjacentPagePreload()
    {
        if (_offerPreloadDisposed || _offerPagePreloader is null || !IsInitialized || _exitCancellation.IsCancellationRequested) return;
        if (!OffersContentScroller.IsVisible || !OffersTab.IsSelected || _viewModel.IsOfferWishlistOpen)
        {
            _offerPagePreloader.Clear();
            return;
        }

        var currentTargets = new List<OfferArtworkPreloadTarget>();
        var adjacentTargets = new List<OfferArtworkPreloadTarget>();
        if (_viewModel.HasEditorialContent)
        {
            AddEditorialShelfTargets(currentTargets, adjacentTargets, PopularOfferShelfHost, _viewModel.PopularOfferShelf);

            var storeShelves = _viewModel.OfferStoreShelves;
            for (var index = 0; index < storeShelves.Count; index++)
            {
                var shelf = storeShelves[index];
                var container = OfferStoreShelvesList.ItemContainerGenerator.ContainerFromItem(shelf) as FrameworkElement;
                var nearViewport = container is { ActualHeight: > 0 }
                    ? IsNearOffersViewport(container)
                    : OfferStoreShelvesList.ActualHeight <= 0 && index < 4;
                if (!nearViewport) continue;

                AddHeroTargets(currentTargets, shelf.Items, OfferStoreCardDecodeWidth);
                AddHeroTargets(adjacentTargets, shelf.NextPageItems, OfferStoreCardDecodeWidth);
                AddHeroTargets(adjacentTargets, shelf.PreviousPageItems, OfferStoreCardDecodeWidth);
            }

            AddEditorialShelfTargets(currentTargets, adjacentTargets, HighDiscountOfferShelfHost, _viewModel.HighDiscountOfferShelf);
            AddEditorialShelfTargets(currentTargets, adjacentTargets, FreeOfferShelfHost, _viewModel.FreeOfferShelf);
        }

        if (_viewModel.HasVisibleOffers && (!_viewModel.HasEditorialContent || IsNearOffersViewport(OffersCatalogSection)))
        {
            var decodeWidth = _viewModel.IsOfferListView ? OfferCatalogListDecodeWidth : OfferCatalogGridDecodeWidth;
            AddCoverTargets(currentTargets, _viewModel.VisibleOfferListings, decodeWidth);
            AddCoverTargets(adjacentTargets, _viewModel.NextOfferPageListings, decodeWidth);
            AddCoverTargets(adjacentTargets, _viewModel.PreviousOfferPageListings, decodeWidth);
        }

        currentTargets.AddRange(adjacentTargets);
        _offerPagePreloader.UpdateTargets(currentTargets);
    }

    private void AddEditorialShelfTargets(List<OfferArtworkPreloadTarget> currentTargets, List<OfferArtworkPreloadTarget> adjacentTargets, FrameworkElement host, OfferEditorialShelf shelf)
    {
        if (!shelf.HasItems || !IsNearOffersViewport(host)) return;
        AddEditorialPageTargets(currentTargets, shelf.SpotlightOffer, shelf.Items);
        var next = shelf.NextPageSnapshot;
        AddEditorialPageTargets(adjacentTargets, next.Spotlight, next.Items);
        var previous = shelf.PreviousPageSnapshot;
        AddEditorialPageTargets(adjacentTargets, previous.Spotlight, previous.Items);
    }

    private static void AddEditorialPageTargets(List<OfferArtworkPreloadTarget> targets, OfferListing? spotlight, IEnumerable<OfferListing> items)
    {
        if (spotlight is not null && spotlight.HeroImageSources.Count > 0)
            targets.Add(new OfferArtworkPreloadTarget(spotlight.HeroImageSources, OfferEditorialSpotlightDecodeWidth));
        AddCoverTargets(targets, items, OfferEditorialCompactDecodeWidth);
    }

    private static void AddHeroTargets(List<OfferArtworkPreloadTarget> targets, IEnumerable<OfferListing> offers, int decodeWidth)
    {
        foreach (var offer in offers)
            if (offer.HeroImageSources.Count > 0)
                targets.Add(new OfferArtworkPreloadTarget(offer.HeroImageSources, decodeWidth));
    }

    private static void AddCoverTargets(List<OfferArtworkPreloadTarget> targets, IEnumerable<OfferListing> offers, int decodeWidth)
    {
        foreach (var offer in offers)
            if (offer.CoverImageSources.Count > 0)
                targets.Add(new OfferArtworkPreloadTarget(offer.CoverImageSources, decodeWidth));
    }

    private bool IsNearOffersViewport(FrameworkElement? element)
    {
        var viewportHeight = OffersContentScroller.ViewportHeight > 0
            ? OffersContentScroller.ViewportHeight
            : OffersContentScroller.ActualHeight;
        if (viewportHeight <= 0) return true;
        if (element is null || !element.IsVisible || element.ActualHeight <= 0) return false;
        if (!OffersContentScroller.IsAncestorOf(element)) return false;

        var bounds = element.TransformToAncestor(OffersContentScroller)
            .TransformBounds(new Rect(element.RenderSize));
        var margin = Math.Max(480, viewportHeight * 1.15);
        return bounds.Bottom >= -margin && bounds.Top <= viewportHeight + margin;
    }

    internal void OfferStoreShelf_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OfferStoreShelf shelf })
        {
            shelf.SetWidth(e.NewSize.Width);
            if (e.PreviousSize.Width <= 0 && e.NewSize.Width > 0)
                ScheduleOfferAdjacentPagePreload();
        }
    }

    private readonly OffersCacheStore _offersCache;
    private readonly OfferPriceWatchService _offerPriceWatch;

    internal void ClearOffersSearchField_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { TemplatedParent: TextBox search }) return;
        search.SetCurrentValue(TextBox.TextProperty, string.Empty);
        search.Focus();
    }

    internal void OpenOfferWishlist_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.OfferWishlistError = null;
        _viewModel.IsOfferWishlistOpen = true;
        UpdateOfferCarouselTimer();
        ScheduleOfferAdjacentPagePreload();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => OfferWishlistSearchInput.Focus()));
    }

    internal void CloseOfferWishlist_Click(object sender, RoutedEventArgs e) => CloseOfferWishlist();

    internal void OfferWishlist_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseOfferWishlist();
        e.Handled = true;
    }

    private void CloseOfferWishlist()
    {
        _viewModel.IsOfferWishlistOpen = false;
        UpdateOffersHeroLayout();
        ScheduleOfferAdjacentPagePreload();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => OfferWishlistButton.Focus()));
    }

    internal async void RemoveOfferWishlistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ViewModels.OfferWishlistEntry entry } button) return;
        var restoreFocus = button.IsKeyboardFocusWithin;
        button.IsEnabled = false;
        _viewModel.OfferWishlistError = null;
        try
        {
            await _viewModel.SetOfferTrackingAsync(entry.Offer, false, _exitCancellation.Token);
            if (restoreFocus && _viewModel.IsOfferWishlistOpen) OfferWishlistSearchInput.Focus();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            _viewModel.OfferWishlistError = LocalizationService.FormatKey("OfferWishlistRemoveError", LocalizationService.Translate(error.Message));
        }
        finally { button.IsEnabled = true; }
    }

    internal async void SaveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e)
    {
        var apiKey = IsThereAnyDealApiKeyInput.Password;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            DialogService.Show(this, "Escribe la clave antes de guardarla.", "Clave de IsThereAnyDeal", AppDialogButtons.OK, AppDialogKind.Information);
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
            DialogService.Show(this, error.Message, "No se pudo guardar la clave", AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    internal async void RemoveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _offersCredentials.RemoveAsync();
            _viewModel.SetIsThereAnyDealApiKeyConfigured(false);
            _viewModel.SetStatusMessage("Se eliminó la clave de IsThereAnyDeal.");
        }
        catch (Exception error)
        {
            DialogService.Show(this, error.Message, "No se pudo eliminar la clave", AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    internal async void OpenOffer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string rawUrl }
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || !IsTrustedOfferUrl(uri))
        {
            DialogService.Show(this, "El proveedor devolvió un enlace no válido.", "Enlace de oferta", AppDialogButtons.OK, AppDialogKind.Warning);
            return;
        }

        try { if (Services.Storefronts.StorefrontNavigationService.Resolve(uri) is { } storefront) await OpenStorefrontAsync(storefront.Id, uri); else Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { DialogService.Show(this, error.Message, "No se pudo abrir la oferta", AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    private async Task RecordManualOfferRefreshAsync(int items)
    {
        try
        {
            await _syncCoordinator.RecordManualSyncSuccessAsync("offers-refresh", "Offers", items, TimeSpan.FromHours(4), _exitCancellation.Token);
            await CheckOfferPricesAndNotifyAsync(_exitCancellation.Token);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.Offers", "MainWindow.Offers suppressed exception", diagnosticError); }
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
            var notificationsEnabled = await ReadBooleanPreferenceAsync("notifications.priceAlerts", true);
            await Dispatcher.InvokeAsync(async () =>
            {
                foreach (var notification in pending)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (notificationsEnabled)
                    {
                        var title = TruncateBalloon(notification.Title, 63);
                        var message = TruncateBalloon(notification.Message, 240);
                        ShowAppNotice(title, message, Forms.ToolTipIcon.Info, 7000);
                    }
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

    internal async void LinkOffer_Click(object sender, RoutedEventArgs e)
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

    internal async void ConfigureOfferWatch_Click(object sender, RoutedEventArgs e)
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
                await _viewModel.SetOfferTrackingAsync(listing.Offer, true, _exitCancellation.Token);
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
