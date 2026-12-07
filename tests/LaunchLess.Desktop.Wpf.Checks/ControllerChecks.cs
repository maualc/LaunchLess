using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.ViewModels;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;

internal static partial class Program
{
    private static int RunConsoleKeyboardChecks()
    {
        Application? app = null;
        System.Windows.Window? window = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");

            var keyboardType = typeof(ControllerWindow).Assembly.GetType("LaunchLess.Desktop.Presentation.ConsoleVirtualKeyboard", true)!;
            var keyboard = (System.Windows.Controls.Border)Activator.CreateInstance(keyboardType, nonPublic: true)!;
            var fitToViewport = keyboardType.GetMethod("FitToViewport")!;
            fitToViewport.Invoke(keyboard, [1200d]);
            Check(keyboard.Width == 940, "El teclado aprovecha el ancho disponible hasta su límite de escritorio");
            fitToViewport.Invoke(keyboard, [700d]);
            Check(keyboard.Width == 676, "El teclado se adapta al ancho en resoluciones menores");

            var root = new System.Windows.Controls.Grid { Width = 1200, Height = 700, Background = System.Windows.Media.Brushes.Black };
            keyboard.Width = 940;
            keyboard.HorizontalAlignment = HorizontalAlignment.Center;
            keyboard.VerticalAlignment = VerticalAlignment.Bottom;
            root.Children.Add(keyboard);
            window = new System.Windows.Window { Width = 1200, Height = 700, WindowStyle = WindowStyle.None, Content = root, ShowInTaskbar = false };
            window.Show(); window.UpdateLayout();
            keyboardType.GetMethod("Open")!.Invoke(keyboard, ["Type on this page", "Enter", true]);
            window.UpdateLayout();

            var closeButton = (System.Windows.Controls.Button)keyboardType.GetField("_closeButton", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(keyboard)!;
            Check(ControllerDescendants(closeButton).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == "○"),
                "El botón de cierre muestra Círculo dentro de la tecla X para mandos PlayStation");
            var keys = ((System.Collections.IEnumerable)keyboardType.GetField("_keys", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(keyboard)!)
                .Cast<object>().ToArray();
            keyboardType.GetMethod("HandleAction", [typeof(ControllerAction)])!.Invoke(keyboard, [ControllerAction.Up]);
            var selectedKey = keys.Single(key => ((System.Windows.Controls.Button)key.GetType().GetProperty("Button")!.GetValue(key)!).BorderThickness == new Thickness(2));
            Check(ReferenceEquals(selectedKey.GetType().GetProperty("Button")!.GetValue(selectedKey), closeButton),
                "Una flecha arriba desde la primera fila permite seleccionar la X");

            var dismissed = false;
            keyboardType.GetEvent("DismissRequested")!.AddEventHandler(keyboard, (Action)(() => { dismissed = true; keyboard.Visibility = Visibility.Collapsed; }));
            keyboardType.GetMethod("HandleAction", [typeof(ControllerAction)])!.Invoke(keyboard, [ControllerAction.Back]);
            Check(dismissed && keyboard.Visibility == Visibility.Collapsed, "Círculo cierra el teclado desde cualquier tecla seleccionada");
            Console.WriteLine("PASS: ancho adaptable, navegación hasta X e indicador Círculo del teclado de consola.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { window?.Close(); app?.Shutdown(); }
    }

    private sealed class ControllerFixtureBackend : IGamepadBackend
    {
        public string Name => "Fixture";
        public bool PlayStation => false;
        public HashSet<ControllerAction> Read() => [];
        public void Dispose() { }
    }

    private static int RunControllerStoreBannerChecks(bool navigationOnly = false)
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunControllerStoreBannerChecksAsync(navigationOnly);
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} comprobaciones del banner de Ofertas en consola.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app?.Shutdown(); }
    }

    private static async Task RunControllerStoreBannerChecksAsync(bool navigationOnly = false)
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var steamHttp = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steamApi = new SteamWebApiClient(steamHttp);
        var vm = new LaunchLess.Desktop.ViewModels.MainViewModel(library.Store,
            new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, steamApi),
            new SteamCredentialStore(library.Store), library.DatabasePath);
        using var offersMediaHandler = new FakeHandler((_, _) => Json("{}"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, offersMediaHandler: offersMediaHandler);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var imageDirectory = Path.Combine(Path.GetTempPath(), "launchless-banner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(imageDirectory);
        var coverPath = Path.Combine(imageDirectory, "cover.png");
        var widePath = Path.Combine(imageDirectory, "wide.png");
        SaveImage(coverPath, 20, 80, 180, 360, 540);
        SaveImage(widePath, 180, 80, 20, 1920, 620);
        // Optional public artwork for visual review; automated runs remain offline.
        if (Environment.GetEnvironmentVariable("LAUNCHLESS_OFFER_REVIEW_MEDIA") is { Length: > 0 } reviewMedia)
        {
            File.Copy(Path.Combine(reviewMedia, "cover.jpg"), coverPath, true);
            File.Copy(Path.Combine(reviewMedia, "panorama.jpg"), widePath, true);
        }
        void SaveReview(string name)
        {
            var review = Path.Combine("artifacts", "review", "console-offers");
            Directory.CreateDirectory(review);
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(review, name + ".png")); encoder.Save(file);
        }
        try
        {
            window.Width = 1280; window.Height = 720; window.Show(); window.Activate();
            await Task.Delay(450);
            if (typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is not null)
                typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null);
            await Task.Delay(80);
            window.UpdateLayout();

            var now = DateTimeOffset.UtcNow;
            var bannerOffer = EditorialDiscount("Banner Best Discount", 95, now, provider: "GogCatalog",
                offerId: "banner-best", canonicalId: "banner-game") with { ImageUrl = coverPath, HeroImageUrl = null };
            var bannerCompanion = EditorialDiscount("Banner Best Discount", 80, now, provider: "SteamStore",
                offerId: "banner-companion", steamAppId: "12345", canonicalId: "banner-game") with
            {
                ImageUrl = null,
                HeroImageUrl = widePath
            };
            var otherOffer = EditorialDiscount("Other Discount", 55, now, offerId: "other", canonicalId: "other-game")
                with { ImageUrl = coverPath };
            var bannerItem = StoreItem(bannerOffer, "canonical:banner-game");
            var companionItem = StoreItem(bannerCompanion, "canonical:banner-game");
            var otherItem = StoreItem(otherOffer, "canonical:other-game");
            var popularity = OfferPopularityCatalog.LoadBuiltIn();
            var catalog = new ControllerStoreCatalogService(new OfferEditorialSelector(popularity));
            var soonOffer = EditorialGiveaway("Soon Free Game", now, "soon-free") with { StartsAtUtc = now.AddDays(3), EndsAtUtc = now.AddDays(10) };
            var gamePassOffer = EditorialGiveaway("Game Pass Game", now, "pass", mode: OfferPromotionMode.TemporaryAccess) with
            {
                Provider = "XboxGamePass", Store = "Xbox", CurrentPrice = null, ImageUrl = coverPath
            };
            var steamItem = StoreItem(bannerCompanion with { Store = "Steam" }, "canonical:banner-game");
            var soonSnapshot = catalog.Create([bannerItem, steamItem, otherItem, StoreItem(soonOffer, "canonical:soon-free"),
                StoreItem(gamePassOffer, "canonical:pass")], null, false, false, "fixture", now);
            var snapshot = catalog.Create([bannerItem, companionItem, otherItem], null, false, false, "fixture", now);
            var snapshotField = typeof(ControllerWindow).GetField("_storeSnapshot", flags)!;
            typeof(ControllerWindow).GetField("_screen", flags)!.SetValue(window, "Ofertas");
            typeof(ControllerWindow).GetField("_storeRoute", flags)!.SetValue(window, ControllerStoreRoute.Browse);
            snapshotField.SetValue(window, soonSnapshot);
            typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!.Invoke(window, null);
            window.UpdateLayout();
            var soonContent = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_storeContent", flags)!.GetValue(window)!;
            Check(ControllerDescendants(soonContent).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == LocalizationService.Translate("Próximamente"))
                && ControllerDescendants(soonContent).OfType<System.Windows.Controls.Button>().Any(button => Equals(button.Tag, soonOffer.StableKey)),
                "La portada de ofertas tiene una estantería Próximamente con lo que aún no ha empezado");
            var storeTabs = (List<System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_storeStoreTabButtons", flags)!.GetValue(window)!;
            var gamePassTab = storeTabs.Single(button => Equals(button.Tag, "store:store:Game Pass"));
            Check(storeTabs.Any(button => Equals(button.Tag, "store:store:Steam")) && Equals(gamePassTab.Content, "Game Pass"),
                "Game Pass aparece en el selector superior de Console junto a las tiendas");
            gamePassTab.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            window.UpdateLayout();
            var gamePassCards = ControllerDescendants(soonContent).OfType<System.Windows.Controls.Button>()
                .Where(button => Equals(button.Tag, gamePassOffer.StableKey)).ToArray();
            Check(gamePassCards.Length == 1 && !ControllerDescendants(soonContent).OfType<System.Windows.Controls.Button>()
                .Any(button => Equals(button.Tag, bannerOffer.StableKey)), "La pestaña Game Pass muestra solo su catálogo y cada juego aparece una vez");
            storeTabs.Single(button => Equals(button.Tag, "store:store:all"))
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

            var shelfItems = Enumerable.Range(0, 29).Select(index =>
            {
                var offer = EditorialDiscount($"Navigation shelf {index}", 50 + index, now,
                    offerId: $"navigation-{index}", canonicalId: $"navigation-game-{index}");
                return StoreItem(offer, $"navigation-product-{index}");
            }).ToArray();
            var navigationSnapshot = new ControllerStoreSnapshot([bannerItem], shelfItems, [], [],
                new[] { bannerItem }.Concat(shelfItems).ToArray(), [], false, false, "fixture");
            snapshotField.SetValue(window, navigationSnapshot);
            typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!.Invoke(window, null);
            window.UpdateLayout();
            var storeRoot = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_storeRoot", flags)!.GetValue(window)!;
            var storeLayout = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_storeLayout", flags)!.GetValue(window)!;
            var storeToolbar = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_storeToolbar", flags)!.GetValue(window)!;
            var storeScroller = (System.Windows.Controls.ScrollViewer)typeof(ControllerWindow).GetField("_storeScroller", flags)!.GetValue(window)!;
            var storeMenu = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_storeMenu", flags)!.GetValue(window)!;
            var storeTab = ((List<System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_storeStoreTabButtons", flags)!.GetValue(window)!).FirstOrDefault();
            var tabInToolbar = false;
            var tabInOfferScroll = false;
            for (DependencyObject? ancestor = storeTab; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
            {
                if (ReferenceEquals(ancestor, storeToolbar)) tabInToolbar = true;
                if (ReferenceEquals(ancestor, storeScroller)) tabInOfferScroll = true;
            }
            Check(storeRoot.Visibility == Visibility.Visible && storeLayout.ColumnDefinitions.Count == 1
                && storeLayout.RowDefinitions.Count == 3 && tabInToolbar && !tabInOfferScroll,
                "El selector de tiendas está en la cabecera y no hay una columna lateral de categorías");
            Check(storeMenu.HorizontalAlignment == HorizontalAlignment.Center,
                "Las tiendas se centran en la cabecera mientras que el selector puede desplazarse si no caben");
            Check(!ControllerDescendants(storeToolbar).OfType<System.Windows.Controls.TextBlock>()
                .Any(text => text.Text == LocalizationService.Translate("Ofertas")), "La cabecera no repite el título Ofertas");
            var fullscreenArtwork = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_storeBackgroundSurface", flags)!.GetValue(window)!;
            Check(ReferenceEquals(VisualTreeHelper.GetParent(fullscreenArtwork), typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window))
                && fullscreenArtwork.Visibility == Visibility.Visible && fullscreenArtwork.ActualWidth == window.ActualWidth,
                "El fondo de Ofertas pertenece a la raíz y cubre también navegación y ayudas");
            var brandFlags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var brandLogo = typeof(ControllerWindow).GetMethod("CreateOfferStoreLogo", brandFlags)!;
            Check(new[] { "Steam", "GOG.com", "Epic Games Store", "Humble", "Green Man Gaming" }
                .All(store => brandLogo.Invoke(null, [store, 21d]) is FrameworkElement),
                "Las tiendas admitidas cargan sus logos vectoriales del paquete");
            Check(Equals(typeof(ControllerWindow).GetMethod("OfferStoreName", brandFlags)!.Invoke(null, ["GOG.com"]), "GOG"),
                "La marca de GOG no incluye el dominio ni el texto de activación");
            var storePreviewInfo = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_storePreviewInfo", flags)!.GetValue(window)!;
            Check(Grid.GetRow(storePreviewInfo) == 1 && Grid.GetRow(storeScroller) == 2,
                "El carrusel de ofertas vive en su propia región desplazable bajo la previsualización");
            var navigateStore = typeof(ControllerWindow).GetMethod("HandleControllerStoreInput", flags)!;
            var homeContent = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_storeContent", flags)!.GetValue(window)!;
            Check(!ControllerDescendants(homeContent).OfType<System.Windows.Controls.Button>()
                .Any(button => (button.Tag as string)?.StartsWith("store:view-all:") == true),
                "La portada no contiene botones Ver todas");
            Check(!ControllerDescendants(homeContent).OfType<System.Windows.Controls.TextBlock>()
                .Any(text => text.Text == LocalizationService.Translate("Ofertas del momento")),
                "La portada no contiene la categoría Ofertas del momento");
            var rows = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeCarouselRows", flags)!.GetValue(window)!).Cast<object>().ToArray();
            List<System.Windows.Controls.Button> RowCards(object row) => (List<System.Windows.Controls.Button>)row.GetType().GetProperty("Cards")!.GetValue(row)!;
            Check(rows.Length > 1, "Las ofertas siguen disponibles en las categorías restantes");
            // (the focus handler the cards run when they take the keyboard focus)
            var focusCard = typeof(ControllerWindow).GetMethod("FocusControllerStoreCarouselCard", flags)!;
            void FocusCardIn(object row, System.Windows.Controls.Button card) => focusCard.Invoke(window, [row, card]);
            {
                // the home lays out its first four shelves and brings one more each time the focus goes down a row
                var pendingShelves = (System.Collections.IList)typeof(ControllerWindow).GetField("_storePendingShelves", flags)!.GetValue(window)!;
                var liveRows = (System.Collections.IList)typeof(ControllerWindow).GetField("_storeCarouselRows", flags)!.GetValue(window)!;
                Check(rows.Length <= 4, $"La portada de ofertas solo monta las cuatro primeras filas ({rows.Length})");
                var planType = typeof(ControllerWindow).GetNestedType("StoreShelfPlan", System.Reflection.BindingFlags.NonPublic)!;
                var planItems = ((ControllerStoreSnapshot)typeof(ControllerWindow).GetField("_storeSnapshot", flags)!.GetValue(window)!).All.Take(3).ToArray();
                for (var extra = 0; extra < 4; extra++)
                    pendingShelves.Add(Activator.CreateInstance(planType, $"Pending {extra}", planItems, ControllerStoreCategory.All, $"Pending store {extra}")!);
                var baseRows = liveRows.Count;
                void FocusRow(int index) => FocusCardIn(rows[index], RowCards(rows[index])[0]);
                window.UpdateLayout();
                FocusRow(0);
                Check(liveRows.Count == Math.Max(baseRows, 4), $"Con el foco en la primera fila hay cuatro filas montadas ({liveRows.Count})");
                FocusRow(1);
                Check(liveRows.Count == Math.Max(baseRows, 5), $"Al bajar a la segunda fila se monta la quinta ({liveRows.Count})");
                FocusRow(2);
                Check(liveRows.Count == Math.Max(baseRows, 6), $"Al bajar a la tercera fila se monta la sexta ({liveRows.Count})");
                typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!.Invoke(window, null);
                window.UpdateLayout();
                rows = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeCarouselRows", flags)!.GetValue(window)!).Cast<object>().ToArray();
            }
            // a shelf starts with eight offers and adds the next eight when the focus reaches the middle of the ones loaded
            var longRow = rows.First(row => RowCards(row).Count == 8);
            FocusCardIn(longRow, RowCards(longRow)[3]);
            Check(RowCards(longRow).Count == 8, "Antes de la mitad de las ocho cargadas el carrusel no añade ofertas");
            FocusCardIn(longRow, RowCards(longRow)[4]);
            Check(RowCards(longRow).Count == 16, $"Al llegar a la mitad de las ocho cargadas el carrusel añade las ocho siguientes ({RowCards(longRow).Count})");
            FocusCardIn(longRow, RowCards(longRow)[11]);
            Check(RowCards(longRow).Count == 16, "Antes de la mitad del segundo bloque no se añade el tercero");
            for (var previous = 0; RowCards(longRow).Count != previous;)
            {
                previous = RowCards(longRow).Count;
                FocusCardIn(longRow, RowCards(longRow)[^1]);
            }
            Check(RowCards(longRow).Count > 16, "El carrusel permite alcanzar todas las ofertas de la categoría");
            static (double Scale, double Offset) CardTransformTarget(System.Windows.Controls.Button card)
            {
                if (card.RenderTransform is not TransformGroup group || group.Children.Count < 2) return (1, 0);
                var scale = (ScaleTransform)group.Children[0];
                var shift = (TranslateTransform)group.Children[1];
                return ((double)scale.GetAnimationBaseValue(ScaleTransform.ScaleXProperty),
                    (double)shift.GetAnimationBaseValue(TranslateTransform.XProperty));
            }
            RowCards(rows[0])[0].Focus();
            Check(CardTransformTarget(RowCards(rows[0])[0]).Scale > 1.05 && Panel.GetZIndex(RowCards(rows[0])[0]) == 5,
                "La tarjeta enfocada de la primera categoría se amplía");
            navigateStore.Invoke(window, [ControllerAction.Down]);
            Check(RowCards(rows[1])[0].IsKeyboardFocused, "Abajo navega directamente al siguiente carrusel");
            Check(Math.Abs(CardTransformTarget(RowCards(rows[0])[0]).Scale - 1) < .001
                && Panel.GetZIndex(RowCards(rows[0])[0]) == 0
                && RowCards(rows[0]).All(card => Math.Abs(CardTransformTarget(card).Offset) < .01)
                && CardTransformTarget(RowCards(rows[1])[0]).Scale > 1.05,
                "Cambiar de categoría devuelve al tamaño normal la tarjeta anterior y solo amplía la categoría activa");
            navigateStore.Invoke(window, [ControllerAction.Up]);
            Check(RowCards(rows[0])[0].IsKeyboardFocused, "Arriba vuelve directamente al carrusel anterior");
            Check(Math.Abs(CardTransformTarget(RowCards(rows[1])[0]).Scale - 1) < .001
                && Panel.GetZIndex(RowCards(rows[1])[0]) == 0
                && CardTransformTarget(RowCards(rows[0])[0]).Scale > 1.05,
                "Volver a la categoría anterior devuelve al tamaño normal la tarjeta que dejó el foco");
            navigateStore.Invoke(window, [ControllerAction.Up]);
            Check(Math.Abs(CardTransformTarget(RowCards(rows[0])[0]).Scale - 1) < .001
                && RowCards(rows[0]).All(card => Math.Abs(CardTransformTarget(card).Offset) < .01),
                "Subir del carrusel a las pestañas devuelve al tamaño normal la tarjeta enfocada");
            var lastCard = RowCards(rows[^1])[0]; lastCard.Focus();
            navigateStore.Invoke(window, [ControllerAction.Down]);
            Check(lastCard.IsKeyboardFocused, "Abajo en la última fila conserva el foco sin botones Ver todas");

            if (navigationOnly)
            {
                var queryField = typeof(ControllerWindow).GetField("_storeQuery", flags)!;
                SaveReview("home");

                var storeButtons = (List<System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_storeStoreTabButtons", flags)!.GetValue(window)!;
                var selectedStoreTag = storeButtons.Select(button => button.Tag as string)
                    .First(tag => tag is not null && tag != "store:store:all");
                var selectedStoreName = selectedStoreTag!["store:store:".Length..];
                typeof(ControllerWindow).GetMethod("SetControllerStoreFilter", flags)!.Invoke(window, [selectedStoreName]);
                Check(!(bool)typeof(ControllerWindow).GetField("_storeShowFullListing", flags)!.GetValue(window)!
                    && ((ControllerStoreQuery)typeof(ControllerWindow).GetField("_storeQuery", flags)!.GetValue(window)!).Store == selectedStoreName,
                    "Elegir una tienda filtra la portada sin forzar el listado completo");
                typeof(ControllerWindow).GetMethod("SetControllerStoreFilter", flags)!.Invoke(window, ["Tienda inexistente"]);
                var emptyContent = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_storeContent", flags)!.GetValue(window)!;
                Check(emptyContent.Children.OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == LocalizationService.Translate("No hay ofertas que coincidan con estos filtros."))
                    && emptyContent.Children.OfType<System.Windows.Controls.Button>().Any(button =>
                        Equals(button.Content, LocalizationService.Translate("Limpiar filtros"))),
                    "Una tienda sin resultados ofrece una acción visible para limpiar los filtros");
                typeof(ControllerWindow).GetMethod("SetControllerStoreFilter", flags)!.Invoke(window, [null]);

                typeof(ControllerWindow).GetMethod("SearchControllerStore", flags)!.Invoke(window, null);
                var offerSearch = typeof(ControllerWindow).GetField("_searchOverlay", flags)!.GetValue(window)!;
                Check(offerSearch.GetType().Name == "ConsoleSearchOverlay" && typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) == offerSearch,
                    "Buscar en Ofertas abre su propio buscador sobre la pantalla");
                offerSearch.GetType().GetMethod("Type")!.Invoke(offerSearch, ["Navigation shelf"]);
                var offerHits = (System.Collections.ICollection)typeof(ControllerWindow).GetMethod("FindSearchOffers", flags)!.Invoke(window, ["Navigation shelf"])!;
                Check(offerHits.Count == Math.Min(8, shelfItems.Length), $"El buscador de ofertas encuentra las ofertas mientras se escribe ({offerHits.Count})");
                await Task.Delay(220); window.UpdateLayout();
                typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Menu]);
                await Task.Delay(70); window.UpdateLayout();
                var queryAfterSearch = (ControllerStoreQuery)queryField.GetValue(window)!;
                Check((ControllerStoreRoute)typeof(ControllerWindow).GetField("_storeRoute", flags)!.GetValue(window)! == ControllerStoreRoute.Detail
                    && typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is null
                    && queryAfterSearch.Category == ControllerStoreCategory.Featured && string.IsNullOrEmpty(queryAfterSearch.Search),
                    "Abrir el primer resultado muestra la oferta sin alterar los filtros de la portada");
                typeof(ControllerWindow).GetMethod("BackControllerStore", flags)!.Invoke(window, null);
                await Task.Delay(70); window.UpdateLayout();

                var listingItems = Enumerable.Range(0, 29).Select(index =>
                {
                    var offer = EditorialDiscount($"Offer {index:00} with a long title for the console grid", 50, now,
                        offerId: $"listing-{index}", canonicalId: $"listing-game-{index}") with { ImageUrl = coverPath, HeroImageUrl = widePath, Store = "GOG.com" };
                    return StoreItem(offer, $"listing-product-{index}") with
                    { OwnedGameId = index % 2 == 0 ? 1 : null, ControllerSupport = index % 3 == 0 ? ControllerSupport.Full : ControllerSupport.Unknown };
                }).ToArray();
                snapshotField.SetValue(window, catalog.Create(listingItems, null, false, false, "fixture", now));
                typeof(ControllerWindow).GetField("_storeItems", flags)!.SetValue(window, listingItems);
                typeof(ControllerWindow).GetMethod("SetControllerStoreCategory", flags)!.Invoke(window, [ControllerStoreCategory.All]);
                ((ConsoleInputModeTracker)typeof(ControllerWindow).GetField("_inputMode", flags)!.GetValue(window)!).ObserveGamepad();
                typeof(ControllerWindow).GetMethod("UpdateControllerHints", flags)!.Invoke(window, [false]);
                await Task.Delay(80); window.UpdateLayout();
                var scroller = (System.Windows.Controls.ScrollViewer)typeof(ControllerWindow).GetField("_storeScroller", flags)!.GetValue(window)!;
                var cardsField = typeof(ControllerWindow).GetField("_storeItemButtons", flags)!;
                List<System.Windows.Controls.Button> Cards() => (List<System.Windows.Controls.Button>)cardsField.GetValue(window)!;
                var cards = Cards();
                var hints = (System.Windows.Controls.WrapPanel)typeof(ControllerWindow).GetField("_hints", flags)!.GetValue(window)!;
                Check(hints.HorizontalAlignment == HorizontalAlignment.Left
                    && ControllerDescendants(hints).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text is "RT" or "R2"),
                    "La ayuda de desplazamiento aparece alineada a la izquierda en Ofertas");
                Check(scroller.VerticalScrollBarVisibility == System.Windows.Controls.ScrollBarVisibility.Hidden
                    && Cards().Count == 10, "El listado comienza con diez tarjetas en un carrusel horizontal");
                Check(cards.All(card => Math.Abs(card.ActualHeight - cards[0].ActualHeight) < 1),
                    "Las tarjetas mantienen cuadros iguales con y sin biblioteca o soporte de mando");
                var ownedCard = cards.First(card => listingItems.Any(item => Equals(card.Tag, item.OfferKey) && item.OwnedGameId.HasValue));
                var labels = ControllerDescendants(ownedCard).OfType<System.Windows.Controls.TextBlock>().ToArray();
                Check(!labels.Any(text => text.Text.Contains("GOG.com", StringComparison.Ordinal)),
                    "La tarjeta usa el logo de la tienda sin una línea adicional con su nombre");
                var ownedLabel = labels.Single(text => text.Text == LocalizationService.Translate("En tu biblioteca"));
                var titleLabel = labels.Single(text => text.Text.StartsWith("Offer ", StringComparison.Ordinal));
                Check(ownedLabel.TransformToAncestor(ownedCard).Transform(new Point()).Y < titleLabel.TransformToAncestor(ownedCard).Transform(new Point()).Y,
                    "El estado de biblioteca aparece sobre la imagen y antes del título");
                var ownedOffer = listingItems.First(item => Equals(ownedCard.Tag, item.OfferKey));
                var originalPrice = labels.FirstOrDefault(text => text.TextDecorations is { Count: > 0 });
                Check(originalPrice is not null,
                    $"La tarjeta muestra un precio anterior tachado ({ownedOffer.Offer.OriginalPrice?.ToDisplayString()}; {string.Join(" | ", labels.Select(text => text.Text))})");
                Check(originalPrice!.ActualHeight > 15 && originalPrice.TransformToAncestor(ownedCard).Transform(new Point()).Y
                    + originalPrice.ActualHeight <= ownedCard.ActualHeight,
                    "El precio anterior se muestra completo dentro de la tarjeta");
                var tabs = (List<System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_storeStoreTabButtons", flags)!.GetValue(window)!;
                var tools = (List<System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_storeToolbarButtons", flags)!.GetValue(window)!;
                tabs[^1].Focus(); navigateStore.Invoke(window, [ControllerAction.Right]);
                Check(tools[0].IsKeyboardFocused, "La última tienda permite llegar a Buscar por la derecha");
                navigateStore.Invoke(window, [ControllerAction.Left]);
                Check(tabs[^1].IsKeyboardFocused, "Desde Buscar se vuelve a la última tienda por la izquierda");
                var originalFirstCard = Cards()[0];
                Cards()[4].Focus(); await Task.Delay(60); window.UpdateLayout();
                Check(Cards().Count == 10, "Las primeras cinco tarjetas no cargan el bloque siguiente");
                Cards()[5].Focus(); await Task.Delay(60); window.UpdateLayout();
                Check(Cards().Count == 20 && ReferenceEquals(Cards()[0], originalFirstCard),
                    "Al llegar a la sexta tarjeta se añaden diez ofertas sin reconstruir las anteriores");
                navigateStore.Invoke(window, [ControllerAction.Right]);
                Check(Cards()[6].IsKeyboardFocused, "Derecha avanza al siguiente resultado en la misma fila");
                await Task.Delay(320); window.UpdateLayout();
                var carousel = ControllerDescendants(scroller).OfType<System.Windows.Controls.ScrollViewer>()
                    .Single(viewer => viewer.Content is System.Windows.Controls.StackPanel panel && panel.Children.Contains(Cards()[6]));
                var position = Cards()[6].TransformToAncestor(carousel).Transform(new Point()).X;
                Check(position > Cards()[6].ActualWidth * .8 && position < Cards()[6].ActualWidth * 1.3,
                    "El resultado seleccionado permanece en la segunda posición tras el desplazamiento suave");

                navigateStore.Invoke(window, [ControllerAction.Left]);
                Check(Cards()[5].IsKeyboardFocused, "Izquierda vuelve al resultado anterior sin cambiar de página");
                Cards()[15].Focus(); await Task.Delay(60); window.UpdateLayout();
                Check(Cards().Count == 29, "El último bloque incluye todos los resultados restantes");
                Check(!ControllerDescendants(scroller).OfType<System.Windows.Controls.Button>()
                    .Any(button => (button.Tag as string)?.StartsWith("store:page:", StringComparison.Ordinal) == true),
                    "El carrusel completo no contiene paginación");
                Cards()[17].Focus(); await Task.Delay(60); window.UpdateLayout();
                var selectedKey = Cards()[17].Tag;
                typeof(ControllerWindow).GetMethod("OpenControllerStoreDetail", flags)!.Invoke(window, [listingItems[17]]);
                await Task.Delay(80); window.UpdateLayout();
                typeof(ControllerWindow).GetMethod("BackControllerStore", flags)!.Invoke(window, null);
                for (var attempt = 0; attempt < 40; attempt++)
                {
                    await Task.Delay(50); window.UpdateLayout();
                    if (System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button restored
                        && Equals(restored.Tag, selectedKey)) break;
                }
                Check(System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button selected
                    && Equals(selected.Tag, selectedKey), "Volver del detalle recupera el resultado y su posición lateral");
                SaveReview("listing");
                typeof(ControllerWindow).GetMethod("OpenControllerStoreDetail", flags)!.Invoke(window, [listingItems[0]]);
                await Task.Delay(80); window.UpdateLayout();
                var detailActions = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeDetailActions", flags)!.GetValue(window)!)
                    .Cast<System.Windows.Controls.Button>().ToArray();
                var iconActions = detailActions.Skip(1).ToArray();
                Check(detailActions.Length >= 3 && detailActions[0].IsVisible
                    && iconActions.Length >= 2 && iconActions.All(action => action.BorderThickness == new Thickness(0)
                        && Math.Abs(action.ActualWidth - iconActions[0].ActualWidth) < .5
                        && Math.Abs(action.ActualHeight - iconActions[0].ActualHeight) < .5),
                    "Las acciones del detalle presentan acción principal y botones circulares de icono simétricos");
                var content = (DependencyObject)typeof(ControllerWindow).GetField("_storeContent", flags)!.GetValue(window)!;
                Check(!ControllerDescendants(content).OfType<System.Windows.Controls.Border>()
                    .Any(border => border.Style == window.TryFindResource("ConsoleDetailSurface")),
                    "El detalle conserva el fondo de consola sin superficies opacas");
                SaveReview("detail");
                window.WindowState = WindowState.Normal;
                window.Width = 1280; window.Height = 720;
                await Task.Delay(80); window.UpdateLayout();
                SaveReview("detail-1280");

                var activeCountry = vm.SelectedOfferCountry;
                var currencyButton = tools.Single(button => Equals(button.Tag, "store:tool:currency"));
                Check(Equals(currencyButton.Content, vm.SelectedOfferMarket.Currency), "La barra de Ofertas en Console muestra la divisa activa");
                navigateStore.Invoke(window, [ControllerAction.Context]);
                await Task.Delay(160); window.UpdateLayout();
                var modalField = typeof(ControllerWindow).GetField("_modal", flags)!;
                var currencyModal = (FrameworkElement)modalField.GetValue(window)!;
                var currencyGrid = ControllerDescendants(currencyModal).OfType<System.Windows.Controls.Primitives.UniformGrid>().Single();
                var currencyTiles = currencyGrid.Children.OfType<System.Windows.Controls.Button>().ToArray();
                var currentTile = currencyTiles.Single(button => Equals(button.Tag, activeCountry));
                Check(currencyModal.RenderSize == ((FrameworkElement)window.Content).RenderSize
                    && currencyGrid.Columns > 1 && currencyTiles.Length == vm.OfferCountries.Count && currentTile.IsKeyboardFocused,
                    "X abre el selector de divisas a pantalla completa con la opción activa enfocada");
                var motion = (bool)typeof(ControllerWindow).GetProperty("MotionEnabled", flags)!.GetValue(window)!;
                Check(!motion || currencyTiles[0].HasAnimatedProperties && currencyTiles[0].Opacity > currencyTiles[^1].Opacity,
                    "Las tarjetas de divisas se revelan en cascada");
                Check(ControllerDescendants(currencyModal).OfType<System.Windows.Controls.TextBlock>()
                    .Any(text => text.Text == LocalizationService.TranslateKey("OfferCurrencyConfirm")),
                    "La pantalla completa contiene la indicación de confirmar");
                var inputAction = typeof(ControllerWindow).GetMethod("Input", flags)!;
                currencyTiles[0].Focus();
                inputAction.Invoke(window, [ControllerAction.Down]);
                Check(currencyTiles[currencyGrid.Columns].IsKeyboardFocused, "Abajo mantiene la columna en el selector de divisas");
                inputAction.Invoke(window, [ControllerAction.Back]);
                Check(!motion || ReferenceEquals(modalField.GetValue(window), currencyModal),
                    "El selector permanece visible durante el fundido de salida");
                await WaitUntilAsync(() => Task.FromResult(modalField.GetValue(window) is null), TimeSpan.FromSeconds(5));
                Check(vm.SelectedOfferCountry == activeCountry,
                    "Volver cierra el selector sin aplicar la divisa enfocada");

                var newCountry = activeCountry == "MX" ? "JP" : "MX";
                vm.ApplyOffersFeed(new OfferFeedSnapshot([], now, false, "Fixture"));
                navigateStore.Invoke(window, [ControllerAction.Context]);
                await Task.Delay(60); window.UpdateLayout();
                currencyModal = (FrameworkElement)modalField.GetValue(window)!;
                currencyGrid = ControllerDescendants(currencyModal).OfType<System.Windows.Controls.Primitives.UniformGrid>().Single();
                currencyGrid.Children.OfType<System.Windows.Controls.Button>().Single(button => Equals(button.Tag, newCountry)).Focus();
                inputAction.Invoke(window, [ControllerAction.Confirm]);
                await WaitUntilAsync(async () => await library.Store.GetPreferenceAsync("offers.country") == newCountry, TimeSpan.FromSeconds(5));
                Check(vm.SelectedOfferCountry == newCountry, "Aceptar en Console actualiza la preferencia compartida de Ofertas");
                vm.ApplyOffersFeed(new OfferFeedSnapshot([bannerOffer], now, false, "Previous market", CountryCode: activeCountry));
                Check(vm.OfferListings.Count == 0, "Un resultado tardío del mercado previo se descarta al cambiar de divisa");
                return;

            }
            snapshotField.SetValue(window, snapshot);
            typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!.Invoke(window, null);
            typeof(ControllerWindow).GetMethod("AddControllerStoreShelf", flags)!.Invoke(window,
                ["Next offers", new[] { otherItem }, ControllerStoreCategory.All, null]);
            window.UpdateLayout();

            var storeItems = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeItemButtons", flags)!.GetValue(window)!)
                .Cast<System.Windows.Controls.Button>().ToArray();
            await Task.Delay(240); window.UpdateLayout();
            var bannerButton = storeItems.First(button => ControllerDescendants(button).OfType<System.Windows.Controls.TextBlock>()
                .Any(text => text.Text == bannerOffer.Title));
            bannerButton.Focus(); await Task.Delay(240); window.UpdateLayout();
            var wideCardImage = ControllerDescendants(bannerButton).OfType<OfferArtworkImage>()
                .Single(image => image.ExpectedOrientation == OfferArtworkOrientation.Landscape);
            var backdropA = (OfferArtworkImage)typeof(ControllerWindow).GetField("_storeBackdropA", flags)!.GetValue(window)!;
            var backdropB = (OfferArtworkImage)typeof(ControllerWindow).GetField("_storeBackdropB", flags)!.GetValue(window)!;
            foreach (var backdrop in new[] { backdropA, backdropB })
            {
                backdrop.Sources = new[] { widePath };
                window.UpdateLayout();
                Check(backdrop.Stretch == Stretch.Uniform && backdrop.ActualHeight < window.ActualHeight
                    && Math.Abs(backdrop.ActualWidth / backdrop.ActualHeight - 1920d / 620) < .01,
                    "El fondo panorámico conserva su proporción sin ampliarse para llenar la altura de pantalla");
            }

            Check(wideCardImage.HasLoadedImage && (backdropA.HasLoadedImage || backdropB.HasLoadedImage),
                "La tarjeta usa arte horizontal y la cabecera integra el banner panorámico asociado al mismo juego");
            var fallbackCover = ControllerDescendants(bannerButton).OfType<OfferArtworkImage>()
                .Single(image => image.ExpectedOrientation == OfferArtworkOrientation.PortraitOrSquare);
            Check(fallbackCover.Visibility == Visibility.Collapsed,
                "Una imagen horizontal válida oculta la portada vertical en vez de superponer ambas");
            var offersViewport = (System.Windows.Controls.ScrollViewer)typeof(ControllerWindow).GetField("_storeScroller", flags)!.GetValue(window)!;
            var focusedCardBounds = bannerButton.TransformToAncestor(offersViewport).TransformBounds(new Rect(bannerButton.RenderSize));
            Check(focusedCardBounds.Top >= 8 && focusedCardBounds.Bottom <= offersViewport.ActualHeight - 8,
                $"La fila visible cabe completa en el alto disponible ({focusedCardBounds.Top}-{focusedCardBounds.Bottom}/{offersViewport.ActualHeight}, tarjeta={bannerButton.ActualWidth}x{bannerButton.ActualHeight})");
            var shelves = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeCarouselRows", flags)!.GetValue(window)!).Cast<object>().ToArray();
            var nextShelf = (System.Windows.Controls.ScrollViewer)shelves[1].GetType().GetProperty("Scroller")!.GetValue(shelves[1])!;
            var nextShelfCard = ControllerDescendants(nextShelf).OfType<System.Windows.Controls.Button>().First();
            var nextShelfTop = nextShelfCard.TransformToAncestor(offersViewport).Transform(new Point()).Y;
            Check(nextShelfTop < offersViewport.ActualHeight - 35,
                $"El comienzo de las carátulas de la siguiente fila queda visible ({nextShelfTop}/{offersViewport.ActualHeight})");
            var currentPrice = ControllerDescendants(bannerButton).OfType<System.Windows.Controls.TextBlock>()
                .First(text => text.Text == bannerOffer.CardPriceLabel);
            var currentPriceBounds = currentPrice.TransformToAncestor(offersViewport).TransformBounds(new Rect(currentPrice.RenderSize));
            var priceBand = ControllerDescendants(bannerButton).OfType<System.Windows.Controls.Border>()
                .First(border => border.Child is System.Windows.Controls.StackPanel content && content.Children.Count == 2);
            Check(priceBand.ActualHeight + 1 >= priceBand.DesiredSize.Height,
                $"La banda de precio cabe completa en la tarjeta ({priceBand.ActualHeight}/{priceBand.DesiredSize.Height})");
            Check(currentPriceBounds.Top >= focusedCardBounds.Top && currentPriceBounds.Bottom <= focusedCardBounds.Bottom - 8
                && currentPriceBounds.Bottom <= offersViewport.ActualHeight + 1,
                $"El precio actual queda completo dentro de la tarjeta y la fila con margen ({currentPriceBounds.Bottom}/{focusedCardBounds.Bottom}/{offersViewport.ActualHeight})");
            SaveReview("banner");

            var previewInfo = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_storePreviewInfo", flags)!.GetValue(window)!;
            var anotherOfferButton = storeItems.First(button => ControllerDescendants(button).OfType<System.Windows.Controls.TextBlock>()
                .Any(text => text.Text == otherOffer.Title));
            anotherOfferButton.Focus(); await Task.Delay(220); window.UpdateLayout();
            Check(ControllerDescendants(previewInfo).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == otherOffer.Title),
                "Mover el foco a otra tarjeta actualiza la información de la previsualización");
            bannerButton.Focus(); await Task.Delay(220); window.UpdateLayout();
            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Confirm]);
            await Task.Delay(100);
            var storeContent = (DependencyObject)typeof(ControllerWindow).GetField("_storeContent", flags)!.GetValue(window)!;
            Check((ControllerStoreRoute)typeof(ControllerWindow).GetField("_storeRoute", flags)!.GetValue(window)!
                    == ControllerStoreRoute.Detail
                && ControllerDescendants(storeContent).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == bannerOffer.Title)
                && ControllerDescendants(storeContent).OfType<System.Windows.Controls.TextBlock>()
                    .Any(text => text.Text.Contains(bannerOffer.Store, StringComparison.OrdinalIgnoreCase)),
                "Confirmar la tarjeta enfocada abre los detalles del juego seleccionado");
            typeof(ControllerWindow).GetMethod("BackControllerStore", flags)!.Invoke(window, null);

            var coverOnly = bannerOffer with { HeroImageUrl = null };
            var coverSnapshot = catalog.Create([StoreItem(coverOnly, "canonical:banner-game"), otherItem], null,
                false, false, "fixture", now);
            snapshotField.SetValue(window, coverSnapshot);
            typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!.Invoke(window, null);
            window.UpdateLayout();
            storeItems = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeItemButtons", flags)!.GetValue(window)!)
                .Cast<System.Windows.Controls.Button>().ToArray();
            var coverArtwork = ControllerDescendants(storeItems[0]).OfType<OfferArtworkImage>()
                .Single(image => image.ExpectedOrientation == OfferArtworkOrientation.PortraitOrSquare);
            Check(coverArtwork.HasLoadedImage && coverArtwork.Stretch == System.Windows.Media.Stretch.Uniform,
                "Cuando solo hay portada vertical, la tarjeta la muestra completa sin recortarla");

            var failedWide = coverOnly with { HeroImageUrl = Path.Combine(imageDirectory, "missing-wide.png") };
            var failedWideSnapshot = catalog.Create([StoreItem(failedWide, "canonical:banner-game"), otherItem], null,
                false, false, "fixture", now);
            snapshotField.SetValue(window, failedWideSnapshot);
            typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!.Invoke(window, null);
            window.UpdateLayout();
            storeItems = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeItemButtons", flags)!.GetValue(window)!)
                .Cast<System.Windows.Controls.Button>().ToArray();
            coverArtwork = ControllerDescendants(storeItems[0]).OfType<OfferArtworkImage>()
                .Single(image => image.ExpectedOrientation == OfferArtworkOrientation.PortraitOrSquare);
            Check(coverArtwork.HasLoadedImage && coverArtwork.Stretch == System.Windows.Media.Stretch.Uniform,
                "Si no hay arte horizontal válido, la portada completa sigue visible en la tarjeta");

            var noImages = coverOnly with { ImageUrl = null, HeroImageUrl = null };
            var noImageSnapshot = catalog.Create([StoreItem(noImages, "canonical:banner-game"), otherItem], null,
                false, false, "fixture", now);
            snapshotField.SetValue(window, noImageSnapshot);
            typeof(ControllerWindow).GetMethod("SetControllerStoreCategory", flags)!.Invoke(window, [ControllerStoreCategory.All]);
            window.UpdateLayout();
            storeItems = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeItemButtons", flags)!.GetValue(window)!)
                .Cast<System.Windows.Controls.Button>().ToArray();
            var noImageCard = storeItems.First(button => Equals(button.Tag, noImages.StableKey));
            noImageCard.Focus();
            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                return Task.FromResult(backdropA.Opacity < .02 && backdropB.Opacity < .02);
            }, TimeSpan.FromSeconds(2));
            window.UpdateLayout();
            var noImageWide = ControllerDescendants(noImageCard).OfType<OfferArtworkImage>()
                .Single(image => image.ExpectedOrientation == OfferArtworkOrientation.Landscape);
            Check(noImageWide.Source is null && ControllerDescendants(noImageCard).OfType<System.Windows.Controls.TextBlock>()
                    .Any(text => text.Text == noImages.Title),
                "Sin imágenes disponibles, la tarjeta conserva un título legible sobre el fondo neutro");
            Check(ControllerDescendants(previewInfo).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == noImages.Title),
                "El juego sin imagen actualiza la previsualización antes de limpiar el fondo anterior");
            Check(backdropA.Opacity < .02 && backdropB.Opacity < .02,
                "Al actualizarse la oferta sin una imagen panorámica, no permanece visible el fondo anterior");
            window.WindowState = WindowState.Normal; window.Width = 1280; window.Height = 720;
            await Task.Delay(180); window.UpdateLayout();
            snapshotField.SetValue(window, snapshot);
            typeof(ControllerWindow).GetMethod("SetControllerStoreCategory", flags)!.Invoke(window, [ControllerStoreCategory.Featured]);
            await Task.Delay(100); window.UpdateLayout();
            typeof(ControllerWindow).GetMethod("AddControllerStoreShelf", flags)!.Invoke(window,
                ["Next offers", new[] { otherItem }, ControllerStoreCategory.All, null]);
            window.UpdateLayout();
            var compactCards = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeItemButtons", flags)!.GetValue(window)!)
                .Cast<System.Windows.Controls.Button>().ToArray();
            compactCards[0].Focus(); await Task.Delay(400); window.UpdateLayout();
            var compactBounds = compactCards[0].TransformToAncestor(offersViewport).TransformBounds(new Rect(compactCards[0].RenderSize));
            var compactShelves = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeCarouselRows", flags)!.GetValue(window)!).Cast<object>().ToArray();
            var compactNext = (System.Windows.Controls.ScrollViewer)compactShelves[1].GetType().GetProperty("Scroller")!.GetValue(compactShelves[1])!;
            var compactNextCard = ControllerDescendants(compactNext).OfType<System.Windows.Controls.Button>().First();
            var compactNextTop = compactNextCard.TransformToAncestor(offersViewport).Transform(new Point()).Y;
            var compactPrice = ControllerDescendants(previewInfo).OfType<System.Windows.Controls.TextBlock>()
                .First(text => text.Text == bannerOffer.CardPriceLabel);
            var compactPriceBounds = compactPrice.TransformToAncestor(previewInfo).TransformBounds(new Rect(compactPrice.RenderSize));
            Check(compactPriceBounds.Bottom <= previewInfo.ActualHeight,
                "El precio de la previsualización permanece completo en una ventana de 720p");
            Check(compactBounds.Top >= 7 && compactBounds.Bottom < offersViewport.ActualHeight - 7
                && compactNextTop < offersViewport.ActualHeight - 30,
                $"A 1280×720 se ven la tarjeta completa y las carátulas de la fila siguiente ({compactBounds.Top}-{compactBounds.Bottom}, siguiente={compactNextTop}, alto={offersViewport.ActualHeight})");
            SaveReview("home-1280");
            typeof(ControllerWindow).GetMethod("UpdateControllerStorePreview", flags)!.Invoke(window, [otherItem]);
            typeof(ControllerWindow).GetMethod("UpdateControllerStorePreview", flags)!.Invoke(window, [bannerItem]);
            var previewDelay = (DispatcherTimer)typeof(ControllerWindow).GetField("_storePreviewDelay", flags)!.GetValue(window)!;
            Check(previewDelay.IsEnabled, "La previsualización aplaza brevemente la carga de la nueva imagen");
            var previewGeneration = (long)typeof(ControllerWindow).GetField("_storePreviewGeneration", flags)!.GetValue(window)!;
            await (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(window, ["Inicio", false])!;
            Check(!previewDelay.IsEnabled
                && (long)typeof(ControllerWindow).GetField("_storePreviewGeneration", flags)!.GetValue(window)! > previewGeneration,
                "Salir de Ofertas cancela la espera y invalida la imagen pendiente");
        }
        finally
        {
            window.Close();
            try { File.Delete(coverPath); } catch (IOException) { }
            try { File.Delete(widePath); } catch (IOException) { }
            try { Directory.Delete(imageDirectory); } catch (IOException) { }
        }

        static ControllerStoreItem StoreItem(GameOffer offer, string productKey) =>
            new(offer, offer.StableKey, productKey, false, null, ControllerSupport.Unknown, null);

        static void SaveImage(string path, byte red, byte green, byte blue, int width, int height)
        {
            var pixels = new byte[width * height * 4];
            for (var offset = 0; offset < pixels.Length; offset += 4)
            {
                pixels[offset] = blue;
                pixels[offset + 1] = green;
                pixels[offset + 2] = red;
                pixels[offset + 3] = 255;
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(path); encoder.Save(file);
        }
    }

    private static async Task RunControllerChecksAsync()
    {
        await RunGameInstallChecksAsync();
        Check(!ControllerLibraryService.Eligible(ControllerSupport.Unknown, true), "Compatibilidad desconocida nunca se incluye");
        Check(!ControllerLibraryService.Eligible(ControllerSupport.Unsupported, true), "Sin soporte nunca se incluye");
        Check(!ControllerLibraryService.Eligible(ControllerSupport.Partial, false) && ControllerLibraryService.Eligible(ControllerSupport.Partial, true), "Soporte parcial requiere opción explícita");
        var fortnite = new GameCopy(1, 1, "Epic", "Fortnite", "", "", "", 0, null, ProviderNamespace: "fn", CatalogItemId: "4fe75bbc5a674f4f9b356b5c90567da5", ArtifactId: "Fortnite");
        var rocket = new GameCopy(2, 2, "Epic", "Sugar", "", "", "", 0, null, ProviderNamespace: "9773aa1aa54f4f7b80e44bef04986cea", CatalogItemId: "530145df28a24424923f5828cc9031a1", ArtifactId: "Sugar");
        var gta = new GameCopy(3, 3, "Epic", "9d2d0eb64d5c44529cece33fe2a46482", "", "", "", 0, null, ProviderNamespace: "0584d2013f0149a791e7b9bad0eec102", CatalogItemId: "6e563a2c0f5f46e3b4e88b5f4ed50cca", ArtifactId: "9d2d0eb64d5c44529cece33fe2a46482");
        Check(VerifiedControllerCatalog.Resolve(fortnite, new Dictionary<string, string>()) == ControllerSupport.Full && VerifiedControllerCatalog.Resolve(rocket, new Dictionary<string, string>()) == ControllerSupport.Full, "Fortnite y Rocket League tienen soporte publicado sin requerir copia de Steam");
        Check(VerifiedControllerCatalog.Resolve(gta, new Dictionary<string, string>()) == ControllerSupport.Partial, "GTA V conserva el soporte parcial y no se anuncia como completo");
        Check(VerifiedControllerCatalog.Find(fortnite with { CatalogItemId = "editor", ArtifactId = "Fortnite_Studio" }) is null, "El espacio de Fortnite no habilita Unreal Editor ni DLC por asociación");
        Check(VerifiedControllerCatalog.Resolve(fortnite, new Dictionary<string, string> { [ControllerLibraryService.OverrideKey(fortnite)] = "Unsupported" }) == ControllerSupport.Unsupported, "La evidencia publicada no anula la corrección manual");
        using (var tags = System.Text.Json.JsonDocument.Parse("{\"tags\":[{\"name\":\"Controller Support\",\"groupName\":\"Features\"}]}"))
            Check(LaunchLess.Desktop.Services.Epic.EpicApiClient.ReadControllerSupport(tags.RootElement) == ControllerSupport.Full, "Las características de Epic importan compatibilidad para cualquier producto");
        using (var tags = System.Text.Json.JsonDocument.Parse("{\"tags\":[{\"name\":\"Single Player\"}]}"))
            Check(LaunchLess.Desktop.Services.Epic.EpicApiClient.ReadControllerSupport(tags.RootElement) == ControllerSupport.Unknown, "La ausencia de etiqueta de mando no inventa soporte");
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Compatible','Windows','','2026-01-01'),(2,'Unknown','Windows','','2026-01-01'),(3,'Partial','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','steam://run/100'),(2,1,'Epic','e',''),(3,2,'Steam','200',''),(4,3,'Equipo','local','');
            """);
        await library.Store.SetPreferenceAsync("controller.support.Steam.100", "Full");
        await library.Store.SetPreferenceAsync("controller.override.Equipo.local", "Partial");
        var service = new ControllerLibraryService(library.Store);
        var all = await service.LoadAsync(false, new("all", "All"));
        Check(all.Count == 1 && all[0].Copies.Count == 1 && all[0].Copies[0].Store == "Steam", "Agrupación excluye copias incompatibles y desconocidas");
        Check((await service.LoadAsync(true, new("all", "All"))).Count == 2, "Solo completos más parciales confirmados");
        await library.Store.SetPreferenceAsync("controller.override.Steam.100", "Unsupported");
        Check((await service.LoadAsync(false, new("all", "All"))).Count == 0, "Corrección manual tiene prioridad sobre la tienda");
        await library.Store.DeletePreferencesAsync(["controller.override.Steam.100"]);
        var preset = new ControllerFilter("id", "Favoritos", Favorites: true, Search: "Compatible");
        await service.SavePresetsAsync([preset]); Check((await service.PresetsAsync()).Single() == preset, "Filtro guardado conserva identidad y opciones");
        var unknown = preset with { Provider = "UnknownProvider", Sort = "UnknownSort", CollectionId = 999 };
        await service.SavePresetsAsync([unknown]);
        Check((await service.PresetsAsync()).Single() == unknown
            && ControllerLibraryService.ProviderOptions(unknown.Provider).Any(option => option.Id == unknown.Provider)
            && ControllerLibraryService.SortOptions(unknown.Sort).Any(option => option.Id == unknown.Sort),
            "Las opciones desconocidas se conservan al editar filtros guardados");
        Check(new[] { "Steam", "Epic", "GOG", "EA", "Ubisoft", "Rockstar", "Amazon", "Equipo", "Emulador" }
            .All(id => ControllerLibraryService.ProviderOptions().Any(option => option.Id == id)),
            "Los filtros incluyen los proveedores actuales y las fuentes locales");
        try { await service.LoadAsync(false, unknown); throw new Exception("Unknown sort accepted"); }
        catch (InvalidOperationException) { Check(true, "Una ordenación desconocida no se reemplaza silenciosamente"); }
        try { await service.LoadAsync(false, preset with { CollectionId = 999 }); throw new Exception("Missing collection accepted"); }
        catch (InvalidOperationException) { Check(true, "Colección eliminada no amplía silenciosamente el filtro"); }
        await library.Store.SetPreferenceAsync("library.controllerPresets", "invalid");
        try { await service.PresetsAsync(); throw new Exception("Invalid JSON accepted"); }
        catch (InvalidOperationException) { Check(true, "Preferencias corruptas tienen error recuperable"); }
        await library.Store.SaveSteamStoreMetadataAsync(1, new(100, new Dictionary<GameMetadataField, string?>(), ControllerSupport.Partial));
        Check(await library.Store.GetPreferenceAsync("controller.support.Steam.100") == "Partial", "Importación Steam guarda soporte por identidad de copia");
        await library.SqlAsync("""
            UPDATE GameCopies SET ProviderNamespace='sandbox',CatalogItemId='catalog',ArtifactId='e' WHERE Id=2;
            INSERT INTO ProviderAccounts(Id,Provider,ExternalAccountId,DisplayName,IsActive) VALUES(99,'Epic','fixture','Fixture',1);
            INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId) VALUES(99,2,1,'2026-10-29','fixture');
            """);
        await library.Store.ApplyEpicCatalogMetadataAsync("fixture", [new(new("sandbox", "catalog", "e", "LIVE", "Compatible"), "Compatible", null, new("Compatible", [], false, null, [], ControllerSupport: ControllerSupport.Full))]);
        Check(await library.Store.GetPreferenceAsync("controller.support.Epic.e") == "Full", "Epic guarda el soporte aunque no publique descripción ni otros metadatos");
        await library.Store.ApplyEpicCatalogMetadataAsync("fixture", [new(new("sandbox", "catalog", "not-owned", "LIVE", "Compatible"), "Compatible", null, new("Compatible", [], false, null, [], ControllerSupport: ControllerSupport.Full))]);
        Check(await library.Store.GetPreferenceAsync("controller.support.Epic.not-owned") is null, "La importación verifica la copia y cuenta antes de asociar soporte");
        await library.Store.DeletePreferencesAsync(["library.controllerPresets"]);
        await library.SqlAsync("""
            WITH RECURSIVE numbers(x) AS (SELECT 10 UNION ALL SELECT x+1 FROM numbers WHERE x<1010)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) SELECT x,'Juego con mando '||x,'Windows','','2026-01-01' FROM numbers;
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) SELECT Id,Id,'Equipo',CAST(Id AS TEXT),'' FROM Games WHERE Id>=10;
            INSERT INTO Preferences(Key,Value) SELECT 'controller.override.Equipo.'||Id,'Full' FROM Games WHERE Id>=10;
            """);
        using var steamHttp = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var api = new SteamWebApiClient(steamHttp);
        var vm = new LaunchLess.Desktop.ViewModels.MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, api), new SteamCredentialStore(library.Store), library.DatabasePath);
        var eligibleGame = (await new ControllerLibraryService(library.Store).LoadAsync(true, new("current", "Biblioteca")))
            .First(game => game.Title == "Juego con mando 10");
        var country = vm.CurrentOfferCountry;
        var stores = vm.CurrentOfferStoreIds;
        var linkedId = Guid.NewGuid().ToString();
        var unsupportedId = Guid.NewGuid().ToString();
        var controllerOffer = new GameOffer("IsThereAnyDeal", linkedId, "Controller sale", GameOfferKind.Discount, OfferProductKind.Game,
            "Steam", country, new OfferMoney(999, "EUR", 2), new OfferMoney(1999, "EUR", 2), 50, $"https://itad.link/{linkedId}/",
            null, null, null, null, linkedId, "IsThereAnyDeal", "https://isthereanydeal.com/", DateTimeOffset.UtcNow);
        var unsupportedOffer = controllerOffer with { OfferId = unsupportedId, Title = "Unsupported game sale", CanonicalGameId = unsupportedId };
        var featuredOffer = controllerOffer with { OfferId = Guid.NewGuid().ToString(), Title = "Cyberpunk 2077", CanonicalGameId = Guid.NewGuid().ToString() };
        await library.Store.LinkOfferToGameAsync(eligibleGame.Id, "IsThereAnyDeal", linkedId);
        await library.Store.LinkOfferToGameAsync(2, "IsThereAnyDeal", unsupportedId);
        vm.ApplyOffersFeed(new LaunchLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, playEntryAnimation: false) { SkipProfileSelector = true };
        window.Show();
        await window.FirstHomeReady.WaitAsync(TimeSpan.FromSeconds(25));
        await Task.Delay(150);
        window.UpdateLayout();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var usesModernPresentation = typeof(ControllerWindow).GetProperty("UsesModernConsolePresentation", flags)!;
        Check(!(bool)usesModernPresentation.GetValue(window)!, "Inicio mantiene la presentación anterior de consola");
        Check(window.TryFindResource("ConsoleCardButton") is Style
            && Application.Current?.TryFindResource("ConsoleCardButton") is null,
            "Los recursos renovados quedan limitados a la ventana de consola");
        var navButtons = ((System.Collections.IDictionary)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!).Values
            .Cast<System.Windows.Controls.Button>().ToArray();
        var navCenters = navButtons.Select(button => button.TransformToAncestor(window).Transform(new Point(button.ActualWidth / 2, 0)).X).ToArray();
        Check(navButtons.Length == 8 && navButtons.All(button => button.ToolTip is null
                && button.HorizontalContentAlignment == HorizontalAlignment.Center
                && Math.Abs(button.Width - 78) < .1)
            && navCenters.Zip(navCenters.Skip(1), (left, right) => right - left).All(gap => Math.Abs(gap - 88) < 1.5),
            "La barra superior reparte ocho destinos principales con cajas iguales, contenido centrado y sin bocadillos");
        Check(((System.Collections.IDictionary)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!).Contains("Capturas"),
            "Capturas está disponible como destino principal de Console");
        Check(((System.Collections.IDictionary)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!).Contains("Navegador"),
            "El navegador se presenta como sección principal del modo mando");
        var browserRoot = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_browserRoot", flags)!.GetValue(window)!;
        Check(browserRoot.RowDefinitions.Count == 3 && browserRoot.Children.Count >= 5,
            "La sección del navegador reserva filas para pestañas, controles, página, estado y teclado");
        var normalizeBrowserUri = typeof(ControllerWindow).GetMethod("TryNormalizeBrowserUri", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        bool IsSafeBrowserUri(string value)
        {
            object?[] arguments = [value, null];
            return (bool)normalizeBrowserUri.Invoke(null, arguments)! && arguments[1] is Uri;
        }
        Check(IsSafeBrowserUri("https://www.google.com/search?q=launcher") && IsSafeBrowserUri("http://example.com/"),
            "El navegador permite direcciones web HTTP y HTTPS");
        Check(!IsSafeBrowserUri("javascript:alert(1)") && !IsSafeBrowserUri("https://user:secret@example.com/") && !IsSafeBrowserUri("https://example.com:80/"),
            "El navegador rechaza esquemas activos, credenciales embebidas y puertos inesperados");
        var browserAxis = typeof(ControllerWindow).GetMethod("BrowserAxis", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Check((float)browserAxis.Invoke(null, [(short)5000])! == 0 && (float)browserAxis.Invoke(null, [short.MaxValue])! > .9f
                && (float)browserAxis.Invoke(null, [short.MinValue])! < -.9f,
            "El puntero analógico filtra la zona muerta y conserva ambos sentidos");
        var nativeInput = typeof(WebViewInput).GetNestedType("NativeInput", System.Reflection.BindingFlags.NonPublic)!;
        Check(System.Runtime.InteropServices.Marshal.SizeOf(nativeInput) == (IntPtr.Size == 8 ? 40 : 28),
            "La estructura Win32 para enviar pulsaciones tiene el tamaño correcto en x86 y x64");
        var initialCovers = (System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!;
        Check(initialCovers.Count > 0 && initialCovers.Cast<System.Windows.Controls.Button>().All(button => button.ToolTip is null),
            "El foco sobre las portadas no muestra cuadros de texto emergentes");
        var go = typeof(ControllerWindow).GetMethod("Go", flags)!;
        window.WindowState = WindowState.Normal;
        window.Width = 1920; window.Height = 1080;
        window.UpdateLayout();
        var expectedLibraryPageSize = (int)typeof(ControllerWindow).GetProperty("LibraryPageSize", flags)!.GetValue(window)!;
        go.Invoke(window, ["Biblioteca"]);
        try { await WaitUntilAsync(() => Task.FromResult(((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Count == expectedLibraryPageSize), TimeSpan.FromSeconds(15)); }
        catch (Exception error)
        {
            var screen = typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window);
            var gamesCount = ((System.Collections.ICollection)typeof(ControllerWindow).GetField("_games", flags)!.GetValue(window)!).Count;
            var coverCount = ((System.Collections.ICollection)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Count;
            var notice = ((System.Windows.Controls.TextBlock)typeof(ControllerWindow).GetField("_notice", flags)!.GetValue(window)!).Text;
            throw new InvalidOperationException($"Console library render timed out (screen={screen}, games={gamesCount}, covers={coverCount}, expected={expectedLibraryPageSize}, width={window.Width}, actualWidth={window.ActualWidth}, height={window.Height}, actualHeight={window.ActualHeight}, notice={notice})", error);
        }
        var covers = (System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!;
        Check(covers.Count == expectedLibraryPageSize && covers.Count <= 20,
            "Biblioteca crea únicamente las tarjetas de la página visible del mando");
        Check((bool)usesModernPresentation.GetValue(window)!, "Biblioteca activa la presentación renovada");
        var firstLibraryCard = (System.Windows.Controls.Button)covers[0]!;
        Check(ReferenceEquals(firstLibraryCard.Style, window.TryFindResource("ConsoleCardButton")),
            "Las carátulas de Biblioteca usan la tarjeta compartida");
        firstLibraryCard.Focus(); await Task.Delay(160);
        var libraryCardScale = ((TransformGroup)firstLibraryCard.RenderTransform).Children.OfType<ScaleTransform>().Single();
        Check(Math.Abs(libraryCardScale.ScaleX - 1) < .001 && Math.Abs(libraryCardScale.ScaleY - 1) < .001,
            "En Biblioteca el foco no amplía las carátulas");
        var headerButtons = (Dictionary<string, System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!;
        Check(headerButtons["Biblioteca"].Background is SolidColorBrush { Color.A: 0 }
            && headerButtons["Biblioteca"].Foreground is SolidColorBrush activeBrush
            && headerButtons["Inicio"].Foreground is SolidColorBrush inactiveBrush && activeBrush.Color != inactiveBrush.Color,
            "La sección activa usa acento sin fondo azul");
        bool HeaderColorsAgree() => headerButtons.Values.All(button =>
            button.Content is System.Windows.Controls.StackPanel content
            && button.Foreground is SolidColorBrush foreground
            && content.Children.OfType<System.Windows.Controls.TextBlock>().Single().Foreground is SolidColorBrush label
            && content.Children.OfType<System.Windows.Shapes.Path>().Single().Stroke is SolidColorBrush icon
            && window.TryFindResource("ConsoleIconBrush") is SolidColorBrush iconBrush
            && foreground.Color == label.Color && icon.Color == iconBrush.Color);
        Check(HeaderColorsAgree(), "Las etiquetas indican la sección y los iconos usan el color configurado en Biblioteca");
        var controllerInput = typeof(ControllerWindow).GetMethod("Input", flags)!;
        var utilityPanel = (System.Windows.Controls.Panel)typeof(ControllerWindow).GetField("_utilities", flags)!.GetValue(window)!;
        navButtons.Last().Focus(); controllerInput.Invoke(window, [ControllerAction.Right]);
        Check(utilityPanel.IsKeyboardFocusWithin, "Desde la última sección se puede llegar a Buscar, Actualizar y Menú");

        var navigationButtons = (Dictionary<string, System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!;
        var transitionPendingField = typeof(ControllerWindow).GetField("_screenTransitionPending", flags)!;
        var transitionRunningField = typeof(ControllerWindow).GetField("_achievementTransitionRunning", flags)!;
        var contentHostElement = (UIElement)typeof(ControllerWindow).GetField("_contentHost", flags)!.GetValue(window)!;
        async Task WaitTransitionAsync()
        {
            await WaitUntilAsync(() => Task.FromResult(!(bool)transitionPendingField.GetValue(window)!
                && !(bool)transitionRunningField.GetValue(window)!
                && contentHostElement.Opacity >= .99), TimeSpan.FromSeconds(5));
            await Task.Delay(50);
            window.UpdateLayout();
        }
        go.Invoke(window, ["Inicio"]);
        await WaitTransitionAsync();
        Check(HeaderColorsAgree(), "Volver a Inicio conserva el color configurado de iconos y actualiza las etiquetas");
        navigationButtons["Inicio"].Focus();
        controllerInput.Invoke(window, [ControllerAction.Down]);
        await Task.Delay(200);
        Check(System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button { Tag: long },
            "Bajar a los juegos enfoca una portada en lugar del contenedor de desplazamiento");
        go.Invoke(window, ["Biblioteca"]);
        await WaitTransitionAsync();
        covers = (System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!;
        navigationButtons["Biblioteca"].Focus();
        controllerInput.Invoke(window, [ControllerAction.Down]);
        await Task.Delay(250);
        var libraryFocusFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        Check(covers.Cast<System.Windows.Controls.Button>().Any(button => button.IsKeyboardFocusWithin)
            && libraryFocusFrame.Visibility == Visibility.Visible, "Bajar desde Biblioteca mantiene el marco exterior sobre un juego");
        navigationButtons["Tiendas"].Focus();
        controllerInput.Invoke(window, [ControllerAction.Right]);
        Check(navigationButtons["Descargas"].IsKeyboardFocused, "La navegación superior permite enfocar Descargas después de Tiendas");
        controllerInput.Invoke(window, [ControllerAction.Confirm]);
        await WaitTransitionAsync();
        Check((string)typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window)! == "Descargas"
            && ControllerDescendants(window).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text.Contains("La cola está vacía")),
            "Descargas se abre sin tareas y explica que la cola está vacía");
        navigationButtons["Descargas"].Focus();
        controllerInput.Invoke(window, [ControllerAction.Right]);
        Check(navigationButtons["Capturas"].IsKeyboardFocused, "Desde Descargas se continúa a Capturas");
        controllerInput.Invoke(window, [ControllerAction.Confirm]); await WaitTransitionAsync();
        Check((string)typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window)! == "Capturas",
            "Confirmar Capturas abre la biblioteca personal en Console");
        navigationButtons["Capturas"].Focus();
        controllerInput.Invoke(window, [ControllerAction.Right]);
        Check(navigationButtons["Navegador"].IsKeyboardFocused, "Desde Capturas se continúa al Navegador");
        vm.ApplyOffersFeed(new OfferFeedSnapshot([controllerOffer, unsupportedOffer, featuredOffer], DateTimeOffset.UtcNow, false, "Fixture multitienda", false,
            new Dictionary<string, DateTimeOffset> { ["IsThereAnyDeal"] = DateTimeOffset.UtcNow }));
        go.Invoke(window, ["Ofertas"]);
        await WaitTransitionAsync();
        await WaitUntilAsync(() => Task.FromResult(((ControllerStoreSnapshot?)typeof(ControllerWindow).GetField("_storeSnapshot", flags)!.GetValue(window))?.All.Count == 3), TimeSpan.FromSeconds(15));
        var storeSnapshot = (ControllerStoreSnapshot)typeof(ControllerWindow).GetField("_storeSnapshot", flags)!.GetValue(window)!;
        var supportedOffers = ControllerStoreCatalogService.Query(storeSnapshot, new(ControllerStoreCategory.All, Support: ControllerStoreSupportFilter.Supported));
        Check(storeSnapshot.All.Count == 3 && storeSnapshot.Featured.Count == 1 && supportedOffers.Count == 1 && supportedOffers[0].OwnedGameId == eligibleGame.Id,
            "La tienda incluye ofertas sin exigir vínculo y filtra mando con evidencia exacta");
        var fanatical = controllerOffer with { Provider = "GreenManGaming", OfferId = Guid.NewGuid().ToString(), Store = "Fanatical" };
        var fanaticalItem = new ControllerStoreItem(fanatical, fanatical.StableKey, fanatical.StableKey, false, null, ControllerSupport.Unknown, null);
        var popularity = OfferPopularityCatalog.LoadBuiltIn();
        var filteredSnapshot = new ControllerStoreCatalogService(new OfferEditorialSelector(popularity)).Create(
            storeSnapshot.All.Append(fanaticalItem), new Dictionary<string, DateTimeOffset> { ["IsThereAnyDeal"] = DateTimeOffset.UtcNow },
            false, false, "fixture", DateTimeOffset.UtcNow);
        Check(filteredSnapshot.All.All(item => !item.Offer.Store.Equals("Fanatical", StringComparison.OrdinalIgnoreCase)),
            "La tienda excluye Fanatical también al proyectar promociones de otras fuentes");
        var storeRoot = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_storeRoot", flags)!.GetValue(window)!;
        var storeToolbar = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_storeToolbar", flags)!.GetValue(window)!;
        var storeTabs = (List<System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_storeStoreTabButtons", flags)!.GetValue(window)!;
        var storeShelves = ((System.Collections.IEnumerable)typeof(ControllerWindow).GetField("_storeCarouselRows", flags)!.GetValue(window)!).Cast<object>().Count();
        Check(storeRoot.Visibility == Visibility.Visible && storeTabs.Count > 0 && storeShelves > 0
            && Grid.GetRow(storeToolbar) == 0 && ControllerDescendants(storeToolbar).OfType<System.Windows.Controls.Button>().Any(),
            "La portada integra selector de tiendas en cabecera y categorías en carruseles");
        var renderStore = typeof(ControllerWindow).GetMethod("RenderControllerStore", flags)!;
        renderStore.Invoke(window, null); renderStore.Invoke(window, null);
        Check(storeSnapshot.Featured.Count > 0, "La portada destacada tolera repintados consecutivos al cambiar la distribución de ventana");
        var detailMethod = typeof(ControllerWindow).GetMethod("OpenControllerStoreDetail", flags)!;
        detailMethod.Invoke(window, [supportedOffers[0]]); await Task.Delay(100);
        Check((LaunchLess.Desktop.Models.ControllerStoreRoute)typeof(ControllerWindow).GetField("_storeRoute", flags)!.GetValue(window)!
            == LaunchLess.Desktop.Models.ControllerStoreRoute.Detail,
            "La tarjeta abre ficha completa manteniendo el producto seleccionado");
        typeof(ControllerWindow).GetMethod("BackControllerStore", flags)!.Invoke(window, null);
        Check((LaunchLess.Desktop.Models.ControllerStoreRoute)typeof(ControllerWindow).GetField("_storeRoute", flags)!.GetValue(window)!
            == LaunchLess.Desktop.Models.ControllerStoreRoute.Browse,
            "Volver de una ficha restaura la vista de tienda");
        var output = Path.Combine("artifacts", "controller-ui"); Directory.CreateDirectory(output);
        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
        {
            window.WindowState = WindowState.Normal; window.Width = size.Item1; window.Height = size.Item2; window.UpdateLayout(); await Task.Delay(120);
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, $"store-{size.Item1}.png")); encoder.Save(file);
        }
        go.Invoke(window, ["Biblioteca"]); await WaitTransitionAsync();
        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
        {
            window.WindowState = WindowState.Normal; window.Width = size.Item1; window.Height = size.Item2; window.UpdateLayout(); await Task.Delay(100);
            typeof(ControllerWindow).GetMethod("RenderCore", flags)!.Invoke(window, null);
            window.UpdateLayout();
            var expectedColumns = (int)typeof(ControllerWindow).GetProperty("LibraryColumns", flags)!.GetValue(window)!;
            var expectedRows = (int)typeof(ControllerWindow).GetProperty("LibraryRows", flags)!.GetValue(window)!;
            var visibleCovers = ((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Cast<System.Windows.Controls.Button>().ToArray();
            Check(visibleCovers.Length == expectedColumns * expectedRows && visibleCovers.Length <= 20,
                $"La página adapta el número de juegos al espacio visible ({window.ActualWidth}x{window.ActualHeight}: {visibleCovers.Length}/{expectedColumns}x{expectedRows})");
            var grid = (System.Windows.Controls.Primitives.UniformGrid)VisualTreeHelper.GetParent(visibleCovers[0]);
            Check(grid.Rows == expectedRows && grid.Columns == expectedColumns, "La cuadrícula conserva las filas y columnas calculadas para la vista");
            var pager = (FrameworkElement)typeof(ControllerWindow).GetField("_libraryPager", flags)!.GetValue(window)!;
            var pagerBounds = pager.TransformToAncestor(window).TransformBounds(new Rect(pager.RenderSize));
            Check(pagerBounds.Right > window.ActualWidth - 60 && pagerBounds.Bottom > window.ActualHeight - 100,
                "Las flechas y el contador quedan abajo a la derecha");
            Check(visibleCovers.All(card => card.TransformToAncestor(window).TransformBounds(new Rect(card.RenderSize)).Bottom < pagerBounds.Top),
                "Las portadas no se solapan con la paginación");
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, $"library-{size.Item1}.png")); encoder.Save(file);
        }
        typeof(ControllerWindow).GetMethod("Search", flags)!.Invoke(window, null); await Task.Delay(280);
        var search = typeof(ControllerWindow).GetField("_searchOverlay", flags)!.GetValue(window)!;
        var searchQuery = search.GetType().GetProperty("Query")!;
        var searchBounds = ((FrameworkElement)search).TransformToAncestor(window).TransformBounds(new Rect(((FrameworkElement)search).RenderSize));
        Check(search.GetType().Name == "ConsoleSearchOverlay" && searchBounds.Width >= window.ActualWidth - 1 && searchBounds.Height >= window.ActualHeight - 1,
            $"Buscar cubre la pantalla con el buscador ({searchBounds.Width:0}x{searchBounds.Height:0} de {window.ActualWidth:0}x{window.ActualHeight:0})");
        controllerInput.Invoke(window, [ControllerAction.Confirm]);
        Check((string)searchQuery.GetValue(search)! == "q", "El mando escribe la tecla enfocada al abrir (q)");
        controllerInput.Invoke(window, [ControllerAction.Context]);
        controllerInput.Invoke(window, [ControllerAction.Up]);
        controllerInput.Invoke(window, [ControllerAction.Confirm]);
        Check((string)searchQuery.GetValue(search)! == "1", "X borra y arriba lleva a la fila de números");
        window.UpdateLayout();
        var searchImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); searchImage.Render(window);
        var searchEncoder = new PngBitmapEncoder(); searchEncoder.Frames.Add(BitmapFrame.Create(searchImage));
        using (var file = File.Create(Path.Combine(output, "console-search.png"))) searchEncoder.Save(file);
        controllerInput.Invoke(window, [ControllerAction.Back]);
        Check(typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is null
            && typeof(ControllerWindow).GetField("_searchOverlay", flags)!.GetValue(window) is null,
            "Volver cierra el buscador y restaura la navegación");
        var filterField = typeof(ControllerWindow).GetField("_filter", flags)!;
        typeof(ControllerWindow).GetMethod("Search", flags)!.Invoke(window, null); await Task.Delay(300);
        search = typeof(ControllerWindow).GetField("_searchOverlay", flags)!.GetValue(window)!;
        search.GetType().GetMethod("Type")!.Invoke(search, [eligibleGame.Title]);
        await Task.Delay(220);
        controllerInput.Invoke(window, [ControllerAction.Menu]); await WaitTransitionAsync();
        Check(((Game?)typeof(ControllerWindow).GetField("_detail", flags)!.GetValue(window))?.Id == eligibleGame.Id
            && ((ControllerFilter)filterField.GetValue(window)!).Search == "",
            "Abrir el primer resultado lleva a la página del juego sin filtrar la biblioteca");
        typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(window, null);
        go.Invoke(window, ["Ajustes"]); await WaitTransitionAsync();
        typeof(ControllerWindow).GetMethod("Search", flags)!.Invoke(window, null); await Task.Delay(50);
        var settingHits = (System.Collections.IEnumerable)typeof(ControllerWindow).GetMethod("FindSearchSettings", flags)!.Invoke(window, [LocalizationService.Translate("Contraste alto")])!;
        var firstSetting = settingHits.Cast<object>().FirstOrDefault();
        Check(firstSetting is not null && (string)firstSetting.GetType().GetProperty("Title")!.GetValue(firstSetting)! == LocalizationService.Translate("Contraste alto"),
            "El buscador de Ajustes encuentra un ajuste por su nombre");
        if (firstSetting is not null) ((Action)firstSetting.GetType().GetProperty("Open")!.GetValue(firstSetting)!)();
        await WaitTransitionAsync(); await Task.Delay(120);
        Check((string)typeof(ControllerWindow).GetField("_settingsCategory", flags)!.GetValue(window)! == "accessibility"
            && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement { Tag: "high-contrast" },
            "Elegir un ajuste abre su página con el ajuste enfocado");
        typeof(ControllerWindow).GetField("_settingsCategory", flags)!.SetValue(window, "");
        go.Invoke(window, ["Inicio"]); await WaitTransitionAsync();
        go.Invoke(window, ["Biblioteca"]); await WaitTransitionAsync();
        typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(window, eligibleGame);
        typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!.Invoke(window, null);
        await WaitTransitionAsync();
        var background = (System.Windows.Controls.Image)typeof(ControllerWindow).GetField("_background", flags)!.GetValue(window)!;
        var scrim = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_scrim", flags)!.GetValue(window)!;
        var body = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_body", flags)!.GetValue(window)!;
        var gameBands = (System.Collections.ICollection)typeof(ControllerWindow).GetField("_gameBands", flags)!.GetValue(window)!;
        Check((background.Visibility == Visibility.Visible ? background.Opacity > .8 && scrim.Opacity > 0 : background.Opacity == 0 && scrim.Opacity == 0)
            && body.Children.OfType<System.Windows.Controls.StackPanel>().Any()
            && gameBands.Count >= 2,
            "La ficha adapta el fondo disponible y organiza las bandas de información y progreso");
        var youtubeEditor = (Task)typeof(ControllerWindow).GetMethod("SetConsoleYouTubeTrailerAsync", flags)!.Invoke(window, [eligibleGame])!;
        await youtubeEditor;
        window.UpdateLayout();
        await Task.Delay(100);
        var youtubeModal = (FrameworkElement)typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window)!;
        var youtubeInputs = ControllerDescendants(youtubeModal).OfType<System.Windows.Controls.TextBox>().ToArray();
        var youtubeKeys = ControllerDescendants(youtubeModal).OfType<System.Windows.Controls.Button>()
            .Select(button => button.Content as string).Where(value => value is not null).ToHashSet();
        Check(youtubeInputs.Any(input => input.Text.StartsWith("https://youtu.be/", StringComparison.Ordinal))
            && youtubeKeys.Contains("a") && youtubeKeys.Contains("A") && youtubeKeys.Contains("_") && youtubeKeys.Contains("-"),
            "El editor de YouTube de Console ofrece teclado para URLs e identificadores sensibles a mayúsculas");
        controllerInput.Invoke(window, [ControllerAction.Back]);
        Check(typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is null,
            "El mando puede cerrar el editor de enlaces de YouTube");
        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
        {
            window.WindowState = WindowState.Normal; window.Width = size.Item1; window.Height = size.Item2; window.UpdateLayout(); await Task.Delay(100);
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, $"game-detail-{size.Item1}.png")); encoder.Save(file);
        }
        var gameOptions = ControllerDescendants(window).OfType<System.Windows.Controls.Button>().First(button =>
            button.IsVisible && Equals(button.Tag, "console-game-options"));
        gameOptions.Focus(); controllerInput.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(120); window.UpdateLayout();
        var optionsModal = (FrameworkElement)typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window)!;
        Check(ControllerDescendants(optionsModal).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == eligibleGame.Title),
            "Opciones del juego abre el panel de acciones de la ficha");
        controllerInput.Invoke(window, [ControllerAction.Back]); await Task.Delay(60); window.UpdateLayout();
        Check(gameOptions.IsKeyboardFocused, "Cerrar las opciones del juego devuelve el foco al botón de opciones");
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null);
        await WaitTransitionAsync();
        Check(typeof(ControllerWindow).GetField("_detail", flags)!.GetValue(window) is null, "Volver desde la ficha regresa a la biblioteca de mando");
        await WaitUntilAsync(() =>
        {
            window.UpdateLayout();
            return Task.FromResult(((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!)
                .Cast<System.Windows.Controls.Button>().Any(button => button.IsVisible));
        }, TimeSpan.FromSeconds(5));
        var libraryAnchorCard = ((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!)
            .Cast<System.Windows.Controls.Button>().First(button => button.IsVisible);
        libraryAnchorCard.Focus(); window.UpdateLayout();
        typeof(ControllerWindow).GetMethod("Context", flags)!.Invoke(window, [eligibleGame, libraryAnchorCard]);
        await Task.Delay(80); window.UpdateLayout();
        var actionMenu = (FrameworkElement)typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window)!;
        Check(!ControllerDescendants(actionMenu).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == eligibleGame.Title),
            "El menú contextual anclado omite el nombre del juego");
        var anchorBounds = libraryAnchorCard.TransformToAncestor(window).TransformBounds(new Rect(libraryAnchorCard.RenderSize));
        var menuBounds = actionMenu.TransformToAncestor(window).TransformBounds(new Rect(actionMenu.RenderSize));
        Check(actionMenu.ActualWidth <= 440 && Math.Abs(menuBounds.Left - anchorBounds.Left) < 100
            && (Math.Abs(menuBounds.Top - anchorBounds.Bottom - 8) < 2 || Math.Abs(anchorBounds.Top - menuBounds.Bottom - 8) < 2),
            "El menú contextual abre un panel compacto pegado al elemento anclado");
        var menuImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); menuImage.Render(window);
        var menuEncoder = new PngBitmapEncoder(); menuEncoder.Frames.Add(BitmapFrame.Create(menuImage));
        using (var file = File.Create(Path.Combine(output, "anchored-actions.png"))) menuEncoder.Save(file);
        controllerInput.Invoke(window, [ControllerAction.Back]); await Task.Delay(60); window.UpdateLayout();
        Check(libraryAnchorCard.IsKeyboardFocused, "Cerrar el menú contextual devuelve el foco a la portada anclada");
        void CaptureInteraction(string name)
        {
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file);
        }
        var inputAction = typeof(ControllerWindow).GetMethod("Input", flags)!;
        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
        {
            window.WindowState = WindowState.Normal; window.Width = size.Item1; window.Height = size.Item2;
            go.Invoke(window, ["Perfil"]); await WaitTransitionAsync();
            var profileLayout = ((System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_body", flags)!.GetValue(window)!).Children
                .OfType<System.Windows.Controls.Grid>().Single(grid => grid.Children.Count == 2);
            Check(profileLayout.ColumnDefinitions.Count == 2,
                $"El perfil usa dos columnas a {size.Item1:0}×{size.Item2:0}");
            var chooseAvatarButton = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
                .Single(button => AutomationProperties.GetName(button) == LocalizationService.Translate("Elige una imagen desde este PC"));
            Check(chooseAvatarButton.Content is System.Windows.Controls.TextBlock { TextWrapping: TextWrapping.Wrap },
                "La acción de elegir avatar admite dos líneas y conserva su nombre accesible");
            CaptureInteraction($"profile-controller-{size.Item1:0}");
        }
        foreach (var scopeId in new[] { "controller", "all", "controller" })
        {
            var scopeRow = ControllerDescendants(window).OfType<System.Windows.Controls.Button>().Single(button => Equals(button.Tag, "profile-scope"));
            var summaryPanel = (System.Windows.Controls.StackPanel)((System.Windows.Controls.Grid)scopeRow.Parent).Parent;
            scopeRow.Focus();
            scopeRow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await Task.Delay(100);
            if (scopeId == "controller")
            {
                var currentProfileFocus = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
                Check(currentProfileFocus is System.Windows.Controls.Button initialScopeOption
                    && Equals(initialScopeOption.Tag, "selector-option-all"),
                    $"El selector de perfil abre con el valor actual enfocado (foco: {currentProfileFocus?.Tag ?? currentProfileFocus?.GetType().Name ?? "ninguno"})");
            }
            var scopeOption = ControllerDescendants(window).OfType<System.Windows.Controls.Button>().Single(button => Equals(button.Tag, "selector-option-" + scopeId));
            scopeOption.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await Task.Delay(350);
            var activityMetricGridCount = ControllerDescendants(summaryPanel).OfType<System.Windows.Controls.Grid>()
                .Count(grid => grid.RowDefinitions.Count >= 2 && grid.ColumnDefinitions.Count == 2);
            Check(activityMetricGridCount == 1,
                $"Cambiar el alcance reemplaza las estadísticas sin duplicar bloques (grids: {activityMetricGridCount})");
            scopeRow.Focus(); inputAction.Invoke(window, [ControllerAction.Down]); await Task.Delay(50);
            Check(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement profileFocus
                && Equals(profileFocus.Tag, "profile:choose-image"),
                "Desde el alcance, abajo devuelve el foco a elegir imagen");
        }
        var avatar = new System.Windows.Controls.Image();
        var initials = new System.Windows.Controls.TextBlock();
        var removeAvatar = new System.Windows.Controls.Button();
        var avatarSource = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 255, 90, 30, 255, 255, 90, 30, 255, 255, 90, 30, 255, 255, 90, 30, 255 }, 8);
        await (Task)typeof(ControllerWindow).GetMethod("SaveProfileAvatarAsync", flags)!.Invoke(window,
            [avatarSource, (Func<Rect>)(() => new Rect(0, 0, 420, 420)), avatar, initials, removeAvatar])!;
        Check(avatar.Source is not null, "Guardar la foto actualiza el avatar del perfil");
        CaptureInteraction("profile-avatar");
        await (Task)typeof(ControllerWindow).GetMethod("RemoveProfileAvatarAsync", flags)!.Invoke(window,
            [avatar, initials, new System.Windows.Controls.TextBlock { Text = "Jugador" }, removeAvatar])!;
        Check(avatar.Source is null, "Quitar la foto restaura las iniciales del perfil");
        var originalTextScale = await library.Store.GetPreferenceAsync("controller.textScale") ?? "100";
        var originalHighContrast = await library.Store.GetPreferenceAsync("controller.highContrast") ?? "false";
        System.Windows.Controls.Control SettingsControl(string id) => ControllerDescendants(window).OfType<System.Windows.Controls.Control>()
            .First(control => Equals(control.Tag, id) && control.IsVisible);
        go.Invoke(window, ["Ajustes"]); await WaitTransitionAsync();
        var accessibilityCategory = SettingsControl("category-accessibility");
        accessibilityCategory.Focus();
        await Task.Delay(250);
        var stationaryFocusLayouts = 0;
        EventHandler countFocusLayouts = (_, _) => stationaryFocusLayouts++;
        window.LayoutUpdated += countFocusLayouts;
        await Task.Delay(250);
        window.LayoutUpdated -= countFocusLayouts;
        Check(stationaryFocusLayouts < 1000, "Una fila enfocada quieta no provoca un bucle continuo de layout");
        accessibilityCategory.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await WaitTransitionAsync(); window.UpdateLayout();
        Check(Equals(typeof(ControllerWindow).GetField("_settingsCategory", flags)!.GetValue(window), "accessibility"),
            "Aceptar abre la categoría de accesibilidad desde la raíz de ajustes");
        var textScaleRow = SettingsControl("text-scale");
        var contrastToggle = SettingsControl("high-contrast");
        Check(Math.Abs(textScaleRow.ActualWidth - contrastToggle.ActualWidth) < 1,
            "Las filas selectoras ocupan el mismo ancho que las filas de ajustes vecinas");
        textScaleRow.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(50); window.UpdateLayout();
        var scaleOptions = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
            .Where(button => button.Tag is string tag && tag.StartsWith("selector-option-", StringComparison.Ordinal)).ToArray();
        var selectorFocusFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        var selectorFocusWidth = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.WidthProperty);
        var selectorFocusHeight = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.HeightProperty);
        Check(!selectorFocusWidth.IsAnimated && !selectorFocusHeight.IsAnimated,
            "Abrir un selector actualiza el tamaño del indicador sin animarlo");
        await Task.Delay(70);
        Check(scaleOptions.Length == 4 && System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button selectedScale
                && Equals(selectedScale.Tag, "selector-option-" + originalTextScale),
            "El selector de texto presenta sus cuatro tamaños y enfoca la opción actual");
        typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null); await Task.Delay(50); window.UpdateLayout();
        selectorFocusWidth = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.WidthProperty);
        selectorFocusHeight = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.HeightProperty);
        Check((await library.Store.GetPreferenceAsync("controller.textScale") ?? "100") == originalTextScale
                && Equals(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement cancelledFocus ? cancelledFocus.Tag : null, "text-scale")
                && !selectorFocusWidth.IsAnimated && !selectorFocusHeight.IsAnimated,
            "Cancelar el selector conserva el valor, devuelve el foco a la fila y ajusta el indicador sin animarlo");
        var focusSettingsField = typeof(ControllerWindow).GetField("_accessibilitySettings", flags)!;
        var originalFocusSettings = (ConsoleAccessibilitySettings)focusSettingsField.GetValue(window)!;
        var applyFocusAppearance = typeof(ControllerWindow).GetMethod("ApplyConsoleFocusAppearance", flags)!;
        var focusColors = new (ConsoleFocusColor Color, Color Value)[]
        {
            (ConsoleFocusColor.White, Colors.White),
            (ConsoleFocusColor.Gray, Color.FromRgb(0xB3, 0xB3, 0xB3)),
            (ConsoleFocusColor.Accent, ((SolidColorBrush)window.Resources["AccentBrush"]).Color)
        };
        foreach (var style in Enum.GetValues<ConsoleFocusStyle>())
        foreach (var focusColor in focusColors)
        {
            focusSettingsField.SetValue(window, originalFocusSettings with { FocusStyle = style, FocusColor = focusColor.Color });
            applyFocusAppearance.Invoke(window, null);
            if (style == ConsoleFocusStyle.Frame)
                Check(selectorFocusFrame.BorderBrush is SolidColorBrush frameBrush && frameBrush.Color == focusColor.Value
                    && selectorFocusFrame.Background is SolidColorBrush frameBackground && frameBackground.Color.A == 0,
                    $"El marco aplica el color configurado: {focusColor.Color}");
            else
                Check(selectorFocusFrame.Background is SolidColorBrush backgroundBrush
                    && backgroundBrush.Color == Color.FromArgb(88, focusColor.Value.R, focusColor.Value.G, focusColor.Value.B)
                    && selectorFocusFrame.BorderThickness == new Thickness(0)
                    && selectorFocusFrame.BorderBrush is SolidColorBrush backgroundBorder && backgroundBorder.Color.A == 0,
                    $"El fondo aplica el color configurado sin marco: {focusColor.Color}");
        }
        focusSettingsField.SetValue(window, originalFocusSettings);
        applyFocusAppearance.Invoke(window, null);
        var reducedMotionField = typeof(ControllerWindow).GetField("_reducedMotion", flags)!;
        var originalReducedMotion = (bool)reducedMotionField.GetValue(window)!;
        foreach (var reducedMotion in new[] { false, true })
        {
            reducedMotionField.SetValue(window, reducedMotion);
            SettingsControl("text-scale").Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(50); window.UpdateLayout();
            selectorFocusWidth = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.WidthProperty);
            selectorFocusHeight = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.HeightProperty);
            Check(System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button motionOption
                    && Equals(motionOption.Tag, "selector-option-" + originalTextScale)
                    && !selectorFocusWidth.IsAnimated && !selectorFocusHeight.IsAnimated,
                $"El selector mantiene el foco y ajusta el tamaño sin animación con movimiento reducido={reducedMotion}");
            typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null); await Task.Delay(50); window.UpdateLayout();
            selectorFocusWidth = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.WidthProperty);
            selectorFocusHeight = System.Windows.DependencyPropertyHelper.GetValueSource(selectorFocusFrame, FrameworkElement.HeightProperty);
            Check(Equals(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement motionReturn ? motionReturn.Tag : null, "text-scale")
                    && !selectorFocusWidth.IsAnimated && !selectorFocusHeight.IsAnimated,
                $"Cerrar el selector restaura su fila sin animar el tamaño con movimiento reducido={reducedMotion}");
        }
        reducedMotionField.SetValue(window, originalReducedMotion);
        SettingsControl("text-scale").Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(100);
        scaleOptions = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
            .Where(button => button.Tag is string tag && tag.StartsWith("selector-option-", StringComparison.Ordinal)).ToArray();
        var largerText = scaleOptions.Single(button => Equals(button.Tag, "selector-option-125"));
        largerText.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(250); window.UpdateLayout();
        Check(await library.Store.GetPreferenceAsync("controller.textScale") == "125"
                && Equals(typeof(ControllerWindow).GetField("_settingsCategory", flags)!.GetValue(window), "accessibility")
                && Equals(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focusedRow ? focusedRow.Tag : null, "text-scale"),
            "Guardar el tamaño de texto persiste la opción y restaura su fila enfocada");
        if (originalTextScale != "125")
        {
            SettingsControl("text-scale").Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(100);
            var restoreScale = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
                .Single(button => Equals(button.Tag, "selector-option-" + originalTextScale));
            restoreScale.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(200);
            Check(await library.Store.GetPreferenceAsync("controller.textScale") == originalTextScale,
                "La prueba restaura el tamaño de texto guardado antes de ejecutarse");
        }
        var highContrast = (System.Windows.Controls.CheckBox)SettingsControl("high-contrast");
        Check(AutomationProperties.GetName(highContrast) == LocalizationService.Translate("Contraste alto")
                && AutomationProperties.GetItemStatus(highContrast) == LocalizationService.Translate(originalHighContrast == "true" ? "Activado" : "Desactivado"),
            "La casilla de contraste expone nombre y estado accesibles");
        if (originalHighContrast == "true")
        {
            highContrast.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(180);
            highContrast = (System.Windows.Controls.CheckBox)SettingsControl("high-contrast");
        }
        Check(AutomationProperties.GetItemStatus(highContrast) == LocalizationService.Translate("Desactivado"),
            "La prueba prepara el contraste normal sin perder la preferencia inicial");
        highContrast.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(220); window.UpdateLayout();
        Check(await library.Store.GetPreferenceAsync("controller.highContrast") == "true"
                && ((SolidColorBrush)window.Resources["CanvasBrush"]).Color == Colors.Black,
            "Activar contraste alto persiste la preferencia y aplica la paleta opaca");
        highContrast = (System.Windows.Controls.CheckBox)SettingsControl("high-contrast");
        highContrast.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(220); window.UpdateLayout();
        Check(await library.Store.GetPreferenceAsync("controller.highContrast") == "false"
                && ((SolidColorBrush)window.Resources["CanvasBrush"]).Color != Colors.Black,
            "Desactivar contraste alto restaura la paleta de consola");
        if (originalHighContrast == "true")
        {
            highContrast = (System.Windows.Controls.CheckBox)SettingsControl("high-contrast");
            highContrast.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(180);
            Check(await library.Store.GetPreferenceAsync("controller.highContrast") == "true",
                "La prueba restaura el contraste guardado antes de ejecutarse");
        }
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null); await WaitTransitionAsync(); window.UpdateLayout();
        Check(Equals(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement categoryFocus ? categoryFocus.Tag : null, "category-accessibility"),
            "Volver desde una categoría restaura la categoría de origen");
        SettingsControl("category-controller").Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await WaitTransitionAsync(); window.UpdateLayout();
        Check(Equals(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement controllerFocus ? controllerFocus.Tag : null, "change-controller"),
            "La categoría de mando enfoca su primera acción disponible");
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null); await WaitTransitionAsync(); window.UpdateLayout();
        Check(Equals(System.Windows.Input.Keyboard.FocusedElement is FrameworkElement controllerCategoryFocus ? controllerCategoryFocus.Tag : null, "category-controller"),
            "Volver desde mando restaura su categoría en la lista");
        CaptureInteraction("settings-controller");
        SettingsControl("category-media").Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await WaitTransitionAsync(); window.UpdateLayout();
        Check(Equals(typeof(ControllerWindow).GetField("_settingsCategory", flags)!.GetValue(window), "media")
            && SettingsControl("media-storage-usage") is System.Windows.Controls.ContentControl
            && SettingsControl("media-storage-folder") is System.Windows.Controls.Button
            && SettingsControl("media-clean-PromotionalScreenshot") is System.Windows.Controls.Button
            && SettingsControl("media-clean-Trailer") is System.Windows.Controls.Button
            && !ControllerDescendants(window).OfType<FrameworkElement>().Any(element => Equals(element.Tag, "media-mode-Images") || Equals(element.Tag, "media-clean-Music")),
            "Console expone almacenamiento y limpieza de imágenes y tráilers sin políticas innecesarias");
        var originalLanguage = LocalizationService.CurrentCode;
        LocalizationService.SetLanguage("es-ES"); await WaitTransitionAsync(); await Task.Delay(80); window.UpdateLayout();
        Check(System.Windows.Automation.AutomationProperties.GetName(SettingsControl("media-storage-folder")) == "Carpeta de archivos multimedia",
            "La categoría multimedia de Console localiza su nombre al cambiar el idioma");
        LocalizationService.SetLanguage("en-US"); await WaitTransitionAsync(); await Task.Delay(80); window.UpdateLayout();
        var mediaSettings = await vm.MediaPolicy.LoadAsync();
        Check(mediaSettings.Images.NetworkMode == MediaNetworkMode.OnSelection && mediaSettings.Trailers.NetworkMode == MediaNetworkMode.OnSelection
            && mediaSettings.Images.AllowStreaming && mediaSettings.Images.AllowPersistentDownloads
            && mediaSettings.Trailers.AllowStreaming && mediaSettings.Trailers.AllowPersistentDownloads
            && mediaSettings.PauseHeavyWorkWhileGameRuns,
            "Las políticas multimedia habilitan imágenes y tráilers de base con pausa automática durante el juego");
        await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Images, MediaContentPolicy.Disabled, vm.MediaJobs);
        await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Trailers, MediaContentPolicy.Disabled, vm.MediaJobs);
        await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Music, MediaContentPolicy.Disabled, vm.MediaJobs);
        if (originalLanguage != LocalizationService.CurrentCode) LocalizationService.SetLanguage(originalLanguage);
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null); await WaitTransitionAsync(); window.UpdateLayout();
        typeof(ControllerWindow).GetMethod("Filters", flags)!.Invoke(window, null); await Task.Delay(250);
        inputAction.Invoke(window, [ControllerAction.Down]);
        var filterModal = (FrameworkElement)typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window)!;
        Check(filterModal.IsKeyboardFocusWithin, "La navegación del filtro mantiene el foco dentro del panel");
        var modalFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        var focusedOption = (FrameworkElement)System.Windows.Input.Keyboard.FocusedElement!;
        await Task.Delay(200);
        Check(modalFrame.Visibility == Visibility.Visible && modalFrame.ActualHeight < filterModal.ActualHeight
            && System.Windows.Controls.Panel.GetZIndex((UIElement)VisualTreeHelper.GetParent(modalFrame)) > System.Windows.Controls.Panel.GetZIndex(filterModal),
            "El marco de foco se dibuja sobre el diálogo y rodea la opción seleccionada");
        Check(ReferenceEquals(typeof(ControllerWindow).GetField("_focusTarget", flags)!.GetValue(window), focusedOption),
            "El foco visual sigue el desplegable de filtros");
        CheckFocusOutlineFitsScrollViewport(focusedOption, window, "opción de filtro");
        CaptureInteraction("filters-controller"); typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null);
        typeof(ControllerWindow).GetMethod("QuickMenu", flags)!.Invoke(window, null); await Task.Delay(100); window.UpdateLayout();
        var quickMenu = (FrameworkElement)typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window)!;
        var quickMenuButtons = ControllerDescendants(quickMenu).OfType<System.Windows.Controls.Button>()
            .Where(button => button.Tag is string tag && tag.StartsWith("quick-menu-icon:", StringComparison.Ordinal)).ToArray();
        var quickFocusRoot = (FrameworkElement)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
        var quickRootBounds = new Rect(quickFocusRoot.RenderSize);
        var quickMenuTags = quickMenuButtons.Select(button => (string)button.Tag!).ToArray();
        var soundIndex = Array.IndexOf(quickMenuTags, "quick-menu-icon:QuickSound");
        var musicIndex = Array.IndexOf(quickMenuTags, "quick-menu-icon:QuickMusic");
        var desktopIndex = Array.IndexOf(quickMenuTags, "quick-menu-icon:QuickDesktop");
        Check(quickMenuButtons.Length == 8 && soundIndex >= 0 && musicIndex == soundIndex + 1 && desktopIndex == musicIndex + 1,
            "El menú rápido presenta su raíl vertical de ocho iconos con Música entre Sonido y Escritorio");
        var quickMenuFocus = (FrameworkElement)System.Windows.Input.Keyboard.FocusedElement!;
        var quickOutline = quickMenuFocus.TransformToAncestor(quickFocusRoot).TransformBounds(new Rect(quickMenuFocus.RenderSize));
        quickOutline.Inflate(3, 3);
        Check(quickOutline.Left >= -0.5 && quickOutline.Top >= -0.5
                && quickOutline.Right <= quickRootBounds.Right + 0.5 && quickOutline.Bottom <= quickRootBounds.Bottom + 0.5,
            "El icono inicial del menú rápido mantiene su outline dentro de la ventana");
        CaptureInteraction("menu-controller"); typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null);
        go.Invoke(window, ["Inicio"]); await WaitTransitionAsync();
        Check(!(bool)usesModernPresentation.GetValue(window)!, "Volver a Inicio restaura su presentación original");
        var homeCards = ((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Cast<System.Windows.Controls.Button>().ToArray();
        var homeRailItems = ((System.Collections.IList)typeof(ControllerWindow).GetField("_homeRailItems", flags)!.GetValue(window)!).Cast<System.Windows.Controls.Button>().ToArray();
        Check(homeCards.Length > 0 && ReferenceEquals(homeCards[0].Style, window.TryFindResource("NavigationButton")),
            "Inicio conserva el estilo anterior de sus carátulas");
        ScaleTransform HomeCardScale(System.Windows.Controls.Button card) => ((TransformGroup)card.RenderTransform).Children.OfType<ScaleTransform>().Single();
        Rect HomeCardSlot(System.Windows.Controls.Button card)
        {
            var parent = (FrameworkElement)VisualTreeHelper.GetParent(card);
            return parent.TransformToAncestor(window).TransformBounds(new Rect((Point)VisualTreeHelper.GetOffset(card), card.RenderSize));
        }
        Rect HomeCardBounds(System.Windows.Controls.Button card) => card.TransformToAncestor(window).TransformBounds(new Rect(card.RenderSize));
        var focusRoot = (FrameworkElement)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
        var focusRectField = typeof(ControllerWindow).GetField("_focusRect", flags)!;
        void CheckHomeFocusAlignment(System.Windows.Controls.Button card, string position)
        {
            var expected = card.TransformToAncestor(focusRoot).TransformBounds(new Rect(card.RenderSize)); expected.Inflate(3, 3);
            var actual = (Rect)focusRectField.GetValue(window)!;
            Check(Math.Abs(actual.Left - expected.Left) < .5 && Math.Abs(actual.Top - expected.Top) < .5
                    && Math.Abs(actual.Width - expected.Width) < .5 && Math.Abs(actual.Height - expected.Height) < .5,
                "El indicador del índice queda alineado con la portada " + position);
        }
        homeRailItems[0].Focus(); await Task.Delay(220); window.UpdateLayout();
        var firstSlot = HomeCardSlot(homeRailItems[0]); var firstBounds = HomeCardBounds(homeRailItems[0]);
        Check(Math.Abs(firstBounds.Top - firstSlot.Top) < .1 && Math.Abs(firstBounds.Left - firstSlot.Left) < .1
            && firstBounds.Bottom > firstSlot.Bottom && firstBounds.Right > firstSlot.Right,
            "El primer elemento del raíl crece abajo y a la derecha conservando el margen superior e izquierdo");
        homeCards[0].Focus(); await Task.Delay(220); window.UpdateLayout();
        Check(HomeCardScale(homeCards[0]).ScaleX == 1.25,
            "La portada seleccionada en Inicio aumenta de tamaño de forma visible");
        CheckHomeFocusAlignment(homeCards[0], "inicial");
        CaptureInteraction("home-first-1920");
        void CheckHomeSpacing(string position)
        {
            var gaps = homeCards.Zip(homeCards.Skip(1), (left, right) =>
                Math.Abs((HomeCardBounds(right).Left - HomeCardBounds(left).Right)
                    - (HomeCardSlot(right).Left - HomeCardSlot(left).Right)));
            Check(gaps.All(gap => gap < .5), "Las portadas conservan su separación al seleccionar " + position);
            var homeScroll = (System.Windows.Controls.ScrollViewer)typeof(ControllerWindow).GetField("_homeGamesScrollViewer", flags)!.GetValue(window)!;
            var focusedHomeButton = (System.Windows.Controls.Button)System.Windows.Input.Keyboard.FocusedElement!;
            Check(HomeCardBounds(homeRailItems[0]).Left + homeScroll.HorizontalOffset >= 40
                && HomeCardBounds(focusedHomeButton).Left >= 40,
                "El inicio de la fila no se recorta al seleccionar " + position);
        }
        CheckHomeSpacing("el primer juego");
        homeCards[1].Focus();
        if (SystemParameters.ClientAreaAnimation)
            Check(HomeCardScale(homeCards[1]).HasAnimatedProperties, "El cambio de selección inicia una animación de escala");
        await Task.Delay(200); window.UpdateLayout();
        CheckHomeFocusAlignment(homeCards[1], "central");
        Check(Math.Abs(HomeCardScale(homeCards[0]).ScaleX - 1) < .01
            && HomeCardScale(homeCards[1]).ScaleX == 1.25,
            "Al mover el foco solo aumenta el juego seleccionado");
        CheckHomeSpacing("un juego central");
        CaptureInteraction("home-expanded-middle");
        var middleSlot = HomeCardSlot(homeCards[1]); var middleBounds = HomeCardBounds(homeCards[1]);
        Check(Math.Abs(middleBounds.Top - middleSlot.Top) < .1 && middleBounds.Left < middleSlot.Left
            && middleBounds.Right > middleSlot.Right && middleBounds.Bottom > middleSlot.Bottom,
            "Una portada central crece abajo y a ambos lados manteniendo fijo el borde superior");
        homeCards[^1].Focus(); await Task.Delay(220); window.UpdateLayout();
        CheckHomeFocusAlignment(homeCards[^1], "final");
        Check(HomeCardBounds(homeCards[^1]).Right <= window.ActualWidth - 40,
            "El extremo final de la fila no se recorta al seleccionar el último juego");
        var lastSlot = HomeCardSlot(homeCards[^1]); var lastBounds = HomeCardBounds(homeCards[^1]);
        Check(Math.Abs(lastBounds.Top - lastSlot.Top) < .1 && Math.Abs(lastBounds.Right - lastSlot.Right) < .1
            && lastBounds.Left < lastSlot.Left && lastBounds.Bottom > lastSlot.Bottom,
            "La última portada crece abajo y a la izquierda sin desplazar el borde superior ni el derecho");
        CaptureInteraction("home-last-1920");
        var selectedHomeId = (long?)typeof(ControllerWindow).GetField("_focusedGame", flags)!.GetValue(window);
        var renderCurrentScreen = typeof(ControllerWindow).GetMethods(flags)
            .Single(method => method.Name == "Render" && method.GetParameters().Length == 0);
        window.WindowState = WindowState.Normal; window.Width = 1280; window.Height = 720;
        renderCurrentScreen.Invoke(window, null); await Task.Delay(180); window.UpdateLayout();
        var compactHomeCards = ((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Cast<System.Windows.Controls.Button>().ToArray();
        Check(compactHomeCards.Length > 0, "Inicio conserva sus carátulas a 1280×720");
        compactHomeCards[0].Focus(); await Task.Delay(180); CaptureInteraction("home-first-1280");
        compactHomeCards[compactHomeCards.Length / 2].Focus(); await Task.Delay(180); CaptureInteraction("home-middle-1280");
        compactHomeCards[^1].Focus(); await Task.Delay(180); CaptureInteraction("home-last-1280");
        window.Width = 1920; window.Height = 1080; renderCurrentScreen.Invoke(window, null); await Task.Delay(180); window.UpdateLayout();
        var restoredHomeCards = ((System.Collections.IList)typeof(ControllerWindow).GetField("_covers", flags)!.GetValue(window)!).Cast<System.Windows.Controls.Button>().ToArray();
        var restoredHomeCard = restoredHomeCards.FirstOrDefault(card => Equals(card.Tag, selectedHomeId)) ?? restoredHomeCards.FirstOrDefault();
        restoredHomeCard?.Focus(); await Task.Delay(180);
        Check(!(bool)usesModernPresentation.GetValue(window)!
            && Equals(typeof(ControllerWindow).GetField("_focusedGame", flags)!.GetValue(window), selectedHomeId),
            "Redimensionar Inicio conserva la sección y el juego seleccionado");
        typeof(ControllerWindow).GetMethod("QuickMenu", flags)!.Invoke(window, null); await Task.Delay(60);
        CaptureInteraction("home-quick-menu");
        Check(!(bool)usesModernPresentation.GetValue(window)!, "El menú renovado no altera la presentación de fondo de Inicio");
        typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null);
        typeof(ControllerWindow).GetMethod("Search", flags)!.Invoke(window, null); await Task.Delay(220);
        CaptureInteraction("home-search");
        Check(!(bool)usesModernPresentation.GetValue(window)!, "La búsqueda renovada no altera la presentación de fondo de Inicio");
        controllerInput.Invoke(window, [ControllerAction.Back]);
        var hints = (System.Windows.Controls.WrapPanel)typeof(ControllerWindow).GetField("_hints", flags)!.GetValue(window)!;
        Check(!ControllerDescendants(hints).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text.Contains("Esc") || text.Text.Contains("F11")),
            "El pie de consola omite los atajos exclusivos del teclado");
        var homeFocusId = (long?)typeof(ControllerWindow).GetField("_focusedGame", flags)!.GetValue(window);
        var homeGame = ((System.Collections.IList)typeof(ControllerWindow).GetField("_games", flags)!.GetValue(window)!).Cast<Game>()
            .First(game => game.Id == homeFocusId);
        typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(window, homeGame);
        typeof(ControllerWindow).GetMethods(flags).Single(method => method.Name == "Render" && method.GetParameters().Length == 0).Invoke(window, null); await WaitTransitionAsync();
        Check((bool)usesModernPresentation.GetValue(window)!, "Una ficha abierta desde Inicio usa la presentación renovada");
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null); await WaitTransitionAsync();
        Check(!(bool)usesModernPresentation.GetValue(window)!
            && (long?)typeof(ControllerWindow).GetField("_focusedGame", flags)!.GetValue(window) == homeFocusId
            && System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button returnedHomeCard
            && Equals(returnedHomeCard.Tag, homeFocusId),
            "Cerrar una ficha devuelve a Inicio sin perder el juego enfocado");
        Check(window.IsVisible, "Perfil y ajustes se abren en la ventana WPF real");
        var downloadCopy = eligibleGame.Copies.First();
        var downloadJob = new DownloadJob("controller-focus-fixture", eligibleGame.Id, downloadCopy.Id, "Epic", "fixture",
            "Trabajo de descarga de prueba", "C:\\fixture", "C:\\fixture\\game", "es", state: "Paused");
        vm.DownloadJobs.Add(downloadJob);
        var refreshDownloadPresentation = vm.GetType().GetMethod("RefreshDownloadPresentation", flags)!;
        refreshDownloadPresentation.Invoke(vm, null);
        go.Invoke(window, ["Descargas"]); await WaitTransitionAsync();
        var resumeDownload = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
            .Single(button => Equals(button.Tag, $"download:{downloadJob.Id}:resume"));
        resumeDownload.Focus();
        typeof(DownloadJob).GetProperty(nameof(DownloadJob.State))!.SetValue(downloadJob, "Queued");
        typeof(DownloadJob).GetProperty(nameof(DownloadJob.State))!.SetValue(downloadJob, "Downloading");
        refreshDownloadPresentation.Invoke(vm, null);
        typeof(ControllerWindow).GetMethod("DownloadQueue_JobChanged", flags)!.Invoke(window, [downloadJob]);
        await Task.Delay(150);
        Check(System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button updatedDownloadAction
            && updatedDownloadAction.IsEnabled && updatedDownloadAction.Tag is string updatedTag
            && updatedTag.StartsWith($"download:{downloadJob.Id}:", StringComparison.Ordinal),
            $"La actualización de una descarga mueve el foco a una acción válida del mismo trabajo: {(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)?.Tag}; guardado={typeof(ControllerWindow).GetField("_downloadFocusTag", flags)!.GetValue(window)}; activo={vm.ActiveDownloadJob?.Id}");
        CaptureInteraction("downloads-controller");
        var progressFocus = System.Windows.Input.Keyboard.FocusedElement;
        var progressControl = ControllerDescendants(window).OfType<System.Windows.Controls.ProgressBar>().Single();
        typeof(DownloadJob).GetProperty(nameof(DownloadJob.ProgressPercent))!.SetValue(downloadJob, 42d);
        typeof(ControllerWindow).GetMethod("DownloadQueue_JobChanged", flags)!.Invoke(window, [downloadJob]);
        await Task.Delay(100);
        Check(ReferenceEquals(progressFocus, System.Windows.Input.Keyboard.FocusedElement)
            && progressControl.IsDescendantOf(window) && progressControl.Value == 42d,
            "El progreso de descarga actualiza el control existente sin reconstruir ni perder el foco");
        go.Invoke(window, ["Perfil"]); await WaitTransitionAsync();
        vm.DownloadJobs.Remove(downloadJob);
        refreshDownloadPresentation.Invoke(vm, null);
        var trophyGenerationBefore = (int)typeof(ControllerWindow).GetField("_trophyRenderGeneration", flags)!.GetValue(window)!;
        go.Invoke(window, ["Logros"]); await WaitTransitionAsync();
        await Task.Delay(250);
        Check((int)typeof(ControllerWindow).GetField("_trophyRenderGeneration", flags)!.GetValue(window)! == trophyGenerationBefore + 1,
            "Entrar en Logros inicia una sola carga y construcción de pantalla");
        Check(ControllerDescendants(window).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == "Tus trofeos"), "La pantalla de trofeos es accesible desde la navegación del mando");
        var pageNext = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
            .First(button => AutomationProperties.GetName(button) == LocalizationService.Translate("Página siguiente"));
        var trophySnapshot = typeof(ControllerWindow).GetField("_trophyLibraryGames", flags)!.GetValue(window);
        pageNext.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await Task.Delay(300);
        Check(trophySnapshot is not null && ReferenceEquals(trophySnapshot,
            typeof(ControllerWindow).GetField("_trophyLibraryGames", flags)!.GetValue(window)),
            "Paginar logros reutiliza los datos cargados sin consultar de nuevo cada copia");
        Check(System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button pagingButton
            && AutomationProperties.GetName(pagingButton) is var pagingName
            && (pagingName == LocalizationService.Translate("Página siguiente") || pagingName == LocalizationService.Translate("Página anterior")),
            "Cambiar página de logros conserva el foco en las flechas");
        var trophyPager = (FrameworkElement)typeof(ControllerWindow).GetField("_libraryPager", flags)!.GetValue(window)!;
        Check(trophyPager.IsVisible && !trophyPager.IsDescendantOf((FrameworkElement)typeof(ControllerWindow).GetField("_bodyScroll", flags)!.GetValue(window)!), "La paginación de logros queda fuera del contenido desplazable");
        Check(trophyPager.HorizontalAlignment == HorizontalAlignment.Right, "La paginación de logros se ancla a la derecha");
        var trophySort = ControllerDescendants(window).OfType<System.Windows.Controls.Button>().Single(button => Equals(button.Tag, "trophy-sort"));
        trophySort.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); await Task.Delay(50); window.UpdateLayout();
        Check(typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is FrameworkElement { Tag: "console-selector" }
                && System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button focusedTrophySort
                && Equals(focusedTrophySort.Tag, "trophy-order-percent"),
            "El orden de trofeos abre alineado con la opción seleccionada");
        var trophyFocusFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        Check(!System.Windows.DependencyPropertyHelper.GetValueSource(trophyFocusFrame, FrameworkElement.WidthProperty).IsAnimated
                && !System.Windows.DependencyPropertyHelper.GetValueSource(trophyFocusFrame, FrameworkElement.HeightProperty).IsAnimated,
            "El indicador cambia al selector de trofeos sin animar ancho ni alto");
        typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null); await Task.Delay(50); window.UpdateLayout();
        Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, trophySort)
                && !System.Windows.DependencyPropertyHelper.GetValueSource(trophyFocusFrame, FrameworkElement.WidthProperty).IsAnimated
                && !System.Windows.DependencyPropertyHelper.GetValueSource(trophyFocusFrame, FrameworkElement.HeightProperty).IsAnimated,
            "Cerrar el orden de trofeos devuelve el foco al botón sin animar el tamaño");
        var trophyGrid = ControllerDescendants(window).OfType<System.Windows.Controls.Primitives.UniformGrid>().Single(grid => grid.Rows == 4 && grid.Columns == 3);
        Check(trophyGrid.Children.Count == 12 && ((System.Windows.Controls.ScrollViewer)typeof(ControllerWindow).GetField("_bodyScroll", flags)!.GetValue(window)!).VerticalScrollBarVisibility == System.Windows.Controls.ScrollBarVisibility.Disabled,
            "Logros muestra doce tarjetas sin barra de desplazamiento");
        CaptureInteraction("trophy-paging");
        var achievementTemplate = (System.Windows.DataTemplate)typeof(ControllerWindow).GetMethod("AchievementRowTemplate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, null)!;
        Check(achievementTemplate.LoadContent() is System.Windows.Controls.Grid, "Las filas de logros cargan el icono vectorial de reserva y el conversor de imágenes");
        var trophyImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); trophyImage.Render(window);
        var trophyEncoder = new PngBitmapEncoder(); trophyEncoder.Frames.Add(BitmapFrame.Create(trophyImage)); using (var trophyFile = File.Create(Path.Combine(output, "trophies.png"))) trophyEncoder.Save(trophyFile);
        var trophyGameButton = ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
            .First(button => button.Tag is long && button.IsVisible);
        var trophyGameId = (long)trophyGameButton.Tag;
        trophyGameButton.Focus(); inputAction.Invoke(window, [ControllerAction.Confirm]); await WaitTransitionAsync();
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null); await WaitTransitionAsync();
        await Task.Delay(200); window.UpdateLayout();
        Check(Equals(typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window), "Logros")
            && typeof(ControllerWindow).GetField("_detail", flags)!.GetValue(window) is null
            && System.Windows.Input.Keyboard.FocusedElement is System.Windows.Controls.Button returnedTrophyGame
            && Equals(returnedTrophyGame.Tag, trophyGameId),
            "Volver desde los logros recupera el juego seleccionado en la biblioteca de trofeos");
        typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(window, eligibleGame);
        vm.SelectLibraryGameCommand.Execute(eligibleGame); await Task.Delay(250);
        typeof(ControllerWindow).GetMethod("Achievements", flags)!.Invoke(window, null); await WaitTransitionAsync();
        var sampleAchievement = new GameAchievement("controller-fixture", "Trofeo de prueba", "Descripción de logro para comprobar el ajuste de texto.", null, true, DateTimeOffset.UtcNow, false, Tier: "Gold");
        vm.SelectedAchievements.Add(sampleAchievement); vm.VisibleAchievements.Add(sampleAchievement); window.UpdateLayout(); await Task.Delay(150);
        Check((bool)typeof(ControllerWindow).GetField("_achievementPage", flags)!.GetValue(window)! && typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window) is null,
            "Los logros ocupan una pantalla del modo mando sin abrir un modal");
        Check(ControllerDescendants(window).OfType<System.Windows.Controls.TextBlock>().Any(text => text.Text == LaunchLess.Desktop.Presentation.ConsoleTrophies.GradeLabel("Gold"))
            && LaunchLess.Desktop.Presentation.ConsoleTrophies.Grade(sampleAchievement) == "", "Console no inventa una categoría cuando el proveedor no expone porcentaje de rareza");
        var detailImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); detailImage.Render(window);
        var detailEncoder = new PngBitmapEncoder(); detailEncoder.Frames.Add(BitmapFrame.Create(detailImage)); using (var detailFile = File.Create(Path.Combine(output, "achievement-detail.png"))) detailEncoder.Save(detailFile);
        typeof(ControllerWindow).GetMethod("Back", flags)!.Invoke(window, null); await WaitTransitionAsync();
        Check(!(bool)typeof(ControllerWindow).GetField("_achievementPage", flags)!.GetValue(window)! && typeof(ControllerWindow).GetField("_detail", flags)!.GetValue(window) is Game,
            "Volver desde logros conserva el juego seleccionado");
        go.Invoke(window, ["Inicio"]); await WaitTransitionAsync();
        await WaitUntilAsync(() => Task.FromResult(covers.Count > 0), TimeSpan.FromSeconds(15));
        Check(covers.Count > 0, "Inicio sin última partida usa juegos compatibles en vez de mostrar un falso vacío");
        ((System.Windows.Controls.Button)covers[1]!).Focus(); await Task.Delay(450);
        var focusFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        Check(focusFrame.Visibility == Visibility.Visible && focusFrame.ActualWidth > 0, "El marco móvil sigue el foco entre portadas");
        typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
        ((System.Windows.Controls.Button)covers[0]!).Focus(); await Task.Delay(100);
        Check(HomeCardScale((System.Windows.Controls.Button)covers[0]!) is { ScaleX: 1.25, ScaleY: 1.25, HasAnimatedProperties: false }, "Reducir movimiento conserva la selección ampliada sin animaciones");
        var nativeIcons = ControllerDescendants(window).OfType<System.Windows.Shapes.Path>().Count();
        Check(nativeIcons >= 8, "La navegación utiliza iconos vectoriales accesibles");
        var homeImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); homeImage.Render(window);
        var homeEncoder = new PngBitmapEncoder(); homeEncoder.Frames.Add(BitmapFrame.Create(homeImage)); using (var imageFile = File.Create(Path.Combine(output, "home.png"))) homeEncoder.Save(imageFile);
        typeof(ControllerWindow).GetField("_screen", flags)!.SetValue(window, "Navegador");
        typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!.Invoke(window, null);
        await WaitTransitionAsync();
        var pointerOutline = (System.Windows.Shapes.Path)typeof(ControllerWindow).GetField("_browserPointerShape", flags)!.GetValue(window)!;
        Check(pointerOutline.Stroke is SolidColorBrush outlineBrush && outlineBrush.Color == Colors.Black && pointerOutline.StrokeThickness >= 2,
            "El repintado conserva el contorno negro visible del puntero del mando");
        var createBrowserTab = (Task)typeof(ControllerWindow).GetMethod("CreateBrowserTabAsync", flags)!.Invoke(window, [null, true, 0])!;
        await createBrowserTab;
        typeof(ControllerWindow).GetMethod("SetBrowserReadyState", flags)!.Invoke(window, [true]);
        var showBrowserKeyboard = typeof(ControllerWindow).GetMethod("ShowBrowserKeyboard", flags)!;
        showBrowserKeyboard.Invoke(window, [true]); window.UpdateLayout(); await Task.Delay(100);
        var browserKeyboard = typeof(ControllerWindow).GetField("_browserKeyboard", flags)!.GetValue(window)!;
        var browserKeyGrid = (System.Windows.Controls.Grid)browserKeyboard.GetType()
            .GetField("_keyGrid", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(browserKeyboard)!;
        var browserKeys = browserKeyGrid.Children.OfType<System.Windows.Controls.Button>().ToList();
        var browserTabs = (System.Collections.IList)typeof(ControllerWindow).GetField("_browserTabs", flags)!.GetValue(window)!;
        var toggleBrowserShift = browserKeyboard.GetType().GetMethod("ToggleShift")!;
        for (var repeat = 0; repeat < 5; repeat++)
        {
            toggleBrowserShift.Invoke(browserKeyboard, null);
            var updatedKeys = browserKeyGrid.Children.OfType<System.Windows.Controls.Button>().ToList();
            Check(updatedKeys.Count >= 35 && !browserKeys.Any(previous => updatedKeys.Contains(previous)),
                "Cambiar mayúsculas reconstruye las teclas sin reutilizar botones ya conectados al árbol visual");
            browserKeys = updatedKeys;
        }
        typeof(ControllerWindow).GetMethod("HideBrowserKeyboard", flags)!.Invoke(window, null);
        showBrowserKeyboard.Invoke(window, [false]);
        typeof(ControllerWindow).GetMethod("CloseActiveBrowserTab", flags)!.Invoke(window, null);
        Check(browserTabs.Count == 1, "Cerrar la última pestaña crea una nueva sin conservar la pestaña destruida como activa");
        var newTabButton = (System.Windows.Controls.Button)typeof(ControllerWindow).GetField("_browserNewTabButton", flags)!.GetValue(window)!;
        var tabStrip = (System.Windows.Controls.StackPanel)typeof(ControllerWindow).GetField("_browserTabStrip", flags)!.GetValue(window)!;
        Check(ReferenceEquals(tabStrip.Children[^1], newTabButton), "El botón más queda después de las pestañas");
        newTabButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(browserTabs.Count == 2 && ReferenceEquals(tabStrip.Children[^1], newTabButton), "Pulsar más abre otra pestaña conservando el botón al final");
        typeof(ControllerWindow).GetMethod("CloseActiveBrowserTab", flags)!.Invoke(window, null);
        Check((string)browserTabs[0]!.GetType().GetProperty("Url")!.GetValue(browserTabs[0])! == "https://www.google.com/", "Las pestañas nuevas abren Google");
        showBrowserKeyboard.Invoke(window, [false]);
        typeof(ControllerWindow).GetMethod("EnsureBrowserPointerAtCenter", flags)!.Invoke(window, null);
        var pointerLayer = (System.Windows.Controls.Canvas)typeof(ControllerWindow).GetField("_browserPointerLayer", flags)!.GetValue(window)!;
        Check(pointerLayer.IsVisible, "El puntero es visible también con el teclado abierto y sin WebView inicializado");
        var selector = (System.Windows.Controls.Button)browserTabs[0]!.GetType().GetProperty("Selector")!.GetValue(browserTabs[0])!;
        var activeTabPage = (FrameworkElement)browserTabs[0]!.GetType().GetProperty("Page")!.GetValue(browserTabs[0])!;
        Check(window.TryFindResource("AccentBrush") is SolidColorBrush activeTabAccent
            && selector.Foreground is SolidColorBrush activeTabForeground && activeTabForeground.Color == activeTabAccent.Color
            && activeTabPage.Visibility == Visibility.Visible,
            "La pestaña activa usa el color de acento y muestra su página");
        Check(browserRoot.Visibility == Visibility.Visible && browserTabs.Count == 1 && browserKeys.Count >= 35
                && browserKeys.Cast<System.Windows.Controls.Button>().All(button => !button.Focusable),
            "El teclado en pantalla usa botones no enfocables y deja el foco de escritura en la página");
        var browserPages = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_browserPages", flags)!.GetValue(window)!;
        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
        {
            window.WindowState = WindowState.Normal; window.Width = size.Item1; window.Height = size.Item2; window.UpdateLayout(); await Task.Delay(100);
            typeof(ControllerWindow).GetMethod("MoveBrowserPointer", flags)!.Invoke(window, [new Point(browserPages.ActualWidth / 2, 0)]);
            if (size.Item1 == 1280d)
            {
                typeof(ControllerWindow).GetMethod("HideBrowserKeyboard", flags)!.Invoke(window, null);
                window.UpdateLayout();
                var pointerImage = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); pointerImage.Render(window);
                var pointerEncoder = new PngBitmapEncoder(); pointerEncoder.Frames.Add(BitmapFrame.Create(pointerImage));
                using (var pointerFile = File.Create(Path.Combine(output, "browser-pointer-and-tabs.png"))) pointerEncoder.Save(pointerFile);
                showBrowserKeyboard.Invoke(window, [false]); window.UpdateLayout(); await Task.Delay(50);
            }
            var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, $"browser-keyboard-{size.Item1}.png")); encoder.Save(file);
        }
        if (Environment.GetCommandLineArgs().Contains("--browser-runtime"))
        {
            var environment = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(output, "browser-profile-" + Guid.NewGuid().ToString("N")));
            typeof(ControllerWindow).GetField("_browserEnvironment", flags)!.SetValue(window, environment);
            var active = typeof(ControllerWindow).GetField("_activeBrowserTab", flags)!;
            var tab = active.GetValue(window)!;
            tab.GetType().GetProperty("Url")!.SetValue(tab, "");
            await ((Task)typeof(ControllerWindow).GetMethod("InitializeSelectedBrowserTabAsync", flags)!.Invoke(window, [tab])!).WaitAsync(TimeSpan.FromSeconds(30));
            Check((bool)tab.GetType().GetProperty("IsInitialized")!.GetValue(tab)!, "WebView2 real se inicializa con perfil aislado sin navegar por Internet");
            typeof(ControllerWindow).GetMethod("HideBrowserKeyboard", flags)!.Invoke(window, null);
            typeof(ControllerWindow).GetField("_browserToolbarMode", flags)!.SetValue(window, false);
            typeof(ControllerWindow).GetMethod("MoveBrowserPointer", flags)!.Invoke(window, [new Point(100, 100)]);
            Check(!(bool)typeof(ControllerWindow).GetField("_browserStartupFailed", flags)!.GetValue(window)!, "El puntero envía entrada a WebView2 mediante el delegado enlazado");
            typeof(ControllerWindow).GetField("_browserEnvironment", flags)!.SetValue(window, null);
            typeof(ControllerWindow).GetMethod("CloseActiveBrowserTab", flags)!.Invoke(window, null);
            var pending = active.GetValue(window)!;
            pending.GetType().GetProperty("Url")!.SetValue(pending, "");
            typeof(ControllerWindow).GetField("_browserEnvironment", flags)!.SetValue(window, environment);
            var initialization = (Task)typeof(ControllerWindow).GetMethod("InitializeSelectedBrowserTabAsync", flags)!.Invoke(window, [pending])!;
            typeof(ControllerWindow).GetField("_browserEnvironment", flags)!.SetValue(window, null);
            typeof(ControllerWindow).GetMethod("CloseActiveBrowserTab", flags)!.Invoke(window, null);
            if (initialization is not null) await initialization.WaitAsync(TimeSpan.FromSeconds(5));
            Check((bool)pending.GetType().GetProperty("IsDisposed")!.GetValue(pending)!
                && !(bool)pending.GetType().GetProperty("IsInitialized")!.GetValue(pending)!,
                "Cerrar una pestaña durante el arranque no reactiva el WebView destruido");
        }
        typeof(ControllerWindow).GetMethod("HideBrowserKeyboard", flags)!.Invoke(window, null);
        inputAction.Invoke(window, [ControllerAction.Previous]); await WaitTransitionAsync();
        Check((string)typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window)! == "Capturas", "L1 desde navegador selecciona Capturas y oculta el navegador");
        inputAction.Invoke(window, [ControllerAction.Previous]); await WaitTransitionAsync();
        Check((string)typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window)! == "Descargas", "L1 desde Capturas selecciona Descargas");
        inputAction.Invoke(window, [ControllerAction.Previous]); await WaitTransitionAsync();
        Check((string)typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window)! == "Tiendas", "L1 desde Descargas selecciona Tiendas");
        inputAction.Invoke(window, [ControllerAction.Previous]); await WaitTransitionAsync();
        var returnedStoreRoot = (FrameworkElement)typeof(ControllerWindow).GetField("_storeRoot", flags)!.GetValue(window)!;
        Check(returnedStoreRoot.IsVisible && (string)typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window)! == "Ofertas", "L1 desde Tiendas selecciona Ofertas");
        var returnedNavButtons = (Dictionary<string, System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!;
        Check(window.TryFindResource("AccentBrush") is SolidColorBrush selectedSectionBrush
                && returnedNavButtons["Ofertas"].Foreground is SolidColorBrush selectedSectionForeground
                && selectedSectionForeground.Color == selectedSectionBrush.Color
                && window.TryFindResource("TextBrush") is SolidColorBrush idleSectionBrush
                && returnedNavButtons["Navegador"].Foreground is SolidColorBrush idleSectionForeground
                && idleSectionForeground.Color == idleSectionBrush.Color,
            "La sección activa y la inactiva recuperan sus colores al salir del navegador");
        CaptureInteraction("navigation-offers");
        window.Close(); vm.Dispose();
        await CheckConsoleGalleryViewerInputAsync();
    }

    private static async Task CheckConsoleGalleryViewerInputAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Gallery test','Windows','','2026-01-01T00:00:00Z');");
        var firstPath = Path.Combine(library.Root, "gallery-one.png");
        var secondPath = Path.Combine(library.Root, "gallery-two.png");
        await WritePngAsync(firstPath);
        await WritePngAsync(secondPath);
        await library.Store.SetMediaSourceAsync(1, "Manual", "local-files");
        var context = await library.Store.CaptureMediaQueryAsync(1, null, "Manual");
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        foreach (var (path, order) in new[] { (firstPath, 0), (secondPath, 1) })
        {
            var asset = await storage.ImportLocalAsync(path, GameMediaKind.PromotionalScreenshot, MediaStorageKind.ExternalReference);
            await library.Store.SaveMediaAsync(context, asset,
                new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Manual", context.ExternalProductId, null, null, order), true);
        }
        var entries = await library.Store.GetGameMediaPageAsync(1, 0, 10);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        await vm.LoadForStartupAsync(CancellationToken.None);
        vm.ApplyOffersFeed(new LaunchLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, playEntryAnimation: false) { SkipProfileSelector = true };
        try
        {
            window.Show();
            await window.FirstHomeReady.WaitAsync(TimeSpan.FromSeconds(25));
            typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
            var root = (Grid)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            var firstCard = new Button
            {
                Content = "Gallery one", Width = 200, Height = 112, Focusable = true,
                Tag = new ControllerWindow.ConsoleViewerPicture(firstPath, "Gallery one")
            };
            var secondCard = new Button
            {
                Content = "Gallery two", Width = 200, Height = 112, Focusable = true,
                Tag = new ControllerWindow.ConsoleViewerPicture(secondPath, "Gallery two")
            };
            row.Children.Add(firstCard);
            row.Children.Add(secondCard);
            root.Children.Add(row);
            window.UpdateLayout();
            Check(firstCard.Focus(), "El control que abrirá el visor recibe foco");
            window.UpdateLayout();
            var opened = (bool)typeof(ControllerWindow).GetMethod("OpenScreenshotFromCard", flags)!.Invoke(window, [firstCard])!;
            window.UpdateLayout();
            var overlayField = typeof(ControllerWindow).GetField("_viewerOverlay", flags)!;
            var indexField = typeof(ControllerWindow).GetField("_viewerIndex", flags)!;
            Check(opened && overlayField.GetValue(window) is not null && (int)indexField.GetValue(window)! == 0 && window.IsVisible,
                "El visor abre la primera captura sin cerrar Console");

            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Right]);
            Check((int)indexField.GetValue(window)! == 1, "El mando avanza a la captura siguiente");
            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Right]);
            Check((int)indexField.GetValue(window)! == 1, "El mando queda dentro del límite de la galería");

            var keyInput = typeof(ControllerWindow).GetMethod("KeyInput", flags)!;
            var swallowKey = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!, 0, System.Windows.Input.Key.Tab)
            { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
            keyInput.Invoke(window, [window, swallowKey]);
            Check(overlayField.GetValue(window) is not null && swallowKey.Handled,
                "El visor captura las teclas ajenas mientras está abierto");

            var key = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(window)!, 0, System.Windows.Input.Key.Left)
            { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
            keyInput.Invoke(window, [window, key]);
            Check((int)indexField.GetValue(window)! == 0 && key.Handled,
                "La flecha izquierda del teclado vuelve a la captura anterior dentro del visor");
            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Back]);
            window.UpdateLayout();
            Check(overlayField.GetValue(window) is null
                && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, firstCard),
                "Atrás cierra el visor y devuelve el foco al control de apertura");
        }
        finally
        {
            window.Close();
            await vm.Downloads.DisposeAsync();
        }
    }

    private static IEnumerable<DependencyObject> ControllerDescendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in ControllerDescendants(child)) yield return nested; }
    }
    private static void CheckFocusOutlineFitsScrollViewport(FrameworkElement target, ControllerWindow window, string label)
    {
        var root = (FrameworkElement)typeof(ControllerWindow).GetField("_root",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
        System.Windows.Controls.ScrollViewer? scroll = null;
        for (DependencyObject? current = target; current is not null && current != root; current = VisualTreeHelper.GetParent(current))
            if (current is System.Windows.Controls.ScrollViewer candidate) { scroll = candidate; break; }
        var presenter = scroll is null ? null : ControllerDescendants(scroll)
            .OfType<System.Windows.Controls.ScrollContentPresenter>().FirstOrDefault(item => item.IsVisible);
        Check(presenter is not null, $"El viewport de scroll está disponible para {label}");
        if (presenter is null) return;

        var viewport = presenter.TransformToAncestor(root).TransformBounds(new Rect(presenter.RenderSize));
        var outline = target.TransformToAncestor(root).TransformBounds(new Rect(target.RenderSize));
        outline.Inflate(3, 3);
        Check(outline.Left >= viewport.Left - .5 && outline.Top >= viewport.Top - .5
                && outline.Right <= viewport.Right + .5 && outline.Bottom <= viewport.Bottom + .5,
            $"Las cuatro caras del outline caben dentro del viewport para {label}: outline={outline}, viewport={viewport}");
    }
    private static int ReportControllerLibrary()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LaunchLess", "library.db");
        var service = new ControllerLibraryService(new LaunchLess.Desktop.Infrastructure.LibraryStore(path));
        var games = service.LoadAsync(true, new("all", "All")).GetAwaiter().GetResult();
        Console.WriteLine($"Controller-compatible games: {games.Count}");
        foreach (var title in new[] { "Fortnite", "Grand Theft Auto V", "Rocket League" }) Console.WriteLine(title + ": " + games.Count(game => game.Title.StartsWith(title, StringComparison.OrdinalIgnoreCase)));
        return 0;
    }
    private static int RunControllerUiChecks()
    {
        try
        {
            LocalizationService.SetLanguage("es-ES");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(@"<ResourceDictionary xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" xmlns:sys=""clr-namespace:System;assembly=mscorlib"" xmlns:shell=""clr-namespace:System.Windows.Shell;assembly=PresentationFramework"">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using (var input = new ControllerInputService(new ControllerFixtureBackend()))
            {
                var received = new List<ControllerAction>(); input.Action += received.Add;
                var now = DateTime.UtcNow;
                input.Process([], true, now); input.Process([ControllerAction.Confirm], true, now);
                input.Process([ControllerAction.Confirm], true, now.AddSeconds(1)); Check(received.Count == 1, "Confirmar sostenido no se repite");
                input.Process([ControllerAction.Confirm], false, now); input.Process([ControllerAction.Confirm], true, now.AddSeconds(2)); Check(received.Count == 1, "Regresar con un botón pulsado no activa acciones");
                input.Process([], true, now); input.Process([ControllerAction.Down], true, now); input.Process([ControllerAction.Down], true, now.AddMilliseconds(500));
                Check(received.Count == 3, "Direcciones mantenidas tienen repetición controlada");
                var slowStart = now.AddSeconds(3);
                input.NavigationRepeat = ControllerNavigationRepeat.Slow;
                input.Process([], true, slowStart);
                var beforeSlow = received.Count;
                input.Process([ControllerAction.Left], true, slowStart.AddMilliseconds(1));
                input.Process([ControllerAction.Left], true, slowStart.AddMilliseconds(600));
                Check(received.Count == beforeSlow + 1, "La repetición lenta espera 600 ms antes del siguiente movimiento");
                input.Process([ControllerAction.Left], true, slowStart.AddMilliseconds(821));
                Check(received.Count == beforeSlow + 2, "La repetición lenta usa un intervalo posterior de 220 ms");
                var fastStart = now.AddSeconds(5);
                input.NavigationRepeat = ControllerNavigationRepeat.Fast;
                input.Process([], true, fastStart);
                var beforeFast = received.Count;
                input.Process([ControllerAction.Right], true, fastStart.AddMilliseconds(1));
                input.Process([ControllerAction.Right], true, fastStart.AddMilliseconds(281));
                Check(received.Count == beforeFast + 2, "La repetición rápida inicia a 280 ms");
                input.Process([ControllerAction.Right], true, fastStart.AddMilliseconds(361));
                Check(received.Count == beforeFast + 3, "La repetición rápida usa un intervalo de 80 ms");
                var noRepeatStart = now.AddSeconds(7);
                input.NavigationRepeat = ControllerNavigationRepeat.None;
                input.Process([], true, noRepeatStart);
                var beforeNoRepeat = received.Count;
                input.Process([ControllerAction.Up], true, noRepeatStart.AddMilliseconds(1));
                input.Process([ControllerAction.Up], true, noRepeatStart.AddSeconds(2));
                Check(received.Count == beforeNoRepeat + 1, "Sin repetición, mantener una dirección solo mueve una vez");
            }
            using (var sdl = new SdlGamepadBackend()) { sdl.Read(); Check(!sdl.Name.Contains("SDL3"), "SDL3 x64 carga e inicializa en el hilo WPF"); }
            var task = RunControllerChecksAsync();
            while (!task.IsCompleted) { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false)); Dispatcher.PushFrame(frame); }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} controller checks"); app.Shutdown(); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static int RunControllerFocusOutlineChecks()
    {
        Application? app = null;
        ControllerWindow? window = null;
        LaunchLess.Desktop.ViewModels.MainViewModel? vm = null;
        var stage = "initialize";
        try
        {
            LocalizationService.SetLanguage("es-ES");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            Exception? failure = null;
            app.Startup += async (_, _) =>
            {
                try
                {
                    using var library = new TemporaryLibrary();
                    await library.Store.InitializeAsync();
                    await library.Store.SetPreferenceAsync(ConsoleAccessibilitySettings.EntryAnimationKey, "false");
                    await library.Store.SetPreferenceAsync("controller.reducedMotion", "true");
                    using var http = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("{}")));
                    using var steam = new SteamWebApiClient(http);
                    vm = new LaunchLess.Desktop.ViewModels.MainViewModel(library.Store, new GameLaunchService(library.Store),
                        new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
                    await vm.LoadForStartupAsync(CancellationToken.None);
                    vm.ApplyOffersFeed(new LaunchLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
                    window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, playEntryAnimation: false) { SkipProfileSelector = true };
                    window.Show();

                    var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var input = typeof(ControllerWindow).GetMethod("Input", flags)!;
                    FrameworkElement FindTagged(string tag) => ControllerDescendants(window).OfType<FrameworkElement>()
                        .First(element => Equals(element.Tag, tag));

                    stage = "await startup ready";
                    await window.FirstHomeReady.WaitAsync(TimeSpan.FromSeconds(25));

                    stage = "open settings";
                    var go = typeof(ControllerWindow).GetMethod("Go", flags)!;
                    go.Invoke(window, ["Ajustes"]);
                    await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<FrameworkElement>()
                        .Any(element => Equals(element.Tag, "category-accessibility"))), TimeSpan.FromSeconds(10));
                    FindTagged("category-accessibility").Focus(); input.Invoke(window, [ControllerAction.Confirm]);
                    await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<FrameworkElement>()
                        .Any(element => Equals(element.Tag, "text-scale"))), TimeSpan.FromSeconds(10));
                    stage = "open selector";
                    FindTagged("text-scale").Focus(); input.Invoke(window, [ControllerAction.Confirm]);
                    await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<System.Windows.Controls.Button>()
                        .Any(button => button.Tag is string tag && tag.StartsWith("selector-option-", StringComparison.Ordinal))), TimeSpan.FromSeconds(10));
                    window.UpdateLayout();
                    stage = "verify selector";
                    var selectedOption = (FrameworkElement)(System.Windows.Input.Keyboard.FocusedElement
                        ?? System.Windows.Input.FocusManager.GetFocusedElement(window))!;
                    CheckFocusOutlineFitsScrollViewport(selectedOption, window, "opción de selector");
                    typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null);

                    stage = "verify focus transition option";
                    Check((await ConsoleAccessibilitySettings.LoadAsync(library.Store)).FocusTransition,
                        "La transición del selector de foco viene activada por defecto");
                    var render = typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!;
                    typeof(ControllerWindow).GetField("_screen", flags)!.SetValue(window, "Ajustes");
                    typeof(ControllerWindow).GetField("_settingsCategory", flags)!.SetValue(window, "personalization");
                    render.Invoke(window, null);
                    window.UpdateLayout();
                    var focusTransitionToggle = (System.Windows.Controls.CheckBox)FindTagged("focus-transition");
                    Check(focusTransitionToggle.IsChecked == true,
                        "La opción de transición del selector de foco aparece activada en Personalización");
                    focusTransitionToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    await WaitUntilAsync(() => Task.FromResult(
                        !((ConsoleAccessibilitySettings)typeof(ControllerWindow).GetField("_accessibilitySettings", flags)!.GetValue(window)!).FocusTransition),
                        TimeSpan.FromSeconds(5));
                    Check((await ConsoleAccessibilitySettings.LoadAsync(library.Store)).FocusTransition,
                        "Desactivar la transición se previsualiza en borrador antes de guardar");
                    var savePersonalization = (System.Windows.Controls.Button)FindTagged("personalization-save");
                    savePersonalization.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    await WaitUntilAsync(async () => await library.Store.GetPreferenceAsync(ConsoleAccessibilitySettings.FocusTransitionKey) == "false",
                        TimeSpan.FromSeconds(10));
                    await WaitUntilAsync(() => Task.FromResult(
                        Equals((System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)?.Tag, "personalization-save")),
                        TimeSpan.FromSeconds(5));
                    window.UpdateLayout();
                    Check(!(await ConsoleAccessibilitySettings.LoadAsync(library.Store)).FocusTransition,
                        "Guardar Personalización persiste la opción de transición del selector de foco");

                    var focusFrame = (System.Windows.Controls.Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
                    var focusScale = (ScaleTransform)typeof(ControllerWindow).GetField("_consoleFocusScale", flags)!.GetValue(window)!;
                    var focusSettingsField = typeof(ControllerWindow).GetField("_accessibilitySettings", flags)!;
                    var reducedMotionField = typeof(ControllerWindow).GetField("_reducedMotion", flags)!;
                    var updateFocusMethod = typeof(ControllerWindow).GetMethod("UpdateConsoleFocus", flags)!;
                    var navButtons = (Dictionary<string, System.Windows.Controls.Button>)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!;
                    var firstNav = navButtons["Inicio"];
                    var secondNav = navButtons["Biblioteca"];
                    var motionAvailable = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

                    reducedMotionField.SetValue(window, false);
                    focusSettingsField.SetValue(window, ((ConsoleAccessibilitySettings)focusSettingsField.GetValue(window)!) with { FocusTransition = true });
                    firstNav.Focus();
                    window.UpdateLayout();
                    updateFocusMethod.Invoke(window, [true]);
                    Check(focusFrame.Visibility == Visibility.Visible,
                        "El selector es visible sobre el primer elemento antes de probar la transición");
                    await Task.Delay(220);
                    secondNav.Focus();
                    window.UpdateLayout();
                    updateFocusMethod.Invoke(window, [true]);
                    if (motionAvailable)
                    {
                        await Task.Delay(30);
                        var leftSource = DependencyPropertyHelper.GetValueSource(focusFrame, System.Windows.Controls.Canvas.LeftProperty);
                        var opacitySource = DependencyPropertyHelper.GetValueSource(focusFrame, UIElement.OpacityProperty);
                        Check(focusFrame.Visibility == Visibility.Visible && leftSource.IsAnimated && !opacitySource.IsAnimated,
                            $"Con la transición activada el selector desliza su posición sin animación de aparición (leftAnim={leftSource.IsAnimated}, opacityAnim={opacitySource.IsAnimated}, vis={focusFrame.Visibility})");
                    }

                    await Task.Delay(220);
                    focusSettingsField.SetValue(window, ((ConsoleAccessibilitySettings)focusSettingsField.GetValue(window)!) with { FocusTransition = false });
                    firstNav.Focus();
                    window.UpdateLayout();
                    updateFocusMethod.Invoke(window, [true]);
                    var directRect = (Rect)typeof(ControllerWindow).GetField("_focusRect", flags)!.GetValue(window)!;
                    if (motionAvailable) await Task.Delay(30);
                    var directLeft = DependencyPropertyHelper.GetValueSource(focusFrame, System.Windows.Controls.Canvas.LeftProperty);
                    var directTop = DependencyPropertyHelper.GetValueSource(focusFrame, System.Windows.Controls.Canvas.TopProperty);
                    var directWidth = DependencyPropertyHelper.GetValueSource(focusFrame, FrameworkElement.WidthProperty);
                    var directHeight = DependencyPropertyHelper.GetValueSource(focusFrame, FrameworkElement.HeightProperty);
                    Check(focusFrame.Visibility == Visibility.Visible
                            && !directLeft.IsAnimated && !directTop.IsAnimated && !directWidth.IsAnimated && !directHeight.IsAnimated
                            && Math.Abs(System.Windows.Controls.Canvas.GetLeft(focusFrame) - directRect.Left) < .5
                            && Math.Abs(System.Windows.Controls.Canvas.GetTop(focusFrame) - directRect.Top) < .5,
                        "Con la transición desactivada el selector aparece directamente en el destino sin deslizar posición ni tamaño");
                    if (motionAvailable)
                    {
                        var directOpacity = DependencyPropertyHelper.GetValueSource(focusFrame, UIElement.OpacityProperty);
                        var directScaleX = DependencyPropertyHelper.GetValueSource(focusScale, ScaleTransform.ScaleXProperty);
                        var directScaleY = DependencyPropertyHelper.GetValueSource(focusScale, ScaleTransform.ScaleYProperty);
                        Check(directOpacity.IsAnimated && directScaleX.IsAnimated && directScaleY.IsAnimated,
                            "Al aparecer directamente con movimiento activo aplica una transición limpia de opacidad y escala");
                        await Task.Delay(170);
                        updateFocusMethod.Invoke(window, [false]);
                        await Task.Delay(30);
                        Check(!DependencyPropertyHelper.GetValueSource(focusFrame, UIElement.OpacityProperty).IsAnimated
                                && !DependencyPropertyHelper.GetValueSource(focusScale, ScaleTransform.ScaleXProperty).IsAnimated
                                && Math.Abs(focusFrame.Opacity - 1) < .001 && Math.Abs(focusScale.ScaleX - 1) < .001 && Math.Abs(focusScale.ScaleY - 1) < .001,
                            "Tras asentarse, actualizar el mismo control no re-dispara la aparición");
                    }

                    reducedMotionField.SetValue(window, true);
                    secondNav.Focus();
                    window.UpdateLayout();
                    updateFocusMethod.Invoke(window, [true]);
                    await Task.Delay(30);
                    Check(focusFrame.Visibility == Visibility.Visible
                            && !focusFrame.HasAnimatedProperties
                            && !focusScale.HasAnimatedProperties
                            && Math.Abs(focusFrame.Opacity - 1) < .001
                            && Math.Abs(focusScale.ScaleX - 1) < .001 && Math.Abs(focusScale.ScaleY - 1) < .001,
                        "Con movimiento reducido y transición desactivada el selector aparece al instante sin animaciones");

                    stage = "webview focus suppression";
                    var webViewProbe = new Microsoft.Web.WebView2.Wpf.WebView2CompositionControl { Focusable = true, Width = 320, Height = 200 };
                    webViewProbe.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
                    var probeRoot = (System.Windows.Controls.Grid)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
                    probeRoot.Children.Add(webViewProbe);
                    try
                    {
                        window.UpdateLayout();
                        webViewProbe.Focus();
                        window.UpdateLayout();
                        updateFocusMethod.Invoke(window, [false]);
                        Check(webViewProbe.FocusVisualStyle is null && focusFrame.Visibility != Visibility.Visible,
                            "Enfocar una vista WebView2 oculta el marco de foco exterior y el estilo de foco WPF");
                        secondNav.Focus();
                        window.UpdateLayout();
                        updateFocusMethod.Invoke(window, [false]);
                        Check(focusFrame.Visibility == Visibility.Visible,
                            "Salir de una vista WebView2 hacia un botón vuelve a mostrar el marco de foco exterior");
                    }
                    finally
                    {
                        probeRoot.Children.Remove(webViewProbe);
                        webViewProbe.Dispose();
                    }

                    stage = "open quick menu";
                    var focusRoot = (FrameworkElement)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
                    var output = Path.Combine(Path.GetTempPath(), "LaunchLess-controller-focus-outline-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(output);
                    try
                    {
                        foreach (var size in new[] { (1280d, 720d), (1920d, 1080d) })
                        {
                            window.Width = size.Item1; window.Height = size.Item2; window.UpdateLayout();
                            render.Invoke(window, null);
                            typeof(ControllerWindow).GetMethod("QuickMenu", flags)!.Invoke(window, null);
                            window.UpdateLayout();
                            var menu = (FrameworkElement)typeof(ControllerWindow).GetField("_modal", flags)!.GetValue(window)!;
                            var buttons = ControllerDescendants(menu).OfType<System.Windows.Controls.Button>()
                                .Where(button => button.Tag is string tag && tag.StartsWith("quick-menu-icon:", StringComparison.Ordinal)).ToArray();
                            Check(buttons.Length == 8, $"Los ocho iconos del menú rápido son comprobables ({buttons.Length} encontrados)");
                            if (buttons.Length != 8) throw new InvalidOperationException("No se encontraron los ocho iconos del menú rápido.");
                            var rootBounds = new Rect(focusRoot.RenderSize);
                            foreach (var index in new[] { 0, buttons.Length / 2, buttons.Length - 1 })
                            {
                                buttons[index].Focus(); window.UpdateLayout();
                                var outline = buttons[index].TransformToAncestor(focusRoot).TransformBounds(new Rect(buttons[index].RenderSize));
                                outline.Inflate(3, 3);
                                Check(outline.Left >= -0.5 && outline.Top >= -0.5
                                        && outline.Right <= rootBounds.Right + 0.5 && outline.Bottom <= rootBounds.Bottom + 0.5,
                                    $"El botón {index + 1} del menú rápido cabe dentro de la ventana a {size.Item1}×{size.Item2}: outline={outline}, root={rootBounds}");
                                var frame = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                                frame.Render(window);
                                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(frame));
                                using var file = File.Create(Path.Combine(output, $"menu-row-{size.Item1}-{index + 1}.png")); encoder.Save(file);
                            }
                            typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(window, null);
                        }
                    }
                    finally
                    {
                        try { Directory.Delete(output, recursive: true); } catch { }
                    }
                }
                catch (Exception error) { failure = error; }
                finally { window?.Close(); vm?.Dispose(); window = null; vm = null; app.Shutdown(); }
            };
            app.Run();
            if (failure is not null) throw failure;
            Console.WriteLine($"PASS: {_checks} controller focus outline checks");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine($"Stage: {stage}{Environment.NewLine}{error}"); return 1; }
        finally { window?.Close(); vm?.Dispose(); app?.Shutdown(); }
    }
}
