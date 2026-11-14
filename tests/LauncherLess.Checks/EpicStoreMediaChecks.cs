using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private const string EpicChecksNamespace = "9773aa1aa54f4f7b80e44bef04986cea";
    private const string EpicContentRoot = "https://store-content-ipv4.ak.epicgames.com/api/";

    // Not part of --media: it needs the network. Run it with --epic-store-live to confirm Epic's store pages still work.
    private static async Task RunEpicStoreLiveChecksAsync()
    {
        using var provider = new EpicStoreScreenshotProvider();
        using var http = new HttpClient();
        foreach (var (title, productNamespace) in new[] { ("Fortnite", "fn"), ("Rocket League", "9773aa1aa54f4f7b80e44bef04986cea") })
        {
            var candidates = await provider.FindCandidatesAsync(
                new MediaQueryContext("live-check", 1, null, "Epic", productNamespace, 0), CancellationToken.None);
            Check(candidates.Count > 0, $"Epic publica imágenes de tienda para {title}");
            var path = Path.Combine(Path.GetTempPath(), "LauncherLessChecks-" + Guid.NewGuid().ToString("N") + ".image");
            try
            {
                await File.WriteAllBytesAsync(path, await http.GetByteArrayAsync(candidates[0].SourceUri!));
                var image = MediaImageValidator.Validate(path, CancellationToken.None);
                Check(image.Width >= 1280 && image.Height >= 720,
                    $"La primera imagen de Epic para {title} es una imagen válida de al menos 1280 x 720 ({image.Width} x {image.Height}, {candidates.Count} candidatas)");
            }
            finally { try { File.Delete(path); } catch (IOException) { } }
        }
    }

    private static async Task RunEpicStoreMediaChecksAsync()
    {
        CheckEpicStoreContentParsing();
        await CheckEpicStoreProviderAsync();
        await CheckEpicMediaSourceAsync();
        await CheckEpicGalleryAsync();
        await CheckPromotionalBackgroundsAsync();
        await CheckConsoleLibraryPromotionalBackgroundAsync();
        CheckHeroArtworkCandidates();
        RunCoverSquareCropChecks();
    }

    // The media store only accepts real images of at least 32 x 32 pixels.
    private static byte[] EpicChecksPngBytes()
    {
        var pixels = new byte[40 * 40 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 40; pixels[i + 1] = 120; pixels[i + 2] = 210; pixels[i + 3] = 255; }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(40, 40, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static byte[] EpicStoreJson(string productNamespace, string home, string pagesBefore = "") => Encoding.UTF8.GetBytes(
        $"{{\"namespace\":\"{productNamespace}\",\"pages\":[{pagesBefore}{{\"_slug\":\"home\",\"type\":\"productHome\",\"data\":{home}}}]}}");

    private static string EpicCarousel(params string[] sources) =>
        "{\"carousel\":{\"items\":[" + string.Join(",", sources.Select(source => $"{{\"image\":{{\"src\":\"{source}\"}},\"video\":{{}}}}")) + "]}}";

    private static string EpicIndexJson(params (string Namespace, string Slug)[] entries) =>
        "{" + string.Join(",", entries.Select(entry => $"\"{entry.Namespace}\":\"{entry.Slug}\"")) + "}";

    private static void CheckEpicStoreContentParsing()
    {
        var context = new MediaQueryContext("library-test", 1, 5, "Epic", EpicChecksNamespace, 0);
        var shots = Enumerable.Range(1, 8).Select(index => $"https://cdn2.unrealengine.com/shot-{index}-2560x1440-{index}.jpg").ToArray();
        var addOn = "{\"_slug\":\"extra-pack\",\"type\":\"addon\",\"data\":" + EpicCarousel("https://cdn2.unrealengine.com/addon-1.jpg") + "},";
        var parsed = EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson(EpicChecksNamespace, EpicCarousel(shots), addOn), context);
        Check(parsed.Count == 6 && parsed.Select(candidate => candidate.SourceUri!.AbsoluteUri).SequenceEqual(shots.Take(6))
            && parsed.All(candidate => candidate.Provider == "Epic" && candidate.ExternalProductId == EpicChecksNamespace
                && candidate.Kind == GameMediaKind.PromotionalScreenshot)
            && parsed.Select(candidate => candidate.SortOrder).SequenceEqual(Enumerable.Range(0, 6))
            && parsed.Select(candidate => candidate.ProviderMediaId).Distinct().Count() == 6,
            "Epic interpreta la ficha principal, limita a seis imágenes y no mezcla las de sus complementos");

        var mixed = EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson(EpicChecksNamespace, EpicCarousel(
            "http://cdn2.unrealengine.com/insecure.jpg", "https://evil.test/outside.jpg", "https://cdn2.unrealengine.com/animated.webp",
            "https://cdn2.unrealengine.com/trailer.mp4", "/relative.jpg", "https://cdn2.unrealengine.com/ok.jpg?h=270&resize=1&w=480",
            "https://cdn2.unrealengine.com/ok.jpg")), context);
        Check(mixed.Count == 1 && mixed[0].SourceUri!.AbsoluteUri == "https://cdn2.unrealengine.com/ok.jpg",
            "Epic descarta otros servidores, formatos no admitidos y repetidos, y pide la imagen original sin parámetros de tamaño");

        var layered = "{\"gallery\":{\"galleryImages\":[{\"src\":\"https://cdn2.unrealengine.com/g-1.jpg\"},{\"src\":\"https://cdn2.unrealengine.com/g-2.png\"}]},"
            + "\"carousel\":{\"items\":[{\"image\":{\"src\":\"https://cdn2.unrealengine.com/c-1.jpg\"}},{\"image\":{\"src\":\"https://cdn2.unrealengine.com/g-2.png\"}}]},"
            + "\"hero\":{\"backgroundImageUrl\":\"https://cdn2.unrealengine.com/hero.jpg\"}}";
        Check(EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson(EpicChecksNamespace, layered), context)
                .Select(candidate => candidate.SourceUri!.Segments[^1]).SequenceEqual(new[] { "g-1.jpg", "g-2.png", "c-1.jpg" }),
            "Epic pone la galería de capturas antes que el carrusel y no repite imágenes");
        var heroOnly = EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson(EpicChecksNamespace,
            "{\"hero\":{\"backgroundImageUrl\":\"https://cdn2.unrealengine.com/hero.jpg\"}}"), context);
        Check(heroOnly.Count == 1 && heroOnly[0].SourceUri!.Segments[^1] == "hero.jpg",
            "Epic usa la imagen principal solo cuando la ficha no trae nada más");

        // A game with several modes keeps its gameplay screenshots on the pages of its modes.
        static string Pic(string name) => "https://cdn2.unrealengine.com/" + name;
        var og = "{\"_slug\":\"og\",\"type\":\"experience\",\"data\":" + EpicCarousel(Pic("og-gameplayscreenshot-01-3840x2160-a1.jpg"),
            Pic("og-keyart-2560x1440-a2.jpg"), Pic("og-gameplayscreenshot-02-3840x2160-a3.jpg")) + "},";
        var lego = "{\"_slug\":\"lego\",\"type\":\"experience\",\"data\":" + EpicCarousel(Pic("lego-gameplayscreenshot-01-3840x2160-b1.jpg"),
            Pic("lego-gameplayscreenshot-02-3840x2160-b2.jpg"), Pic("lego-gameplayscreenshot-03-3840x2160-b3.jpg")) + "},";
        var packShot = "{\"_slug\":\"pack\",\"type\":\"addon\",\"data\":" + EpicCarousel(Pic("pack-gameplayscreenshot-01-3840x2160-c1.jpg")) + "},";
        var umbrella = EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson(EpicChecksNamespace,
            EpicCarousel(Pic("home-keyart-logo-2560x1440-d1.jpg"), Pic("home-blade-2560x1440-d2.jpg")), og + lego + packShot), context);
        Check(umbrella.Select(candidate => candidate.SourceUri!.Segments[^1]).SequenceEqual(new[]
            { "og-gameplayscreenshot-01-3840x2160-a1.jpg", "lego-gameplayscreenshot-01-3840x2160-b1.jpg", "og-gameplayscreenshot-02-3840x2160-a3.jpg",
              "lego-gameplayscreenshot-02-3840x2160-b2.jpg", "lego-gameplayscreenshot-03-3840x2160-b3.jpg", "home-keyart-logo-2560x1440-d1.jpg" }),
            "Epic prefiere las capturas de partida de las páginas de los modos, de una en una por modo, antes que el arte de la ficha principal");
        var fewShots = EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson(EpicChecksNamespace, EpicCarousel(Pic("home-blade-2560x1440-d2.jpg")),
            "{\"_slug\":\"og\",\"type\":\"experience\",\"data\":" + EpicCarousel(Pic("og-gameplayscreenshot-01-3840x2160-a1.jpg"),
                Pic("og-logo-gameplayscreenshot-3840x2160-a9.jpg"), Pic("og-keyart-2560x1440-a2.jpg")) + "},"), context);
        Check(fewShots.Select(candidate => candidate.SourceUri!.Segments[^1]).SequenceEqual(new[]
            { "og-gameplayscreenshot-01-3840x2160-a1.jpg", "home-blade-2560x1440-d2.jpg" }),
            "Un modo solo aporta capturas de partida: ni su arte ni una captura con el logo en el nombre se cuelan");

        try
        {
            EpicStoreScreenshotProvider.ParseCandidates(EpicStoreJson("another-product", EpicCarousel("https://cdn2.unrealengine.com/a.jpg")), context);
            throw new Exception("Se aceptó la ficha de otro producto");
        }
        catch (InvalidDataException) { Check(true, "Epic rechaza una ficha que pertenece a otro producto"); }
        var addOnOnly = Encoding.UTF8.GetBytes("{\"namespace\":\"" + EpicChecksNamespace + "\",\"pages\":[{\"_slug\":\"extra-pack\",\"type\":\"addon\",\"data\":"
            + EpicCarousel("https://cdn2.unrealengine.com/addon-1.jpg") + "}]}");
        Check(EpicStoreScreenshotProvider.ParseCandidates(addOnOnly, context).Count == 0
            && EpicStoreScreenshotProvider.ParseCandidates(Encoding.UTF8.GetBytes("{\"pages\":[]}"), context).Count == 0
            && EpicStoreScreenshotProvider.ParseCandidates(Encoding.UTF8.GetBytes("[]"), context).Count == 0,
            "Epic no devuelve nada de fichas incompletas, sin identidad o sin página principal");

        var index = EpicStoreScreenshotProvider.ParseIndex(Encoding.UTF8.GetBytes(
            "{\"" + EpicChecksNamespace + "\":\"rocket-league\",\"fn\":\"fortnite\",\"bad name\":\"x\",\"spaced\":\"Bad Slug\",\"escape\":\"../secret\",\"number\":42}"));
        Check(index.Count == 2 && index["fn"] == "fortnite" && index[EpicChecksNamespace.ToUpperInvariant()] == "rocket-league",
            "El índice de Epic solo conserva espacios de nombres y páginas con identificadores válidos");
        Check(MediaGalleryService.IsPromotionalProvider("Steam") && MediaGalleryService.IsPromotionalProvider("IGDB")
            && MediaGalleryService.IsPromotionalProvider("Epic") && !MediaGalleryService.IsPromotionalProvider("Manual")
            && !MediaGalleryService.IsPromotionalProvider(""),
            "La fila de capturas de Console admite las fuentes oficiales de Steam, Epic e IGDB pero no archivos manuales");
        Check(EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("https://cdn2.unrealengine.com/a.jpg"))
            && EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("https://CDN1.epicgames.com/a.png"))
            && !EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("http://cdn2.unrealengine.com/a.jpg"))
            && !EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("https://cdn2.unrealengine.com:8443/a.jpg"))
            && !EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("https://user@cdn2.unrealengine.com/a.jpg"))
            && !EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("https://cdn2.unrealengine.com.evil.test/a.jpg"))
            && !EpicStoreScreenshotProvider.IsApprovedImageUri(new Uri("https://evil.test/a.jpg")),
            "Solo se aceptan imágenes HTTPS de los servidores de contenido de Epic");
    }

    private static async Task CheckEpicStoreProviderAsync()
    {
        var context = new MediaQueryContext("library-test", 1, 5, "Epic", EpicChecksNamespace, 0);
        var index = EpicIndexJson((EpicChecksNamespace, "example-racer"));
        int indexRequests = 0, contentRequests = 0, otherRequests = 0;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            Check(request.Method == HttpMethod.Get && request.Headers.Authorization is null, "Epic consulta la tienda sin credenciales de cuenta");
            var address = request.RequestUri!.AbsoluteUri;
            if (address == EpicContentRoot + "content/productmapping") { indexRequests++; return Json(index); }
            if (address == EpicContentRoot + "en-US/content/products/example-racer")
            {
                contentRequests++;
                return Json(Encoding.UTF8.GetString(EpicStoreJson(EpicChecksNamespace,
                    EpicCarousel("https://cdn2.unrealengine.com/one.jpg", "https://cdn2.unrealengine.com/two.jpg"))));
            }
            otherRequests++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var provider = new EpicStoreScreenshotProvider(http);
        var first = await provider.FindCandidatesAsync(context, CancellationToken.None);
        var second = await provider.FindCandidatesAsync(context, CancellationToken.None);
        Check(first.Count == 2 && second.Count == 2 && indexRequests == 1 && contentRequests == 2 && otherRequests == 0,
            "Epic localiza la página del juego por su espacio de nombres y reutiliza el índice de productos");

        var contentBefore = contentRequests;
        var unmapped = await provider.FindCandidatesAsync(context with { ExternalProductId = "namespace-without-page" }, CancellationToken.None);
        Check(unmapped.Count == 0 && contentRequests == contentBefore && indexRequests == 1,
            "Un producto sin página de tienda no genera candidatos ni consultas de contenido");
        foreach (var invalid in new[] { context with { Provider = "Steam" }, context with { ExternalProductId = "../secret" }, context with { ExternalProductId = "" } })
        {
            try { await provider.FindCandidatesAsync(invalid, CancellationToken.None); throw new Exception("Se aceptó una consulta de Epic no válida"); }
            catch (InvalidDataException) { }
        }
        Check(indexRequests == 1 && contentRequests == contentBefore,
            "Una consulta de Epic con proveedor o identificador no válido se rechaza antes de abrir la red");

        bool IsIndex(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("productmapping", StringComparison.Ordinal);
        using (var missingHttp = new HttpClient(new FakeHandler((request, _) => IsIndex(request) ? Json(index) : new HttpResponseMessage(HttpStatusCode.NotFound))))
        using (var missing = new EpicStoreScreenshotProvider(missingHttp))
            Check((await missing.FindCandidatesAsync(context, CancellationToken.None)).Count == 0,
                "Una página retirada de la tienda de Epic no se trata como un error");
        using (var downHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))))
        using (var down = new EpicStoreScreenshotProvider(downHttp))
        {
            try { await down.FindCandidatesAsync(context, CancellationToken.None); throw new Exception("Se ignoró un fallo de la tienda de Epic"); }
            catch (HttpRequestException) { Check(true, "Un fallo de red de Epic se comunica como error recuperable"); }
        }

        var badContent = new (string Name, Func<HttpResponseMessage> Respond)[]
        {
            ("que supera el tamaño permitido", () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8 * 1024 * 1024 + 1]) }),
            ("que no es JSON", () => Json("not json")),
            ("de otro producto", () => Json(Encoding.UTF8.GetString(EpicStoreJson("another-product", EpicCarousel("https://cdn2.unrealengine.com/a.jpg"))))),
            ("redirigida a otro servidor", () => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://evil.test/") } })
        };
        foreach (var (name, respond) in badContent)
        {
            using var badHttp = new HttpClient(new FakeHandler((request, _) => IsIndex(request) ? Json(index) : respond()));
            using var bad = new EpicStoreScreenshotProvider(badHttp);
            try { await bad.FindCandidatesAsync(context, CancellationToken.None); throw new Exception("Se aceptó una respuesta de Epic " + name); }
            catch (InvalidDataException) { Check(true, "Epic rechaza una respuesta " + name); }
        }
    }

    private static async Task RejectInvalidOperationAsync(Func<Task> action, string description)
    {
        try { await action(); throw new Exception("No se rechazó: " + description); }
        catch (InvalidOperationException) { Check(true, description); }
    }

    private static async Task CheckEpicMediaSourceAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Example Racer','Windows','','2026-01-01T00:00:00Z'),
              (2,'Two Stores','Windows','','2026-01-01T00:00:00Z'),
              (3,'Retired Only','Windows','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,ProviderNamespace,CatalogItemId,ArtifactId,IsRetired) VALUES
              (1,1,'Epic','app-1','x',0,'ns-one','cat-1','app-1',0),
              (2,2,'Epic','app-2','x',0,'ns-two','cat-2','app-2',0),
              (3,2,'Epic','app-3','x',0,'ns-three','cat-3','app-3',0),
              (4,2,'Steam','570','x',0,NULL,NULL,NULL,0),
              (5,3,'Epic','app-5','x',0,'ns-retired','cat-5','app-5',1);
            """);
        var single = await library.Store.CaptureMediaQueryAsync(1, null, "Epic");
        var scoped = await library.Store.CaptureMediaQueryAsync(1, 1, "Epic");
        Check(single.Provider == "Epic" && single.ExternalProductId == "ns-one" && single.AssociationRevision == EpicStoreScreenshotProvider.RankingVersion
            && single.GameCopyId is null && scoped.GameCopyId == 1,
            "La fuente Epic de un juego sale del espacio de nombres de su copia de Epic confirmada");
        Check((await library.Store.CaptureMediaQueryAsync(2, 3, "Epic")).ExternalProductId == "ns-three",
            "Con varias copias de Epic, la copia elegida decide el producto");
        Check((await library.Store.CaptureMediaQueryAsync(2, null, "Steam")).ExternalProductId == "570",
            "La fuente Steam de un juego con copias de varias tiendas no cambia");
        await RejectInvalidOperationAsync(() => library.Store.CaptureMediaQueryAsync(2, null, "Epic"),
            "Dos productos de Epic sin copia elegida no se adivinan");
        await RejectInvalidOperationAsync(() => library.Store.CaptureMediaQueryAsync(2, 4, "Epic"),
            "Una copia de Steam no confirma la fuente de Epic");
        await RejectInvalidOperationAsync(() => library.Store.CaptureMediaQueryAsync(3, null, "Epic"),
            "Una copia de Epic retirada no confirma la fuente");
        await RejectInvalidOperationAsync(() => library.Store.CaptureMediaQueryAsync(3, 5, "Epic"),
            "Una copia de Epic retirada no se acepta aunque se elija expresamente");
    }

    private sealed class EpicRequestCounters { public int Index, Content, Download, Unexpected, TitleSearch; }

    private sealed class EpicGalleryScenario : IAsyncDisposable
    {
        private readonly List<HttpClient> _clients = [];
        public TemporaryLibrary Library { get; } = new();
        public MediaWorkQueue Jobs { get; private set; } = null!;
        public MediaGalleryService Gallery { get; private set; } = null!;
        public Game Game { get; private set; } = null!;
        public EpicRequestCounters Counters { get; } = new();

        public static async Task<EpicGalleryScenario> CreateAsync(string productNamespace,
            Func<HttpRequestMessage, EpicRequestCounters, HttpResponseMessage> epicResponder)
        {
            var scenario = new EpicGalleryScenario();
            var counters = scenario.Counters;
            var store = scenario.Library.Store;
            await store.InitializeAsync();
            await scenario.Library.SqlAsync($"""
                INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Example Racer','Windows','','2026-01-01T00:00:00Z');
                INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,ProviderNamespace,CatalogItemId,ArtifactId)
                  VALUES(1,1,'Epic','example-app','x',0,'{productNamespace}','example-catalog','example-app');
                """);
            var policy = new MediaPolicyService(store);
            await policy.SetCategoryAsync(MediaContentCategory.Images, new MediaContentPolicy(MediaNetworkMode.OnSelection, false, true));
            scenario.Jobs = new MediaWorkQueue(policy);
            HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
            {
                var client = new HttpClient(new FakeHandler((request, _) => respond(request)));
                scenario._clients.Add(client);
                return client;
            }
            HttpResponseMessage Unexpected(HttpRequestMessage _) { counters.Unexpected++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }
            var png = EpicChecksPngBytes();
            scenario.Gallery = new MediaGalleryService(store, policy, scenario.Jobs,
                new SteamStoreScreenshotProvider(Client(Unexpected)),
                new IgdbMetadataProvider(new IgdbCredentialStore(store), Client(Unexpected)),
                new EpicStoreScreenshotProvider(Client(request => epicResponder(request, counters))),
                (_, _) => { counters.TitleSearch++; return Task.FromResult<uint?>(null); },
                () => new FakeHandler((request, _) =>
                {
                    counters.Download++;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent([.. png, .. Encoding.UTF8.GetBytes(request.RequestUri!.AbsolutePath)]) };
                }));
            scenario.Game = (await store.GetGamesAsync("", "all", "Todas las colecciones")).Single();
            return scenario;
        }

        public async ValueTask DisposeAsync()
        {
            Gallery.Dispose();
            await Jobs.DisposeAsync();
            foreach (var client in _clients) client.Dispose();
            Library.Dispose();
        }
    }

    private static async Task CheckEpicGalleryAsync()
    {
        HttpResponseMessage StoreResponder(HttpRequestMessage request, EpicRequestCounters counters, string mappedNamespace)
        {
            var address = request.RequestUri!.AbsoluteUri;
            if (address == EpicContentRoot + "content/productmapping") { counters.Index++; return Json(EpicIndexJson((mappedNamespace, "example-racer"))); }
            if (address == EpicContentRoot + "en-US/content/products/example-racer")
            {
                counters.Content++;
                return Json(Encoding.UTF8.GetString(EpicStoreJson(mappedNamespace, EpicCarousel(
                    "https://cdn2.unrealengine.com/racer-1.jpg", "https://cdn2.unrealengine.com/racer-2.jpg", "https://cdn2.unrealengine.com/racer-3.png"))));
            }
            counters.Unexpected++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        await using (var success = await EpicGalleryScenario.CreateAsync(EpicChecksNamespace,
            (request, state) => StoreResponder(request, state, EpicChecksNamespace)))
        {
            var copy = success.Game.Copies.Single();
            var counters = success.Counters;
            var loaded = await success.Gallery.LoadAsync(success.Game, copy, MediaRequestTrigger.Selection, includeEpicStore: true);
            Check(loaded.State == MediaGalleryLoadState.Ready && loaded.Entries.Count == 3
                && loaded.Entries.All(entry => entry.Link.Provider == "Epic" && entry.Link.ExternalProductId == EpicChecksNamespace
                    && entry.Link.GameCopyId == copy.Id && entry.Asset.Kind == GameMediaKind.PromotionalScreenshot
                    && entry.Asset.Availability == MediaAvailability.LocalReady)
                && counters.Index == 1 && counters.Content == 1 && counters.Download == 3 && counters.TitleSearch == 1 && counters.Unexpected == 0,
                "Un juego de Epic obtiene sus imágenes de la tienda de Epic sin pasar por Steam ni IGDB");

            var again = await success.Gallery.LoadAsync(success.Game, copy, MediaRequestTrigger.Selection, includeEpicStore: true);
            Check(again.State == MediaGalleryLoadState.Ready && again.Entries.Count == 3
                && counters.Content == 1 && counters.Download == 3 && counters.TitleSearch == 1,
                "Las imágenes de Epic guardadas se muestran sin repetir consultas ni descargas");
            var refreshed = await success.Gallery.LoadAsync(success.Game, copy, MediaRequestTrigger.Manual, includeEpicStore: true);
            Check(refreshed.Entries.Count == 3 && counters.Content == 2 && counters.Index == 1 && counters.Download == 3,
                "Actualizar a mano consulta de nuevo la tienda de Epic sin duplicar las imágenes ya guardadas");
        }

        await using (var unmapped = await EpicGalleryScenario.CreateAsync("unmapped-namespace",
            (request, state) => StoreResponder(request, state, EpicChecksNamespace)))
        {
            var counters = unmapped.Counters;
            var result = await unmapped.Gallery.LoadAsync(unmapped.Game, unmapped.Game.Copies.Single(), MediaRequestTrigger.Selection, includeEpicStore: true);
            Check(result.State == MediaGalleryLoadState.Empty && result.Entries.Count == 0
                && counters.Index == 1 && counters.Content == 0 && counters.Download == 0 && counters.Unexpected == 0,
                "Un juego de Epic sin página de tienda queda vacío sin presentarse como un error");
        }

        await using (var failing = await EpicGalleryScenario.CreateAsync(EpicChecksNamespace,
            (_, state) => { state.Index++; return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }))
        {
            var result = await failing.Gallery.LoadAsync(failing.Game, failing.Game.Copies.Single(), MediaRequestTrigger.Selection, includeEpicStore: true);
            Check(result.State == MediaGalleryLoadState.RecoverableError && result.Entries.Count == 0
                && failing.Counters.Index == 1 && failing.Counters.Download == 0,
                "Un fallo de la tienda de Epic se comunica como error recuperable sin guardar nada");
        }

        // Only Console asks for Epic's store images: the desktop gallery behaves exactly as before.
        await using (var desktop = await EpicGalleryScenario.CreateAsync(EpicChecksNamespace,
            (request, state) => StoreResponder(request, state, EpicChecksNamespace)))
        {
            var counters = desktop.Counters;
            var result = await desktop.Gallery.LoadAsync(desktop.Game, desktop.Game.Copies.Single(), MediaRequestTrigger.Selection);
            Check(result.State == MediaGalleryLoadState.NoConfirmedSource && result.Entries.Count == 0
                && counters.Index == 0 && counters.Content == 0 && counters.Download == 0 && counters.Unexpected == 0,
                "Sin pedirlo, la galería no consulta la tienda de Epic: solo Console recibe sus imágenes");
        }
    }

    private static async Task<MediaAsset> SavePromotionalAsync(TemporaryLibrary library, MediaFileStore storage, long gameId,
        string provider, int order, byte variant)
    {
        var path = Path.Combine(library.Root, $"promotional-{variant}.png");
        await File.WriteAllBytesAsync(path, [.. EpicChecksPngBytes(), variant]);
        var asset = await storage.ImportLocalAsync(path, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        var context = await library.Store.CaptureMediaQueryAsync(gameId, null, provider);
        await library.Store.SaveMediaAsync(context, asset,
            new MediaCandidate(GameMediaKind.PromotionalScreenshot, provider, context.ExternalProductId, "media-" + variant, null, order), false);
        return asset;
    }

    private static async Task CheckPromotionalBackgroundsAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Epic Game','Windows','','2026-01-01T00:00:00Z'),(2,'Steam Game','Windows','','2026-01-01T00:00:00Z'),
              (3,'Manual Only','Windows','','2026-01-01T00:00:00Z'),(4,'Missing File','Windows','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,ProviderNamespace,CatalogItemId,ArtifactId) VALUES
              (1,1,'Epic','app-1','x',0,'ns-bg','cat-1','app-1'),(2,2,'Steam','570','x',0,NULL,NULL,NULL),
              (3,3,'Equipo','local-3','x',0,NULL,NULL,NULL),(4,4,'Epic','app-4','x',0,'ns-gone','cat-4','app-4');
            """);
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        // saved in the opposite order on purpose: the provider's own order decides, not the order the pictures arrived in
        var third = await SavePromotionalAsync(library, storage, 1, "Epic", 2, 1);
        var first = await SavePromotionalAsync(library, storage, 1, "Epic", 0, 2);
        await SavePromotionalAsync(library, storage, 1, "Epic", 1, 3);
        var steam = await SavePromotionalAsync(library, storage, 2, "Steam", 0, 4);
        await library.Store.SetMediaSourceAsync(3, "Manual", "local-files");
        var manualContext = await library.Store.CaptureMediaQueryAsync(3, null, "Manual");
        var manualPath = Path.Combine(library.Root, "manual.png");
        await File.WriteAllBytesAsync(manualPath, [.. EpicChecksPngBytes(), 9]);
        var manualAsset = await storage.ImportLocalAsync(manualPath, GameMediaKind.PromotionalScreenshot, MediaStorageKind.Managed);
        await library.Store.SaveMediaAsync(manualContext, manualAsset,
            new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Manual", manualContext.ExternalProductId, null, null, 0), true);
        var gone = await SavePromotionalAsync(library, storage, 4, "Epic", 0, 5);
        var kept = await SavePromotionalAsync(library, storage, 4, "Epic", 1, 6);
        File.Delete(gone.LocalPath!);

        var paths = await library.Store.GetPromotionalBackgroundPathsAsync();
        Check(paths.Count == 3 && paths[1] == first.LocalPath && paths[2] == steam.LocalPath && paths[4] == kept.LocalPath && !paths.ContainsKey(3),
            "El fondo de cada juego es su primera imagen oficial en el orden del proveedor; no cuentan los archivos manuales ni los que faltan en disco");

        // a picture the user pinned goes first, and Epic's pictures stored under an older ranking are forgotten once
        await library.SqlAsync("UPDATE GameMediaLinks SET AssociationRevision=0 WHERE GameId=1 AND SortOrder IN (0,2); UPDATE GameMediaLinks SET IsPinned=1 WHERE GameId=1 AND SortOrder=2;");
        await library.Store.ForgetOutdatedEpicMediaAsync();
        var afterForgetting = await library.Store.GetPromotionalBackgroundPathsAsync();
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1") == 2
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND SortOrder=0") == 0
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=2") == 1
            && afterForgetting[1] == third.LocalPath
            && await library.Store.GetPreferenceAsync("media.epicRankingVersion") == EpicStoreScreenshotProvider.RankingVersion.ToString(),
            "Las imágenes de Epic guardadas con una ordenación anterior se olvidan, salvo las fijadas por la persona, que van primero");
        await library.SqlAsync("UPDATE GameMediaLinks SET AssociationRevision=0 WHERE GameId=1 AND SortOrder=1;");
        await library.Store.ForgetOutdatedEpicMediaAsync();
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1 AND SortOrder=1") == 1,
            "El olvido de las imágenes de Epic antiguas se hace una sola vez");
    }

    private static async Task CheckConsoleLibraryPromotionalBackgroundAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Epic Game','Windows','','2026-01-01T00:00:00Z'),(2,'No Pictures','Windows','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,ProviderNamespace,CatalogItemId,ArtifactId) VALUES
              (1,1,'Epic','app-1','x',0,'ns-load','cat-1','app-1'),(2,2,'Equipo','local-2','x',0,NULL,NULL,NULL);
            """);
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        await SavePromotionalAsync(library, storage, 1, "Epic", 0, 1);
        var current = await SavePromotionalAsync(library, storage, 1, "Epic", 1, 2);
        await library.SqlAsync("UPDATE GameMediaLinks SET AssociationRevision=0 WHERE SortOrder=0;");
        var games = await new ControllerLibraryService(library.Store).LoadAsync(false, new ControllerFilter("all", "All"), compatibleOnly: false);
        Check(games.Single(game => game.Id == 1).PromotionalBackgroundPath == current.LocalPath
            && games.Single(game => game.Id == 2).PromotionalBackgroundPath is null
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameMediaLinks WHERE GameId=1") == 1,
            "Console carga cada juego con su imagen promocional como fondo y olvida antes las de Epic guardadas con una ordenación anterior");
    }

    private static void CheckHeroArtworkCandidates()
    {
        const string catalogArt = "https://cdn2.unrealengine.com/catalog-art.jpg";
        const string promotional = @"C:\media\promo.png";
        const string chosen = @"C:\media\chosen.png";
        var epicCopy = new GameCopy(1, 1, "Epic", "app", "x", "", "", 0, null, ProviderNamespace: "ns", BackgroundUrl: catalogArt);
        var game = new Game(1, "Epic Game", "Windows", "", "", "", null, "", false, false, 0, null, "", [epicCopy]) { PromotionalBackgroundPath = promotional };
        Check(game.HeroArtworkCandidates.SequenceEqual(new[] { promotional, catalogArt }),
            "Un juego de Epic usa su imagen promocional como fondo antes que el arte del catálogo");
        Check((game with { MetadataBackgroundPath = chosen }).HeroArtworkCandidates.SequenceEqual(new[] { chosen, promotional, catalogArt }),
            "El fondo elegido por la persona va antes que la imagen promocional");
        var steamIdentity = (game with { MediaSteamAppId = "570" }).HeroArtworkCandidates.ToArray();
        Check(!steamIdentity.Contains(promotional) && steamIdentity[0] == catalogArt,
            "Un juego con identidad de Steam conserva el héroe de Steam y no usa la imagen promocional");
        Check((game with { PromotionalBackgroundPath = null }).HeroArtworkCandidates.SequenceEqual(new[] { catalogArt }),
            "Sin imagen promocional el fondo sigue siendo el del catálogo");
    }
}
