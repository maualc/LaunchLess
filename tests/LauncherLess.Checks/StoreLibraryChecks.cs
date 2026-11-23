using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.AccountLibraries;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.Metadata;
using System.Net.Http.Headers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    // EA, Ubisoft and Battle.net account libraries and Battle.net installations, with synthetic answers only.
    private static async Task RunStoreLibraryChecksAsync()
    {
        CheckBattleNetCatalog();
        CheckBattleNetProductDatabase();
        await CheckEaAccountClientAsync();
        await CheckUbisoftAccountClientAsync();
        await CheckBattleNetAccountClientAsync();
        await CheckStoreLibraryImportAsync();
        await CheckBattleNetArtworkAsync();
        await CheckImportedSteamMediaAsync();
        await CheckGogArtworkFallbackAsync();
        CheckBattleNetLogo();
    }

    private static async Task CheckImportedSteamMediaAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.ApplyAccountLibraryAsync(new("Ubisoft", "test-account", "Test", [
            new("uplay:123", "Imported PC Game", "uplay://launch/123/0")
        ]));
        var game = (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single();
        var copy = game.Copies.Single();
        var image = Path.Combine(library.Root, "imported-capture.png");
        await WritePngAsync(image);
        var bytes = await File.ReadAllBytesAsync(image);
        var titleSearches = 0;
        var policy = new MediaPolicyService(library.Store);
        await using var jobs = new MediaWorkQueue(policy);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("""
            {"123":{"success":true,"data":{
                "screenshots":[{"id":0,"path_full":"https://shared.akamai.steamstatic.com/game.png"}],
                "movies":[{"id":1,"dash_h264":"https://video.akamai.steamstatic.com/store_trailers/123/456/0123456789abcdef0123456789abcdef01234567/789/dash_h264.mpd"}]
            }}}
            """)));
        using var trailers = new SteamStoreTrailerProvider(steamHttp);
        using var gallery = new MediaGalleryService(library.Store, policy, jobs,
            new SteamStoreScreenshotProvider(steamHttp), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store)),
            null, (title, _) =>
            {
                titleSearches++;
                return Task.FromResult<uint?>(title == game.Title ? 123u : null);
            },
            () => new FakeHandler((request, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
            }));
        await gallery.AddLocalFilesAsync(game.Id, [image]);
        Check(game.ArtworkSource is null && await gallery.ResolveSteamArtworkAsync(game, copy, default) == "123",
            "Artwork lookup finds a Steam match for an imported Ubisoft game without a cover");

        var loaded = await gallery.LoadAsync(game, copy, MediaRequestTrigger.Selection, preferSteam: true);
        var reloaded = (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single();
        Check(loaded.Entries.Any(entry => entry.Link.Provider == "Steam" && entry.Link.GameCopyId is null)
            && loaded.Entries.Any(entry => entry.Link.Provider == "Manual")
            && reloaded.ArtworkSource?.Contains("/123/", StringComparison.Ordinal) == true
            && reloaded.Copies.Single().Store == "Ubisoft" && titleSearches == 1,
            "Desktop loads Steam screenshots alongside existing files and reuses the match for the cover");

        var catalog = new MediaCatalogService(library.Store, policy, jobs);
        var context = await catalog.CaptureQueryAsync(game.Id, null, "Steam");
        var candidates = await catalog.FindCandidatesAsync(context, trailers, GameMediaKind.Trailer, MediaRequestTrigger.Manual);
        Check(candidates.Single().ExternalProductId == "123", "Steam trailers use the imported game's catalog association");
    }

    private static async Task CheckGogArtworkFallbackAsync()
    {
        const string brokenGogUrl = "https://images-2.gog-statics.com/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string boxArtUrl = "https://images.gog-statics.com/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.jpg";
        const string backgroundUrl = "https://images.gog-statics.com/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.jpg";

        static HttpResponseMessage GogJson(HttpRequestMessage request, string body)
        {
            var response = Json(body);
            response.RequestMessage = request;
            return response;
        }

        using (var validHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            Check(request.RequestUri!.AbsoluteUri == "https://api.gog.com/v2/games/1440163901",
                "GogArtworkClient consulta el catálogo público de GOG por id numérico");
            return GogJson(request, $$"""{"_links":{"boxArtImage":{"href":"{{boxArtUrl}}"},"backgroundImage":{"href":"{{backgroundUrl}}"} } }""");
        })))
        {
            var artwork = await new GogArtworkClient(validHttp).FetchArtworkAsync("1440163901");
            Check(artwork is { CoverUrl: boxArtUrl, BackgroundUrl: backgroundUrl },
                "GogArtworkClient lee boxArtImage y backgroundImage válidos de gog-statics.com");
        }

        using (var untrustedHttp = new HttpClient(new FakeHandler((request, _) =>
            GogJson(request, $$"""{"_links":{"boxArtImage":{"href":"https://attacker.example/cover.jpg"},"backgroundImage":{"href":"{{brokenGogUrl}}"} } }"""))))
        {
            var artwork = await new GogArtworkClient(untrustedHttp).FetchArtworkAsync("1440163901");
            Check(artwork is null, "GogArtworkClient descarta dominios ajenos y enlaces sin extensión");
        }

        using (var redirectHttp = new HttpClient(new FakeHandler((request, _) => new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = request })))
        {
            try
            {
                await new GogArtworkClient(redirectHttp).FetchArtworkAsync("1440163901");
                Check(false, "GogArtworkClient no debe aceptar redirecciones");
            }
            catch (InvalidDataException)
            {
                Check(true, "GogArtworkClient rechaza redirecciones inesperadas");
            }
        }

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.ApplyAccountLibraryAsync(new("GOG", "42", "GOG account", [
            new("1001", "Steam Matched GOG Game", "goggalaxy://openGameView/1001"),
            new("1002", "GOG Exclusive Classic", "goggalaxy://openGameView/1002")
        ]));
        // Simulate legacy rows persisted before extensionless GOG URLs were filtered out.
        await library.SqlAsync($"UPDATE GameCopies SET CoverUrl='{brokenGogUrl}' WHERE Store='GOG';");

        var initialGames = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        var matchedGame = initialGames.Single(g => g.Title == "Steam Matched GOG Game");
        var exclusiveGame = initialGames.Single(g => g.Title == "GOG Exclusive Classic");
        Check(matchedGame.ArtworkSource is null && exclusiveGame.ArtworkSource is null,
            "Las URLs antiguas de GOG sin extensión se ignoran y no bloquean la resolución de carátulas");

        var policy = new MediaPolicyService(library.Store);
        await using var jobs = new MediaWorkQueue(policy);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var gallery = new MediaGalleryService(library.Store, policy, jobs,
            new SteamStoreScreenshotProvider(steamHttp), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store)),
            null,
            (title, _) => Task.FromResult<uint?>(title == matchedGame.Title ? 214510u : null),
            null,
            (externalId, _) => Task.FromResult<GogProductArtwork?>(externalId == "1002"
                ? new GogProductArtwork(boxArtUrl, backgroundUrl) : null));

        Check(await gallery.ResolveSteamArtworkAsync(matchedGame, matchedGame.Copies.Single(), default) == "214510",
            "Un juego de GOG con CoverUrl roto resuelve su carátula en Steam");
        Check(await gallery.ResolveSteamArtworkAsync(exclusiveGame, exclusiveGame.Copies.Single(), default) is null
            && await gallery.ResolveGogArtworkAsync(exclusiveGame.Copies.Single(), default) == boxArtUrl,
            "Cuando Steam no tiene coincidencia, GOG obtiene y guarda boxArtImage desde su catálogo");

        var reloaded = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        var reloadedMatched = reloaded.Single(g => g.Id == matchedGame.Id);
        var reloadedExclusive = reloaded.Single(g => g.Id == exclusiveGame.Id);
        Check(reloadedMatched.ArtworkSource == GameArtworkResolver.ForSteamApp("214510", "library_600x900.jpg")
            && reloadedMatched.ArtworkCandidates.Contains(GameArtworkResolver.ForSteamApp("214510", "header.jpg")!),
            "Un juego de GOG enlazado a Steam prioriza library_600x900.jpg y ofrece header.jpg como respaldo");
        Check(reloadedExclusive.ArtworkSource == boxArtUrl && reloadedExclusive.HeroArtworkSource == backgroundUrl,
            "Un juego de GOG sin coincidencia en Steam muestra su boxArtImage y fondo oficiales");
    }

    private static async Task CheckBattleNetArtworkAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.ApplyAccountLibraryAsync(new("BattleNet", "test-account", "Test", [
            new("bnet:D3", "Diablo III", "battlenet://D3"),
            new("bnet-title:999", "New PC Game", "battlenet://")
        ]));
        var games = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        var diablo = games.Single(game => game.Title == "Diablo III");
        var newGame = games.Single(game => game.Title == "New PC Game");
        Check(diablo.Copies.Single().CoverUrl is null && diablo.ArtworkSource is not null
            && diablo.HeroArtworkSource is not null && diablo.LogoSource is not null,
            "Battle.net muestra recursos en copias sin imágenes guardadas");
        Check((diablo with { CoverPath = "custom-cover.png" }).ArtworkSource == "custom-cover.png"
            && BattleNetCatalog.Products.All(product => BattleNetArtwork.Find(product.ExternalId) is not null)
            && BattleNetArtwork.Find("bnet:AUKS")?.Cover != BattleNetArtwork.Find("bnet:PNTA")?.Cover,
            "Battle.net respeta la carátula personalizada y distingue las ediciones");

        var image = Path.Combine(library.Root, "capture.png");
        await WritePngAsync(image);
        var bytes = await File.ReadAllBytesAsync(image);
        var policy = new MediaPolicyService(library.Store);
        await using var jobs = new MediaWorkQueue(policy);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("""
            {"123":{"success":true,"data":{"screenshots":[{"id":0,"path_full":"https://shared.akamai.steamstatic.com/game.png"}]}}}
            """)));
        using var gallery = new MediaGalleryService(library.Store, policy, jobs,
            new SteamStoreScreenshotProvider(steamHttp), new IgdbMetadataProvider(new IgdbCredentialStore(library.Store)),
            null, (title, _) => Task.FromResult<uint?>(title == "New PC Game" ? 123u : null),
            () => new FakeHandler((request, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
            }));
        var official = await gallery.LoadAsync(diablo, diablo.Copies.Single(), MediaRequestTrigger.Selection);
        Check(official.Entries.Count > 0 && official.Entries.All(entry => entry.Link.Provider == "BattleNet"
            && entry.Link.GameCopyId == diablo.Copies.Single().Id && File.Exists(entry.Asset.LocalPath)),
            "La galería guarda medios de Battle.net tras una búsqueda de Steam sin coincidencias");
        var steam = await gallery.LoadAsync(newGame, newGame.Copies.Single(), MediaRequestTrigger.Selection);
        var reloaded = (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single(game => game.Id == newGame.Id);
        Check(steam.Entries.Single().Link.Provider == "Steam" && reloaded.MediaSteamAppId == "123"
            && reloaded.ArtworkSource?.Contains("/123/", StringComparison.Ordinal) == true
            && reloaded.Copies.Single().Store == "BattleNet",
            "Una coincidencia exacta en Steam sirve para la galería y la carátula de la copia de Battle.net");
    }

    private static void CheckBattleNetCatalog()
    {
        Check(BattleNetCatalog.FindByUid("w1r")?.Code == "W1R" && BattleNetCatalog.FindByUid("w1")?.Code == "W1"
            && BattleNetCatalog.FindByUid("fenris")?.Code == "Fen" && BattleNetCatalog.FindByUid("battle.net") is null,
            "Battle.net reconoce el uid más largo y no confunde el cliente con un juego");
        Check(BattleNetCatalog.FindByTitleId(1096108883, "Call of Duty®: Modern Warfare® III")?.Code == "PNTA"
            && BattleNetCatalog.FindByTitleId(1096108883, "Call of Duty") is null
            && BattleNetCatalog.FindByTitleId(5730135, "World of Warcraft")?.Code == "WoW",
            "Un id de título compartido solo se resuelve con el nombre de la cuenta");
        Check(BattleNetInstalledGameScanner.IsExcludedUid("wow_ptr") && BattleNetInstalledGameScanner.IsExcludedUid("wow_classic")
            && !BattleNetInstalledGameScanner.IsExcludedUid("hs_beta") && !BattleNetInstalledGameScanner.IsExcludedUid("wow"),
            "Battle.net excluye las versiones de prueba sin descartar Hearthstone");

        var root = Path.Combine(Path.GetTempPath(), "LauncherLessChecks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "World of Warcraft")).FullName;
            var client = Path.Combine(root, "Battle.net.exe");
            File.WriteAllText(client, "fixture");
            var entry = new InstalledStoreScanner.InstalledApplicationEntry("World of Warcraft", "Blizzard Entertainment", "World of Warcraft", game,
                "\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=wow --displayname=\"World of Warcraft\"", "");
            var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var import = BattleNetInstalledGameScanner.Parse(entry, client, none);
            Check(import is { Store: "BattleNet", ExternalId: "bnet:WoW", Name: "World of Warcraft" } && import.LaunchTarget == client
                && import.Arguments == "--exec=\"launch WoW\"" && import.WorkingDirectory == game,
                "Una instalación de Battle.net se abre con el cliente y conserva su carpeta");
            Check(BattleNetInstalledGameScanner.Parse(entry with { UninstallString = entry.UninstallString.Replace("--uid=wow", "--uid=wow_ptr") }, client, none) is null
                && BattleNetInstalledGameScanner.Parse(entry, null, none) is null
                && BattleNetInstalledGameScanner.Parse(entry, client, InstalledStoreScanner.NormalizeInstallDirectories([game])) is null,
                "Battle.net descarta pruebas, la falta de cliente y carpetas de otras tiendas");
            var classicRoot = Directory.CreateDirectory(Path.Combine(root, "Warcraft III")).FullName;
            File.WriteAllText(Path.Combine(classicRoot, "Warcraft III.exe"), "fixture");
            var classic = BattleNetInstalledGameScanner.Parse(new("Warcraft III", "Blizzard Entertainment", "Warcraft III", classicRoot, "", ""), client, none);
            Check(classic is { ExternalId: "bnet:W3C", Arguments: "" } && classic.LaunchTarget.EndsWith("Warcraft III.exe", StringComparison.Ordinal),
                "Un clásico de Blizzard se inicia con su propio ejecutable");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static void CheckBattleNetProductDatabase()
    {
        static byte[] Field(int number, byte[] value) => [.. Varint((ulong)(number << 3 | 2)), .. Varint((ulong)value.Length), .. value];
        static byte[] Text(int number, string value) => Field(number, Encoding.UTF8.GetBytes(value));
        static byte[] Varint(ulong value)
        {
            var bytes = new List<byte>();
            do { var current = (byte)(value & 0x7F); value >>= 7; bytes.Add(value > 0 ? (byte)(current | 0x80) : current); } while (value > 0);
            return bytes.ToArray();
        }
        var root = Path.Combine(Path.GetTempPath(), "LauncherLessChecks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(root, "Diablo IV")).FullName;
            byte[] install = [.. Text(1, "fenris"), .. Text(2, "Fen"), .. Field(3, [.. Text(1, game), .. Text(2, "enUS")]), 0x20, 0x01];
            byte[] agent = [.. Text(1, "battle.net"), .. Text(2, "bna"), .. Field(3, Text(1, root))];
            byte[] database = [.. Field(1, install), .. Field(1, agent), .. Field(2, Text(1, "ignored"))];
            var parsed = BattleNetInstalledGameScanner.ParseProductDatabase(database);
            Check(parsed.Count == 2 && parsed[0] == new BattleNetInstalledGameScanner.ProductInstall("fenris", "Fen", game),
                "La base de productos de Battle.net se lee con su uid, código y carpeta");
            Check(BattleNetInstalledGameScanner.ParseProductDatabase([0x0A, 0xFF, 0x01]).Count == 0
                && BattleNetInstalledGameScanner.ParseProductDatabase([0x0A, 0x05, 0x01]).Count == 0,
                "Una base de productos dañada no produce instalaciones");
            var path = Path.Combine(root, "product.db");
            File.WriteAllBytes(path, database);
            var client = Path.Combine(root, "Battle.net.exe");
            File.WriteAllText(client, "fixture");
            var games = BattleNetInstalledGameScanner.ReadProductDatabase(path, client, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            Check(games.Count == 1 && games[0].ExternalId == "bnet:Fen" && games[0].WorkingDirectory == game,
                "La base de productos solo aporta juegos del catálogo, nunca componentes del cliente");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static async Task CheckEaAccountClientAsync()
    {
        static string Item(string offer, string title, string slug, string gameType = "BASE_GAME", string methods = "\"PURCHASE\"", string trial = "null", string userTrial = "null", string status = "ACTIVE") =>
            $$$$$"""{"originOfferId":"{{{{{offer}}}}}","status":"ACTIVE","product":{"id":"p-{{{{{offer}}}}}","name":"{{{{{title}}}}} Edition","gameSlug":"{{{{{slug}}}}}-edition","trialDetails":{{{{{trial}}}}},"baseItem":{"title":"{{{{{title}}}}}","baseGameSlug":"{{{{{slug}}}}}","gameType":"{{{{{gameType}}}}}"},"gameProductUser":{"ownershipMethods":[{{{{{methods}}}}}],"status":"{{{{{status}}}}}","gameProductUserTrial":{{{{{userTrial}}}}}}}}""";
        var pages = new[]
        {
            $$$$$"""{"data":{"me":{"pd":"1001","ownedGameProducts":{"next":"100","totalCount":7,"items":[{{{{{Item("OFB-1", "Owned Game", "owned")}}}}},{{{{{Item("OFB-2", "Owned Game", "owned")}}}}},{{{{{Item("OFB-3", "Expansion", "expansion", "EXPANSION")}}}}},{{{{{Item("OFB-4", "EA Play Game", "vault", methods: "\"VAULT\"")}}}}}]}}}}""",
            $$$$$"""{"data":{"me":{"pd":"1001","ownedGameProducts":{"next":null,"totalCount":7,"items":[{{{{{Item("OFB-5", "Trial Game", "trial", trial: "{\"trialType\":\"PLAY_FIRST_TRIAL\"}")}}}}},{{{{{Item("OFB-6", "Disabled Game", "disabled", status: "DISABLED")}}}}},{{{{{Item("OFB-7", "Bought And Vault", "both", methods: "\"VAULT\",\"PURCHASE\"")}}}}}]}}}}"""
        };
        var queries = new List<JsonDocument>();
        using var http = new HttpClient(new FakeHandler((request, number) =>
        {
            if (request.RequestUri!.Host == "accounts.ea.com")
            {
                Check(request.RequestUri.Query.Contains("client_id=ORIGIN_JS_SDK", StringComparison.Ordinal) && request.Method == HttpMethod.Get,
                    "EA obtiene el acceso con la sesión web y sin contraseñas");
                return Json("""{"access_token":"synthetic-token","token_type":"Bearer","expires_in":3600}""");
            }
            Check(request.RequestUri.AbsoluteUri == EaAccountClient.ServiceUrl && request.Headers.Authorization?.Parameter == "synthetic-token",
                "EA consulta su servicio de biblioteca con el acceso de la cuenta");
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            queries.Add(body);
            if (body.RootElement.GetProperty("query").GetString()!.Contains("GetUserPlayer", StringComparison.Ordinal))
                return Json("""{"data":{"me":{"pd":"1001","player":{"pd":"1001","displayName":"EA Tester"}}}}""");
            var next = body.RootElement.GetProperty("variables").GetProperty("next").GetString();
            return Json(next == "0" ? pages[0] : pages[1]);
        }));
        var snapshot = await new EaAccountClient(http).ReadAsync(default);
        var ids = snapshot.Games.Select(game => game.Id).Order().ToArray();
        Check(snapshot is { Provider: "EA", AccountId: "1001", DisplayName: "EA Tester" } && ids.SequenceEqual(["ea-game:both", "ea-game:owned"]),
            "EA importa juegos base comprados y deja fuera ediciones repetidas, expansiones, EA Play, pruebas y licencias desactivadas");
        var owned = snapshot.Games.Single(game => game.Id == "ea-game:owned");
        Check(owned.Title == "Owned Game" && owned.LaunchUri == "origin2://game/launch?offerIds=OFB-1&autoDownload=1",
            "Un juego de EA se abre en EA app con su oferta");
        var variables = queries.Last().RootElement.GetProperty("variables");
        Check(variables.GetProperty("storefronts")[0].GetString() == "EA" && variables.GetProperty("platforms")[0].GetString() == "PC"
            && variables.GetProperty("next").GetString() == "100", "EA lee todas las páginas de la tienda EA para PC");

        using var signedOut = new HttpClient(new FakeHandler((_, _) => Json("""{"error_code":"login_required","error":"login_required"}""")));
        try { await new EaAccountClient(signedOut).ReadAsync(default); Check(false, "EA sin sesión debe pedir el inicio de sesión"); }
        catch (AccountLibrarySignInRequiredException) { Check(true, "EA sin sesión pide el inicio de sesión"); }

        using var expired = new HttpClient(new FakeHandler((request, _) => request.RequestUri!.Host == "accounts.ea.com"
            ? Json("""{"access_token":"t"}""")
            : Json("""{"errors":[{"message":"Not authenticated.","extensions":{"code":"UNAUTHENTICATED"}}],"data":null}""")));
        try { await new EaAccountClient(expired).ReadAsync(default); Check(false, "Un acceso rechazado de EA debe pedir reconexión"); }
        catch (AccountLibrarySignInRequiredException) { Check(true, "Un acceso rechazado por EA pide volver a iniciar sesión"); }

        using var looping = new HttpClient(new FakeHandler((request, _) => request.RequestUri!.Host == "accounts.ea.com" ? Json("""{"access_token":"t"}""")
            : request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("GetUserPlayer", StringComparison.Ordinal)
                ? Json("""{"data":{"me":{"pd":"1","player":{"displayName":"x"}}}}""")
                : Json("""{"data":{"me":{"pd":"1","ownedGameProducts":{"next":"0","totalCount":9,"items":[]}}}}""")));
        try
        {
            await new EaAccountClient(looping).ReadAsync(default);
            Check(false, "EA no debe importar una página vacía si anuncia más juegos");
        }
        catch (InvalidOperationException error) when (error is not AccountLibrarySignInRequiredException)
        {
            Check(true, "EA rechaza una página vacía si anuncia más juegos");
        }
    }

    private static async Task CheckUbisoftAccountClientAsync()
    {
        var login = """{"ticket":"web-ticket","sessionId":"web-session","userId":"user-1","nameOnPlatform":"UbiTester","rememberMeTicket":"remember"}""";
        var session = UbisoftWebSession.Parse(login);
        Check(session is { UserId: "user-1", Name: "UbiTester", Ticket: "web-ticket", RememberMeTicket: "remember" }
            && !session.ToString().Contains("ticket", StringComparison.OrdinalIgnoreCase) && UbisoftWebSession.Parse("""{"userId":"x"}""") is null,
            "La sesión de Ubisoft se lee de la página de acceso sin exponer sus tickets");
        const string library = """
            {"data":{"viewer":{"id":"user-1","ownedGames":{"totalCount":3,"nodes":[
              {"id":"g1","spaceId":"space-1","name":"PC Game","viewer":{"meta":{"id":"m","ownedPlatformGroups":[[{"id":"1","name":"PC","type":"PC"}]]}}},
              {"id":"g2","spaceId":"space-2","name":"Console Game","viewer":{"meta":{"id":"m","ownedPlatformGroups":[{"id":"2","name":"PS5","type":"PS5"}]}}},
              {"id":"g3","spaceId":"space-3","name":"Flat PC Game","viewer":{"meta":{"id":"m","ownedPlatformGroups":[{"id":"3","name":"PC","type":"PC"}]}}}]}}}}
            """;
        var seen = new List<string>();
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var app = request.Headers.GetValues("Ubi-AppId").Single();
            var authorization = request.Headers.GetValues("Authorization").Single();
            seen.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {app} {authorization}");
            if (request.RequestUri.AbsoluteUri == UbisoftAccountClient.SessionsUrl)
                return Json("""{"ticket":"app-ticket","sessionId":"app-session","expiration":"2026-01-01T00:00:00Z"}""");
            if (authorization == "Ubi_v1 t=web-ticket")
                return Json("""{"errors":[{"message":"Application is unauthorized","extensions":{"code":"UNAUTHORIZED_APPLICATION"}}]}""");
            Check(request.Headers.GetValues("Ubi-SessionId").Single() == "app-session", "Ubisoft usa la sesión de la aplicación aceptada");
            return Json(library);
        }));
        var snapshot = await new UbisoftAccountClient(http).ReadAsync(session!, default);
        Check(snapshot is { Provider: "Ubisoft", AccountId: "user-1", DisplayName: "UbiTester" }
            && snapshot.Games.Select(game => game.Id).Order().SequenceEqual(["uplay-space:space-1", "uplay-space:space-3"])
            && snapshot.Games.All(game => game.LaunchUri == "uplay://"),
            "Ubisoft importa solo los juegos de PC de la cuenta");
        Check(seen.Count == 3 && seen[1].StartsWith("POST /v3/profiles/sessions", StringComparison.Ordinal),
            "Ubisoft canjea el ticket de la página de acceso cuando el servicio lo rechaza");

        using var partial = new HttpClient(new FakeHandler((_, _) => Json(library.Replace("\"totalCount\":3", "\"totalCount\":4"))));
        try { await new UbisoftAccountClient(partial).ReadAsync(session!, default); Check(false, "Ubisoft no debe aceptar una lista incompleta"); }
        catch (InvalidOperationException error) when (error is not AccountLibrarySignInRequiredException) { Check(true, "Ubisoft rechaza una lista con menos juegos de los que cuenta"); }

        using var otherAccount = new HttpClient(new FakeHandler((_, _) => Json(library.Replace("\"id\":\"user-1\"", "\"id\":\"user-2\""))));
        try { await new UbisoftAccountClient(otherAccount).ReadAsync(session!, default); Check(false, "Ubisoft no debe mezclar cuentas"); }
        catch (InvalidOperationException error) when (error is not AccountLibrarySignInRequiredException) { Check(true, "Ubisoft rechaza la biblioteca de otra cuenta"); }

        using var denied = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        try { await new UbisoftAccountClient(denied).ReadAsync(session!, default); Check(false, "Ubisoft caducado debe pedir el inicio de sesión"); }
        catch (AccountLibrarySignInRequiredException) { Check(true, "Una sesión de Ubisoft caducada pide volver a iniciar sesión"); }
    }

    private static async Task CheckBattleNetAccountClientAsync()
    {
        using var http = new HttpClient(new FakeHandler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/" => Json("""{"authenticated":true,"accountId":987,"battleTag":"Tester#1234"}"""),
            "/api/games-and-subs" => Json("""
                {"gameAccounts":[
                  {"titleId":5730135,"localizedGameName":"World of Warcraft®","gameAccountStatus":"GOOD"},
                  {"titleId":5730135,"localizedGameName":"World of Warcraft®","gameAccountStatus":"GOOD"},
                  {"titleId":4613486,"localizedGameName":"Diablo IV","gameAccountStatus":"TRIAL"},
                  {"titleId":999999,"localizedGameName":"New Game","gameAccountStatus":"GOOD"}]}
                """),
            "/api/classic-games" => Json("""{"classicGames":[{"localizedGameName":"Warcraft III","regionalGameFranchiseIconFilename":"warcraft-iii.png"},{"localizedGameName":"Warcraft III","regionalGameFranchiseIconFilename":"warcraft-iii.png"}]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        var snapshot = await new BattleNetAccountClient(http).ReadAsync(default);
        var ids = snapshot.Games.Select(game => game.Id).Order().ToArray();
        Check(snapshot is { Provider: "BattleNet", AccountId: "987", DisplayName: "Tester#1234" }
            && ids.SequenceEqual(["bnet-title:999999", "bnet:W3C", "bnet:W3CX", "bnet:WoW"]),
            "Battle.net importa sus juegos y clásicos, sin pruebas ni cuentas de juego repetidas");
        Check(snapshot.Games.Single(game => game.Id == "bnet:WoW").LaunchUri == "battlenet://WoW"
            && snapshot.Games.Single(game => game.Id == "bnet-title:999999") is { Title: "New Game", LaunchUri: "battlenet://" },
            "Un juego desconocido de Battle.net se conserva con su nombre y abre el cliente");

        using var signedOut = new HttpClient(new FakeHandler((_, _) => Json("""{"authenticated":false,"accountId":null}""")));
        try { await new BattleNetAccountClient(signedOut).ReadAsync(default); Check(false, "Battle.net sin sesión debe pedir el inicio de sesión"); }
        catch (AccountLibrarySignInRequiredException) { Check(true, "Battle.net sin sesión pide el inicio de sesión"); }
        using var noClassics = new HttpClient(new FakeHandler((request, _) => request.RequestUri!.AbsolutePath == "/api/"
            ? Json("""{"authenticated":true,"accountId":1}""")
            : request.RequestUri.AbsolutePath == "/api/games-and-subs" ? Json("""{"gameAccounts":[]}""") : new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        try { await new BattleNetAccountClient(noClassics).ReadAsync(default); Check(false, "Battle.net no debe publicar una biblioteca parcial"); }
        catch (AccountLibraryException) { Check(true, "Un fallo de los clásicos de Battle.net no publica una biblioteca parcial"); }
    }

    private static async Task CheckStoreLibraryImportAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        var root = Directory.CreateDirectory(Path.Combine(library.Root, "Installed EA")).FullName;
        var exe = Path.Combine(root, "Game.exe"); await File.WriteAllTextAsync(exe, "fixture");
        var bnetRoot = Directory.CreateDirectory(Path.Combine(library.Root, "World of Warcraft")).FullName;
        var client = Path.Combine(library.Root, "Battle.net.exe"); await File.WriteAllTextAsync(client, "fixture");
        await library.Store.UpsertInstalledGamesAsync([
            new InstalledGameImport("EA", "ea:EA.Local.1", "Installed Game™", exe, "", root),
            new InstalledGameImport("BattleNet", "bnet:WoW", "World of Warcraft", client, "--exec=\"launch WoW\"", bnetRoot)]);

        var ea = new AccountLibrarySnapshot("EA", "1001", "EA Tester", [
            new("ea-game:installed", "Installed Game", EaAccountClient.LaunchUri("OFB-1")),
            new("ea-game:other", "Other Game", EaAccountClient.LaunchUri("OFB-2"))]);
        var report = await library.Store.ApplyAccountLibraryAsync(ea);
        Check(report.Added == 1 && report.Linked == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='EA' AND ExternalId='ea:EA.Local.1' AND CatalogItemId='ea-game:installed' AND LaunchTarget LIKE '%Game.exe'") == 1,
            "La cuenta de EA se asocia a la instalación del mismo título y conserva su ejecutable");
        var repeat = await library.Store.ApplyAccountLibraryAsync(ea);
        Check(repeat.Added == 0 && repeat.Linked == 0 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='EA'") == 2,
            "Repetir la biblioteca de EA no duplica copias");
        await library.Store.UpsertInstalledGamesAsync([new InstalledGameImport("EA", "ea:EA.Local.1", "Installed Game™", exe, "", root)]);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='EA'") == 2,
            "Volver a buscar instalados no separa la copia asociada a la cuenta");

        var bnet = new AccountLibrarySnapshot("BattleNet", "987", "Tester#1234", [
            new("bnet:WoW", "World of Warcraft", "battlenet://WoW"), new("bnet:Fen", "Diablo IV", "battlenet://Fen")]);
        await library.Store.ApplyAccountLibraryAsync(bnet);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='BattleNet' AND ExternalId='bnet:WoW' AND LaunchTarget LIKE '%Battle.net.exe' AND Arguments LIKE '--exec=%'") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='BattleNet' AND ExternalId='bnet:Fen' AND LaunchTarget='battlenet://Fen' AND InstallState='NotInstalled'") == 1,
            "Battle.net mantiene el lanzamiento local de lo instalado y abre el cliente para lo demás");
        Directory.Delete(bnetRoot, true);
        await library.Store.ApplyAccountLibraryAsync(bnet);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='BattleNet' AND ExternalId='bnet:WoW' AND LaunchTarget='battlenet://WoW' AND Arguments=''") == 1,
            "Un juego de Battle.net desinstalado vuelve a abrirse desde el cliente");

        var games = await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones");
        var copies = games.SelectMany(game => game.Copies).ToArray();
        var wow = copies.Single(copy => copy.ExternalId == "bnet:WoW");
        Check(!wow.IsInstalled && GameInstallService.ClientInstallTarget(wow) is { } install && install.Target.OriginalString == "battlenet://WoW",
            "Battle.net instala sus juegos desde la página del cliente");
        var battleNetCover = new GameInstallService(new FixtureInstallEnvironment(true)).GetLibraryCoverAction(wow, "World of Warcraft");
        var battleNetWithoutProtocol = new GameInstallService(new FixtureInstallEnvironment(false)).GetLibraryCoverAction(wow, "World of Warcraft");
        Check(battleNetCover is { Kind: "external", Target.OriginalString: "battlenet://WoW" }
            && battleNetWithoutProtocol is { Kind: "client", Provider: "BattleNet", Target: null },
            "La portada abre el juego en Battle.net o indica cómo abrir el cliente si falta el protocolo");
        var other = copies.Single(copy => copy.ExternalId == "ea-game:other");
        Check(other.OwnershipStatus == "CurrentAccount" && GameInstallService.ClientInstallTarget(other)?.Label == "Instalar en EA app",
            "Un juego de la cuenta de EA se instala desde EA app");

        await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Ubisoft", "user-1", "UbiTester", [new("uplay-space:s1", "Ubi Game", "uplay://")]));
        var ubi = (await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).SelectMany(game => game.Copies).Single(copy => copy.Store == "Ubisoft");
        Check(GameInstallService.ClientInstallTarget(ubi)?.Label == "Abrir Ubisoft Connect", "Un juego de la cuenta de Ubisoft abre Ubisoft Connect");
        var localUbi = new InstalledGameImport("Ubisoft", "uplay:1", "Ubi Game", exe, "", root);
        var ubiReport = await library.Store.UpsertInstalledGamesAsync([localUbi]);
        await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Ubisoft", "user-1", "UbiTester", [new("uplay-space:s1", "Ubi Game", "uplay://")]));
        Check(ubiReport.LinkedCopies == 1 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Ubisoft'") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Ubisoft' AND ExternalId='uplay:1' AND CatalogItemId='uplay-space:s1' AND LaunchTarget LIKE '%Game.exe'") == 1,
            "Detectar una instalación después de importar Ubisoft conserva la copia y el ejecutable local");
        try
        {
            await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("EA", "1001", "EA Tester", [new("ea-game:x", "X", "https://example.com")]));
            Check(false, "EA no debe aceptar direcciones ajenas a su cliente");
        }
        catch (InvalidOperationException) { Check(true, "La importación rechaza direcciones que no son del cliente de la tienda"); }
        await library.Store.DisconnectAccountLibraryAsync("EA");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM ProviderAccounts WHERE Provider='EA' AND IsActive=1") == 0
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='EA' AND IsRetired=0") == 2,
            "Desconectar EA conserva sus juegos");
    }

    private static void CheckBattleNetLogo()
    {
        var path = Path.Combine("src", "LauncherLess.Desktop", "Assets", "Connections", "battledotnet.svg");
        var document = System.Xml.Linq.XDocument.Load(path);
        var data = document.Descendants().Where(element => element.Name.LocalName == "path").Select(element => element.Attribute("d")!.Value).ToArray();
        var geometry = data.Length == 1 ? System.Windows.Media.Geometry.Parse(data[0]) : null;
        Check(geometry is not null && !geometry.Bounds.IsEmpty && geometry.Bounds.Width > 20, "El logo de Battle.net se dibuja con el conversor de marcas");
    }
}
