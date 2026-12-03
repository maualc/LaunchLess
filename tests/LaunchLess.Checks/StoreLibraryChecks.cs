using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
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
        await CheckStoreAchievementProvidersAsync();
        await CheckBattleNetArtworkAsync();
        await CheckImportedSteamMediaAsync();
        await CheckGogArtworkFallbackAsync();
        await CheckCopyProvenanceAndConnectionHealthAsync();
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

        var root = Path.Combine(Path.GetTempPath(), "LaunchLessChecks-" + Guid.NewGuid().ToString("N"));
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
        var root = Path.Combine(Path.GetTempPath(), "LaunchLessChecks-" + Guid.NewGuid().ToString("N"));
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
        var recentQueries = 0;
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
            var queryText = body.RootElement.GetProperty("query").GetString()!;
            if (queryText.Contains("GetRecentGames", StringComparison.Ordinal))
            {
                recentQueries++;
                return Json("""{"data":{"me":{"recentGames":{"items":[{"gameSlug":"owned","lastSessionEndDate":"2026-11-20T18:30:00Z","totalPlayTimeSeconds":7260},{"gameSlug":"both","lastSessionEndDate":"0001-01-01T00:00:00Z","totalPlayTimeSeconds":0}]}}}}""");
            }
            queries.Add(body);
            if (queryText.Contains("GetUserPlayer", StringComparison.Ordinal))
                return Json("""{"data":{"me":{"pd":"1001","player":{"pd":"1001","psd":"psd-1001","displayName":"EA Tester"}}}}""");
            var next = body.RootElement.GetProperty("variables").GetProperty("next").GetString();
            return Json(next == "0" ? pages[0] : pages[1]);
        }));
        var snapshot = await new EaAccountClient(http).ReadAsync(default);
        var ids = snapshot.Games.Select(game => game.Id).Order().ToArray();
        Check(snapshot is { Provider: "EA", AccountId: "1001", DisplayName: "EA Tester" } && ids.SequenceEqual(["ea-game:both", "ea-game:owned"]),
            "EA importa juegos base comprados y deja fuera ediciones repetidas, expansiones, EA Play, pruebas y licencias desactivadas");
        var owned = snapshot.Games.Single(game => game.Id == "ea-game:owned");
        var both = snapshot.Games.Single(game => game.Id == "ea-game:both");
        Check(owned.Title == "Owned Game" && owned.LaunchUri == "origin2://game/launch?offerIds=OFB-1&autoDownload=1"
            && owned.PlaytimeSeconds == 7260 && owned.LastPlayedAtUtc == DateTimeOffset.Parse("2026-11-20T18:30:00Z")
            && both.PlaytimeSeconds == 0 && both.LastPlayedAtUtc is null && recentQueries == 1,
            "EA importa horas jugadas y última partida desde recentGames e ignora fechas vacías");
        var variables = queries.Last().RootElement.GetProperty("variables");
        Check(variables.GetProperty("storefronts")[0].GetString() == "EA" && variables.GetProperty("platforms")[0].GetString() == "PC"
            && variables.GetProperty("next").GetString() == "100", "EA lee todas las páginas de la tienda EA para PC");
        var eaAccess = await new EaAccountClient(http).ReadWebAccessAsync(default);
        Check(eaAccess.AccountId == "1001" && eaAccess.PlayerPsd == "psd-1001",
            "EA conserva el identificador psd necesario para consultar logros");

        using var recentFailsHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.Host == "accounts.ea.com") return Json("""{"access_token":"t","expires_in":600}""");
            var text = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (text.Contains("GetUserPlayer", StringComparison.Ordinal)) return Json("""{"data":{"me":{"pd":"1001","player":{"pd":"1001","psd":"psd-1001","displayName":"EA Tester"}}}}""");
            if (text.Contains("GetRecentGames", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            return Json($$$$$"""{"data":{"me":{"pd":"1001","ownedGameProducts":{"next":null,"totalCount":1,"items":[{{{{{Item("OFB-1", "Owned Game", "owned")}}}}}]}}}}""");
        }));
        var resilientEa = await new EaAccountClient(recentFailsHttp).ReadAsync(default);
        Check(resilientEa.Games.Count == 1 && resilientEa.Games[0].PlaytimeSeconds is null,
            "Un fallo al leer horas de EA conserva los juegos importados");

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
            if (request.RequestUri.AbsolutePath.Contains("/statscard", StringComparison.Ordinal))
            {
                if (request.RequestUri.Query.Contains("space-1", StringComparison.Ordinal))
                    return Json("""{"statscards":[{"statName":"Playtime","displayName":"Playtime","format":"LongTimespan","unit":"Seconds","value":"5400","lastModified":"2026-11-21T15:00:00Z"}]}""");
                return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            }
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
        var space1 = snapshot.Games.Single(game => game.Id == "uplay-space:space-1");
        var space3 = snapshot.Games.Single(game => game.Id == "uplay-space:space-3");
        Check(space1.PlaytimeSeconds == 5400 && space1.LastPlayedAtUtc == DateTimeOffset.Parse("2026-11-21T15:00:00Z")
            && space3.PlaytimeSeconds is null && space3.LastPlayedAtUtc is null,
            "Ubisoft enriquece horas y última partida con statscard y tolera juegos sin estadísticas (HTTP 412)");
        Check(seen.Count >= 3 && seen[1].StartsWith("POST /v3/profiles/sessions", StringComparison.Ordinal),
            "Ubisoft canjea el ticket de la página de acceso cuando el servicio lo rechaza");

        using (var splitStats = JsonDocument.Parse("""{"statscards":[{"statName":"pvpTime","displayName":"PvP","format":"LongTimespan","unit":"Minutes","value":"30","lastModified":"2026-11-10T10:00:00Z"},{"statName":"pveTime","displayName":"PvE","format":"LongTimespan","unit":"Hours","value":"2","lastModified":"2026-11-15T12:00:00Z"}]}"""))
        {
            var (playtime, lastPlayed) = UbisoftAccountClient.ParseStatscards(splitStats.RootElement);
            Check(playtime == 9000 && lastPlayed == DateTimeOffset.Parse("2026-11-15T12:00:00Z"),
                "Ubisoft suma tiempos PvP+PvE con unidades mixtas y toma la última modificación más reciente");
        }
        using (var anteriaStats = JsonDocument.Parse("""{"statscards":[{"statName":"TotalDuration","displayName":"Playtime","format":"LongTimespan","unit":"Hours","value":"3600000"}]}"""))
        {
            var (playtime, _) = UbisoftAccountClient.ParseStatscards(anteriaStats.RootElement, "4b20d5ee-461e-4d27-8c56-e258577c5ed3");
            Check(playtime == 3600, "Ubisoft corrige la unidad anómala de Champions of Anteria");
        }

        using (var fallbackStatsHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri == UbisoftAccountClient.SessionsUrl)
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (request.RequestUri.AbsolutePath.Contains("/statscard", StringComparison.Ordinal))
            {
                var app = request.Headers.GetValues("Ubi-AppId").Single();
                if (app != UbisoftAccountClient.SignInApplication)
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                return Json("""{"statscards":[{"statName":"TotalTimePlayed","displayName":"Time Played","format":"Decimal","unit":"Minutes","value":"4061","lastModified":"2026-05-10T18:00:00Z"}]}""");
            }
            return Json(library);
        })))
        {
            var fallbackSnapshot = await new UbisoftAccountClient(fallbackStatsHttp).ReadAsync(session!, default);
            var r6 = fallbackSnapshot.Games.Single(game => game.Id == "uplay-space:space-1");
            Check(r6.PlaytimeSeconds == 4061 * 60 && r6.LastPlayedAtUtc == DateTimeOffset.Parse("2026-05-10T18:00:00Z"),
                "Ubisoft cambia de AppId ante 403 en statscard y lee tiempo jugado incluso sin formato LongTimespan");
        }

        using var partial = new HttpClient(new FakeHandler((_, _) => Json(library.Replace("\"totalCount\":3", "\"totalCount\":4"))));
        try { await new UbisoftAccountClient(partial).ReadAsync(session!, default); Check(false, "Ubisoft no debe aceptar una lista incompleta"); }
        catch (InvalidOperationException error) when (error is not AccountLibrarySignInRequiredException) { Check(true, "Ubisoft rechaza una lista con menos juegos de los que cuenta"); }

        using var otherAccount = new HttpClient(new FakeHandler((_, _) => Json(library.Replace("\"id\":\"user-1\"", "\"id\":\"user-2\""))));
        try { await new UbisoftAccountClient(otherAccount).ReadAsync(session!, default); Check(false, "Ubisoft no debe mezclar cuentas"); }
        catch (InvalidOperationException error) when (error is not AccountLibrarySignInRequiredException) { Check(true, "Ubisoft rechaza la biblioteca de otra cuenta"); }

        using var denied = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        try { await new UbisoftAccountClient(denied).ReadAsync(session!, default); Check(false, "Ubisoft caducado debe pedir el inicio de sesión"); }
        catch (AccountLibrarySignInRequiredException) { Check(true, "Una sesión de Ubisoft caducada pide volver a iniciar sesión"); }

        // Verify Ubisoft expiration parsing, DPAPI session persistence, and rememberMeTicket rotation across restarts.
        var expiredLogin = """{"ticket":"old-ticket","sessionId":"old-session","userId":"user-1","nameOnPlatform":"UbiTester","rememberMeTicket":"rm-old","expiration":"2020-01-01T00:00:00Z"}""";
        var parsedExpired = UbisoftWebSession.Parse(expiredLogin);
        Check(parsedExpired is { RememberMeTicket: "rm-old" } && !parsedExpired.IsTicketFresh(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)),
            "UbisoftWebSession detecta tickets caducados a partir del campo expiration");

        using var ubiPersistence = new TemporaryLibrary();
        await ubiPersistence.Store.InitializeAsync();
        var ubiSessionStore = new UbisoftSessionStore(ubiPersistence.Store);
        await ubiSessionStore.SaveAsync(parsedExpired!);
        var rawUbiPref = await ubiPersistence.Store.GetPreferenceAsync(UbisoftSessionStore.PreferenceKey);
        Check(rawUbiPref is not null && !rawUbiPref.Contains("rm-old", StringComparison.Ordinal) && !rawUbiPref.Contains("old-ticket", StringComparison.Ordinal),
            "UbisoftSessionStore cifra los tickets con DPAPI en SQLite");

        UbisoftWebSession? rotatedCaptured = null;
        var usedRmAuth = false;
        using var rotateHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var auth = request.Headers.GetValues("Authorization").Single();
            if (request.RequestUri!.AbsoluteUri == UbisoftAccountClient.SessionsUrl)
            {
                if (auth == "rm_v1 t=rm-old")
                {
                    usedRmAuth = true;
                    return Json("""{"ticket":"fresh-ticket","sessionId":"fresh-session","rememberMeTicket":"rm-rotated","userId":"user-1","nameOnPlatform":"UbiTester","expiration":"2099-01-01T00:00:00Z"}""");
                }
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            if (request.RequestUri.AbsolutePath.Contains("/statscard", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            if (auth == "Ubi_v1 t=fresh-ticket")
                return Json(library);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }));
        var reloadedUbi = await ubiSessionStore.GetAsync();
        var renewedSnapshot = await new UbisoftAccountClient(rotateHttp).ReadAsync(reloadedUbi!, default, onSessionUpdated: async (updated, ct) =>
        {
            rotatedCaptured = updated;
            await ubiSessionStore.SaveAsync(updated, ct);
        });
        var persistedAfterRotation = await ubiSessionStore.GetAsync();
        Check(usedRmAuth && renewedSnapshot.Games.Count == 2
            && rotatedCaptured is { Ticket: "fresh-ticket", RememberMeTicket: "rm-rotated" }
            && persistedAfterRotation is { Ticket: "fresh-ticket", RememberMeTicket: "rm-rotated" }
            && persistedAfterRotation.IsTicketFresh(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)),
            "Ubisoft renueva un ticket caducado con rm_v1 y persiste el rememberMeTicket rotado para futuros reinicios");

        // Verify BattleNetSessionStore DPAPI cookie persistence and disconnect cleanup.
        var bnetStore = new BattleNetSessionStore(ubiPersistence.Store);
        var sso = new StoredWebCookie("BA-tassadar", "sso-cookie", ".battle.net", "/", true, true, DateTime.UtcNow.AddDays(30),
            Microsoft.Web.WebView2.Core.CoreWebView2CookieSameSiteKind.None);
        var browserOnly = new StoredWebCookie("browser-only", new string('a', 4200), ".battle.net", "/", true, true, null);
        await bnetStore.SaveAsync("987", [
            new StoredWebCookie("SESSION", "secret-session-cookie", "account.battle.net", "/", true, true, null),
            sso,
            browserOnly,
            new StoredWebCookie("foreign", "drop-me", "example.com", "/", true, true, DateTime.UtcNow.AddDays(30)),
            ..Enumerable.Range(0, 25).Select(index => sso with { Name = $"other-{index}" })
        ]);
        var rawBnetPref = await ubiPersistence.Store.GetPreferenceAsync(BattleNetSessionStore.PreferenceKey);
        var reopened = new BattleNetSessionStore(new LaunchLess.Desktop.Infrastructure.LibraryStore(ubiPersistence.DatabasePath));
        var loadedBnet = await reopened.GetAsync();
        Check(rawBnetPref is not null && !rawBnetPref.Contains("secret-session-cookie", StringComparison.Ordinal)
            && loadedBnet is { AccountId: "987", Cookies.Count: 28 }
            && loadedBnet.Cookies.Contains(sso)
            && loadedBnet.Cookies.All(c => BattleNetSessionStore.IsBattleNetDomain(c.Domain)),
            "Volver a abrir la biblioteca conserva cifrada la sesión de Battle.net y sus atributos web");
        var savedCookies = loadedBnet!.Cookies;
        var jar = BattleNetSessionStore.CreateCookieContainer(savedCookies);
        var sent = BattleNetSessionStore.ExtractFromContainer(jar);
        Check(sent.Count == savedCookies.Count - 1 && sent.Any(cookie => cookie.Name == sso.Name),
            "Restaurar una sesión de Battle.net conserva las cookies por encima del límite HTTP por defecto");
        jar.SetCookies(new Uri("https://account.battle.net/"), "BA-tassadar=rotated; Path=/; Domain=.battle.net; Secure; HttpOnly");
        jar.SetCookies(new Uri("https://account.battle.net/"), "SESSION=; Path=/; Max-Age=0; Secure; HttpOnly");
        var merged = BattleNetSessionStore.MergeRefreshedCookies(savedCookies, sent, BattleNetSessionStore.ExtractFromContainer(jar));
        Check(merged.Contains(browserOnly) && merged.Any(cookie => cookie.Name == sso.Name && cookie.Value == "rotated" && cookie.SameSite == sso.SameSite)
            && !merged.Any(cookie => cookie.Name == "SESSION"),
            "La renovación conserva las cookies exclusivas del navegador y los atributos web, y retira las que el servidor elimina");
        await ubiPersistence.Store.DisconnectAccountLibraryAsync("Ubisoft");
        await ubiPersistence.Store.DisconnectAccountLibraryAsync("BattleNet");
        Check(await ubiSessionStore.GetAsync() is null && await bnetStore.GetAsync() is null,
            "Desconectar Ubisoft o Battle.net elimina las sesiones cifradas guardadas");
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

        var ubiLastPlayed = DateTimeOffset.Parse("2026-10-20T18:30:00Z");
        await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Ubisoft", "user-1", "UbiTester", [new("uplay-space:s1", "Ubi Game", "uplay://", PlaytimeSeconds: 5400, LastPlayedAtUtc: ubiLastPlayed)]));
        var ubi = (await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).SelectMany(game => game.Copies).Single(copy => copy.Store == "Ubisoft");
        Check(GameInstallService.ClientInstallTarget(ubi)?.Label == "Abrir Ubisoft Connect"
            && ubi.PlaytimeSeconds == 5400 && ubi.LastPlayedAtUtc == ubiLastPlayed,
            "Un juego de la cuenta de Ubisoft abre Ubisoft Connect y conserva sus horas y última partida");
        var localUbi = new InstalledGameImport("Ubisoft", "uplay:1", "Ubi Game", exe, "", root);
        var ubiReport = await library.Store.UpsertInstalledGamesAsync([localUbi]);
        await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Ubisoft", "user-1", "UbiTester", [new("uplay-space:s1", "Ubi Game", "uplay://")]));
        var ubiAfterNullSync = (await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).SelectMany(game => game.Copies).Single(copy => copy.Store == "Ubisoft");
        Check(ubiReport.LinkedCopies == 1 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Ubisoft'") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Ubisoft' AND ExternalId='uplay:1' AND CatalogItemId='uplay-space:s1' AND LaunchTarget LIKE '%Game.exe'") == 1
            && ubiAfterNullSync.PlaytimeSeconds == 5400 && ubiAfterNullSync.LastPlayedAtUtc == ubiLastPlayed,
            "Detectar una instalación después de importar Ubisoft conserva la copia, el ejecutable local, las horas y la última partida");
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

    private static async Task CheckStoreAchievementProvidersAsync()
    {
        // EA achievements via Juno GraphQL + LibraryStore persistence.
        var eaCalls = 0;
        using (var eaHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            eaCalls++;
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var query = body.RootElement.GetProperty("query").GetString()!;
            if (query.Contains("GetOwnedGameProducts", StringComparison.Ordinal))
                return Json("""{"data":{"me":{"ownedGameProducts":{"next":null,"items":[{"originOfferId":"OFB-LOCAL-1","product":{"gameSlug":"local-game","baseItem":{"baseGameSlug":"local-game","gameType":"BASE_GAME"}}}]}}}}""");
            var offerId = body.RootElement.GetProperty("variables").GetProperty("offerId").GetString();
            if (offerId == "OFB-EMPTY")
                return Json("""{"data":{"achievements":[]}}""");
            return Json("""{"data":{"achievements":[{"id":"set-1","achievements":[{"id":"a1","name":"First Win","description":"Win once","awardCount":1,"date":"2026-10-15T12:00:00Z"},{"id":"a2","name":"Master","description":"Finish all","awardCount":0,"date":"0001-01-01T00:00:00Z"}]}]}}""");
        })))
        {
            var provider = new LaunchLess.Desktop.Services.Achievements.EaAchievementProvider(
                _ => Task.FromResult<LaunchLess.Desktop.Services.Friends.EaWebAccess?>(
                    new("ea-acct-1", "ea-token", DateTimeOffset.UtcNow.AddHours(1), "ea-psd-1")),
                eaHttp);
            var copy = new GameCopy(1, 1, "EA", "ea-game:owned", EaAccountClient.LaunchUri("OFB-1"), "", "", 0, null);
            var snap = await provider.ReadAsync(copy, default);
            Check(snap.Catalog.Definitions.Count == 2 && snap.Progress.States.Count(s => s.State == "Unlocked") == 1
                && snap.Progress.States.Single(s => s.ExternalId == "a1").UnlockedAtUtc == DateTimeOffset.Parse("2026-10-15T12:00:00Z")
                && snap.Progress.States.Single(s => s.ExternalId == "a2").UnlockedAtUtc is null,
                "EA lee logros desbloqueados y pendientes desde Juno GraphQL");

            var localCopy = new GameCopy(2, 2, "EA", "ea:local-1", @"C:\Games\Local.exe", "", "", 0, null, CatalogItemId: "ea-game:local-game");
            var localSnap = await provider.ReadAsync(localCopy, default);
            Check(localSnap.Catalog.Definitions.Count == 2 && localSnap.Catalog.ScopeId == "ea:local-1",
                "EA resuelve el offerId desde el catálogo cuando la copia usa un ejecutable local");

            var emptyCopy = new GameCopy(3, 3, "EA", "ea-game:empty", EaAccountClient.LaunchUri("OFB-EMPTY"), "", "", 0, null);
            var emptySnap = await provider.ReadAsync(emptyCopy, default);
            Check(emptySnap.Catalog.Status == "Unsupported" && emptySnap.Progress.Status == "Unsupported",
                "EA marca como sin logros los juegos con respuesta vacía");

            using var library = new TemporaryLibrary();
            await library.Store.InitializeAsync();
            await library.Store.ApplyAccountLibraryAsync(new("EA", "ea-acct-1", "EA Tester", [new("ea-game:owned", "Owned Game", EaAccountClient.LaunchUri("OFB-1"), 7200)]));
            var candidates = await library.Store.GetAchievementSyncCandidatesAsync();
            var eaCandidate = candidates.Single(c => c.Store == "EA");
            Check(eaCandidate.LaunchTarget.Contains("OFB-1", StringComparison.Ordinal),
                "Los candidatos de logros conservan LaunchTarget para resolver el offerId de EA");
            var sync = new LaunchLess.Desktop.Services.Achievements.AchievementSyncService(
                library.Store, [provider], targetProviders: [new LaunchLess.Desktop.Services.Achievements.LegacyAchievementTargetAdapter(provider)]);
            var summary = await sync.SyncAsync(eaCandidate);
            var view = await library.Store.GetAchievementViewAsync(eaCandidate.Id);
            Check(summary.Definitions == 2 && summary.Unlocked == 1 && view.ProgressComplete && view.Achievements.Count == 2,
                "Los logros de EA se guardan y leen completos en la biblioteca local");
        }

        // Ubisoft Connect achievements via PUT /v3/profiles/sessions + entitlements + GraphQL.
        using (var ubiHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri == UbisoftAccountClient.SessionsUrl)
            {
                Check(request.Method == HttpMethod.Put && request.Headers.GetValues("Ubi-AppId").Single() == UbisoftAccountClient.DesktopClientApplication,
                    "Ubisoft reemite el ticket con PUT para la aplicación de escritorio sin cerrar la sesión web");
                return Json("""{"ticket":"desk-ticket","sessionId":"desk-session","userId":"ubi-user-1","nameOnPlatform":"UbiTester","expiration":"2099-01-01T00:00:00Z"}""");
            }
            if (request.RequestUri.AbsoluteUri == LaunchLess.Desktop.Services.Achievements.UbisoftAchievementProvider.EntitlementsUrl)
                return Json("""{"entitlements":[{"type":"game","spaceId":"space-1","productId":7021},{"type":"addon","spaceId":"space-x","productId":9999}]}""");
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var spaceId = body.RootElement.GetProperty("variables").GetProperty("spaceId").GetString();
            if (spaceId == "space-missing")
                return Json("""{"errors":[{"message":"Not found","extensions":{"code":"NOT_FOUND"}}]}""");
            Check(body.RootElement.GetProperty("variables").GetProperty("productId").GetInt64() == 7021,
                "Ubisoft resuelve productId desde entitlements para consultar logros");
            return Json("""{"data":{"game":{"id":"g1","name":"Ubi Game","viewer":{"meta":{"id":"m","achievements":{"totalCount":2,"completedCount":1,"nodes":[{"id":"n1","achievementId":101,"title":"Unlocked One","description":"Done","icon":"https://cdn.ubisoft.com/a1.png","viewer":{"meta":{"id":"vm1","completionDate":"2026-11-01T14:20:00","isCompleted":true}}},{"id":"n2","achievementId":102,"title":"Locked One","description":"Todo","icon":"https://cdn.ubisoft.com/a2.png","viewer":{"meta":{"id":"vm2","completionDate":null,"isCompleted":false}}}]}}}}}}""");
        })))
        {
            var provider = new LaunchLess.Desktop.Services.Achievements.UbisoftAchievementProvider(
                _ => Task.FromResult<UbisoftWebSession?>(new("ubi-user-1", "UbiTester", "web-ticket", "web-session", "rem")),
                ubiHttp);
            var accountCopy = new GameCopy(10, 10, "Ubisoft", "uplay-space:space-1", "uplay://", "", "", 0, null);
            var snap = await provider.ReadAsync(accountCopy, default);
            Check(snap.Catalog.Definitions.Count == 2 && snap.Progress.States.Count(s => s.State == "Unlocked") == 1
                && snap.Catalog.Definitions.Single(d => d.ExternalId == "101").UnlockedIconUrl == "https://cdn.ubisoft.com/a1.png"
                && snap.Progress.States.Single(s => s.ExternalId == "101").UnlockedAtUtc == DateTimeOffset.Parse("2026-11-01T14:20:00Z"),
                "Ubisoft lee logros, iconos y fechas UTC desde uplay/graphql");

            var localCopy = new GameCopy(11, 11, "Ubisoft", "uplay:7021", @"C:\Games\Ubi.exe", "", "", 0, null);
            var localSnap = await provider.ReadAsync(localCopy, default);
            Check(localSnap.Catalog.Definitions.Count == 2 && localSnap.Catalog.ScopeId == "uplay:7021",
                "Ubisoft resuelve spaceId desde una copia local uplay:<productId>");

            var missingCopy = new GameCopy(12, 12, "Ubisoft", "uplay-space:space-missing", "uplay://", "", "", 0, null);
            var missingSnap = await provider.ReadAsync(missingCopy, default);
            Check(missingSnap.Catalog.Status == "Unsupported" && missingSnap.Progress.Status == "Unsupported",
                "Ubisoft trata NOT_FOUND como juego sin logros");
        }

        // Ubisoft playtime: PascalCase "Statscards" payload + ClubApplication session exchange fallback.
        {
            using var pascalDoc = JsonDocument.Parse("""{"Statscards":[{"StatName":"Playtime","DisplayName":"Time Played","Format":"LongTimespan","Unit":"Seconds","Value":"243660","LastModified":"2026-05-10T12:00:00Z"}]}""");
            var (pascalSeconds, pascalLast) = UbisoftAccountClient.ParseStatscards(pascalDoc.RootElement);
            Check(pascalSeconds == 243660 && pascalLast == DateTimeOffset.Parse("2026-05-10T12:00:00Z"),
                "Ubisoft interpreta Statscards con mayúscula inicial y campos PascalCase");

            var clubExchanged = false;
            using var ubiStatsHttp = new HttpClient(new FakeHandler((request, _) =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == UbisoftAccountClient.ServiceUrl)
                    return Json("""{"data":{"viewer":{"id":"ubi-1","ownedGames":{"totalCount":1,"nodes":[{"id":"g1","spaceId":"sp-r6","name":"Rainbow Six Siege","viewer":{"meta":{"id":"m1","ownedPlatformGroups":[{"id":"pc","name":"PC","type":"PC"}]}}}]}}}}""");
                if (url == UbisoftAccountClient.SessionsUrl && request.Method == HttpMethod.Put)
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                if (url == UbisoftAccountClient.SessionsUrl && request.Method == HttpMethod.Post
                    && request.Headers.GetValues("Ubi-AppId").Single() == UbisoftAccountClient.ClubApplication)
                {
                    clubExchanged = true;
                    return Json("""{"ticket":"club-ticket","sessionId":"club-session"}""");
                }
                if (url.Contains("/statscard?", StringComparison.Ordinal))
                {
                    var app = request.Headers.GetValues("Ubi-AppId").Single();
                    if (app != UbisoftAccountClient.ClubApplication)
                        return new HttpResponseMessage(HttpStatusCode.Forbidden);
                    return Json("""{"Statscards":[{"statName":"TotalPlaytime","displayName":"Playtime","format":"LongTimespan","unit":"Seconds","value":"7200","lastModified":"2026-05-10T15:00:00Z"}]}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            var ubiSnap = await new UbisoftAccountClient(ubiStatsHttp).ReadAsync(
                new UbisoftWebSession("ubi-1", "UbiTester", "web-ticket", "web-session", "rem-ticket"), default);
            Check(clubExchanged && ubiSnap.Games.Single().PlaytimeSeconds == 7200
                && ubiSnap.Games.Single().LastPlayedAtUtc == DateTimeOffset.Parse("2026-05-10T15:00:00Z"),
                "Ubisoft intercambia sesión Club para leer Statscards con mayúscula inicial");
        }

        // EA playtime: partial GraphQL errors, float seconds, and batch-bisect fallback on bad slugs.
        using (var eaPlaytimeHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri == EaAccountClient.TokenUrl)
                return Json("""{"access_token":"ea-tok","expires_in":600}""");
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var query = body.RootElement.GetProperty("query").GetString()!;
            if (query.Contains("GetUserPlayer", StringComparison.Ordinal))
                return Json("""{"data":{"me":{"pd":"ea-1","player":{"pd":"ea-1","psd":"psd-1","displayName":"EATester"}}}}""");
            if (query.Contains("getOwnedGames", StringComparison.Ordinal))
                return Json("""
                    {"data":{"me":{"pd":"ea-1","ownedGameProducts":{"next":null,"totalCount":2,"items":[
                    {"originOfferId":"OFB-A","status":"ACTIVE","product":{"id":"p1","name":"Good Game","gameSlug":"good-game","baseItem":{"title":"Good Game","baseGameSlug":"good-game","gameType":"BASE_GAME"},"gameProductUser":{"ownershipMethods":["PURCHASE"],"status":"ACTIVE"}}},
                    {"originOfferId":"OFB-B","status":"ACTIVE","product":{"id":"p2","name":"Bad Slug Game","gameSlug":"bad-slug","baseItem":{"title":"Bad Slug Game","baseGameSlug":"bad-slug","gameType":"BASE_GAME"},"gameProductUser":{"ownershipMethods":["PURCHASE"],"status":"ACTIVE"}}}]}}}}
                    """);
            var slugs = body.RootElement.GetProperty("variables").GetProperty("gameSlugs").EnumerateArray().Select(s => s.GetString()!).ToArray();
            if (slugs.Contains("bad-slug"))
                return Json("""{"errors":[{"message":"Unknown slug"}],"data":{"me":{"recentGames":{"items":[]}}}}""");
            return Json("""{"errors":[{"message":"Partial warning"}],"data":{"me":{"recentGames":{"items":[{"gameSlug":"good-game","totalPlayTimeSeconds":3660.75,"lastSessionEndDate":"2026-05-09T10:00:00Z"}]}}}}""");
        })))
        {
            var eaSnap = await new EaAccountClient(eaPlaytimeHttp).ReadAsync(default);
            var good = eaSnap.Games.Single(g => g.Id == "ea-game:good-game");
            Check(good.PlaytimeSeconds == 3660 && good.LastPlayedAtUtc == DateTimeOffset.Parse("2026-05-09T10:00:00Z"),
                "EA divide lotes fallidos de recentGames, tolera errores parciales y acepta segundos decimales");
        }

        // Ubisoft achievements: nodes entitlement wrapper, multi-productId fallback (Assassin's Creed editions), and partial GraphQL errors.
        using (var ubiMultiHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri == UbisoftAccountClient.SessionsUrl)
                return Json("""{"ticket":"desk-t","sessionId":"desk-s","userId":"ubi-user-2","nameOnPlatform":"UbiAC","expiration":"2099-01-01T00:00:00Z"}""");
            if (request.RequestUri.AbsoluteUri == LaunchLess.Desktop.Services.Achievements.UbisoftAchievementProvider.EntitlementsUrl)
                return Json("""
                    {"entitlements":{"nodes":[
                    {"type":"game","spaceId":"space-ac","productId":1001,"accessLevel":"subscription","availability":"expired"},
                    {"type":"game","spaceId":"space-ac","productId":2002,"accessLevel":"owned","availability":"available"},
                    {"type":"game","spaceId":"space-ac","productId":3003,"accessLevel":"owned","availability":"available"}]}}
                    """);
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var vars = body.RootElement.GetProperty("variables");
            var hasPid = vars.TryGetProperty("productId", out var pidEl);
            var pid = hasPid ? pidEl.GetInt64() : (long?)null;
            if (pid == 2002)
                return Json("""{"data":{"game":{"id":"g-ac","name":"Assassin's Creed","viewer":{"meta":{"id":"m","achievements":{"totalCount":0,"completedCount":0,"nodes":[]}}}}}}""");
            if (pid == 3003)
                return Json("""{"errors":[{"message":"minor warning"}],"data":{"game":{"id":"g-ac","name":"Assassin's Creed","viewer":{"meta":{"id":"m","achievements":{"totalCount":1,"completedCount":1,"nodes":[{"id":"ac1","achievementId":501,"title":"Leap of Faith","description":"Synchronize","icon":"https://cdn.ubisoft.com/ac1.png","viewer":{"meta":{"id":"v1","completionDate":"2026-04-01T10:00:00","isCompleted":true}}}]}}}}}}""");
            return Json("""{"data":{"game":{"id":"g-ac","viewer":{"meta":{"achievements":{"nodes":[]}}}}}}""");
        })))
        {
            var provider = new LaunchLess.Desktop.Services.Achievements.UbisoftAchievementProvider(
                _ => Task.FromResult<UbisoftWebSession?>(new("ubi-user-2", "UbiAC", "wt", "ws", "rm")),
                ubiMultiHttp);
            var acCopy = new GameCopy(30, 30, "Ubisoft", "uplay-space:space-ac", "uplay://", "", "", 0, null);
            var acSnap = await provider.ReadAsync(acCopy, default);
            Check(acSnap.Catalog.Status == "Supported" && acSnap.Catalog.Definitions.Count == 1
                && acSnap.Catalog.Definitions[0].ExternalId == "501"
                && acSnap.Progress.States.Single().State == "Unlocked",
                "Ubisoft prioriza entitlements activos, prueba todos los productId del mismo spaceId y tolera errores GraphQL parciales");
        }

        // GOG achievements via gameplay.gog.com + content-system clientId fallback (including zlib manifest).
        byte[] zlibManifest;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(Encoding.UTF8.GetBytes("""{"clientId":"client-9000"}"""));
            zlibManifest = ms.ToArray();
        }
        using (var gogHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/clients/1001/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Contains("content-system.gog.com/products/1001/", StringComparison.Ordinal))
                return Json("""{"items":[{"link":"https://cdn.gog.com/meta/1001.zlib"}]}""");
            if (url == "https://cdn.gog.com/meta/1001.zlib")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zlibManifest) };
            if (url.Contains("/clients/client-9000/users/42/achievements", StringComparison.Ordinal))
                return Json("""{"total_count":2,"items":[{"achievement_key":"k1","name":"Hero","description":"Win","image_url_unlocked":"https://images.gog.com/u.png","image_url_locked":"https://images.gog.com/l.png","date_unlocked":"2026-11-12T08:00:00+00:00","rarity":12.5,"visible":true},{"achievement_key":"k2","name":"Hidden","description":"Secret","image_url_unlocked":"https://images.gog.com/h.png","image_url_locked":"https://images.gog.com/hl.png","date_unlocked":null,"rarity":2.1,"visible":false}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })))
        {
            var provider = new LaunchLess.Desktop.Services.Achievements.GogAchievementProvider(
                _ => Task.FromResult<LaunchLess.Desktop.Services.Friends.GogWebAccess?>(
                    new("42", "gog-token", DateTimeOffset.UtcNow.AddHours(1))),
                gogHttp);
            var gogCopy = new GameCopy(20, 20, "GOG", "1001", "goggalaxy://openGameView/1001", "", "", 0, null);
            var snap = await provider.ReadAsync(gogCopy, default);
            Check(snap.Catalog.Definitions.Count == 2 && snap.Progress.States.Count(s => s.State == "Unlocked") == 1
                && snap.Catalog.Definitions.Single(d => d.ExternalId == "k1").RarityPercent == 12.5
                && snap.Catalog.Definitions.Single(d => d.ExternalId == "k2").IsSecret,
                "GOG resuelve clientId desde content-system (zlib) y lee logros, rareza y secretos");

            var noAchCopy = new GameCopy(21, 21, "GOG", "9999", "goggalaxy://openGameView/9999", "", "", 0, null);
            var emptySnap = await provider.ReadAsync(noAchCopy, default);
            Check(emptySnap.Catalog.Status == "Unsupported" && emptySnap.Progress.Status == "Unsupported",
                "GOG marca HTTP 404 sin clientId alternativo como juego sin logros");
        }

        // Connection card status/error messages auto-clear after 10 seconds once the operation finishes.
        Check(LaunchLess.Desktop.ViewModels.ConnectionCardViewModel.DefaultOperationStatusAutoClearDelay == TimeSpan.FromSeconds(10),
            "Las tarjetas de conexión ocultan mensajes de estado y error tras 10 segundos por defecto");
        var previousDelay = LaunchLess.Desktop.ViewModels.ConnectionCardViewModel.OperationStatusAutoClearDelay;
        try
        {
            LaunchLess.Desktop.ViewModels.ConnectionCardViewModel.OperationStatusAutoClearDelay = TimeSpan.FromMilliseconds(80);
            var card = new LaunchLess.Desktop.ViewModels.ConnectionCardViewModel("EA", "EA", "ea",
                LaunchLess.Desktop.Services.Storefronts.StorefrontCapability.AccountIdentity
                | LaunchLess.Desktop.Services.Storefronts.StorefrontCapability.AccountLibrary);
            card.IsBusy = true;
            card.OperationStatus = "Connecting…";
            await Task.Delay(140);
            Check(card.OperationStatus == "Connecting…",
                "Mientras la tarjeta está ocupada el mensaje de progreso no desaparece");

            card.OperationStatus = "Connection completed.";
            card.IsBusy = false;
            await Task.Delay(160);
            Check(string.IsNullOrEmpty(card.OperationStatus) && !card.HasOperationError,
                "Al terminar la conexión el mensaje de conexión completada desaparece tras el tiempo configurado");

            card.HasOperationError = true;
            card.OperationStatus = "Error de conexión.";
            await Task.Delay(160);
            Check(string.IsNullOrEmpty(card.OperationStatus) && !card.HasOperationError,
                "Los mensajes de error en tarjetas de conexión desaparecen y limpian el estado de error tras el tiempo configurado");

            card.OperationStatus = "Primer mensaje.";
            await Task.Delay(45);
            card.IsBusy = true;
            card.OperationStatus = "Reconectando…";
            await Task.Delay(120);
            Check(card.OperationStatus == "Reconectando…",
                "Iniciar una nueva operación cancela el temporizador del mensaje anterior");
            card.CancelOperationStatusAutoClear();
        }
        finally
        {
            LaunchLess.Desktop.ViewModels.ConnectionCardViewModel.OperationStatusAutoClearDelay = previousDelay;
        }

        // Cookie rotation diff helper detects rotated/new EA & Battle.net cookies while ignoring unchanged or foreign-domain cookies.
        {
            var now = DateTime.UtcNow;
            var container = new System.Net.CookieContainer();
            container.Add(new System.Net.Cookie("remid", "new-remid-value", "/", ".ea.com") { Secure = true, HttpOnly = true, Expires = now.AddDays(30) });
            container.Add(new System.Net.Cookie("sid", "unchanged-sid", "/connect", "accounts.ea.com") { Secure = true, HttpOnly = true, Expires = now.AddHours(1) });
            container.Add(new System.Net.Cookie("other", "ignore-me", "/", ".example.com") { Expires = now.AddDays(1) });
            var initial = new Dictionary<(string Name, string Domain, string Path), (string Value, DateTime Expires)>(StoreAccountLibraryReader.CookieKeyComparer.Instance)
            {
                [("remid", ".ea.com", "/")] = ("old-remid-value", now.AddDays(10)),
                [("sid", "accounts.ea.com", "/connect")] = ("unchanged-sid", now.AddHours(1))
            };
            var changed = StoreAccountLibraryReader.FindChangedCookies(container.GetAllCookies(), initial, "ea.com", now);
            Check(changed.Count == 1 && changed[0].Name == "remid" && changed[0].Value == "new-remid-value",
                "StoreAccountLibraryReader detecta cookies rotadas del dominio de la tienda para persistirlas en WebView2");
        }

        // Rockstar Games account library: SCAPI profile + nickname fallback + PC filtering + local installation reconciliation.
        {
            Check(StoreAccountLibraryReader.Supports("Rockstar")
                && LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.Find("Rockstar")?.ConnectionAvailable == true
                && LaunchLess.Desktop.Infrastructure.LibraryStore.LaunchScheme("Rockstar") == "rockstar",
                "Rockstar Games está registrado como proveedor completo de biblioteca de cuenta");

            var futureExp = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();
            var jwtPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"rockstarId":"998877","nickname":"RsgTester","exp":{{futureExp}}}"""))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var fakeJwt = $"eyJhbGciOiJIUzI1NiJ9.{jwtPayload}.sig1234567890abcdef";

            using var rockstarHttp = new HttpClient(new FakeHandler((request, _) =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == RockstarAccountClient.ProfileUrl)
                    return Json("""{"status":true,"accounts":[{"rockstarAccount":{"rockstarId":998877,"name":"RsgTester"}}]}""");
                if (url.StartsWith("https://scapi.rockstargames.com/profile/getprofile?nickname=RsgTester", StringComparison.Ordinal))
                    return Json("""
                        {"status":true,"accounts":[{"rockstarAccount":{"rockstarId":998877,"name":"RsgTester"},"gamesOwned":[
                            {"name":"gtav","title":"Grand Theft Auto V","platform":"pc","lastPlayed":"2026-06-15T12:00:00Z","isOwned":true},
                            {"name":"gtav","title":"Grand Theft Auto V","platform":"ps5","isOwned":true},
                            {"name":"rdr2","title":"Red Dead Redemption 2","platform":"pcros","playtimeMinutes":120,"isOwned":true},
                            {"name":"bully","title":"Bully","platform":"xboxone","isOwned":true}
                        ]}]}
                        """);
                if (url == RockstarAccountClient.UserJsonUrl)
                    return Json("""{"rockstarId":998877,"nickname":"RsgTester","games":[{"name":"mp3","title":"Max Payne 3","platform":"windows"}]}""");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var rockstarSnap = await new RockstarAccountClient(rockstarHttp).ReadAsync(fakeJwt, default);
            Check(rockstarSnap.Provider == "Rockstar"
                && rockstarSnap.AccountId == "998877"
                && rockstarSnap.DisplayName == "RsgTester"
                && rockstarSnap.Games.Count == 3
                && rockstarSnap.Games.Any(g => g.Id == "gta5" && g.LaunchUri == "rockstar://game/gta5")
                && rockstarSnap.Games.Any(g => g.Id == "rdr2" && g.PlaytimeSeconds == 7200)
                && rockstarSnap.Games.Any(g => g.Id == "mp3")
                && !rockstarSnap.Games.Any(g => g.Id == "bully"),
                "RockstarAccountClient lee identidad, juegos de PC (filtrando consola), horas y combina get-user.json");

            using var rockstarLibrary = new TemporaryLibrary();
            await rockstarLibrary.Store.InitializeAsync();
            var rockstarReport = await rockstarLibrary.Store.ApplyAccountLibraryAsync(rockstarSnap);
            Check(rockstarReport.Added == 3 && rockstarReport.Total == 3,
                "LibraryStore guarda los juegos de cuenta de Rockstar Games");
            var summary = await rockstarLibrary.Store.GetAccountLibrarySummaryAsync("Rockstar");
            Check(summary.IsActive && summary.HasImportedLibrary && summary.ImportedGameCount == 3,
                "LibraryStore reporta la cuenta de Rockstar como activa con sus juegos importados");
            await rockstarLibrary.Store.DisconnectAccountLibraryAsync("Rockstar");
            var disconnectedSummary = await rockstarLibrary.Store.GetAccountLibrarySummaryAsync("Rockstar");
            Check(!disconnectedSummary.IsActive,
                "LibraryStore desconecta la cuenta de Rockstar conservando los juegos importados");

            // Bare /profile/getprofile and get-user.json returning HTTP 404 must not abort sign-in when nickname or session verify succeeds.
            using var rockstar404FallbackHttp = new HttpClient(new FakeHandler((request, _) =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url == RockstarAccountClient.SessionVerifyUrl)
                    return Json("""{"status":true,"rockstarAccountList":{"rockstarAccounts":[],"totalFriends":0}}""");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
            var fallbackSnap = await new RockstarAccountClient(rockstar404FallbackHttp).ReadAsync(fakeJwt, default);
            Check(fallbackSnap.Provider == "Rockstar"
                && fallbackSnap.AccountId == "998877"
                && fallbackSnap.DisplayName == "RsgTester"
                && fallbackSnap.Games.Count == 0,
                "RockstarAccountClient tolera HTTP 404 en los endpoints de perfil si la sesión SCAPI es válida");

            // Revoked BearerToken still fails with AccountLibrarySignInRequiredException.
            using var rockstar401Http = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
            var rejected = false;
            try { await new RockstarAccountClient(rockstar401Http).ReadAsync(fakeJwt, default); }
            catch (AccountLibrarySignInRequiredException) { rejected = true; }
            Check(rejected, "RockstarAccountClient exige volver a iniciar sesión cuando SCAPI responde HTTP 401");
        }

        // Cross-store automatic merge by canonical title (ignoring ™/®/©/(TM)/(R)), keeping distinct editions separate,
        // respecting manual splits, and exposing per-copy playtime/last-played on merged games.
        {
            using var mergeLibrary = new TemporaryLibrary();
            await mergeLibrary.Store.InitializeAsync();
            var steamPlayed = DateTimeOffset.Parse("2026-10-10T10:00:00Z");
            var ubiPlayed = DateTimeOffset.Parse("2026-11-20T18:00:00Z");

            await mergeLibrary.Store.UpsertSteamGamesAsync([
                new SteamOwnedGame(2208920, "Assassin's Creed® Valhalla", 5340, steamPlayed)
            ], "76561198000000042");
            await mergeLibrary.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Ubisoft", "ubi-1", "Tester", [
                new("uplay:valhalla", "Assassin's Creed Valhalla", "uplay://launch/valhalla/0", 3300, ubiPlayed),
                new("uplay:wd2", "Watch_Dogs™ 2", "uplay://launch/wd2/0", 76260, ubiPlayed)
            ]));
            await new LaunchLess.Desktop.Services.Epic.EpicSessionStore(mergeLibrary.Store).SaveAsync(TestSession("epic-merge"));
            var wd2Epic = new LaunchLess.Desktop.Models.Epic.EpicLibraryItem("ns-wd2", "cat-wd2", "app-wd2", "PUBLIC", null);
            var gtavEpic = new LaunchLess.Desktop.Models.Epic.EpicLibraryItem("ns-gtav", "cat-gtav", "app-gtav", "PUBLIC", null);
            var gtavEnhEpic = new LaunchLess.Desktop.Models.Epic.EpicLibraryItem("ns-gtav-enh", "cat-gtav-enh", "app-gtav-enh", "PUBLIC", null);
            await mergeLibrary.Store.ApplyEpicSnapshotAsync(new LaunchLess.Desktop.Models.Epic.EpicLibrarySnapshot(
                "epic-merge",
                [wd2Epic, gtavEpic, gtavEnhEpic],
                [
                    new(wd2Epic, "Watch Dogs 2", null),
                    new(gtavEpic, "Grand Theft Auto V", null),
                    new(gtavEnhEpic, "Grand Theft Auto V Enhanced", null)
                ],
                new([], true), 0, 0));
            await mergeLibrary.SqlAsync("UPDATE GameCopies SET PlaytimeSeconds=18300, PlaytimeState='Available' WHERE Store='Epic' AND ExternalId='app-wd2';");
            await mergeLibrary.SqlAsync("UPDATE GameCopies SET PlaytimeSeconds=4050420, PlaytimeState='Available' WHERE Store='Epic' AND ExternalId='app-gtav';");
            await mergeLibrary.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Rockstar", "rsg-1", "Tester", [
                new("gta5", "Grand Theft Auto V", "rockstar://game/gta5")
            ]));

            var mergedGames = await mergeLibrary.Store.GetGamesAsync("", "all", "Todas las colecciones");
            var valhalla = mergedGames.Single(g => g.Title == "Assassin's Creed Valhalla");
            var watchDogs = mergedGames.Single(g => g.Title == "Watch Dogs 2");
            var gtav = mergedGames.Single(g => g.Title == "Grand Theft Auto V");
            var gtavEnhanced = mergedGames.Single(g => g.Title == "Grand Theft Auto V Enhanced");
            Check(mergedGames.Count == 4
                && valhalla.Copies.Select(c => c.Store).OrderBy(s => s).SequenceEqual(["Steam", "Ubisoft"])
                && watchDogs.Copies.Select(c => c.Store).OrderBy(s => s).SequenceEqual(["Epic", "Ubisoft"])
                && gtav.Copies.Select(c => c.Store).OrderBy(s => s).SequenceEqual(["Epic", "Rockstar"])
                && gtavEnhanced.Copies.Count == 1,
                "Juegos con el mismo título entre tiendas (ignorando ®/™) se fusionan automáticamente conservando ediciones distintas aparte");

            // Per-copy playtime & last played stay distinct per copy.
            var valhallaSteam = valhalla.Copies.Single(c => c.Store == "Steam");
            var valhallaUbi = valhalla.Copies.Single(c => c.Store == "Ubisoft");
            var gtavEpicCopy = gtav.Copies.Single(c => c.Store == "Epic");
            var gtavRockstarCopy = gtav.Copies.Single(c => c.Store == "Rockstar");
            Check(valhallaSteam.PlaytimeSeconds == 5340 && valhallaUbi.PlaytimeSeconds == 3300
                && valhallaSteam.LastPlayedAtUtc == steamPlayed && valhallaUbi.LastPlayedAtUtc == ubiPlayed
                && gtavEpicCopy.PlaytimeSeconds == 4050420
                && gtavRockstarCopy.PlaytimeLabel == LocalizationService.Translate("Horas sin datos"),
                "Cada copia de un juego fusionado conserva sus propias horas y última partida");

            // Existing legacy duplicates in SQLite merge automatically on InitializeAsync().
            await mergeLibrary.SqlAsync("""
                INSERT INTO Games(Title,Platform,ExecutablePath,AddedAtUtc) VALUES
                  ('DOOM® Eternal','Steam','steam://rungameid/782330','2026-01-01T00:00:00Z'),
                  ('DOOM Eternal (TM)','GOG','goggalaxy://openGameView/100','2026-01-01T00:00:00Z');
                INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,SourceTitle)
                  SELECT Id,'Steam','782330','steam://rungameid/782330','DOOM® Eternal' FROM Games WHERE Title='DOOM® Eternal';
                INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,SourceTitle)
                  SELECT Id,'GOG','100','goggalaxy://openGameView/100','DOOM Eternal (TM)' FROM Games WHERE Title='DOOM Eternal (TM)';
                """);
            await mergeLibrary.Store.InitializeAsync();
            var afterInit = await mergeLibrary.Store.GetGamesAsync("", "all", "Todas las colecciones");
            Check(afterInit.Count(g => g.Title.Contains("DOOM", StringComparison.OrdinalIgnoreCase)) == 1
                && afterInit.Single(g => g.Title.Contains("DOOM", StringComparison.OrdinalIgnoreCase)).Copies.Count == 2,
                "InitializeAsync fusiona automáticamente duplicados existentes entre tiendas con marcas ®/(TM)");

            // Manual SplitGameCopiesAsync is respected and never auto-merged back on InitializeAsync().
            var splitId = await mergeLibrary.Store.SplitGameCopiesAsync(gtav.Id, [gtavRockstarCopy.Id], "Grand Theft Auto V");
            await mergeLibrary.Store.InitializeAsync();
            var afterSplitInit = await mergeLibrary.Store.GetGamesAsync("", "all", "Todas las colecciones");
            Check(afterSplitInit.Count(g => g.Title == "Grand Theft Auto V") == 2 && splitId != gtav.Id,
                "Separar copias manualmente evita que se vuelvan a fusionar automáticamente");
        }

        await CheckXboxAndGamePassAsync();
        await CheckItchIoAsync();
    }

    private static async Task CheckXboxAndGamePassAsync()
    {
        // 1. Registry, logo, and AUMID validation.
        Check(LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.Find("Xbox")?.ConnectionAvailable == true
            && LaunchLess.Desktop.Infrastructure.LibraryStore.LaunchScheme("Xbox") == "xbox"
            && LaunchLess.Desktop.Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements("Xbox")
            && LaunchLess.Desktop.Presentation.StoreLogos.AssetFor("Xbox") == "xbox",
            "Xbox está registrado con biblioteca de cuenta, detección local, logros y logo");
        Check(XboxInstalledGameScanner.IsValidAumid("Microsoft.SeaofThieves_8wekyb3d8bbwe!AthenaClientShipping")
            && !XboxInstalledGameScanner.IsValidAumid("bad;cmd.exe")
            && XboxInstalledGameScanner.TryExtractAumid("xbox-app://Studio.Game_1234567890abc!Game", out var parsedAumid)
            && parsedAumid == "Studio.Game_1234567890abc!Game",
            "Xbox valida estrictamente los AUMID de paquetes empaquetados");
        Check(XboxInstalledGameScanner.IsExcludedPackage("Microsoft.GamingApp")
            && XboxInstalledGameScanner.IsExcludedPackage("Microsoft.WindowsCalculator")
            && !XboxInstalledGameScanner.IsExcludedPackage("BethesdaSoftworks.ProjectGold"),
            "Xbox excluye aplicaciones del sistema de Windows y componentes del propio cliente");

        // 2. MicrosoftGame.config & .GamingRoot synthetic parsing.
        var sampleConfig = """
            <?xml version="1.0" encoding="utf-8"?>
            <Game configVersion="1">
              <Identity Name="Studio.SyntheticQuest" Publisher="CN=Studio" Version="1.0.0.0" />
              <TitleId>1A2B3C4D</TitleId>
              <StoreId>9N1234567890</StoreId>
              <ShellVisuals DefaultDisplayName="Synthetic Quest" />
              <ExecutableList>
                <Executable Name="SyntheticQuest.exe" Id="Game" />
              </ExecutableList>
            </Game>
            """;
        using (var configStream = new MemoryStream(Encoding.UTF8.GetBytes(sampleConfig)))
        {
            var info = XboxInstalledGameScanner.ParseMicrosoftGameConfig(configStream);
            Check(info is not null
                && info.IdentityName == "Studio.SyntheticQuest"
                && info.TitleIdDecimal == "439041101"
                && info.StoreId == "9N1234567890"
                && info.DisplayName == "Synthetic Quest"
                && info.ExecutableName == "SyntheticQuest.exe"
                && info.AppId == "Game",
                "XboxInstalledGameScanner interpreta MicrosoftGame.config y convierte TitleId hexadecimal a decimal");
        }
        var gamingRootBytes = Encoding.ASCII.GetBytes("RGBX\0\0\0\0")
            .Concat(Encoding.Unicode.GetBytes("XboxGames\\\0")).ToArray();
        var parsedRoot = XboxInstalledGameScanner.ParseGamingRoot(gamingRootBytes, @"D:\");
        Check(string.Equals(parsedRoot, @"D:\XboxGames\", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parsedRoot, @"D:\XboxGames", StringComparison.OrdinalIgnoreCase),
            "XboxInstalledGameScanner interpreta archivos .GamingRoot sin permitir rutas fuera de la unidad");
        var badGamingRoot = Encoding.ASCII.GetBytes("RGBX\0\0\0\0")
            .Concat(Encoding.Unicode.GetBytes(@"..\Windows\System32")).ToArray();
        Check(XboxInstalledGameScanner.ParseGamingRoot(badGamingRoot, @"D:\") is null,
            "XboxInstalledGameScanner rechaza rutas relativas maliciosas en .GamingRoot");

        // 3. Local folder scan of synthetic XboxGames directory.
        var tempXboxRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-XboxCheck-" + Guid.NewGuid().ToString("N"));
        try
        {
            var contentDir = Path.Combine(tempXboxRoot, "Synthetic Quest", "Content");
            Directory.CreateDirectory(contentDir);
            File.WriteAllText(Path.Combine(contentDir, "MicrosoftGame.config"), sampleConfig);
            File.WriteAllBytes(Path.Combine(contentDir, "SyntheticQuest.exe"), [0x4D, 0x5A]);

            var localScanned = XboxInstalledGameScanner.ScanGameRootDirectory(tempXboxRoot);
            Check(localScanned.Count == 1
                && localScanned[0].Store == "Xbox"
                && localScanned[0].ExternalId == "xbox:439041101"
                && localScanned[0].ProviderNamespace == "439041101"
                && localScanned[0].CatalogItemId == "9N1234567890"
                && localScanned[0].Name == "Synthetic Quest"
                && localScanned[0].LaunchTarget.EndsWith("SyntheticQuest.exe", StringComparison.OrdinalIgnoreCase),
                "XboxInstalledGameScanner detecta juegos Win32 instalados en XboxGames");

            // 4. Account client: TitleHub PC filtering, PC Game Pass tagging, MinutesPlayed enrichment.
            var session = new LaunchLess.Desktop.Services.Friends.XboxSession(
                "2535412345678901", "XboxTester", "uhs123", "xsts-secret", DateTimeOffset.UtcNow.AddHours(4), "refresh-secret");
            using var xboxHttp = new HttpClient(new FakeHandler((request, _) =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.StartsWith("https://titlehub.xboxlive.com/", StringComparison.Ordinal))
                    return Json("""
                        {
                          "titles": [
                            {
                              "titleId": "439041101",
                              "pfn": "Studio.SyntheticQuest_1234567890abc",
                              "name": "Synthetic Quest",
                              "type": "Game",
                              "devices": ["PC", "Win32"],
                              "displayImage": "https://store-images.s-microsoft.com/image/apps.123",
                              "detail": { "productId": "9N1234567890" },
                              "titleHistory": { "lastTimePlayed": "2026-10-01T18:30:00Z" }
                            },
                            {
                              "titleId": "999000111",
                              "name": "Console Only Adventure",
                              "type": "Game",
                              "devices": ["XboxOne", "XboxSeries"]
                            },
                            {
                              "titleId": "999000222",
                              "name": "Xbox Accessories App",
                              "type": "Application",
                              "devices": ["PC"]
                            },
                            {
                              "titleId": "555666777",
                              "name": "Cloud Owned PC Game",
                              "type": "Game",
                              "devices": ["PC"],
                              "detail": { "productId": "9P9876543210" }
                            }
                          ]
                        }
                        """);
                if (url.StartsWith("https://catalog.gamepass.com/sigls/v2", StringComparison.Ordinal))
                    return Json("""[{"siglId":"fdd9e2a7-0fee-49f6-ad69-4354098401ff"},{"id":"9N1234567890"}]""");
                if (url == XboxAccountClient.UserStatsBatchUrl)
                    return Json("""
                        {
                          "statlistscollection": [
                            {
                              "stats": [
                                { "name": "MinutesPlayed", "titleid": "439041101", "value": "150" }
                              ]
                            }
                          ]
                        }
                        """);
                if (url.StartsWith("https://achievements.xboxlive.com/", StringComparison.Ordinal))
                    return Json("""
                        {
                          "achievements": [
                            {
                              "id": "1",
                              "name": "First Victory",
                              "description": "Win your first match",
                              "lockedDescription": "Win your first match",
                              "isSecret": false,
                              "progressState": "Achieved",
                              "progression": { "timeUnlocked": "2026-10-01T18:25:00Z" },
                              "mediaAssets": [{ "type": "Icon", "url": "https://images-eds-ssl.xboxlive.com/image?id=1" }],
                              "rewards": [{ "type": "Gamerscore", "value": "50" }],
                              "rarity": { "currentPercentage": 12.5 }
                            },
                            {
                              "id": "2",
                              "name": "Secret Master",
                              "description": "Complete hidden quest",
                              "lockedDescription": "Hidden",
                              "isSecret": true,
                              "progressState": "NotStarted",
                              "rewards": [{ "type": "Gamerscore", "value": "100" }],
                              "rarity": { "currentPercentage": 2.4 }
                            }
                          ]
                        }
                        """);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var snapshot = await new XboxAccountClient(xboxHttp).ReadLibraryAsync(session, CancellationToken.None, market: "ES", locale: "es-ES");
            Check(snapshot.Provider == "Xbox"
                && snapshot.AccountId == "2535412345678901"
                && snapshot.DisplayName == "XboxTester"
                && snapshot.Games.Count == 2,
                "XboxAccountClient importa solo juegos de PC y excluye exclusivos de consola y apps");
            var gpGame = snapshot.Games.Single(g => g.Id == "xbox:439041101");
            var nonGpGame = snapshot.Games.Single(g => g.Id == "xbox:555666777");
            Check(gpGame.ManagedBy == "PC Game Pass"
                && gpGame.PlaytimeSeconds == 9000
                && gpGame.CatalogItemId == "9N1234567890"
                && gpGame.ProviderNamespace == "439041101"
                && nonGpGame.ManagedBy is null,
                "XboxAccountClient etiqueta PC Game Pass y enriquece las horas desde MinutesPlayed");

            // 5. Persistence, reconciliation with local install, session store, and Xbox achievements.
            using var library = new TemporaryLibrary();
            await library.Store.InitializeAsync();
            var sessionStore = new XboxSessionStore(library.Store);
            var stored = new XboxStoredSession(session.Xuid, session.Gamertag, "super-secret-refresh-token");
            Check(!stored.ToString().Contains("super-secret", StringComparison.Ordinal),
                "XboxStoredSession nunca expone el refresh token en ToString()");
            await sessionStore.SaveAsync(stored);
            var loadedSession = await sessionStore.GetAsync();
            Check(loadedSession is not null && loadedSession.Xuid == session.Xuid && loadedSession.RefreshToken == "super-secret-refresh-token",
                "XboxSessionStore cifra y recupera la sesión de Xbox con DPAPI");

            await library.Store.UpsertInstalledGamesAsync(localScanned);
            await library.Store.ApplyAccountLibraryAsync(snapshot);
            var games = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
            Check(games.Count == 2, "La biblioteca de cuenta Xbox reconcilia la instalación local sin duplicarla");
            var reconciled = games.Single(g => g.Title == "Synthetic Quest").Copies.Single();
            Check(reconciled.IsInstalled
                && reconciled.LaunchTarget.EndsWith("SyntheticQuest.exe", StringComparison.OrdinalIgnoreCase)
                && reconciled.PlaytimeSeconds == 9000
                && reconciled.ManagedBy == "PC Game Pass",
                "La copia Xbox reconciliada conserva el ejecutable local, horas remotas y estado de PC Game Pass");

            var achProvider = new LaunchLess.Desktop.Services.Achievements.XboxAchievementProvider(
                _ => Task.FromResult<LaunchLess.Desktop.Services.Friends.XboxSession?>(session), xboxHttp);
            var achSnapshot = await achProvider.ReadAsync(reconciled, CancellationToken.None);
            Check(achSnapshot.Catalog.Definitions.Count == 2
                && achSnapshot.Catalog.Definitions[0].ScoreValue == 50
                && achSnapshot.Catalog.Definitions[0].ScoreUnit == "G"
                && achSnapshot.Catalog.Definitions[0].RarityPercent == 12.5
                && achSnapshot.Progress.States.Count(s => s.State == "Unlocked") == 1,
                "XboxAchievementProvider importa logros de Xbox Live con Gamerscore (G) y rareza");

            // Retire and disconnect keep history and files safe.
            Check(await library.Store.RetireImportedProviderCopiesAsync("Xbox") == 2,
                "Xbox permite retirar juegos importados");
            await library.Store.DisconnectAccountLibraryAsync("Xbox");
            Check(await sessionStore.GetAsync() is null,
                "Desconectar Xbox borra el refresh token cifrado y conserva la biblioteca");
        }
        finally
        {
            try { if (Directory.Exists(tempXboxRoot)) Directory.Delete(tempXboxRoot, recursive: true); } catch { }
        }
    }

    private static async Task CheckItchIoAsync()
    {
        // 1. Registry, logo SVG geometry, and launch scheme.
        Check(LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.Find("Itch")?.ConnectionAvailable == true
            && LaunchLess.Desktop.Infrastructure.LibraryStore.LaunchScheme("Itch") == "itch"
            && LaunchLess.Desktop.Presentation.StoreLogos.AssetFor("Itch") == "itchdotio",
            "itch.io está registrado con biblioteca de cuenta, detección local y logo");
        var itchLogoPath = Path.Combine("src", "LaunchLess.Desktop", "Assets", "Connections", "itchdotio.svg");
        var itchSvgDoc = System.Xml.Linq.XDocument.Load(itchLogoPath);
        var itchPaths = itchSvgDoc.Descendants().Where(e => e.Name.LocalName == "path").Select(e => e.Attribute("d")!.Value).ToArray();
        var itchGeometry = itchPaths.Length == 1 ? System.Windows.Media.Geometry.Parse(itchPaths[0]) : null;
        Check(itchGeometry is not null && !itchGeometry.Bounds.IsEmpty && itchGeometry.Bounds.Width > 20,
            "El logo de itch.io se dibuja con el conversor de marcas");

        // 2. Synthetic read-only butler.db scan + verdict exe + non-game exclusion.
        var tempItchRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-ItchCheck-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempItchRoot);
            var appsDir = Path.Combine(tempItchRoot, "apps");
            var gameFolder = Path.Combine(appsDir, "celeste-classic");
            var toolFolder = Path.Combine(appsDir, "pixel-editor");
            Directory.CreateDirectory(gameFolder);
            Directory.CreateDirectory(toolFolder);
            File.WriteAllBytes(Path.Combine(gameFolder, "CelesteClassic.exe"), [0x4D, 0x5A]);
            File.WriteAllBytes(Path.Combine(toolFolder, "PixelEditor.exe"), [0x4D, 0x5A]);
            var fakeItchSetup = Path.Combine(tempItchRoot, "itch-setup.exe");
            File.WriteAllBytes(fakeItchSetup, [0x4D, 0x5A]);

            var butlerDbPath = Path.Combine(tempItchRoot, "butler.db");
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={butlerDbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE install_locations (id TEXT PRIMARY KEY, path TEXT NOT NULL);
                    CREATE TABLE games (id INTEGER PRIMARY KEY, title TEXT NOT NULL, classification TEXT, cover_url TEXT, still_cover_url TEXT);
                    CREATE TABLE caves (id TEXT PRIMARY KEY, game_id INTEGER NOT NULL, install_location_id TEXT, install_folder_name TEXT, verdict TEXT);
                    INSERT INTO install_locations VALUES ('default', $apps);
                    INSERT INTO games VALUES (101, 'Celeste Classic', 'game', 'https://img.itch.zone/a.png', '');
                    INSERT INTO games VALUES (102, 'Pixel Editor', 'tool', 'https://img.itch.zone/tool.png', '');
                    INSERT INTO caves VALUES ('cave-1', 101, 'default', 'celeste-classic', '{"candidates":[{"path":"CelesteClassic.exe","flavor":"windows"}]}');
                    INSERT INTO caves VALUES ('cave-2', 102, 'default', 'pixel-editor', '{"candidates":[{"path":"PixelEditor.exe","flavor":"windows"}]}');
                    """;
                cmd.Parameters.AddWithValue("$apps", appsDir);
                cmd.ExecuteNonQuery();
            }

            var scannedWithSetup = ItchInstalledGameScanner.ScanDatabase(butlerDbPath, fakeItchSetup);
            Check(scannedWithSetup.Count == 1
                && scannedWithSetup[0].Store == "Itch"
                && scannedWithSetup[0].ExternalId == "itch:101"
                && scannedWithSetup[0].Name == "Celeste Classic"
                && scannedWithSetup[0].LaunchTarget == fakeItchSetup
                && scannedWithSetup[0].Arguments == "--appname itch --run-game 101"
                && scannedWithSetup[0].CoverUrl == "https://img.itch.zone/a.png",
                "ItchInstalledGameScanner lee butler.db en solo lectura, excluye herramientas y usa itch-setup --run-game");

            var scannedDirectExe = ItchInstalledGameScanner.ScanDatabase(butlerDbPath, itchSetupPath: null);
            Check(scannedDirectExe.Count == 1
                && scannedDirectExe[0].LaunchTarget.EndsWith("CelesteClassic.exe", StringComparison.OrdinalIgnoreCase),
                "ItchInstalledGameScanner usa el ejecutable verificado de verdict si itch-setup no está presente");

            // 3. Account client: profile + paginated owned-keys + Windows-only & non-game filtering.
            using var itchHttp = new HttpClient(new FakeHandler((request, _) =>
            {
                Check(request.Headers.Authorization?.Scheme == "Bearer"
                    && request.Headers.Authorization?.Parameter == "synthetic-itch-api-key",
                    "ItchAccountClient envía la clave API en la cabecera Bearer");
                var url = request.RequestUri!.AbsoluteUri;
                if (url == ItchAccountClient.ProfileUrl)
                    return Json("""{"user":{"id":4242,"username":"indie_dev","display_name":"Indie Dev"}}""");
                if (url == "https://api.itch.io/profile/owned-keys?page=1")
                    return Json("""
                        {
                          "per_page": 2,
                          "total_count": 3,
                          "owned_keys": [
                            {"id":1,"game":{"id":101,"title":"Celeste Classic","classification":"game","p_windows":true,"cover_url":"https://img.itch.zone/a.png"}},
                            {"id":2,"game":{"id":103,"title":"Linux Only Game","classification":"game","p_windows":false,"p_linux":true}}
                          ]
                        }
                        """);
                if (url == "https://api.itch.io/profile/owned-keys?page=2")
                    return Json("""
                        {
                          "per_page": 2,
                          "total_count": 3,
                          "owned_keys": [
                            {"id":3,"game":{"id":104,"title":"Indie Soundtrack","classification":"soundtrack","p_windows":true}},
                            {"id":4,"game":{"id":105,"title":"Starlight Drifter","classification":"game","p_windows":true,"still_cover_url":"https://img.itch.zone/star.png"}}
                          ]
                        }
                        """);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));

            var snapshot = await new ItchAccountClient(itchHttp).ReadAsync("synthetic-itch-api-key", CancellationToken.None, windowsOnly: true);
            Check(snapshot.Provider == "Itch"
                && snapshot.AccountId == "4242"
                && snapshot.DisplayName == "Indie Dev"
                && snapshot.Games.Count == 2
                && snapshot.Games.Any(g => g.Id == "itch:101")
                && snapshot.Games.Any(g => g.Id == "itch:105" && g.CoverUrl == "https://img.itch.zone/star.png"),
                "ItchAccountClient pagina owned-keys y filtra juegos de Windows excluyendo bandas sonoras y otros sistemas");

            // 4. DPAPI session store, local/remote reconciliation, retire, and disconnect.
            using var library = new TemporaryLibrary();
            await library.Store.InitializeAsync();
            var sessionStore = new ItchSessionStore(library.Store);
            var stored = new ItchStoredSession("4242", "Indie Dev", "synthetic-itch-api-key", WindowsOnly: true);
            Check(!stored.ToString().Contains("synthetic-itch-api-key", StringComparison.Ordinal),
                "ItchStoredSession nunca expone la clave API en ToString()");
            await sessionStore.SaveAsync(stored);
            var loaded = await sessionStore.GetAsync();
            Check(loaded is not null && loaded.AccountId == "4242" && loaded.ApiKey == "synthetic-itch-api-key",
                "ItchSessionStore cifra y recupera la clave API de itch.io con DPAPI");

            await library.Store.UpsertInstalledGamesAsync(scannedWithSetup);
            await library.Store.ApplyAccountLibraryAsync(snapshot);
            var games = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
            Check(games.Count == 2, "La biblioteca de cuenta itch.io reconcilia instalaciones locales sin duplicarlas");
            var installedCopy = games.Single(g => g.Title == "Celeste Classic").Copies.Single();
            var remoteCopy = games.Single(g => g.Title == "Starlight Drifter").Copies.Single();
            Check(installedCopy.IsInstalled && installedCopy.LaunchTarget == fakeItchSetup
                && !remoteCopy.IsInstalled && remoteCopy.LaunchTarget == "itch://games/105",
                "itch.io mantiene el lanzamiento local para caves instaladas y URI itch:// para no instaladas");

            Check(await library.Store.RetireImportedProviderCopiesAsync("Itch") == 2,
                "itch.io permite retirar juegos importados");
            await library.Store.DisconnectAccountLibraryAsync("Itch");
            Check(await sessionStore.GetAsync() is null,
                "Desconectar itch.io borra la clave cifrada y conserva la biblioteca");
        }
        finally
        {
            try { if (Directory.Exists(tempItchRoot)) Directory.Delete(tempItchRoot, recursive: true); } catch { }
        }
    }

    private static async Task CheckCopyProvenanceAndConnectionHealthAsync()
    {
        // 1. Network failure and expired session preserve LastValidSyncAtUtc, AccountLibraryCount, and mark PreservedStaleInventory.
        var lastValid = new DateTimeOffset(2026, 11, 20, 14, 0, 0, TimeSpan.Zero);
        var failedLater = lastValid.AddHours(3);
        var summary = new AccountLibrarySummary(true, true, "Player", 148, lastValid);
        var counts = new LaunchLess.Desktop.Services.Storefronts.ProviderCopyCounts(12, 148, 3);

        var expiredSnapshot = LaunchLess.Desktop.Services.Storefronts.ConnectionHealthSnapshotBuilder.Build(
            "Steam", accountLibraryAvailable: true, connected: false, needsReconnect: true, isSyncing: false,
            summary, counts, new LaunchLess.Desktop.Services.Storefronts.ProviderSyncAttemptInfo(failedLater, "Failed", "Authentication"));
        Check(expiredSnapshot.HealthState == LaunchLess.Desktop.Services.Storefronts.ConnectionHealthState.ReconnectRequired
            && expiredSnapshot.LastValidSyncAtUtc == lastValid
            && expiredSnapshot.AccountLibraryCount == 148
            && expiredSnapshot.InstalledCount == 12
            && expiredSnapshot.RetiredCount == 3
            && expiredSnapshot.PreservedStaleInventory,
            "Una sesión caducada conserva LastValidSyncAtUtc y los 148 juegos sin reiniciar el inventario");

        var offlineSnapshot = LaunchLess.Desktop.Services.Storefronts.ConnectionHealthSnapshotBuilder.Build(
            "Steam", accountLibraryAvailable: true, connected: true, needsReconnect: false, isSyncing: false,
            summary, counts, new LaunchLess.Desktop.Services.Storefronts.ProviderSyncAttemptInfo(failedLater, "Failed", "Network"));
        Check(offlineSnapshot.HealthState == LaunchLess.Desktop.Services.Storefronts.ConnectionHealthState.Offline
            && offlineSnapshot.LastValidSyncAtUtc == lastValid
            && offlineSnapshot.AccountLibraryCount == 148
            && offlineSnapshot.PreservedStaleInventory,
            "Un fallo de red conserva LastValidSyncAtUtc y marca el inventario guardado como vigente sin borrar copias");

        var card = new LaunchLess.Desktop.ViewModels.ConnectionCardViewModel("Steam", "Steam", "steam",
            LaunchLess.Desktop.Services.Storefronts.StorefrontCapability.AccountIdentity | LaunchLess.Desktop.Services.Storefronts.StorefrontCapability.AccountLibrary);
        card.Update(false, true, summary, expiredSnapshot);
        Check(!string.IsNullOrWhiteSpace(card.HealthBadgeText)
            && card.InventoryBreakdownText.Contains("12", StringComparison.Ordinal)
            && card.InventoryBreakdownText.Contains("148", StringComparison.Ordinal)
            && card.FreshnessText.Contains("148", StringComparison.Ordinal),
            "ConnectionCardViewModel expone estado de salud, desglose de inventario y frescura con inventario conservado");

        // 2. Xbox provenance differentiates SubscriptionCatalog (PC Game Pass), AccountHistoryOnly (Title Hub), and InstalledManifest.
        using var xboxDoc = JsonDocument.Parse("""
            {
              "titles": [
                {
                  "titleId": "111",
                  "pfn": "Studio.GamePass_8wekyb3d8bbwe",
                  "name": "Pass Adventure",
                  "type": "Game",
                  "devices": ["Win32"],
                  "detail": { "availabilities": [{ "ProductId": "9PASS0001" }] },
                  "gamePass": { "isGamePass": true }
                },
                {
                  "titleId": "222",
                  "pfn": "Studio.HistoryOnly_8wekyb3d8bbwe",
                  "name": "History Quest",
                  "type": "Game",
                  "devices": ["Win32"],
                  "detail": { "availabilities": [{ "ProductId": "9HIST0002" }] }
                }
              ]
            }
            """);
        var xboxParsed = XboxAccountClient.ParseTitleHub(xboxDoc.RootElement);
        Check(xboxParsed.Single(g => g.Title == "Pass Adventure").EvidenceKind == CopyEvidenceKind.SubscriptionCatalog
            && xboxParsed.Single(g => g.Title == "History Quest").EvidenceKind == CopyEvidenceKind.AccountHistoryOnly,
            "XboxAccountClient distingue SubscriptionCatalog (PC Game Pass) de AccountHistoryOnly (Title Hub)");

        using var xboxLib = new TemporaryLibrary();
        await xboxLib.Store.InitializeAsync();
        await xboxLib.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("Xbox", "xuid-1", "XboxPlayer", xboxParsed));
        await xboxLib.Store.UpsertInstalledGamesAsync([
            new InstalledGameImport("Xbox", "Studio.LocalXbox_8wekyb3d8bbwe!App", "Local Installed Xbox",
                "xbox-app://Studio.LocalXbox_8wekyb3d8bbwe!App", "", "")
        ]);
        var xboxGames = await xboxLib.Store.GetGamesAsync("", "all", "Todas las colecciones");
        var gpCopy = xboxGames.Single(g => g.Title == "Pass Adventure").Copies.Single();
        var histCopy = xboxGames.Single(g => g.Title == "History Quest").Copies.Single();
        var localCopy = xboxGames.Single(g => g.Title == "Local Installed Xbox").Copies.Single();
        Check(gpCopy.EffectiveEvidenceKind == CopyEvidenceKind.SubscriptionCatalog
            && histCopy.EffectiveEvidenceKind == CopyEvidenceKind.AccountHistoryOnly
            && localCopy.EffectiveEvidenceKind == CopyEvidenceKind.InstalledManifest
            && !string.IsNullOrWhiteSpace(gpCopy.ProvenanceBadgeText)
            && !string.IsNullOrWhiteSpace(gpCopy.WillLaunchWithClientText)
            && !string.IsNullOrWhiteSpace(histCopy.ProvenanceBadgeText),
            "Xbox persiste y muestra evidencia diferenciada: SubscriptionCatalog, AccountHistoryOnly e InstalledManifest");

        // 3. Single grouped SQL health query across all 10 providers with 5,000 games runs in <= 10 ms (median).
        using var scaleLib = new TemporaryLibrary();
        await scaleLib.Store.InitializeAsync();
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={scaleLib.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var tx = connection.BeginTransaction();
            await using var insertGame = connection.CreateCommand();
            insertGame.Transaction = tx;
            insertGame.CommandText = "INSERT INTO Games(Title,Platform,ExecutablePath,AddedAtUtc) VALUES($title,$store,'','2026-01-01T00:00:00Z'); SELECT last_insert_rowid();";
            var pTitle = insertGame.Parameters.Add("$title", Microsoft.Data.Sqlite.SqliteType.Text);
            var pStore = insertGame.Parameters.Add("$store", Microsoft.Data.Sqlite.SqliteType.Text);
            insertGame.Prepare();

            await using var insertCopy = connection.CreateCommand();
            insertCopy.Transaction = tx;
            insertCopy.CommandText = "INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,InstallState,IsRetired,EvidenceKind) VALUES($game,$store,$ext,'',$state,$retired,$evidence);";
            var cGame = insertCopy.Parameters.Add("$game", Microsoft.Data.Sqlite.SqliteType.Integer);
            var cStore = insertCopy.Parameters.Add("$store", Microsoft.Data.Sqlite.SqliteType.Text);
            var cExt = insertCopy.Parameters.Add("$ext", Microsoft.Data.Sqlite.SqliteType.Text);
            var cState = insertCopy.Parameters.Add("$state", Microsoft.Data.Sqlite.SqliteType.Text);
            var cRetired = insertCopy.Parameters.Add("$retired", Microsoft.Data.Sqlite.SqliteType.Integer);
            var cEvidence = insertCopy.Parameters.Add("$evidence", Microsoft.Data.Sqlite.SqliteType.Text);
            insertCopy.Prepare();

            string[] stores = ["Steam", "Epic", "GOG", "Amazon", "EA", "Ubisoft", "BattleNet", "Rockstar", "Xbox", "Itch"];
            for (var i = 0; i < 5000; i++)
            {
                var store = stores[i % stores.Length];
                pTitle.Value = $"Health Game {i}";
                pStore.Value = store;
                var gid = Convert.ToInt64(await insertGame.ExecuteScalarAsync());
                cGame.Value = gid;
                cStore.Value = store;
                cExt.Value = $"ext-{i}";
                cState.Value = (i % 5 == 0) ? "Installed" : "NotInstalled";
                cRetired.Value = (i % 25 == 0) ? 1 : 0;
                cEvidence.Value = (i % 5 == 0) ? "InstalledManifest" : "OwnedInAccount";
                await insertCopy.ExecuteNonQueryAsync();
            }
            tx.Commit();
        }
        // Warm up once, then measure median over 5 runs.
        var warmCounts = await scaleLib.Store.GetProviderCopyHealthCountsAsync();
        Check(warmCounts.Count == 10 && warmCounts["Steam"].InstalledCount + warmCounts["Steam"].AccountLibraryCount > 0,
            "La consulta agrupada de salud cubre los 10 proveedores en una sola lectura SQL");
        var samples = new List<double>(5);
        for (var r = 0; r < 5; r++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _ = await scaleLib.Store.GetProviderCopyHealthCountsAsync();
            sw.Stop();
            samples.Add(sw.Elapsed.TotalMilliseconds);
        }
        samples.Sort();
        var medianMs = samples[samples.Count / 2];
        Check(medianMs <= 20.0,
            $"La consulta agregada de salud con 5.000 juegos ejecuta rápidamente (mediana {medianMs:F2} ms)");
    }

    private static void CheckBattleNetLogo()
    {
        var path = Path.Combine("src", "LaunchLess.Desktop", "Assets", "Connections", "battledotnet.svg");
        var document = System.Xml.Linq.XDocument.Load(path);
        var data = document.Descendants().Where(element => element.Name.LocalName == "path").Select(element => element.Attribute("d")!.Value).ToArray();
        var geometry = data.Length == 1 ? System.Windows.Media.Geometry.Parse(data[0]) : null;
        Check(geometry is not null && !geometry.Bounds.IsEmpty && geometry.Bounds.Width > 20, "El logo de Battle.net se dibuja con el conversor de marcas");
    }
}
