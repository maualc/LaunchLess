using LaunchLess.Desktop;
using LaunchLess.Desktop.ViewModels;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Input;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;

internal static partial class Program
{
    private static async Task RunSearchInteractionChecksAsync(MainWindow window, MainViewModel vm, bool offersOnly = false)
    {
        if (vm.Games.Count != 1201) throw new Exception("La carga inicial no terminó");
        var offers = Enumerable.Range(0, 5000).Select(index => new GameOffer(
            "SteamStore", index.ToString(), "Stress Game " + (index % 1200 + 2), GameOfferKind.Discount,
            OfferProductKind.Game, "Steam", "ES", new OfferMoney(100, "EUR", 2), new OfferMoney(200, "EUR", 2),
            50, "https://store.steampowered.com/", null, null, null, null, null, "Fixture", null, DateTimeOffset.UtcNow)).ToArray();
        var offerClock = Stopwatch.StartNew();
        vm.ApplyOffersFeed(new OfferFeedSnapshot(offers, DateTimeOffset.UtcNow, false, "Fixture"));
        offerClock.Stop();
        Check(vm.OfferListings.Count == 5000 && vm.OfferListings.All(listing => listing.LinkedGameId is >= 2 and <= 1201),
            "El índice vincula 5000 ofertas con la biblioteca completa");
        Console.WriteLine($"Offer matching (5000 offers / 1201 games): {offerClock.Elapsed.TotalMilliseconds:F0} ms.");
        Check(offerClock.Elapsed < TimeSpan.FromSeconds(3), "El catálogo grande evita recorrer toda la biblioteca por cada oferta");
        var profile = vm.Profile;
        var collectionChanges = 0;
        vm.CollectionFilters.CollectionChanged += (_, _) => collectionChanges++;
        var input = (TextBox)window.FindName("LibrarySearchInput");
        var clock = Stopwatch.StartNew();
        var previous = clock.Elapsed;
        var longest = TimeSpan.Zero;
        var phase = "typing";
        var slowestPhase = phase;
        var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) => { var now = clock.Elapsed; if (now - previous > longest) { longest = now - previous; slowestPhase = phase; } previous = now; };
        timer.Start();
        try
        {
            phase = "offer search";
            var offerInput = (TextBox)window.FindName("OfferSearchInput");
            var offerTab = (TabItem)window.FindName("OffersTab");
            offerTab.IsSelected = true;
            await WaitUntilAsync(() => Task.FromResult(vm.FilteredOfferCount == 5000), TimeSpan.FromSeconds(5));
            var storeSelector = (ComboBox)window.FindName("OfferStoreSelector");
            var currencySelector = (ComboBox)window.FindName("OfferCurrencySelector");
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check(storeSelector.SelectedItem is LocalizedOption { Id: "all" },
                "La primera visita a Ofertas selecciona Todas las tiendas");
            var previousLanguage = LocalizationService.CurrentCode;
            try
            {
                foreach (var language in new[] { "en-US", "es-ES" })
                {
                    vm.SelectedOfferStore = "gog";
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Check(storeSelector.SelectedItem is LocalizedOption { Id: "gog" }, "El selector aplica una tienda concreta");
                    LocalizationService.SetLanguage(language);
                    vm.RefreshLocalizedPresentation();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Check(vm.SelectedOfferStore == "gog" && storeSelector.SelectedItem is LocalizedOption { Id: "gog" },
                        "Traducir los filtros conserva la tienda seleccionada");
                    Check(vm.OfferStoreFilters[0].Label == LocalizationService.Translate("Todas las tiendas"),
                        "Todas las tiendas muestra su etiqueta traducida");
                    Check(currencySelector.SelectedValue as string == vm.SelectedOfferCountry
                        && currencySelector.SelectedItem is OfferCountry market && market.Label.StartsWith(market.Currency, StringComparison.Ordinal),
                        "El filtro de Escritorio muestra la divisa del mercado y conserva la selección al cambiar el idioma");
                }
            }
            finally
            {
                LocalizationService.SetLanguage(previousLanguage);
                vm.RefreshLocalizedPresentation();
                vm.SelectedOfferStore = "all";
                await WaitUntilAsync(() => Task.FromResult(vm.FilteredOfferCount == 5000), TimeSpan.FromSeconds(5));
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
            var featured = vm.SelectedFeaturedOffer;
            var editorialChanges = 0;
            vm.FeaturedOfferListings.CollectionChanged += (_, _) => editorialChanges++;
            var pageChanges = 0;
            vm.VisibleOfferListings.CollectionChanged += (_, _) => pageChanges++;
            var longestSetter = TimeSpan.Zero;
            const string offerQuery = "Stress Game 1200";
            for (var length = 1; length <= offerQuery.Length; length++)
            {
                var setterClock = Stopwatch.StartNew();
                offerInput.SetCurrentValue(TextBox.TextProperty, offerQuery[..length]);
                if (setterClock.Elapsed > longestSetter) longestSetter = setterClock.Elapsed;
                await Task.Delay(10);
            }
            await WaitUntilAsync(() => Task.FromResult(vm.FilteredOfferCount == 4), TimeSpan.FromSeconds(5));
            Check(vm.VisibleOfferListings.Count == 4 && vm.VisibleOfferListings.All(item => item.Offer.Title == offerQuery),
                "La búsqueda de ofertas publica solo los resultados de la última consulta");
            Check(editorialChanges == 0 && ReferenceEquals(featured, vm.SelectedFeaturedOffer),
                "Escribir en Ofertas conserva las tarjetas editoriales sin reconstruirlas");
            Check(pageChanges == 1, "La página de resultados de Ofertas se reemplaza en una sola notificación");
            Check(longestSetter < TimeSpan.FromMilliseconds(100), "Escribir en Ofertas no filtra el catálogo en el hilo de entrada");
            offerInput.SetCurrentValue(TextBox.TextProperty, "does not exist");
            await Task.Delay(210);
            offerInput.Clear();
            await WaitUntilAsync(() => Task.FromResult(vm.FilteredOfferCount == 5000), TimeSpan.FromSeconds(5));
            await Task.Delay(250);
            Check(vm.FilteredOfferCount == 5000 && vm.VisibleOfferListings.Count == 50,
                "Borrar la consulta descarta búsquedas anteriores y restaura la primera página");
            vm.NextOfferPageCommand.Execute(null);
            Check(vm.VisibleOfferListings.Count == 50 && vm.OfferPageLabel.Contains("100"), "La paginación conserva el total calculado");
            vm.SelectedOfferStore = "gog";
            await WaitUntilAsync(() => Task.FromResult(vm.FilteredOfferCount == 0), TimeSpan.FromSeconds(5));
            Check(!vm.HasVisibleOffers, "El filtro de tienda se aplica al catálogo de búsqueda");
            vm.SelectedOfferStore = "all";
            await WaitUntilAsync(() => Task.FromResult(vm.FilteredOfferCount == 5000), TimeSpan.FromSeconds(5));
            vm.SelectedPageIndex = 0;
            Console.WriteLine($"Offers search (5000 listings): longest input setter {longestSetter.TotalMilliseconds:F1} ms; one page reset; no editorial rebuilds.");
            if (offersOnly) return;
            phase = "typing";
            const string query = "Stress Game 1200";
            for (var repeat = 0; repeat < 4; repeat++)
            {
                for (var length = 0; length <= query.Length; length++)
                {
                    input.SetCurrentValue(TextBox.TextProperty, query[..length]);
                    await Task.Delay(20);
                }
                await Task.Delay(300);
                if (vm.Games.Count != 1 || vm.Games[0].Title != query || !vm.IsLibraryHome)
                    throw new Exception("La búsqueda muestra resultados antiguos o cambia de pantalla");
                for (var length = query.Length; length >= 0; length--)
                {
                    input.SetCurrentValue(TextBox.TextProperty, query[..length]);
                    await Task.Delay(20);
                }
                await Task.Delay(300);
                if (vm.Games.Count != 1201 || vm.GalleryRows.Sum(row => row.Games.Count) != 1201) throw new Exception("Borrar la búsqueda no restaura todas las filas de la biblioteca");
            }
            if (!ReferenceEquals(profile, vm.Profile) || collectionChanges != 0)
                throw new Exception("Escribir provoca una recarga del perfil o de los filtros");
            phase = "collection selection";
            vm.SelectedCollection = "A, B";
            await Task.Delay(300);
            if (vm.Games.Count != 1 || vm.Games[0].Id != 1) throw new Exception("Filtro de colección con coma incorrecto");
            vm.SelectedCollection = null!;
            if (vm.SelectedCollection != "A, B") throw new Exception("La selección transitoria nula provoca otra carga");
            foreach (var (filter, store) in new[] { (MainViewModel.GogSourceFilter, "GOG"), (MainViewModel.RockstarSourceFilter, "Rockstar") })
            {
                vm.SelectedCollection = filter; await Task.Delay(300);
                if (vm.Games.Count != 1 || vm.Games.Any(game => game.Copies.All(copy => copy.Store != store))) throw new Exception($"Filtro {store} incorrecto");
            }
            vm.SelectedCollection = "Todas las colecciones";
            await Task.Delay(300);
            phase = "virtualized gallery rows";
            Check(vm.GalleryRows.Sum(row => row.Games.Count) == vm.Games.Count
                && vm.GalleryRows.All(row => row.Games.Count is > 0 && row.Games.Count <= vm.GalleryColumns),
                "La galería presenta todos los juegos en filas limitadas al ancho disponible");
            phase = "concurrent refresh";
            var collectionFilterCount = vm.CollectionFilters.Count;
            await Task.WhenAll(vm.RefreshAsync(), vm.RefreshAsync());
            if (vm.IsLoading || vm.Games.Count != 1201 || vm.CollectionFilters.Count != collectionFilterCount)
                throw new Exception($"Las recargas simultáneas dejan resultados o filtros inconsistentes: loading={vm.IsLoading}, games={vm.Games.Count}, filters={vm.CollectionFilters.Count}");
            phase = "source filters";
            vm.SelectedCollection = MainViewModel.SteamSourceFilter;
            await Task.Delay(300);
            if (vm.Games.Count != 2 || vm.Games.Any(game => !game.Copies.Any(copy => copy.Store == "Steam")))
                throw new Exception("El filtro Steam no usa las copias del juego");
            vm.SelectedCollection = MainViewModel.EpicSourceFilter;
            await Task.Delay(300);
            if (vm.Games.Count != 2 || vm.Games.Any(game => !game.Copies.Any(copy => copy.Store == "Epic")))
                throw new Exception("El filtro Epic no incluye juegos con varias copias");
            vm.SelectedCollection = "Todas las colecciones";
            await Task.Delay(300);
            phase = "window resize and wheel routing";
            window.Width = 1080; window.Height = 700;
            var pageScroll = window.LibraryHomeScroll;
            var recentScroll = (ScrollViewer)window.FindName("RecentGamesScroll");
            pageScroll.ScrollToTop();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            recentScroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (pageScroll.VerticalOffset <= 0) throw new Exception("La rueda sobre Recientes no desplaza la biblioteca");
        }
        finally { timer.Stop(); }
        Console.WriteLine($"PASS: WPF typing/deleting, 1201 games, profile unchanged during search, collection binding, virtualized rows, concurrent refresh, Steam/Epic filters and wheel routing. Longest input heartbeat gap: {longest.TotalMilliseconds:F0} ms ({slowestPhase}).");
        if (longest > TimeSpan.FromSeconds(1.5)) throw new Exception("El hilo de entrada permanece bloqueado demasiado tiempo");
    }

