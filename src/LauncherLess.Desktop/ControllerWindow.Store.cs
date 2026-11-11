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
    private readonly StackPanel _storeMenu = new() { Margin = new Thickness(0, 8, 0, 8) };
    private readonly ScrollViewer _storeMenuScroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly DockPanel _storeToolbar = new() { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _storeToolbarActions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _storeContent = new() { Margin = new Thickness(3, 8, 4, 8) };
    private readonly ScrollViewer _storeScroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false };
    private readonly List<Button> _storeMenuButtons = [];
    private readonly List<Button> _storeToolbarButtons = [];
    private readonly List<Button> _storeStoreTabButtons = [];
    private readonly List<Button> _storeItemButtons = [];
    private readonly HashSet<Button> _storeCarouselCards = [];
    private readonly Dictionary<Button, StoreCarouselContext> _storeCarouselContexts = [];
    private readonly Dictionary<Button, Button> _storeViewAllTargets = [];
    private readonly DispatcherTimer _storeExpiry = new() { Interval = TimeSpan.FromMinutes(1) };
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
    private string _storeReturnFocusKey = "store:category:Featured";
    private int _storePage, _storeColumns = 5;
    private long _storeGeneration;
    private bool _storeLoading, _storeRefreshing;
    private DateTime _storeLastSampleUtc;
    private sealed class StoreCarouselContext(ScrollViewer scroller)
    {
        public ScrollViewer Scroller { get; } = scroller;
        public List<Button> Cards { get; } = [];
    }

    private bool IsControllerStoreListing => _storeRoute == ControllerStoreRoute.Browse
        && (_storeQuery.Category != ControllerStoreCategory.Featured || !string.IsNullOrWhiteSpace(_storeQuery.Search));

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
            _storeScroller.ScrollToVerticalOffset(_storeScroller.VerticalOffset + scroll * 1100 * elapsed);
    }

    private void InitializeControllerStoreSurface()
    {
        _storePopularity = OfferPopularityCatalog.LoadBuiltIn();
        _storeCatalog = new ControllerStoreCatalogService(new OfferEditorialSelector(_storePopularity));
        _storeArtworkSearch = new SteamOfferArtworkSearch(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        _storeScroller.Content = _storeContent;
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
        _storeRoot.Children.Clear(); _storeRoot.RowDefinitions.Clear(); _storeRoot.ColumnDefinitions.Clear();
        _storeMenuScroller.Content ??= FocusOutlineViewport(_storeMenu);
        if (_storeRoot.ActualWidth >= 1000)
        {
            _storeRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(206) });
            _storeRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _storeRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(70) });
            _storeRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _storeMenuScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _storeMenuScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Grid.SetRowSpan(_storeMenuScroller, 2); _storeRoot.Children.Add(_storeMenuScroller);
            Grid.SetColumn(_storeToolbar, 1); _storeRoot.Children.Add(_storeToolbar);
            Grid.SetColumn(_storeScroller, 1); Grid.SetRow(_storeScroller, 1); _storeRoot.Children.Add(_storeScroller);
        }
        else
        {
            _storeRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(58) });
            _storeRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(62) });
            _storeRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _storeRoot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _storeMenu.Orientation = Orientation.Horizontal;
            _storeMenuScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _storeMenuScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _storeRoot.Children.Add(_storeMenuScroller);
            Grid.SetRow(_storeToolbar, 1); _storeRoot.Children.Add(_storeToolbar);
            Grid.SetRow(_storeScroller, 2); _storeRoot.Children.Add(_storeScroller);
        }
        if (_storeRoot.ActualWidth >= 1000) _storeMenu.Orientation = Orientation.Vertical;
    }

    private void StartControllerStoreExpiryTimer() => _storeExpiry.Start();
    private void StopControllerStoreExpiryTimer()
    {
        _storeExpiry.Stop();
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
        _bodyScroll.Visibility = Visibility.Collapsed; _storeRoot.Visibility = Visibility.Visible;
        _background.Source = null; _background.Opacity = .12; _scrim.Opacity = 0;
        UpdateAmbientBackground();
        _storeMenu.Children.Clear(); _storeToolbar.Children.Clear(); _storeToolbarActions.Children.Clear(); _storeContent.Children.Clear();
        _storeMenuButtons.Clear(); _storeToolbarButtons.Clear(); _storeStoreTabButtons.Clear(); _storeItemButtons.Clear();
        _storeCarouselCards.Clear(); _storeCarouselContexts.Clear(); _storeViewAllTargets.Clear();
        _storeMenu.Orientation = _storeRoot.ActualWidth >= 1000 ? Orientation.Vertical : Orientation.Horizontal;
        foreach (var category in Enum.GetValues<ControllerStoreCategory>())
        {
            var button = StoreButton(CategoryLabel(category), () => SetControllerStoreCategory(category));
            button.Margin = new Thickness(0, 3, 0, 3);
            button.Tag = "store:category:" + category;
            if (UsesModernConsolePresentation)
            {
                LauncherLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(button, true);
                var selected = category == _storeQuery.Category;
                button.Background = Brushes.Transparent;
                button.BorderThickness = new Thickness(0);
                button.BorderBrush = Brushes.Transparent;
                button.SetResourceReference(ForegroundProperty, selected ? "AccentBrush" : "TextBrush");
            }
            else button.SetResourceReference(StyleProperty, category == _storeQuery.Category ? "PrimaryButton" : "NavigationButton");
            button.MinWidth = _storeRoot.ActualWidth >= 1000 ? 174 : 148;
            _storeMenuButtons.Add(button); _storeMenu.Children.Add(button);
        }
        var heading = new TextBlock { Text = LocalizationService.Translate("Ofertas"), FontSize = 28, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 18, 0) };
        DockPanel.SetDock(_storeToolbarActions, Dock.Right);
        _storeToolbar.Children.Add(_storeToolbarActions);
        _storeToolbar.Children.Add(heading);
        AddStoreTool("Buscar", SearchControllerStore);
        AddStoreTool("Filtros", ShowControllerStoreFilters);
        AddStoreTool(_storeRefreshing ? "Actualizando…" : "Actualizar", () => _ = Safe(RefreshControllerStoreAsync));
        var snapshot = _storeSnapshot;
        if (_storeLoading && snapshot is null) { _storeContent.Children.Add(Text("Cargando ofertas guardadas…", 24)); FocusStore("store:category:" + _storeQuery.Category); return; }
        if (snapshot is null) { _storeContent.Children.Add(Text("No se ha podido leer el catálogo de ofertas.", 24)); _storeContent.Children.Add(StoreButton("Reintentar", () => _ = Safe(LoadControllerStoreAsync))); return; }
        if (snapshot.IsPartial || snapshot.IsStale)
            _storeContent.Children.Add(Text(snapshot.IsPartial ? "Catálogo incompleto · algunas tiendas aún no han terminado de actualizar." : "Mostrando ofertas guardadas · comprueba el precio en la tienda.", 17));
        // Feed counts remain available on desktop; console keeps the catalogue unobstructed.
        if (_storeRoute == ControllerStoreRoute.Detail && _storeSelectedItem is not null)
        {
            RenderControllerStoreDetail(_storeSelectedItem); RestoreControllerStoreFocus(); return;
        }
        AddControllerStoreStoreTabs(snapshot);
        if (_storeQuery.Category == ControllerStoreCategory.Featured && string.IsNullOrWhiteSpace(_storeQuery.Search))
            RenderControllerStoreHome(snapshot);
        else RenderControllerStoreListing(snapshot);
        RestoreControllerStoreFocus();
    }

    private void AddControllerStoreStoreTabs(ControllerStoreSnapshot snapshot)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        AddTab(LocalizationService.Translate("Todas las tiendas"), null);
        foreach (var store in snapshot.All.Select(item => item.Offer.Store.Trim())
            .Where(store => store.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(StoreShelfOrder)
            .ThenBy(store => store, StringComparer.CurrentCultureIgnoreCase))
            AddTab(store, store);
        _storeContent.Children.Add(row);

        void AddTab(string label, string? store)
        {
            var button = StoreButton(label, () => SetControllerStoreFilter(store));
            button.Tag = store is null ? "store:store:all" : "store:store:" + store;
            button.Margin = new Thickness(2, 2, 7, 2);
            button.MinWidth = Math.Max(112, 112 * LibraryTextScale);
            var selected = store is null
                ? string.IsNullOrWhiteSpace(_storeQuery.Store)
                : !string.IsNullOrWhiteSpace(_storeQuery.Store)
                    && store.Contains(_storeQuery.Store, StringComparison.OrdinalIgnoreCase);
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
            row.Children.Add(button);
        }
    }

    private void RenderControllerStoreHome(ControllerStoreSnapshot snapshot)
    {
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
        var visibleOfferKeys = featuredItems.Select(item => item.OfferKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (featuredItems.Count > 0)
        {
            if (!visibleOfferKeys.Contains(_storeReturnFocusKey)
                && !_storeReturnFocusKey.StartsWith("store:category:", StringComparison.Ordinal)
                && !_storeReturnFocusKey.StartsWith("store:tool:", StringComparison.Ordinal))
                _storeReturnFocusKey = featuredItems[0].OfferKey;
            AddControllerStoreShelf("Ofertas del momento", featuredItems, ControllerStoreCategory.Featured);
        }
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
        var allOffers = ControllerStoreCatalogService.Query(snapshot, _storeQuery with { Category = ControllerStoreCategory.All });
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
        var header = new DockPanel { Margin = new Thickness(0, 22, 0, 5) };
        var all = StoreButton("Ver todas", () =>
        {
            if (storeFilter is null) SetControllerStoreCategory(category);
            else SetControllerStoreFilter(storeFilter);
        });
        all.Tag = storeFilter is null ? "store:view-all:" + category : "store:view-all:store:" + storeFilter;
        DockPanel.SetDock(all, Dock.Right); header.Children.Add(all); _storeContent.Children.Add(header);
        header.Children.Add(Text(title, 24));
        var availableWidth = Math.Max(420, _storeRoot.ActualWidth - (_storeRoot.ActualWidth >= 1000 ? 250 : 32));
        var cardWidth = Math.Clamp(Math.Min(205 * LibraryTextScale, availableWidth / 5.2), 152, 220);
        var cardHeight = cardWidth * 1.5;
        var cards = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var scroller = new ScrollViewer
        {
            Height = cardHeight * 1.08 + 28,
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

        var context = new StoreCarouselContext(scroller);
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
            card.GotKeyboardFocus += (_, _) => FocusControllerStoreCarouselCard(context, card);
            card.LostKeyboardFocus += (_, e) =>
            {
                if (e.NewFocus is Button next && _storeCarouselContexts.TryGetValue(next, out var nextContext)
                    && ReferenceEquals(context, nextContext)) return;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (!context.Cards.Any(candidate => candidate.IsKeyboardFocusWithin))
                        SetControllerStoreCarouselSelection(context, null);
                }));
            };
            if (!_storeViewAllTargets.ContainsKey(all)) _storeViewAllTargets.Add(all, card);
        }
    }

    private void RenderControllerStoreListing(ControllerStoreSnapshot snapshot)
    {
        var results = ControllerStoreCatalogService.Query(snapshot, _storeQuery);
        var availableWidth = Math.Max(420, _storeRoot.ActualWidth - (_storeRoot.ActualWidth >= 1000 ? 250 : 32));
        _storeColumns = Math.Clamp((int)(availableWidth / (216 * LibraryTextScale)), 2, 6);
        _storeContent.Children.Add(Text(string.IsNullOrWhiteSpace(_storeQuery.Store)
            ? CategoryLabel(_storeQuery.Category)
            : _storeQuery.Store, 27));
        if (!string.IsNullOrWhiteSpace(_storeQuery.Search))
            _storeContent.Children.Add(RawText(LocalizationService.Format("Resultados para «{0}»", _storeQuery.Search), 18));
        if (results.Count == 0)
        {
            var empty = _storeQuery.Category == ControllerStoreCategory.Tracked ? "No hay ofertas vigentes en esta lista de seguimiento." : "No hay ofertas que coincidan con estos filtros.";
            _storeContent.Children.Add(Text(empty, 22)); _storeContent.Children.Add(StoreButton("Limpiar filtros", ClearControllerStoreFilters)); return;
        }
        var pageSize = Math.Max(4, _storeColumns * 2);
        _storePage = Math.Clamp(_storePage, 0, (results.Count - 1) / pageSize);
        var grid = new UniformGrid { Columns = _storeColumns, Margin = new Thickness(0, 8, 0, 14) };
        var cardWidth = Math.Max(150, (_storeRoot.ActualWidth - (_storeRoot.ActualWidth >= 1000 ? 250 : 36) - 16 * (_storeColumns - 1)) / _storeColumns);
        foreach (var item in results.Skip(_storePage * pageSize).Take(pageSize)) grid.Children.Add(CreateControllerStoreCard(item, cardWidth));
        _storeContent.Children.Add(grid);
        var paging = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 8, 4) };
        var previous = IconButton("Página anterior", () => ChangeControllerStorePage(-1));
        previous.Tag = "store:page:previous"; previous.IsEnabled = _storePage > 0;
        paging.Children.Add(previous);
        var pageCount = (results.Count + pageSize - 1) / pageSize;
        var pageLabel = new TextBlock { Text = $"{_storePage + 1}/{pageCount}", FontSize = 19,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 18, 0) };
        AutomationProperties.SetName(pageLabel, LocalizationService.Format("Página {0} / {1} · {2} ofertas", _storePage + 1, pageCount, results.Count));
        paging.Children.Add(pageLabel);
        var next = IconButton("Página siguiente", () => ChangeControllerStorePage(1));
        next.Tag = "store:page:next"; next.IsEnabled = _storePage + 1 < pageCount;
        paging.Children.Add(next);
        _storeContent.Children.Add(paging);
    }

    private bool ChangeControllerStorePage(int delta, int row = 0, bool fromEdge = false)
    {
        if (!IsControllerStoreListing || _storeSnapshot is null) return false;
        var results = ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery);
        var pageSize = Math.Max(4, _storeColumns * 2);
        var targetPage = _storePage + delta;
        if (targetPage < 0 || targetPage * pageSize >= results.Count) return false;
        _storePage = targetPage;
        var column = fromEdge && delta < 0 ? _storeColumns - 1 : 0;
        var targetIndex = Math.Min(results.Count - 1, _storePage * pageSize + row * _storeColumns + column);
        _storeReturnFocusKey = results[targetIndex].OfferKey;
        _storeScroller.ScrollToTop();
        RenderControllerStore();
        return true;
    }

    private Button CreateControllerStoreCard(ControllerStoreItem item, double width = 220)
    {
        var price = item.Offer.CardPriceLabel;
        var oldPrice = item.Offer.OriginalPrice?.ToDisplayString();
        var status = new List<string>();
        if (item.OwnedGameId.HasValue) status.Add(LocalizationService.Translate("En tu biblioteca"));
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
        button.Height = width * 1.5;
        button.MinHeight = button.Height;
        button.Padding = new Thickness(0);
        button.BorderThickness = new Thickness(0);
        button.BorderBrush = Brushes.Transparent;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(button, accessibleName);

        var art = new Grid { ClipToBounds = true };
        art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
        art.Children.Add(StorePlaceholder(item.Offer.Title, 34));
        art.Children.Add(StoreOfferImage(item, 640, Stretch.UniformToFill));

        var band = new Border { Padding = new Thickness(9, 7, 9, 7), VerticalAlignment = VerticalAlignment.Bottom };
        band.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var storePlatform = new Grid();
        storePlatform.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        storePlatform.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var platformText = new TextBlock
        {
            Text = StorePlatformLabel(item.Offer),
            FontSize = Math.Clamp(12 * LibraryTextScale, 11, 14),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        platformText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        ToolTipService.SetToolTip(platformText, item.Offer.StoreAndPlatformLabel);
        storePlatform.Children.Add(platformText);
        var discount = new TextBlock
        {
            Text = StoreDiscountText(item.Offer),
            FontSize = Math.Clamp(14 * LibraryTextScale, 12, 16),
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(5, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        discount.SetResourceReference(TextBlock.ForegroundProperty, "OfferDiscountBrush");
        Grid.SetColumn(discount, 1);
        storePlatform.Children.Add(discount);
        content.Children.Add(storePlatform);

        var priceRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        priceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        priceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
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
                MaxWidth = Math.Clamp(width * .48, 70, 105),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextDecorations = TextDecorations.Strikethrough,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            oldPriceText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Grid.SetColumn(oldPriceText, 1);
            priceRow.Children.Add(oldPriceText);
        }
        Grid.SetRow(priceRow, 1);
        content.Children.Add(priceRow);
        band.Child = content;
        art.Children.Add(band);

        button.Content = art;
        button.GotKeyboardFocus += (_, _) => _storeReturnFocusKey = item.OfferKey;
        _storeItemButtons.Add(button); return button;
    }

    private void FocusControllerStoreCarouselCard(StoreCarouselContext context, Button selected)
    {
        SetControllerStoreCarouselSelection(context, selected);
        BringConsoleFocusIntoView(selected);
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
            AnimateCover(card, index == selectedIndex ? selectedScale : 1, offset);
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

    private void SetStoreBannerImage(Image image, string? wideSource, string? coverSource)
    {
        var hasWide = !string.IsNullOrWhiteSpace(wideSource);
        var usableCover = !string.IsNullOrWhiteSpace(coverSource)
            && !string.Equals(wideSource, coverSource, StringComparison.OrdinalIgnoreCase) ? coverSource : null;
        image.Stretch = hasWide ? Stretch.UniformToFill : Stretch.Uniform;
        var initialSource = hasWide ? wideSource : usableCover;
        var initialImage = initialSource is null
            ? null
            : _images.Convert(initialSource, typeof(ImageSource), 1280, System.Globalization.CultureInfo.CurrentCulture) as ImageSource;
        if (initialImage is null && hasWide)
        {
            hasWide = false;
            image.Stretch = Stretch.Uniform;
            initialImage = usableCover is null
                ? null
                : _images.Convert(usableCover, typeof(ImageSource), 1280, System.Globalization.CultureInfo.CurrentCulture) as ImageSource;
        }
        image.Source = initialImage;
        var fallbackUsed = !hasWide;
        image.ImageFailed += (_, _) =>
        {
            if (fallbackUsed)
            {
                image.Source = null;
                return;
            }
            fallbackUsed = true;
            image.Stretch = Stretch.Uniform;
            image.Source = usableCover is null
                ? null
                : _images.Convert(usableCover, typeof(ImageSource), 1280, System.Globalization.CultureInfo.CurrentCulture) as ImageSource;
        };
    }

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
        _storeQuery = _storeQuery with { Category = category, Search = "" }; _storePage = 0;
        _storeReturnFocusKey = "store:category:" + category; _storeSelectedItem = null;
        _storeRoute = ControllerStoreRoute.Browse; _storeScroller.ScrollToTop(); RenderControllerStore();
    }

    private void SetControllerStoreFilter(string? store)
    {
        _storeQuery = _storeQuery with
        {
            Category = store is null ? ControllerStoreCategory.Featured : ControllerStoreCategory.All,
            Store = store,
            Search = ""
        };
        _storePage = 0;
        _storeSelectedItem = null;
        _storeRoute = ControllerStoreRoute.Browse;
        var first = _storeSnapshot is null ? null : ControllerStoreCatalogService.Query(_storeSnapshot, _storeQuery).FirstOrDefault();
        _storeReturnFocusKey = first?.OfferKey ?? (store is null ? "store:store:all" : "store:store:" + store);
        _storeScroller.ScrollToTop();
        RenderControllerStore();
    }

    private void SearchControllerStore() => OpenInlineSearch(offers: true);

    private void ShowControllerStoreFilters()
    {
        var panel = new StackPanel(); panel.Children.Add(Text("Filtros de ofertas", 28));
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
            _storeQuery = _storeQuery with { Store = string.IsNullOrEmpty(selectedStore) ? null : selectedStore,
                Support = (ControllerStoreSupportFilter)Math.Clamp(support.SelectedIndex, 0, 2),
                Sort = sortValues[Math.Clamp(sort.SelectedIndex, 0, sortValues.Length - 1)] };
            _storePage = 0; Dismiss(); RenderControllerStore();
        }));
        panel.Children.Add(StoreButton("Limpiar filtros", () => { ClearControllerStoreFilters(); Dismiss(); }));
        ShowModal(panel);
    }

    private void ClearControllerStoreFilters()
    {
        _storeQuery = _storeQuery with { Search = "", Store = null, Support = ControllerStoreSupportFilter.Any, Sort = ControllerStoreSort.Recommended };
        _storePage = 0; RenderControllerStore();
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
        _storeReturnFocusKey = item.OfferKey; _storeSelectedItem = item;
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
        var buttons = focused is not null && IsInside(focused, _storeMenu) ? _storeMenuButtons
            : focused is not null && IsInside(focused, _storeToolbar) ? _storeToolbarButtons
            : onStoreTab ? _storeStoreTabButtons : _storeItemButtons;
        var index = buttons.FindIndex(button => button.IsKeyboardFocusWithin);
        if (focused is Button carouselCard && _storeCarouselContexts.TryGetValue(carouselCard, out var carousel)
            && action is ControllerAction.Left or ControllerAction.Right)
        {
            var cardIndex = carousel.Cards.IndexOf(carouselCard);
            var nextIndex = cardIndex + (action == ControllerAction.Right ? 1 : -1);
            if (nextIndex >= 0 && nextIndex < carousel.Cards.Count)
            {
                var nextCard = carousel.Cards[nextIndex];
                nextCard.Focus();
                BringConsoleFocusIntoView(nextCard);
            }
            return true;
        }
        if (index >= 0 && ReferenceEquals(buttons, _storeItemButtons) && IsControllerStoreListing
            && action is ControllerAction.Left or ControllerAction.Right)
        {
            var column = index % _storeColumns;
            var row = index / _storeColumns;
            if (action == ControllerAction.Right && (column == _storeColumns - 1 || index == buttons.Count - 1)
                && ChangeControllerStorePage(1, row, true)) return true;
            if (action == ControllerAction.Left && column == 0 && ChangeControllerStorePage(-1, row, true)) return true;
        }
        if (index < 0) return false;
        if (ReferenceEquals(buttons, _storeMenuButtons) && action is ControllerAction.Up or ControllerAction.Down)
        {
            if (action == ControllerAction.Up && index == 0 && _modal is null) { FocusCurrentSection(); return true; }
            var next = Math.Clamp(index + (action == ControllerAction.Down ? 1 : -1), 0, buttons.Count - 1); buttons[next].Focus(); return true;
        }
        if (ReferenceEquals(buttons, _storeMenuButtons) && action == ControllerAction.Right)
        { (_storeItemButtons.FirstOrDefault() ?? _storeToolbarButtons.FirstOrDefault())?.Focus(); return true; }
        var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
        if (focused?.PredictFocus(direction) is FrameworkElement nextElement && IsInside(nextElement, _storeRoot))
        { nextElement.Focus(); BringConsoleFocusIntoView(nextElement); return true; }
        if (action == ControllerAction.Up && _modal is null && ReferenceEquals(buttons, _storeMenuButtons)) { FocusCurrentSection(); return true; }
        if (ReferenceEquals(buttons, _storeItemButtons) && action == ControllerAction.Left && index == 0)
        { _storeMenuButtons.FirstOrDefault()?.Focus(); return true; }
        return false;
    }

    private void RestoreControllerStoreFocus()
    {
        var key = _storeRoute == ControllerStoreRoute.Detail ? "store:detail:back" : _storeReturnFocusKey;
        FocusStore(key);
    }

    private void FocusStore(string key)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Ofertas") return;
            var target = _storeMenuButtons.Concat(_storeToolbarButtons).Concat(_storeStoreTabButtons).Concat(_storeItemButtons)
                .FirstOrDefault(button => Equals(button.Tag, key));
            target ??= _storeRoute == ControllerStoreRoute.Detail ? _storeItemButtons.FirstOrDefault() : _storeMenuButtons.FirstOrDefault();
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
