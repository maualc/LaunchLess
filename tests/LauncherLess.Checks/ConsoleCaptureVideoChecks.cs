using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    // The video player Console opens for a clip of the Captures screen: where it goes, what it says, its icons, and how the previous and
    // next buttons walk through the captures (a clip plays in place, a screenshot opens in the viewer). With LL_TILE_SHOTS set to a
    // folder the window is put on the screen and the player is saved as a picture.
    private static int RunConsoleCaptureVideoChecks()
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
            var task = CheckConsoleCaptureVideoAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console capture video player checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckConsoleCaptureVideoAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("media.personal.defaultsInitialized", "true");
        var root = Path.Combine(library.Root, "captures");
        Directory.CreateDirectory(root);
        var mp4 = Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", "h264-aac.mp4.b64")));
        // newest first: clip A, clip B, a screenshot, clip C
        var files = new (string Name, int HoursAgo, bool Clip)[]
        {
            ("Skyline Run 2026.11.16 - 20.55.02.mp4", 1, true), ("Skyline Run 2026.11.16 - 18.10.40.mp4", 2, true),
            ("Skyline Run 2026.11.16 - 16.00.00.png", 3, false), ("Skyline Run 2026.11.15 - 21.30.12.mp4", 4, true)
        };
        foreach (var (name, hoursAgo, clip) in files)
        {
            var path = Path.Combine(root, name);
            if (clip) await File.WriteAllBytesAsync(path, mp4);
            else WriteSceneImage(path, 1280, 720, Color.FromRgb(40, 90, 180), Color.FromRgb(20, 60, 50), Color.FromRgb(255, 210, 90), false);
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddHours(-hoursAgo));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-hoursAgo));
        }
        await using var catalog = new PersonalMediaCatalogService(library.Store);
        await catalog.InitializeAsync();
        await catalog.AddFolderAsync(root);

        using var steamHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        using var playback = new VideoPlaybackService();
        var shots = Environment.GetEnvironmentVariable("LL_TILE_SHOTS");
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, personalMediaCatalog: catalog, videoPlayback: playback)
            { ShowActivated = false, ShowInTaskbar = false, Left = shots is null ? -10000 : 40, Top = shots is null ? -10000 : 40 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", CaptureFlags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 0), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            window.Width = 1280; window.Height = 720;
            var input = typeof(ControllerWindow).GetMethod("Input", CaptureFlags)!;
            async Task Press(ControllerAction action, int wait = 400) { input.Invoke(window, [action]); await Task.Delay(wait); window.UpdateLayout(); }
            static bool IsCard(Button button) => button.Tag is "console-capture-clip" or "console-capture-missing" || button.Tag?.GetType().Name == "ConsoleViewerPicture";
            Button[] Cards() => ControllerDescendants(window).OfType<Button>().Where(IsCard).ToArray();
            static string Name(Button button) => AutomationProperties.GetName(button);
            FrameworkElement? Focused() => System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
            VideoPlayerWindow? Player() => playback.ActiveWindow is { IsVisible: true } active ? active : null;
            T Field<T>(object target, string name) => (T)target.GetType().GetField(name, CaptureFlags)!.GetValue(target)!;
            Button PlayerButton(VideoPlayerWindow player, string name) => ControllerDescendants(player).OfType<Button>().First(button => Name(button) == name);

            typeof(ControllerWindow).GetMethod("Go", CaptureFlags, null, [typeof(string)], null)!.Invoke(window, ["Capturas"]);
            await WaitUntilAsync(() => Task.FromResult(Cards().Length == 4), TimeSpan.FromSeconds(30));
            await Task.Delay(1500);
            HomeRailField<Dictionary<string, Button>>(window, "_navButtons")["Capturas"].Focus();
            await Press(ControllerAction.Down, 700);
            var cards = Cards();
            Check(ReferenceEquals(Focused(), cards[0]) && cards[0].Tag is "console-capture-clip", "La primera captura es el clip más reciente");

            // a clip opens in a player the size of the screenshot viewer, over the dimmed page
            await Press(ControllerAction.Confirm, 500);
            await WaitUntilAsync(() => Task.FromResult(Player() is not null), TimeSpan.FromSeconds(30));
            var player = Player()!;
            await WaitUntilAsync(() => Task.FromResult(player.HasDisplayedFirstFrame), TimeSpan.FromSeconds(40));
            // the clip lasts four seconds: stop it at once so the rest of the checks look at a still player
            player.HandleControllerAction(ControllerAction.Confirm);
            await Task.Delay(500);
            var share = .74;
            var boxWidth = Math.Min(window.ActualWidth * share, window.ActualHeight * share * 350d / 197);
            var root0 = HomeRailField<Grid>(window, "_root");
            var boxHeight = boxWidth / (350d / 197);
            Check(player.WindowState == WindowState.Normal && Math.Abs(player.Width - Math.Round(root0.ActualWidth * 0 + boxWidth)) < 2 && Math.Abs(player.Height - boxHeight) < 2
                    && player.Left >= window.Left && player.Top >= window.Top && player.Left + player.Width <= window.Left + window.ActualWidth + 1,
                $"El vídeo se abre con el tamaño y el lugar de una captura en el visor ({player.Width:0}x{player.Height:0} en {player.Left:0},{player.Top:0})");
            Check(root0.Children.OfType<Border>().Any(border => border.Tag as string == "console-video-backdrop"), "La página queda atenuada tras el vídeo");

            // the controls are icons: back arrow, previous, back 10 s, play or pause, forward 10 s, next, volume and full screen
            var names = new[] { "Close player", "Previous clip", "Skip back 10 seconds", "Skip forward 10 seconds", "Next clip" };
            Check(names.All(name => ControllerDescendants(player).OfType<Button>().Any(button => Name(button) == name))
                    && ControllerDescendants(player).OfType<Button>().Count(button => Name(button) is "Play" or "Pause") == 1
                    && ControllerDescendants(player).OfType<Button>().Any(button => Name(button) is "Mute" or "Unmute")
                    && ControllerDescendants(player).OfType<Button>().Any(button => Name(button) is "Full screen" or "Exit full screen"),
                "El reproductor ofrece volver, anterior, retroceder 10 s, reproducir, avanzar 10 s, siguiente, volumen y pantalla completa");
            Check(ControllerDescendants(player).OfType<Button>().Where(button => Name(button) != "Open in another player").All(button => button.Content is not string),
                "Los botones del reproductor son iconos, sin texto");
            var hintTags = ControllerDescendants(player).OfType<FrameworkElement>().Select(element => element.Tag as string).Where(tag => tag is not null).ToHashSet(StringComparer.Ordinal);
            Check(new[] { "cinema-hint:LB", "cinema-hint:◀", "cinema-hint:A", "cinema-hint:▶", "cinema-hint:RB", "cinema-hint:▲▼", "cinema-hint:back" }.All(hintTags.Contains)
                    && Field<TextBlock>(player, "_controllerHint").Visibility == Visibility.Collapsed,
                "Las indicaciones de mando del reproductor se muestran como insignias bajo cada botón y sin la línea de texto antigua");
            Check(!PlayerButton(player, "Previous clip").IsEnabled && PlayerButton(player, "Next clip").IsEnabled,
                "Anterior está desactivado en la primera captura y Siguiente no");

            // what it says: the name of the game or file, and where the clip is among the captures
            var title = Field<TextBlock>(player, "_captionTitle").Text;
            var subtitle = Field<TextBlock>(player, "_captionSubtitle").Text;
            Check(title == "Skyline Run" && subtitle.Contains("1/4") && subtitle.StartsWith("Video", StringComparison.Ordinal), $"Debajo del vídeo dice qué es y su lugar entre las capturas ({title} | {subtitle})");
            Check(Field<TextBlock>(player, "_remaining").Text.StartsWith('-') && player.DurationSeconds > 0, "Muestra el tiempo que queda con un guion delante");
            Check(player.PlaybackState == VideoPlaybackState.Paused && PlayerButton(player, "Play").IsEnabled, "Aceptar pausa el vídeo y el icono pasa a reproducir");
            if (shots is not null) SavePlayerShot(player, Path.Combine(shots, "video-1-paused.png"));
            player.HandleControllerAction(ControllerAction.Confirm);
            await WaitUntilAsync(() => Task.FromResult(player.PlaybackState == VideoPlaybackState.Playing), TimeSpan.FromSeconds(10));
            Check(PlayerButton(player, "Pause").IsEnabled, "Aceptar de nuevo reproduce y el icono pasa a pausa");
            player.HandleControllerAction(ControllerAction.Confirm);

            // next: another clip plays in the same window
            var firstId = player.CurrentAsset!.Id;
            PlayerButton(player, "Next clip").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(player.CurrentAsset!.Id != firstId && player.HasDisplayedFirstFrame), TimeSpan.FromSeconds(30));
            Check(ReferenceEquals(Player(), player) && Field<TextBlock>(player, "_captionSubtitle").Text.Contains("2/4") && PlayerButton(player, "Previous clip").IsEnabled,
                "Siguiente pasa al clip contiguo en la misma ventana");
            player.HandleControllerAction(ControllerAction.Confirm);

            // next again: the neighbour is a screenshot, so the player closes and the screenshot opens in the viewer
            player.HandleControllerAction(ControllerAction.Next);
            await WaitUntilAsync(() => Task.FromResult(Player() is null && HomeRailField<object?>(window, "_viewerOverlay") is not null), TimeSpan.FromSeconds(15));
            Check(Player() is null && HomeRailField<object?>(window, "_viewerOverlay") is not null, "Siguiente hacia una imagen cierra el reproductor y la abre en el visor");
            Check(!root0.Children.OfType<Border>().Any(border => border.Tag as string == "console-video-backdrop"), "Al cerrar el reproductor se quita la atenuación");
            await Press(ControllerAction.Back, 700);
            for (var wait = 0; wait < 50 && HomeRailField<object?>(window, "_viewerOverlay") is not null; wait++) await Task.Delay(100);
            Check(HomeRailField<object?>(window, "_viewerOverlay") is null, "Volver cierra el visor");

            // previous from the last clip goes to the screenshot too, and Back closes the player and returns to the card
            cards = Cards();
            cards[3].Focus();
            await Press(ControllerAction.Confirm, 500);
            await WaitUntilAsync(() => Task.FromResult(Player() is not null), TimeSpan.FromSeconds(30));
            var last = Player()!;
            Check(!PlayerButton(last, "Next clip").IsEnabled && PlayerButton(last, "Previous clip").IsEnabled, "En la última captura Siguiente está desactivado");
            Check(last.HandleControllerAction(ControllerAction.Back), "Volver cierra el reproductor");
            await WaitUntilAsync(() => Task.FromResult(Player() is null), TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            Check(Player() is null && ReferenceEquals(Focused(), cards[3]) && !root0.Children.OfType<Border>().Any(border => border.Tag as string == "console-video-backdrop"),
                "Al volver el foco queda en la captura y la página recupera su brillo");
        }
        finally { window.Close(); }
    }

    // The player is a window of its own with a web view inside, so it is taken from the screen.
    private static void SavePlayerShot(Window player, string path)
    {
        var scale = PresentationSource.FromVisual(player)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        var left = (int)Math.Round(player.Left * scale); var top = (int)Math.Round(player.Top * scale);
        var width = (int)Math.Round(player.ActualWidth * scale); var height = (int)Math.Round(player.ActualHeight * scale);
        using var bitmap = new System.Drawing.Bitmap(width, height);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap)) graphics.CopyFromScreen(left, top, 0, 0, new System.Drawing.Size(width, height));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
