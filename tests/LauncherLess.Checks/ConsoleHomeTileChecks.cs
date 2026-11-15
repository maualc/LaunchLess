using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private const BindingFlags HomeTileFlags = BindingFlags.Instance | BindingFlags.NonPublic;

    // The panels at the left of Console Home's rail (Activity, Surprise me, News): what they compute, how they sit in the rail,
    // how they open and close, and the setting that removes them. With LL_TILE_SHOTS set to a folder, each stage is saved as a picture.
    private static int RunConsoleHomeTileChecks()
    {
        Application? app = null;
        try
        {
            RunHomeTileLogicChecks();
            RunHomeTileNewsImageParsingChecks();
            RunHomeTileNewsImageCacheChecksAsync().GetAwaiter().GetResult();

            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckConsoleHomeTilesAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console Home panel checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static Game TileGame(long id, string title, long seconds, DateTimeOffset? lastPlayed, bool installed = false, bool hidden = false,
        string? executable = null) =>
        new(id, title, "Windows", executable ?? "", "", "", null, "", false, hidden, seconds, lastPlayed, "");

    private static void RunHomeTileLogicChecks()
    {
        var now = new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
        var installedFile = Path.Combine(Path.GetTempPath(), "LauncherLessTile-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(installedFile, [0]);
        try
        {
            var games = new[]
            {
                TileGame(1, "Top", 100 * 3600, now.AddDays(-2), executable: installedFile),
                TileGame(2, "Old favourite", 5 * 3600, now.AddDays(-100)),
                TileGame(3, "Waiting installed", 0, null, executable: installedFile),
                TileGame(4, "Waiting", 0, null),
                TileGame(5, "Short", 1800, now.AddDays(-40)),
                TileGame(6, "Hidden", 50 * 3600, now.AddDays(-1), hidden: true),
                TileGame(7, "Yesterday", 3600, now.AddDays(-1)),
                TileGame(1, "Duplicate of Top", 1, now)
            };
            var summary = HomeActivitySummary.Build(games, now, 90);
            Check(summary.GamesTotal == 6 && summary.GamesPlayed == 4, "Actividad cuenta los juegos visibles una sola vez");
            Check(summary.GamesThisWeek == 2 && summary.GamesThisMonth == 2, "Actividad cuenta los juegos jugados esta semana y este mes");
            Check(summary.MostPlayed.Select(game => game.Id).SequenceEqual([1L, 2L, 7L, 5L]), "Más jugados se ordenan por tiempo e ignoran los ocultos");
            Check(summary.PlayedLast.Select(game => game.Id).SequenceEqual([7L, 1L, 5L, 2L]), "Jugados recientemente se ordenan por última partida");
            Check(summary.PickUpAgain.Select(game => game.Id).SequenceEqual([2L]), "Retomar ofrece juegos de más de una hora sin jugar desde el umbral elegido");
            Check(HomeActivitySummary.Build(games, now, 30).PickUpAgain.Select(game => game.Id).SequenceEqual([2L]),
                "Un umbral menor no añade juegos de menos de una hora");
            Check(summary.StillWaiting.Select(game => game.Id).SequenceEqual([3L, 4L]), "Siguen esperando: sin jugar, los instalados primero");
            Check(summary.InstalledCount == 2 && summary.NeverPlayedCount == 2, "Actividad cuenta instalados y juegos sin jugar");
            Check(summary.TopGame?.Id == 1 && summary.ShareOfPlaytime(summary.TopGame!) is > 85 and <= 100, "El juego más jugado tiene su parte del tiempo total");
            Check(HomeActivitySummary.Build([], now, 90) is { GamesTotal: 0, TopGame: null }, "Actividad sin juegos no falla");

            var local = new Dictionary<long, LocalGameActivity> { [4] = new(4, 1, 600, now) };
            Check(SurprisePoolSelector.Candidates(games, SurprisePool.Installed).Select(game => game.Id).SequenceEqual([1L, 3L]),
                "Sorpréndeme: el grupo de instalados solo incluye juegos instalados");
            Check(SurprisePoolSelector.Candidates(games, SurprisePool.NotPlayed).Select(game => game.Id).SequenceEqual([3L, 4L]),
                "Sorpréndeme: el grupo sin jugar incluye los juegos sin tiempo ni última partida");
            Check(SurprisePoolSelector.Candidates(games, SurprisePool.NotPlayed, local).Select(game => game.Id).SequenceEqual([3L]),
                "Sorpréndeme: una sesión de Console saca al juego de los no jugados");
            Check(SurprisePoolSelector.Candidates(games, SurprisePool.All).Count == 6, "Sorpréndeme: todos los juegos visibles");
            Check(SurprisePoolSelector.DefaultPool(games) == SurprisePool.Installed && SurprisePoolSelector.DefaultPool([games[3]]) == SurprisePool.All,
                "Sorpréndeme empieza en los instalados, o en todos si no hay ninguno");
            Check(Enum.GetValues<SurprisePool>().All(pool => SurprisePoolSelector.Parse(SurprisePoolSelector.Serialize(pool)) == pool)
                && SurprisePoolSelector.Parse("???") == SurprisePool.Installed, "El grupo de Sorpréndeme se guarda y se lee sin perderse");
            var ideas = SurprisePoolSelector.Pick(SurprisePoolSelector.Candidates(games, SurprisePool.All), 4, new Random(7));
            Check(ideas.Count == 4 && ideas.Select(game => game.Id).Distinct().Count() == 4 && SurprisePoolSelector.Pick([], 4).Count == 0,
                "Las ideas de Sorpréndeme son distintas y acotadas");
        }
        finally { File.Delete(installedFile); }

        var feed = (string title, string source, int hoursAgo) => new NewsArticle(source, title, "", "https://" + source + ".example/" + title, now.AddHours(-hoursAgo));
        var articles = new[]
        {
            feed("a1", "one", 1), feed("a2", "one", 2), feed("a3", "one", 3), feed("b1", "two", 30), feed("b2", "two", 200), feed("c1", "three", 400)
        };
        var picked = NewsDigest.Pick(articles, 4);
        Check(picked.Count == 4 && picked.Count(article => article.FeedTitle == "one") == 2 && picked[0].Title == "a1",
            "Noticias: con varias fuentes, ninguna ocupa más de la mitad del panel");
        Check(NewsDigest.Pick(articles.Where(article => article.FeedTitle == "one").ToArray(), 4).Count == 3,
            "Noticias: con una sola fuente se muestran sus artículos");
        Check(NewsDigest.CountSince(articles, now, TimeSpan.FromHours(24)) == 3 && NewsDigest.CountSince(articles, now, TimeSpan.FromDays(7)) == 4,
            "Noticias cuenta lo nuevo de hoy y de la semana");
        Check(NewsDigest.Newest(articles) == now.AddHours(-1) && NewsDigest.Sources(articles, 2).SequenceEqual(["one", "two"]),
            "Noticias conoce lo último y ordena las fuentes por artículos");
        Check(articles[0].AgeLabel(now).Length > 0 && articles[3].AgeLabel(now) != articles[4].AgeLabel(now),
            "Un artículo dice cuánto hace que salió");
    }

    private static void RunHomeTileNewsImageParsingChecks()
    {
        var feedUri = new Uri("https://news.example/rss");
        var rss = """
            <rss version="2.0" xmlns:media="http://search.yahoo.com/mrss/"><channel><title>Pictures</title>
              <item><title>Thumbnail</title><link>https://news.example/1</link><media:thumbnail url="https://cdn.example/one.jpg"/></item>
              <item><title>Enclosure</title><link>https://news.example/2</link><enclosure url="/pictures/two.png" type="image/png" length="1"/></item>
              <item><title>Audio enclosure</title><link>https://news.example/3</link><enclosure url="https://cdn.example/three.mp3" type="audio/mpeg" length="1"/></item>
              <item><title>Inline</title><link>https://news.example/4</link><description><![CDATA[<p>Text</p><img src="/inline/four.jpg" width="5"/>]]></description></item>
              <item><title>Bad scheme</title><link>https://news.example/5</link><media:content url="javascript:alert(1)" medium="image"/></item>
              <item><title>Credentials</title><link>https://news.example/6</link><media:thumbnail url="https://user:pass@cdn.example/six.jpg"/></item>
              <item><title>Without</title><link>https://news.example/7</link><description>Plain</description></item>
            </channel></rss>
            """;
        var articles = NewsFeedService.ParseFeed(rss, "fallback", feedUri).ToDictionary(article => article.Title, article => article.ImageUrl);
        Check(articles["Thumbnail"] == "https://cdn.example/one.jpg", "Una miniatura multimedia se usa como imagen del artículo");
        Check(articles["Enclosure"] == "https://news.example/pictures/two.png", "Un adjunto de imagen relativo se resuelve con la dirección de la fuente");
        Check(articles["Audio enclosure"] is null, "Un adjunto que no es imagen no se usa como imagen");
        Check(articles["Inline"] == "https://news.example/inline/four.jpg", "La primera imagen del texto se usa cuando no hay otra");
        Check(articles["Bad scheme"] is null && articles["Credentials"] is null, "Las imágenes con otro esquema o con credenciales se descartan");
        Check(articles["Without"] is null, "Un artículo sin imagen no tiene dirección de imagen");
    }

    private static async Task RunHomeTileNewsImageCacheChecksAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "LauncherLessNews-" + Guid.NewGuid().ToString("N"));
        var picture = Path.Combine(Path.GetTempPath(), "LauncherLessNewsPicture-" + Guid.NewGuid().ToString("N") + ".png");
        WriteSolidPng(picture, 64, 64, 10, 120, 200);
        var png = await File.ReadAllBytesAsync(picture);
        try
        {
            var requests = new List<string>();
            using var http = new HttpClient(new FakeHandler((request, _) =>
            {
                requests.Add(request.RequestUri!.AbsoluteUri);
                var path = request.RequestUri.AbsolutePath;
                if (path == "/ok.png") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) };
                if (path == "/text.png") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("not a picture"u8.ToArray()) };
                if (path == "/huge.png") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[NewsImageCache.MaximumImageBytes + 1]) };
                if (path == "/moved.png")
                    return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://user:pass@cdn.example/ok.png") } };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            using var cache = new NewsImageCache(folder, http);
            Check(cache.TryGetCached("https://cdn.example/ok.png") is null, "La caché de noticias empieza vacía");
            var stored = await cache.GetOrDownloadAsync("https://cdn.example/ok.png", CancellationToken.None);
            Check(stored is not null && File.Exists(stored) && Path.GetFullPath(stored).StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase),
                "Una imagen válida se guarda en la carpeta de la caché");
            Check(await cache.GetOrDownloadAsync("https://cdn.example/ok.png", CancellationToken.None) == stored && requests.Count == 1,
                "Una imagen ya guardada no se vuelve a pedir");
            Check(cache.TryGetCached("https://cdn.example/ok.png") == stored, "La imagen guardada se encuentra por su dirección");
            Check(await cache.GetOrDownloadAsync("https://cdn.example/text.png", CancellationToken.None) is null
                && cache.TryGetCached("https://cdn.example/text.png") is null, "Un archivo que no es una imagen no se guarda");
            Check(await cache.GetOrDownloadAsync("https://cdn.example/huge.png", CancellationToken.None) is null, "Una imagen que supera el límite no se guarda");
            Check(await cache.GetOrDownloadAsync("https://cdn.example/moved.png", CancellationToken.None) is null, "Una redirección a una dirección con credenciales se rechaza");
            Check(await cache.GetOrDownloadAsync("file:///C:/Windows/notepad.exe", CancellationToken.None) is null
                && await cache.GetOrDownloadAsync("https://cdn.example/missing.png", CancellationToken.None) is null
                && requests.All(address => address.StartsWith("https://", StringComparison.Ordinal)),
                "Solo se piden direcciones HTTP(S) y un error no deja archivos");
            Check(!Directory.EnumerateFiles(folder, "*.part").Any(), "No quedan descargas a medias");
        }
        finally
        {
            File.Delete(picture);
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static string? TileShotFolder() => Environment.GetEnvironmentVariable("LL_TILE_SHOTS") is { Length: > 0 } folder ? folder : null;

    private static void SaveTileShot(ControllerWindow window, string name)
    {
        if (TileShotFolder() is not { } folder) return;
        Directory.CreateDirectory(folder);
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(output);
    }

    private static async Task CheckConsoleHomeTilesAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var launcher = Path.Combine(library.Root, "tile-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Tile One','Windows','','2026-01-01'),(2,'Tile Two','Windows','','2026-01-01'),(3,'Tile Three','Windows','','2026-01-01'),
              (4,'Tile Four','Windows','','2026-01-01'),(5,'Tile Five','Windows','','2026-01-01'),(6,'Tile Six','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Equipo','tile-one','{launcherSql}'),(2,2,'Equipo','tile-two','{launcherSql}'),(3,3,'Equipo','tile-three','{launcherSql}'),
              (4,4,'Equipo','tile-four','{launcherSql}'),(5,5,'Equipo','tile-five','{launcherSql}'),(6,6,'Equipo','tile-six','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Equipo.tile-one','Full'),('controller.override.Equipo.tile-two','Full'),('controller.override.Equipo.tile-three','Full'),
              ('controller.override.Equipo.tile-four','Full'),('controller.override.Equipo.tile-five','Full'),('controller.override.Equipo.tile-six','Full');
            """);
        // some play time and a cover each, so the panels have something to show
        var days = new[] { (1, 432000, -1), (2, 144000, -3), (3, 21600, -120), (4, 1800, -10) };
        var colors = new[] { (200, 70, 70), (70, 120, 200), (80, 170, 100), (200, 160, 60), (150, 90, 180), (60, 170, 170) };
        for (var index = 0; index < 6; index++)
        {
            var cover = Path.Combine(library.Root, $"tile-cover-{index + 1}.png");
            WriteSolidPng(cover, 300, 450, (byte)colors[index].Item1, (byte)colors[index].Item2, (byte)colors[index].Item3);
            await library.SqlAsync($"UPDATE Games SET CoverPath='{cover.Replace("'", "''", StringComparison.Ordinal)}' WHERE Id={index + 1};");
        }
        foreach (var (id, seconds, offset) in days)
            await library.SqlAsync($"UPDATE GameCopies SET PlaytimeSeconds={seconds}, PlaytimeState='Available', LastPlayedAtUtc=strftime('%Y-%m-%dT%H:%M:%fZ','now','{offset} day') WHERE Id={id};");
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        // the feeds answer from fixtures: three articles each, newest first, with a picture address
        using var newsHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var host = request.RequestUri!.Host;
            var items = string.Concat(Enumerable.Range(1, 3).Select(number =>
                $"<item><title>{host} headline {number}</title><link>https://{host}/a/{number}</link><description>Summary {number} of {host}.</description>"
                + $"<pubDate>{DateTimeOffset.UtcNow.AddHours(-number * 3):R}</pubDate><media:thumbnail url=\"https://img.example/{host}/{number}.png\"/></item>"));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"<rss version=\"2.0\" xmlns:media=\"http://search.yahoo.com/mrss/\"><channel><title>{host}</title>{items}</channel></rss>", Encoding.UTF8, "application/rss+xml")
            };
        }));
        typeof(MainViewModel).GetField("_newsFeedService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, new NewsFeedService(newsHttp));
        await vm.LoadNewsConfigurationAsync();
        // Console only finishes preparing its first Home view once an offers catalog is available
        vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { }) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        if (Environment.GetEnvironmentVariable("LL_TILE_SIZE")?.Split('x') is [var wide, var high] && double.TryParse(wide, out var width) && double.TryParse(high, out var height))
        { window.Width = width; window.Height = height; }
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(ControllerDescendants(window).OfType<Button>()
                .Any(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true)), TimeSpan.FromSeconds(30));
            var profile = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("quick-profile-card:") == true);
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeTileFlags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..]])!;
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_loadingScreen") is null
                && HomeRailField<List<Button>>(window, "_covers").Count >= 6), TimeSpan.FromSeconds(30));
            await Task.Delay(1500);
            var input = typeof(ControllerWindow).GetMethod("Input", HomeTileFlags)!;
            var render = typeof(ControllerWindow).GetMethod("Render", HomeTileFlags, null, Type.EmptyTypes, null)!;
            async Task Press(ControllerAction action, int wait = 450) { input.Invoke(window, [action]); await Task.Delay(wait); window.UpdateLayout(); }
            string Screen() => HomeRailField<string>(window, "_screen");
            Button[] Tiles() => HomeRailField<List<Button>>(window, "_homeTiles").ToArray();
            Button[] Covers() => HomeRailField<List<Button>>(window, "_covers").ToArray();
            Button[] Rail() => HomeRailField<List<Button>>(window, "_homeRailItems").ToArray();
            Button[] Cards() => HomeRailField<List<Button>>(window, "_homeTileCards").ToArray();
            bool PanelVisible() => HomeRailField<StackPanel>(window, "_homeTilePanel").Visibility == Visibility.Visible;
            string? TileTag() => (System.Windows.Input.Keyboard.FocusedElement as Button)?.Tag as string;
            async Task Reload()
            {
                render.Invoke(window, null);
                await Task.Delay(1200);
                window.UpdateLayout();
            }

            // Home opens on the first game with the three panels to its left, in the order Activity, Surprise me, News.
            var tiles = Tiles();
            var covers = Covers();
            Check(tiles.Length == 3 && tiles.Select(tile => tile.Tag as string).SequenceEqual(["home-tile:activity", "home-tile:surprise", "home-tile:news"]),
                "Inicio muestra los paneles de Actividad, Sorpréndeme y Noticias");
            Check(Rail().SequenceEqual(tiles.Concat(covers)), "La fila de Inicio recorre primero los paneles y después los juegos");
            var row = (Panel)HomeRailField<ScrollViewer>(window, "_homeGamesScrollViewer").Content;
            Check(tiles.All(tile => row.Children.IndexOf(tile) < row.Children.IndexOf(covers[0])), "Los paneles están a la izquierda de los juegos");
            Check(tiles.All(tile => Math.Abs(tile.Width - covers[0].Width) < .01), "Los paneles tienen el tamaño de una portada");
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, covers[0]) && HomeRailField<long?>(window, "_focusedGame") == (long)covers[0].Tag,
                $"Al entrar en Console está seleccionado el primer juego (foco: {(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)?.Tag}, juego: {HomeRailField<long?>(window, "_focusedGame")}, primera: {covers[0].Tag})");
            Check(!PanelVisible() && HomeRailField<StackPanel>(window, "_homeInfo").Visibility == Visibility.Visible,
                "Con un juego seleccionado se ve su ficha y no el panel de un mosaico");
            var viewport = HomeRailField<ScrollViewer>(window, "_homeGamesScrollViewer");
            var firstCoverLeft = covers[0].TransformToAncestor(viewport).Transform(new Point()).X;
            Check(firstCoverLeft > 0 && firstCoverLeft + covers[0].ActualWidth <= viewport.ViewportWidth + 1, "El primer juego seleccionado se ve entero en la fila");
            SaveTileShot(window, "1-home-first-game");

            // Left walks onto the panels: News, Surprise me, Activity, and stops at the first.
            await Press(ControllerAction.Left);
            Check(TileTag() == "home-tile:news" && PanelVisible() && HomeRailField<StackPanel>(window, "_homeInfo").Visibility == Visibility.Collapsed,
                "Izquierda desde el primer juego llega al panel de Noticias y muestra su resumen");
            Check(Cards().Length == 3 && Cards().All(card => card.IsVisible), "Noticias sin fuentes propone fuentes que seguir");
            SaveTileShot(window, "2-news-tile-starters");
            await Press(ControllerAction.Left);
            Check(TileTag() == "home-tile:surprise" && Cards().Length > 0, "Izquierda llega al panel de Sorpréndeme, con ideas debajo");
            SaveTileShot(window, "3-surprise-tile");
            await Press(ControllerAction.Left);
            Check(TileTag() == "home-tile:activity", "Izquierda llega al panel de Actividad");
            SaveTileShot(window, "4-activity-tile");
            await Press(ControllerAction.Left);
            Check(TileTag() == "home-tile:activity", "Izquierda en el primer panel no sale de la fila");
            await Press(ControllerAction.Up);
            Check(!Rail().Contains(System.Windows.Input.Keyboard.FocusedElement as Button), "Arriba desde un panel sube a la barra de navegación");
            await Press(ControllerAction.Down);
            Check(TileTag() == "home-tile:activity", "Abajo desde la barra vuelve al panel que estaba seleccionado");

            // Down reaches the pictures under a panel and Up returns; Right goes back to the games.
            await Press(ControllerAction.Right);
            Check(TileTag() == "home-tile:surprise", "Derecha pasa al siguiente panel");
            await Press(ControllerAction.Down);
            Check(Cards().Contains(System.Windows.Input.Keyboard.FocusedElement as Button), "Abajo desde un panel entra en las imágenes de debajo");
            if (Cards().Length > 1)
            {
                var first = Cards()[0];
                await Press(ControllerAction.Right);
                Check(!ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, first) && Cards().Contains(System.Windows.Input.Keyboard.FocusedElement as Button),
                    "Derecha recorre las imágenes del panel");
            }
            await Press(ControllerAction.Up);
            Check(TileTag() == "home-tile:surprise", "Arriba desde las imágenes vuelve al panel");
            await Press(ControllerAction.Right);
            await Press(ControllerAction.Right);
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, covers[0]) && !PanelVisible()
                && HomeRailField<StackPanel>(window, "_homeInfo").Visibility == Visibility.Visible,
                "Derecha desde el último panel vuelve al primer juego y su ficha");

            // Each panel opens its own page, and Back returns to that panel.
            foreach (var (kind, tag, screen) in new[] { ("Actividad", "home-tile:activity", "Actividad"), ("Sorpréndeme", "home-tile:surprise", "Sorpresa"), ("Noticias", "home-tile:news", "Noticias") })
            {
                var tile = Tiles().First(item => (string)item.Tag == tag);
                tile.Focus();
                await Task.Delay(400);
                await Press(ControllerAction.Confirm, 1200);
                Check(Screen() == screen, $"Aceptar el panel de {kind} abre su página");
                if (screen == "Sorpresa")
                {
                    await WaitUntilAsync(() => Task.FromResult(!HomeRailField<bool>(window, "_surpriseSpinning")), TimeSpan.FromSeconds(8));
                    await Task.Delay(600);
                    Check(HomeRailField<Game?>(window, "_surprisePick") is not null && ControllerDescendants(window).OfType<Button>().Any(button => (button.Tag as string) == "surprise-play"),
                        "La página de Sorpréndeme se detiene en un juego que se puede jugar");
                    Check(ControllerDescendants(window).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("surprise-pool:") == true) == 3,
                        "La página de Sorpréndeme ofrece los tres grupos de juegos");
                }
                SaveTileShot(window, "5-page-" + screen.ToLowerInvariant());
                await Press(ControllerAction.Back, 1200);
                Check(Screen() == "Inicio" && TileTag() == tag && PanelVisible(), $"Volver desde {kind} regresa a su panel en Inicio");
            }

            // The news page and its feeds: following a suggestion saves it, stopping removes it.
            Tiles().First(item => (string)item.Tag == "home-tile:news").Focus();
            await Task.Delay(300);
            await Press(ControllerAction.Confirm, 1000);
            Check(Screen() == "Noticias" && ControllerDescendants(window).OfType<Button>().Any(button => (button.Tag as string) == "news-manage"),
                "Noticias sin fuentes ofrece gestionarlas");
            ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string) == "news-manage").Focus();
            await Press(ControllerAction.Confirm, 800);
            Check(HomeRailField<bool>(window, "_newsManaging") && ControllerDescendants(window).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("news-feed:") == true) == 3,
                "Gestionar fuentes muestra las tres sugerencias");
            SaveTileShot(window, "6-news-feeds");
            var suggestion = ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string)?.StartsWith("news-feed:") == true);
            var suggestionUrl = ((string)suggestion.Tag)["news-feed:".Length..];
            suggestion.Focus();
            await Press(ControllerAction.Confirm, 1500);
            Check(vm.HasNewsFeeds && vm.NewsFeedUrlsText.Contains(suggestionUrl, StringComparison.OrdinalIgnoreCase)
                && (await library.Store.GetPreferenceAsync("news.rss.feedUrls"))?.Contains(suggestionUrl, StringComparison.OrdinalIgnoreCase) == true,
                "Seguir una fuente sugerida la guarda");
            var followed = ControllerDescendants(window).OfType<Button>().First(button => Equals(button.Tag, "news-feed:" + suggestionUrl));
            followed.Focus();
            await Press(ControllerAction.Confirm, 1500);
            Check(!vm.NewsFeedUrlsText.Contains(suggestionUrl, StringComparison.OrdinalIgnoreCase), "Dejar de seguir una fuente la quita");
            await Press(ControllerAction.Back, 800);
            Check(Screen() == "Noticias" && !HomeRailField<bool>(window, "_newsManaging"), "Volver desde las fuentes regresa a las noticias");
            await Press(ControllerAction.Back, 1200);
            Check(Screen() == "Inicio" && TileTag() == "home-tile:news", "Volver desde las noticias regresa al panel de Noticias");

            // Articles read from a feed show in the panel and on the page, with the newest first.
            await vm.SetNewsFeedsAsync(["https://games.example/rss", "https://indie.example/rss"]);
            await WaitUntilAsync(() => Task.FromResult(!vm.IsRefreshingNews && vm.NewsArticles.Count == 6), TimeSpan.FromSeconds(30));
            Check(vm.NewsArticles.All(article => article.ImageUrl?.StartsWith("https://img.example/", StringComparison.Ordinal) == true),
                "Las noticias leídas conservan la dirección de la imagen de cada artículo");
            typeof(ControllerWindow).GetField("_newsRefreshedAtUtc", HomeTileFlags)!.SetValue(window, DateTimeOffset.UtcNow);
            await Task.Delay(500);
            Tiles().First(item => (string)item.Tag == "home-tile:news").Focus();
            await Task.Delay(700);
            await Reload();
            Tiles().First(item => (string)item.Tag == "home-tile:news").Focus();
            await Task.Delay(700);
            Check(PanelVisible() && Cards().Length == 4, $"Noticias muestra cuatro titulares de las fuentes seguidas bajo el panel (panel: {PanelVisible()}, tarjetas: {Cards().Length}, artículos: {vm.NewsArticles.Count}, estado: {vm.NewsStatus})");
            SaveTileShot(window, "7-news-tile-articles");
            await Press(ControllerAction.Confirm, 1200);
            Check(Screen() == "Noticias" && ControllerDescendants(window).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("news-card:") == true) >= 2,
                "La página de Noticias muestra una tarjeta por artículo");
            SaveTileShot(window, "8-news-page");
            await Press(ControllerAction.Back, 1200);

            // The setting in Console settings: the row of a panel hides it, and again shows it.
            typeof(ControllerWindow).GetMethod("Go", HomeTileFlags)!.Invoke(window, ["Ajustes"]);
            await WaitUntilAsync(() => Task.FromResult(Screen() == "Ajustes"), TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            typeof(ControllerWindow).GetMethod("OpenSettingsCategory", HomeTileFlags)!.Invoke(window, ["home"]);
            await Task.Delay(700);
            window.UpdateLayout();
            var homeRows = ControllerDescendants(window).OfType<System.Windows.Controls.Primitives.ButtonBase>().Where(button => (button.Tag as string)?.StartsWith("home-") == true).Select(button => (string)button.Tag).ToArray();
            Check(homeRows.Contains("home-tile-activity") && homeRows.Contains("home-tile-surprise") && homeRows.Contains("home-tile-news")
                && homeRows.Contains("home-surprise-pool") && homeRows.Contains("home-news-feeds"), "Los ajustes de Console tienen una categoría para los paneles de Inicio");
            SaveTileShot(window, "10-settings-home-panels");
            ControllerDescendants(window).OfType<System.Windows.Controls.Primitives.ButtonBase>().First(button => (button.Tag as string) == "home-tile-activity").Focus();
            await Press(ControllerAction.Confirm, 900);
            Check((await library.Store.GetControllerPreferencesAsync()).GetValueOrDefault("controller.home.tile.activity") == "false",
                "La fila de un panel en los ajustes lo oculta");
            typeof(ControllerWindow).GetMethod("Go", HomeTileFlags)!.Invoke(window, ["Inicio"]);
            await WaitUntilAsync(() => Task.FromResult(Screen() == "Inicio" && Tiles().Length == 2), TimeSpan.FromSeconds(10));
            await Task.Delay(800);
            Check(Tiles().Select(tile => tile.Tag as string).SequenceEqual(["home-tile:surprise", "home-tile:news"]), "Inicio ya no muestra el panel oculto en los ajustes");
            typeof(ControllerWindow).GetMethod("Go", HomeTileFlags)!.Invoke(window, ["Ajustes"]);
            await WaitUntilAsync(() => Task.FromResult(Screen() == "Ajustes"), TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            typeof(ControllerWindow).GetMethod("OpenSettingsCategory", HomeTileFlags)!.Invoke(window, ["home"]);
            await Task.Delay(700);
            ControllerDescendants(window).OfType<System.Windows.Controls.Primitives.ButtonBase>().First(button => (button.Tag as string) == "home-tile-activity").Focus();
            await Press(ControllerAction.Confirm, 900);
            Check((await library.Store.GetControllerPreferencesAsync()).GetValueOrDefault("controller.home.tile.activity") == "true", "La fila de un panel en los ajustes lo vuelve a mostrar");
            typeof(ControllerWindow).GetMethod("Go", HomeTileFlags)!.Invoke(window, ["Inicio"]);
            await WaitUntilAsync(() => Task.FromResult(Screen() == "Inicio" && Tiles().Length == 3), TimeSpan.FromSeconds(10));
            await Task.Delay(800);

            // Each panel can also be removed in code, and Home still opens on the first game.
            var setEnabled = typeof(ControllerWindow).GetMethod("SetHomeTileEnabledAsync", HomeTileFlags)!;
            foreach (var kind in new[] { HomeTileKind.News, HomeTileKind.Surprise })
            {
                Check(await (Task<bool>)setEnabled.Invoke(window, [kind, false])!, $"Se guarda ocultar el panel {kind}");
                await Reload();
            }
            Check(Tiles().Length == 1 && (string)Tiles()[0].Tag == "home-tile:activity", "Con dos paneles ocultos solo queda el de Actividad");
            var preferences = await library.Store.GetControllerPreferencesAsync();
            Check(preferences.GetValueOrDefault("controller.home.tile.news") == "false" && preferences.GetValueOrDefault("controller.home.tile.surprise") == "false"
                && preferences.GetValueOrDefault("controller.home.tile.activity") != "false", "Los paneles ocultos se guardan en las preferencias del perfil");
            Check(await (Task<bool>)setEnabled.Invoke(window, [HomeTileKind.Activity, false])!, "Se guarda ocultar el último panel");
            await Reload();
            Check(Tiles().Length == 0 && Rail().SequenceEqual(Covers()) && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, Covers()[0]),
                "Sin paneles, la fila solo tiene juegos y el primero está seleccionado");
            Check(HomeRailField<ScrollViewer>(window, "_homeGamesScrollViewer").HorizontalOffset < .5, "Sin paneles, la fila empieza en el primer juego");
            SaveTileShot(window, "9-home-without-panels");
            Check(await (Task<bool>)setEnabled.Invoke(window, [HomeTileKind.Surprise, true])!, "Se guarda volver a mostrar un panel");
            await Reload();
            Check(Tiles().Length == 1 && (string)Tiles()[0].Tag == "home-tile:surprise" && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, Covers()[0]),
                "Un panel que vuelve a mostrarse aparece a la izquierda y Inicio sigue en el primer juego");
            var restored = await library.Store.GetControllerPreferencesAsync();
            Check(restored.GetValueOrDefault("controller.home.tile.surprise") == "true", "Volver a mostrar un panel se guarda");
        }
        finally { window.Close(); }
    }
}
