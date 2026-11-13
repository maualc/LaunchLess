using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.Presentation;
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

namespace LauncherLess.Desktop;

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
    private readonly OfferArtworkImage _storeBackdropA = new() { Stretch = Stretch.UniformToFill, ExpectedOrientation = OfferArtworkOrientation.Landscape, MinimumSourcePixelWidth = 960, MinimumSourcePixelHeight = 300, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false };
    private readonly OfferArtworkImage _storeBackdropB = new() { Stretch = Stretch.UniformToFill, ExpectedOrientation = OfferArtworkOrientation.Landscape, MinimumSourcePixelWidth = 960, MinimumSourcePixelHeight = 300, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Opacity = 0, IsHitTestVisible = false };
    private readonly List<Button> _storeToolbarButtons = [];
    private readonly List<Button> _storeStoreTabButtons = [];
    private readonly List<Button> _storeItemButtons = [];
    private readonly HashSet<Button> _storeCarouselCards = [];
    private readonly Dictionary<Button, StoreCarouselContext> _storeCarouselContexts = [];
    private readonly Dictionary<Button, Button> _storeViewAllTargets = [];
    private readonly Dictionary<Button, string> _storeItemFocusKeys = [];
    private readonly List<StoreCarouselContext> _storeCarouselRows = [];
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
    private ControllerStoreQuery? _storeListingReturnQuery;
    private string? _storeListingOriginShelfKey, _storeListingReturnFocusKey;
    private double _storeListingReturnOffset;
    private double? _storePendingScrollOffset;
    private ControllerStoreQuery? _storeSearchReturnQuery;
    private string? _storeSearchReturnFocusKey, _storeSearchReturnShelfKey;
    private double _storeSearchReturnOffset;
    private bool _storeSearchReturnShowFullListing;
    private ControllerStoreQuery? _storeInlineSearchOriginalQuery;
    private bool _storeBackdropFront;
    private long _storeGeneration, _storePreviewGeneration, _storeFocusRestoreGeneration;
    private bool _storeLoading, _storeRefreshing;
    private DateTime _storeLastSampleUtc;
    private sealed class StoreCarouselContext(string rowKey, ScrollViewer scroller, Button viewAll)
    {
        public string RowKey { get; } = rowKey;
        public ScrollViewer Scroller { get; } = scroller;
        public Button ViewAll { get; } = viewAll;
        public List<Button> Cards { get; } = [];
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
        var scroll = sample.RightTrigger > 16000 ? 1d : BrowserAxis(sample.RightY);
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
        _storeArtworkSearch = new SteamOfferArtworkSearch(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        _storeScroller.Content = _storeContent;
        foreach (var backdrop in new[] { _storeBackdropA, _storeBackdropB })
        {
            backdrop.SourceConverter = _images;
            backdrop.DecodePixelWidth = 1600;
            backdrop.AllowUpscaling = true;
            backdrop.OpacityMask = new LinearGradientBrush(new GradientStopCollection
            {
                new(Colors.Transparent, 0), new(Colors.White, .3), new(Colors.White, 1)
            }, new Point(0, 0), new Point(1, 0));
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
        _storePreviewInfo.Margin = new Thickness(26, shortViewport ? 8 : 22, 0, shortViewport ? 8 : 18);
        _storePreviewInfo.MaxHeight = previewHeight - (shortViewport ? 16 : 40);
        _storePreviewInfo.MaxWidth = Math.Min(820, _storeRoot.ActualWidth * .5);
        Grid.SetRow(_storeToolbar, 0); _storeLayout.Children.Add(_storeToolbar);
        Grid.SetRow(_storePreviewInfo, 1); _storeLayout.Children.Add(_storePreviewInfo);
        Grid.SetRow(_storeScroller, 2); _storeLayout.Children.Add(_storeScroller);
        foreach (var backdrop in new[] { _storeBackdropA, _storeBackdropB })
        {
            backdrop.Width = Math.Max(420, _root.ActualWidth);
            backdrop.Height = Math.Max(210, _root.ActualHeight);
            backdrop.OpacityMask = null;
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
        _storeExpiry.Stop();
        _storePreviewDelay.Stop();
        ++_storePreviewGeneration;
        DetachStoreBackdropHandlers(_storeBackdropA);
        DetachStoreBackdropHandlers(_storeBackdropB);
        _storeLifetime.Cancel();
        _storeArtworkSearch?.Dispose();
    }

    private void ControllerOfferCatalogChanged(long revision)
    {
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
        try
        {
            await _vm.EnsureControllerOfferCatalogAsync(_storeLifetime.Token);
            await LoadControllerStoreFeaturedRotationAsync();
            var library = await Task.Run(async () =>
            {
                var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, _storeLifetime.Token);
                var manualLinks = await _store.GetOfferProductLinksAsync("IsThereAnyDeal", _storeLifetime.Token);
                var preferences = await _store.GetControllerPreferencesAsync();
                return (Games: games, ManualLinks: manualLinks, Preferences: preferences);
            }, _storeLifetime.Token);
            if (_closed || generation != _storeGeneration || _screen != "Ofertas") return;
            var input = _vm.ControllerOfferListings.Select(listing =>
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
            _storeItems = input;
            UpdateControllerStoreSnapshot(input);
            RenderControllerStore();
        }
        catch (OperationCanceledException) when (_storeLifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed && _screen == "Ofertas") RenderControllerStoreError(error.Message); }
        finally { _storeLoading = false; }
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
        CancelOfferScroll(_storeScroller);
        _storeBackgroundSurface.Visibility = Visibility.Visible;
        if (_storeLayout.RowDefinitions.Count == 3)
        {
            var height = _storeRoot.ActualHeight;
            _storeLayout.RowDefinitions[1].Height = new GridLength(IsControllerStoreListing
                ? Math.Max(114, height * (height < 650 ? .35 : .50))
                : height < 650 ? Math.Clamp(height * .22, 114, 150) : Math.Clamp(height * .36, 150, 430));
        }
        var restoreFocusKey = _storeReturnFocusKey;
        var restoreShelfKey = _storeReturnShelfKey;
        _bodyScroll.Visibility = Visibility.Collapsed; _storeRoot.Visibility = Visibility.Visible;
        _background.Source = null; _background.Opacity = .12; _scrim.Opacity = 0;
        UpdateAmbientBackground();
        _storeMenu.Children.Clear(); _storeToolbar.Children.Clear(); _storeToolbarActions.Children.Clear(); _storeContent.Children.Clear();
        _storeToolbarButtons.Clear(); _storeStoreTabButtons.Clear(); _storeItemButtons.Clear();
        _storeCarouselCards.Clear(); _storeCarouselContexts.Clear(); _storeViewAllTargets.Clear(); _storeItemFocusKeys.Clear(); _storeCarouselRows.Clear(); _storeListingCarousel = null;
        _storeToolbar.ColumnDefinitions.Clear();
        _storeToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        _storeToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _storeToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_storeMenuScroller, 1);
        Grid.SetColumn(_storeToolbarActions, 2);
        _storeToolbar.Children.Add(_storeMenuScroller);
        _storeToolbar.Children.Add(_storeToolbarActions);
        AddStoreTool("Buscar", SearchControllerStore);
        AddStoreTool("Filtros", ShowControllerStoreFilters);
        AddStoreTool(_storeRefreshing ? "Actualizando…" : "Actualizar", () => _ = Safe(RefreshControllerStoreAsync));
        var snapshot = _storeSnapshot;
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
        if (snapshot.IsPartial || snapshot.IsStale)
            _storeContent.Children.Add(Text(snapshot.IsPartial ? "Catálogo incompleto · algunas tiendas aún no han terminado de actualizar." : "Mostrando ofertas guardadas · comprueba el precio en la tienda.", 17));
        // Feed counts remain available on desktop; console keeps the catalogue unobstructed.
        if (_storeRoute == ControllerStoreRoute.Detail && _storeSelectedItem is not null)
        {
            _storeSelectedItem = snapshot.All.FirstOrDefault(item => item.OfferKey.Equals(
                _storeSelectedItem.OfferKey, StringComparison.OrdinalIgnoreCase)) ?? _storeSelectedItem;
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
                _storePreviewItem = _storeSnapshot?.All.FirstOrDefault(item =>
                    item.OfferKey.Equals(focusedOfferKey, StringComparison.OrdinalIgnoreCase));
            return;
        }

        // The default focus is the store selector. The preview should still match
        // the first game presented in the editorial shelves, not catalogue order.
        if (!focusKey.StartsWith("store:store:", StringComparison.OrdinalIgnoreCase)) return;
        var firstCard = _storeCarouselRows.FirstOrDefault()?.Cards.FirstOrDefault();
        var firstOfferKey = firstCard?.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(firstOfferKey)) return;
        _storePreviewItem = _storeSnapshot?.All.FirstOrDefault(item =>
            item.OfferKey.Equals(firstOfferKey, StringComparison.OrdinalIgnoreCase));
    }

    private void AddControllerStoreStoreTabs(ControllerStoreSnapshot snapshot)
    {
        AddTab(LocalizationService.Translate("Todas las tiendas"), null);
        foreach (var store in snapshot.All.Select(item => item.Offer.Store.Trim())
            .Where(store => store.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(StoreShelfOrder)
            .ThenBy(store => store, StringComparer.CurrentCultureIgnoreCase))
            AddTab(store, store);

        void AddTab(string label, string? store)
        {
            var button = StoreButton(label, () => SetControllerStoreFilter(store));
            button.Tag = store is null ? "store:store:all" : "store:store:" + store;
            button.Margin = new Thickness(2, 2, 6, 2);
            button.MinWidth = Math.Max(104, 104 * LibraryTextScale);
            var selected = store is null
                ? string.IsNullOrWhiteSpace(_storeQuery.Store)
                : string.Equals(store, _storeQuery.Store, StringComparison.OrdinalIgnoreCase);
            if (UsesModernConsolePresentation)
            {
                LauncherLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(button, true);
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
        if (allOffers.Count == 0)
        {
            _storePreviewItem = null;
            _storeContent.Children.Add(Text("No hay ofertas que coincidan con estos filtros.", 22));
            _storeContent.Children.Add(StoreButton("Limpiar filtros", ClearControllerStoreFilters));
            return;
        }
        AddControllerStoreFilterSummary();
        var featured = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Featured });
        var selection = _storeCatalog.SelectFeaturedOffers(snapshot, _storeQuery,
            DateTimeOffset.UtcNow, _storeFeaturedRotationState);
        UpdateControllerStoreFeaturedRotation(selection.RotationState);
        var featuredItems = selection.Items.ToList();
        var giveaways = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Giveaways });
        if (giveaways.FirstOrDefault() is { } currentGiveaway
            && !featuredItems.Any(item => item.ProductKey.Equals(currentGiveaway.ProductKey, StringComparison.OrdinalIgnoreCase)))
            featuredItems = featuredItems.Take(1).Prepend(currentGiveaway).ToList();
        var visibleProducts = featuredItems.Select(item => item.ProductKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (featuredItems.Count > 0)
            AddControllerStoreShelf("Ofertas del momento", featuredItems, ControllerStoreCategory.Featured);
        else _storeContent.Children.Add(Text("No hay promociones destacadas disponibles ahora mismo.", 23));

        AddControllerStoreShelf("Gratis por tiempo limitado",
            giveaways.Where(item => !visibleProducts.Contains(item.ProductKey)).ToArray(), ControllerStoreCategory.Giveaways);
        AddControllerStoreShelf("Grandes juegos en oferta",
            ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Popular })
                .Where(item => !visibleProducts.Contains(item.ProductKey)).ToArray(), ControllerStoreCategory.Popular);
        AddControllerStoreShelf("Descuentos destacados",
            ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.Discounts })
                .Where(item => !visibleProducts.Contains(item.ProductKey)).ToArray(), ControllerStoreCategory.Discounts);
        var otherFeatured = featured.Where(item => !visibleProducts.Contains(item.ProductKey)).ToArray();
        if (otherFeatured.Length > 0) AddControllerStoreShelf("Más ofertas destacadas", otherFeatured, ControllerStoreCategory.Featured);
        if (featuredItems.Count == 0) AddControllerStoreShelf("Todas las ofertas", allOffers, ControllerStoreCategory.All);

        var storeShelves = allOffers.Where(item => !visibleProducts.Contains(item.ProductKey))
            .GroupBy(item => item.Offer.Store.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                Store = group.Key,
                Items = group.DistinctBy(item => item.ProductKey, StringComparer.OrdinalIgnoreCase).ToArray()
            })
            .Where(group => group.Items.Length > 0)
            .OrderBy(group => StoreShelfOrder(group.Store))
            .ThenBy(group => group.Store, StringComparer.CurrentCultureIgnoreCase);
        foreach (var shelf in storeShelves)
            AddControllerStoreShelf(shelf.Store, shelf.Items, ControllerStoreCategory.All, shelf.Store);
    }

    private void AddControllerStoreShelf(string title, IReadOnlyList<ControllerStoreItem> items, ControllerStoreCategory category, string? storeFilter = null)
    {
        if (items.Count == 0) return;
        var header = new DockPanel { Margin = new Thickness(0, 13, 0, 3) };
        var rowKey = $"{category}:{storeFilter ?? "all"}:{title}";
        var allTag = "store:view-all:" + rowKey;
        var all = StoreButton("Ver todas", () => OpenControllerStoreListing(category, storeFilter, rowKey, allTag));
        all.Tag = allTag;
        all.MinWidth = 116;
        all.MinHeight = 36;
        all.Height = 36;
        all.FontSize = 16;
        all.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(all, Dock.Right); header.Children.Add(all); _storeContent.Children.Add(header);
        var rowTitle = Text(title, 23);
        rowTitle.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(rowTitle);
        var availableWidth = Math.Max(360, _storeRoot.ActualWidth - 36);
        var compactOffersViewport = _storeScroller.ActualHeight < 350;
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

        var context = new StoreCarouselContext(rowKey, scroller, all);
        _storeCarouselRows.Add(context);
        if (_storePreviewItem is null) _storePreviewItem = items[0];
        foreach (var item in items.Take(14))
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
            card.MouseEnter += (_, _) => UpdateControllerStorePreview(item);
            if (!_storeViewAllTargets.ContainsKey(all)) _storeViewAllTargets.Add(all, card);
        }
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
                ? "No hay ofertas vigentes en esta lista de seguimiento." : "No hay ofertas que coincidan con estos filtros.", 22));
            _storeContent.Children.Add(StoreButton("Limpiar filtros", ClearControllerStoreFilters));
            _storeListingCarousel = null;
            return;
        }
        var width = Math.Clamp((_storeRoot.ActualWidth - 36) / 4.35, 180, 430 * LibraryTextScale);
        var cards = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 10, 12, 10) };
        var scroller = new ScrollViewer
        {
            Content = cards, Height = width / 1.78 + 36 * LibraryTextScale,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Focusable = false, IsTabStop = false, PanningMode = PanningMode.HorizontalOnly
        };
        var context = new StoreCarouselContext("listing", scroller, new Button());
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
                FocusControllerStoreCarouselCard(context, card);
                if (context.Cards.IndexOf(card) >= context.Cards.Count - 5)
                    AppendControllerStoreListing(context, cards, width, 10);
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

    private Button CreateControllerStoreCard(ControllerStoreItem item, double width = 220)
    {
        var price = item.Offer.CardPriceLabel;
        var oldPrice = item.Offer.OriginalPrice?.ToDisplayString();
        var status = new List<string>();
        if (item.OwnedGameId.HasValue) status.Add(LocalizationService.Translate("En tu biblioteca"));
        if (item.IsTracked) status.Add(LocalizationService.Translate("En seguimiento"));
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
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleCardButton(button, UsesModernConsolePresentation);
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
                var tracked = StoreBadge(LocalizationService.Translate("En seguimiento"), subdued: true);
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
        var title = new TextBlock
        {
            Text = item.Offer.Title,
            FontSize = Math.Clamp(16 * LibraryTextScale, 14, 19),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = Math.Max(100, width - 26)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        ToolTipService.SetToolTip(title, item.Offer.Title);
        var titleRow = new DockPanel();
        if (CreateOfferStoreLogo(item.Offer.Store, 17) is { } storeLogo)
        {
            DockPanel.SetDock(storeLogo, Dock.Left); titleRow.Children.Add(storeLogo);
        }
        title.MaxWidth = Math.Max(80, width - 56);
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
        button.GotKeyboardFocus += (_, _) =>
        {
            _storeReturnFocusKey = StoreItemFocusKey("listing", item.OfferKey);
            UpdateControllerStorePreview(item);
        };
        button.MouseEnter += (_, _) => UpdateControllerStorePreview(item);
        _storeItemButtons.Add(button); return button;
    }

    private void FocusControllerStoreCarouselCard(StoreCarouselContext context, Button selected)
    {
        context.SelectedIndex = Math.Max(0, context.Cards.IndexOf(selected));
        _storeReturnShelfKey = context.RowKey;
        _storeReturnFocusKey = StoreItemFocusKey(context.RowKey, selected.Tag?.ToString() ?? "");
        SetControllerStoreCarouselSelection(context, selected);
        if (selected.Tag is string key)
        {
            var item = _storeSnapshot?.All.FirstOrDefault(candidate => candidate.OfferKey.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (item is not null) UpdateControllerStorePreview(item);
        }
        BringConsoleFocusIntoView(selected);
    }

    private void BringControllerStoreShelfIntoView(StoreCarouselContext context, Button selected)
    {
        if (context.Scroller.Content is not FrameworkElement cards || !selected.IsDescendantOf(cards)) return;
        var bounds = selected.TransformToAncestor(cards).TransformBounds(new Rect(selected.RenderSize));
        var index = context.Cards.IndexOf(selected);
        var pitch = selected.Width + selected.Margin.Left + selected.Margin.Right;
        var horizontal = index <= 1 ? 0 : (index - 1) * pitch;
        AnimateOfferScroll(context.Scroller, horizontal, true);
        // Keep the row heading and the start of the following shelf in view together.
        // Letting BringIntoView scroll nested viewers independently hid the heading.
        if (!context.ViewAll.IsDescendantOf(_storeContent)) return;
        var rowTop = context.ViewAll.TransformToAncestor(_storeContent).Transform(new Point()).Y;
        AnimateOfferScroll(_storeScroller, Math.Max(0, rowTop - 10), false);
    }

    private void SetControllerStoreCarouselSelection(StoreCarouselContext context, Button? selected)
    {
        var selectedIndex = selected is null ? -1 : context.Cards.IndexOf(selected);
        var selectedScale = selected is not null && _accessibilitySettings.FocusCoverZoom ? 1.07 : 1;
        var extraWidth = selected is null ? 0 : selected.ActualWidth * (selectedScale - 1);
        var anchor = selectedIndex == 0 ? 0 : selectedIndex == context.Cards.Count - 1 ? 1 : .5;
        for (var index = 0; index < context.Cards.Count; index++)
        {
            var card = context.Cards[index];
            var offset = selectedIndex < 0 || index == selectedIndex ? 0
                : index < selectedIndex ? -extraWidth * anchor : extraWidth * (1 - anchor);
            card.RenderTransformOrigin = new Point(index == selectedIndex ? anchor : .5, .5);
            Panel.SetZIndex(card, index == selectedIndex ? 5 : 0);
            AnimateCover(card, index == selectedIndex ? selectedScale : 1, offset, index == selectedIndex ? 0 : 160);
        }
    }

    private void RenderControllerStoreDetail(ControllerStoreItem item)
    {
        UpdateAmbientBackground();

        var back = StoreButton("Volver a las ofertas", BackControllerStore); back.Tag = "store:detail:back"; _storeContent.Children.Add(back);
        var grid = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(_storeRoot.ActualWidth * .27, 220, 430)) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var artwork = new Grid { Background = Brushes.Transparent };
        artwork.Children.Add(StorePlaceholder(item.Offer.Title, 48));
        artwork.Children.Add(StoreOfferImage(item, 720, Stretch.Uniform));
        var art = new Border { Background = Brushes.Transparent, Child = artwork };
        Grid.SetColumn(art, 0); grid.Children.Add(art);
        var info = new StackPanel { Margin = new Thickness(30, 0, 15, 12) };
        info.Children.Add(RawText(item.Offer.Title, 34));
        info.Children.Add(RawText(item.Offer.StoreAndPlatformLabel, 19));
        info.Children.Add(RawText(item.Offer.ProductKindLabel ?? item.Offer.KindLabel, 19));
        info.Children.Add(RawText($"{StoreDiscountText(item.Offer)}  ·  {item.Offer.CardPriceLabel}", 26));
        if (item.Offer.OriginalPrice is { } original) info.Children.Add(RawText(LocalizationService.Translate("Antes: ") + original.ToDisplayString(), 19));
        if (item.Offer.EndsAtUtc is { } expiry) info.Children.Add(RawText(LocalizationService.Translate("Termina ") + expiry.ToLocalTime().ToString("g"), 18));
        if (item.OwnedGameId.HasValue) info.Children.Add(Text("En tu biblioteca", 18));
        info.Children.Add(Text(item.ControllerSupport switch
        {
            ControllerSupport.Full => "Compatible con mando · soporte completo verificado",
            ControllerSupport.Partial => "Compatible con mando · soporte parcial verificado",
            ControllerSupport.Unsupported => "Esta copia no tiene soporte de mando confirmado",
            _ => "Compatibilidad con mando desconocida"
        }, 18));
        if (item.Offer.GetPromotionState(DateTimeOffset.UtcNow) == OfferPromotionState.Ended)
            info.Children.Add(Text("Esta oferta ha terminado.", 18));
        if (!string.IsNullOrWhiteSpace(item.SupportEvidence)) info.Children.Add(RawText(item.SupportEvidence, 15));
        if (!string.IsNullOrWhiteSpace(item.Offer.Description)) info.Children.Add(RawText(CleanStoreDescription(item.Offer.Description), 18));
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var open = StoreButton(item.Offer.Kind == GameOfferKind.Giveaway ? "Reclamar en la tienda" : "Ver oferta en la tienda", () => OpenControllerOfferUrl(item));
        open.IsEnabled = IsControllerOfferActionable(item.Offer); actions.Children.Add(open);
        if (item.OwnedGameId.HasValue)
            actions.Children.Add(StoreButton(LocalizationService.TranslateKey("OpenLinkedOfferGame"), () => OpenControllerOwnedGame(item)));
        actions.Children.Add(AsyncButton(item.IsTracked ? "Dejar de seguir" : "Seguir oferta", async () =>
        {
            await _vm.SetControllerOfferTrackedAsync(item.Offer, !item.IsTracked, _storeLifetime.Token);
            item = item with { IsTracked = !item.IsTracked };
            _storeSelectedItem = item; _storeReturnFocusKey = item.OfferKey;
            _storeItems = _storeItems.Select(old => old.OfferKey.Equals(item.OfferKey, StringComparison.OrdinalIgnoreCase)
                ? item : old with { IsTracked = _vm.ControllerOfferListings.FirstOrDefault(listing => listing.Offer.StableKey == old.OfferKey)?.IsTracked ?? old.IsTracked }).ToArray();
            UpdateControllerStoreSnapshot(_storeItems);
            RenderControllerStore();
        }));
        _storeItemButtons.Add(back);
        foreach (var action in actions.Children.OfType<Button>()) _storeItemButtons.Add(action);
        foreach (var action in actions.Children.OfType<Button>())
        {
            action.SetResourceReference(StyleProperty, "ConsoleButton");
            action.FontSize = 18;
            action.Width = 280 * LibraryTextScale;
            action.SetBinding(MaxWidthProperty, new System.Windows.Data.Binding(nameof(FrameworkElement.ActualWidth)) { Source = actions });
            action.Height = 56 * LibraryTextScale;
            action.Padding = new Thickness(12, 8, 12, 8);
            action.Margin = new Thickness(0, 0, 12, 12);
            action.BorderThickness = new Thickness(1);
            action.SetResourceReference(BorderBrushProperty, "LineBrush");
            action.HorizontalContentAlignment = HorizontalAlignment.Center;
            action.VerticalContentAlignment = VerticalAlignment.Center;
            if (action.Content is TextBlock label) label.FontSize = 18;
        }
        info.Children.Add(actions);
        var infoSurface = new Border { Child = info, Padding = new Thickness(22), Background = Brushes.Transparent };
        Grid.SetColumn(infoSurface, 1); grid.Children.Add(infoSurface); _storeContent.Children.Add(grid);
    }

    private void OpenControllerOwnedGame(ControllerStoreItem item)
    {
        if (item.OwnedGameId is not { } gameId || _vm.FindLibraryGame(gameId) is not { } game) return;
        _screen = "Biblioteca";
        _detail = game;
        _achievementPage = false;
        _focusedGame = game.Id;
        _vm.SelectLibraryGameCommand.Execute(game);
        Render();
    }

    private void OpenControllerOfferUrl(ControllerStoreItem item)
    {
        if (!IsControllerOfferActionable(item.Offer) || item.Offer.Url is not { } url
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !OfferUrlPolicy.IsTrustedOfferUrl(uri))
        { _notice.Text = LocalizationService.Translate("El enlace de esta oferta no está disponible o no es seguro."); return; }
        _openOffer(uri.AbsoluteUri);
    }

    private static bool IsControllerOfferActionable(GameOffer offer) =>
        offer.GetPromotionState(DateTimeOffset.UtcNow) is not (OfferPromotionState.Ended or OfferPromotionState.Upcoming)
        && offer.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && OfferUrlPolicy.IsTrustedOfferUrl(uri);

    private OfferArtworkImage StoreOfferImage(ControllerStoreItem item, int width, Stretch stretch)
    {
        var offer = item.Offer;
        var curatedAppId = offer.Provider.Equals("SteamStore", StringComparison.OrdinalIgnoreCase)
            && string.Equals(offer.StoreProductType, "app", StringComparison.OrdinalIgnoreCase)
                ? offer.StoreProductId
                : _storePopularity.Find(offer)?.SteamAppId;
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

    private void AddStoreTool(string label, Action action)
    {
        var iconName = label.StartsWith("Actualizando", StringComparison.OrdinalIgnoreCase) ? "Actualizar" : label;
        var button = IconButton(iconName, action);
        button.Tag = "store:tool:" + iconName;
        var localizedLabel = LocalizationService.Translate(label);
        AutomationProperties.SetName(button, localizedLabel);
        ToolTipService.SetIsEnabled(button, true);
        ToolTipService.SetToolTip(button, localizedLabel);
        button.Margin = new Thickness(0, 0, 8, 0);
        button.MinHeight = 48;
        _storeToolbarButtons.Add(button); _storeToolbarActions.Children.Add(button);
    }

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
        _storeListingReturnQuery = null; _storeListingOriginShelfKey = null; _storeListingReturnFocusKey = null;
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
        _storeListingReturnQuery = null; _storeListingOriginShelfKey = null; _storeListingReturnFocusKey = null;
        _storeSelectedItem = null;
        _storeRoute = ControllerStoreRoute.Browse;
        var first = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
        _storePreviewItem = first;
        _storeReturnShelfKey = null;
        _storeReturnFocusKey = store is null ? "store:store:all" : "store:store:" + store;
        _storeScroller.ScrollToTop();
        RenderControllerStore();
    }

    private void OpenControllerStoreListing(ControllerStoreCategory category, string? storeFilter, string rowKey, string focusKey)
    {
        _storeListingReturnQuery = _storeQuery;
        _storeListingOriginShelfKey = rowKey;
        _storeListingReturnFocusKey = focusKey;
        _storeListingReturnOffset = _storeScroller.VerticalOffset;
        _storeQuery = _storeQuery with { Category = category, Store = storeFilter ?? _storeQuery.Store, Search = "" };
        _storeShowFullListing = true;
        _storeSelectedItem = null;
        _storePreviewItem = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
        _storeReturnFocusKey = _storePreviewItem?.OfferKey ?? "store:store:all";
        _storeReturnShelfKey = null;
        _storeRoute = ControllerStoreRoute.Browse;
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
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(category, UsesModernConsolePresentation);
        panel.Children.Add(Text("Categoría", 17)); panel.Children.Add(category);
        var stores = new[]
        {
            new LocalizedOption("", LocalizationService.Translate("Todas las tiendas")),
            new LocalizedOption("Steam", "Steam"), new LocalizedOption("Epic Games Store", "Epic Games Store"),
            new LocalizedOption("GOG", "GOG"), new LocalizedOption("Humble", "Humble"),
            new LocalizedOption("Green Man Gaming", "Green Man Gaming")
        };
        var store = new ComboBox { ItemsSource = stores, DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id), SelectedValue = _storeQuery.Store ?? "", MinHeight = 52, FontSize = 18 };
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(store, UsesModernConsolePresentation);
        panel.Children.Add(Text("Tienda", 17)); panel.Children.Add(store);
        var support = new ComboBox { ItemsSource = new[] { "Todos los juegos", "Compatible con mando", "Solo soporte completo" }.Select(LocalizationService.Translate).ToArray(), SelectedIndex = (int)_storeQuery.Support, MinHeight = 52, FontSize = 18 };
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(support, UsesModernConsolePresentation);
        panel.Children.Add(Text("Compatibilidad", 17)); panel.Children.Add(support);
        var current = _storeSnapshot is null ? [] : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery);
        var mixedCurrencies = current.Where(item => item.Offer.CurrentPrice is not null).Select(item => item.Offer.CurrentPrice!.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        var sortValues = mixedCurrencies ? new[] { ControllerStoreSort.Recommended, ControllerStoreSort.DiscountDescending, ControllerStoreSort.Title } : Enum.GetValues<ControllerStoreSort>();
        var sortLabels = sortValues.Select(value => LocalizationService.Translate(value switch { ControllerStoreSort.Recommended => "Recomendados", ControllerStoreSort.DiscountDescending => "Mayor descuento", ControllerStoreSort.Title => "Título", _ => "Precio ascendente" })).ToArray();
        var sort = new ComboBox { ItemsSource = sortLabels, SelectedIndex = Math.Max(0, Array.IndexOf(sortValues, _storeQuery.Sort)), MinHeight = 52, FontSize = 18 };
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleComboBox(sort, UsesModernConsolePresentation);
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
            _storeListingReturnQuery = null; _storeListingOriginShelfKey = null; _storeListingReturnFocusKey = null;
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
        _storeListingReturnQuery = null; _storeListingOriginShelfKey = null; _storeListingReturnFocusKey = null;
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
            _storeRoute = ControllerStoreRoute.Browse; RenderControllerStore(); return;
        }
        if (_storeShowFullListing && _storeListingReturnQuery is { } returnQuery && _storeListingOriginShelfKey is not null)
        {
            _storeQuery = returnQuery;
            _storeShowFullListing = false;
            _storeSelectedItem = null;
            _storePreviewItem = null;
            _storeReturnShelfKey = _storeListingOriginShelfKey;
            _storeReturnFocusKey = _storeListingReturnFocusKey ?? "store:store:all";
            _storeListingReturnQuery = null;
            _storeListingOriginShelfKey = null;
            _storeListingReturnFocusKey = null;
            _storePendingScrollOffset = _storeListingReturnOffset;
            _storeRoute = ControllerStoreRoute.Browse;
            RenderControllerStore(); return;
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
        if (action is not (ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)) return false;
        var focused = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
        if (action == ControllerAction.Down && _storeViewAllTargets.FirstOrDefault(entry => entry.Key.IsKeyboardFocusWithin) is { Key: not null, Value: not null } shelfTarget)
        {
            shelfTarget.Value.Focus();
            BringConsoleFocusIntoView(shelfTarget.Value);
            return true;
        }
        var onStoreTab = focused is Button storeTab && (storeTab.Tag as string)?.StartsWith("store:store:", StringComparison.Ordinal) == true;
        var viewAllContext = _storeCarouselRows.FirstOrDefault(row => ReferenceEquals(row.ViewAll, focused));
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
                    (_storeStoreTabButtons.FirstOrDefault(button => button.IsEnabled) ?? _storeToolbarButtons.FirstOrDefault())?.Focus();
                    return true;
                }
                if (ReferenceEquals(carousel, _storeListingCarousel)) return true;
                if (action == ControllerAction.Down && rowIndex == _storeCarouselRows.Count - 1)
                {
                    carousel.ViewAll.Focus(); BringConsoleFocusIntoView(carousel.ViewAll);
                    return true;
                }
            }
        }
        if (viewAllContext is not null && action == ControllerAction.Up)
        {
            var rowIndex = _storeCarouselRows.IndexOf(viewAllContext);
            if (rowIndex > 0)
            {
                var previousRow = _storeCarouselRows[rowIndex - 1];
                previousRow.Cards[Math.Clamp(previousRow.SelectedIndex, 0, previousRow.Cards.Count - 1)].Focus();
            }
            else _storeStoreTabButtons.FirstOrDefault()?.Focus();
            return true;
        }
        if (index < 0) return false;
        if (onStoreTab && action is ControllerAction.Left or ControllerAction.Right)
        {
            var next = index + (action == ControllerAction.Right ? 1 : -1);
            if (next >= 0 && next < buttons.Count) { buttons[next].Focus(); BringConsoleFocusIntoView(buttons[next]); }
            else if (action == ControllerAction.Right) _storeToolbarButtons.FirstOrDefault()?.Focus();
            return true;
        }
        if (ReferenceEquals(buttons, _storeToolbarButtons) && index == 0 && action == ControllerAction.Left)
        { _storeStoreTabButtons.LastOrDefault()?.Focus(); return true; }
        if (onStoreTab && action == ControllerAction.Down)
        {
            (_storeCarouselRows.FirstOrDefault()?.Cards.FirstOrDefault() ?? _storeItemButtons.FirstOrDefault())?.Focus();
            return true;
        }
        if (onStoreTab && action == ControllerAction.Up && _modal is null) { FocusCurrentSection(); return true; }
        var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
        if (focused?.PredictFocus(direction) is FrameworkElement nextElement && IsInside(nextElement, _storeRoot))
        { nextElement.Focus(); BringConsoleFocusIntoView(nextElement); return true; }
        if (ReferenceEquals(buttons, _storeItemButtons) && action == ControllerAction.Left && index == 0)
        { _storeStoreTabButtons.FirstOrDefault()?.Focus(); return true; }
        return false;
    }

    private void RestoreControllerStoreFocus()
    {
        var key = _storeRoute == ControllerStoreRoute.Detail ? "store:detail:back" : _storeReturnFocusKey;
        FocusStore(key);
    }

    private void FocusStore(string key)
    {
        var generation = ++_storeFocusRestoreGeneration;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Ofertas" || generation != _storeFocusRestoreGeneration) return;
            var target = _storeToolbarButtons.Concat(_storeStoreTabButtons).Concat(_storeViewAllTargets.Keys).Concat(_storeItemButtons)
                .FirstOrDefault(button => Equals(button.Tag, key)
                    || _storeItemFocusKeys.TryGetValue(button, out var focusKey) && Equals(focusKey, key));
            if (target is null && _storeReturnShelfKey is { } shelfKey)
                target = _storeCarouselRows.FirstOrDefault(row => row.RowKey == shelfKey)?.Cards.FirstOrDefault();
            target ??= _storeRoute == ControllerStoreRoute.Detail ? _storeItemButtons.FirstOrDefault()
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
        ControllerStoreCategory.Tracked => "Seguimiento",
        _ => "Todas las ofertas"
    });

    private static string StoreItemFocusKey(string rowKey, string offerKey) => $"{rowKey}|{offerKey}";

    private static int StoreShelfOrder(string store) => store.Trim().ToLowerInvariant() switch
    {
        "steam" => 0,
        "epic" or "epic games store" => 1,
        "gog" or "gog.com" => 2,
        "xbox" or "microsoft store" => 3,
        "humble" or "humble store" => 4,
        "green man gaming" or "gmg" => 5,
        _ => 10
    };

    private static string StoreDiscountText(GameOffer offer) => offer.Kind == GameOfferKind.Giveaway
        ? LocalizationService.Translate("Gratis") : offer.DiscountPercent is { } value ? $"-{value}%" : LocalizationService.Translate("Oferta");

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
