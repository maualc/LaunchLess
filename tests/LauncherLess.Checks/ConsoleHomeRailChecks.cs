using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private const BindingFlags HomeRailFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T HomeRailField<T>(ControllerWindow window, string name) =>
        (T)typeof(ControllerWindow).GetField(name, HomeRailFlags)!.GetValue(window)!;

    // The Console Home rail: Down from any cover reaches the primary action, and the rail's tiles keep their sizes.
    private static async Task CheckConsoleHomeRailAsync(TemporaryLibrary library, MainViewModel vm)
    {
        var launcher = Path.Combine(library.Root, "rail-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (3,'Rail Three','Windows','','2026-01-01'),(4,'Rail Four','Windows','','2026-01-01'),(5,'Rail Five','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (3,3,'Equipo','rail-three','{launcherSql}'),(4,4,'Equipo','rail-four','{launcherSql}'),(5,5,'Equipo','rail-five','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Equipo.rail-three','Full'),('controller.override.Equipo.rail-four','Full'),('controller.override.Equipo.rail-five','Full');
            """);
        // game 1 keeps the screenshot stored by the previous Home checks; two more give the viewer something to move through
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        foreach (var (name, red, green, blue) in new[] { ("rail-shot-b.png", (byte)200, (byte)60, (byte)60), ("rail-shot-c.png", (byte)60, (byte)180, (byte)90) })
        {
            var shotPath = Path.Combine(library.Root, name);
            WriteSolidPng(shotPath, 320, 180, red, green, blue);
            var context = await library.Store.CaptureMediaQueryAsync(1, 1, "Steam");
            var asset = await storage.ImportLocalAsync(shotPath, GameMediaKind.PromotionalScreenshot, MediaStorageKind.ExternalReference);
            await library.Store.SaveMediaAsync(context, asset,
                new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Steam", "1808500", "fixture-" + name, null, red), false);
        }
        using var http = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var gallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs,
            new SteamStoreScreenshotProvider(http), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store), http));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, mediaGalleryService: gallery)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            // Console asks for the profile before showing Home
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>()
                .First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeRailFlags)!
                .Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 5), TimeSpan.FromSeconds(30));
            await Task.Delay(1200);
            // the tiles are sized from the window width, which settles after the first frame
            typeof(ControllerWindow).GetMethod("Render", HomeRailFlags, null, Type.EmptyTypes, null)!.Invoke(window, null);
            await Task.Delay(150);
            window.UpdateLayout();
            var covers = HomeRailField<List<Button>>(window, "_covers").ToArray();
            var input = typeof(ControllerWindow).GetMethod("Input", HomeRailFlags)!;

            // base 1920 wide: the tile edge is 10% larger than the previous 1.1 * clamp(width * .066)
            var expectedEdge = Math.Clamp(window.Width * .066, 84, 130) * 1.1 * 1.1;
            Check(Math.Abs(covers[0].Width - expectedEdge) < .01,
                $"Las baldosas de la barra de juegos son un 10% más grandes: {covers[0].Width} frente a {expectedEdge} con la ventana a {window.Width}");

            for (var index = 0; index < covers.Length; index++)
            {
                var gameId = (long)covers[index].Tag;
                covers[index].Focus();
                // before the short pause the previewed game is still the previous one
                await Task.Delay(30);
                input.Invoke(window, [ControllerAction.Down]);
                await Task.Delay(30);
                var primary = HomeRailField<Button?>(window, "_homePrimaryActionButton");
                var more = HomeRailField<Button?>(window, "_homeMoreButton");
                var favorite = HomeRailField<Button?>(window, "_homeFavoriteButton");
                var expected = new[] { primary, more, favorite }.FirstOrDefault(button => button is { IsEnabled: true, IsVisible: true });
                Check(expected is not null, $"Las acciones de Inicio existen tras bajar desde la portada {index + 1}");
                Check(HomeRailField<Game>(window, "_previewGame").Id == gameId,
                    $"Bajar desde la portada {index + 1} muestra las acciones del juego enfocado");
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, expected),
                    $"Bajar desde la portada {index + 1} enfoca la primera acción disponible");
                if (gameId >= 3)
                    Check(expected is { Tag: "console-play" },
                        $"Bajar desde la portada {index + 1} enfoca Jugar, no el corazón ni los tres puntos");
                if (index == 2)
                {
                    input.Invoke(window, [ControllerAction.Right]);
                    Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-game-actions" },
                        "Desde Jugar, la derecha alcanza los tres puntos");
                    input.Invoke(window, [ControllerAction.Right]);
                    Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-home-favorite" },
                        "Después de los tres puntos, la derecha alcanza el corazón");
                    input.Invoke(window, [ControllerAction.Left]);
                    input.Invoke(window, [ControllerAction.Left]);
                    Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-play" },
                        "La izquierda vuelve a Jugar");
                    input.Invoke(window, [ControllerAction.Up]);
                    Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, covers[index]),
                        "Subir desde Jugar vuelve a la portada del juego");
                }
            }

            // The game rail hides while the focus is in the screenshots row and returns when it leaves.
            var shotsCover = covers.First(cover => (long)cover.Tag == 1);
            shotsCover.Focus();
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<List<FrameworkElement>>(window, "_homeScreenshotCards").Count > 0),
                TimeSpan.FromSeconds(20));
            window.UpdateLayout();
            var strip = HomeRailField<ScrollViewer>(window, "_homeGamesScrollViewer");
            var lowerShift = HomeRailField<TranslateTransform>(window, "_homeLowerShift");
            var stripShift = HomeRailField<TranslateTransform>(window, "_homeStripShift");
            var card = HomeRailField<List<FrameworkElement>>(window, "_homeScreenshotCards")[0];
            Check(!HomeRailField<bool>(window, "_homeStripHidden") && strip.Opacity == 1 && lowerShift.Y == 0,
                "La barra de juegos está visible mientras el foco está en las portadas");
            var cardTop = card.TranslatePoint(new Point(), window).Y;

            Check(Math.Abs(card.ActualWidth - 350 * 1.1) < .01 && Math.Abs(card.ActualHeight - 197 * 1.1) < .01,
                $"Las capturas de Inicio son un 10% más grandes que las de 350 x 197: {card.ActualWidth} x {card.ActualHeight}");
            var bodyScroll = HomeRailField<ScrollViewer>(window, "_bodyScroll");
            var fadeBrush = bodyScroll.OpacityMask as LinearGradientBrush;
            var fadeStops = fadeBrush?.GradientStops;
            // absolute coordinates: the dissolve stays at the foot of the page even while the page glides up
            Check(fadeBrush is { MappingMode: BrushMappingMode.Absolute } && fadeStops is { Count: > 2 }
                && fadeStops[0].Color.A == 255 && fadeStops[^1].Color.A == 0
                && Math.Abs(fadeBrush.EndPoint.Y - bodyScroll.ActualHeight) < 1.5
                && Math.Abs(fadeBrush.EndPoint.Y - fadeBrush.StartPoint.Y - Math.Clamp(window.Height * .065, 44, 96)) < 1.5
                && Math.Abs(HomeRailField<StackPanel>(window, "_body").Margin.Bottom - (fadeBrush.EndPoint.Y - fadeBrush.StartPoint.Y)) < .01,
                "El pie de Inicio se difumina contra el borde inferior de la página, con la barra de juegos a la vista o no, y deja margen para llegar hasta él");

            var focusedOk = card.Focus();
            // The page only travels one way while the rail goes. A delayed animation used to paint the end of the glide first
            // and snap back to the start, which looked like a flicker.
            var hiding = await SampleHomeStripAsync(strip, lowerShift, stripShift, 450);
            Check(HomeRailField<bool>(window, "_homeStripHidden") && hiding.Any(sample => sample.Opacity is > .02 and < .98),
                "Bajar a las capturas inicia el fundido de la barra de juegos");
            Check(hiding.Count > 12 && hiding[0].Shift > -strip.ActualHeight * .25
                && Enumerable.Range(1, hiding.Count - 1).All(index => hiding[index].Shift <= hiding[index - 1].Shift + .5),
                "Al ocultarse la barra, el resto de Inicio parte de su sitio y solo se mueve hacia arriba, sin saltos");
            await Task.Delay(150);
            window.UpdateLayout();
            Check(strip.Opacity == 0 && !strip.IsHitTestVisible && Math.Abs(lowerShift.Y + strip.ActualHeight) < .5,
                "La barra de juegos queda oculta y el resto de Inicio sube a su lugar");
            Check(Math.Abs(card.TranslatePoint(new Point(), window).Y - (cardTop - strip.ActualHeight)) < .5,
                "La fila de capturas sube la altura de la barra de juegos");
            var root = HomeRailField<FrameworkElement>(window, "_root");
            var cardBounds = card.TransformToAncestor(root).TransformBounds(new Rect(card.RenderSize));
            cardBounds.Inflate(3, 3);
            var frame = HomeRailField<Rect>(window, "_focusRect");
            Check(Math.Abs(frame.Left - cardBounds.Left) < .75 && Math.Abs(frame.Top - cardBounds.Top) < .75
                && Math.Abs(frame.Width - cardBounds.Width) < .75 && Math.Abs(frame.Height - cardBounds.Height) < .75,
                $"El marco de foco acompaña a la captura tras subir: esperado {cardBounds}, actual {frame}");

            input.Invoke(window, [ControllerAction.Up]);
            var showing = await SampleHomeStripAsync(strip, lowerShift, stripShift, 450);
            Check(!HomeRailField<bool>(window, "_homeStripHidden") && strip.IsHitTestVisible
                && showing.Any(sample => sample.Opacity is > .02 and < .98 && sample.RailShift < -.5),
                "Subir desde las capturas inicia la aparición de la barra de juegos desde arriba");
            Check(showing.Count > 12 && showing[0].Shift < -strip.ActualHeight * .75
                && Enumerable.Range(1, showing.Count - 1).All(index => showing[index].Shift >= showing[index - 1].Shift - .5),
                "Al reaparecer la barra, el resto de Inicio solo baja hacia su sitio, sin saltos");
            await Task.Delay(150);
            window.UpdateLayout();
            Check(strip.Opacity == 1 && Math.Abs(lowerShift.Y) < .01 && Math.Abs(stripShift.Y) < .01
                && Math.Abs(card.TranslatePoint(new Point(), window).Y - cardTop) < .5,
                "La barra de juegos reaparece y el resto de Inicio recupera su posición");

            // Accept on a screenshot shows it large in the middle of the window, without covering the whole screen.
            var cardsInRow = HomeRailField<List<FrameworkElement>>(window, "_homeScreenshotCards");
            Check(cardsInRow.Count >= 3 && cardsInRow.All(item => item.Tag is not null), "Las capturas de Inicio llevan su archivo para el visor");
            cardsInRow[0].Focus();
            await Task.Delay(500);
            input.Invoke(window, [ControllerAction.Confirm]);
            await Task.Delay(60);
            var overlay = HomeRailField<Grid?>(window, "_viewerOverlay");
            var viewerScale = HomeRailField<ScaleTransform>(window, "_viewerScale");
            Check(overlay is not null && Equals(HomeRailField<FrameworkElement?>(window, "_modal")?.Tag, "console-screenshot-viewer"),
                "Aceptar en una captura abre el visor");
            Check(cardsInRow[0].Opacity == 0 && viewerScale.HasAnimatedProperties && viewerScale.ScaleX < 1,
                "La imagen crece desde su miniatura, que queda oculta mientras tanto");
            await Task.Delay(500);
            window.UpdateLayout();
            var viewerFrame = HomeRailField<Border>(window, "_viewerFrame");
            var viewerBounds = viewerFrame.TransformToAncestor(root).TransformBounds(new Rect(viewerFrame.RenderSize));
            Check(Math.Abs(viewerScale.ScaleX - 1) < .001 && Math.Abs(viewerBounds.Left + viewerBounds.Width / 2 - root.ActualWidth / 2) < 1
                && Math.Abs(viewerBounds.Top + viewerBounds.Height / 2 - root.ActualHeight / 2) < 1
                && viewerBounds.Width < root.ActualWidth * .8 && viewerBounds.Height < root.ActualHeight * .8
                && viewerBounds.Width > root.ActualWidth * .5,
                $"El visor muestra la imagen grande en el centro sin ocupar toda la pantalla: {viewerBounds} en {root.ActualWidth} x {root.ActualHeight}");
            Check(HomeRailField<TextBlock>(window, "_viewerCounter").Text == $"1 / {cardsInRow.Count}", "El visor indica la posición de la captura");

            input.Invoke(window, [ControllerAction.Right]);
            await Task.Delay(40);
            Check(HomeRailField<int>(window, "_viewerIndex") == 1 && cardsInRow[0].Opacity == 1 && cardsInRow[1].Opacity == 0
                && HomeRailField<TextBlock>(window, "_viewerCounter").Text == $"2 / {cardsInRow.Count}",
                "La derecha pasa a la captura siguiente y cambia la miniatura oculta");
            await Task.Delay(400);
            Check(HomeRailField<Grid>(window, "_viewerImages").Children.Count == 1, "La captura anterior desaparece al terminar el cambio");

            input.Invoke(window, [ControllerAction.Back]);
            await Task.Delay(60);
            Check(HomeRailField<bool>(window, "_viewerClosing") && viewerScale.HasAnimatedProperties,
                "Volver inicia la animación que devuelve la imagen a su miniatura");
            await Task.Delay(500);
            Check(HomeRailField<object?>(window, "_viewerOverlay") is null && HomeRailField<object?>(window, "_modal") is null
                && HomeRailField<Panel>(window, "_root").Children.OfType<Grid>().All(item => !Equals(item.Tag, "console-screenshot-viewer")),
                "El visor desaparece al terminar la animación");
            Check(cardsInRow[1].Opacity == 1 && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, cardsInRow[1]),
                "Al cerrar, el foco vuelve a la miniatura de la captura que se estaba viendo");
            Check(HomeRailField<FrameworkElement>(window, "_shell").IsEnabled, "Al cerrar, Inicio vuelve a estar activo");

            // The dissolve belongs to Home only: other pages keep their edge.
            typeof(ControllerWindow).GetMethod("Go", HomeRailFlags, null, [typeof(string)], null)!.Invoke(window, ["Biblioteca"]);
            await Task.Delay(700);
            Check(bodyScroll.OpacityMask is null && HomeRailField<StackPanel>(window, "_body").Margin.Bottom == 0,
                "Fuera de Inicio la página no se difumina por abajo ni reserva su margen");
        }
        finally { window.Close(); }
    }

    // Reads the page offset, the rail opacity and the rail offset every few milliseconds, from the first frame the animations paint
    // (until then those properties still hold their final values).
    private static async Task<List<(double Shift, double Opacity, double RailShift)>> SampleHomeStripAsync(
        ScrollViewer strip, TranslateTransform pageShift, TranslateTransform railShift, int milliseconds)
    {
        var settledOpacity = strip.Opacity;
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (Math.Abs(strip.Opacity - settledOpacity) <= .01 && wait.ElapsedMilliseconds < 500) await Task.Delay(1);
        var samples = new List<(double, double, double)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            samples.Add((pageShift.Y, strip.Opacity, railShift.Y));
            await Task.Delay(4);
        }
        return samples;
    }

    private static void WriteSolidPng(string path, int width, int height, byte red, byte green, byte blue)
    {
        var pixels = new byte[width * height * 4];
        for (var at = 0; at < pixels.Length; at += 4) { pixels[at] = blue; pixels[at + 1] = green; pixels[at + 2] = red; pixels[at + 3] = 255; }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        using var output = File.Create(path);
        encoder.Save(output);
    }
}
