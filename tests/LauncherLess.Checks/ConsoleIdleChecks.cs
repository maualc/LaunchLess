using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.Globalization;
using System.IO;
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
                }
            };
            var slides = ConsoleIdleSlides.Build(games, new Random(1));
            Check(slides.Count == 3 && slides.Select(slide => slide.Title).Order().SequenceEqual(["Both kinds", "Promotional only", "With background"]),
                "La pantalla de reposo solo recorre juegos visibles con una imagen en este equipo");
            Check(slides.Single(slide => slide.Title == "Both kinds").Picture == games[6].PromotionalBackgroundPath,
                "Prefiere la captura 16:9 guardada al arte panorámico de la tienda");
            var shown = slides.Single(slide => slide.Title == "With background");
            Check(shown.Picture == games[0].MetadataBackgroundPath && shown.Logo == games[0].MetadataLogoPath
                && shown.Playtime == games[0].PlaytimeLabel
                && shown.LastPlayed == games[0].LastPlayedAtUtc!.Value.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture),
                "Cada diapositiva lleva su fondo, su logo, el tiempo jugado y la última partida");
            var promo = slides.Single(slide => slide.Title == "Promotional only");
            Check(promo.Picture == games[1].PromotionalBackgroundPath && promo.Logo is null && promo.LastPlayed is null
                && promo.Playtime == LocalizationService.TranslateKey("IdleScreenNotPlayed") && !promo.Installed,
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
            ConsoleIdleSlide Slide(string picture, string title) => new(picture, null, title, false, "0 h", null);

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
            screen.Stop();
            Check(host.Children.Count == 0, "Al terminar se retira del lugar donde estaba");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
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
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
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
