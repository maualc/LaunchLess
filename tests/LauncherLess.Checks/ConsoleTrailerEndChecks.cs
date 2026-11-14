using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Web.WebView2.Wpf;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;

internal static partial class Program
{
    // "--console-trailer-end-live [appId]": Console's Home with a real public Steam trailer, through the same services as the app
    // (ControllerWindow, SteamTrailerPlaybackService, VideoPlaybackService). It logs what is on screen during the whole trailer and
    // requires that, once the trailer is over, no video surface is left in Console and the sound button is gone.
    private static int RunConsoleTrailerEndLiveChecks(string appId)
    {
        Application? app = null;
        try
        {
            LocalizationService.SetLanguage("es-ES");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunConsoleTrailerEndLiveAsync(appId);
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} console trailer end checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app?.Shutdown(); }
    }

    private static async Task RunConsoleTrailerEndLiveAsync(string appId)
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SaveGameAsync(new("Trailer end fixture", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        var game = (await library.Store.GetGamesAsync("Trailer end fixture", "all", LibraryStore.AllCollectionsId)).Single();
        await library.SqlAsync($"INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES(50,{game.Id},'Steam','{appId}','steam://rungameid/{appId}',0);");
        await library.Store.SetMediaSourceAsync(game.Id, "Steam", appId);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steamApi = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steamApi), new SteamCredentialStore(library.Store), library.DatabasePath);
        await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Trailers,
            new MediaContentPolicy(MediaNetworkMode.OnSelection, AllowStreaming: true, AllowPersistentDownloads: false));
        using var playback = new VideoPlaybackService();
        using var trailerService = new SteamTrailerPlaybackService(library.Store, vm.MediaPolicy, vm.MediaJobs, playback);
        var console = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, steamTrailerPlayback: trailerService)
        {
            Width = 1280, Height = 720, ShowInTaskbar = false
        };
        try
        {
            console.Show();
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            await WaitForUiAsync(() => console.IsLoaded, TimeSpan.FromSeconds(10));
            // Console starts on its loading screen and then on "Who's playing?". This check is about the Home background, so it
            // lets the entry's own 9.6 s budget run out and then clears both screens with the window's own methods.
            await Task.Delay(TimeSpan.FromSeconds(11));
            typeof(ControllerWindow).GetMethod("RemoveLoadingScreen", flags)!.Invoke(console, null);
            typeof(ControllerWindow).GetMethod("Dismiss", flags)!.Invoke(console, null);
            typeof(ControllerWindow).GetField("_consoleProfileEntryRequired", flags)!.SetValue(console, false);
            ((FrameworkElement)typeof(ControllerWindow).GetField("_shell", flags)!.GetValue(console)!).Visibility = Visibility.Visible;
            await (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(console, ["Inicio", false])!;
            game = (await library.Store.GetGamesAsync("Trailer end fixture", "all", LibraryStore.AllCollectionsId)).Single();
            var steamCopy = game.Copies.Single(copy => copy.Store == "Steam");
            typeof(ControllerWindow).GetField("_focusedGame", flags)!.SetValue(console, game.Id);
            typeof(ControllerWindow).GetMethod("ScheduleSteamTrailerPreview", flags)!.Invoke(console, [game, steamCopy]);

            var clock = Stopwatch.StartNew();
            var everPlayed = false;
            var sawEnded = false;
            var last = "";
            var soundButton = typeof(ControllerWindow).GetField("_homeTrailerPreviewVisible", flags)!;
            // A trailer that restarts because the same game was focused again is not the end: wait for the video's own Ended.
            while (clock.Elapsed < TimeSpan.FromSeconds(330))
            {
                await Task.Delay(250);
                var player = playback.ActiveWindow;
                var surfaces = VisualDescendants<WebView2CompositionControl>(console).Count();
                var line = $"ventana={(player is null ? "-" : player.PlaybackState.ToString())} superficies={surfaces} botónSonido={soundButton.GetValue(console)}";
                if (player is not null) everPlayed = true;
                if (player?.PlaybackState == VideoPlaybackState.Ended) sawEnded = true;
                var whole = (int)(clock.Elapsed.TotalSeconds / 15);
                if (line + whole != last)
                {
                    Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0} s  {line}  posición={player?.PositionSeconds:0.0}/{player?.DurationSeconds:0.0}");
                    last = line + whole;
                }
                if (sawEnded && player is null) break;
            }
            await Task.Delay(1500);
            Check(everPlayed, "El tráiler de Steam se reproduce como fondo de Inicio");
            Check(sawEnded, "El tráiler de Steam llega a su final en Console");
            Check(playback.ActiveWindow is null && !VisualDescendants<WebView2CompositionControl>(console).Any(),
                "Al terminar el tráiler no queda ninguna superficie de vídeo en Console");
            Check(!(bool)soundButton.GetValue(console)!, "Al terminar el tráiler desaparece el botón de sonido");
        }
        finally { console.Close(); vm.Dispose(); }
    }
}
