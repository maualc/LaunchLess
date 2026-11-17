using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private const BindingFlags CaptureFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    // Console's Captures screen: a grid of previews of the screenshots and clips found in the watched folders. With LL_TILE_SHOTS set to a
    // folder, each stage is saved as a picture.
    private static int RunConsoleCaptureChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckConsoleCapturesAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console Captures checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    // A game scene drawn from shapes, so each preview is recognisable in a rendered picture.
    private static void WriteSceneImage(string path, int width, int height, Color sky, Color ground, Color sun, bool jpeg)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(new LinearGradientBrush(sky, Color.FromRgb((byte)(sky.R / 3), (byte)(sky.G / 3), (byte)(sky.B / 3)), 90), null, new Rect(0, 0, width, height));
            context.DrawEllipse(new SolidColorBrush(sun), null, new Point(width * .72, height * .3), height * .14, height * .14);
            context.DrawRectangle(new SolidColorBrush(ground), null, new Rect(0, height * .72, width, height * .28));
            for (var index = 0; index < 5; index++)
                context.DrawRectangle(new SolidColorBrush(Color.FromArgb(210, ground.R, ground.G, ground.B)), null,
                    new Rect(width * (.08 + index * .18), height * (.5 - index % 3 * .06), width * .08, height * (.22 + index % 3 * .06)));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        BitmapEncoder encoder = jpeg ? new JpegBitmapEncoder { QualityLevel = 88 } : new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    private static async Task CheckConsoleCapturesAsync()
    {
        // LL_TILE_LANG=es-ES renders the screen in Spanish (the checks that read texts expect English)
        var spanish = Environment.GetEnvironmentVariable("LL_TILE_LANG") == "es-ES";
        if (spanish) LocalizationService.SetLanguage("es-ES");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("media.personal.defaultsInitialized", "true");
        var launcher = Path.Combine(library.Root, "capture-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Skyline Run','Windows','','2026-01-01'),(2,'Nova Drift','Windows','','2026-01-01'),(3,'Idle Game','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Steam','1111','{launcherSql}'),(2,2,'Equipo','nova-drift','{launcherSql}'),(3,3,'Equipo','idle-game','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Steam.1111','Full'),('controller.override.Equipo.nova-drift','Full'),('controller.override.Equipo.idle-game','Full');
            """);

        // Steam's layout (a thumbnails folder next to the pictures), a folder named after a game, and an unnamed recorder folder with clips
        var root = Path.Combine(library.Root, "captures");
        var steamShots = Path.Combine(root, "remote", "1111", "screenshots");
        var steamThumbs = Path.Combine(steamShots, "thumbnails");
        var novaFolder = Path.Combine(root, "Nova Drift");
        var recorder = Path.Combine(root, "NVIDIA", "Desktop");
        var otherSteam = Path.Combine(root, "remote", "2222", "screenshots");
        foreach (var folder in new[] { steamThumbs, novaFolder, recorder, otherSteam }) Directory.CreateDirectory(folder);
        var scenes = new (string Folder, string Name, Color Sky, Color Ground, Color Sun, int HoursAgo)[]
        {
            (steamShots, "20261116201512_1.jpg", Color.FromRgb(40, 90, 180), Color.FromRgb(20, 60, 50), Color.FromRgb(255, 210, 90), 20),
            (steamShots, "20261116203044_1.jpg", Color.FromRgb(150, 60, 120), Color.FromRgb(50, 30, 60), Color.FromRgb(255, 140, 90), 19),
            (steamShots, "20261114184502_1.jpg", Color.FromRgb(30, 130, 120), Color.FromRgb(15, 50, 70), Color.FromRgb(240, 240, 190), 70),
            (novaFolder, "Nova Drift 2026.11.15 - 21.03.11.png", Color.FromRgb(180, 90, 40), Color.FromRgb(70, 35, 20), Color.FromRgb(255, 240, 160), 44),
            (novaFolder, "Nova Drift 2026.11.10 - 22.40.52.png", Color.FromRgb(70, 70, 150), Color.FromRgb(25, 25, 60), Color.FromRgb(200, 200, 255), 170),
            (recorder, "Desktop 2026.11.12 - 19.20.01.png", Color.FromRgb(60, 140, 70), Color.FromRgb(20, 60, 30), Color.FromRgb(230, 255, 180), 120),
            (otherSteam, "20261115100000_1.jpg", Color.FromRgb(120, 50, 50), Color.FromRgb(50, 20, 20), Color.FromRgb(255, 200, 200), 52)
        };
        foreach (var scene in scenes)
        {
            var path = Path.Combine(scene.Folder, scene.Name);
            WriteSceneImage(path, 1280, 720, scene.Sky, scene.Ground, scene.Sun, scene.Name.EndsWith(".jpg", StringComparison.Ordinal));
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddHours(-scene.HoursAgo));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-scene.HoursAgo));
            if (scene.Folder == steamShots)
            {
                var thumb = Path.Combine(steamThumbs, scene.Name);
                WriteSceneImage(thumb, 200, 112, scene.Sky, scene.Ground, scene.Sun, true);
                File.SetLastWriteTimeUtc(thumb, DateTime.UtcNow.AddHours(-scene.HoursAgo));
            }
        }
        // two clips: an MP4 header is enough for the catalog; Windows draws no thumbnail from it
        foreach (var (name, hoursAgo) in new[] { ("Skyline Run 2026.11.16 - 20.55.02.mp4", 18), ("Desktop 2026.11.13 - 12.01.10.mp4", 96) })
        {
            var folder = name.StartsWith("Desktop", StringComparison.Ordinal) ? recorder : novaFolder;
            var clip = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(clip, [0, 0, 0, 16, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0]);
            File.SetCreationTimeUtc(clip, DateTime.UtcNow.AddHours(-hoursAgo));
            File.SetLastWriteTimeUtc(clip, DateTime.UtcNow.AddHours(-hoursAgo));
        }

        await using var catalog = new PersonalMediaCatalogService(library.Store);
        await catalog.InitializeAsync();
        await catalog.AddFolderAsync(root);

        using var steamHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, personalMediaCatalog: catalog)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", CaptureFlags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 2), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            if (Environment.GetEnvironmentVariable("LL_TILE_SIZE")?.Split('x') is [var wide, var high] && double.TryParse(wide, out var width) && double.TryParse(high, out var height))
            { window.Width = width; window.Height = height; }
            var input = typeof(ControllerWindow).GetMethod("Input", CaptureFlags)!;
            async Task Press(ControllerAction action, int wait = 400) { input.Invoke(window, [action]); await Task.Delay(wait); window.UpdateLayout(); }
            static bool IsCard(Button button) => button.Tag is "console-capture-clip" or "console-capture-missing" || button.Tag?.GetType().Name == "ConsoleViewerPicture";
            Button[] Cards() => ControllerDescendants(window).OfType<Button>().Where(IsCard).ToArray();
            static bool HasPicture(Button card) => ControllerDescendants(card).OfType<Image>().Any(image => image.Source is BitmapSource { PixelWidth: > 0 });
            static string Name(Button button) => System.Windows.Automation.AutomationProperties.GetName(button);
            Button Named(string name) => ControllerDescendants(window).OfType<Button>().First(button => Name(button) == name);
            Button Starting(string start) => ControllerDescendants(window).OfType<Button>().First(button => Name(button).StartsWith(start, StringComparison.Ordinal));
            FrameworkElement? Focused() => System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
            FrameworkElement? Modal() => HomeRailField<FrameworkElement?>(window, "_modal");
            TextBlock Summary() => HomeRailField<TextBlock>(window, "_captureSummary");
            void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Button[] ModalButtons() => ControllerDescendants(Modal()!).OfType<Button>().ToArray();
            var go = typeof(ControllerWindow).GetMethod("Go", CaptureFlags, null, [typeof(string)], null)!;
            go.Invoke(window, ["Capturas"]);
            await WaitUntilAsync(() => Task.FromResult(Cards().Length == 9 && Cards().Count(HasPicture) == 7), TimeSpan.FromSeconds(30));
            // the scan that follows the first read can still change what the grid shows (and rebuild it): wait until it has settled
            var lastSignature = ""; var steady = 0;
            for (var wait = 0; wait < 150 && steady < 12; wait++)
            {
                await Task.Delay(150);
                var signature = HomeRailField<string>(window, "_captureSignature") + "|" + Summary().Text;
                if (signature == lastSignature) steady++; else { steady = 0; lastSignature = signature; }
            }
            await WaitUntilAsync(() => Task.FromResult(Cards().Count(HasPicture) == 7), TimeSpan.FromSeconds(10));
            window.UpdateLayout();
            SaveTileShot(window, "captures-1-grid");
            if (spanish)
            {
                HomeRailField<Dictionary<string, Button>>(window, "_navButtons")["Capturas"].Focus();
                await Press(ControllerAction.Down, 700);
                await Press(ControllerAction.Right, 900);
                SaveTileShot(window, "captures-2-focus");
                await Press(ControllerAction.Context, 700);
                SaveTileShot(window, "captures-4-options");
                await Press(ControllerAction.Back, 500);
                Named("Carpetas").Focus();
                await Press(ControllerAction.Confirm, 700);
                SaveTileShot(window, "captures-8-folders");
                return;
            }

            // the grid lists what the folders hold once, newest first, each picture with a preview of what it is
            var cards = Cards();
            var titles = cards.Select(Name).ToArray();
            Check(cards.Length == 9 && cards.Count(card => card.Tag is "console-capture-clip") == 2,
                $"Capturas muestra siete imágenes y dos clips, sin las copias de miniaturas de Steam ({cards.Length} tarjetas)");
            Check(cards.Count(HasPicture) == 7, "Cada imagen muestra su vista previa");
            Check(titles.Any(title => title.StartsWith("Desktop · ", StringComparison.Ordinal)) && titles.Any(title => title.StartsWith("Steam app 2222 · ", StringComparison.Ordinal))
                    && titles.Count(title => title.StartsWith("Skyline Run · ", StringComparison.Ordinal)) >= 3,
                "Una captura sin juego dice de qué es por su nombre de archivo o por la aplicación de Steam: " + string.Join(" | ", titles));
            Check(Summary().Text.Contains('9') && ControllerDescendants(window).OfType<Button>().Any(button => Name(button) == "Add folder")
                    && ControllerDescendants(window).OfType<Button>().Any(button => Name(button) == "Folders"),
                $"La cabecera cuenta las capturas y ofrece Añadir carpeta y Carpetas ({Summary().Text})");
            var columns = HomeRailField<int>(window, "_captureColumns");
            var firstTop = cards[0].TranslatePoint(new Point(), window).Y;
            var firstRowCount = cards.Count(card => Math.Abs(card.TranslatePoint(new Point(), window).Y - firstTop) < 2);
            Check(firstRowCount == columns && columns >= 3, $"Las tarjetas llenan filas del número de columnas calculado ({firstRowCount} de {columns})");
            Check(cards.All(card => Math.Abs(card.ActualWidth / card.ActualHeight - 16d / 9) < .08), "Cada tarjeta tiene la proporción 16:9 de una captura");

            // coming down from the navigation lands on the first picture, which glows behind the page
            HomeRailField<Dictionary<string, Button>>(window, "_navButtons")["Capturas"].Focus();
            await Press(ControllerAction.Down, 700);
            Check(ReferenceEquals(Focused(), cards[0]), "Bajar desde la navegación lleva a la primera captura");
            var background = HomeRailField<Image>(window, "_background");
            // a clip without a frame leaves the plain background; the next picture in focus glows behind the page
            await Task.Delay(500);
            Check(background.Source is null, "Una captura sin imagen deja el fondo liso");
            await Press(ControllerAction.Right, 700);
            for (var wait = 0; wait < 40 && !(background.Visibility == Visibility.Visible && background.Source is not null); wait++) await Task.Delay(100);
            Check(background.Visibility == Visibility.Visible && background.Source is not null && background.Opacity > .3,
                $"La captura en foco se ve tras la página (visibilidad {background.Visibility}, origen {background.Source is not null}, opacidad {background.Opacity}, foco {(Focused() is Button on ? Name(on) : Focused()?.GetType().Name)}, tarjeta 1 {Array.IndexOf(cards, Focused() as Button)}; c0 {cards[0].TranslatePoint(new Point(), window)} {cards[0].ActualWidth}x{cards[0].ActualHeight}; c1 {cards[1].TranslatePoint(new Point(), window)} vis {cards[1].IsVisible}; game {Starting("Game:").TranslatePoint(new Point(), window)} {Starting("Game:").ActualWidth}; win {window.ActualWidth}x{window.ActualHeight})");
            SaveTileShot(window, "captures-2-focus");

            // the focus moves through the grid by rows and columns
            Check(ReferenceEquals(Focused(), cards[1]), $"Derecha pasa a la captura siguiente (foco {(Focused() is Button now ? Name(now) : Focused()?.GetType().Name)}, en la lista actual {Array.IndexOf(Cards(), Focused() as Button)}, lista cambiada {!Cards().SequenceEqual(cards)})");
            await Press(ControllerAction.Down);
            Check(ReferenceEquals(Focused(), cards[1 + columns]), $"Abajo pasa a la misma columna de la fila siguiente (foco {(Focused() is Button down ? Name(down) : Focused()?.GetType().Name ?? "nada")}, índice {Array.IndexOf(Cards(), Focused() as Button)}, lista cambiada {!Cards().SequenceEqual(cards)})");
            await Press(ControllerAction.Up);
            var navigationButtons = HomeRailField<Dictionary<string, Button>>(window, "_navButtons").Values.ToHashSet();
            bool IsHeaderButton(FrameworkElement? element) => element is Button button && !IsCard(button) && !navigationButtons.Contains(button) && Name(button).Length > 0;
            Check(ReferenceEquals(Focused(), cards[1]), "Arriba vuelve a la primera fila");
            await Press(ControllerAction.Up);
            Check(IsHeaderButton(Focused()), $"Arriba desde la primera fila llega a los botones de la cabecera, no a la navegación ({(Focused() is Button reached ? Name(reached) : "nada")}; controles {HomeRailField<List<Button>>(window, "_captureControls").Count}, visibles {HomeRailField<List<Button>>(window, "_captureControls").Count(b => b.IsVisible && b.IsEnabled)})");

            // every button of the header can be reached sideways from there, and Down goes back to the pictures
            var reachable = new HashSet<string>();
            void Note() { if (IsHeaderButton(Focused())) reachable.Add(Name((Button)Focused()!)); }
            Note();
            var walk = new List<string>();
            // each direction is followed until the focus stops moving, waiting for the layout after every press
            foreach (var direction in new[] { ControllerAction.Left, ControllerAction.Right })
                for (var step = 0; step < 12; step++)
                {
                    var before = Focused();
                    await Press(direction, 250);
                    for (var wait = 0; wait < 10 && ReferenceEquals(Focused(), before) && step == 0; wait++) await Task.Delay(50);
                    Note();
                    walk.Add(Focused() is Button stop ? Name(stop) : "?");
                    if (ReferenceEquals(Focused(), before)) break;
                }
            var required = new[] { "All", "Screenshots", "Clips", "Game:", "Date:", "Add folder", "Rescan folders", "Folders" };
            Check(required.All(name => reachable.Any(found => found.StartsWith(name, StringComparison.Ordinal))),
                "El foco llega a todos los botones de la cabecera: " + string.Join(" | ", reachable) + " (recorrido: " + string.Join(" > ", walk) + "; botones: "
                + string.Join(", ", HomeRailField<List<Button>>(window, "_captureControls").Select(button =>
                    $"{Name(button)}@{button.TranslatePoint(new Point(), window).X:0},{button.TranslatePoint(new Point(), window).Y:0} {(button.IsVisible ? "v" : "-")}{(button.IsEnabled ? "e" : "-")}{(button.Focusable ? "f" : "-")}")) + ")");
            Starting("Clips").Focus();
            await Press(ControllerAction.Down, 400);
            Check(IsCard(Focused() as Button ?? new Button()), "Abajo desde los botones de la cabecera vuelve a las capturas");

            // the picture in focus glows with about the same light whatever its brightness
            double Light(Button card)
            {
                var source = ControllerDescendants(card).OfType<Image>().Select(image => image.Source).OfType<BitmapSource>().First();
                var converted = new FormatConvertedBitmap(new TransformedBitmap(source, new ScaleTransform(24d / source.PixelWidth, 24d / source.PixelWidth)), PixelFormats.Bgra32, null, 0);
                var pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
                converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
                double total = 0;
                for (var index = 0; index < pixels.Length; index += 4) total += (pixels[index + 2] * .2126 + pixels[index + 1] * .7152 + pixels[index] * .0722) / 255d;
                return total / (pixels.Length / 4);
            }
            var lights = new List<double>(); var brightness = new List<double>();
            foreach (var card in cards.Where(HasPicture))
            {
                card.Focus();
                await Task.Delay(1100);
                lights.Add(Light(card) * background.Opacity);
                brightness.Add(Light(card));
            }
            Check(brightness.Max() / brightness.Min() > 1.25 && lights.Max() / lights.Min() < 1.3,
                $"Cada captura brilla tras la página con una luz parecida (brillo de las imágenes {brightness.Min():0.00}-{brightness.Max():0.00}, luz {lights.Min():0.000}-{lights.Max():0.000})");

            // Accept opens a screenshot in the viewer and Back returns to its card
            var shot = cards.First(card => card.Tag?.GetType().Name == "ConsoleViewerPicture");
            shot.Focus();
            await Press(ControllerAction.Confirm, 700);
            Check(HomeRailField<object?>(window, "_viewerOverlay") is not null, "Aceptar abre la captura en el visor");
            SaveTileShot(window, "captures-3-viewer");
            await Press(ControllerAction.Back, 300);
            // the viewer shrinks back into its card before it goes
            for (var wait = 0; wait < 50 && HomeRailField<object?>(window, "_viewerOverlay") is not null; wait++) await Task.Delay(100);
            await Task.Delay(300);
            Check(HomeRailField<object?>(window, "_viewerOverlay") is null && ReferenceEquals(Focused(), shot), "Volver cierra el visor y devuelve el foco a la captura");

            // X opens the options of the capture in focus
            await Press(ControllerAction.Context, 600);
            Check(Modal()?.Tag as string == "console-actions" && ModalButtons().Select(Name)
                    .Intersect(["Link to a game…", "Open file", "Open folder", "Remove from catalog", "Exclude file"]).Count() == 5,
                "X abre las opciones de la captura: vincular, abrir archivo y carpeta, quitar del catálogo y excluir");
            SaveTileShot(window, "captures-4-options");
            await Press(ControllerAction.Back, 300);
            for (var wait = 0; wait < 30 && Modal() is not null; wait++) await Task.Delay(100);
            await Task.Delay(300);
            Check(Modal() is null && ReferenceEquals(Focused(), shot), "Volver cierra las opciones y devuelve el foco a la captura");

            // the type chips: only the clips, then everything again
            Named("Clips").Focus();
            await Press(ControllerAction.Confirm, 900);
            Check(Cards().Length == 2 && Cards().All(card => card.Tag is "console-capture-clip") && Summary().Text.Contains('2'),
                $"El filtro Clips deja solo los clips ({Cards().Length}, {Summary().Text})");
            SaveTileShot(window, "captures-5-clips");
            Named("All").Focus();
            await Press(ControllerAction.Confirm, 900);
            await WaitUntilAsync(() => Task.FromResult(Cards().Length == 9), TimeSpan.FromSeconds(10));
            Check(Cards().Length == 9, "Todo vuelve a mostrar todas las capturas");

            // the game filter offers the games that have captures, and no others
            Starting("Game:").Focus();
            await Press(ControllerAction.Confirm, 700);
            var gameOptions = Modal() is not null ? ModalButtons().Select(Name).Select(label => label.Replace("  ✓", "")).Where(label => label.Length > 0).ToArray() : [];
            Check(Modal()?.Tag as string == "console-selector" && gameOptions.SequenceEqual(["All games", "Nova Drift", "Skyline Run"]),
                "El filtro de juego ofrece Todos los juegos y los juegos con capturas: " + string.Join(", ", gameOptions));
            SaveTileShot(window, "captures-6-game-filter");
            Click(ModalButtons().First(button => Name(button) == "Skyline Run"));
            await Task.Delay(900);
            Check(Cards().Length == 3 && Cards().All(card => Name(card).StartsWith("Skyline Run · ", StringComparison.Ordinal)),
                $"Elegir un juego deja solo sus capturas ({Cards().Length})");
            Starting("Game:").Focus();
            await Press(ControllerAction.Confirm, 600);
            Click(ModalButtons().First(button => Name(button).StartsWith("All games", StringComparison.Ordinal)));
            await Task.Delay(900);
            Check(Cards().Length == 9, "Todos los juegos vuelve a mostrar todas las capturas");

            // the date filter
            Starting("Date:").Focus();
            await Press(ControllerAction.Confirm, 600);
            Click(ModalButtons().First(button => Name(button).StartsWith("Last 7 days", StringComparison.Ordinal)));
            await Task.Delay(900);
            Check(Cards().Length == 8 && Starting("Date:").Content is StackPanel date && date.Children.OfType<TextBlock>().Any(text => text.Text == "Last 7 days"),
                $"El filtro de fecha deja las capturas de los últimos siete días ({Cards().Length})");
            Starting("Date:").Focus();
            await Press(ControllerAction.Confirm, 600);
            Click(ModalButtons().First(button => Name(button).StartsWith("Any date", StringComparison.Ordinal)));
            await Task.Delay(900);
            Check(Cards().Length == 9, "Cualquier fecha vuelve a mostrar todas las capturas");

            // linking a capture to a game, and taking the link away
            var desktop = Starting("Desktop · Image");
            desktop.Focus();
            await Press(ControllerAction.Context, 600);
            Click(ModalButtons().First(button => Name(button) == "Link to a game…"));
            await Task.Delay(800);
            var linkOptions = ModalButtons().Select(Name).Select(label => label.Replace("  ✓", "")).Where(label => label.Length > 0).ToArray();
            Check(linkOptions.Contains("Idle Game") && linkOptions.Contains("Nova Drift") && linkOptions.Contains("Skyline Run"),
                "Vincular ofrece todos los juegos de la biblioteca: " + string.Join(", ", linkOptions));
            SaveTileShot(window, "captures-7-link");
            Click(ModalButtons().First(button => Name(button) == "Idle Game"));
            await WaitUntilAsync(() => Task.FromResult(Cards().Any(card => Name(card).StartsWith("Idle Game · ", StringComparison.Ordinal))), TimeSpan.FromSeconds(10));
            Check(Cards().All(card => !Name(card).StartsWith("Desktop · Image", StringComparison.Ordinal)) && Cards().Any(card => Name(card).StartsWith("Idle Game · Image", StringComparison.Ordinal)),
                "Vincular una captura a un juego cambia el nombre que muestra");
            var linkedCard = Starting("Idle Game · Image");
            linkedCard.Focus();
            await Press(ControllerAction.Context, 600);
            var unlink = ModalButtons().FirstOrDefault(button => Name(button) == "Remove game link");
            Check(unlink is not null, "Una captura vinculada ofrece quitar el vínculo");
            if (unlink is not null) Click(unlink);
            await WaitUntilAsync(() => Task.FromResult(Cards().Any(card => Name(card).StartsWith("Desktop · Image", StringComparison.Ordinal))), TimeSpan.FromSeconds(10));
            Check(Cards().Any(card => Name(card).StartsWith("Desktop · Image", StringComparison.Ordinal)), "Quitar el vínculo devuelve a la captura el nombre de su archivo");

            // the folders that are read
            Named("Folders").Focus();
            await Press(ControllerAction.Confirm, 700);
            Check(Modal() is not null && ControllerDescendants(Modal()!).OfType<TextBlock>().Any(text => text.Text == Path.GetFullPath(root))
                    && ModalButtons().Select(Name).Intersect(["Stop watching", "Exclude folder"]).Count() == 2,
                "Carpetas lista las carpetas vigiladas con Dejar de vigilar y Excluir carpeta");
            SaveTileShot(window, "captures-8-folders");
            await Press(ControllerAction.Back, 500);
            Check(Modal() is null, "Volver cierra la lista de carpetas");

            // a long catalog loads by pages as the focus gets near the end
            var bulk = Path.Combine(library.Root, "bulk");
            Directory.CreateDirectory(bulk);
            for (var index = 0; index < 30; index++)
            {
                var file = Path.Combine(bulk, $"Bulk Game 2026.09.{index + 1:D2} - 12.00.00.png");
                WriteSolidPng(file, 320, 180, (byte)(40 + index * 6), 90, (byte)(200 - index * 5));
                File.SetCreationTimeUtc(file, DateTime.UtcNow.AddDays(-30 - index));
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-30 - index));
            }
            await catalog.AddFolderAsync(bulk);
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<int>(window, "_captureTotal") == 39), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            Check(Cards().Length == 24 && HomeRailField<TextBlock>(window, "_captureMore").Visibility == Visibility.Visible,
                $"Con 39 capturas se muestran las 24 primeras y se avisa de que hay más ({Cards().Length})");
            SaveTileShot(window, "captures-9-more");
            Cards()[^1].Focus();
            await WaitUntilAsync(() => Task.FromResult(Cards().Length == 39), TimeSpan.FromSeconds(20));
            Check(Cards().Length == 39 && HomeRailField<TextBlock>(window, "_captureMore").Visibility == Visibility.Collapsed,
                $"Al acercar el foco al final se cargan las siguientes capturas ({Cards().Length})");
            // every screenshot gets its preview, also the ones that came with later pages (the two clips have no frame to show)
            for (var wait = 0; wait < 150 && Cards().Count(HasPicture) < 37; wait++) await Task.Delay(200);
            Check(Cards().Count(HasPicture) == 37 && Cards().Where(card => !HasPicture(card)).All(card => card.Tag is "console-capture-clip"),
                $"Las capturas de las páginas siguientes también muestran su vista previa ({Cards().Count(HasPicture)} de 37)");

            // leaving the screen lets go of the list and the previews; coming back reads them again
            go.Invoke(window, ["Biblioteca"]);
            await Task.Delay(900);
            Check(HomeRailField<System.Collections.IList>(window, "_captureEntries").Count == 0 && HomeRailField<System.Collections.IDictionary>(window, "_captureThumbnails").Count == 0
                    && background.Source is null,
                "Al salir de Capturas se sueltan la lista, las vistas previas y el fondo");
            go.Invoke(window, ["Capturas"]);
            await WaitUntilAsync(() => Task.FromResult(Cards().Length == 24 && Cards().Count(HasPicture) == 22), TimeSpan.FromSeconds(30));
            Check(Cards().Length == 24 && Summary().Text.Contains("39"), $"Al volver a Capturas se leen de nuevo las 24 primeras ({Cards().Length}, {Summary().Text})");
        }
        finally { window.Close(); }
    }
}
