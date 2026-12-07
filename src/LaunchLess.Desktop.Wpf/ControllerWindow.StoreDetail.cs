using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Offers;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

// The detail of an offer, in the manner of the page of a game: the art of the game behind, as on the lists, and on the left the
// store, the title (its logo when Steam has one), the price, the actions and the description. After a few seconds the trailer of
// the game, when Steam has one, plays as the background in place of the art, with the same fades. Below, bands the focus glides
// through: the screenshots of the game and more offers of the same store.
public sealed partial class ControllerWindow
{
    private const int StoreTrailerDelayMilliseconds = 3000;
    private const int StoreTrailerFadeMilliseconds = 700;
    private const double StoreDetailCompactHeight = 700;

    private readonly List<Button> _storeDetailActions = [];
    // the rows the focus moves through: the actions, the screenshots of the game and more offers of the store
    private readonly List<GameBand> _storeDetailBands = [];
    private GameBand? _storeDetailFocusedBand;
    private StackPanel? _storeDetailPage;
    private CancellationTokenSource? _storeDetailCancellation;
    private SteamOfferScreenshots _storeScreenshots = null!;
    // the action of the detail that had the focus last: the detail is drawn again after following the offer, and the focus returns to it
    private string? _storeDetailFocusKey;
    private bool _storeDetailLayout;
    private bool _storeWishlistUpdating;

    private readonly DispatcherTimer _storeTrailerTimer = new() { Interval = TimeSpan.FromMilliseconds(StoreTrailerDelayMilliseconds) };
    private bool _storeTrailerTimerWired;
    private string? _storeTrailerOfferKey;
    private ControllerStoreItem? _storeTrailerItem;
    private CancellationTokenSource? _storeTrailerCancellation;
    private UIElement? _storeTrailerSurface;

    private bool OfferDetailRouteSelected => _storeRoute == ControllerStoreRoute.Detail && _storeSelectedItem is not null;
    private bool OfferDetailActive => _screen == "Ofertas" && OfferDetailRouteSelected;

    // The detail takes the whole area of the offers: no store tabs and no preview over the list. The art and the shading behind
    // are the ones of the lists.
    private void ApplyControllerStoreDetailLayout(bool detail)
    {
        _storeDetailLayout = detail;
        if (_storeLayout.RowDefinitions.Count == 3)
        {
            _storeLayout.RowDefinitions[0].Height = detail ? new GridLength(0) : new GridLength(60);
            if (detail) _storeLayout.RowDefinitions[1].Height = new GridLength(0);
        }
        _storeToolbar.Visibility = detail ? Visibility.Collapsed : Visibility.Visible;
        _storePreviewInfo.Visibility = detail ? Visibility.Collapsed : Visibility.Visible;
        if (detail) return;
        _storeDetailFocusKey = null;
        StopStoreOfferTrailer();
        CancelStoreDetailWork();
    }

    // What the detail has going on: the load of the screenshots, its rows and what remembers them.
    private void CancelStoreDetailWork()
    {
        var cancellation = _storeDetailCancellation;
        _storeDetailCancellation = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        _storeDetailActions.Clear();
        _storeDetailBands.Clear();
        _storeDetailFocusedBand = null;
        _storeDetailPage = null;
        if (ReferenceEquals(_descriptionPageScroller, _storeScroller))
        {
            _gameDescriptionScroll = null;
            _descriptionPageScroller = null;
        }
    }

