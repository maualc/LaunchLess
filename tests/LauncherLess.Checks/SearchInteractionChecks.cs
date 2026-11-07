using LauncherLess.Desktop;
using LauncherLess.Desktop.ViewModels;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.Services;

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
            var storeSelector = (ListBox)window.FindName("OfferStoreSelector");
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
                    Check(vm.SelectedOfferStore == "all" && storeSelector.SelectedItem is LocalizedOption { Id: "all" } option
                        && option.Label == LocalizationService.Translate("Todas las tiendas"),
                        "Cambiar de idioma selecciona Todas las tiendas con la etiqueta traducida");
                }
            }
            finally
            {
                LocalizationService.SetLanguage(previousLanguage);
                vm.RefreshLocalizedPresentation();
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
                if (vm.Games.Count != 1201 || vm.GalleryGames.Count != 32) throw new Exception("Borrar la búsqueda no restaura la biblioteca por bloques");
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
            phase = "gallery paging";
            var galleryResets = 0;
            System.Collections.Specialized.NotifyCollectionChangedEventHandler galleryChanged = (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) galleryResets++;
            };
            vm.GalleryGames.CollectionChanged += galleryChanged;
            var firstGalleryGame = vm.GalleryGames[0];
            vm.LoadMoreGamesCommand.Execute(null);
            vm.GalleryGames.CollectionChanged -= galleryChanged;
            if (vm.GalleryGames.Count != 64) throw new Exception("Mostrar más no aumenta el bloque de portadas");
            Check(galleryResets == 0 && ReferenceEquals(firstGalleryGame, vm.GalleryGames[0]),
                "Ampliar la biblioteca conserva las tarjetas anteriores sin reiniciar la colección");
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
            var pageScroll = (ScrollViewer)window.FindName("LibraryHomeScroll");
            var recentScroll = (ScrollViewer)window.FindName("RecentGamesScroll");
            pageScroll.ScrollToTop();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            recentScroll.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent });
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            if (pageScroll.VerticalOffset <= 0) throw new Exception("La rueda sobre Recientes no desplaza la biblioteca");
        }
        finally { timer.Stop(); }
        Console.WriteLine($"PASS: WPF typing/deleting, 1201 games, profile unchanged during search, collection binding, paging, concurrent refresh, Steam/Epic filters and wheel routing. Longest input heartbeat gap: {longest.TotalMilliseconds:F0} ms ({slowestPhase}).");
        if (longest > TimeSpan.FromSeconds(1.5)) throw new Exception("El hilo de entrada permanece bloqueado demasiado tiempo");
    }
}
