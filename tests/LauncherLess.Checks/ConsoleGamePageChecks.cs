using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

internal static partial class Program
{
    private static GameOffer SimilarityOffer(string id, string title, string? description = null, OfferProductKind kind = OfferProductKind.Game,
        int discount = 50, DateTimeOffset? ends = null) =>
        new("Fixture", id, title, GameOfferKind.Discount, kind, "Steam", "ES", new OfferMoney(1999, "EUR", 2), new OfferMoney(3999, "EUR", 2), discount,
            "https://store.steampowered.com/app/" + id, null, null, ends, null, null, "Fixture", null, DateTimeOffset.UtcNow, Description: description);

    private static void CheckGameOfferSimilarity()
    {
        var now = DateTimeOffset.UtcNow;
        var offers = new[]
        {
            SimilarityOffer("1", "Truck Simulator 2", "A relaxing trucking simulator with open world roads"),
            SimilarityOffer("2", "Farming Sim Deluxe Edition", "Grow crops in this farming simulation"),
            SimilarityOffer("3", "Dark Hallway", "A horror game in the dark"),
            SimilarityOffer("4", "Human Fall Flat Deluxe Edition", "The game itself in an edition"),
            SimilarityOffer("5", "Human Fall Flat: Dream Collection DLC", null, OfferProductKind.Dlc),
            SimilarityOffer("6", "Human Rampage", "Run, jump and fall in the world of Human"),
            SimilarityOffer("7", "Ended Simulator", "An ended simulator deal", ends: now.AddDays(-1)),
            SimilarityOffer("8", "Owned Simulator", "A simulator already in the library"),
            SimilarityOffer("9", "Racing Legends", "Fast cars", discount: 0)
        };
        var similar = GameOfferSimilarity.Find("Human Fall Flat", ["Simulator", "Puzzle", "Aventura"], ["Elsewhere Studio"],
            offers, ["Owned Simulator"], now);
        var titles = similar.Select(item => item.Offer.Title).ToArray();
        Check(titles.Contains("Truck Simulator 2") && titles.Contains("Farming Sim Deluxe Edition"),
            "Las ofertas que nombran un género del juego se consideran parecidas, también con el género en español");
        Check(titles.Contains("Human Rampage"), "Una oferta que comparte una palabra del título se considera parecida");
        Check(!titles.Contains("Dark Hallway") && !titles.Contains("Racing Legends"), "Las ofertas sin relación con el juego no aparecen");
        Check(!titles.Contains("Human Fall Flat Deluxe Edition") && !titles.Contains("Human Fall Flat: Dream Collection DLC"),
            "El propio juego en otra edición y sus contenidos adicionales no son juegos parecidos");
        Check(!titles.Contains("Ended Simulator") && !titles.Contains("Owned Simulator"),
            "Las ofertas terminadas y los juegos que ya están en la biblioteca no aparecen");
        Check(GameOfferSimilarity.ReadList("[\"Action\",\"Aventura\"]").SequenceEqual(["Action", "Aventura"])
            && GameOfferSimilarity.ReadList("Action; Puzzle, RPG").Count == 3, "La lista de géneros guardada se lee en JSON y separada por signos");
    }

