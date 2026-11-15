using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan span) => _ticks += span.Ticks;
    }

    private static void WriteIdlePicture(string path, int width, byte shade)
    {
        var pixels = new byte[width * (width / 2) * 4];
        for (var at = 0; at < pixels.Length; at += 4) { pixels[at] = shade; pixels[at + 1] = (byte)(255 - shade); pixels[at + 2] = 90; pixels[at + 3] = 255; }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, width / 2, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void RunConsoleIdleLogicChecks()
    {
        // the quiet: five minutes by default, any input starts it over, 0 is never
        var clock = new ManualClock();
        var monitor = new ConsoleIdleMonitor(clock);
        clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        Check(!monitor.IsIdle, "Console no está inactiva antes de cumplirse los 5 minutos");
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(monitor.IsIdle, "Console está inactiva al cumplirse los 5 minutos sin actividad");
        monitor.Touch();
        clock.Advance(TimeSpan.FromMinutes(4));
        Check(!monitor.IsIdle, "Cualquier actividad vuelve a contar los minutos desde el principio");
        monitor.Minutes = 0;
        clock.Advance(TimeSpan.FromHours(10));
        Check(!monitor.IsIdle, "Con la pantalla de reposo en «Nunca» no se considera inactiva");
        Check(ConsoleIdleMonitor.NormalizeMinutes("10") == 10 && ConsoleIdleMonitor.NormalizeMinutes("0") == 0
            && ConsoleIdleMonitor.NormalizeMinutes("7") == 5 && ConsoleIdleMonitor.NormalizeMinutes("-5") == 5
            && ConsoleIdleMonitor.NormalizeMinutes("abc") == 5 && ConsoleIdleMonitor.NormalizeMinutes(null) == 5,
            "El ajuste guardado se normaliza: lo desconocido vuelve a 5 minutos y 0 significa nunca");

        // the pictures: the art each game has on this PC, never a web address, never a hidden game
        var folder = Path.Combine(Path.GetTempPath(), "LauncherLess-idle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string File_(string name) { var path = Path.Combine(folder, name); File.WriteAllBytes(path, [1]); return path; }
            Game Make(long id, string title, bool hidden = false, long seconds = 0, DateTimeOffset? last = null,
                string? background = null, string? promotional = null, string? logo = null) =>
                new(id, title, "Windows", "", "", "", null, "", false, hidden, seconds, last, "", [])
                { MetadataBackgroundPath = background, PromotionalBackgroundPath = promotional, MetadataLogoPath = logo };
            var games = new[]
            {
                Make(1, "With background", seconds: 5 * 3600 + 10 * 60, last: new DateTimeOffset(2026, 11, 3, 12, 0, 0, TimeSpan.Zero),
                    background: File_("one.jpg"), logo: File_("one-logo.png")),
                Make(2, "Promotional only", promotional: File_("two.jpg")),
                Make(3, "File is gone", background: Path.Combine(folder, "gone.jpg")),
                Make(4, "Hidden", hidden: true, background: File_("four.jpg")),
                Make(5, "Web address only", background: null) with
                {
                    AllCopies = [new GameCopy(5, 5, "Epic", "x", "", "", "", 0, null, BackgroundUrl: "https://cdn.example.com/background.jpg")]
                },
                Make(6, "No art"),
                // a stored 16:9 picture comes before the store's own (often wide) hero art
                Make(7, "Both kinds", promotional: File_("seven.jpg")) with
                {
                    AllCopies = [new GameCopy(7, 7, "Epic", "y", "", "", "", 0, null, BackgroundCachePath: File_("seven-hero.jpg"))]
                },
                // the stores a game comes from: every copy still in the library, once
                Make(8, "Two stores", promotional: File_("eight.jpg")) with
                {
                    AllCopies =
                    [
                        new GameCopy(8, 8, "Steam", "480", "", "", "", 0, null), new GameCopy(9, 8, "Epic", "z", "", "", "", 0, null),
                        new GameCopy(10, 8, "Epic", "w", "", "", "", 0, null), new GameCopy(11, 8, "GOG", "q", "", "", "", 0, null, IsRetired: true)
                    ]
                }
            };
            var slides = ConsoleIdleSlides.Build(games, new Random(1));
            Check(slides.Count == 4 && slides.Select(slide => slide.Title).Order().SequenceEqual(["Both kinds", "Promotional only", "Two stores", "With background"]),
                "La pantalla de reposo solo recorre juegos visibles con una imagen en este equipo");
            Check(slides.Single(slide => slide.Title == "Two stores").Stores.SequenceEqual(["Steam", "Epic"])
                && slides.Single(slide => slide.Title == "Both kinds").Stores.SequenceEqual(["Epic"])
                && slides.Single(slide => slide.Title == "With background").Stores.Count == 0
                && slides.All(slide => slide.Source is not null),
                "Cada diapositiva dice de qué tiendas es el juego, sin repetir ni contar las copias retiradas");
            Check(slides.Single(slide => slide.Title == "Both kinds").Picture == games[6].PromotionalBackgroundPath,
                "Prefiere la captura 16:9 guardada al arte panorámico de la tienda");
            var shown = slides.Single(slide => slide.Title == "With background");
            Check(shown.Picture == games[0].MetadataBackgroundPath && shown.Logo == games[0].MetadataLogoPath
                && shown.Playtime == games[0].PlaytimeLabel
                && shown.LastPlayed == games[0].LastPlayedAtUtc!.Value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture),
                "Cada diapositiva lleva su fondo, su logo, el tiempo jugado y la última partida");
            var promo = slides.Single(slide => slide.Title == "Promotional only");
            Check(promo.Picture == games[1].PromotionalBackgroundPath && promo.Logo is null && promo.LastPlayed is null
                && promo.Playtime == LocalizationService.TranslateKey("IdleScreenNotPlayed"),
                "Sin fondo propio sirve una imagen promocional guardada, y un juego sin jugar lo dice");
            Check(ConsoleIdleSlides.Build(games, new Random(1), maximum: 1).Count == 1, "La pantalla de reposo respeta el máximo de diapositivas");
            var firstTitles = Enumerable.Range(0, 30).Select(seed => ConsoleIdleSlides.Build(games, new Random(seed))[0].Title).Distinct().Count();
            Check(firstTitles > 1, "El orden de los juegos es aleatorio");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    // the screen itself, without a window: it opens the first picture that can be read and skips the others
    private static async Task CheckConsoleIdleScreenPicturesAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "LauncherLess-idle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var good = Path.Combine(folder, "good.png"); WriteIdlePicture(good, 800, 30);
            var tiny = Path.Combine(folder, "tiny.png"); WriteIdlePicture(tiny, 100, 60);
            var broken = Path.Combine(folder, "broken.png"); File.WriteAllBytes(broken, [1, 2, 3, 4]);
            ConsoleIdleSlide Slide(string picture, string title, string[]? stores = null, Game? source = null) =>
                new(picture, null, title, stores ?? [], "0 h", null, source);

            var none = new ConsoleIdleScreen([Slide(tiny, "Tiny"), Slide(broken, "Broken"), Slide(Path.Combine(folder, "gone.png"), "Gone")],
                motion: false, highContrast: false, CultureInfo.InvariantCulture);
            Check(!await none.PrepareAsync(), "Sin ninguna imagen legible la pantalla de reposo no aparece");
            var screen = new ConsoleIdleScreen([Slide(broken, "Broken"), Slide(tiny, "Tiny"), Slide(good, "Good")],
                motion: false, highContrast: false, new CultureInfo("en-US"), () => new DateTime(2026, 11, 15, 13, 5, 0));
            Check(await screen.PrepareAsync(), "Salta las imágenes ilegibles o demasiado pequeñas hasta encontrar una que se abre");
            var host = new Grid();
            host.Children.Add(screen);
            screen.Begin();
            Check(screen.Current?.Title == "Good" && screen.Children.OfType<Image>().Any(image => image.Source is BitmapSource { PixelWidth: 800 })
                && screen.Children.OfType<Image>().All(image => image.Source is null || image.Source.IsFrozen),
                "Muestra la primera imagen legible, ya descodificada y compartible");
            Check(screen.ClockText == new DateTime(2026, 11, 15, 13, 5, 0).ToString("t", new CultureInfo("en-US")),
                "Muestra la hora con el formato de la región");
            Check(screen.Clock.FontWeight == FontWeights.Bold, "El reloj se muestra en negrita");
            screen.Stop();
            Check(host.Children.Count == 0, "Al terminar se retira del lugar donde estaba");

            // where the game comes from: the mark of each store that has one and its name, instead of whether it is installed
            var stores = new ConsoleIdleScreen([Slide(good, "Stores", ["Steam", "Epic", "Equipo"])],
                motion: false, highContrast: false, new CultureInfo("en-US"));
            await stores.PrepareAsync();
            stores.Begin();
            var texts = LogicalDescendants(stores).OfType<TextBlock>().Select(text => text.Text).ToList();
            Check(texts.Contains(GameCopy.StoreLabel("Steam")) && texts.Contains(GameCopy.StoreLabel("Epic")) && texts.Contains(GameCopy.StoreLabel("Equipo")),
                "Junto al título aparece el nombre de cada tienda del juego");
            Check(LogicalDescendants(stores).OfType<Viewbox>().Count() == 2,
                "Las tiendas con logo lo llevan junto a su nombre y las demás solo el nombre");
            Check(texts.All(text => !text.Contains("nstalled", StringComparison.Ordinal) && !text.Contains("nstalado", StringComparison.Ordinal)),
                "Ya no dice si el juego está instalado");
            stores.Stop(immediately: true);

            // the title logo of a game whose art has none: looked for once per game, awaited a moment, never held up for
            var logoFile = Path.Combine(folder, "logo.png"); WriteIdleLogo(logoFile);
            var game = new Game(1, "Logo game", "Windows", "", "", "", null, "", false, false, 0, null, "", []);
            var asked = new List<string>();
            Task<string?> Finder(ConsoleIdleSlide slide, CancellationToken token)
            {
                lock (asked) asked.Add(slide.Title);
                return Task.FromResult<string?>(slide.Title == "Has logo" ? logoFile : null);
            }
            var withLogos = new ConsoleIdleScreen([Slide(good, "Has logo", source: game), Slide(good, "No logo", source: game), Slide(good, "No source")],
                motion: false, highContrast: false, new CultureInfo("en-US"), findLogo: Finder, logoWait: TimeSpan.FromMilliseconds(300));
            await withLogos.PrepareAsync();
            withLogos.Begin();
            Check(LogicalDescendants(withLogos).OfType<Image>().Any(image => image.Source is BitmapSource { PixelWidth: 200 })
                && LogicalDescendants(withLogos).OfType<TextBlock>().All(text => text.Text != "Has logo"),
                "Un juego sin logo propio muestra el que se le encuentra en lugar del título escrito");
            await WaitUntilAsync(() => Task.FromResult(asked.Count >= 2), TimeSpan.FromSeconds(5));
            await Task.Delay(700);
            Check(asked.Count == 2 && asked.Contains("Has logo") && asked.Contains("No logo"),
                "El logo se busca una sola vez por juego, y solo de los que lo tienen por buscar");
            withLogos.Stop(immediately: true);

            CancellationToken seen = default;
            var slowSearch = new TaskCompletionSource<string?>();
            var slow = new ConsoleIdleScreen([Slide(good, "Slow", source: game)], motion: false, highContrast: false, new CultureInfo("en-US"),
                findLogo: (_, token) => { seen = token; return slowSearch.Task; }, logoWait: TimeSpan.FromMilliseconds(200));
            var watch = Stopwatch.StartNew();
            var opened = await slow.PrepareAsync();
            Check(opened && watch.Elapsed < TimeSpan.FromSeconds(3), "La pantalla no espera indefinidamente a un logo que tarda");
            slow.Begin();
            Check(LogicalDescendants(slow).OfType<TextBlock>().Any(text => text.Text == "Slow"), "Sin logo a tiempo muestra el título escrito");
            slow.Stop(immediately: true);
            Check(seen.IsCancellationRequested, "Al terminar se cancela la búsqueda de logos que seguía en marcha");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var deeper in LogicalDescendants(child)) yield return deeper;
    }

    private static void WriteIdleLogo(string path)
    {
        var pixels = new byte[200 * 80 * 4];
        for (var at = 0; at < pixels.Length; at += 4) { pixels[at] = 255; pixels[at + 1] = 255; pixels[at + 2] = 255; pixels[at + 3] = 255; }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(200, 80, 96, 96, PixelFormats.Bgra32, null, pixels, 200 * 4)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    // the title logo a game lacks: Steam's, for the game or for the Steam game of the same name, kept on disk and asked for only
    // as far as the images policy of Media settings allows
    private static async Task CheckGameTitleLogosAsync(TemporaryLibrary library, MainViewModel vm)
    {
        var png = EpicChecksPngBytes();
        var requests = new List<string>();
        var searches = new List<string>();
        var root = Path.Combine(library.Root, "title-logos");
        HttpResponseMessage Cdn(HttpRequestMessage request, int _)
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath switch
            {
                "/steam/apps/111/logo.png" or "/steam/apps/222/logo.png" or "/steam/apps/333/logo.png" =>
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) },
                "/steam/apps/500/logo.png" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                "/steam/apps/600/logo.png" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("<html>not a picture</html>"u8.ToArray()) },
                "/steam/apps/700/logo.png" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. png.Take(8), .. new byte[2_500_000]]) },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }
        Task<uint?> Search(string title, CancellationToken _)
        {
            searches.Add(title);
            return title switch
            {
                "Epic Only Game" => Task.FromResult<uint?>(222),
                "Search Fails" => throw new HttpRequestException("Steam is not answering"),
                _ => Task.FromResult<uint?>(null)
            };
        }
        Game Make(long id, string title, GameCopy? copy = null) =>
            new Game(id, title, "Windows", "", "", "", null, "", false, false, 0, null, "", []) { AllCopies = copy is null ? [] : [copy] };
        GameCopy Epic(long id) => new(id, id, "Epic", "app-" + id, "", "", "", 0, null);
        GameCopy Steam(long id, string app) => new(id, id, "Steam", app, "", "", "", 0, null);
        HashSet<string> Markers() => Directory.Exists(root) ? Directory.GetFiles(root, "*.none").ToHashSet() : [];

        using var logos = new GameTitleLogos(library.Store, vm.MediaPolicy, root, Search, new FakeHandler(Cdn));
        var own = Make(101, "Steam Game", Steam(101, "111"));
        var path = await logos.FindAsync(own);
        Check(path is not null && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.ReadAllBytes(path).SequenceEqual(png)
            && requests.SequenceEqual(["/steam/apps/111/logo.png"]) && searches.Count == 0,
            "Un juego de Steam recibe el logo de su propia aplicación, sin buscar por título");
        Check(await logos.FindAsync(own) == path && requests.Count == 1, "Un logo ya guardado no vuelve a pedirse");

        // a game of another store: the Steam game with exactly its name, or the one it was already tied to
        var other = await logos.FindAsync(Make(102, "Epic Only Game", Epic(102)));
        Check(other is not null && other != path && searches.SequenceEqual(["Epic Only Game"]) && requests.Last() == "/steam/apps/222/logo.png",
            "Un juego de otra tienda recibe el logo del juego de Steam que se llama igual");
        await library.Store.SetMediaSourceAsync(2, "Steam", "333", exactSteamTitleMatch: true);
        var searchesBefore = searches.Count;
        var tied = await logos.FindAsync(Make(2, "Focus Two", Epic(2)));
        Check(tied is not null && searches.Count == searchesBefore && requests.Last() == "/steam/apps/333/logo.png",
            "Un juego ya asociado a una aplicación de Steam usa esa, sin buscar de nuevo");

        // "there is none" is remembered for a while, a failed request is not
        var before = Markers();
        var nothing = Make(103, "Nothing Matches", Epic(103));
        Check(await logos.FindAsync(nothing) is null && Markers().Count == before.Count + 1, "Si Steam no tiene un juego con ese nombre se recuerda que no hay logo");
        var marker = Markers().Except(before).Single();
        searchesBefore = searches.Count;
        Check(await logos.FindAsync(nothing) is null && searches.Count == searchesBefore, "Mientras tanto no se vuelve a preguntar");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-31));
        await logos.FindAsync(nothing);
        Check(searches.Count == searchesBefore + 1, "Pasado un mes se vuelve a preguntar");
        before = Markers();
        var failing = Make(104, "Search Fails", Epic(104));
        Check(await logos.FindAsync(failing) is null && await logos.FindAsync(failing) is null
            && searches.Count(title => title == "Search Fails") == 2 && Markers().SetEquals(before),
            "Si la búsqueda falla no se recuerda nada y se vuelve a intentar");
        var requestsBefore = requests.Count;
        var broken = Make(105, "Server Error", Steam(105, "500"));
        Check(await logos.FindAsync(broken) is null && await logos.FindAsync(broken) is null && requests.Count == requestsBefore + 2 && Markers().SetEquals(before),
            "Si Steam responde con un error del servidor no se recuerda nada y se vuelve a intentar");
        Check(await logos.FindAsync(Make(106, "Steam Without Logo", Steam(106, "404"))) is null && Markers().Count == before.Count + 1,
            "Si Steam no tiene logo para su aplicación se recuerda");
        Check(await logos.FindAsync(Make(107, "Not A Picture", Steam(107, "600"))) is null && await logos.FindAsync(Make(108, "Too Big", Steam(108, "700"))) is null
            && Markers().Count == before.Count + 3,
            "Lo que no es una imagen PNG o pesa demasiado se descarta y se recuerda");

        // the user's choice for images comes first: nothing is asked, nothing is remembered
        var original = (await vm.MediaPolicy.LoadAsync()).Images;
        try
        {
            foreach (var denied in new[] { MediaContentPolicy.Disabled, original with { NetworkMode = MediaNetworkMode.Manual } })
            {
                await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Images, denied);
                requestsBefore = requests.Count; searchesBefore = searches.Count; var markersBefore = Markers();
                Check(await logos.FindAsync(Make(110, "Policy Game", Epic(110))) is null && requests.Count == requestsBefore
                    && searches.Count == searchesBefore && Markers().SetEquals(markersBefore),
                    "Con la red de imágenes en " + denied.NetworkMode + " no se pide ningún logo ni se recuerda que falte");
            }
        }
        finally { await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Images, original); }

        // the gallery hands the same service to the screens, and keeps it with the rest of the library's media
        using var http = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var gallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs, new SteamStoreScreenshotProvider(http),
            new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), http), null, (_, _) => Task.FromResult<uint?>(222),
            () => new FakeHandler(Cdn));
        var viaGallery = await gallery.FindTitleLogoAsync(Make(120, "Through The Gallery", Epic(120)));
        Check(viaGallery is not null && viaGallery.StartsWith(Path.Combine(library.Root, "Media", "Logos"), StringComparison.OrdinalIgnoreCase),
            "La galería de medios entrega el logo desde la carpeta de medios de la biblioteca");
    }

    // a real Console window: it appears after the quiet, never where it would be in the way, and its waking input does nothing else
    private static async Task CheckConsoleIdleScreenAsync(TemporaryLibrary library, MainViewModel vm)
    {
        vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var first = Path.Combine(library.Root, "idle-one.png"); WriteIdlePicture(first, 800, 20);
        var second = Path.Combine(library.Root, "idle-two.png"); WriteIdlePicture(second, 800, 200);
        string Sql(string path) => path.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync("UPDATE GameCopies SET Store='Epic', ExternalId='idle-one', ProviderNamespace='idle-one-ns', CatalogItemId='idle-one-cat', ArtifactId='idle-one', "
            + $"BackgroundCachePath='{Sql(first)}' WHERE Id=1; "
            + "UPDATE GameCopies SET Store='Epic', ExternalId='idle-two', ProviderNamespace='idle-two-ns', CatalogItemId='idle-two-cat', ArtifactId='idle-two', "
            + $"BackgroundCachePath='{Sql(second)}' WHERE Id=2;");
        await library.Store.SetPreferenceAsync("controller.override.Epic.idle-one", "Full");
        await library.Store.SetPreferenceAsync("controller.override.Epic.idle-two", "Full");
        // the gallery that finds the games' title logos: every title is "found" on Steam, and only logo files exist on its CDN
        var logoPng = EpicChecksPngBytes();
        using var offline = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var gallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs, new SteamStoreScreenshotProvider(offline),
            new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), offline), new EpicStoreScreenshotProvider(offline),
            (_, _) => Task.FromResult<uint?>(777),
            () => new FakeHandler((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/logo.png", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(logoPng) }
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, mediaGalleryService: gallery)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            T Field<T>(string name) => (T)typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
            var gamesField = typeof(ControllerWindow).GetField("_games", flags)!;
            await WaitUntilAsync(() => Task.FromResult(((IEnumerable<Game>)gamesField.GetValue(window)!).Count() == 2), TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => Task.FromResult(Field<object?>("_loadingScreen") is null), TimeSpan.FromSeconds(60));
            // Console opens its profile chooser on entry: choose the active profile, as a player would
            await Task.Delay(1000);
            var modalField = typeof(ControllerWindow).GetField("_modal", flags)!;
            if (modalField.GetValue(window) is FrameworkElement chooser)
            {
                static IEnumerable<DependencyObject> Below(DependencyObject root)
                {
                    for (var at = 0; at < VisualTreeHelper.GetChildrenCount(root); at++)
                    {
                        var child = VisualTreeHelper.GetChild(root, at);
                        yield return child;
                        foreach (var deeper in Below(child)) yield return deeper;
                    }
                }
                var profile = Below(chooser).OfType<Button>().First(button => button.Tag is string tag && tag.StartsWith("quick-profile-", StringComparison.Ordinal));
                ((IInvokeProvider)new ButtonAutomationPeer(profile).GetPattern(PatternInterface.Invoke)!).Invoke();
                await WaitUntilAsync(() => Task.FromResult(modalField.GetValue(window) is null), TimeSpan.FromSeconds(20));
            }
            window.Activate();
            await WaitUntilAsync(() => Task.FromResult(window.IsActive), TimeSpan.FromSeconds(10));

            var clock = new ManualClock();
            typeof(ControllerWindow).GetField("_idleMonitor", flags)!.SetValue(window, new ConsoleIdleMonitor(clock));
            var check = typeof(ControllerWindow).GetMethod("CheckIdleScreen", flags)!;
            var input = typeof(ControllerWindow).GetMethod("Input", flags)!;
            var root = Field<Grid>("_root");
            ConsoleIdleScreen? Screen() => root.Children.OfType<ConsoleIdleScreen>().FirstOrDefault();
            var source = PresentationSource.FromVisual(window)!;
            KeyEventArgs Press(Key key) { var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent }; window.RaiseEvent(args); return args; }
            async Task ShowAsync()
            {
                clock.Advance(TimeSpan.FromMinutes(5));
                check.Invoke(window, null);
                await WaitUntilAsync(() => Task.FromResult(window.IdleScreenShowing && Screen()?.Current is not null), TimeSpan.FromSeconds(15));
            }

            // the controls: the same keys do act when the screen is not up
            Press(Key.F10);
            Check(modalField.GetValue(window) is not null, "F10 abre el menú rápido cuando no está la pantalla de reposo");
            typeof(ControllerWindow).GetMethod("Dismiss", flags, null, Type.EmptyTypes, null)!.Invoke(window, null);
            input.Invoke(window, [ControllerAction.Menu]);
            Check(modalField.GetValue(window) is not null, "El botón de menú abre el menú rápido cuando no está la pantalla de reposo");
            typeof(ControllerWindow).GetMethod("Dismiss", flags, null, Type.EmptyTypes, null)!.Invoke(window, null);

            // after the quiet
            clock.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
            check.Invoke(window, null);
            await Task.Delay(500);
            Check(!window.IdleScreenShowing, "La pantalla de reposo no aparece antes de los 5 minutos");
            await ShowAsync();
            var screen = Screen()!;
            Check(Panel.GetZIndex(screen) > 96 && screen.Current is { } slide && slide.Title is "Focus One" or "Focus Two"
                && screen.Children.OfType<Image>().Any(image => image.Source is BitmapSource { PixelWidth: 800 }),
                "Tras 5 minutos sin actividad aparece sobre todo lo demás con el fondo de un juego de la biblioteca");
            var now = DateTime.Now;
            Check(screen.ClockText == now.ToString("t", CultureInfo.CurrentCulture) || screen.ClockText == now.AddMinutes(-1).ToString("t", CultureInfo.CurrentCulture),
                "Muestra la hora");
            // these games are Epic's and have no logo of their own: the one Steam has for the game of that name is looked for and shown
            Check(LogicalDescendants(screen).OfType<Image>().Any(image => image.Source is BitmapSource { PixelWidth: 40 })
                && Directory.Exists(Path.Combine(library.Root, "Media", "Logos")) && Directory.GetFiles(Path.Combine(library.Root, "Media", "Logos"), "*.png").Length >= 1,
                "Para un juego de otra tienda sin logo propio la ventana muestra el que encuentra en Steam y lo guarda");
            Check(!window.NotificationsCanShow(), "Los avisos esperan mientras está la pantalla de reposo");

            // its waking input does nothing else
            var wake = Press(Key.F10);
            Check(wake.Handled && !window.IdleScreenShowing && modalField.GetValue(window) is null,
                "La tecla que despierta la pantalla de reposo no hace nada más");
            Check(window.NotificationsCanShow(), "Los avisos vuelven en cuanto se despierta");
            await ShowAsync();
            input.Invoke(window, [ControllerAction.Menu]);
            Check(!window.IdleScreenShowing && modalField.GetValue(window) is null,
                "El botón del mando que la despierta no hace nada más");
            await ShowAsync();
            var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Mouse.PreviewMouseDownEvent, Source = window };
            window.RaiseEvent(click);
            Check(click.Handled && !window.IdleScreenShowing, "El clic que la despierta no llega a nada más");

            // a mouse that only rests on the window does not wake it; one that moves does
            await ShowAsync();
            var idleMouse = typeof(ControllerWindow).GetField("_idleMouse", flags)!;
            idleMouse.SetValue(window, Mouse.PrimaryDevice.GetPosition(window));
            window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.PreviewMouseMoveEvent, Source = window });
            Check(window.IdleScreenShowing, "Un ratón quieto sobre la ventana no despierta la pantalla de reposo");
            idleMouse.SetValue(window, new Point(-1, -1));
            window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.PreviewMouseMoveEvent, Source = window });
            Check(!window.IdleScreenShowing, "Un ratón que se mueve despierta la pantalla de reposo");

            // where it would be in the way
            var screenField = typeof(ControllerWindow).GetField("_screen", flags)!;
            screenField.SetValue(window, "Navegador");
            clock.Advance(TimeSpan.FromMinutes(5));
            check.Invoke(window, null);
            await Task.Delay(500);
            Check(!window.IdleScreenShowing && !window.IdleScreenAllowedHere(), "No aparece sobre una página web");
            screenField.SetValue(window, "Inicio");
            var minutes = ConsoleIdleMonitor.MinuteChoices;
            Check(minutes.SequenceEqual([0, 5, 10, 20]), "El ajuste ofrece nunca, 5, 10 y 20 minutos");
            // the setting off
            ((ConsoleIdleMonitor)typeof(ControllerWindow).GetField("_idleMonitor", flags)!.GetValue(window)!).Minutes = 0;
            clock.Advance(TimeSpan.FromHours(1));
            check.Invoke(window, null);
            await Task.Delay(500);
            Check(!window.IdleScreenShowing, "En «Nunca» la pantalla de reposo no aparece");
        }
        finally { window.Close(); }
    }
}