    private static async Task CheckOfferWishlistAsync(MainWindow window, MainViewModel vm, TemporaryLibrary library)
    {
        await vm.EnsureOffersLoadedAsync(CancellationToken.None);
        ((TabItem)window.FindName("OffersTab")).IsSelected = true;
        window.Width = 1080;
        window.Height = 700;
        var categoryFilter = (ComboBox)window.FindName("OffersKindFilter");
        var wishlistButton = (Button)window.FindName("OfferWishlistButton");
        var offerSearch = (TextBox)window.FindName("OfferSearchInput");
        window.UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        categoryFilter.ApplyTemplate();
        var popup = (Popup)categoryFilter.Template.FindName("PART_Popup", categoryFilter);
        Check(!popup.IsOpen && wishlistButton.IsVisible && offerSearch.ActualWidth >= 65,
            "La barra compacta mantiene búsqueda y deseados visibles y las categorías se inician cerradas");
        categoryFilter.IsDropDownOpen = true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(popup.IsOpen && popup.Child.RenderSize.Width >= 290 && categoryFilter.Items.Count == vm.OfferKindFilters.Count,
            "Categorías despliega el panel con los filtros de LaunchLess al abrirlo");
        categoryFilter.IsDropDownOpen = false;

        var now = DateTimeOffset.UtcNow;
        var discounted = EditorialDiscount("Portal 2", 75, now, "SteamStore", "app:620", "620", "Steam",
            url: "https://store.steampowered.com/app/620/", end: now.AddDays(2), currentPrice: new OfferMoney(199, "EUR", 2))
            with { ImageUrl = null };
        var saved = EditorialDiscount("Terraria", 50, now, "SteamStore", "app:105600", "105600", "Steam",
            url: "https://store.steampowered.com/app/105600/", end: now.AddDays(-1))
            with { ImageUrl = null };
        vm.ApplyOffersFeed(new OfferFeedSnapshot([discounted], now, false, "Fixture"));
        var listing = vm.OfferListings.Single();
        vm.ToggleOfferTrackedCommand.Execute(listing);
        await WaitUntilAsync(() => Task.FromResult(vm.OfferWishlistCount == 1), TimeSpan.FromSeconds(5));
        await vm.SetOfferTrackingAsync(saved, true);
        wishlistButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var wishlist = (ListBox)window.FindName("OfferWishlistList");
        Check(vm.IsOfferWishlistOpen && !offerSearch.IsVisible && wishlist.IsVisible && wishlist.Items.Count == 2,
            "El botón navega a la página propia donde aparecen los juegos guardados");
        Check(vm.VisibleOfferWishlist.Single(entry => entry.Offer.Title == saved.Title) is { CurrentListing: null, DiscountPercent: 0, CanOpen: true },
            "Un artículo sin oferta activa conserva su ficha y queda sin precio ni descuento caducado");
        Check(listing.IsTracked, "La estrella y la lista comparten el seguimiento guardado");

        vm.OfferWishlistSort = "discount";
        Check(vm.VisibleOfferWishlist[0].Offer.Title == discounted.Title, "La lista se puede ordenar por porcentaje de descuento");
        vm.OfferWishlistFilter = "discounted";
        Check(vm.VisibleOfferWishlist.Count == 1 && vm.OfferWishlistCount == 2,
            "El filtro de descuento solo cambia los resultados visibles");
        vm.OfferWishlistFilter = "all";
        var wishlistSearch = (TextBox)window.FindName("OfferWishlistSearchInput");
        wishlistSearch.SetCurrentValue(TextBox.TextProperty, "terraria");
        Check(vm.VisibleOfferWishlist.Single().Offer.Title == saved.Title, "La búsqueda de deseados encuentra sus propios artículos");
        var clearSearch = (Button)wishlistSearch.Template.FindName("Clear", wishlistSearch);
        clearSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(vm.VisibleOfferWishlist.Count == 2, "Limpiar la búsqueda restaura los artículos guardados");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var remove = Descendants(wishlist).OfType<Button>().First(button => button.DataContext is OfferWishlistEntry entry
            && entry.Offer.Title == saved.Title && AutomationProperties.GetName(button) == LocalizationService.TranslateKey("OfferWishlistRemove"));
        remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUntilAsync(() => Task.FromResult(vm.OfferWishlistCount == 1), TimeSpan.FromSeconds(5));
        Check((await library.Store.GetTrackedOffersAsync()).Single().Title == discounted.Title,
            "Quitar un juego desde la página elimina su seguimiento de la biblioteca");
        var back = Descendants(window).OfType<Button>().Single(button => button.IsVisible
            && AutomationProperties.GetName(button) == LocalizationService.TranslateKey("OfferWishlistBack"));
        back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!vm.IsOfferWishlistOpen && offerSearch.IsVisible && wishlistButton.IsVisible,
            "Volver a Ofertas recupera la barra y el catálogo");
        Console.WriteLine("PASS: desktop offers toolbar and wishlist.");
    }

    private static async Task CheckFeaturedOffersAsync(MainWindow window, MainViewModel vm)
    {
        await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Images, MediaContentPolicy.Disabled);
        var now = DateTimeOffset.UtcNow;
        var first = EditorialDiscount("Red Dead Redemption 2", 75, now, "SteamStore", "app:1174180", "1174180", "Steam",
            url: "https://store.steampowered.com/app/1174180/") with { ImageUrl = null };
        var second = EditorialDiscount("Portal 2", 65, now, "SteamStore", "app:620", "620", "Steam",
            url: "https://store.steampowered.com/app/620/") with { ImageUrl = null };
        var stale = now.AddDays(-8);
        vm.ApplyOffersFeed(new OfferFeedSnapshot([first, second], stale, true, "Fixture",
            SourceFetchedAtUtc: new Dictionary<string, DateTimeOffset> { ["SteamStore"] = stale }));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var emptyState = (StackPanel)window.FindName("OffersFeaturedEmptyState");
        Check(emptyState.IsVisible && vm.FeaturedOffersNotice == LocalizationService.TranslateKey("OfferFeaturedStale")
            && Descendants(emptyState).OfType<Button>().Any(button => ReferenceEquals(button.Command, vm.RefreshOffersCommand)),
            "Un catálogo antiguo mantiene visible la sección con el aviso y la acción de actualizar");

        vm.ApplyOffersFeed(new OfferFeedSnapshot([first, second], now, false, "Fixture"));
        vm.SelectedFeaturedOffer = vm.FeaturedOfferListings.Single(item => item.Offer == first);
        var carousel = (StackPanel)window.FindName("OffersFeaturedCarousel");
        var viewport = (Grid)window.FindName("OffersHero");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(carousel.IsVisible && !emptyState.IsVisible && viewport.ColumnDefinitions[2].ActualWidth >= 220,
            "El carrusel conserva el panel lateral en el ancho mínimo");
        var storeLogo = (System.Windows.Shapes.Path)window.FindName("FeaturedStoreLogo");
        Check(storeLogo.IsVisible && storeLogo.Data is { Bounds.IsEmpty: false }
            && AutomationProperties.GetName(storeLogo) == "Steam",
            "La oferta destacada muestra el logotipo de su tienda con un nombre accesible");
        Check(!Descendants(viewport).OfType<Button>().Any(button => Equals(button.Content, "PCGamingWiki")),
            "La oferta destacada no muestra un botón de PCGamingWiki");
        Check(window.FeaturedMedia.Artwork.First().Contains("/1174180/capsule_616x353.jpg", StringComparison.Ordinal),
            "La portada usa la cápsula de escaparate de Steam como arte inicial");

        Check(MainWindow.OfferCarouselDuration == TimeSpan.FromSeconds(12),
            "El carrusel destacado permanece 12 segundos por juego antes de avanzar");

        var preferredBanner = window.FeaturedMedia.Artwork[0];
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-featured-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureRoot);
        try
        {
            var localShotOne = CreateFeaturedFixturePng(Path.Combine(fixtureRoot, "shot1.png"), Colors.SteelBlue);
            var localShotTwo = CreateFeaturedFixturePng(Path.Combine(fixtureRoot, "shot2.png"), Colors.DarkOrange);
            var fallbackBanner = "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/1174180/capsule_fixture.jpg";
            window.FeaturedMedia.SetSteamMedia(new SteamStoreSearchMatch(1174180, first.Title,
                StoreCapsuleUrls: [fallbackBanner], StoreScreenshotUrls: [localShotOne, localShotTwo],
                ReviewSummary: new SteamStoreReviewSummary("Positive", 58)));
            Check(window.FeaturedMedia.HasResolvedArtwork && window.FeaturedMedia.Artwork.Take(2).SequenceEqual([preferredBanner, fallbackBanner]),
                "Los recursos de Steam amplian las alternativas sin reemplazar el banner inicial");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (ItemsControl)window.FindName("FeaturedScreenshotStrip");
            var buttons = Descendants(grid).OfType<Button>().ToArray();
            Check(buttons.Length == 2, "Se muestran los botones de miniaturas del destacado");
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.FeaturedMedia.PreviewArtwork?.Single() == localShotOne
                && window.FeaturedScreenshotLayerA.Visibility == Visibility.Visible
                && window.FeaturedScreenshotImageA.HasLoadedImage,
                "La miniatura sustituye la cápsula en la vista principal activando la capa de fundido");
            buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.FeaturedMedia.PreviewArtwork?.Single() == localShotTwo
                && window.FeaturedScreenshotLayerB.Visibility == Visibility.Visible
                && window.FeaturedScreenshotImageB.HasLoadedImage,
                "Cambiar a otra miniatura realiza el fundido cruzado en la segunda capa sin parpadeo");
            buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(window.FeaturedMedia.PreviewArtwork is null, "Pulsar de nuevo restaura la cápsula");
            ((Button)window.FindName("FeaturedNextButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(vm.SelectedFeaturedOffer?.Offer == second && window.FeaturedMedia.Screenshots.Count == 0
                && window.FeaturedScreenshotLayerA.Visibility == Visibility.Collapsed
                && window.FeaturedScreenshotLayerB.Visibility == Visibility.Collapsed,
                "Cambiar de destacado limpia las capturas y las capas de fundido del juego anterior");
            ((Button)window.FindName("FeaturedPreviousButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(vm.SelectedFeaturedOffer?.Offer == first, "La flecha anterior recupera el juego anterior");
        }
        finally
        {
            if (Directory.Exists(fixtureRoot)) Directory.Delete(fixtureRoot, recursive: true);
        }
        vm.OfferSearchText = "Portal";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!carousel.IsVisible, "La búsqueda deja el espacio para los resultados");
        var catalog = (Grid)window.FindName("OffersCatalogSection");
        Check(ReferenceEquals(window.OfferPagePreloaderConverter, window.TryFindResource("FileImage")),
            "La precarga de ofertas comparte el mismo FileImageConverter que las tarjetas de la vista");
        Check(!Descendants(catalog).OfType<Button>().Any(button => AutomationProperties.GetName(button) == "PCGamingWiki"),
            "Las tarjetas del catálogo no muestran un botón de PCGamingWiki");
        vm.OfferSearchText = string.Empty;
        Console.WriteLine("PASS: featured offers carousel and Steam screenshot preview.");
    }

    private static string CreateFeaturedFixturePng(string path, Color color)
    {
        const int width = 320, height = 180;
        var pixels = new byte[width * height * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = color.B;
            pixels[offset + 1] = color.G;
            pixels[offset + 2] = color.R;
            pixels[offset + 3] = 255;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }
}
