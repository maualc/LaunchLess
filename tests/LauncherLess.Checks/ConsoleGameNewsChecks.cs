using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;

internal static partial class Program
{
    private const BindingFlags GameNewsUiFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    private static int RunConsoleGameNewsChecks()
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
            var task = CheckConsoleGameNewsAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console game news checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    // The page of a Steam game lists its patch notes and news before the similar games; a game from another store has no such band.
    // Steam answers from a fixture, and the pictures of the articles from another.
    private static async Task CheckConsoleGameNewsAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Steam Game','Windows','','2026-01-01'),(2,'Local Game','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Steam','440',''),(2,2,'Equipo','local-game','');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Steam.440','Full'),('controller.override.Equipo.local-game','Full');
            """);

        var jpeg = SolidJpeg();
        var wallpaperPath = Path.Combine(library.Root, "game-wallpaper.png");
        WriteSolidPng(wallpaperPath, 640, 360, 24, 82, 168);
        var feed = SteamNewsFeed(3).Replace(
            """&lt;img src="https://clan.fastly.steamstatic.com/images/2.jpg"&gt; """, "", StringComparison.Ordinal);
        var feedRequests = new List<string>();
        using var newsHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var address = request.RequestUri!.AbsoluteUri;
            if (address.Contains("/feeds/news/app/", StringComparison.Ordinal))
            {
                lock (feedRequests) feedRequests.Add(address);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed, System.Text.Encoding.UTF8, "application/rss+xml") };
            }
            return address.EndsWith("/1.jpg", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var offlineHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(offlineHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, offersMediaHandler: new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", GameNewsUiFlags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 2), TimeSpan.FromSeconds(30));
            await Task.Delay(1000);
            typeof(ControllerWindow).GetField("_steamGameNews", GameNewsUiFlags)!.SetValue(window, new SteamGameNewsService(new NewsFeedService(newsHttp)));
            typeof(ControllerWindow).GetField("_newsImages", GameNewsUiFlags)!.SetValue(window, new NewsImageCache(Path.Combine(library.Root, "news-pictures"), newsHttp));
            var games = HomeRailField<List<Game>>(window, "_games");
            var open = typeof(ControllerWindow).GetMethod("OpenGameDetails", GameNewsUiFlags)!;
            string[] BandKeys() => HomeRailField<System.Collections.IList>(window, "_gameBands").Cast<object>()
                .Select(band => (string)band.GetType().GetProperty("Key")!.GetValue(band)!).ToArray();

            open.Invoke(window, [games.First(item => item.Id == 2)]);
            await Task.Delay(1200);
            window.UpdateLayout();
            Check(!BandKeys().Contains("news") && feedRequests.Count == 0,
                "La ficha de un juego que no es de Steam no tiene banda de parches y noticias ni pide ningún canal");

            open.Invoke(window, [games.First(item => item.Id == 1) with { MetadataBackgroundPath = wallpaperPath }]);
            await WaitUntilAsync(() => Task.FromResult(NewsCards().Count == 3), TimeSpan.FromSeconds(15));
            List<Button> NewsCards() => ControllerDescendants(window).OfType<Button>().Where(button => button.Content is Grid { Children.Count: 3 }
                && button.Width is 320 && (AutomationProperties.GetName(button) ?? "").StartsWith("Patch ", StringComparison.Ordinal)).ToList();
            var keys = BandKeys();
            Check(keys.Contains("news") && Array.IndexOf(keys, "news") == Array.IndexOf(keys, "progress") + 1 && Array.IndexOf(keys, "news") + 1 == Array.IndexOf(keys, "library"),
                "La ficha de un juego de Steam pone los parches y noticias antes de los juegos similares: " + string.Join(",", keys));
            Check(feedRequests.Count == 1 && feedRequests[0].Contains("/app/440/", StringComparison.Ordinal),
                "Se pide el canal de noticias del juego de Steam de la ficha");
            var cards = NewsCards();
            Check(cards.Count == 3 && cards.All(card => card.IsVisible), "La banda muestra una tarjeta por artículo");
            Image CardImage(int patch) => ((Grid)cards.Single(card => AutomationProperties.GetName(card)
                .StartsWith($"Patch {patch}.", StringComparison.Ordinal)).Content).Children.OfType<Image>().Single();
            var wallpaper = HomeRailField<Image>(window, "_background").Source;
            await WaitUntilAsync(() => Task.FromResult(CardImage(1).Source is { } image && !ReferenceEquals(image, wallpaper)), TimeSpan.FromSeconds(15));
            Check(wallpaper is not null && ReferenceEquals(CardImage(2).Source, wallpaper) && ReferenceEquals(CardImage(3).Source, wallpaper),
                "Las notas sin imagen o cuya descarga falla muestran el fondo del juego");
            Check(!ControllerDescendants(window).OfType<TextBlock>().Any(text => text.Text == LocalizationService.Translate("Tu actividad")),
                "La ficha ya no incluye la sección Tu actividad");

            cards[0].Focus();
            await Task.Delay(700);
            SaveTileShot(window, "9-game-page-news");

            cards[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(800);
            // the address waits in _browserPendingUri until the browser is ready, then a tab takes it: the page itself is what shows it
            Check(HomeRailField<string>(window, "_screen") == "Navegador", "Pulsar un artículo lleva al navegador de Console");
        }
        finally { window.Close(); }
    }
}
