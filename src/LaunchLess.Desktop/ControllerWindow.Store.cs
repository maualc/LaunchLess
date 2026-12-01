using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Presentation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private readonly Grid _storeRoot = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 12) };
    private readonly StackPanel _storeMenu = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer _storeMenuScroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Center, Focusable = false, IsTabStop = false };
    private readonly Grid _storeToolbar = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _storeToolbarActions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _storeContent = new() { Margin = new Thickness(3, 8, 4, 8) };
    private readonly ScrollViewer _storeScroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false };
    private readonly Grid _storeLayout = new();
    private readonly Grid _storeBackgroundSurface = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed, ClipToBounds = true };
    private StoreCarouselContext? _storeListingCarousel;
    private IReadOnlyList<ControllerStoreItem> _storeListingItems = [];
    private ControllerStoreQuery? _storeListingQuery;
    private int _storeListingLoaded;
    private readonly StackPanel _storePreviewInfo = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(26, 22, 0, 18), MaxWidth = 820 };
    private readonly OfferArtworkImage _storeBackdropA = new() { Stretch = Stretch.Uniform, ExpectedOrientation = OfferArtworkOrientation.Landscape, MinimumSourcePixelWidth = 960, MinimumSourcePixelHeight = 300, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false };
    private readonly OfferArtworkImage _storeBackdropB = new() { Stretch = Stretch.Uniform, ExpectedOrientation = OfferArtworkOrientation.Landscape, MinimumSourcePixelWidth = 960, MinimumSourcePixelHeight = 300, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false };
    private readonly List<Button> _storeToolbarButtons = [];
    private readonly List<Button> _storeStoreTabButtons = [];
    private readonly List<Button> _storeItemButtons = [];
    private readonly HashSet<Button> _storeCarouselCards = [];
    private readonly Dictionary<Button, StoreCarouselContext> _storeCarouselContexts = [];
    private readonly Dictionary<Button, string> _storeItemFocusKeys = [];
    private readonly List<StoreCarouselContext> _storeCarouselRows = [];
    private StoreCarouselContext? _storeFocusedCarousel;
    // The home shows its first shelves and keeps the rest here until the focus gets close to them (see StoreShelvesAhead).
    private readonly List<StoreShelfPlan> _storePendingShelves = [];
    private const int StoreShelvesAhead = 4;
    // the cards a shelf lays out when it appears; the next batch comes when the focus reaches the middle of the last one
    private const int StoreShelfCardsPerBatch = 8;
    private sealed record StoreShelfPlan(string Title, IReadOnlyList<ControllerStoreItem> Items, ControllerStoreCategory Category, string? StoreFilter);
    private readonly Dictionary<OfferArtworkImage, EventHandler> _storeImageLoadedHandlers = [];
    private readonly Dictionary<OfferArtworkImage, EventHandler> _storeImageExhaustedHandlers = [];
    private readonly DispatcherTimer _storeExpiry = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _storePreviewDelay = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private readonly CancellationTokenSource _storeLifetime = new();
    private const string FeaturedRotationPreferenceKey = "controller.offersFeaturedRotation.v1";
    private static readonly JsonSerializerOptions StoreJsonOptions = new(JsonSerializerDefaults.Web);
    private ControllerStoreCatalogService _storeCatalog = null!;
    private OfferPopularityCatalog _storePopularity = null!;
    private SteamOfferArtworkSearch _storeArtworkSearch = null!;
    private ControllerStoreSnapshot? _storeSnapshot;
    private ControllerStoreItem[] _storeItems = [];
    private ControllerStoreItem? _storeSelectedItem;
    private ControllerStoreQuery _storeQuery = new();
    private ControllerStoreFeaturedRotationState? _storeFeaturedRotationState;
    private bool _storeFeaturedRotationStateLoaded;
    private string _storeReturnFocusKey = "store:store:all";
    private string? _storeReturnShelfKey;
    private ControllerStoreItem? _storePreviewItem;
    private bool _storeShowFullListing;
    private double? _storePendingScrollOffset;
    private ControllerStoreQuery? _storeSearchReturnQuery;
    private string? _storeSearchReturnFocusKey, _storeSearchReturnShelfKey;
    private double _storeSearchReturnOffset;
    private bool _storeSearchReturnShowFullListing;
    private bool _storeBackdropFront;
    private long _storeGeneration, _storePreviewGeneration, _storeFocusRestoreGeneration;
    private bool _storeLoading, _storeRefreshing;
    private DateTime _storeLastSampleUtc;
    private sealed class StoreCarouselContext(string rowKey, ScrollViewer scroller, FrameworkElement heading)
    {
        public string RowKey { get; } = rowKey;
        public ScrollViewer Scroller { get; } = scroller;
        public FrameworkElement Heading { get; } = heading;
        public List<Button> Cards { get; } = [];
        public Action? LoadMore { get; set; }
        public int SelectedIndex { get; set; }
    }

    private bool IsControllerStoreListing => _storeRoute == ControllerStoreRoute.Browse
        && (_storeShowFullListing || _storeQuery.Category != ControllerStoreCategory.Featured || !string.IsNullOrWhiteSpace(_storeQuery.Search));

    private void ControllerStoreSampled(ControllerSample sample)
    {
        var now = DateTime.UtcNow;
        if (_closed || !IsVisible || !IsActive || _screen != "Ofertas" || _modal is not null)
        {
            _storeLastSampleUtc = default;
            return;
        }
        var elapsed = _storeLastSampleUtc == default ? 1d / 60
            : Math.Clamp((now - _storeLastSampleUtc).TotalSeconds, .001, .08);
        _storeLastSampleUtc = now;
        // on the detail of an offer the right stick moves the description (and the page glides as the focus moves); R2 still scrolls
        var scroll = sample.RightTrigger > 16000 ? 1d : OfferDetailRouteSelected ? 0d : BrowserAxis(sample.RightY);
        if (scroll != 0)
        {
            if (IsControllerStoreListing && _storeListingCarousel is { } listing)
                listing.Scroller.ScrollToHorizontalOffset(listing.Scroller.HorizontalOffset + scroll * 1100 * elapsed);
            else _storeScroller.ScrollToVerticalOffset(_storeScroller.VerticalOffset + scroll * 1100 * elapsed);
        }
    }

    private void InitializeControllerStoreSurface()
    {
        _storePopularity = OfferPopularityCatalog.LoadBuiltIn();
        _storeCatalog = new ControllerStoreCatalogService(new OfferEditorialSelector(_storePopularity));
        var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
        _storeArtworkSearch = new SteamOfferArtworkSearch(dataRoot, NewOffersMediaClient());
        _storeScreenshots = new SteamOfferScreenshots(dataRoot, NewOffersMediaClient());
        _storeLogos = new SteamOfferLogos(dataRoot, NewOffersMediaClient());
        _storeScroller.Content = _storeContent;
        _storeContent.AddHandler(System.Windows.Input.Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is not Button next
                || !_storeCarouselContexts.TryGetValue(next, out var nextContext)
                || !ReferenceEquals(nextContext, _storeFocusedCarousel))
                ResetControllerStoreCarouselSelection();
        }), true);
        // with the mouse or the wheel nothing takes the focus down the page: the shelves follow the scroll instead
        _storeScroller.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange > 0 && _storePendingShelves.Count > 0
                && _storeScroller.ExtentHeight - _storeScroller.VerticalOffset - _storeScroller.ViewportHeight < _storeScroller.ViewportHeight)
                AddPendingControllerStoreShelves(_storeCarouselRows.Count + 1);
        };
        _storeBackdropMask = new LinearGradientBrush(new GradientStopCollection
        {
            new(Colors.White, 0), new(Colors.White, .55), new(Colors.Transparent, 1)
        }, new Point(0, 0), new Point(0, 1));
        _storeBackdropMask.Freeze();
        foreach (var backdrop in new[] { _storeBackdropA, _storeBackdropB })
        {
            backdrop.SourceConverter = _images;
            backdrop.DecodePixelWidth = 1600;
            backdrop.AllowUpscaling = true;
            backdrop.OpacityMask = _storeBackdropMask;
        }
        _storeMenuScroller.Content = FocusOutlineViewport(_storeMenu);
        _storeMenu.SizeChanged += (_, _) => UpdateControllerStoreTabAlignment();
        _storeMenuScroller.SizeChanged += (_, _) => UpdateControllerStoreTabAlignment();
        _storeMenuScroller.ScrollChanged += (_, _) => UpdateControllerStoreTabAlignment();
        _storeBackgroundSurface.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        _root.Children.Insert(_root.Children.IndexOf(_shell), _storeBackgroundSurface);
        _storeBackgroundSurface.Children.Add(_storeBackdropB);
        _storeBackgroundSurface.Children.Add(_storeBackdropA);
        _storeBackgroundSurface.Children.Add(new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0), EndPoint = new Point(1, 0),
                GradientStops = new GradientStopCollection
                {
                    new(Colors.Black, 0), new(Color.FromArgb(0xD9, 0, 0, 0), .38),
                    new(Color.FromArgb(0x70, 0, 0, 0), .68), new(Color.FromArgb(0x16, 0, 0, 0), 1)
                }
            }
        });
        _storeBackgroundSurface.Children.Add(new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(0x98, 0, 0, 0), 0), new(Color.FromArgb(0x20, 0, 0, 0), .14), new(Color.FromArgb(0x22, 0, 0, 0), .36),
                    new(Color.FromArgb(0xC8, 0, 0, 0), .72), new(Color.FromArgb(0xD0, 0, 0, 0), 1)
                }
            }
        });
        _storeLayout.Background = Brushes.Transparent;
        _storeRoot.Children.Add(_storeLayout);
        _storePreviewDelay.Tick += (_, _) =>
        {
            _storePreviewDelay.Stop();
            ShowControllerStoreBackdrop(_storePreviewGeneration);
        };
        _storeExpiry.Tick += (_, _) =>
        {
            if (_closed || _screen != "Ofertas" || _storeSnapshot is null) return;
            UpdateControllerStoreSnapshot(_storeItems);
            RenderControllerStore();
        };
        _storeRoot.SizeChanged += (_, _) =>
        {
            ArrangeControllerStoreSurface();
            if (_screen == "Ofertas" && _storeSnapshot is not null) RenderControllerStore();
        };
        _vm.ControllerOfferCatalogChanged += ControllerOfferCatalogChanged;
        ArrangeControllerStoreSurface();
        _contentHost.Children.Add(_storeRoot);
    }

    private void ArrangeControllerStoreSurface()
    {
        if (_storeRoot.ActualWidth <= 1) return;
        _storeLayout.Children.Clear(); _storeLayout.RowDefinitions.Clear(); _storeLayout.ColumnDefinitions.Clear();
        _storeLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _storeLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(60) });
        var shortViewport = _storeRoot.ActualHeight < 650;
        var previewHeight = shortViewport ? Math.Clamp(_storeRoot.ActualHeight * .22, 114, 150)
            : Math.Clamp(_storeRoot.ActualHeight * .36, 150, 430);
        _storeLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(previewHeight) });
        _storeLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 155 });
        _storePreviewInfo.ClipToBounds = true;
        _storePreviewInfo.Margin = new Thickness(26, shortViewport ? 6 : 22, 0, shortViewport ? 4 : 18);
        _storePreviewInfo.MaxHeight = previewHeight - (shortViewport ? 10 : 40);
        _storePreviewInfo.MaxWidth = Math.Min(820, _storeRoot.ActualWidth * .5);
        Grid.SetRow(_storeToolbar, 0); _storeLayout.Children.Add(_storeToolbar);
        Grid.SetRow(_storePreviewInfo, 1); _storeLayout.Children.Add(_storePreviewInfo);
        Grid.SetRow(_storeScroller, 2); _storeLayout.Children.Add(_storeScroller);
        foreach (var backdrop in new[] { _storeBackdropA, _storeBackdropB })
        {
            backdrop.Width = Math.Max(420, _root.ActualWidth);
            // Size to the source aspect ratio instead of cropping a panoramic hero
            // to a full-screen rectangle. Keep all of its horizontal composition.
            backdrop.Height = double.NaN;
            backdrop.MaxHeight = Math.Max(210, _root.ActualHeight);
        }
    }

    private void UpdateControllerStoreTabAlignment()
    {
        var viewport = _storeMenuScroller.ViewportWidth;
        if (viewport <= 0) return;
        var needed = _storeMenu.DesiredSize.Width + 2 * FocusOutlineClearance;
        var alignment = needed <= viewport ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        if (_storeMenu.HorizontalAlignment != alignment) _storeMenu.HorizontalAlignment = alignment;
    }

    private void StartControllerStoreExpiryTimer() => _storeExpiry.Start();
    private void StopControllerStoreExpiryTimer()
    {
        StopStoreOfferTrailer();
        _storeExpiry.Stop();
        _storePreviewDelay.Stop();
        ++_storePreviewGeneration;
        DetachStoreBackdropHandlers(_storeBackdropA);
        DetachStoreBackdropHandlers(_storeBackdropB);
        _storeLifetime.Cancel();
        _storeArtworkSearch?.Dispose();
        _storeScreenshots?.Dispose();
        _storeLogos?.Dispose();
        _steamAvatarCatalog?.Dispose();
        _steamAvatarCatalog = null;
        _xboxGamerpicCatalog?.Dispose();
        _xboxGamerpicCatalog = null;
        _steamGameNews?.Dispose();
        _steamGameNews = null;
    }

    private void ControllerOfferCatalogChanged(long revision)
    {
        Interlocked.Increment(ref _storeCatalogChanges);
        if (_closed) return;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_closed && _screen == "Ofertas") _ = Safe(LoadControllerStoreAsync);
        }));
    }

    private async Task LoadControllerStoreAsync()
    {
        if (_closed || _storeLoading) return;
        _storeLoading = true;
        var generation = ++_storeGeneration;
        var catalogRevision = Interlocked.Read(ref _storeCatalogChanges);
        try
        {
            var input = await BuildControllerStoreItemsAsync(_storeLifetime.Token);
            if (_closed || generation != _storeGeneration || _screen != "Ofertas"
                || catalogRevision != Interlocked.Read(ref _storeCatalogChanges)) return;
            _storeItems = input;
            UpdateControllerStoreSnapshot(input);
            RenderControllerStore();
            _storePendingOfferKey = null;
        }
        catch (OperationCanceledException) when (_storeLifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed && _screen == "Ofertas") RenderControllerStoreError(error.Message); }
        finally
        {
            _storeLoading = false;
            if (!_closed && _screen == "Ofertas" && catalogRevision != Interlocked.Read(ref _storeCatalogChanges))
                _ = Safe(LoadControllerStoreAsync);
        }
    }

    private void UpdateControllerStoreSnapshot(IEnumerable<ControllerStoreItem> items)
    {
        _storeSnapshot = _storeCatalog.Create(items, _vm.ControllerOfferSourceFetchedAtUtc,
            _vm.ControllerOfferFeedIsPartial, _vm.ControllerOfferFeedIsStale,
            _vm.ControllerOfferFeedStatus, DateTimeOffset.UtcNow);
    }

    private async Task LoadControllerStoreFeaturedRotationAsync()
    {
        if (_storeFeaturedRotationStateLoaded) return;
        var value = await _store.GetPreferenceAsync(FeaturedRotationPreferenceKey, _storeLifetime.Token);
        if (!string.IsNullOrWhiteSpace(value))
        {
            try { _storeFeaturedRotationState = JsonSerializer.Deserialize<ControllerStoreFeaturedRotationState>(value, StoreJsonOptions); }
            catch (JsonException) { _storeFeaturedRotationState = null; }
        }
        _storeFeaturedRotationStateLoaded = true;
    }

    private void UpdateControllerStoreFeaturedRotation(ControllerStoreFeaturedRotationState? state)
    {
        if (!_storeFeaturedRotationStateLoaded || state is null || state == _storeFeaturedRotationState) return;
        _storeFeaturedRotationState = state;
        _ = PersistControllerStoreFeaturedRotationAsync(state);
    }

    private async Task PersistControllerStoreFeaturedRotationAsync(ControllerStoreFeaturedRotationState state)
    {
        try
        {
            await _store.SetPreferenceAsync(FeaturedRotationPreferenceKey,
                JsonSerializer.Serialize(state, StoreJsonOptions), _storeLifetime.Token);
        }
        catch (OperationCanceledException) when (_storeLifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) Fail(error); }
    }

    private void RenderControllerStore()
    {
        if (_storeSnapshot is not null && _storePendingOfferKey is { } pendingKey && _storeSnapshot.Find(pendingKey) is { } pendingItem)
        {
            _storePendingOfferKey = null;
            _storeSelectedItem = pendingItem;
            _storeDetailFocusKey = null;
            _storeRoute = ControllerStoreRoute.Detail;
            _storeScroller.ScrollToTop();
        }
        CancelOfferScroll(_storeScroller);
        _storeBackgroundSurface.Visibility = Visibility.Visible;
        if (_storeLayout.RowDefinitions.Count == 3)
        {
            var height = _storeRoot.ActualHeight;
            var shortViewport = height < 650;
            var previewHeight = IsControllerStoreListing
                ? Math.Max(114, height * (shortViewport ? .35 : .50))
                : shortViewport ? Math.Clamp(height * .22, 114, 150) : Math.Clamp(height * .36, 150, 430);
            _storeLayout.RowDefinitions[1].Height = new GridLength(previewHeight);
            _storePreviewInfo.MaxHeight = previewHeight - (shortViewport ? 10 : 40);
        }
        ApplyControllerStoreDetailLayout(OfferWishlistActive || (_storeSnapshot is not null && OfferDetailRouteSelected));
        var restoreFocusKey = _storeReturnFocusKey;
        var restoreShelfKey = _storeReturnShelfKey;
        _bodyScroll.Visibility = Visibility.Collapsed; _storeRoot.Visibility = Visibility.Visible;
        _background.Source = null; _background.Opacity = .12; _scrim.Opacity = 0;
        UpdateAmbientBackground();
        _storeMenu.Children.Clear(); _storeToolbar.Children.Clear(); _storeToolbarActions.Children.Clear(); _storeContent.Children.Clear();
        _storeToolbarButtons.Clear(); _storeStoreTabButtons.Clear(); _storeItemButtons.Clear();
        _storeCarouselCards.Clear(); _storeCarouselContexts.Clear(); _storeItemFocusKeys.Clear(); _storeCarouselRows.Clear(); _storePendingShelves.Clear(); _storeListingCarousel = null; _storeFocusedCarousel = null;
        _storeToolbar.ColumnDefinitions.Clear();
        _storeToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        _storeToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _storeToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_storeMenuScroller, 1);
        Grid.SetColumn(_storeToolbarActions, 2);
        _storeToolbar.Children.Add(_storeMenuScroller);
        _storeToolbar.Children.Add(_storeToolbarActions);
        AddStoreWishlistTool();
        AddStoreTool("Buscar", SearchControllerStore);
        AddStoreTool("Filtros", ShowControllerStoreFilters);
        AddControllerOfferCurrencyTool();
        AddStoreTool(_storeRefreshing ? "Actualizando…" : "Actualizar", () => _ = Safe(RefreshControllerStoreAsync));
        if (_storeRoute == ControllerStoreRoute.Wishlist)
        {
            RenderControllerStoreWishlist();
            RestoreControllerStoreFocus();
            return;
        }
        var snapshot = _storeSnapshot;
        if (_vm.IsChangingOfferCurrency && (snapshot is null || _storeItems.Length == 0))
        {
            var message = LocalizationService.FormatKey("OfferCurrencyLoading", _vm.SelectedOfferMarket.Label);
            _storeContent.Children.Add(RawText(message, 24));
            _storePreviewInfo.Children.Clear();
            FocusStore(OfferCurrencyButtonTag);
            return;
        }
        if (_storeLoading && snapshot is null)
        {
            _storeContent.Children.Add(Text("Cargando ofertas guardadas…", 24));
            _storePreviewInfo.Children.Clear(); _storePreviewInfo.Children.Add(Text("Cargando ofertas guardadas…", 20));
            FocusStore("store:store:all"); return;
        }
        if (snapshot is null)
        {
            _storeContent.Children.Add(Text("No se ha podido leer el catálogo de ofertas.", 24));
            _storeContent.Children.Add(StoreButton("Reintentar", () => _ = Safe(LoadControllerStoreAsync)));
            _storePreviewInfo.Children.Clear(); _storePreviewInfo.Children.Add(Text("No hay ofertas disponibles.", 20)); return;
        }
        var previewCandidates = ControllerStoreCatalogService.Query(snapshot,
            _storeQuery with { Category = IsControllerStoreListing ? _storeQuery.Category : ControllerStoreCategory.All });
        _storePreviewItem = (_storePreviewItem is null ? null : previewCandidates.FirstOrDefault(item =>
                item.OfferKey.Equals(_storePreviewItem.OfferKey, StringComparison.OrdinalIgnoreCase)))
            ?? previewCandidates.FirstOrDefault();
        // the notice about the catalog belongs to the lists; the detail of an offer starts with the offer
        if ((snapshot.IsPartial || snapshot.IsStale) && !OfferDetailRouteSelected)
            _storeContent.Children.Add(Text(snapshot.IsPartial ? "Catálogo incompleto · algunas tiendas aún no han terminado de actualizar." : "Mostrando ofertas guardadas · comprueba el precio en la tienda.", 17));
        // Feed counts remain available on desktop; console keeps the catalogue unobstructed.
        if (_storeRoute == ControllerStoreRoute.Detail && _storeSelectedItem is not null)
        {
            _storeSelectedItem = snapshot.Find(_storeSelectedItem.OfferKey) ?? _storeSelectedItem;
            _storePreviewItem = _storeSelectedItem;
            AddControllerStoreStoreTabs(snapshot);
            UpdateControllerStorePreview(_storePreviewItem);
            RenderControllerStoreDetail(_storeSelectedItem); RestoreControllerStoreFocus(); return;
        }
        AddControllerStoreStoreTabs(snapshot);
        if (!IsControllerStoreListing)
        {
            RenderControllerStoreHome(snapshot);
            SyncControllerStoreHomePreview(restoreFocusKey);
        }
        else RenderControllerStoreListing(snapshot);
        UpdateControllerStorePreview(_storePreviewItem);
        _storeReturnFocusKey = restoreFocusKey;
        _storeReturnShelfKey = restoreShelfKey;
        RestoreControllerStoreFocus();
    }

    private void SyncControllerStoreHomePreview(string focusKey)
    {
        var focusedCard = _storeItemFocusKeys.FirstOrDefault(entry =>
            string.Equals(entry.Value, focusKey, StringComparison.OrdinalIgnoreCase)).Key;
        if (focusedCard is not null)
        {
            var focusedOfferKey = focusedCard.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(focusedOfferKey))
                _storePreviewItem = _storeSnapshot?.Find(focusedOfferKey);
            return;
        }

        // The default focus is the store selector. The preview should still match
        // the first game presented in the editorial shelves, not catalogue order.
        if (!focusKey.StartsWith("store:store:", StringComparison.OrdinalIgnoreCase)) return;
        var firstCard = _storeCarouselRows.FirstOrDefault()?.Cards.FirstOrDefault();
        var firstOfferKey = firstCard?.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(firstOfferKey)) return;
        _storePreviewItem = _storeSnapshot?.Find(firstOfferKey);
    }

    private void AddControllerStoreStoreTabs(ControllerStoreSnapshot snapshot)
    {
        AddTab(LocalizationService.Translate("Todas las tiendas"), null);
        foreach (var store in snapshot.All.Select(item => item.Offer.StoreSection)
            .Where(store => store.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(StoreShelfOrder)
            .ThenBy(store => store, StringComparer.CurrentCultureIgnoreCase))
            AddTab(store, store);

        void AddTab(string label, string? store)
        {
            var button = StoreButton(label, () => SetControllerStoreFilter(store));
            SetClickSound(button, Services.Media.UiSound.Section);
            button.Tag = store is null ? "store:store:all" : "store:store:" + store;
            button.Margin = new Thickness(2, 2, 6, 2);
            button.MinWidth = Math.Max(104, 104 * LibraryTextScale);
            var selected = store is null
                ? string.IsNullOrWhiteSpace(_storeQuery.Store)
                : string.Equals(store, _storeQuery.Store, StringComparison.OrdinalIgnoreCase);
            if (UsesModernConsolePresentation)
            {
                LaunchLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(button, true);
                button.Background = Brushes.Transparent;
                button.BorderThickness = new Thickness(0);
                button.BorderBrush = Brushes.Transparent;
                button.SetResourceReference(ForegroundProperty, selected ? "AccentBrush" : "TextBrush");
            }
            else button.SetResourceReference(StyleProperty, selected ? "PrimaryButton" : "NavigationButton");
            _storeStoreTabButtons.Add(button);
            _storeMenu.Children.Add(button);
        }
    }

    private void RenderControllerStoreHome(ControllerStoreSnapshot snapshot)
    {
        var allOffers = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.All });
        var comingSoon = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.ComingSoon });
        if (allOffers.Count == 0 && comingSoon.Count == 0)
        {
            _storePreviewItem = null;
            _storeContent.Children.Add(Text("No hay ofertas que coincidan con estos filtros.", 22));
            _storeContent.Children.Add(StoreButton("Limpiar filtros", ClearControllerStoreFilters));
            return;
        }
        AddControllerStoreFilterSummary();
        var featured = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Featured });
        var giveaways = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Giveaways });
        void Plan(string title, IReadOnlyList<ControllerStoreItem> items, ControllerStoreCategory category, string? store = null) =>
            _storePendingShelves.Add(new StoreShelfPlan(title, items, category, store));
        Plan("Gratis por tiempo limitado", giveaways, ControllerStoreCategory.Giveaways);
        Plan("Próximamente", comingSoon, ControllerStoreCategory.ComingSoon);
        Plan("Grandes juegos en oferta",
            ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Popular }).ToArray(), ControllerStoreCategory.Popular);
        Plan("Descuentos destacados",
            ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Discounts }).ToArray(), ControllerStoreCategory.Discounts);
        var otherFeatured = featured.ToArray();
        if (otherFeatured.Length > 0) Plan("Más ofertas destacadas", otherFeatured, ControllerStoreCategory.Featured);

        var storeShelves = allOffers
            .GroupBy(item => item.Offer.StoreSection, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Store = group.Key,
                Items = group.DistinctBy(item => item.ProductKey, StringComparer.OrdinalIgnoreCase).ToArray()
            })
            .Where(group => group.Items.Length > 0)
            .OrderBy(group => group.Store == GameOffer.GamePassStoreSection)
            .ThenBy(group => StoreShelfOrder(group.Store))
            .ThenBy(group => group.Store, StringComparer.CurrentCultureIgnoreCase);
        foreach (var shelf in storeShelves)
            Plan(shelf.Store, shelf.Items, ControllerStoreCategory.All, shelf.Store);
        // the catch-all shelf closes the page, after the ones per store
        if (featured.Count == 0 && _storeQuery.Store != GameOffer.GamePassStoreSection)
            Plan("Todas las ofertas", allOffers, ControllerStoreCategory.All);
        // Only the first shelves are laid out (each card loads its art): the next one comes when the focus reaches the second.
        AddPendingControllerStoreShelves(StoreShelvesAhead);
    }

    // Lays out pending shelves until the page has `rows` of them with cards (a shelf without offers does not count).
    private void AddPendingControllerStoreShelves(int rows)
    {
        while (_storeCarouselRows.Count < rows && _storePendingShelves.Count > 0)
        {
            var plan = _storePendingShelves[0];
            _storePendingShelves.RemoveAt(0);
            AddControllerStoreShelf(plan.Title, plan.Items, plan.Category, plan.StoreFilter);
        }
    }

    private void AddControllerStoreShelf(string title, IReadOnlyList<ControllerStoreItem> items, ControllerStoreCategory category, string? storeFilter = null)
    {
        if (items.Count == 0) return;
        var header = new DockPanel { Margin = new Thickness(0, 13, 0, 3) };
        var rowKey = $"{category}:{storeFilter ?? "all"}:{title}";
        _storeContent.Children.Add(header);
        var rowTitle = Text(title, 23);
        rowTitle.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(rowTitle);
        var availableWidth = Math.Max(360, _storeRoot.ActualWidth - 36);
        var scrollerHeight = _storeScroller.ActualHeight > 1
            ? _storeScroller.ActualHeight
            : _storeRoot.ActualHeight > 1
                ? _storeRoot.ActualHeight - 60 - (_storeRoot.ActualHeight < 650
                    ? Math.Clamp(_storeRoot.ActualHeight * .22, 114, 150)
                    : Math.Clamp(_storeRoot.ActualHeight * .36, 150, 430))
                : 500;
        var compactOffersViewport = scrollerHeight < 350;
        var cardsAcross = compactOffersViewport ? 6.0 : 4.35;
        var minimumCardWidth = (compactOffersViewport ? 180 : 220) * LibraryTextScale;
        var cardWidth = Math.Clamp(Math.Min(390 * LibraryTextScale, availableWidth / cardsAcross), minimumCardWidth, 430 * LibraryTextScale);
        var cardHeight = cardWidth / 1.78;
        var cards = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var scroller = new ScrollViewer
        {
            Height = cardHeight + 36 * LibraryTextScale,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false,
            Focusable = false,
            IsTabStop = false,
            PanningMode = PanningMode.HorizontalOnly,
            Content = cards
        };
        cards.Margin = new Thickness(4, 10, 12, 10);
        scroller.PreviewMouseWheel += (_, e) =>
        {
            var maxOffset = Math.Max(0, cards.ActualWidth - scroller.ViewportWidth);
            if (maxOffset <= 0) return;
            var currentOffset = scroller.HorizontalOffset;
            var offset = Math.Clamp(currentOffset - e.Delta * 2.5, 0, maxOffset);
            if (Math.Abs(offset - currentOffset) < .1) return;
            scroller.ScrollToHorizontalOffset(offset);
            e.Handled = true;
        };
        _storeContent.Children.Add(scroller);

        var context = new StoreCarouselContext(rowKey, scroller, header);
        _storeCarouselRows.Add(context);
        if (_storePreviewItem is null) _storePreviewItem = items[0];
        void AppendCards()
        {
            foreach (var item in items.Skip(context.Cards.Count).Take(StoreShelfCardsPerBatch))
            {
                var card = CreateControllerStoreCard(item, cardWidth);
                card.Height = cardHeight;
                card.MinHeight = cardHeight;
                card.Margin = new Thickness(7, 8, 7, 8);
                cards.Children.Add(card);
                context.Cards.Add(card);
                _storeCarouselCards.Add(card);
                _storeCarouselContexts[card] = context;
                _storeItemFocusKeys[card] = StoreItemFocusKey(rowKey, item.OfferKey);
                card.GotKeyboardFocus += (_, _) => FocusControllerStoreCarouselCard(context, card);
            }
        }
        context.LoadMore = AppendCards;
        scroller.ScrollChanged += (_, e) =>
        {
            // scrolled (not just laid out) as far as the middle of the cards loaded
            if (e.HorizontalChange > 0 && scroller.HorizontalOffset / (cardWidth + 14) >= context.Cards.Count - StoreShelfCardsPerBatch / 2 - 1)
                AppendCards();
        };
        AppendCards();
    }

    private void RenderControllerStoreListing(ControllerStoreSnapshot snapshot)
    {
        _storeListingItems = ControllerStoreCatalogService.Query(snapshot, _storeQuery);
        var sameQuery = _storeListingQuery == _storeQuery;
        _storeListingLoaded = sameQuery ? _storeListingLoaded : 0;
        _storeListingQuery = _storeQuery;
        _storeContent.Children.Add(string.IsNullOrWhiteSpace(_storeQuery.Search)
            ? Text(CategoryLabel(_storeQuery.Category), 27)
            : RawText(LocalizationService.Format("Resultados para «{0}»", _storeQuery.Search), 23));
        AddControllerStoreFilterSummary();
        if (_storeListingItems.Count == 0)
        {
            _storePreviewItem = null;
            _storeContent.Children.Add(Text(_storeQuery.Category == ControllerStoreCategory.Tracked
                ? LocalizationService.TranslateKey("OfferWishlistEmpty") : "No hay ofertas que coincidan con estos filtros.", 22));
            _storeContent.Children.Add(StoreButton("Limpiar filtros", ClearControllerStoreFilters));
            _storeListingCarousel = null;
            return;
        }
        var width = Math.Clamp((_storeRoot.ActualWidth - 36) / 4.35, 180, 430 * LibraryTextScale);
        var cards = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 10, 12, 10) };
        var scroller = new ScrollViewer
        {
            Content = cards, Height = width / 1.78 + 36 * LibraryTextScale,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Focusable = false, IsTabStop = false, PanningMode = PanningMode.HorizontalOnly
        };
        var context = new StoreCarouselContext("listing", scroller, scroller);
        context.LoadMore = () => AppendControllerStoreListing(context, cards, width, 10);
        _storeListingCarousel = context;
        _storeCarouselRows.Add(context);
        _storeContent.Children.Add(scroller);
        var restoreIndex = _storeListingItems.ToList().FindIndex(item => _storeReturnFocusKey == item.OfferKey
            || _storeReturnFocusKey == StoreItemFocusKey("listing", item.OfferKey));
        var initialCount = Math.Min(_storeListingItems.Count, Math.Max(10, Math.Max(_storeListingLoaded, ((restoreIndex + 5) / 10 + 1) * 10)));
        _storeListingLoaded = 0;
        AppendControllerStoreListing(context, cards, width, initialCount);
        scroller.ScrollChanged += (_, e) =>
        {
            if (e.HorizontalChange > 0 && scroller.HorizontalOffset / (width + 14)
                + scroller.ViewportWidth / (width + 14) / 2 >= context.Cards.Count - 5)
                AppendControllerStoreListing(context, cards, width, 10);
        };
        scroller.PreviewMouseWheel += (_, e) =>
        {
            var offset = Math.Clamp(scroller.HorizontalOffset - e.Delta * 2.5, 0, scroller.ScrollableWidth);
            if (Math.Abs(offset - scroller.HorizontalOffset) < .1) return;
            scroller.ScrollToHorizontalOffset(offset); e.Handled = true;
        };
    }

    private void AppendControllerStoreListing(StoreCarouselContext context, StackPanel cards, double width, int count)
    {
        if (!ReferenceEquals(context, _storeListingCarousel) || !context.Scroller.IsDescendantOf(_storeContent)) return;
        var end = Math.Min(_storeListingItems.Count, _storeListingLoaded + count);
        while (_storeListingLoaded < end)
        {
            var item = _storeListingItems[_storeListingLoaded++];
            var card = CreateControllerStoreCard(item, width);
            card.Margin = new Thickness(7, 8, 7, 8);
            cards.Children.Add(card); context.Cards.Add(card);
            _storeCarouselContexts[card] = context; _storeCarouselCards.Add(card);
            _storeItemFocusKeys[card] = StoreItemFocusKey("listing", item.OfferKey);
            card.GotKeyboardFocus += (_, _) =>
            {
                if (context.Cards.IndexOf(card) >= context.Cards.Count - 5)
                    AppendControllerStoreListing(context, cards, width, 10);
                FocusControllerStoreCarouselCard(context, card);
            };
        }
    }

    private void AddControllerStoreFilterSummary()
    {
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(_storeQuery.Store)) filters.Add(LocalizationService.Format("Tienda: {0}", _storeQuery.Store));
        if (_storeQuery.Support != ControllerStoreSupportFilter.Any)
            filters.Add(LocalizationService.Translate(_storeQuery.Support == ControllerStoreSupportFilter.FullOnly
                ? "Solo soporte completo" : "Compatible con mando"));
        if (_storeQuery.Sort != ControllerStoreSort.Recommended)
            filters.Add(LocalizationService.Translate(_storeQuery.Sort switch
            {
                ControllerStoreSort.DiscountDescending => "Mayor descuento",
                ControllerStoreSort.Title => "Título",
                _ => "Precio ascendente"
            }));
        if (filters.Count == 0) return;
        var summary = RawText(string.Join("  ·  ", filters), 15);
        summary.Margin = new Thickness(0, 0, 0, 4);
        _storeContent.Children.Add(summary);
    }

    // inDetail: a card of the row under the detail of an offer. It opens its own detail, but moving over it leaves the preview and
    // the position the list returns to alone.
    private Button CreateControllerStoreCard(ControllerStoreItem item, double width = 220, bool inDetail = false)
    {
        var price = item.Offer.CardPriceLabel;
        var oldPrice = item.Offer.OriginalPrice?.ToDisplayString();
        var status = new List<string>();
        if (item.OwnedGameId.HasValue) status.Add(LocalizationService.Translate("En tu biblioteca"));
        if (item.IsTracked) status.Add(LocalizationService.TranslateKey("OfferWishlistTitle"));
        if (item.ControllerSupport is ControllerSupport.Full or ControllerSupport.Partial)
            status.Add(LocalizationService.Translate(item.ControllerSupport == ControllerSupport.Full
                ? "Compatible con mando" : "Compatible parcialmente"));
        var accessibleName = string.Join(" · ", new[]
        {
            item.Offer.Title,
            item.Offer.StoreAndPlatformLabel,
            StoreDiscountText(item.Offer),
            price,
            string.IsNullOrWhiteSpace(oldPrice) ? null : oldPrice,
            status.Count == 0 ? null : string.Join(" · ", status)
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var button = RawStoreButton(accessibleName, () => OpenControllerStoreDetail(item));
        button.Tag = item.OfferKey; button.Width = width; button.Margin = new Thickness(5, 4, 5, 6);
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleCardButton(button, UsesModernConsolePresentation);
        button.Height = width / 1.78;
        button.MinHeight = button.Height;
        button.Padding = new Thickness(0);
        button.BorderThickness = new Thickness(1);
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(button, accessibleName);

        var card = new Grid { ClipToBounds = true };
        var art = new Grid { ClipToBounds = true };
        art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        var placeholder = StorePlaceholder(item.Offer.Title, 34);
        placeholder.Margin = new Thickness(12);
        art.Children.Add(placeholder);
        var wideSources = new List<string>();
        if (_storeSnapshot is not null && ResolveStoreBannerArtwork(_storeSnapshot, item).WideImage is { } productHero)
            wideSources.Add(productHero);
        foreach (var source in OfferArtworkResolver.GetHeroSources(item.Offer, _storePopularity.Find(item.Offer)?.SteamAppId))
            if (!wideSources.Contains(source, StringComparer.OrdinalIgnoreCase)) wideSources.Add(source);
        var wideImage = StoreOfferWideImage(wideSources, (int)Math.Clamp(width * 2.4, 640, 1600));
        art.Children.Add(wideImage);
        var coverImage = StoreOfferImage(item, 640, Stretch.Uniform);
        coverImage.Width = Math.Min(width * .42, 176);
        coverImage.HorizontalAlignment = HorizontalAlignment.Center;
        coverImage.VerticalAlignment = VerticalAlignment.Center;
        var fallbackStyle = new Style(typeof(OfferArtworkImage));
        var wideLoaded = new DataTrigger
        {
            Binding = new System.Windows.Data.Binding(nameof(OfferArtworkImage.HasLoadedImage)) { Source = wideImage },
            Value = true
        };
        wideLoaded.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        fallbackStyle.Triggers.Add(wideLoaded);
        coverImage.Style = fallbackStyle;
        art.Children.Add(coverImage);
        if (item.OwnedGameId.HasValue || item.IsTracked)
        {
            var badges = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(9) };
            if (item.OwnedGameId.HasValue) badges.Children.Add(StoreBadge(LocalizationService.Translate("En tu biblioteca"), subdued: true));
            if (item.IsTracked)
            {
                var tracked = StoreBadge(LocalizationService.TranslateKey("OfferWishlistTitle"), subdued: true);
                tracked.Margin = new Thickness(item.OwnedGameId.HasValue ? 6 : 0, 0, 0, 0);
                badges.Children.Add(tracked);
            }
            art.Children.Add(badges);
        }
        Grid.SetRow(art, 0);
        card.Children.Add(art);

        var band = new Border
        {
            Padding = new Thickness(11, 12, 11, 9),
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new LinearGradientBrush(new GradientStopCollection
            {
                new(Colors.Transparent, 0), new(Color.FromArgb(210, 0, 0, 0), .3), new(Color.FromArgb(245, 0, 0, 0), 1)
            }, new Point(0, 0), new Point(0, 1))
        };
        var content = new StackPanel();
        var titleRow = new DockPanel();
        var hasStoreLogo = false;
        if (CreateOfferStoreLogo(item.Offer.Store, 17) is { } storeLogo)
        {
            hasStoreLogo = true;
            DockPanel.SetDock(storeLogo, Dock.Left); titleRow.Children.Add(storeLogo);
        }
        var title = new TextBlock
        {
            Text = item.Offer.Title,
            FontSize = Math.Clamp(16 * LibraryTextScale, 14, 19),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = Math.Max(80, width - (hasStoreLogo ? 50 : 24))
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        ToolTipService.SetToolTip(title, item.Offer.Title);
        titleRow.Children.Add(title);
        content.Children.Add(titleRow);
        var priceRow = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        priceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        priceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        priceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var currentPrice = new TextBlock
        {
            Text = price,
            FontSize = Math.Clamp(16 * LibraryTextScale, 14, 18),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        currentPrice.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        priceRow.Children.Add(currentPrice);
        if (!string.IsNullOrWhiteSpace(oldPrice))
        {
            var oldPriceText = new TextBlock
            {
                Text = oldPrice,
                FontSize = Math.Clamp(12 * LibraryTextScale, 11, 14),
                MaxWidth = Math.Clamp(width * .42, 70, 150),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextDecorations = TextDecorations.Strikethrough,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            oldPriceText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            oldPriceText.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(oldPriceText, 2);
            priceRow.Children.Add(oldPriceText);
        }
        var discount = new TextBlock { Text = StoreDiscountText(item.Offer), FontSize = 14,
            FontWeight = FontWeights.Bold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        discount.SetResourceReference(TextBlock.ForegroundProperty, "OfferDiscountBrush");
        Grid.SetColumn(discount, 1); priceRow.Children.Add(discount);
        content.Children.Add(priceRow);
        band.Child = content;
        Grid.SetRow(band, 1);
        card.Children.Add(band);

        button.Content = card;
        if (inDetail) return button;
        button.MouseEnter += (_, _) => UpdateControllerStorePreview(item);
        _storeItemButtons.Add(button); return button;
    }

    private void FocusControllerStoreCarouselCard(StoreCarouselContext context, Button selected)
    {
        if (!ReferenceEquals(_storeFocusedCarousel, context)) ResetControllerStoreCarouselSelection();
        _storeFocusedCarousel = context;
        context.SelectedIndex = Math.Max(0, context.Cards.IndexOf(selected));
        if (context.SelectedIndex >= context.Cards.Count - StoreShelfCardsPerBatch / 2) context.LoadMore?.Invoke();
        // the shelf that comes in view when the focus goes down one row
        if (_storePendingShelves.Count > 0)
            AddPendingControllerStoreShelves(_storeCarouselRows.IndexOf(context) + StoreShelvesAhead);
        _storeReturnShelfKey = context.RowKey;
        _storeReturnFocusKey = StoreItemFocusKey(context.RowKey, selected.Tag?.ToString() ?? "");
        SetControllerStoreCarouselSelection(context, selected);
        if (selected.Tag is string key)
        {
            var item = _storeSnapshot?.Find(key);
            if (item is not null) UpdateControllerStorePreview(item);
        }
        BringConsoleFocusIntoView(selected);
    }

    private void ResetControllerStoreCarouselSelection()
    {
        if (_storeFocusedCarousel is { } previous) SetControllerStoreCarouselSelection(previous, null);
        _storeFocusedCarousel = null;
    }

    private void BringControllerStoreShelfIntoView(StoreCarouselContext context, Button selected)
    {
        if (context.Scroller.Content is not FrameworkElement cards || !selected.IsDescendantOf(cards)) return;
        var index = context.Cards.IndexOf(selected);
        var pitch = selected.Width + selected.Margin.Left + selected.Margin.Right;
        var horizontal = index <= 1 ? 0 : (index - 1) * pitch;
        AnimateOfferScroll(context.Scroller, horizontal, true);
        // Keep the row heading and the start of the following shelf in view together.
        // Letting BringIntoView scroll nested viewers independently hid the heading.
        if (!context.Heading.IsDescendantOf(_storeContent)) return;
        var rowTop = context.Heading.TransformToAncestor(_storeContent).Transform(new Point()).Y;
        AnimateOfferScroll(_storeScroller, Math.Max(0, rowTop - 10), false);
    }

    private void SetControllerStoreCarouselSelection(StoreCarouselContext context, Button? selected)
    {
        var selectedIndex = selected is null ? -1 : context.Cards.IndexOf(selected);
        var selectedScale = selected is not null && _accessibilitySettings.FocusCoverZoom ? 1.07 : 1;
        var selectedWidth = selected is null ? 0
            : selected.ActualWidth > 0 ? selected.ActualWidth
            : double.IsFinite(selected.Width) ? selected.Width : 0;
        var extraWidth = selectedWidth * (selectedScale - 1);
        var anchor = selectedIndex == 0 ? 0 : selectedIndex == context.Cards.Count - 1 ? 1 : .5;
        for (var index = 0; index < context.Cards.Count; index++)
        {
            var card = context.Cards[index];
            var offset = selectedIndex < 0 || index == selectedIndex ? 0
                : index < selectedIndex ? -extraWidth * anchor : extraWidth * (1 - anchor);
            var cardAnchor = index == 0 ? 0 : index == context.Cards.Count - 1 ? 1 : .5;
            card.RenderTransformOrigin = new Point(cardAnchor, .5);
            Panel.SetZIndex(card, index == selectedIndex ? 5 : 0);
            AnimateCover(card, index == selectedIndex ? selectedScale : 1, offset, index == selectedIndex ? 0 : 160);
        }
    }

    private void OpenControllerOfferUrl(ControllerStoreItem item)
    {
        if (!IsControllerOfferActionable(item.Offer) || item.Offer.Url is not { } url
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !OfferUrlPolicy.IsTrustedOfferUrl(uri))
        { _notice.Text = LocalizationService.Translate("El enlace de esta oferta no está disponible o no es seguro."); return; }
        _openOffer(uri.AbsoluteUri);
    }

    // (an unreleased game can still be looked at in its store; what cannot be claimed yet cannot be opened)
    private static bool IsControllerOfferActionable(GameOffer offer) =>
        (offer.IsComingSoon ? offer.GetPromotionState(DateTimeOffset.UtcNow) != OfferPromotionState.Ended
            : offer.GetPromotionState(DateTimeOffset.UtcNow) is not (OfferPromotionState.Ended or OfferPromotionState.Upcoming))
        && offer.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && OfferUrlPolicy.IsTrustedOfferUrl(uri);

    private OfferArtworkImage StoreOfferImage(ControllerStoreItem item, int width, Stretch stretch)
    {
        var offer = item.Offer;
        var curatedAppId = offer.SteamAppId ?? _storePopularity.Find(offer)?.SteamAppId;
        var image = new OfferArtworkImage
        {
            SourceConverter = _images,
            DecodePixelWidth = width,
            Stretch = stretch,
            ExpectedOrientation = OfferArtworkOrientation.PortraitOrSquare,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var fallbackRequested = false;
        image.SourcesExhausted += (_, _) =>
        {
            if (fallbackRequested || _storeLifetime.IsCancellationRequested) return;
            fallbackRequested = true;
            _ = LoadSteamPortraitAsync();
        };
        image.Sources = OfferArtworkResolver.GetCoverSources(offer);
        return image;

        async Task LoadSteamPortraitAsync()
        {
            try
            {
                var source = await _storeArtworkSearch.ResolvePortraitSourceAsync(offer.Title, curatedAppId, _storeLifetime.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(source)) return;
                await image.Dispatcher.InvokeAsync(() =>
                {
                    if (_closed || _storeLifetime.IsCancellationRequested) return;
                    var current = image.Sources ?? [];
                    image.Sources = current.Contains(source, StringComparer.OrdinalIgnoreCase)
                        ? current
                        : current.Append(source).ToArray();
                });
            }
            catch (OperationCanceledException) when (_storeLifetime.IsCancellationRequested) { }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or
                UnauthorizedAccessException or InvalidOperationException or FormatException or System.Security.SecurityException) { }
        }
    }

    private TextBlock StorePlaceholder(string title, int size)
    {
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var initials = string.Concat(words.Take(2).Select(word => char.ToUpperInvariant(word[0])));
        var placeholder = new TextBlock { Text = initials, FontSize = size, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return placeholder;
    }

    private static (string? WideImage, string? CoverImage) ResolveStoreBannerArtwork(
        ControllerStoreSnapshot snapshot, ControllerStoreItem item)
    {
        var sameProduct = snapshot.All
            .Where(candidate => string.Equals(candidate.ProductKey, item.ProductKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(candidate => candidate.OfferKey, StringComparer.Ordinal)
            .ToArray();
        var wide = FirstImage(item.Offer.HeroImageUrl,
            sameProduct.Select(candidate => candidate.Offer.HeroImageUrl).FirstOrDefault(IsUsableImage),
            SteamBannerImage(item.Offer),
            sameProduct.Select(candidate => SteamBannerImage(candidate.Offer)).FirstOrDefault(IsUsableImage));
        var cover = FirstImage(item.Offer.ImageUrl,
            sameProduct.Select(candidate => candidate.Offer.ImageUrl).FirstOrDefault(IsUsableImage));
        return (wide, cover);

        static string? FirstImage(params string?[] sources) => sources.FirstOrDefault(IsUsableImage);
        static bool IsUsableImage(string? source) => !string.IsNullOrWhiteSpace(source);
    }

    private static string? SteamBannerImage(GameOffer offer) =>
        offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
        && string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
        && uint.TryParse(offer.StoreProductId, out var appId)
            ? $"https://cdn.akamai.steamstatic.com/steam/apps/{appId}/header.jpg"
            : null;

    private void AddStoreTool(string label, Action action, string? accessibleLabel = null)
    {
        var iconName = label.StartsWith("Actualizando", StringComparison.OrdinalIgnoreCase) ? "Actualizar" : label;
        var button = IconButton(iconName, action);
        button.Tag = "store:tool:" + iconName;
        var localizedLabel = accessibleLabel ?? LocalizationService.Translate(label);
        AutomationProperties.SetName(button, localizedLabel);
        ToolTipService.SetIsEnabled(button, true);
        ToolTipService.SetToolTip(button, localizedLabel);
        button.Margin = new Thickness(0, 0, 8, 0);
        button.MinHeight = 48;
        _storeToolbarButtons.Add(button); _storeToolbarActions.Children.Add(button);
    }

    private void ToggleControllerStoreWishlist() => OpenControllerStoreWishlist();

    private Button StoreButton(string label, Action action)
    {
        var button = Button(label, action); button.MinHeight = 48; button.FontSize = 18; button.Margin = new Thickness(0, 3, 8, 3);
        button.GotKeyboardFocus += (_, _) => MoveConsoleFocus(button);
        return button;
    }

    private Button RawStoreButton(string label, Action action)
    {
        var button = RawButton(label, action); button.MinHeight = 48; button.FontSize = 18; button.Margin = new Thickness(0, 3, 8, 3);
        button.GotKeyboardFocus += (_, _) => MoveConsoleFocus(button);
        return button;
    }

    private void SetControllerStoreCategory(ControllerStoreCategory category)
    {
        _storeQuery = _storeQuery with { Category = category, Search = "" };
        _storeShowFullListing = category != ControllerStoreCategory.Featured;
        ClearControllerStoreSearchReturnState();
        _storeSelectedItem = null;
        _storePreviewItem = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
        _storeReturnShelfKey = null;
        _storeReturnFocusKey = _storeShowFullListing ? _storePreviewItem?.OfferKey ?? "store:store:all"
            : _storeQuery.Store is null ? "store:store:all" : "store:store:" + _storeQuery.Store;
        _storeRoute = ControllerStoreRoute.Browse; _storeScroller.ScrollToTop(); RenderControllerStore();
    }

    private void SetControllerStoreFilter(string? store)
    {
        _storeQuery = _storeQuery with
        {
            Category = ControllerStoreCategory.Featured,
            Store = store,
            Search = ""
        };
        _storeShowFullListing = false;
        ClearControllerStoreSearchReturnState();
        _storeSelectedItem = null;
        _storeRoute = ControllerStoreRoute.Browse;
        var first = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
        _storePreviewItem = first;
        _storeReturnShelfKey = null;
        _storeReturnFocusKey = store is null ? "store:store:all" : "store:store:" + store;
        _storeScroller.ScrollToTop();
        RenderControllerStore();
    }

    private void SearchControllerStore() => OpenInlineSearch(offers: true);

    private void ClearControllerStoreSearchReturnState()
    {
        _storeSearchReturnQuery = null;
        _storeSearchReturnFocusKey = null;
        _storeSearchReturnShelfKey = null;
        _storeSearchReturnOffset = 0;
        _storeSearchReturnShowFullListing = false;
    }

    private void ShowControllerStoreFilters()
    {
        var panel = new StackPanel(); panel.Children.Add(Text("Filtros de ofertas", 28));
        var categories = Enum.GetValues<ControllerStoreCategory>();
        var category = new ComboBox
        {
            ItemsSource = categories.Select(CategoryLabel).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(categories, _storeQuery.Category)),
            MinHeight = 52,
            FontSize = 18
        };
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(category, UsesModernConsolePresentation);
        panel.Children.Add(Text("Categoría", 17)); panel.Children.Add(category);
        var stores = new[]
        {
            new LocalizedOption("", LocalizationService.Translate("Todas las tiendas")),
            new LocalizedOption("Steam", "Steam"), new LocalizedOption("Epic Games Store", "Epic Games Store"),
            new LocalizedOption("GOG", "GOG"), new LocalizedOption("Humble", "Humble"),
            new LocalizedOption("Green Man Gaming", "Green Man Gaming"), new LocalizedOption("Xbox", "Xbox"), new LocalizedOption("PlayStation", "PlayStation")
        };
        var store = new ComboBox { ItemsSource = stores, DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id), SelectedValue = _storeQuery.Store ?? "", MinHeight = 52, FontSize = 18 };
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(store, UsesModernConsolePresentation);
        panel.Children.Add(Text("Tienda", 17)); panel.Children.Add(store);
        var support = new ComboBox { ItemsSource = new[] { "Todos los juegos", "Compatible con mando", "Solo soporte completo" }.Select(LocalizationService.Translate).ToArray(), SelectedIndex = (int)_storeQuery.Support, MinHeight = 52, FontSize = 18 };
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(support, UsesModernConsolePresentation);
        panel.Children.Add(Text("Compatibilidad", 17)); panel.Children.Add(support);
        var current = _storeSnapshot is null ? [] : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery);
        var mixedCurrencies = current.Where(item => item.Offer.CurrentPrice is not null).Select(item => item.Offer.CurrentPrice!.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        var sortValues = mixedCurrencies ? new[] { ControllerStoreSort.Recommended, ControllerStoreSort.DiscountDescending, ControllerStoreSort.Title } : Enum.GetValues<ControllerStoreSort>();
        var sortLabels = sortValues.Select(value => LocalizationService.Translate(value switch { ControllerStoreSort.Recommended => "Recomendados", ControllerStoreSort.DiscountDescending => "Mayor descuento", ControllerStoreSort.Title => "Título", _ => "Precio ascendente" })).ToArray();
        var sort = new ComboBox { ItemsSource = sortLabels, SelectedIndex = Math.Max(0, Array.IndexOf(sortValues, _storeQuery.Sort)), MinHeight = 52, FontSize = 18 };
        LaunchLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(sort, UsesModernConsolePresentation);
        panel.Children.Add(Text("Ordenar por", 17)); panel.Children.Add(sort);
        panel.Children.Add(StoreButton("Aplicar filtros", () =>
        {
            var selectedStore = store.SelectedValue?.ToString();
            var selectedCategory = categories[Math.Clamp(category.SelectedIndex, 0, categories.Length - 1)];
            _storeQuery = _storeQuery with { Category = selectedCategory, Store = string.IsNullOrEmpty(selectedStore) ? null : selectedStore,
                Support = (ControllerStoreSupportFilter)Math.Clamp(support.SelectedIndex, 0, 2),
                Sort = sortValues[Math.Clamp(sort.SelectedIndex, 0, sortValues.Length - 1)] };
            _storeShowFullListing = selectedCategory != ControllerStoreCategory.Featured;
            ClearControllerStoreSearchReturnState();
            _storeRoute = ControllerStoreRoute.Browse; _storeSelectedItem = null;
            _storePreviewItem = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
            _storeReturnShelfKey = null;
            _storeReturnFocusKey = _storeShowFullListing && _storeSnapshot is not null
                ? ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault()?.OfferKey ?? "store:store:all"
                : _storeQuery.Store is null ? "store:store:all" : "store:store:" + _storeQuery.Store;
            _storeScroller.ScrollToTop(); Dismiss(); RenderControllerStore();
        }));
        panel.Children.Add(StoreButton("Limpiar filtros", () => { ClearControllerStoreFilters(); Dismiss(); }));
        ShowModal(panel);
    }

    private void ClearControllerStoreFilters()
    {
        _storeQuery = _storeQuery with { Category = ControllerStoreCategory.Featured, Search = "", Store = null,
            Support = ControllerStoreSupportFilter.Any, Sort = ControllerStoreSort.Recommended };
        _storeShowFullListing = false;
        ClearControllerStoreSearchReturnState();
        _storeRoute = ControllerStoreRoute.Browse; _storeSelectedItem = null;
        _storePreviewItem = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
        _storeReturnShelfKey = null; _storeReturnFocusKey = "store:store:all";
        _storeScroller.ScrollToTop(); RenderControllerStore();
    }

    private async Task RefreshControllerStoreAsync()
    {
        if (_storeRefreshing) return;
        _storeRefreshing = true; RenderControllerStore();
        try { await _vm.RefreshControllerOfferCatalogAsync(_storeLifetime.Token); await LoadControllerStoreAsync(); }
        finally { _storeRefreshing = false; if (!_closed && _screen == "Ofertas") RenderControllerStore(); }
    }

    private void OpenControllerStoreDetail(ControllerStoreItem? item)
    {
        if (item is null) return;
        if (System.Windows.Input.Keyboard.FocusedElement is Button focused && _storeItemFocusKeys.TryGetValue(focused, out var focusKey))
        {
            _storeReturnFocusKey = focusKey;
            _storeReturnShelfKey = _storeCarouselContexts.TryGetValue(focused, out var context) ? context.RowKey : null;
        }
        _storeSelectedItem = item;
        _storeDetailFocusKey = null;
        UpdateControllerStorePreview(item);
        _storeRoute = ControllerStoreRoute.Detail;
        _storeScroller.ScrollToTop();
        RenderControllerStore();
    }

    private ControllerStoreRoute _storeRoute;
    private void BackControllerStore()
    {
        if (_storeRoute == ControllerStoreRoute.Detail)
        {
            _storeRoute = _storeDetailFromWishlist ? ControllerStoreRoute.Wishlist : ControllerStoreRoute.Browse;
            _storeDetailFromWishlist = false;
            RenderControllerStore();
            return;
        }
        if (_storeRoute == ControllerStoreRoute.Wishlist)
        {
            _storeRoute = ControllerStoreRoute.Browse;
            RenderControllerStore();
            return;
        }
        if (!string.IsNullOrWhiteSpace(_storeQuery.Search) && _storeSearchReturnQuery is { } searchReturnQuery)
        {
            _storeQuery = searchReturnQuery;
            _storeShowFullListing = _storeSearchReturnShowFullListing;
            _storeReturnFocusKey = _storeSearchReturnFocusKey ?? "store:store:all";
            _storeReturnShelfKey = _storeSearchReturnShelfKey;
            _storePendingScrollOffset = _storeSearchReturnOffset;
            ClearControllerStoreSearchReturnState();
            _storeRoute = ControllerStoreRoute.Browse;
            RenderControllerStore(); return;
        }
        if (!string.IsNullOrWhiteSpace(_storeQuery.Search))
        {
            _storeQuery = _storeQuery with { Search = "" }; RenderControllerStore(); return;
        }
        Go("Inicio");
    }

    private bool HandleControllerStoreInput(ControllerAction action)
    {
        if (action == ControllerAction.RightTrigger) return true;
        if (action == ControllerAction.Back) { BackControllerStore(); return true; }
        if (action == ControllerAction.Context) { ShowControllerOfferCurrencyPicker(); return true; }
        if (action is not (ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)) return false;
        if (OfferDetailActive && HandleControllerStoreDetailInput(action)) return true;
        if (OfferWishlistActive && HandleControllerStoreWishlistInput(action)) return true;
        var focused = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
        var onStoreTab = focused is Button storeTab && (storeTab.Tag as string)?.StartsWith("store:store:", StringComparison.Ordinal) == true;
        var buttons = focused is not null && IsInside(focused, _storeToolbarActions) ? _storeToolbarButtons
            : onStoreTab ? _storeStoreTabButtons : _storeItemButtons;
        var index = buttons.FindIndex(button => button.IsKeyboardFocusWithin);
        if (focused is Button carouselCard && _storeCarouselContexts.TryGetValue(carouselCard, out var carousel))
        {
            var cardIndex = carousel.Cards.IndexOf(carouselCard);
            if (action is ControllerAction.Left or ControllerAction.Right)
            {
                var nextIndex = cardIndex + (action == ControllerAction.Right ? 1 : -1);
                if (nextIndex >= 0 && nextIndex < carousel.Cards.Count)
                {
                    var nextCard = carousel.Cards[nextIndex];
                    nextCard.Focus();
                    BringConsoleFocusIntoView(nextCard);
                }
                return true;
            }
            if (action is ControllerAction.Up or ControllerAction.Down)
            {
                var rowIndex = _storeCarouselRows.IndexOf(carousel);
                var nextRowIndex = rowIndex + (action == ControllerAction.Down ? 1 : -1);
                if (nextRowIndex >= 0 && nextRowIndex < _storeCarouselRows.Count)
                {
                    var nextRow = _storeCarouselRows[nextRowIndex];
                    var nextCard = nextRow.Cards[Math.Clamp(nextRow.SelectedIndex, 0, nextRow.Cards.Count - 1)];
                    nextCard.Focus(); BringConsoleFocusIntoView(nextCard);
                    return true;
                }
                if (action == ControllerAction.Up && rowIndex == 0)
                {
                    var activeTabTag = _storeQuery.Store is null ? "store:store:all" : "store:store:" + _storeQuery.Store;
                    var tab = _storeStoreTabButtons.FirstOrDefault(button => button.IsEnabled && string.Equals(button.Tag as string, activeTabTag, StringComparison.OrdinalIgnoreCase))
                        ?? _storeStoreTabButtons.FirstOrDefault(button => button.IsEnabled)
                        ?? _storeToolbarButtons.FirstOrDefault();
                    if (tab is not null) { tab.Focus(); BringConsoleFocusIntoView(tab); }
                    return true;
                }
                if (ReferenceEquals(carousel, _storeListingCarousel)) return true;
                if (action == ControllerAction.Down && rowIndex == _storeCarouselRows.Count - 1)
                {
                    return true;
                }
            }
        }
        if (index < 0) return false;
        if (onStoreTab && action is ControllerAction.Left or ControllerAction.Right)
        {
            var next = index + (action == ControllerAction.Right ? 1 : -1);
            if (next >= 0 && next < buttons.Count) { buttons[next].Focus(); BringConsoleFocusIntoView(buttons[next]); }
            else if (action == ControllerAction.Right) _storeToolbarButtons.FirstOrDefault()?.Focus();
            return true;
        }
        var onToolbar = ReferenceEquals(buttons, _storeToolbarButtons);
        if (onToolbar && index == 0 && action == ControllerAction.Left)
        { _storeStoreTabButtons.LastOrDefault()?.Focus(); return true; }
        if ((onStoreTab || onToolbar) && action == ControllerAction.Down)
        {
            var firstRow = _storeCarouselRows.FirstOrDefault();
            var target = firstRow is { Cards.Count: > 0 }
                ? firstRow.Cards[Math.Clamp(firstRow.SelectedIndex, 0, firstRow.Cards.Count - 1)]
                : _storeItemButtons.FirstOrDefault();
            target?.Focus();
            return true;
        }
        if ((onStoreTab || onToolbar) && action == ControllerAction.Up && _modal is null) { FocusCurrentSection(); return true; }
        var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
        if (focused?.PredictFocus(direction) is FrameworkElement nextElement && IsInside(nextElement, _storeRoot))
        { nextElement.Focus(); BringConsoleFocusIntoView(nextElement); return true; }
        if (ReferenceEquals(buttons, _storeItemButtons) && action == ControllerAction.Left && index == 0)
        { _storeStoreTabButtons.FirstOrDefault()?.Focus(); return true; }
        return false;
    }

    private void RestoreControllerStoreFocus()
    {
        var key = _storeRoute == ControllerStoreRoute.Detail
            ? (_storeDetailActions.FirstOrDefault(button => button.IsEnabled && Equals(button.Tag, _storeDetailFocusKey))
                ?? _storeDetailActions.FirstOrDefault(button => button.IsEnabled))?.Tag as string ?? "store:detail:back"
            : _storeRoute == ControllerStoreRoute.Wishlist
                ? _storeWishlistFocusKey ?? (_storeWishlistRows.Count > 2 ? _storeWishlistRows[2].FirstOrDefault(b => b.IsEnabled)?.Tag as string : null) ?? "store:wishlist:back"
                : _storeReturnFocusKey;
        FocusStore(key);
    }

    private void FocusStore(string key)
    {
        var generation = ++_storeFocusRestoreGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Ofertas" || _modal is not null || generation != _storeFocusRestoreGeneration) return;
            bool MatchesFocus(Button button) => Equals(button.Tag, key)
                || _storeItemFocusKeys.TryGetValue(button, out var focusKey) && Equals(focusKey, key);
            var target = _storeToolbarButtons.Concat(_storeStoreTabButtons).Concat(_storeItemButtons)
                .FirstOrDefault(MatchesFocus);
            // the shelf a detail returns to may still be waiting its turn
            if (target is null && _storeReturnShelfKey is { } pendingShelfKey && _storePendingShelves.Count > 0
                && !_storeCarouselRows.Any(row => row.RowKey == pendingShelfKey))
            {
                while (_storePendingShelves.Count > 0 && !_storeCarouselRows.Any(row => row.RowKey == pendingShelfKey))
                    AddPendingControllerStoreShelves(_storeCarouselRows.Count + 1);
                _storeContent.UpdateLayout();
            }
            if (target is null && _storeReturnShelfKey is { } shelfKey
                && _storeCarouselRows.FirstOrDefault(row => row.RowKey == shelfKey) is { } row)
            {
                // A detail can return to an offer beyond the initially loaded cards.
                while (target is null)
                {
                    target = row.Cards.FirstOrDefault(MatchesFocus);
                    if (target is not null) break;
                    var count = row.Cards.Count;
                    row.LoadMore?.Invoke();
                    if (row.Cards.Count == count) break;
                }
                target ??= row.Cards.FirstOrDefault();
            }
            target ??= _storeRoute is ControllerStoreRoute.Detail or ControllerStoreRoute.Wishlist ? _storeItemButtons.FirstOrDefault()
                : _storeCarouselRows.FirstOrDefault()?.Cards.FirstOrDefault() ?? _storeStoreTabButtons.FirstOrDefault();
            if (_storePendingScrollOffset is { } offset)
            {
                _storeScroller.ScrollToVerticalOffset(offset);
                _storePendingScrollOffset = null;
            }
            if (target is not null) { target.Focus(); BringConsoleFocusIntoView(target); }
        }));
    }

    private void RenderControllerStoreError(string message)
    {
        _storeContent.Children.Clear(); _storeContent.Children.Add(Text("No se han podido cargar las ofertas.", 24));
        _storeContent.Children.Add(Text(message, 17)); _storeContent.Children.Add(StoreButton("Reintentar", () => _ = Safe(LoadControllerStoreAsync)));
    }

    private static string CategoryLabel(ControllerStoreCategory category) => LocalizationService.Translate(category switch
    {
        ControllerStoreCategory.Featured => "Destacados",
        ControllerStoreCategory.Popular => "Populares",
        ControllerStoreCategory.Discounts => "Descuentos",
        ControllerStoreCategory.Giveaways => "Juegos gratis",
        ControllerStoreCategory.Tracked => LocalizationService.TranslateKey("OfferWishlistTitle"),
        ControllerStoreCategory.ComingSoon => "Próximamente",
        _ => "Todas las ofertas"
    });

    private static string StoreItemFocusKey(string rowKey, string offerKey) => $"{rowKey}|{offerKey}";

    private static int StoreShelfOrder(string store) => store.Trim().ToLowerInvariant() switch
    {
        "steam" => 0,
        "epic" or "epic games store" => 1,
        "gog" or "gog.com" => 2,
        "xbox" or "microsoft store" => 3,
        "game pass" => 4,
        "playstation" or "playstation store" => 8,
        "humble" or "humble store" => 5,
        "green man gaming" or "gmg" => 6,
        _ => 10
    };

    private static string StoreDiscountText(GameOffer offer) => offer.IsComingSoon ? LocalizationService.Translate("Próximamente")
        : offer.IsTemporaryAccess ? LocalizationService.Translate("Acceso temporal")
        : offer.Kind == GameOfferKind.Giveaway ? LocalizationService.Translate("Gratis")
        : offer.DiscountPercent is { } value ? $"-{value}%" : LocalizationService.Translate("Oferta");

    private static string StorePlatformLabel(GameOffer offer)
    {
        var store = offer.Store.Trim();
        var platform = offer.ActivationPlatform?.Trim();
        return string.IsNullOrWhiteSpace(platform) || platform.Equals(store, StringComparison.OrdinalIgnoreCase)
            ? store
            : $"{store} · {platform}";
    }

    private static string CleanStoreDescription(string value) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]+>", " ")), "\\s+", " ").Trim();
}