    // The page of a game: facts and actions on a first screen with the game's art behind, bands below that the focus glides
    // through, the trailer taking the place of the title, and the options of the game.
    private static async Task CheckConsoleGamePageAsync(TemporaryLibrary library, MainViewModel vm)
    {
        // the offers of the catalog: two share a word of the title of game 1 ("Focus One"), the third has nothing to do with it
        vm.ApplyOffersFeed(new OfferFeedSnapshot([
            SimilarityOffer("10", "Focus Arena", "Arena shooter"), SimilarityOffer("11", "Focus Legends", "Fast cars"),
            SimilarityOffer("12", "Quiet Garden", "Plants")], DateTimeOffset.UtcNow, false, "Fixture"));
        using var http = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var gallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs,
            new SteamStoreScreenshotProvider(http), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), http));
        // the offers of the loading do not reach Steam either
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, mediaGalleryService: gallery,
            offersMediaHandler: new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeRailFlags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 3), TimeSpan.FromSeconds(30));
            await Task.Delay(1200);
            typeof(ControllerWindow).GetMethod("Render", HomeRailFlags, null, Type.EmptyTypes, null)!.Invoke(window, null);
            await Task.Delay(300);
            var input = typeof(ControllerWindow).GetMethod("Input", HomeRailFlags)!;
            var game = HomeRailField<List<Game>>(window, "_games").First(item => item.Id == 1);

            var executable = Path.Combine(library.Root, "multiplatform.exe");
            await File.WriteAllBytesAsync(executable, [0]);
            var steamCopy = game.Copies.Single(copy => copy.Store == "Steam") with { InstallState = "NotInstalled", WorkingDirectory = "" };
            var localCopy = new GameCopy(1000, game.Id, "Equipo", executable, executable, "", library.Root, 0, null);
            var multiplatform = game with { AvailableCopies = [localCopy, steamCopy], AllCopies = [localCopy, steamCopy] };

            typeof(ControllerWindow).GetMethod("PreviewGame", HomeRailFlags)!.Invoke(window, [multiplatform]);
            Button Platform() => HomeRailField<Button>(window, "_homePlatformButton");
            string PlatformName() => System.Windows.Automation.AutomationProperties.GetName(Platform());
            var localLabel = GameCopy.StoreLabel("Equipo");
            Check(localCopy.IsInstalled && !steamCopy.IsInstalled
                && PlatformName() == LocalizationService.FormatKey("ConsolePlatformSwitch", "Steam", localLabel),
                "Inicio selecciona Steam por defecto aunque haya otra copia instalada");
            Platform().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(PlatformName() == LocalizationService.FormatKey("ConsolePlatformSwitch", localLabel, "Steam"),
                "El selector de Inicio permite elegir otra plataforma manualmente");

            typeof(ControllerWindow).GetMethod("OpenGameDetails", HomeRailFlags)!.Invoke(window, [multiplatform]);
            await WaitUntilAsync(() => HomeRailField<Button?>(window, "_detailPrimaryButton") is { IsVisible: true }, TimeSpan.FromSeconds(5));
            Check(HomeRailField<long?>(window, "_detailPlayCopyId") == steamCopy.Id,
                "La ficha selecciona Steam por defecto en un juego multiplataforma");
            typeof(ControllerWindow).GetMethod("Back", HomeRailFlags)!.Invoke(window, null);
            await WaitUntilAsync(() => HomeRailField<List<Button>>(window, "_covers").Count > 0, TimeSpan.FromSeconds(5));

            // Opening a game from Home shows its page over its art.
            typeof(ControllerWindow).GetMethod("OpenGameDetails", HomeRailFlags)!.Invoke(window, [game]);
            await Task.Delay(900);
            window.UpdateLayout();
            var bands = HomeRailField<System.Collections.IList>(window, "_gameBands");
            string[] BandKeys() => bands.Cast<object>().Select(band => (string)band.GetType().GetProperty("Key")!.GetValue(band)!).ToArray();
            Check(BandKeys().SequenceEqual(["actions", "screenshots", "progress", "news", "library", "offers"]),
                "La ficha de un juego de Steam tiene su primera pantalla y las bandas de capturas, logros, parches y noticias, parecidos y ofertas: " + string.Join(",", BandKeys()));
            Check(HomeRailField<Grid>(window, "_gamePageScrim").Visibility == Visibility.Visible
                && HomeRailField<Image>(window, "_background").Visibility == Visibility.Visible,
                "El fondo del juego se ve detrás de la ficha");
            var play = HomeRailField<Button?>(window, "_detailPrimaryButton");
            Check(play is not null && Equals(play.Tag, "console-play")
                && ControllerDescendants(window).OfType<Button>().Any(button => Equals(button.Tag, "console-game-options"))
                && ControllerDescendants(window).OfType<Button>().Any(button => Equals(button.Tag, "console-home-favorite")),
                "La ficha ofrece jugar, las opciones del juego y favoritos");
            Check(HomeRailField<Border?>(window, "_detailTrailerHost") is { Opacity: 0 }, "El tráiler no se ve hasta que sustituye al título");

            // The heart has no background of its own and a round frame; the facts do not repeat the store, which is named above
            // the buttons; the description is a box of five lines at most, and a longer text scrolls inside it.
            var heart = ControllerDescendants(window).OfType<Button>().First(button => Equals(button.Tag, "console-home-favorite"));
            Check(ReferenceEquals(heart.Style, window.FindResource("ConsoleHomeFavoriteButton")) && heart.Width == 58 && heart.Height == 58,
                "El corazón de la ficha no tiene fondo y es redondo");
            heart.Focus();
            await Task.Delay(300);
            Check(HomeRailField<Border>(window, "_consoleFocus").CornerRadius.TopLeft >= 1000, "El selector del corazón de la ficha es circular");
            var captions = ControllerDescendants(window).OfType<TextBlock>().Select(text => text.Text).ToList();
            string Caption(string source) => LocalizationService.Translate(source).ToUpper(System.Globalization.CultureInfo.CurrentCulture);
            Check(captions.Contains(Caption("Tiempo de juego")) && captions.Contains(Caption("Última partida")) && !captions.Contains(Caption("Plataforma")),
                "Los datos de la ficha no repiten la plataforma, que ya se nombra sobre los botones");
            Check(!ControllerDescendants(window).OfType<Button>().Any(button => Equals(button.Content, LocalizationService.Translate("Ver descripción"))),
                "La ficha ya no tiene el botón de ver la descripción");
            var descriptionScroll = HomeRailField<ScrollViewer?>(window, "_gameDescriptionScroll")!;
            var descriptionText = (TextBlock)descriptionScroll.Content;
            var pageScroll = HomeRailField<ScrollViewer>(window, "_bodyScroll");
            Check(descriptionScroll.ScrollableHeight < 1 && descriptionScroll.OpacityMask is null && !descriptionScroll.Focusable,
                "Una descripción corta no se desplaza ni lo indica");
            // From here on the description is a long one: the bands below it have to stay within reach of Down.
            descriptionText.Text = string.Join(" ", Enumerable.Range(1, 130).Select(number => "palabra" + number));
            window.UpdateLayout();
            await Task.Delay(100);
            var lineHeight = Math.Ceiling(descriptionText.FontSize * descriptionText.FontFamily.LineSpacing);
            Check(descriptionScroll.ActualHeight <= lineHeight * 5 + .5 && descriptionScroll.ScrollableHeight > lineHeight * 3
                && descriptionScroll.OpacityMask is not null && !descriptionScroll.Focusable,
                $"Una descripción larga muestra cinco líneas como máximo, se puede recorrer, lo indica y no toma el foco: {descriptionScroll.ActualHeight} de {lineHeight * 5}");
            var inView = typeof(ControllerWindow).GetMethod("IsGameDescriptionInView", HomeRailFlags)!;
            Check((bool)inView.Invoke(window, [descriptionScroll])!, "La descripción está a la vista en la primera pantalla de la ficha");
            // the mouse wheel moves it two lines a notch
            void Wheel(int delta) => descriptionScroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, delta)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent, Source = descriptionScroll });
            Wheel(-120);
            window.UpdateLayout();
            Check(Math.Abs(descriptionScroll.VerticalOffset - lineHeight * 2) < 1.5 && pageScroll.VerticalOffset < 1,
                "La rueda del ratón desplaza el texto de la descripción dos líneas por muesca");
            Wheel(120);
            window.UpdateLayout();
            Check(descriptionScroll.VerticalOffset < 1, "La rueda hacia arriba devuelve el texto a su principio");
            // the right stick moves it through the method its sampler calls, until the end of the text
            var stickScroll = typeof(ControllerWindow).GetMethod("ScrollGameDescription", HomeRailFlags)!;
            Check((bool)stickScroll.Invoke(window, [40d])!, "El stick derecho desplaza la descripción");
            window.UpdateLayout();
            Check(Math.Abs(descriptionScroll.VerticalOffset - 40) < 1, "El stick derecho mueve el texto lo que corresponde a su inclinación");
            for (var step = 0; step < 40 && descriptionScroll.ScrollableHeight - descriptionScroll.VerticalOffset > .5; step++)
            {
                stickScroll.Invoke(window, [200d]);
                window.UpdateLayout();
            }
            Check(descriptionScroll.ScrollableHeight - descriptionScroll.VerticalOffset < 1 && !(bool)stickScroll.Invoke(window, [50d])!,
                "El texto de la descripción se detiene en su final");
            Wheel(-120);
            await Task.Delay(50);
            Check(pageScroll.VerticalOffset > 50, "Al final del texto, la rueda desplaza la ficha en vez de quedarse en la descripción");
            pageScroll.ScrollToVerticalOffset(0);
            descriptionScroll.ScrollToVerticalOffset(0);
            window.UpdateLayout();
            await Task.Delay(100);
            play!.Focus();
            await Task.Delay(500);

            List<FrameworkElement> BandItems(string key)
            {
                var band = bands.Cast<object>().First(item => (string)item.GetType().GetProperty("Key")!.GetValue(item)! == key);
                return (List<FrameworkElement>)band.GetType().GetProperty("Items")!.GetValue(band)!;
            }
            // The screenshots band loads the stored pictures; Accept on one opens the viewer, as on Home.
            var screenshotItems = BandItems("screenshots");
            await WaitUntilAsync(() => Task.FromResult(screenshotItems.Count >= 3), TimeSpan.FromSeconds(20));
            await Task.Delay(500);

            // Down goes from the actions through the bands; the page glides up to bring each one under the heading.
            var scroll = HomeRailField<ScrollViewer>(window, "_bodyScroll");
            window.UpdateLayout();
            play!.Focus();
            input.Invoke(window, [ControllerAction.Down]);
            await Task.Delay(500);
            window.UpdateLayout();
            Check(screenshotItems.Contains(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement ?? new Border()),
                "Bajar desde las acciones llega a las capturas aunque la descripción sea larga");
            Check(scroll.VerticalOffset > 50, "La ficha se desplaza hacia arriba al entrar en la banda de capturas");
            Check(!(bool)inView.Invoke(window, [descriptionScroll])!, "Con la ficha en las capturas, la descripción queda fuera de vista y el stick no la mueve");
            input.Invoke(window, [ControllerAction.Right]);
            await Task.Delay(400);
            var focusedShot = (FrameworkElement)System.Windows.Input.Keyboard.FocusedElement;
            Check(screenshotItems.IndexOf(focusedShot) == 1, "La derecha recorre las capturas de la banda");
            input.Invoke(window, [ControllerAction.Confirm]);
            await Task.Delay(600);
            Check(Equals(HomeRailField<FrameworkElement?>(window, "_modal")?.Tag, "console-screenshot-viewer"), "Aceptar en una captura de la ficha abre el visor");
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(900);
            Check(HomeRailField<object?>(window, "_modal") is null && screenshotItems.Contains(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement ?? new Border()),
                "Al cerrar el visor el foco vuelve a la captura de la ficha");
            // the card of the achievements is hidden once the game turns out to have none to show
            await WaitUntilAsync(() => Task.FromResult(BandItems("progress").All(item => !item.IsVisible)), TimeSpan.FromSeconds(15));
            // the recommendations of the library arrive after the page; the offers are found from the catalog
            var recommended = HomeRailField<List<Game>>(window, "_games").Where(item => item.Id is 3 or 4 or 5).ToArray();
            foreach (var other in recommended) vm.SimilarGames.Add(new SimilarGameRecommendation(other, "Shares its genre", 6));
            await WaitUntilAsync(() => Task.FromResult(BandItems("offers").Count == 2 && BandItems("library").Count == recommended.Length), TimeSpan.FromSeconds(15));
            await Task.Delay(150);
            window.UpdateLayout();
            Check(BandItems("library").Count == recommended.Length && BandItems("offers").Count == 2
                && BandItems("offers").All(item => System.Windows.Automation.AutomationProperties.GetName(item).Contains("Focus")),
                "Las bandas de parecidos muestran los juegos de la biblioteca y las ofertas que comparten palabras del título");
            input.Invoke(window, [ControllerAction.Down]);
            await Task.Delay(600);
            window.UpdateLayout();
            Check(BandItems("library").Contains(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement ?? new Border()),
                "Bajar desde las capturas llega a los juegos parecidos de la biblioteca");
            input.Invoke(window, [ControllerAction.Down]);
            await Task.Delay(600);
            Check(BandItems("offers").Contains(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement ?? new Border()),
                "Bajar desde los juegos parecidos llega a las ofertas de juegos parecidos");
            for (var step = 0; step < 6; step++) { input.Invoke(window, [ControllerAction.Up]); await Task.Delay(30); }
            await Task.Delay(600);
            Check(scroll.VerticalOffset < 1, "Volver a las acciones devuelve la ficha a su primera pantalla");

            // A few seconds after opening, the trailer takes the place of the title in the corner and the page makes room for it.
            var slot = HomeRailField<Grid>(window, "_gameSlot");
            var host = HomeRailField<Border>(window, "_detailTrailerHost");
            var identity = HomeRailField<FrameworkElement>(window, "_gameIdentity");
            var identityHeight = slot.Height;
            typeof(ControllerWindow).GetField("_gameTrailerDelayElapsed", HomeRailFlags)!.SetValue(window, true);
            host.Child = new Border { Background = Brushes.DarkSlateBlue };
            typeof(ControllerWindow).GetMethod("NoteGameTrailerReady", HomeRailFlags)!.Invoke(window, [true]);
            await Task.Delay(120);
            Check(slot.HasAnimatedProperties && host.HasAnimatedProperties, "La transición al tráiler empieza al estar listo");
            await Task.Delay(600);
            window.UpdateLayout();
            Check(Math.Abs(slot.Height - HomeRailField<double>(window, "_gameVideoHeight")) < .5 && slot.Height > identityHeight
                && host.Opacity == 1 && identity.Visibility == Visibility.Collapsed,
                "El tráiler sustituye al título en la esquina y la ficha le hace sitio");

            // When the trailer is over the title comes back with its animation, and some time later the trailer is asked for again.
            var metaTitle = HomeRailField<TextBlock>(window, "_gameMetaTitle");
            typeof(ControllerWindow).GetMethod("HomeTrailerPreviewVisibilityChanged", HomeRailFlags)!.Invoke(window, [false]);
            await Task.Delay(120);
            Check(slot.HasAnimatedProperties && host.HasAnimatedProperties && identity.Visibility == Visibility.Visible && identity.Opacity < 1,
                "Al acabar el tráiler empieza la transición de vuelta al título");
            await Task.Delay(700);
            window.UpdateLayout();
            Check(Math.Abs(slot.Height - identityHeight) < .5 && identity.Visibility == Visibility.Visible && identity.Opacity == 1
                && host.Opacity == 0 && metaTitle.Visibility == Visibility.Collapsed && !HomeRailField<bool>(window, "_gameTrailerRevealed"),
                "Al acabar el tráiler vuelve el título y la ficha recupera su altura");
            var replayTimer = HomeRailField<System.Windows.Threading.DispatcherTimer>(window, "_gameTrailerReplayTimer");
            Check(replayTimer.IsEnabled && replayTimer.Interval == TimeSpan.FromSeconds(30),
                "Treinta segundos después de volver el título se pide el tráiler otra vez");
            var previewGeneration = HomeRailField<int>(window, "_steamTrailerPreviewGeneration");
            typeof(ControllerWindow).GetMethod("ReplayGameTrailer", HomeRailFlags)!.Invoke(window, null);
            Check(HomeRailField<int>(window, "_steamTrailerPreviewGeneration") > previewGeneration && !replayTimer.IsEnabled,
                "Pasado ese tiempo se vuelve a pedir el tráiler del juego");
            typeof(ControllerWindow).GetMethod("NoteGameTrailerReady", HomeRailFlags)!.Invoke(window, [true]);
            await Task.Delay(700);
            window.UpdateLayout();
            Check(host.Opacity == 1 && identity.Visibility == Visibility.Collapsed && Math.Abs(slot.Height - HomeRailField<double>(window, "_gameVideoHeight")) < .5,
                "El tráiler vuelve a sustituir al título cuando tiene imagen");

            // The controller's context action opens the options over the game page.
            input.Invoke(window, [ControllerAction.Context]);
            await Task.Delay(400);
            var modal = HomeRailField<FrameworkElement?>(window, "_modal");
            Check(Equals(modal?.Tag, "console-selector")
                && ControllerDescendants(modal!).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("game-option-") == true) >= 4,
                "La acción contextual abre las opciones del juego");
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(300);
            Check(HomeRailField<FrameworkElement?>(window, "_modal") is null, "Volver cierra las opciones del juego");

            // Back leaves the page and stops its trailer.
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(500);
            Check(HomeRailField<object?>(window, "_detail") is null && HomeRailField<Border?>(window, "_detailTrailerHost") is null,
                "Volver sale de la ficha y suelta el tráiler");

            // A similar game of the library opens its own page; an offer opens in the offers screen.
            async Task ReopenAsync()
            {
                vm.SimilarGames.Clear();
                typeof(ControllerWindow).GetMethod("OpenGameDetails", HomeRailFlags)!.Invoke(window, [game]);
                await Task.Delay(500);
                foreach (var other in recommended) vm.SimilarGames.Add(new SimilarGameRecommendation(other, "Shares its genre", 6));
                await WaitUntilAsync(() => Task.FromResult(BandItems("offers").Count == 2 && BandItems("library").Count == recommended.Length), TimeSpan.FromSeconds(15));
                await Task.Delay(150);
                window.UpdateLayout();
            }
            await ReopenAsync();
            var similarCard = (Button)BandItems("library")[0];
            similarCard.Focus();
            input.Invoke(window, [ControllerAction.Confirm]);
            await Task.Delay(600);
            Check(HomeRailField<Game?>(window, "_detail")?.Id == (long)similarCard.Tag, "Aceptar un juego parecido de la biblioteca abre su ficha");
            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(500);
            await ReopenAsync();
            BandItems("offers")[0].Focus();
            input.Invoke(window, [ControllerAction.Confirm]);
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<string>(window, "_screen") == "Ofertas"
                && HomeRailField<object?>(window, "_storeSelectedItem") is ControllerStoreItem { Offer.Title: "Focus Arena" }
                && HomeRailField<ControllerStoreRoute>(window, "_storeRoute") == ControllerStoreRoute.Detail), TimeSpan.FromSeconds(30));
            Check(true, "Aceptar una oferta de juegos parecidos abre su página en Ofertas");
        }
        finally { window.Close(); }
    }
}