    private void RenderControllerStoreDetail(ControllerStoreItem item)
    {
        UpdateAmbientBackground();
        CancelStoreDetailWork();
        var cancellation = _storeDetailCancellation = CancellationTokenSource.CreateLinkedTokenSource(_storeLifetime.Token);
        bool Current() => !_closed && !cancellation.IsCancellationRequested && OfferDetailActive
            && string.Equals(_storeSelectedItem?.OfferKey, item.OfferKey, StringComparison.OrdinalIgnoreCase);
        var offer = item.Offer;
        var width = _storeRoot.ActualWidth;
        var compact = _storeRoot.ActualHeight < StoreDetailCompactHeight;
        // the bottom margin lets the last band glide up to the top of the window
        var page = new StackPanel { Margin = new Thickness(22, compact ? 4 : 12, 22, 72) };
        _storeDetailPage = page;
        page.AddHandler(System.Windows.Input.Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is FrameworkElement focused) OnStoreDetailFocus(focused);
        }), true);
        page.AddHandler(System.Windows.Input.Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is DependencyObject next && !IsInside(next, page)) ResetStoreDetailCarouselSelection();
        }), true);
        var hero = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = Math.Max(480, Math.Min(width * .52, 900)) };
        page.Children.Add(hero);

        // the store, the title (the logo of the game when Steam has one) and the price
        var storeLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        if (CreateOfferStoreLogo(offer.Store, 21) is { } storeLogo) storeLine.Children.Add(storeLogo);
        storeLine.Children.Add(PreviewText(OfferStoreName(offer.Store), 15, FontWeights.SemiBold, muted: true));
        hero.Children.Add(storeLine);
        hero.Children.Add(CreateStoreOfferTitle(offer, compact ? 64 : Height < 900 ? 92 : 116, 42, hero.MaxWidth, wrapText: true));
        hero.Children.Add(CreateStorePriceLine(item, compact: false, detail: true));
        if (offer.HistoricalLowContextLabel is { } historicalLowLine)
        {
            var historicalLowText = GameText(historicalLowLine, 15, muted: true);
            historicalLowText.Margin = new Thickness(2, 6, 0, 0);
            hero.Children.Add(historicalLowText);
        }

        hero.Children.Add(CreateStoreDetailActions(item));

        if (StoreOfferFactsLine(offer) is { } factsLine)
        {
            var facts = PreviewText(factsLine, 16, FontWeights.Normal, muted: true);
            facts.Margin = new Thickness(2, 8, 0, 0);
            hero.Children.Add(facts);
        }
        if (StoreOfferNotesLine(offer) is { } notesLine)
        {
            var notes = GameText(notesLine, 15, muted: true);
            notes.Margin = new Thickness(2, 3, 0, 0);
            hero.Children.Add(notes);
        }
        if (offer.GetPromotionState(DateTimeOffset.UtcNow) == OfferPromotionState.Ended)
        {
            var ended = GameText(LocalizationService.Translate("Esta oferta ha terminado."), 16);
            ended.Margin = new Thickness(2, 6, 0, 0);
            hero.Children.Add(ended);
        }
        if (!string.IsNullOrWhiteSpace(offer.Description))
            hero.Children.Add(CreateGameDescription(GameText(CleanStoreDescription(offer.Description), 18), _storeScroller));

        var actionsBand = new GameBand("actions", hero);
        actionsBand.Items.AddRange(_storeDetailActions);
        _storeDetailBands.Add(actionsBand);
        AddStoreDetailScreenshotsBand(page, item, Current, cancellation.Token);
        AddStoreDetailMoreBand(page, item, width);
        _storeContent.Children.Add(page);
        ScheduleStoreOfferTrailer(item);
    }

    // The store and the browser of Console, then two actions that are only an icon: the system browser and following the offer (a
    // plus, which becomes a tick once it is followed). A store without an application, or without one installed, leaves the browser
    // as the main action.
    private WrapPanel CreateStoreDetailActions(ControllerStoreItem item)
    {
        var offer = item.Offer;
        var actions = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        var actionable = IsControllerOfferActionable(offer);
        var address = OfferStoreApps.ResolveAddress(offer) is { } resolved && OfferStoreApps.IsInstalled(resolved) ? resolved : null;
        if (address is not null)
            AddStoreDetailAction(actions, "store:detail:app", LocalizationService.Format(
                offer.Kind == GameOfferKind.Giveaway ? "Reclamar en {0}" : "Abrir en {0}", OfferStoreName(offer.Store)),
                () => OpenControllerOfferInStoreApp(item, address), primary: true, actionable);
        AddStoreDetailAction(actions, "store:detail:browser", LocalizationService.Translate("Ver en el navegador"),
            () => OpenControllerOfferInBrowser(item), primary: address is null, actionable);

        var external = CreateStoreDetailIconAction("store:detail:external", "Navegador externo",
            LocalizationService.Translate("Abrir en el navegador del sistema"), () => OpenControllerOfferExternally(item));
        external.IsEnabled = actionable;
        RegisterStoreDetailAction(actions, external);

        var wishlist = CreateStoreDetailIconAction("store:detail:track", item.IsTracked ? "En deseados" : "Deseados",
            LocalizationService.TranslateKey(item.IsTracked ? "OfferWishlistRemove" : "OfferWishlistAdd"), () => _ = Safe(async () =>
        {
            if (_storeWishlistUpdating) return;
            _storeWishlistUpdating = true;
            try
            {
                var nextTracked = !item.IsTracked;
                var previousFocusKey = _storeReturnFocusKey;
                await _vm.SetControllerOfferTrackedAsync(item.Offer, nextTracked, _storeLifetime.Token);
                if (_closed) return;
                var updated = item with { IsTracked = nextTracked };
                _storeSelectedItem = updated;
                _storeReturnFocusKey = !string.IsNullOrEmpty(previousFocusKey)
                    && previousFocusKey.EndsWith("|" + updated.OfferKey, StringComparison.OrdinalIgnoreCase)
                    ? previousFocusKey
                    : updated.OfferKey;
                var trackedByKey = _vm.ControllerOfferListings
                    .GroupBy(listing => listing.Offer.StableKey, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().IsTracked, StringComparer.OrdinalIgnoreCase);
                _storeItems = _storeItems.Select(old => old.OfferKey.Equals(updated.OfferKey, StringComparison.OrdinalIgnoreCase)
                    ? updated
                    : trackedByKey.TryGetValue(old.OfferKey, out var tracked) && tracked != old.IsTracked
                        ? old with { IsTracked = tracked }
                        : old).ToArray();
                UpdateControllerStoreSnapshot(_storeItems);
                _notice.Text = LocalizationService.FormatKey(nextTracked ? "OfferWishlistAddedStatus" : "OfferWishlistRemovedStatus", item.Offer.Title);
                if (_screen == "Ofertas") RenderControllerStore();
            }
            finally { _storeWishlistUpdating = false; }
        }));
        RegisterStoreDetailAction(actions, wishlist);
        return actions;
    }

    private void AddStoreDetailAction(WrapPanel actions, string tag, string label, Action action, bool primary, bool enabled)
    {
        var button = RawButton(label, action);
        button.Tag = tag;
        StyleGamePageButton(button, primary);
        if (primary) button.MinWidth = 200;
        button.IsEnabled = enabled;
        RegisterStoreDetailAction(actions, button);
    }

    // An action that is only an icon, with no background of its own and a round frame of focus, like the heart of the page of a
    // game. Its name is the tooltip and what a screen reader says.
    private Button CreateStoreDetailIconAction(string tag, string iconName, string label, Action action)
    {
        var button = RawButton(label, action);
        button.SetResourceReference(StyleProperty, "ConsoleHomeFavoriteButton");
        button.SetResourceReference(ForegroundProperty, "TextBrush");
        button.Tag = tag;
        button.Width = button.MinWidth = 58;
        button.Height = button.MinHeight = 58;
        button.Margin = new Thickness(0, 0, 12, 12);
        button.Padding = new Thickness(0);
        var icon = ControllerIcons.Create(iconName, 26);
        icon.StrokeThickness = 1.8;
        if (iconName != "En deseados")
            icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = button });
        button.Content = new Border { Width = 58, Height = 58, CornerRadius = new CornerRadius(29), Background = Brushes.Transparent, Child = icon };
        ToolTipService.SetIsEnabled(button, true);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private void RegisterStoreDetailAction(WrapPanel actions, Button button)
    {
        actions.Children.Add(button);
        _storeDetailActions.Add(button);
        _storeItemButtons.Add(button);
    }

    // ---- the screenshots ----

    // The pictures Steam keeps of the game behind the offer, whichever store the offer is from. What is already on disk shows at
    // once; the rest is asked of Steam when the Media settings allow it, and the pictures appear as they arrive. The band stays out
    // of sight until there is a picture to show.
    private void AddStoreDetailScreenshotsBand(StackPanel page, ControllerStoreItem item, Func<bool> current, CancellationToken token)
    {
        var heading = GameBandHeading("Capturas");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 12, 12, 12) };
        var scroller = CreateGameCarousel(row, 197 + 28, _storeScroller);
        var band = new GameBand("screenshots", heading) { Scroller = scroller };
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(scroller);
        var section = CreateGameBandSection();
        section.Child = content;
        section.Visibility = Visibility.Collapsed;
        page.Children.Add(section);
        _storeDetailBands.Add(band);
        _ = Safe(() => LoadStoreDetailScreenshotsAsync(item, band, row, section, current, token));
    }

    private async Task LoadStoreDetailScreenshotsAsync(ControllerStoreItem item, GameBand band, StackPanel row, FrameworkElement section,
        Func<bool> current, CancellationToken token)
    {
        var cards = new Dictionary<string, Border>(StringComparer.OrdinalIgnoreCase);
        void Render(IReadOnlyList<string> paths)
        {
            if (!current()) return;
            var ordered = new List<Border>();
            foreach (var path in paths)
            {
                if (!cards.TryGetValue(path, out var card))
                {
                    if (ResolveArtwork(path, 600) is not { } source) continue;
                    card = CreateScreenshotCard(source, path, "Steam · " + item.Offer.Title, ordered.Count);
                    cards[path] = card;
                }
                ordered.Add(card);
            }
            var focusedIndex = System.Windows.Input.Keyboard.FocusedElement is Border focused ? ordered.IndexOf(focused) : -1;
            row.Children.Clear();
            band.Items.Clear();
            foreach (var card in ordered)
            {
                row.Children.Add(card);
                band.Items.Add(card);
            }
            section.Visibility = ordered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (focusedIndex >= 0) ordered[focusedIndex].Focus();
        }
        try
        {
            if (await FindStoreOfferSteamAppAsync(item.Offer, token) is not { } app || !uint.TryParse(app, out var appId) || !current()) return;
            Render(_storeScreenshots.GetCached(appId));
            var settings = await _vm.MediaPolicy.LoadAsync(token);
            if (!current() || settings.Images.NetworkMode != MediaNetworkMode.OnSelection || !settings.Images.AllowPersistentDownloads) return;
            var load = _storeScreenshots.LoadAsync(appId, token);
            while (!load.IsCompleted)
            {
                await Task.WhenAny(load, Task.Delay(500, token));
                Render(_storeScreenshots.GetCached(appId));
            }
            Render(await load);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException) { }
    }

    // ---- more offers of the store ----

    // Other offers of the same store, as a row of cards under the screenshots.
    private void AddStoreDetailMoreBand(StackPanel page, ControllerStoreItem item, double width)
    {
        if (_storeSnapshot is null) return;
        var more = ControllerStoreCatalogService.Query(_storeSnapshot,
                new ControllerStoreQuery(ControllerStoreCategory.All, "", item.Offer.Store))
            .Where(other => !string.Equals(other.ProductKey, item.ProductKey, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(other => other.ProductKey, StringComparer.OrdinalIgnoreCase)
            .Take(14).ToArray();
        if (more.Length == 0) return;

        var heading = GameText(LocalizationService.Format("Más de {0}", OfferStoreName(item.Offer.Store)), 23, weight: FontWeights.SemiBold);
        heading.Margin = new Thickness(4, 0, 0, 2);
        var cardWidth = Math.Clamp(width / 6.4, 190, 300);
        var cardHeight = cardWidth / 1.78;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 12, 12, 12) };
        var scroller = CreateGameCarousel(row, cardHeight + 40, _storeScroller);
        var band = new GameBand("more", heading) { Scroller = scroller };
        foreach (var other in more)
        {
            var card = CreateControllerStoreCard(other, cardWidth, inDetail: true);
            card.Height = card.MinHeight = cardHeight;
            card.Margin = new Thickness(0, 0, 16, 0);
            row.Children.Add(card);
            band.Items.Add(card);
        }
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(scroller);
        var section = CreateGameBandSection();
        section.Child = content;
        page.Children.Add(section);
        _storeDetailBands.Add(band);
    }

    // ---- moving through the detail ----

    // Left and Right move along a row; Up and Down move to the neighbouring row, to the card it last had selected, and Up from the
    // actions leaves for the navigation at the top.
    private bool HandleControllerStoreDetailInput(ControllerAction action)
    {
        if (_modal is not null || System.Windows.Input.Keyboard.FocusedElement is not FrameworkElement focused || _storeDetailBands.Count == 0) return false;
        var band = _storeDetailBands.FirstOrDefault(candidate => candidate.Items.Contains(focused));
        if (band is null) return false;
        var items = band.Items.Where(IsUsableGameItem).ToList();
        var index = items.IndexOf(focused);
        if (action is ControllerAction.Left or ControllerAction.Right)
        {
            var next = index + (action == ControllerAction.Right ? 1 : -1);
            if (next >= 0 && next < items.Count) FocusStoreDetailItem(band, items[next]);
            return true;
        }
        var bands = _storeDetailBands.Where(candidate => candidate.Items.Any(IsUsableGameItem)).ToList();
        var target = bands.IndexOf(band) + (action == ControllerAction.Down ? 1 : -1);
        if (target < 0)
        {
            FocusCurrentSection();
            return true;
        }
        if (target >= bands.Count) return true;
        var targetItems = bands[target].Items.Where(IsUsableGameItem).ToList();
        FocusStoreDetailItem(bands[target], targetItems[Math.Clamp(bands[target].SelectedIndex, 0, targetItems.Count - 1)]);
        return true;
    }

    // A thumbnail of the screenshots is not a button, so the keys of the keyboard reach the detail through this.
    private bool IsStoreDetailBandItem(FrameworkElement item) => OfferDetailActive && _storeDetailBands.Any(band => band.Items.Contains(item));

    private void FocusStoreDetailItem(GameBand band, FrameworkElement item)
    {
        band.SelectedIndex = Math.Max(0, band.Items.Where(IsUsableGameItem).ToList().IndexOf(item));
        if (item.Focus()) BringStoreDetailIntoView(item);
    }

    // Whichever way the focus got to an item (controller, keys or pointer), the detail follows it.
    private void OnStoreDetailFocus(FrameworkElement item)
    {
        var band = _storeDetailBands.FirstOrDefault(candidate => candidate.Items.Contains(item));
        if (band is null) { ResetStoreDetailCarouselSelection(); return; }
        if (!ReferenceEquals(_storeDetailFocusedBand, band)) ResetStoreDetailCarouselSelection();
        _storeDetailFocusedBand = band;
        band.SelectedIndex = Math.Max(0, band.Items.Where(IsUsableGameItem).ToList().IndexOf(item));
        if (band.Key == "actions") _storeDetailFocusKey = item.Tag as string;
        if (band.Scroller is not null) SetGameCarouselSelection(band, item);
        BringStoreDetailIntoView(item);
    }

    private void ResetStoreDetailCarouselSelection()
    {
        if (_storeDetailFocusedBand is { Scroller: not null } band) SetGameCarouselSelection(band, null);
        _storeDetailFocusedBand = null;
    }

    // The first screen sits at the top; a row glides up until its heading is at the top, and a card of a long row slides into view
    // along it.
    private void BringStoreDetailIntoView(FrameworkElement item)
    {
        var band = _storeDetailBands.FirstOrDefault(candidate => candidate.Items.Contains(item));
        if (band is null || _storeDetailPage is not { } page || !item.IsDescendantOf(page)) return;
        if (band.Scroller is { } scroller && scroller.Content is FrameworkElement row && item.IsDescendantOf(row))
        {
            var bounds = item.TransformToAncestor(row).TransformBounds(new Rect(item.RenderSize));
            const double margin = 14;
            var target = scroller.HorizontalOffset;
            if (bounds.Left - margin < target) target = bounds.Left - margin;
            else if (bounds.Right + margin > target + scroller.ViewportWidth) target = bounds.Right + margin - scroller.ViewportWidth;
            AnimateOfferScroll(scroller, Math.Max(0, target), horizontal: true);
        }
        var top = band.Key == "actions" ? 0 : band.Anchor.TransformToAncestor(page).Transform(new Point()).Y - 16;
        AnimateOfferScroll(_storeScroller, Math.Min(Math.Max(0, top), ContentEndScrollLimit(_storeScroller, page)), horizontal: false);
    }

    // ---- the actions ----

    // The offer in the application of its store; when that cannot be opened, as before: the store inside Console, or the system browser.
    private void OpenControllerOfferInStoreApp(ControllerStoreItem item, string address)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _notice.Text = LocalizationService.Format("No se pudo abrir la aplicación de {0}. La oferta se abre en el navegador.", OfferStoreName(item.Offer.Store));
            OpenControllerOfferUrl(item);
        }
    }

    // The offer in the browser of Console, in a tab of its own.
    private void OpenControllerOfferInBrowser(ControllerStoreItem item)
    {
        if (TrustedControllerOfferAddress(item) is { } address) OpenControllerBrowserAddress(address);
    }

    // The offer in the browser of the system.
    private void OpenControllerOfferExternally(ControllerStoreItem item)
    {
        if (TrustedControllerOfferAddress(item) is not { } address) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { Fail(error); }
    }

    private Uri? TrustedControllerOfferAddress(ControllerStoreItem item)
    {
        if (IsControllerOfferActionable(item.Offer) && item.Offer.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && OfferUrlPolicy.IsTrustedOfferUrl(uri)) return uri;
        _notice.Text = LocalizationService.Translate("El enlace de esta oferta no está disponible o no es seguro.");
        return null;
    }

    // ---- the trailer ----

    // A few seconds after the detail opens, the trailer of the game plays as the background in place of its art. The detail is
    // drawn again for reasons of its own (a size change, a follow), so the offer that is already waiting or playing is left alone.
    private void ScheduleStoreOfferTrailer(ControllerStoreItem item)
    {
        if (_steamTrailerPlayback is null || string.Equals(_storeTrailerOfferKey, item.OfferKey, StringComparison.OrdinalIgnoreCase)) return;
        StopStoreOfferTrailer();
        _storeTrailerOfferKey = item.OfferKey;
        _storeTrailerItem = item;
        if (!_storeTrailerTimerWired)
        {
            _storeTrailerTimerWired = true;
            _storeTrailerTimer.Tick += (_, _) =>
            {
                _storeTrailerTimer.Stop();
                if (_storeTrailerItem is { } waiting) _ = PlayStoreOfferTrailerAsync(waiting);
            };
        }
        _storeTrailerTimer.Start();
    }

    private void StopStoreOfferTrailer()
    {
        _storeTrailerTimer.Stop();
        var cancellation = _storeTrailerCancellation;
        _storeTrailerCancellation = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        _storeTrailerOfferKey = null;
        _storeTrailerItem = null;
        _storeTrailerSurface = null;
        _steamTrailerPlayback?.StopTrailerStream(previewOnly: true);
    }

    private async Task PlayStoreOfferTrailerAsync(ControllerStoreItem item)
    {
        var playback = _steamTrailerPlayback;
        if (playback is null) return;
        var cancellation = _storeTrailerCancellation = CancellationTokenSource.CreateLinkedTokenSource(_storeLifetime.Token);
        bool Current() => !_closed && !cancellation.IsCancellationRequested && OfferDetailActive
            && string.Equals(_storeSelectedItem?.OfferKey, item.OfferKey, StringComparison.OrdinalIgnoreCase);
        try
        {
            var settings = await _vm.MediaPolicy.LoadAsync(cancellation.Token);
            if (!Current() || settings.Trailers.NetworkMode != MediaNetworkMode.OnSelection || !settings.Trailers.AllowStreaming) return;
            if (await FindStoreOfferSteamAppAsync(item.Offer, cancellation.Token) is not { } app || !uint.TryParse(app, out var appId) || !Current()) return;
            await playback.PlayAppPreviewAsync(appId, item.Offer.Title, this, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("ControllerWindow.StoreDetail", "ControllerWindow.StoreDetail suppressed exception", diagnosticError); }
        finally
        {
            if (ReferenceEquals(_storeTrailerCancellation, cancellation)) _storeTrailerCancellation = null;
            cancellation.Dispose();
        }
    }

    // The surface of the player goes between the art and the shading, so it has the same dark on the left and at the foot, and it
    // fades into the dark at its foot with the same mask as the art. It fades in once it has its first picture.
    private void AttachStoreTrailerSurface(UIElement surface)
    {
        _storeTrailerSurface = surface;
        surface.Opacity = MotionEnabled ? 0 : 1;
        surface.OpacityMask = _storeBackdropMask;
        _storeBackgroundSurface.Children.Insert(Math.Min(2, _storeBackgroundSurface.Children.Count), surface);
    }

    private void NoteStoreTrailerVisible(bool visible)
    {
        if (!visible || _storeTrailerSurface is not { } surface || !MotionEnabled) return;
        surface.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(StoreTrailerFadeMilliseconds))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.HoldEnd });
    }
}
