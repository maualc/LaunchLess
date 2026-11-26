using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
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
            RunNewsPictureFinderChecksAsync().GetAwaiter().GetResult();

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

            var genres = new Dictionary<long, IReadOnlyList<string>>
            {
                [1] = ["Action", "RPG"], [2] = ["action"], [3] = ["Action", "Puzzle"], [5] = ["ACTION ", "RPG"], [7] = ["RPG"], [6] = ["Action"]
            };
            var genreRows = ActivityGenres.Build(games, genres);
            Check(genreRows.Select(row => row.Name).SequenceEqual(["Action", "RPG"]),
                "Actividad agrupa por género: los géneros con más juegos primero, mayúsculas iguales, y solo los que tienen tres o más");
            Check(genreRows[0].Games.Select(game => game.Id).SequenceEqual([1L, 2L, 5L, 3L]) && genreRows[1].Games.Select(game => game.Id).SequenceEqual([1L, 7L, 5L]),
                "Cada fila de género ordena sus juegos por tiempo jugado e ignora los ocultos");
            Check(ActivityGenres.Build(games, new Dictionary<long, IReadOnlyList<string>>()).Count == 0
                && GameDiscoveryService.ParseNames("[\"Action\",\"Action\",\"Indie\"]").SequenceEqual(["Action", "Indie"])
                && GameDiscoveryService.ParseNames("Action; Indie, RPG").Count == 3 && GameDiscoveryService.ParseNames(null).Count == 0,
                "Los géneros guardados se leen como lista, con comas o punto y coma, y sin repeticiones");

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

    // Articles that come without a picture: the picture the article's page names (Open Graph first, then the Twitter card).
    private static async Task RunNewsPictureFinderChecksAsync()
    {
        var page = new Uri("https://news.example/2026/11/story");
        string? Pick(string html) => NewsArticlePictureFinder.ExtractPictureUrl(html, page);
        Check(Pick("<html><head><meta property=\"og:image\" content=\"https://cdn.example/a.jpg\"></head>") == "https://cdn.example/a.jpg",
            "La página de un artículo dice su imagen con Open Graph");
        Check(Pick("<meta content='/img/b.png' property='og:image'/>") == "https://news.example/img/b.png",
            "Los atributos pueden ir en cualquier orden, con comillas simples, y la dirección relativa se resuelve");
        Check(Pick("<meta name=\"twitter:image\" content=\"https://cdn.example/t.jpg\"><meta property=\"og:image\" content=\"https://cdn.example/o.jpg\">") == "https://cdn.example/o.jpg",
            "Open Graph gana a la tarjeta de Twitter");
        Check(Pick("<meta name=\"twitter:image\" content=\"https://cdn.example/t.jpg\">") == "https://cdn.example/t.jpg",
            "Sin Open Graph se usa la tarjeta de Twitter");
        Check(Pick("<meta property=\"og:image\" content=\"https://cdn.example/c.jpg?a=1&amp;b=2\">") == "https://cdn.example/c.jpg?a=1&b=2",
            "Las entidades de la dirección se leen");
        Check(Pick("<meta property=\"og:image\" content=\"javascript:alert(1)\"><meta property=\"og:image:secure_url\" content=\"https://user:pass@cdn.example/x.jpg\">") is null,
            "Una imagen con otro esquema o con credenciales se descarta");
        Check(Pick("<title>Sin etiquetas</title><meta name=\"description\" content=\"nada\">") is null && Pick("") is null,
            "Una página sin imagen no da ninguna");
        Check(!NewsArticlePictureFinder.CanLookInto("https://news.google.com/rss/articles/CBMi123?oc=5")
            && NewsArticlePictureFinder.CanLookInto("https://news.xbox.com/en-us/2026/11/story/"), "Las páginas de Google Noticias no se consultan");

        var requests = new List<string>();
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            var path = request.RequestUri.AbsolutePath;
            HttpResponseMessage Html(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };
            if (path == "/with") return Html("<html><head><meta property=\"og:image\" content=\"https://cdn.example/with.jpg\"></head><body>" + new string('x', 400_000) + "<meta property=\"og:image\" content=\"https://cdn.example/late.jpg\"></body></html>");
            if (path == "/none") return Html("<html><head><title>x</title></head></html>");
            if (path == "/json") return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"og:image\":\"https://cdn.example/j.jpg\"}", Encoding.UTF8, "application/json") };
            if (path == "/moved") return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://www.news.example/with") } };
            if (path == "/elsewhere") return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://other.example/with") } };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var finder = new NewsArticlePictureFinder(http);
        Check(await finder.FindAsync("https://news.example/with", CancellationToken.None) == "https://cdn.example/with.jpg", "El buscador lee la imagen de la página del artículo");
        Check(await finder.FindAsync("https://news.example/with", CancellationToken.None) == "https://cdn.example/with.jpg" && requests.Count == 1,
            "Una página ya consultada no se vuelve a pedir");
        Check(await finder.FindAsync("https://news.example/none", CancellationToken.None) is null
            && await finder.FindAsync("https://news.example/none", CancellationToken.None) is null && requests.Count(address => address.EndsWith("/none", StringComparison.Ordinal)) == 1,
            "Una página sin imagen también se recuerda");
        Check(await finder.FindAsync("https://news.example/json", CancellationToken.None) is null, "Lo que no es una página web no se lee");
        Check(await finder.FindAsync("https://news.example/moved", CancellationToken.None) == "https://cdn.example/with.jpg", "Una redirección dentro del mismo sitio (con o sin www) se sigue");
        Check(await finder.FindAsync("https://news.example/elsewhere", CancellationToken.None) is null && !requests.Contains("https://other.example/with"),
            "Una redirección a otro sitio no se sigue");
        Check(await finder.FindAsync("https://news.google.com/rss/articles/CBMi123", CancellationToken.None) is null
            && await finder.FindAsync("file:///C:/Windows/notepad.exe", CancellationToken.None) is null
            && await finder.FindAsync("https://news.example/missing", CancellationToken.None) is null
            && requests.All(address => address.StartsWith("https://", StringComparison.Ordinal) && !address.Contains("google", StringComparison.Ordinal)),
            "Google Noticias, otros esquemas y los errores no dan imagen ni se piden");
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
        // LL_TILE_THEME=theme:nord renders the saved screenshots with that colour theme
        if (Environment.GetEnvironmentVariable("LL_TILE_THEME") is { Length: > 0 } themeKey)
        {
            await library.Store.SetPreferenceAsync("controller.appearance.linked", "false");
            await library.Store.SetPreferenceAsync("controller.appearance.surface", themeKey);
            await library.Store.SetPreferenceAsync("controller.appearance.accent", themeKey);
        }
        var launcher = Path.Combine(library.Root, "tile-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Tile One','Windows','','2026-01-01'),(2,'Tile Two','Windows','','2026-01-01'),(3,'Tile Three','Windows','','2026-01-01'),
              (4,'Tile Four','Windows','','2026-01-01'),(5,'Tile Five','Windows','','2026-01-01'),(6,'Tile Six','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Equipo','tile-one','{launcherSql}'),(2,2,'Equipo','tile-two','{launcherSql}'),(3,3,'Equipo','tile-three','{launcherSql}'),
              (4,4,'Equipo','tile-four','{launcherSql}'),(5,5,'Equipo','tile-five','{launcherSql}'),(6,6,'Equipo','tile-six','{launcherSql}'),
              (100,6,'GOG','tile-six-gog','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.GOG.tile-six-gog','Full'),('controller.override.Equipo.tile-one','Full'),('controller.override.Equipo.tile-two','Full'),('controller.override.Equipo.tile-three','Full'),
              ('controller.override.Equipo.tile-four','Full'),('controller.override.Equipo.tile-five','Full'),('controller.override.Equipo.tile-six','Full');
            """);
        // twenty more games nobody has played, so a row of covers is longer than the window
        var extra = Enumerable.Range(7, 20).ToArray();
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES "
            + string.Join(",", extra.Select(id => $"({id},'Tile Extra {id}','Windows','','2026-01-01')")) + ";"
            + "INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES "
            + string.Join(",", extra.Select(id => $"({id},{id},'Equipo','tile-extra-{id}','{launcherSql}')")) + ";"
            + "INSERT INTO Preferences(Key,Value) VALUES "
            + string.Join(",", extra.Select(id => $"('controller.override.Equipo.tile-extra-{id}','Full')")) + ";");
        // genres as the metadata stores them: a JSON list in the Genres field of each game
        await library.SqlAsync("INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride) VALUES "
            + "(1,'Genres','[\"Action\"]','Manual',NULL,'2026-01-01T00:00:00Z',1),(2,'Genres','[\"Action\"]','Manual',NULL,'2026-01-01T00:00:00Z',1),"
            + "(3,'Genres','[\"Action\",\"RPG\"]','Manual',NULL,'2026-01-01T00:00:00Z',1),(4,'Genres','[\"Action\",\"RPG\"]','Manual',NULL,'2026-01-01T00:00:00Z',1),"
            + "(5,'Genres','[\"RPG\"]','Manual',NULL,'2026-01-01T00:00:00Z',1),(6,'Genres','RPG','Manual',NULL,'2026-01-01T00:00:00Z',1);");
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
        await library.Store.SetPreferenceAsync(ControllerWindow.HomeTilePreferenceKey(HomeTileKind.Friends), "false");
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
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", HomeTileFlags)!.Invoke(window, [(profile.Tag as string)!["quick-profile-card:".Length..], false])!;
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
            Check(!ControllerDescendants(window).OfType<Button>().Any(button => Equals(button.Tag, "console-home-platform")),
                "Un juego de una sola plataforma no tiene botón de plataforma");

            // A game on two platforms: the platform button sits between the main action and the options, and switches platform.
            var twoPlatforms = covers.First(cover => Equals(cover.Tag, 6L));
            twoPlatforms.Focus();
            await Task.Delay(700);
            window.UpdateLayout();
            Button? Platform() => ControllerDescendants(window).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "console-home-platform"));
            var actionRow = Platform()?.Parent as Panel;
            Check(actionRow is not null && actionRow.Children.OfType<Button>().Select(button => button.Tag as string).Take(3).SequenceEqual(["console-play", "console-home-platform", "console-game-actions"]),
                "Un juego en dos plataformas tiene el botón de plataforma entre la acción principal y las opciones");
            Check(!ControllerDescendants(window).OfType<ComboBox>().Any(box => box.IsVisible), "Inicio ya no muestra el desplegable de plataformas");
            var firstName = System.Windows.Automation.AutomationProperties.GetName(Platform()!);
            Platform()!.Focus();
            await Press(ControllerAction.Confirm, 700);
            var secondName = System.Windows.Automation.AutomationProperties.GetName(Platform()!);
            Check(firstName != secondName && System.Windows.Input.Keyboard.FocusedElement is Button { Tag: "console-home-platform" },
                $"Pulsar el botón de plataforma cambia a la otra y mantiene el foco en él ({firstName} → {secondName})");
            SaveTileShot(window, "1b-home-two-platforms");
            await Press(ControllerAction.Confirm, 700);
            Check(System.Windows.Automation.AutomationProperties.GetName(Platform()!) == firstName, "Pulsarlo otra vez vuelve a la primera plataforma");

            // Installing from Console opens its own setup, laid out as the desktop window: sizes, drives, folder, options and actions.
            var setupGame = HomeRailField<List<Game>>(window, "_games").First(game => game.Id == 1);
            var epicCopy = setupGame.SourceCopies[0] with { Id = 9001, Store = "Epic", InstallState = "NotInstalled", WorkingDirectory = "" };
            var setupTask = (Task<bool>)typeof(ControllerWindow).GetMethod("OpenConsoleDownloadSetupAsync", HomeTileFlags)!.Invoke(window, [setupGame, epicCopy, "Install"])!;
            await Task.Delay(1500);
            window.UpdateLayout();
            var setup = HomeRailField<FrameworkElement?>(window, "_modal");
            string[] SetupTags() => setup is null ? [] : ControllerDescendants(setup).OfType<Button>().Select(button => button.Tag as string ?? "").ToArray();
            Check(setup?.Tag as string == "console-download-setup"
                && SetupTags().Any(tag => tag.StartsWith("download-setup:drive:", StringComparison.Ordinal))
                && new[] { "download-setup:refresh", "download-setup:folder", "download-setup:advanced", "download-setup:cancel", "download-setup:schedule", "download-setup:install" }.All(SetupTags().Contains),
                $"Instalar desde Console abre su propia pantalla con unidades, carpeta, opciones avanzadas, cancelar, programar e instalar ({string.Join(", ", SetupTags())})");
            Check(System.Windows.Input.Keyboard.FocusedElement is Button { Tag: string focusedSetup } && focusedSetup.StartsWith("download-setup:drive:", StringComparison.Ordinal),
                "La pantalla de instalación empieza en la unidad de destino");
            SaveTileShot(window, "1c-home-download-setup");
            ControllerDescendants(setup!).OfType<Button>().First(button => Equals(button.Tag, "download-setup:advanced")).Focus();
            await Press(ControllerAction.Confirm, 500);
            SaveTileShot(window, "1d-home-download-setup-advanced");
            ControllerDescendants(setup!).OfType<Button>().First(button => Equals(button.Tag, "download-setup:cancel")).Focus();
            await Press(ControllerAction.Confirm, 600);
            Check(setupTask.IsCompleted && !setupTask.Result && HomeRailField<FrameworkElement?>(window, "_modal") is null,
                "Cancelar cierra la pantalla de instalación sin añadir la descarga");
            covers[0].Focus();
            await Task.Delay(700);

            // Left walks onto the panels: News, Surprise me, Activity, and stops at the first.
            await Press(ControllerAction.Left);
            Check(TileTag() == "home-tile:news" && PanelVisible() && HomeRailField<StackPanel>(window, "_homeInfo").Visibility == Visibility.Collapsed,
                "Izquierda desde el primer juego llega al panel de Noticias y muestra su resumen");
            var code = LocalizationService.CurrentCode;
            var factory = NewsFeedCatalog.DefaultUrls(code).Select(NewsFeedService.Normalize).ToArray();
            Check(NewsFeedService.ParseFeedUrls(vm.NewsFeedUrlsText).Select(NewsFeedService.Normalize).SequenceEqual(factory) && factory.Length == 3,
                "Noticias sigue de fábrica las tres fuentes del idioma en uso");
            await WaitUntilAsync(() => Task.FromResult(Cards().Length == 4), TimeSpan.FromSeconds(20));
            Check(Cards().Length == 4 && Cards().All(card => card.IsVisible), "Noticias muestra titulares de las fuentes de fábrica bajo el panel");
            SaveTileShot(window, "2-news-tile-factory");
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

            // The genres of the metadata (Action and RPG have four games each) are read from the library once Console has its games.
            await WaitUntilAsync(() => Task.FromResult(HomeRailField<object?>(window, "_activityGenres") is not null), TimeSpan.FromSeconds(20));

            // Each panel opens its own page, and Back returns to that panel.
            foreach (var (kind, tag, screen) in new[] { ("Actividad", "home-tile:activity", "Actividad"), ("Sorpréndeme", "home-tile:surprise", "Sorpresa"), ("Noticias", "home-tile:news", "Noticias") })
            {
                var tile = Tiles().First(item => (string)item.Tag == tag);
                tile.Focus();
                await Task.Delay(400);
                var loadedRail = Rail();
                await Press(ControllerAction.Confirm, 1200);
                Check(Screen() == screen, $"Aceptar el panel de {kind} abre su página");
                if (screen == "Sorpresa")
                {
                    // the wheel is still turning a little over a second in; Accept makes it settle on its winner within a second
                    var wheel = HomeRailField<SurpriseWheelView?>(window, "_surpriseWheel");
                    Check(HomeRailField<bool>(window, "_surpriseSpinning") && wheel is { IsSpinning: true }, "La página de Sorpréndeme gira una ruleta de carátulas al abrirse");
                    Check(HomeRailField<Game?>(window, "_surprisePick") is null, "Mientras gira, el juego elegido todavía no se muestra");
                    SaveTileShot(window, "5-page-sorpresa-giro");
                    var skipped = System.Diagnostics.Stopwatch.StartNew();
                    await Press(ControllerAction.Confirm, 50);
                    await WaitUntilAsync(() => Task.FromResult(!HomeRailField<bool>(window, "_surpriseSpinning")), TimeSpan.FromSeconds(3));
                    Check(skipped.Elapsed < TimeSpan.FromSeconds(2), "Aceptar mientras gira hace que la ruleta se pare en menos de dos segundos");
                    await WaitUntilAsync(() => Task.FromResult(!HomeRailField<bool>(window, "_surpriseSpinning")), TimeSpan.FromSeconds(8));
                    await Task.Delay(600);
                    Check(HomeRailField<Game?>(window, "_surprisePick") is not null && ControllerDescendants(window).OfType<Button>().Any(button => (button.Tag as string) == "surprise-play"),
                        "La página de Sorpréndeme se detiene en un juego que se puede jugar");
                    var rowButtons = new[] { "surprise-play", "surprise-details", "surprise-again" }
                        .Select(wanted => ControllerDescendants(window).OfType<Button>().FirstOrDefault(button => (button.Tag as string) == wanted)).ToArray();
                    Check(rowButtons.All(button => button is not null)
                        && rowButtons.Select(button => Math.Round(button!.TranslatePoint(new System.Windows.Point(0, button.ActualHeight / 2), window).Y)).Distinct().Count() == 1
                        && rowButtons[0]!.TranslatePoint(new System.Windows.Point(), window).X < rowButtons[1]!.TranslatePoint(new System.Windows.Point(), window).X
                        && rowButtons[1]!.TranslatePoint(new System.Windows.Point(), window).X < rowButtons[2]!.TranslatePoint(new System.Windows.Point(), window).X,
                        "Jugar, Detalles y Girar otra vez están en la misma fila y en ese orden");
                    Check(rowButtons[2]!.Content is System.Windows.Shapes.Path && rowButtons[2]!.ActualWidth < 90 && rowButtons[1]!.Content as string == LocalizationService.TranslateKey("SurpriseDetails"),
                        "Girar otra vez es solo un icono y el segundo botón se llama Detalles");
                    Check(ControllerDescendants(window).OfType<Button>().Count(button => (button.Tag as string)?.StartsWith("surprise-pool:") == true) == 3,
                        "La página de Sorpréndeme ofrece los tres grupos de juegos");
                }
                Check(HomeRailField<Grid>(window, "_headerOverlayHost").Visibility == Visibility.Collapsed
                    && !HomeRailField<Dictionary<string, Button>>(window, "_navButtons").Values.Any(button => button.IsVisible),
                    $"La página de {kind} no muestra la barra superior de secciones");
                Check(HomeRailField<Border>(window, "_footerSeparator").Visibility == Visibility.Collapsed, $"La página de {kind} no muestra la línea sobre los controles");
                SaveTileShot(window, "5-page-" + screen.ToLowerInvariant());
                await Press(ControllerAction.Back, 1200);
                Check(Screen() == "Inicio" && TileTag() == tag && PanelVisible(), $"Volver desde {kind} regresa a su panel en Inicio");
                Check(loadedRail.SequenceEqual(Rail()), $"Volver desde {kind} conserva las tarjetas ya cargadas de Inicio");
                Check(HomeRailField<Grid>(window, "_headerOverlayHost").Visibility == Visibility.Visible, "Inicio vuelve a mostrar la barra superior de secciones");
            }

            // A news article opens in a tab of the Console browser, not in the system browser.
            typeof(ControllerWindow).GetMethod("OpenConsoleNewsArticle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, ["https://example.com/news/story"]);
            Check(Screen() == "Navegador" && HomeRailField<Uri?>(window, "_browserPendingUri")?.AbsoluteUri == "https://example.com/news/story",
                "Abrir una noticia la lleva al navegador de Console en vez del del sistema");
            typeof(ControllerWindow).GetMethod("Go", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(window, ["Inicio"]);
            await Task.Delay(800);
            Check(Screen() == "Inicio" && PanelVisible(), "Tras abrir una noticia en el navegador, Inicio vuelve con su panel");

            // The Activity page: the rows in the order asked for, and the focus can reach every row and every cover in view.
            Tiles().First(item => (string)item.Tag == "home-tile:activity").Focus();
            await Task.Delay(400);
            await Press(ControllerAction.Confirm, 1500);
            Check(Screen() == "Actividad", "Aceptar el panel de Actividad abre su página");
            List<Button> ActivityCards() => ControllerDescendants(window).OfType<Button>().Where(button => (button.Tag as string)?.StartsWith("activity-game:") == true).ToList();
            static string RowKey(Button button)
            {
                var parts = ((string)button.Tag).Split(':');
                return parts[1] == "genre" ? "genre:" + parts[2] : parts[1];
            }
            var rowKeys = ActivityCards().Select(RowKey).Distinct().ToArray();
            Check(rowKeys.SequenceEqual(["last", "most", "genre:action", "genre:rpg", "waiting"]),
                $"La página de Actividad ordena las filas: jugados recientemente, más jugados, por género y sin jugar ({string.Join(", ", rowKeys)})");
            Check(ControllerDescendants(window).OfType<CenteredCoverImage>().Any()
                && !ActivityCards().Any(button => ControllerDescendants(button).OfType<Image>().Any()),
                "Las carátulas de Actividad se centran como en la biblioteca de escritorio");
            Button? Focused() => System.Windows.Input.Keyboard.FocusedElement as Button;
            int ActivityFirstRow() => HomeRailField<ConsoleCardRows>(window, "_activityRows").FirstRow;
            Check(((string?)Focused()?.Tag)?.StartsWith("activity-game:last:") == true, "La página de Actividad empieza en la fila de jugados recientemente");
            var info = HomeRailField<StackPanel>(window, "_activityInfo");
            var infoTop = info.TranslatePoint(new Point(), window).Y;
            await Task.Delay(500);
            Check(ControllerDescendants(info).OfType<TextBlock>().Any(block => block.Visibility == Visibility.Visible && block.Text.StartsWith("Tile ", StringComparison.Ordinal)),
                "Sin imagen del título, la información del juego muestra su nombre");
            // a row fades at its edges only where cards are out of sight
            var activityViews = HomeRailField<ConsoleCardRows>(window, "_activityRows").Rows;
            Check(activityViews.Where(view => view.Cards.Count <= 4).All(view => !view.HiddenLeft && !view.HiddenRight && view.LeftFade!.Opacity < .01 && view.RightFade!.Opacity < .01),
                "Una fila que cabe entera en la pantalla no tiene difuminado en sus bordes");
            // two rows show in full, and the heading and the top of the covers of the third peek in from below
            var activityRowsHost = HomeRailField<FrameworkElement>(window, "_activityRowsHost");
            var activityRowState = HomeRailField<ConsoleCardRows>(window, "_activityRows");
            var peekHeight = activityRowsHost.ActualHeight - 2 * activityRowState.Pitch;
            Check(peekHeight >= 28 + 30 && peekHeight < activityRowState.Pitch - 30 && activityRowState.HiddenBelow && activityRowState.BottomFade!.Opacity > .99,
                $"Actividad deja ver el título y la parte de arriba de la tercera fila bajo las dos primeras, con un difuminado ({peekHeight:0} px de {activityRowState.Pitch:0})");
            var waitingView = activityViews.First(view => view.Key == "waiting");
            Check(!waitingView.HiddenLeft && waitingView.HiddenRight && waitingView.RightFade!.Opacity > .99 && waitingView.LeftFade!.Opacity < .01,
                "Una fila larga se difumina por el lado donde se ocultan carátulas");
            SaveTileShot(window, "5b-activity-page");
            var rowsHost = HomeRailField<FrameworkElement>(window, "_activityRowsHost");
            foreach (var expected in new[] { "most", "genre:action", "genre:rpg", "waiting" })
            {
                await Press(ControllerAction.Down, 600);
                Check(RowKey(Focused()!) == expected, $"Abajo en Actividad llega a la fila {expected}");
            }
            Check(ActivityFirstRow() == 3 && HomeRailField<Border>(window, "_consoleFocus").Visibility == Visibility.Visible,
                "Abajo llega hasta la última fila y el selector sigue visible");
            await Task.Delay(300);
            Check(!activityRowState.HiddenBelow && activityRowState.BottomFade!.Opacity < .01, "En las últimas filas ya no hay nada debajo y el difuminado inferior se va");
            Check(Math.Abs(info.TranslatePoint(new Point(), window).Y - infoTop) < 1.5, "La cabecera de Actividad no se mueve cuando se desplazan las filas");
            await Press(ControllerAction.Down, 400);
            Check(RowKey(Focused()!) == "waiting", "Abajo en la última fila no sale de ella");
            for (var step = 0; step < 19; step++) await Press(ControllerAction.Right, 120);
            await Task.Delay(500);
            var lastCard = Focused()!;
            var lastBounds = lastCard.TransformToAncestor(rowsHost).TransformBounds(new Rect(lastCard.RenderSize));
            var waitingRow = ActivityCards().Where(button => RowKey(button) == "waiting").ToList();
            Check(waitingRow.Count == 20 && ReferenceEquals(waitingRow[^1], lastCard), "Derecha recorre todas las carátulas de la fila hasta la última");
            Check(lastBounds.Left >= -1 && lastBounds.Right <= rowsHost.ActualWidth + 1, "La carátula enfocada queda siempre a la vista, así que el selector no desaparece");
            Check(waitingView.HiddenLeft && !waitingView.HiddenRight && waitingView.LeftFade!.Opacity > .99 && waitingView.RightFade!.Opacity < .01,
                "Al llegar al final de la fila el difuminado pasa del lado derecho al izquierdo");
            SaveTileShot(window, "5c-activity-last-cover");
            await Press(ControllerAction.Right, 300);
            Check(ReferenceEquals(Focused(), lastCard), "Derecha en la última carátula no sale de la fila");
            for (var step = 0; step < 4; step++) await Press(ControllerAction.Up, 500);
            Check(RowKey(Focused()!) == "last" && ActivityFirstRow() == 0, "Arriba vuelve a la primera fila y las filas bajan a su sitio");
            var opened = Focused()!;
            await Press(ControllerAction.Confirm, 1000);
            Check(HomeRailField<Game?>(window, "_detail") is not null, "Aceptar una carátula de Actividad abre la ficha del juego");
            await Press(ControllerAction.Back, 1200);
            Check(Screen() == "Actividad" && Equals(Focused()?.Tag, opened.Tag), "Volver de la ficha regresa a Actividad con la misma carátula enfocada");
            await Press(ControllerAction.Back, 1200);
            Check(Screen() == "Inicio" && TileTag() == "home-tile:activity", "Volver de Actividad regresa a su panel en Inicio");

            // The news page: the latest of every feed first, then one row per followed website, two rows at a time.
            await WaitUntilAsync(() => Task.FromResult(!vm.IsRefreshingNews && vm.NewsArticles.Count == 9), TimeSpan.FromSeconds(30));
            Check(vm.NewsArticles.Count == 9, $"Las tres fuentes de fábrica traen sus artículos ({vm.NewsArticles.Count})");
            Tiles().First(item => (string)item.Tag == "home-tile:news").Focus();
            await Task.Delay(300);
            await Press(ControllerAction.Confirm, 1200);
            Check(Screen() == "Noticias", "Aceptar el panel de Noticias abre su página");
            ConsoleCardRows NewsRows() => HomeRailField<ConsoleCardRows>(window, "_newsRows");
            string[] NewsRowKeys() => NewsRows().Rows.Select(view => view.Key).ToArray();
            string[] expectedRows = ["latest", .. factory.Select(address => "feed:" + address)];
            Check(NewsRowKeys().SequenceEqual(expectedRows), $"Noticias ordena las barras: últimas y una por cada web seguida ({string.Join(", ", NewsRowKeys())})");
            var rowTitles = NewsRows().Rows.Select(view => view.Title).ToArray();
            Check(rowTitles[0] == LocalizationService.TranslateKey("NewsRowLatest")
                && rowTitles.Skip(1).SequenceEqual(NewsFeedCatalog.DefaultUrls(code).Select(NewsFeedCatalog.DisplayName)),
                $"Las barras de Noticias se titulan con las últimas y el nombre de cada fuente ({string.Join(", ", rowTitles)})");
            var newsArticles = HomeRailField<Dictionary<Button, (NewsArticle Article, Image Image)>>(window, "_newsCards");
            var latest = NewsRows().Rows[0].Cards.Select(card => newsArticles[card].Article).ToArray();
            Check(latest.Length == 9 && latest.Zip(latest.Skip(1), (older, next) => older.PublishedAtUtc >= next.PublishedAtUtc).All(ordered => ordered),
                "La barra de últimas reúne los artículos de todas las fuentes, del más reciente al más antiguo");
            Check(NewsRows().Rows.Skip(1).All(view => view.Cards.Count == 3 && view.Cards.All(card => newsArticles[card].Article.FeedUrl == view.Key["feed:".Length..])),
                "Cada barra de fuente solo tiene los artículos de su web");
            Check(HomeRailField<Grid>(window, "_headerOverlayHost").Visibility == Visibility.Collapsed, "La página de Noticias no muestra la barra superior de secciones");
            Check(HomeRailField<FrameworkElement>(window, "_newsRowsHost").ActualHeight - 2 * NewsRows().Pitch >= 28 + 20 && NewsRows().HiddenBelow,
                "Noticias también deja ver el título de la tercera barra bajo las dos primeras");
            Check(NewsRows().Rows[0].HiddenRight && !NewsRows().Rows[0].HiddenLeft && NewsRows().Rows[0].RightFade!.Opacity > .99,
                "La barra de últimas, que no cabe entera, se difumina por la derecha");
            Check(Focused() is { } firstNews && ReferenceEquals(firstNews, NewsRows().Rows[0].Cards[0])
                && HomeRailField<TextBlock>(window, "_newsTitleText").Text == newsArticles[firstNews].Article.Title,
                "Noticias empieza en el artículo más reciente y su cabecera lo cuenta");
            SaveTileShot(window, "8-news-page");
            await Press(ControllerAction.Right, 500);
            Check(ReferenceEquals(Focused(), NewsRows().Rows[0].Cards[1])
                && HomeRailField<TextBlock>(window, "_newsTitleText").Text == newsArticles[Focused()!].Article.Title,
                "Derecha pasa al siguiente artículo y la cabecera lo muestra");
            await Press(ControllerAction.Left, 400);
            for (var expectedRow = 1; expectedRow < expectedRows.Length; expectedRow++)
            {
                await Press(ControllerAction.Down, 600);
                Check(((string)Focused()!.Tag).StartsWith("news-card:" + expectedRows[expectedRow] + ":", StringComparison.Ordinal),
                    $"Abajo en Noticias llega a la barra {expectedRows[expectedRow]}");
            }
            Check(NewsRows().FirstRow == expectedRows.Length - 2 && HomeRailField<Border>(window, "_consoleFocus").Visibility == Visibility.Visible,
                "Abajo llega hasta la última barra y el selector sigue visible");
            SaveTileShot(window, "8b-news-last-row");
            await Press(ControllerAction.Down, 400);
            Check(((string)Focused()!.Tag).StartsWith("news-card:" + expectedRows[^1] + ":", StringComparison.Ordinal), "Abajo en la última barra no sale de ella");
            for (var step = 1; step < expectedRows.Length; step++) await Press(ControllerAction.Up, 500);
            Check(ReferenceEquals(Focused(), NewsRows().Rows[0].Cards[0]) && NewsRows().FirstRow == 0, "Arriba vuelve a la primera barra y las barras bajan a su sitio");
            await Press(ControllerAction.Up, 400);
            Check(Equals(Focused()?.Tag, "news-manage"), "Arriba desde la primera barra llega al botón de gestionar fuentes, no a la barra de secciones");
            await Press(ControllerAction.Right, 300);
            Check(Equals(Focused()?.Tag, "news-refresh"), "Derecha en la cabecera pasa al botón de actualizar");
            await Press(ControllerAction.Left, 300);
            await Press(ControllerAction.Down, 400);
            Check(ReferenceEquals(Focused(), NewsRows().Rows[0].Cards[0]), "Abajo desde los botones vuelve al artículo donde estaba el foco");
            Check(HomeRailField<Grid>(window, "_headerOverlayHost").Visibility == Visibility.Collapsed, "Moverse por Noticias no devuelve la barra superior de secciones");

            // The feeds page: the sources followed, the others of the language in use and the official ones; following saves, stopping removes.
            ControllerDescendants(window).OfType<Button>().First(button => (button.Tag as string) == "news-manage").Focus();
            await Press(ControllerAction.Confirm, 800);
            var feedCards = () => ControllerDescendants(window).OfType<Button>().Where(button => (button.Tag as string)?.StartsWith("news-feed:") == true).ToArray();
            Check(HomeRailField<bool>(window, "_newsManaging") && feedCards().Length == NewsFeedCatalog.For(code).Count,
                $"Gestionar fuentes muestra las seguidas y todas las que el idioma en uso ofrece ({feedCards().Length} de {NewsFeedCatalog.For(code).Count})");
            Check(HomeRailField<Grid>(window, "_headerOverlayHost").Visibility == Visibility.Collapsed, "La página de fuentes tampoco muestra la barra superior de secciones");
            SaveTileShot(window, "6-news-feeds");
            var suggested = NewsFeedCatalog.For(code).First(source => source.Group != NewsFeedGroup.Official && !factory.Contains(NewsFeedService.Normalize(source.Url)));
            var official = NewsFeedCatalog.For(code).Where(source => source.Group == NewsFeedGroup.Official).ToArray();
            Check(official.Length >= 4 && official.All(source => feedCards().Any(card => Equals(card.Tag, "news-feed:" + source.Url))),
                "Gestionar fuentes ofrece las fuentes oficiales: PlayStation, Xbox, Nintendo y Steam");
            feedCards().First(card => Equals(card.Tag, "news-feed:" + suggested.Url)).Focus();
            await Press(ControllerAction.Confirm, 1500);
            Check(vm.NewsFeedUrlsText.Contains(suggested.Url, StringComparison.OrdinalIgnoreCase)
                && (await library.Store.GetPreferenceAsync("news.rss.feedUrls"))?.Contains(suggested.Url, StringComparison.OrdinalIgnoreCase) == true,
                $"Seguir {suggested.Name} lo guarda");
            await Press(ControllerAction.Back, 800);
            Check(Screen() == "Noticias" && !HomeRailField<bool>(window, "_newsManaging"), "Volver desde las fuentes regresa a las noticias");
            await WaitUntilAsync(() => Task.FromResult(NewsRowKeys().Contains("feed:" + NewsFeedService.Normalize(suggested.Url))), TimeSpan.FromSeconds(20));
            Check(NewsRowKeys().SequenceEqual([.. expectedRows, "feed:" + NewsFeedService.Normalize(suggested.Url)]), $"Una web recién seguida tiene su barra al final ({string.Join(", ", NewsRowKeys())})");
            Check(Equals(Focused()?.Tag, "news-manage"), "Volver de las fuentes deja el foco en el botón de gestionar");
            await Press(ControllerAction.Confirm, 800);
            feedCards().First(card => Equals(card.Tag, "news-feed:" + suggested.Url)).Focus();
            await Press(ControllerAction.Confirm, 1500);
            Check(!vm.NewsFeedUrlsText.Contains(suggested.Url, StringComparison.OrdinalIgnoreCase), "Dejar de seguir una fuente la quita");
            Check(feedCards().All(card => card.Content is Grid { Children.Count: 2 } layout && layout.Children[0] is Border { Width: 52, Height: 52 }),
                "Cada fuente lleva su logo (o su inicial) a la izquierda de la tarjeta");
            Check(!ControllerDescendants(window).OfType<Button>().Any(button => Equals(button.Tag, "news-feeds-back")), "La página de fuentes ya no tiene el botón de volver a Noticias");

            // An address typed with the keys of the pad and the desk keyboard, shown above the keys while it is typed.
            ControllerDescendants(window).OfType<Button>().First(button => Equals(button.Tag, "news-feed-type")).Focus();
            await Press(ControllerAction.Confirm, 600);
            var feedKeyboard = HomeRailField<FrameworkElement?>(window, "_modal") as ConsoleVirtualKeyboard;
            var addressBox = HomeRailField<TextBox?>(window, "_newsAddressBox");
            Check(feedKeyboard is not null && addressBox is not null && addressBox.IsVisible && addressBox.IsDescendantOf(feedKeyboard) && addressBox.Text == "https://",
                "Pulsar el campo de dirección abre el teclado con la dirección visible sobre las teclas");
            void TypeOnDesk(string text)
            {
                var target = System.Windows.Input.Keyboard.FocusedElement ?? window;
                window.RaiseEvent(new System.Windows.Input.TextCompositionEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    new System.Windows.Input.TextComposition(System.Windows.Input.InputManager.Current, target, text)) { RoutedEvent = System.Windows.Input.TextCompositionManager.PreviewTextInputEvent });
            }
            TypeOnDesk("games.example/custom-rs");
            await Press(ControllerAction.Confirm, 300);   // the key in focus at the start: q
            await Press(ControllerAction.Context, 300);   // erase
            Check(addressBox!.Text == "https://games.example/custom-rs", $"El teclado del escritorio y el del mando escriben y borran en la dirección ({addressBox.Text})");
            TypeOnDesk("s");
            SaveTileShot(window, "6b-news-feed-keyboard");
            await Press(ControllerAction.Menu, 1500);
            const string customFeed = "https://games.example/custom-rss";
            Check(HomeRailField<FrameworkElement?>(window, "_modal") is null && vm.NewsFeedUrlsText.Contains(customFeed, StringComparison.OrdinalIgnoreCase),
                "Añadir desde el teclado sigue la dirección escrita");
            var customCard = feedCards().FirstOrDefault(card => Equals(card.Tag, "news-feed:" + customFeed));
            Check(customCard is not null && System.Windows.Automation.AutomationProperties.GetName(customCard).EndsWith(LocalizationService.TranslateKey("NewsFeedRemove"), StringComparison.Ordinal),
                "Una fuente añadida a mano se puede eliminar");
            customCard!.Focus();
            await Press(ControllerAction.Confirm, 1500);
            Check(!vm.NewsFeedUrlsText.Contains(customFeed, StringComparison.OrdinalIgnoreCase) && feedCards().All(card => !Equals(card.Tag, "news-feed:" + customFeed)),
                "Eliminar una fuente añadida a mano la quita de la lista");
            await Press(ControllerAction.Back, 800);
            Check(NewsRowKeys().SequenceEqual(expectedRows), "Una web que ya no se sigue pierde su barra");
            await Press(ControllerAction.Back, 1200);
            Check(Screen() == "Inicio" && TileTag() == "home-tile:news", "Volver desde las noticias regresa al panel de Noticias");

            // Without feeds the panel offers some to follow, and the page offers to manage them.
            await vm.SetNewsFeedsAsync([]);
            await Reload();
            Tiles().First(item => (string)item.Tag == "home-tile:news").Focus();
            await Task.Delay(700);
            Check(PanelVisible() && Cards().Length == 3, $"Sin fuentes, Noticias propone tres fuentes que seguir ({Cards().Length})");
            SaveTileShot(window, "2b-news-tile-starters");
            await Press(ControllerAction.Confirm, 1200);
            Check(Screen() == "Noticias" && NewsRows().Count == 0 && Equals(Focused()?.Tag, "news-manage"), "Sin fuentes, la página de Noticias ofrece gestionarlas");
            SaveTileShot(window, "8c-news-page-empty");
            await Press(ControllerAction.Back, 1200);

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
            Check(Screen() == "Noticias" && NewsRowKeys().SequenceEqual(["latest", "feed:" + NewsFeedService.Normalize("https://games.example/rss"), "feed:" + NewsFeedService.Normalize("https://indie.example/rss")]),
                $"La página de Noticias muestra las últimas y una barra por cada web seguida ({string.Join(", ", NewsRowKeys())})");
            Check(NewsRows().Rows[0].Cards.Count == 6 && NewsRows().Rows.Skip(1).All(view => view.Cards.Count == 3), "Cada barra tiene una tarjeta por artículo");
            SaveTileShot(window, "8d-news-page-two-feeds");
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
