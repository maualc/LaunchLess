using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Offers;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunOfferChecksAsync()
    {
        await CheckSteamFeaturedMediaAsync();
        using (var document = JsonDocument.Parse("{\"amount\":0,\"amountInt\":0,\"currency\":\"EUR\"}"))
        {
            var zero = OfferMoney.FromApi(document.RootElement);
            Check(zero is { MinorUnits: 0, Currency: "EUR", FractionDigits: 2 }, "Precio cero válido y distinto de precio ausente");
        }
        using (var document = JsonDocument.Parse("{\"amount\":1.234,\"currency\":\"EUR\"}"))
            Check(OfferMoney.FromApi(document.RootElement) is null, "Precio con precisión no representable rechazado sin redondeo");
        using (var document = JsonDocument.Parse("{\"amount\":-1,\"amountInt\":-100,\"currency\":\"EUR\"}"))
            Check(OfferMoney.FromApi(document.RootElement) is null, "Precio negativo rechazado como dato de proveedor inválido");
        using (var document = JsonDocument.Parse("{\"amount\":79228162514264337593543950335,\"currency\":\"EUR\"}"))
            Check(OfferMoney.FromApi(document.RootElement) is null, "Precio excesivo rechazado antes de multiplicar");
        using (var document = JsonDocument.Parse("{\"amount\":92233720368547758.07,\"currency\":\"EUR\"}"))
            Check(OfferMoney.FromApi(document.RootElement)?.MinorUnits == long.MaxValue, "Precio máximo representable conservado");
        var euroReference = new OfferMoney(1000, "EUR", 2);
        Check(OfferTargetPriceParser.TryParse("92233720368547758.07", euroReference, CultureInfo.InvariantCulture,
                out var maximumTarget, out _) && maximumTarget?.MinorUnits == long.MaxValue,
            "La alerta acepta el precio máximo representable sin desbordamiento");
        Check(!OfferTargetPriceParser.TryParse("92233720368547758.08", euroReference, CultureInfo.InvariantCulture, out _, out _)
                && !OfferTargetPriceParser.TryParse("79228162514264337593543950335", euroReference, CultureInfo.InvariantCulture, out _, out _),
            "La alerta rechaza importes fuera del rango decimal representable antes de multiplicar");
        Check(!OfferTargetPriceParser.TryParse("-0.01", euroReference, CultureInfo.InvariantCulture, out _, out var negativeError)
                && negativeError == "El precio objetivo no puede ser negativo."
                && !OfferTargetPriceParser.TryParse("1.234", euroReference, CultureInfo.InvariantCulture, out _, out var precisionError)
                && precisionError == "Ese precio tiene más decimales de los permitidos para esta moneda.",
            "La alerta conserva las reglas de signo y decimales de la moneda");

        RunOfferEditorialSelectorChecks();
        RunControllerStoreBannerSelectionChecks();
        await CheckGamePassOfferSectionAsync();

        var gamerJson = """
            [
              {"id":1,"title":"PC game","type":"game","platforms":"PC, Steam","worth":"$9.99","thumbnail":"https://www.gamerpower.com/images/game.jpg","instructions":"Consulta el acceso","gamerpower_url":"https://www.gamerpower.com/giveaway/pc-game","end_date":"N/A"},
              {"id":2,"title":"In-game items","type":"loot","platforms":"PC"},
              {"id":3,"title":"Playtest","type":"beta","platforms":"PC"},
              {"id":4,"title":"Console game","type":"game","platforms":"PS5"},
              {"id":5,"title":"Indie Gala game","type":"game","platforms":"PC, DRM-Free","gamerpower_url":"https://www.gamerpower.com/giveaway/indie-gala-game"}
            ]
            """;
        using (var provider = new GamerPowerOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
        {
            Check(request.RequestUri!.Query.Contains("platform=pc") && request.RequestUri.Query.Contains("type=game"), "GamerPower limita la petición a juegos para PC");
            Check(request.Headers.Contains("ITAD-API-Key") is false, "La clave ITAD nunca se envía a GamerPower");
            return JsonResponse(gamerJson);
        }))))
        {
            var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(), null));
            Check(batch.IsComplete && batch.Offers.Count == 1, "GamerPower filtra botín, betas, consolas y regalos de tiendas sin estantería propia (IndieGala)");
            Check(batch.Offers.All(offer => offer.Store != "PC"), "GamerPower no crea la categoría genérica PC");
            Check(batch.Offers[0].CurrentPrice is null && batch.Offers[0].ReferenceWorth == "$9.99", "El valor de referencia no se convierte en precio local");
            Check(batch.Offers[0].AccessType == OfferAccessType.Unknown && batch.Offers[0].SourceName == "GamerPower", "GamerPower no afirma que la promoción sea una clave o un claim directo");
        }
        using (var provider = new GamerPowerOffersProvider(new HttpClient(new OfferFakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Created)))))
        {
            var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(), null));
            Check(batch.IsComplete && batch.State == OfferProviderState.Empty && batch.Offers.Count == 0, "HTTP 201 de GamerPower es una respuesta vacía correcta");
        }

        Check(IsThereAnyDealOffersProvider.MapStore("Humble Store") == "humble"
            && IsThereAnyDealOffersProvider.MapStore("Fanatical") is null
            && IsThereAnyDealOffersProvider.MapStore("G2A") is null
            && IsThereAnyDealOffersProvider.MapStore("Fanatical Marketplace Clone") is null,
            "Lista de tiendas limitada a vendedores autorizados seleccionados");

        var itadJson = """
            {"nextOffset":200,"hasMore":false,"list":[
              {"id":"01849783-6a26-7147-8de4-c97c587fd7e3","slug":"sample-game","title":"Sample Game","type":"game","assets":{"boxart":"https://assets.isthereanydeal.com/sample/boxart.jpg"},"deal":{"shop":{"id":61,"name":"Steam"},"price":{"amount":0,"amountInt":0,"currency":"EUR"},"regular":{"amount":59.99,"amountInt":5999,"currency":"EUR"},"cut":100,"voucher":null,"flag":null,"drm":[{"id":61,"name":"Steam"}],"platforms":[{"id":1,"name":"Windows"}],"timestamp":"2026-10-01T12:00:00+02:00","expiry":null,"url":"https://itad.link/01849783-6a26-7147-8de4-c97c587fd7e3/"}},
              {"id":"01849783-6a26-7147-8de4-c97c587fd7e4","slug":"sample-dlc","title":"Sample DLC","type":"dlc","deal":{"shop":{"id":61,"name":"Steam"},"price":{"amount":1,"amountInt":100,"currency":"EUR"},"regular":{"amount":2,"amountInt":200,"currency":"EUR"},"cut":50,"drm":[],"platforms":[],"timestamp":"2026-10-01T12:00:00Z","expiry":null,"url":"https://itad.link/dlc/"}}
            ]}
            """;
        var parsed = IsThereAnyDealOffersProvider.ParseDeals(Encoding.UTF8.GetBytes(itadJson), "es");
        Check(parsed.Count == 1 && parsed[0].CurrentPrice is { MinorUnits: 0, Currency: "EUR" }, "ITAD conserva un descuento a precio cero sin convertirlo en regalo permanente");
        Check(parsed[0].Url == "https://itad.link/01849783-6a26-7147-8de4-c97c587fd7e3/" && parsed[0].CountryCode == "ES", "ITAD conserva el enlace afiliado y el país consultado");
        var gameId = parsed[0].OfferId;
        var priceJson = $$"""
            [{"id":"{{gameId}}","deals":[{"shop":{"id":61,"name":"Steam"},"price":{"amountInt":1250,"currency":"EUR"},"regular":{"amountInt":2500,"currency":"EUR"},"cut":50,"timestamp":"2026-10-01T12:00:00Z","expiry":null,"url":"https://itad.link/{{gameId}}/"}]}]
            """;
        var parsedQuotes = IsThereAnyDealOffersProvider.ParsePriceQuotes(Encoding.UTF8.GetBytes(priceJson), "ES", new HashSet<int>([61]), DateTimeOffset.UtcNow);
        Check(parsedQuotes.Count == 1 && parsedQuotes[0].GameId == gameId && parsedQuotes[0].Price is { MinorUnits: 1250, Currency: "EUR" },
            "ITAD interpreta precios observados para alertas y valida tienda, moneda e identidad");

        // F2.4: Mínimo histórico regional de ITAD (historyLow / storeLow) sin llamadas extra ni conversión de divisas
        var itadHistoricalJson = """
            {"nextOffset":200,"hasMore":false,"list":[
              {
                "id":"01849783-6a26-7147-8de4-c97c587fd7e5",
                "slug":"low-match",
                "title":"Historical Low Match",
                "type":"game",
                "deal":{
                  "shop":{"id":61,"name":"Steam"},
                  "price":{"amount":4.99,"amountInt":499,"currency":"EUR"},
                  "regular":{"amount":19.99,"amountInt":1999,"currency":"EUR"},
                  "cut":75,
                  "historyLow":{"all":{"amount":4.99,"amountInt":499,"currency":"EUR","cut":75,"shop":{"id":61,"name":"Steam"},"timestamp":"2026-03-10T00:00:00Z"}},
                  "drm":[{"id":61,"name":"Steam"}],
                  "platforms":[{"id":1,"name":"Windows"}],
                  "timestamp":"2026-10-01T12:00:00Z",
                  "expiry":null,
                  "url":"https://itad.link/low-match/"
                }
              },
              {
                "id":"01849783-6a26-7147-8de4-c97c587fd7e6",
                "slug":"store-low-only",
                "title":"Store Low Fallback",
                "type":"game",
                "deal":{
                  "shop":{"id":35,"name":"GOG"},
                  "price":{"amount":9.99,"amountInt":999,"currency":"EUR"},
                  "regular":{"amount":29.99,"amountInt":2999,"currency":"EUR"},
                  "cut":67,
                  "storeLow":{"amount":6.99,"amountInt":699,"currency":"EUR"},
                  "drm":[],
                  "platforms":[{"id":1,"name":"Windows"}],
                  "timestamp":"2026-10-01T12:00:00Z",
                  "expiry":null,
                  "url":"https://itad.link/store-low/"
                }
              }
            ]}
            """;
        var parsedHistorical = IsThereAnyDealOffersProvider.ParseDeals(Encoding.UTF8.GetBytes(itadHistoricalJson), "es");
        Check(parsedHistorical.Count == 2, "ITAD interpreta ofertas con historyLow y storeLow");
        var atLow = parsedHistorical[0];
        var aboveLow = parsedHistorical[1];
        Check(atLow.HistoricalLow is { Price: { MinorUnits: 499, Currency: "EUR", FractionDigits: 2 }, StoreName: "Steam", CountryCode: "ES", IsStoreSpecific: false }
            && atLow.HistoricalLow.ObservedAtUtc.HasValue
            && atLow.IsAtOrBelowHistoricalLow,
            "ITAD detecta mínimo histórico regional coincidente con fecha, tienda y país");
        Check(aboveLow.HistoricalLow is { Price: { MinorUnits: 699, Currency: "EUR" }, StoreName: "GOG", CountryCode: "ES", IsStoreSpecific: true }
            && !aboveLow.IsAtOrBelowHistoricalLow,
            "ITAD usa storeLow como respaldo sin marcar mínimo histórico cuando el precio actual es superior");
        Check(!atLow.HistoricalLow!.IsCurrentAtOrBelowLow(new OfferMoney(499, "USD", 2))
            && !atLow.HistoricalLow.IsCurrentAtOrBelowLow(new OfferMoney(499, "EUR", 3)),
            "El mínimo histórico rechaza comparaciones entre monedas o decimales distintos");
        var lowContext = atLow.HistoricalLow.FormatContextLabel(CultureInfo.CurrentCulture);
        Check(lowContext.Contains("Steam (ES)", StringComparison.Ordinal) && lowContext.Contains("EUR", StringComparison.Ordinal),
            "La etiqueta contextual de mínimo histórico incluye precio, tienda y país");
        Check(parsed[0].HistoricalLow is null && !parsed[0].IsAtOrBelowHistoricalLow,
            "Las ofertas sin historyLow/storeLow dejan HistoricalLow en null sin fabricarlo");

        var priceWithLowJson = $$$"""
            [{"id":"{{{gameId}}}","historyLow":{"all":{"amountInt":999,"currency":"EUR","shop":{"id":61,"name":"Steam"},"timestamp":"2026-02-15T00:00:00Z"}},"deals":[{"shop":{"id":61,"name":"Steam"},"price":{"amountInt":999,"currency":"EUR"},"regular":{"amountInt":2500,"currency":"EUR"},"cut":60,"timestamp":"2026-10-01T12:00:00Z","expiry":null,"url":"https://itad.link/{{{gameId}}}/"}]}]
            """;
        var quotesWithLow = IsThereAnyDealOffersProvider.ParsePriceQuotes(Encoding.UTF8.GetBytes(priceWithLowJson), "ES", new HashSet<int>([61]), DateTimeOffset.UtcNow);
        Check(quotesWithLow.Count == 1 && quotesWithLow[0].HistoricalLow is { Price: { MinorUnits: 999, Currency: "EUR" }, CountryCode: "ES" },
            "ParsePriceQuotes conserva el mínimo histórico regional en OfferPriceQuote");

        await RunStoreOfferParserChecksAsync();

        const string apiKey = "private-api-key-secret";
        using (var provider = new IsThereAnyDealOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/service/shops/v1")
            {
                Check(!request.Headers.Contains("ITAD-API-Key"), "La lista pública de tiendas no recibe credenciales");
                return JsonResponse("[{\"id\":61,\"title\":\"Steam\",\"deals\":10,\"games\":100,\"update\":null},{\"id\":9,\"title\":\"G2A\",\"deals\":1,\"games\":1,\"update\":null}]");
            }
            Check(request.Headers.TryGetValues("ITAD-API-Key", out var values) && values.Single() == apiKey, "La clave ITAD se envía en la cabecera HTTP");
            Check(!request.RequestUri.Query.Contains(apiKey, StringComparison.Ordinal), "La clave ITAD no aparece en la URL");
            return JsonResponse("{\"nextOffset\":1,\"hasMore\":false,\"list\":[]}");
        }))))
        {
            var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam", "g2a"]), apiKey));
            Check(batch.IsComplete && batch.State == OfferProviderState.Empty, "ITAD completa una página vacía para la tienda autorizada seleccionada");
        }

        var temp = Path.Combine(Path.GetTempPath(), "LaunchLess-offers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var legacyCachePath = Path.Combine(temp, "legacy-offers.db");
            await using (var legacyConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyCachePath }.ToString()))
            {
                await legacyConnection.OpenAsync();
                await using var legacyCommand = legacyConnection.CreateCommand();
                legacyCommand.CommandText = """
                    CREATE TABLE OfferSnapshots(Provider TEXT NOT NULL,ScopeId TEXT NOT NULL,FetchedAtUtc TEXT NOT NULL,OfferCount INTEGER NOT NULL,PayloadJson TEXT NOT NULL,PRIMARY KEY(Provider,ScopeId));
                    CREATE TABLE OfferSyncState(Provider TEXT NOT NULL,ScopeId TEXT NOT NULL,LastAttemptAtUtc TEXT NOT NULL,LastSuccessAtUtc TEXT,State TEXT NOT NULL,Cursor TEXT,ErrorCategory TEXT,PRIMARY KEY(Provider,ScopeId));
                    CREATE TABLE OfferNotificationLedger(RuleId INTEGER NOT NULL,DedupeKey TEXT NOT NULL,SeenAtUtc TEXT NOT NULL,DeliveredAtUtc TEXT,PRIMARY KEY(RuleId,DedupeKey));
                    PRAGMA user_version=1;
                    """;
                await legacyCommand.ExecuteNonQueryAsync();
            }
            var upgradedCache = new OffersCacheStore(legacyCachePath);
            await upgradedCache.InitializeAsync();
            await using (var legacyConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyCachePath }.ToString()))
            {
                await legacyConnection.OpenAsync();
                await using var legacyVersion = legacyConnection.CreateCommand();
                legacyVersion.CommandText = "PRAGMA user_version;";
                Check(Convert.ToInt32(await legacyVersion.ExecuteScalarAsync()) == OffersCacheStore.CurrentSchemaVersion,
                    "La caché de ofertas existente se migra sin perder sus instantáneas");
            }

            var cache = new OffersCacheStore(Path.Combine(temp, "offers.db"));
            await cache.InitializeAsync();
            await using (var schemaConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cache.DatabasePath }.ToString()))
            {
                await schemaConnection.OpenAsync();
                await using var schemaCommand = schemaConnection.CreateCommand();
                schemaCommand.CommandText = "PRAGMA user_version;";
                Check(Convert.ToInt32(await schemaCommand.ExecuteScalarAsync()) == OffersCacheStore.CurrentSchemaVersion, "La caché nueva instala el esquema de observaciones y notificaciones");
            }
            var offer = parsed[0] with { ObservedAtUtc = DateTimeOffset.UtcNow };
            var historicalOffer = atLow with { ObservedAtUtc = DateTimeOffset.UtcNow };
            await cache.SaveCompleteSnapshotAsync("IsThereAnyDeal", "deals:ES:steam", DateTimeOffset.UtcNow, [offer, historicalOffer]);
            await cache.RecordAttemptAsync("IsThereAnyDeal", "deals:ES:steam", DateTimeOffset.UtcNow, "Failed", "Service");
            var snapshots = await cache.GetSnapshotsAsync();
            Check(snapshots.Count == 1 && snapshots[0].Offers.Count == 2 && snapshots[0].Offers[0].Title == "Sample Game", "Un fallo de sincronización conserva la última caché completa");
            Check(snapshots[0].Offers[0].CurrentPrice is { MinorUnits: 0 }, "La caché conserva el precio numérico cero");
            Check(snapshots[0].Offers[1].HistoricalLow is { Price: { MinorUnits: 499, Currency: "EUR" }, StoreName: "Steam", CountryCode: "ES" }
                && snapshots[0].Offers[1].IsAtOrBelowHistoricalLow,
                "La caché de ofertas v4 persiste y recupera HistoricalLow sin pérdida");

            var freeCalls = 0;
            var freeFeedJson = "[{\"id\":12,\"title\":\"Free Sample\",\"type\":\"game\",\"platforms\":\"PC, Steam\",\"gamerpower_url\":\"https://www.gamerpower.com/giveaway/free-sample\"}]";
            using var freeProvider = new GamerPowerOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
                Interlocked.Increment(ref freeCalls) == 1 ? JsonResponse(freeFeedJson) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
            using var dealsProvider = new IsThereAnyDealOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
                throw new InvalidOperationException("ITAD must not be called without a key."))));
            var catalog = new OffersCatalogService(cache, new IsThereAnyDealCredentialStore(temp), freeProvider, dealsProvider,
                new FixedOfferProvider("GogCatalog"), new FixedOfferProvider("GmgCatalog"), new FixedOfferProvider("HumbleCatalog"),
                new FixedOfferProvider("SteamStore"), new FixedOfferProvider("EpicStore"), new FixedOfferProvider("EpicPromotions"));
            await catalog.InitializeAsync();
            Check(await catalog.HasMissingStoreSourceCacheAsync("ES", new HashSet<string>(["steam", "epic", "gog", "humble"])),
                "La caché antigua detecta fuentes de tienda nuevas que aún debe cargar");
            var progressEvents = new List<OfferRefreshProgress>();
            catalog.RefreshProgressChanged += progressEvents.Add;
            var initialFeed = await catalog.RefreshAsync("ES", new HashSet<string>(["steam", "epic", "gog", "humble"]));
            Check(progressEvents.Count >= 2
                && progressEvents[0] is { CompletedSources: 0, TotalSources: > 0 }
                && progressEvents[^1].CompletedSources == progressEvents[^1].TotalSources
                && progressEvents[^1].LoadedOffers == 1,
                "La actualización del catálogo informa el progreso de fuentes completadas y ofertas cargadas");
            Check(initialFeed.SuccessfulProviders == 6 && !initialFeed.HadFailures && initialFeed.Feed.Offers.Single().Title == "Free Sample",
                "El catálogo carga automáticamente las fuentes ausentes sin exigir la clave de ITAD");
            Check(initialFeed.Feed.SourceFetchedAtUtc?.ContainsKey("GamerPower") == true,
                "El feed expone fechas de caché por fuente para descartar carruseles obsoletos");
            var otherMarketFeed = await catalog.ReadCachedAsync("US", new HashSet<string>(["steam", "epic", "gog", "humble"]));
            Check(initialFeed.Feed.CountryCode == "ES" && otherMarketFeed is { CountryCode: "US", Offers.Count: 0 },
                "La caché de otro mercado no devuelve las ofertas del país anterior y conserva el país aunque esté vacía");
            var sources = initialFeed.Feed.Sources!;
            Check(sources.Single(source => source.Provider == "GamerPower") is { Count: 1, FetchedAtUtc: not null }
                && sources.Single(source => source.Provider == "SteamStore") is { Count: 0, FetchedAtUtc: not null }
                && sources.Single(source => source.Provider == "IsThereAnyDeal").State == OfferProviderState.RequiresConfiguration
                && sources.All(source => source.Provider != "GmgCatalog"),
                "Las tarjetas distinguen catálogo vacío, fecha, configuración pendiente y tiendas excluidas");
            Check(!await catalog.HasMissingStoreSourceCacheAsync("ES", new HashSet<string>(["steam", "epic", "gog", "humble"])),
                "El bootstrap deja de repetirse cuando cada tienda ya tiene una caché completa");
            var failedRefresh = await catalog.RefreshAsync("ES", new HashSet<string>(["steam", "epic", "gog", "humble"]));
            Check(failedRefresh.HadFailures && failedRefresh.Feed.Offers.Single().Title == "Free Sample",
                "Un proveedor caído conserva en el catálogo la última lista completa");
            Check(failedRefresh.Feed.Sources!.Single(source => source.Provider == "GamerPower")
                is { State: OfferProviderState.Failed, Count: 1, FetchedAtUtc: not null },
                "La tarjeta conserva el recuento y la fecha guardados cuando falla la actualización");
            Check(failedRefresh.Feed.StatusMessage.Contains(LocalizationService.Translate("Se conservaron los resultados anteriores; algunas fuentes necesitan otra actualización."), StringComparison.Ordinal),
                "La vista de catálogo explica que sigue mostrando resultados guardados");
            catalog.Dispose();

            // a catalog left half read by one store does not hold back a source that was never read (Steam coming soon, added later)
            var soonProvider = new CountingOfferProvider("SteamComingSoon");
            using (var resumingCatalog = new OffersCatalogService(cache, new IsThereAnyDealCredentialStore(temp), freeProvider, dealsProvider,
                new HalfReadOfferProvider("GogCatalog"), new FixedOfferProvider("GmgCatalog"), new FixedOfferProvider("HumbleCatalog"),
                new FixedOfferProvider("SteamStore"), new FixedOfferProvider("EpicStore"), new FixedOfferProvider("EpicPromotions"), steamComingSoon: soonProvider))
            {
                var stores = new HashSet<string>(["steam", "epic", "gog", "humble"]);
                // the first read leaves GOG half read and Steam coming soon failed (so it has no catalog yet)
                var partialFeed = await resumingCatalog.RefreshAsync("ES", stores, forceRefresh: true);
                Check(partialFeed.Feed.Sources!.Single(source => source.Provider == "GogCatalog") is { IsPartial: true, FetchedAtUtc: not null },
                    "La fuente con una descarga parcial informa que hay resultados guardados y trabajo pendiente");
                Check(soonProvider.Calls == 1 && await resumingCatalog.HasPendingCatalogsAsync("ES", stores), "El primer intento deja GOG a medias y Steam próximamente sin catálogo");
                await resumingCatalog.RefreshAsync("ES", stores);
                Check(soonProvider.Calls == 2, "Una fuente que nunca se leyó se carga aunque otra tienda tenga su catálogo a medias");
            }

            var library = new LibraryStore(Path.Combine(temp, "library.db"));
            await library.InitializeAsync();
            Check(DatabaseMigrations.CurrentVersion >= 10, "El esquema conserva la migración de ofertas de la versión 10");
            await library.SetOfferTrackedAsync(offer, true);
            var tracked = (await library.GetTrackedOffersAsync()).Single();
            Check(tracked.IsWatched && !tracked.NotificationsEnabled && tracked.TargetPrice is null, "El seguimiento se crea con notificaciones desactivadas y sin precio objetivo");
            Check(tracked.Presentation is { } presentation && presentation.Url == offer.Url && presentation.ImageUrl == offer.ImageUrl,
                "La lista guarda el enlace y el arte original al seguir una oferta");
            using (var legacyWishlist = new TemporaryLibrary())
            {
                await legacyWishlist.Store.InitializeAsync();
                await legacyWishlist.Store.SetOfferTrackedAsync(offer, true);
                await legacyWishlist.SqlAsync("ALTER TABLE OfferTrackedProducts DROP COLUMN PresentationJson; PRAGMA user_version=32;");
                await legacyWishlist.Store.InitializeAsync();
                var savedBeforeWishlist = (await legacyWishlist.Store.GetTrackedOffersAsync()).Single();
                Check(savedBeforeWishlist.ProductId == offer.OfferId && savedBeforeWishlist.Presentation is null && savedBeforeWishlist.IsWatched,
                    "La migración desde v32 conserva los artículos y reglas de seguimiento anteriores");
            }
            var target = new OfferMoney(1500, "EUR", 2);
            await library.SaveOfferWatchSettingsAsync("IsThereAnyDeal", offer.OfferId, "ES", target, notificationsEnabled: true);
            var rule = (await library.GetOfferWatchRulesAsync()).Single();
            Check(rule.TargetPrice == target && rule.NotificationsEnabled, "La regla guarda el precio objetivo en unidades menores y la preferencia explícita");

            var fixtureExecutable = Path.Combine(AppContext.BaseDirectory, "LaunchLess.Desktop.Wpf.Checks.exe");
            await library.SaveGameAsync(new("Offer link fixture", "Windows", fixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
            var localGame = (await library.GetGamesAsync("Offer link fixture", "all", "Todas las colecciones")).Single();
            await library.LinkOfferToGameAsync(localGame.Id, "IsThereAnyDeal", offer.OfferId);
            var links = await library.GetOfferProductLinksAsync("IsThereAnyDeal");
            Check(links.TryGetValue(offer.OfferId, out var linkedGameId) && linkedGameId == localGame.Id,
                "La vinculación manual guarda la identidad exacta de la oferta y del juego local");
            await library.RemoveOfferProductLinkAsync(localGame.Id, "IsThereAnyDeal", offer.OfferId);
            Check(!(await library.GetOfferProductLinksAsync("IsThereAnyDeal")).ContainsKey(offer.OfferId), "Se puede quitar una vinculación sin modificar el juego");

            var credentials = new IsThereAnyDealCredentialStore(temp);
            await credentials.SaveAsync(apiKey);
            var protectedBytes = await File.ReadAllBytesAsync(Path.Combine(temp, "Credentials", "isthereanydeal-api-key.bin"));
            Check(!Encoding.UTF8.GetString(protectedBytes).Contains(apiKey, StringComparison.Ordinal), "La clave ITAD se cifra fuera de la copia de seguridad de la biblioteca");
            Check(await credentials.GetApiKeyAsync() == apiKey, "DPAPI recupera la clave ITAD para el usuario actual");

            var observedPrices = new long[] { 2000, 1000, 1000, 2000, 1400 };
            var priceCall = 0;
            using (var watchProvider = new IsThereAnyDealOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/service/shops/v1")
                {
                    Check(!request.Headers.Contains("ITAD-API-Key"), "La consulta de tiendas para alertas no incluye la clave");
                    return JsonResponse("[{\"id\":61,\"title\":\"Steam\",\"deals\":10,\"games\":100,\"update\":null}]");
                }
                Check(request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/games/prices/v3", "Las alertas usan el endpoint POST de precios v3");
                Check(request.Headers.TryGetValues("ITAD-API-Key", out var values) && values.Single() == apiKey, "Las alertas envían la clave solamente en su cabecera");
                var ids = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement;
                Check(ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() == 1 && ids[0].GetString() == offer.OfferId, "La consulta de alerta solicita solo el juego seguido");
                var index = Interlocked.Increment(ref priceCall) - 1;
                var price = observedPrices[index];
                return JsonResponse($"[{{\"id\":\"{offer.OfferId}\",\"deals\":[{{\"shop\":{{\"id\":61,\"name\":\"Steam\"}},\"price\":{{\"amountInt\":{price},\"currency\":\"EUR\"}},\"regular\":{{\"amountInt\":2500,\"currency\":\"EUR\"}},\"cut\":50,\"expiry\":null}}]}}]");
            }))))
            using (var watch = new OfferPriceWatchService(library, cache, credentials, watchProvider))
            {
                var shops = new HashSet<string>(["steam"], StringComparer.OrdinalIgnoreCase);
                await watch.CheckAsync("ES", shops);
                Check((await watch.GetPendingNotificationsAsync()).Count == 0, "La primera observación establece referencia sin alertar");
                await watch.CheckAsync("ES", shops);
                Check((await watch.GetPendingNotificationsAsync()).Count == 1, "Se alerta al cruzar el objetivo desde un precio superior");
                await watch.CheckAsync("ES", shops);
                Check((await watch.GetPendingNotificationsAsync()).Count == 1, "Un precio que permanece bajo el objetivo no duplica la alerta");
                await watch.CheckAsync("ES", shops);
                await watch.CheckAsync("ES", shops);
                Check((await watch.GetPendingNotificationsAsync()).Count == 2, "Un nuevo cruce después de recuperar el precio puede volver a avisar");
                var pending = (await watch.GetPendingNotificationsAsync()).ToArray();
                Check(pending.All(item => item.Title.Contains("Sample Game", StringComparison.Ordinal) && item.Message.Contains("EUR", StringComparison.Ordinal)),
                    "La bandeja de notificaciones conserva título y precio legibles");
                await watch.MarkNotificationDeliveredAsync(pending[0]);
                Check((await watch.GetPendingNotificationsAsync()).Count == 1, "Las alertas se marcan como entregadas tras mostrarse");
            }

            await library.SaveOfferWatchSettingsAsync("IsThereAnyDeal", offer.OfferId, "ES", target, notificationsEnabled: false);
            var disabledCalls = priceCall;
            using (var disabledProvider = new IsThereAnyDealOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
                throw new InvalidOperationException("No se consultan precios si las notificaciones están desactivadas.")))))
            using (var disabledWatch = new OfferPriceWatchService(library, cache, credentials, disabledProvider))
            {
                var disabled = await disabledWatch.CheckAsync("ES", new HashSet<string>(["steam"]));
                Check(disabled.CheckedGames == 0 && priceCall == disabledCalls, "Desactivar las notificaciones evita consultas de precios");
            }
            await credentials.RemoveAsync();
            Check(!credentials.IsConfigured, "Eliminar configuración borra la clave cifrada");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static void RunOfferEditorialSelectorChecks()
    {
        var now = DateTimeOffset.UtcNow;
        var popularity = new OfferPopularityCatalog(
        [
            new PopularGameIdentity("Very Famous", "100", 1, "top_reviewed_1000", []),
            new PopularGameIdentity("Less Famous", "200", 1000, "top_reviewed_1000", []),
            new PopularGameIdentity("Similar Pick", "300", null, "similar_style_added", []),
            new PopularGameIdentity("Famous Edition", "400", 12, "top_reviewed_1000", ["Famous Edition GOTY"])
        ]);
        var selector = new OfferEditorialSelector(popularity);
        var famousModerate = EditorialDiscount("Very Famous", 20, now, provider: "SteamStore", offerId: "app:100", steamAppId: "100");
        var lessFamousExtreme = EditorialDiscount("Less Famous", 100, now, provider: "SteamStore", offerId: "app:200", steamAppId: "200");
        Check(selector.Score(famousModerate) > selector.Score(lessFamousExtreme),
            "La fama pesa más que una diferencia extrema de descuento en la portada");
        Check(Math.Abs(selector.Score(EditorialDiscount("Similar Pick", 20, now)) - 0.35d) < 0.000001d,
            "Los 30 juegos añadidos por estilo parten de una popularidad base de 0,4");
        Check(popularity.Count == 4 && popularity.Find(EditorialDiscount("Famous Edition GOTY", 35, now))?.Title == "Famous Edition",
            "El catálogo exacto carga y resuelve alias revisados sin coincidencias aproximadas");
        Check(popularity.Find(EditorialDiscount("Unrelated Edition", 40, now)) is null,
            "Un nombre parecido no se asigna a una edición popular automáticamente");
        Check(popularity.Find(EditorialDiscount("Wrong Title", 50, now, provider: "SteamStore", offerId: "app:100", steamAppId: "100"))?.Title == "Very Famous",
            "Steam enlaza por App ID aunque el título del proveedor sea distinto");

        var lowDiscount = EditorialDiscount("Very Famous", 19, now, offerId: "low-discount");
        var expired = EditorialDiscount("Very Famous", 80, now, offerId: "expired", end: now.AddSeconds(-1));
        var upcoming = EditorialDiscount("Very Famous", 90, now, offerId: "upcoming", start: now.AddMinutes(1), end: now.AddDays(1));
        var noCurrentPrice = EditorialDiscount("Very Famous", 80, now, offerId: "no-current", hasCurrentPrice: false);
        var noOriginalPrice = EditorialDiscount("Very Famous", 80, now, offerId: "no-original", hasOriginalPrice: false);
        var invalidUrl = EditorialDiscount("Very Famous", 80, now, offerId: "http", url: "http://store.test/game");
        var dlc = EditorialDiscount("Very Famous", 80, now, offerId: "dlc", productKind: OfferProductKind.Dlc);
        var extra = EditorialDiscount("Very Famous", 80, now, offerId: "extra", productKind: OfferProductKind.InGameContent);
        var invalidOnly = selector.Select(
            [lowDiscount, expired, upcoming, noCurrentPrice, noOriginalPrice, invalidUrl, dlc, extra], null, now);
        Check(invalidOnly.Featured.Count == 0 && invalidOnly.PopularDiscounts.Count == 1 && invalidOnly.PopularDiscounts[0].OfferId == "low-discount",
            "El carrusel filtra el mínimo del 20 %, vencidas, futuras, precios inválidos, enlaces no seguros y contenido adicional");

        var inflatedA = EditorialDiscount("Archaeology - Post-Apocalypse", 99, now, provider: "SteamStore", offerId: "app:90001", steamAppId: "90001",
            store: "Steam", currentPrice: new OfferMoney(388, "EUR", 2), originalPrice: new OfferMoney(77996, "EUR", 2));
        var inflatedB = EditorialDiscount("Bicycle Challenge - Wastelands", 99, now, provider: "SteamStore", offerId: "app:90002", steamAppId: "90002",
            store: "Steam", currentPrice: new OfferMoney(390, "EUR", 2), originalPrice: new OfferMoney(38998, "EUR", 2));
        var inflatedTier = EditorialDiscount("Shovelware 195", 95, now, provider: "SteamStore", offerId: "app:90003", steamAppId: "90003",
            store: "Steam", currentPrice: new OfferMoney(975, "EUR", 2), originalPrice: new OfferMoney(19499, "EUR", 2));
        var legitSteep = EditorialDiscount("Legit Classic", 95, now, provider: "SteamStore", offerId: "app:90004", steamAppId: "90004",
            store: "Steam", currentPrice: new OfferMoney(299, "EUR", 2), originalPrice: new OfferMoney(5999, "EUR", 2));
        var legitUltimate = EditorialDiscount("Legit Ultimate", 90, now, provider: "SteamStore", offerId: "app:90005", steamAppId: "90005",
            store: "Steam", currentPrice: new OfferMoney(1199, "EUR", 2), originalPrice: new OfferMoney(11999, "EUR", 2));
        var inflatedFiltered = selector.Select([inflatedA, inflatedB, inflatedTier, legitSteep, legitUltimate], null, now);
        Check(inflatedFiltered.HighestDiscounts.Select(offer => offer.OfferId).SequenceEqual(["app:90004", "app:90005"]),
            "Los descuentos con precios base inflados artificialmente (95-99%) se excluyen de Descuentos destacados sin afectar a rebajas legítimas");

        var freshHero = EditorialDiscount("Very Famous", 20, now, provider: "SteamStore", offerId: "fresh", steamAppId: "100");
        var staleHero = EditorialDiscount("Less Famous", 80, now, provider: "GogCatalog", offerId: "stale", steamAppId: "200");
        var freshPartialCatalog = selector.Select([freshHero, staleHero], new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase)
        {
            ["SteamStore"] = now.AddHours(-1),
            ["GogCatalog"] = now.AddHours(-9)
        }, now);
        Check(freshPartialCatalog.Featured.Count == 1 && freshPartialCatalog.Featured[0].OfferId == "fresh"
            && freshPartialCatalog.PopularDiscounts.Any(offer => offer.OfferId == "stale"),
            "Una caché de más de ocho horas sale del carrusel y conserva sus descuentos vigentes en las secciones");
        var failedSourceRetained = selector.Select([freshHero], new Dictionary<string, DateTimeOffset> { ["SteamStore"] = now.AddHours(-2) }, now);
        Check(failedSourceRetained.Featured.Single().OfferId == "fresh",
            "Un fallo de proveedor puede mantener ofertas guardadas mientras la fuente siga reciente");

        var storeA = EditorialDiscount("Very Famous", 60, now, provider: "SteamStore", offerId: "app:100", steamAppId: "100", store: "Steam", currentPrice: new OfferMoney(2400, "EUR", 2));
        var storeB = EditorialDiscount("Very Famous", 70, now, provider: "GogCatalog", offerId: "gog-100", store: "GOG.com", currentPrice: new OfferMoney(2000, "EUR", 2));
        var grouped = selector.Select([storeA, storeB], null, now);
        Check(grouped.Featured.Count == 1 && grouped.Featured[0].OfferId == "gog-100",
            "Ofertas del mismo producto y edición se agrupan y se elige el descuento mayor");

        var sameCurrencyA = EditorialDiscount("Cross Store", 50, now, provider: "StoreA", offerId: "a", store: "Store A", canonicalId: "cross-store", currentPrice: new OfferMoney(3000, "EUR", 2));
        var sameCurrencyB = EditorialDiscount("Cross Store", 50, now, provider: "StoreB", offerId: "b", store: "Store B", canonicalId: "cross-store", currentPrice: new OfferMoney(2000, "EUR", 2));
        var currencyComparable = selector.Select([sameCurrencyA, sameCurrencyB], null, now);
        Check(currencyComparable.HighestDiscounts.Single().OfferId == "b",
            "A igual rebaja se compara el precio cuando las monedas coinciden");

        var foreignCurrencyA = EditorialDiscount("Cross Currency", 50, now, provider: "StoreA", offerId: "eur", store: "Alpha Store", canonicalId: "cross-currency", currentPrice: new OfferMoney(5000, "EUR", 2));
        var foreignCurrencyB = EditorialDiscount("Cross Currency", 50, now, provider: "StoreB", offerId: "usd", store: "Zulu Store", canonicalId: "cross-currency", currentPrice: new OfferMoney(100, "USD", 2));
        var currencyDistinct = selector.Select([foreignCurrencyA, foreignCurrencyB], null, now);
        Check(currencyDistinct.HighestDiscounts.Single().OfferId == "eur",
            "A igual rebaja y con monedas distintas no se comparan los importes entre divisas");

        var identifiedCopy = EditorialDiscount("Provider Match", 40, now, provider: "IsThereAnyDeal", offerId: "canonical-match", store: "Steam", canonicalId: "canonical-match");
        var exactTitleCopy = EditorialDiscount("Provider Match", 65, now, provider: "SteamStore", offerId: "app:9999", steamAppId: "9999", store: "Steam");
        var crossProvider = selector.Select([identifiedCopy, exactTitleCopy], null, now);
        Check(crossProvider.HighestDiscounts.Count == 1 && crossProvider.HighestDiscounts[0].OfferId == "app:9999",
            "Un título exacto une la oferta de tienda cuando la otra fuente aporta el ID canónico");

        var editions = selector.Select(
        [
            EditorialDiscount("Separate Game Edition", 30, now, provider: "StoreA", offerId: "base"),
            EditorialDiscount("Separate Game Edition Deluxe", 40, now, provider: "StoreB", offerId: "deluxe")
        ], null, now);
        Check(editions.HighestDiscounts.Count == 2,
            "Ediciones con nombres diferentes permanecen separadas en la sección de descuentos");
        var canonicalEditions = selector.Select(
        [
            EditorialDiscount("Same Display Name", 30, now, provider: "StoreA", offerId: "edition-a", canonicalId: "edition-a"),
            EditorialDiscount("Same Display Name", 40, now, provider: "StoreB", offerId: "edition-b", canonicalId: "edition-b")
        ], null, now);
        Check(canonicalEditions.HighestDiscounts.Count == 2,
            "Dos identidades canónicas distintas permanecen separadas aunque su nombre coincida");

        var validFree = EditorialGiveaway("Limited Free Game", now, "claim", end: now.AddDays(2));
        var noEnd = EditorialGiveaway("No End Date", now, "no-end", end: null);
        var freeDlc = EditorialGiveaway("Free Extra", now, "free-dlc", productKind: OfferProductKind.Dlc, end: now.AddDays(2));
        var permanentFree = EditorialGiveaway("Permanent Free", now, "permanent", mode: OfferPromotionMode.PermanentFree, end: now.AddDays(2));
        var giveawaySnapshot = selector.Select([validFree, noEnd, freeDlc, permanentFree], null, now);
        Check(giveawaySnapshot.TemporaryGiveaways.Count == 1 && giveawaySnapshot.TemporaryGiveaways[0].OfferId == "claim",
            "Gratis por tiempo limitado solo incluye juegos completos temporales con vencimiento confirmado");

        var noHero = selector.Select([lowDiscount, validFree], null, now);
        Check(noHero.Featured.Count == 0 && noHero.TemporaryGiveaways.Count == 1,
            "Sin candidatos para el carrusel se mantienen disponibles las secciones editoriales");

        var builtInPopularity = OfferPopularityCatalog.LoadBuiltIn();
        Check(builtInPopularity.Count == 1030
            && builtInPopularity.Find(EditorialDiscount("Cyberpunk 2077", 30, now))?.SteamAppId == "1091500"
            && builtInPopularity.Find(EditorialDiscount("Tomb Raider GOTY", 30, now))?.Title == "Tomb Raider Game of the Year",
            "El recurso versionado incluye los 1.030 juegos y los alias aprobados");

        var sixPopular = Enumerable.Range(0, 8).Select(index =>
            EditorialDiscount($"Popular {index}", 30 + index, now, steamAppId: $"{1000 + index}"));
        var sixCatalog = new OfferPopularityCatalog(Enumerable.Range(0, 8)
            .Select(index => new PopularGameIdentity($"Popular {index}", $"{1000 + index}", index + 1, "top_reviewed_1000", [])));
        var limited = new OfferEditorialSelector(sixCatalog).Select(sixPopular, null, now);
        Check(limited.Featured.Count == OfferEditorialSelector.FeaturedLimit,
            "El carrusel limita la portada a seis juegos aunque haya más candidatos");

        var shelf = new LaunchLess.Desktop.ViewModels.OfferEditorialShelf("Review", "Descuentos", () => { });
        var shelfOffers = Enumerable.Range(0, 40).Select(index =>
            new LaunchLess.Desktop.ViewModels.OfferListing(EditorialDiscount($"Shelf {index}", 50, now), false, null, null)).ToArray();
        var editorialPageChanges = 0;
        shelf.PageChanged += (_, _) => editorialPageChanges++;
        shelf.SetOffers(shelfOffers);
        foreach (var columns in new[] { 5, 4, 3, 5 })
        {
            shelf.SetResponsiveLayout(columns);
            Check(shelf.Columns == columns && shelf.Items.Count == columns * 2,
                $"La sección muestra dos filas de {columns} columnas");
        }
        Check(shelf.PreviousPageSnapshot.Spotlight is null && shelf.PreviousPageSnapshot.Items.Count == 0
            && ReferenceEquals(shelf.NextPageSnapshot.Spotlight, shelfOffers[11])
            && shelf.NextPageSnapshot.Items.SequenceEqual(shelfOffers.Skip(12).Take(10)),
            "En la primera página editorial solo expone la página siguiente para precarga");
        shelf.NextPageCommand.Execute(null);
        Check(ReferenceEquals(shelf.PreviousPageSnapshot.Spotlight, shelfOffers[0])
            && shelf.PreviousPageSnapshot.Items.SequenceEqual(shelfOffers.Skip(1).Take(10))
            && ReferenceEquals(shelf.NextPageSnapshot.Spotlight, shelfOffers[22])
            && shelf.NextPageSnapshot.Items.SequenceEqual(shelfOffers.Skip(23).Take(10))
            && editorialPageChanges > 0,
            "En una página editorial intermedia expone tanto la página anterior como la siguiente para precarga");
        var previousFirst = Array.IndexOf(shelfOffers, shelf.SpotlightOffer);
        shelf.SetResponsiveLayout(3);
        var resizedFirst = Array.IndexOf(shelfOffers, shelf.SpotlightOffer);
        Check(resizedFirst <= previousFirst && previousFirst < resizedFirst + 7,
            "Redimensionar conserva el primer juego anterior dentro de la nueva página");
        shelf.SetOffers(shelfOffers.Take(2));
        Check(shelf.Items.Count == 1 && shelf.PageCount == 1 && !shelf.NextPageCommand.CanExecute(null)
            && shelf.PreviousPageSnapshot.Spotlight is null && shelf.NextPageSnapshot.Spotlight is null,
            "Una sección incompleta muestra únicamente juegos reales y limita la paginación");

        var storeShelf = new LaunchLess.Desktop.ViewModels.OfferStoreShelf("GOG.com");
        var storePageChanges = 0;
        storeShelf.PageChanged += (_, _) => storePageChanges++;
        storeShelf.SetOffers(shelfOffers.Take(7).ToArray());
        storeShelf.SetWidth(1000);
        Check(storeShelf.Items.SequenceEqual(shelfOffers.Take(4)) && !storeShelf.HasPrevious && storeShelf.HasNext
            && storeShelf.PreviousPageItems.Count == 0 && storeShelf.NextPageItems.SequenceEqual(shelfOffers.Skip(4).Take(3)),
            "La fila por tienda muestra cuatro tarjetas completas y prepara la página siguiente");
        storeShelf.NextCommand.Execute(null);
        Check(storeShelf.Items.SequenceEqual(shelfOffers.Skip(4).Take(3)) && storeShelf.HasPrevious && !storeShelf.HasNext
            && storeShelf.PreviousPageItems.SequenceEqual(shelfOffers.Take(4)) && storeShelf.NextPageItems.Count == 0,
            "La última página de tienda muestra las ofertas restantes y conserva la página anterior para precarga");
        storeShelf.SetWidth(750);
        Check(storeShelf.Items.SequenceEqual(shelfOffers.Skip(3).Take(3)) && storeShelf.HasNext
            && storeShelf.PreviousPageItems.SequenceEqual(shelfOffers.Take(3))
            && storeShelf.NextPageItems.SequenceEqual(shelfOffers.Skip(6).Take(1)),
            "La fila por tienda en una página intermedia expone las páginas anterior y siguiente");
        storeShelf.PreviousCommand.Execute(null);
        Check(storeShelf.Items.SequenceEqual(shelfOffers.Take(3)) && !storeShelf.HasPrevious
            && storeShelf.PreviousPageItems.Count == 0
            && storeShelf.NextPageItems.SequenceEqual(shelfOffers.Skip(3).Take(3))
            && storePageChanges >= 4,
            "La flecha izquierda vuelve al inicio de la fila y notifica el cambio de página");
    }

    private static async Task CheckGamePassOfferSectionAsync()
    {
        using var library = new TemporaryLibrary();
        var directory = Path.GetDirectoryName(library.DatabasePath)!;
        var cache = new OffersCacheStore(Path.Combine(directory, "offers.db"));
        using var catalog = new OffersCatalogService(cache, new IsThereAnyDealCredentialStore(directory),
            new FixedOfferProvider("GamerPower"), new FixedOfferProvider("IsThereAnyDeal"), new FixedOfferProvider("GogCatalog"),
            new FixedOfferProvider("GmgCatalog"), new FixedOfferProvider("HumbleCatalog"), new FixedOfferProvider("SteamStore"),
            new FixedOfferProvider("EpicStore"), new FixedOfferProvider("EpicPromotions"),
            xboxStore: new FixedOfferProvider("XboxStore"), xboxGamePass: new FixedOfferProvider("XboxGamePass"));
        await catalog.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var xbox = EditorialDiscount("Xbox Deal", 50, now, provider: "XboxStore", offerId: "deal", store: "Xbox");
        var gamePass = EditorialGiveaway("Game Pass Game", now, "pass") with
        {
            Provider = "XboxGamePass", Store = "Xbox", CurrentPrice = null, PromotionMode = OfferPromotionMode.TemporaryAccess
        };
        var steamTrial = EditorialGiveaway("Free Weekend", now, "trial") with
        {
            Provider = "SteamStore", Store = "Steam", DiscountPercent = 100, PromotionMode = OfferPromotionMode.TemporaryAccess
        };
        var giveaway = EditorialGiveaway("Free to Keep", now, "free", end: now.AddDays(1)) with { Provider = "SteamStore", Store = "Steam" };
        var stores = new HashSet<string>(["xbox", "steam"]);
        await cache.SaveCompleteSnapshotAsync("XboxStore", OffersCatalogService.ScopeFor("XboxStore", "ES", stores), now, [xbox]);
        await cache.SaveCompleteSnapshotAsync("XboxGamePass", OffersCatalogService.ScopeFor("XboxGamePass", "ES", stores), now, [gamePass]);
        await cache.SaveCompleteSnapshotAsync("SteamStore", OffersCatalogService.ScopeFor("SteamStore", "ES", stores), now, [steamTrial, giveaway]);

        var feed = await catalog.ReadCachedAsync("ES", stores);
        Check(feed.Offers.Take(2).Select(offer => offer.StableKey).SequenceEqual([giveaway.StableKey, xbox.StableKey])
            && feed.Offers.Skip(2).Select(offer => offer.StableKey).ToHashSet().SetEquals([steamTrial.StableKey, gamePass.StableKey]),
            "Todas las ofertas de Escritorio muestran los regalos y descuentos antes del acceso temporal");

        var console = new ControllerStoreCatalogService(new OfferEditorialSelector(new OfferPopularityCatalog([])));
        var snapshot = console.Create(feed.Offers.Select(offer => new ControllerStoreItem(offer, offer.StableKey, offer.StableKey,
            false, null, ControllerSupport.Unknown, null)), null, false, false, "fixture", now);
        var consoleOffers = ControllerStoreCatalogService.Query(snapshot, new(ControllerStoreCategory.All));
        Check(consoleOffers.Count == 4 && consoleOffers.TakeLast(2).Select(item => item.OfferKey).ToHashSet()
            .SetEquals([steamTrial.StableKey, gamePass.StableKey]),
            "Todas las ofertas de Console dejan el acceso temporal al final del orden recomendado");
        Check(ControllerStoreCatalogService.Query(snapshot, new(ControllerStoreCategory.All, Store: "Game Pass")).Single().OfferKey == gamePass.StableKey
            && ControllerStoreCatalogService.Query(snapshot, new(ControllerStoreCategory.All, Store: "Xbox")).Single().OfferKey == xbox.StableKey
            && ControllerStoreCatalogService.Query(snapshot, new(ControllerStoreCategory.All, Store: "Steam")).Any(item => item.OfferKey == steamTrial.StableKey),
            "Game Pass tiene su propio filtro y los fines de semana gratis siguen en Steam");

        await library.Store.InitializeAsync();
        using var steamApi = new SteamWebApiClient();
        var vm = new LaunchLess.Desktop.ViewModels.MainViewModel(library.Store,
            new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, steamApi),
            new SteamCredentialStore(library.Store), library.DatabasePath);
        try
        {
            vm.ApplyOffersFeed(feed with { CountryCode = null });
            await WaitUntilAsync(() => Task.FromResult(vm.VisibleOfferListings.Count == 4), TimeSpan.FromSeconds(5));
            Check(vm.VisibleOfferListings.Select(listing => listing.Offer.StableKey).SequenceEqual(feed.Offers.Select(offer => offer.StableKey))
                && vm.OfferStoreShelves.Last().Store == "Game Pass", "Escritorio conserva el orden de Todas y agrupa Game Pass al final de las filas por tienda");
            vm.SelectedOfferStoreOption = vm.OfferStoreFilters.Single(option => option.Label == "Game Pass");
            await WaitUntilAsync(() => Task.FromResult(vm.VisibleOfferListings.Count == 1), TimeSpan.FromSeconds(5));
            Check(vm.OfferCatalogHeading == "Game Pass" && !vm.HasEditorialContent && vm.VisibleOfferListings.Single().Offer.StableKey == gamePass.StableKey,
                "El selector de Escritorio abre el catálogo de Game Pass sin duplicar la fila editorial");
        }
        finally { vm.Dispose(); }
    }

    private static void RunControllerStoreBannerSelectionChecks()
    {
        var now = DateTimeOffset.UtcNow;
        var service = new ControllerStoreCatalogService(new OfferEditorialSelector(new OfferPopularityCatalog(
        [
            new PopularGameIdentity("Known Moderate", "100", 1, "top_reviewed_1000", [])
        ])));
        var moderate = EditorialDiscount("Known Moderate", 55, now, provider: "SteamStore", offerId: "app:100",
            steamAppId: "100", store: "Steam", canonicalId: "known-moderate");
        var highest = EditorialDiscount("Unknown Extreme", 97, now, provider: "GogCatalog", offerId: "extreme",
            store: "GOG.com", canonicalId: "extreme");
        var sameProductAlternateStore = EditorialDiscount("Unknown Extreme", 70, now, provider: "SteamStore", offerId: "app:200",
            steamAppId: "200", store: "Steam", canonicalId: "extreme") with { HeroImageUrl = "wide-banner-fixture" };
        var items = new[]
        {
            BannerItem(moderate, "canonical:known-moderate", ControllerSupport.Full),
            BannerItem(highest, "canonical:extreme", ControllerSupport.Unknown),
            BannerItem(sameProductAlternateStore, "canonical:extreme", ControllerSupport.Unknown)
        };
        var snapshot = service.Create(items, new Dictionary<string, DateTimeOffset>
        {
            ["SteamStore"] = now.AddHours(-1), ["GogCatalog"] = now.AddHours(-9)
        }, false, false, "fixture", now);
        Check(!snapshot.Featured.Any(item => item.OfferKey == highest.StableKey)
            && service.SelectBestBannerDiscount(snapshot, new())?.Offer.OfferId == "extreme",
            "El banner elige el mayor descuento de todo el catálogo aunque no sea el destacado editorial");
        Check(service.SelectBestBannerDiscount(snapshot, new(Store: "Steam"))?.Offer.OfferId == "app:200",
            "El banner respeta el filtro activo de tienda");
        Check(service.SelectBestBannerDiscount(snapshot, new(Support: ControllerStoreSupportFilter.Supported))?.Offer.OfferId == "app:100",
            "El banner respeta el filtro activo de compatibilidad");
        Check(service.SelectBestBannerDiscount(service.Create(items.Reverse(), null, false, false, "fixture", now), new())?.Offer.OfferId == "extreme",
            "La selección del banner permanece estable al cambiar el orden de entrada");

        var resolveArtwork = typeof(ControllerWindow).GetMethod("ResolveStoreBannerArtwork",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var artwork = ((string? WideImage, string? CoverImage))resolveArtwork.Invoke(null, [snapshot, items[1]])!;
        Check(artwork.WideImage == "wide-banner-fixture" && artwork.CoverImage == "https://cdn.test/game.jpg",
            "El banner toma la imagen panorámica de una oferta de la misma identidad de juego y conserva la portada de respaldo");
        var steamBanner = EditorialDiscount("Steam Banner", 60, now, provider: "SteamStore", offerId: "app:321", steamAppId: "321")
            with { HeroImageUrl = null };
        var steamBannerItem = BannerItem(steamBanner, "steam:321", ControllerSupport.Unknown);
        var steamArtwork = ((string? WideImage, string? CoverImage))resolveArtwork.Invoke(null, [snapshot, steamBannerItem])!;
        Check(steamArtwork.WideImage == "https://cdn.akamai.steamstatic.com/steam/apps/321/header.jpg",
            "Una oferta de Steam con App ID verificado usa su cabecera panorámica");

        var tiedItems = new[]
        {
            BannerItem(EditorialDiscount("Alpha Tie", 80, now, offerId: "alpha"), "alpha", ControllerSupport.Unknown),
            BannerItem(EditorialDiscount("Beta Tie", 80, now, offerId: "beta"), "beta", ControllerSupport.Unknown)
        };
        Check(service.SelectBestBannerDiscount(service.Create(tiedItems.Reverse(), null, false, false, "fixture", now), new())?.Offer.OfferId == "alpha",
            "Los descuentos máximos empatados se resuelven de forma estable por título");

        var invalid = new[]
        {
            BannerItem(EditorialDiscount("Zero Price", 100, now, offerId: "zero", currentPrice: new OfferMoney(0, "EUR", 2)), "zero", ControllerSupport.Unknown),
            BannerItem(EditorialDiscount("DLC", 100, now, offerId: "dlc", productKind: OfferProductKind.Dlc), "dlc", ControllerSupport.Unknown),
            BannerItem(EditorialDiscount("Expired", 100, now, offerId: "expired", end: now.AddSeconds(-1)), "expired", ControllerSupport.Unknown),
            BannerItem(EditorialDiscount("Inflated 99", 99, now, provider: "SteamStore", offerId: "app:99999", steamAppId: "99999",
                store: "Steam", currentPrice: new OfferMoney(147, "EUR", 2), originalPrice: new OfferMoney(58497, "EUR", 2)), "inflated-99", ControllerSupport.Unknown),
            BannerItem(EditorialGiveaway("Free Game", now, "free", end: now.AddDays(1)), "free", ControllerSupport.Unknown)
        };
        var invalidSnapshot = service.Create(invalid, null, false, false, "fixture", now);
        Check(service.SelectBestBannerDiscount(invalidSnapshot, new()) is null
            && invalidSnapshot.Discounts.Count == 0
            && !invalidSnapshot.All.Any(item => item.Offer.OfferId == "app:99999"),
            "El banner y los descuentos destacados excluyen regalos, contenido adicional, ofertas caducadas, precios cero y precios inflados artificialmente");

        // Coming soon: what has not started yet leaves the catalogue and fills its own shelf, the soonest first
        var soonLater = EditorialGiveaway("Later Free", now, "later", end: now.AddDays(20)) with { StartsAtUtc = now.AddDays(10) };
        var soonFirst = EditorialGiveaway("Sooner Free", now, "sooner", end: now.AddDays(15)) with { StartsAtUtc = now.AddDays(2) };
        var soonDiscount = EditorialDiscount("Soon Discount", 40, now, offerId: "soon-discount", start: now.AddDays(5), end: now.AddDays(12));
        var soonEnded = EditorialGiveaway("Soon But Over", now, "over", end: now.AddDays(-1)) with { StartsAtUtc = now.AddDays(-5) };
        var soonItems = new[]
        {
            BannerItem(soonLater, "later", ControllerSupport.Unknown), BannerItem(soonFirst, "sooner", ControllerSupport.Unknown),
            BannerItem(soonDiscount, "soon-discount", ControllerSupport.Unknown), BannerItem(soonEnded, "over", ControllerSupport.Unknown),
            BannerItem(EditorialGiveaway("Free Now", now, "now", end: now.AddDays(3)), "now", ControllerSupport.Unknown)
        };
        var soonSnapshot = service.Create(soonItems, null, false, false, "fixture", now);
        Check(soonSnapshot.ComingSoon.Select(item => item.Offer.OfferId).SequenceEqual(["sooner", "soon-discount", "later"]),
            "La estantería Próximamente reúne las ofertas que aún no han empezado, de la más cercana a la más lejana");
        // the unreleased games of a store come after the offers with a start date, in the store's own order (not by title or date)
        GameOffer Unreleased(string id, string title, DateTimeOffset? release) => new("SteamComingSoon", "app:" + id, title, GameOfferKind.Discount, OfferProductKind.Game, "Steam", "ES",
            null, null, null, "https://store.steampowered.com/app/" + id + "/", null, null, null, null, null, "Steam Store", null, now,
            ReleaseDate: release, PromotionMode: OfferPromotionMode.ComingSoon);
        var unreleased = new[]
        {
            BannerItem(Unreleased("2", "Zulu Quest", now.AddDays(40)), "u2", ControllerSupport.Unknown), BannerItem(Unreleased("1", "Alpha Quest", null), "u1", ControllerSupport.Unknown),
            BannerItem(Unreleased("3", "Old Quest", now.AddDays(-1)), "u3", ControllerSupport.Unknown)
        };
        var mixed = service.Create(soonItems.Concat(unreleased), null, false, false, "fixture", now);
        Check(mixed.ComingSoon.Select(item => item.Offer.OfferId).SequenceEqual(["sooner", "soon-discount", "later", "app:2", "app:1"])
            && !mixed.All.Any(item => item.Offer.IsComingSoon),
            "Los juegos sin salir van tras las ofertas con fecha, en el orden de la tienda, sin los que ya han salido y sin entrar en el catálogo");
        Check(!soonSnapshot.All.Any(item => item.Offer.OfferId is "later" or "sooner" or "soon-discount" or "over")
            && soonSnapshot.All.Any(item => item.Offer.OfferId == "now") && soonSnapshot.Giveaways.All(item => item.Offer.OfferId == "now"),
            "Lo que aún no ha empezado no aparece entre las ofertas disponibles ni en los regalos de ahora, y lo ya terminado no aparece en ningún sitio");
        Check(ControllerStoreCatalogService.Query(soonSnapshot, new(ControllerStoreCategory.ComingSoon)).Count == 3
            && ControllerStoreCatalogService.Query(soonSnapshot, new(ControllerStoreCategory.ComingSoon, Store: "Nowhere")).Count == 0
            && ControllerStoreCatalogService.Query(soonSnapshot, new(ControllerStoreCategory.ComingSoon, Search: "Later")).Single().Offer.OfferId == "later",
            "La categoría Próximamente respeta la búsqueda y el filtro de tienda");
        Check(soonSnapshot.Find("TestFreeStore:later")?.Offer.Title == "Later Free" && soonSnapshot.Find("TestFreeStore:now") is not null && soonSnapshot.Find("TestFreeStore:over") is null,
            "Una oferta de Próximamente se encuentra por su clave igual que las demás");

        static ControllerStoreItem BannerItem(GameOffer offer, string productKey, ControllerSupport support) =>
            new(offer, offer.StableKey, productKey, false, null, support, null);
    }

    private static GameOffer EditorialDiscount(
        string title,
        int discount,
        DateTimeOffset now,
        string provider = "TestStore",
        string? offerId = null,
        string? steamAppId = null,
        string store = "Test Store",
        OfferProductKind productKind = OfferProductKind.Game,
        OfferMoney? currentPrice = null,
        OfferMoney? originalPrice = null,
        string? url = "https://store.test/game",
        DateTimeOffset? start = null,
        DateTimeOffset? end = null,
        string? canonicalId = null,
        bool hasCurrentPrice = true,
        bool hasOriginalPrice = true)
    {
        var suffix = steamAppId ?? "test";
        return new GameOffer(provider, offerId ?? $"{suffix}-{title}", title, GameOfferKind.Discount, productKind,
            store, "ES", hasCurrentPrice ? currentPrice ?? new OfferMoney(5000, "EUR", 2) : null,
            hasOriginalPrice ? originalPrice ?? new OfferMoney(10000, "EUR", 2) : null,
            discount, url, "https://cdn.test/game.jpg", start, end, null, canonicalId, "Tests", null, now,
            StoreProductType: steamAppId is null ? null : "app", StoreProductId: steamAppId);
    }

    private static GameOffer EditorialGiveaway(
        string title,
        DateTimeOffset now,
        string offerId,
        OfferProductKind productKind = OfferProductKind.Game,
        OfferPromotionMode mode = OfferPromotionMode.TemporaryGiveaway,
        DateTimeOffset? end = null) =>
        new("TestFreeStore", offerId, title, GameOfferKind.Giveaway, productKind, "Test Store", "ES",
            new OfferMoney(0, "EUR", 2), new OfferMoney(1000, "EUR", 2), null, "https://store.test/claim",
            null, null, end, null, null, "Tests", null, now, PromotionMode: mode);

    private static async Task RunStoreOfferParserChecksAsync()
    {
        Check(SteamStoreOffersProvider.TryParseLocalizedMoney("1.299,99 €", "EUR", 2, out var esMoney)
            && esMoney is { MinorUnits: 129999, Currency: "EUR" }, "Steam analiza precios españoles con separadores de miles y decimales");
        Check(SteamStoreOffersProvider.TryParseLocalizedMoney("¥1,299", "JPY", 0, out var jpMoney)
            && jpMoney is { MinorUnits: 1299, Currency: "JPY", FractionDigits: 0 }, "Steam conserva monedas sin decimales");
        Check(!SteamStoreOffersProvider.TryParseLocalizedMoney("precio no disponible", "EUR", 2, out _),
            "Steam rechaza precios localizados no numéricos");

        var steamHtml = """
            <div id="search_result_container">
              <a class="search_result_row" href="https://store.steampowered.com/app/12345/test-game/">
                <div class="search_capsule"><img src="https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/12345/capsule.jpg"></div>
                <div class="search_name ellipsis"><span class="title">Test &amp; Game</span></div>
                <div class="search_price_discount_combined"><div class="discount_block" data-price-final="499" data-discount="50"><div class="discount_original_price">9,99€</div></div></div>
              </a>
              <a class="search_result_row" href="https://store.steampowered.com/sub/98765/">
                <div class="search_name ellipsis"><span class="title">Weekend Trial</span></div>
                <div class="discount_block" data-price-final="0" data-discount="100"><div class="discount_original_price">4,99€</div></div>
              </a>
              <div class="search_result_row"><span class="title">No price data</span></div>
            </div>
            """;
        var steamPage = SteamStoreOffersProvider.ParsePage(Encoding.UTF8.GetBytes(steamHtml), "ES");
        Check(steamPage.RowCount == 3 && steamPage.Offers.Count == 2, "Steam conserva la paginación aunque descarte filas que no son ofertas válidas");
        var steamOffer = steamPage.Offers.Single(offer => offer.OfferId == "app:12345");
        Check(steamOffer.Title == "Test & Game" && steamOffer.CurrentPrice is { MinorUnits: 499, Currency: "EUR" }
            && steamOffer.OriginalPrice is { MinorUnits: 999 } && steamOffer.DiscountPercent == 50,
            "Steam extrae identidad, título y precio sin consultar cada ficha individual");
        Check(steamOffer.HeroImageUrl == "https://cdn.akamai.steamstatic.com/steam/apps/12345/header.jpg",
            "Steam aporta una imagen horizontal por App ID para la portada editorial");
        var steamPackage = steamPage.Offers.Single(offer => offer.OfferId == "sub:98765");
        Check(steamPackage.ProductKind == OfferProductKind.Bundle && steamPackage.Kind == GameOfferKind.Giveaway
            && steamPackage.EffectivePromotionMode == OfferPromotionMode.TemporaryAccess,
            "Steam mantiene paquetes separados y distingue el acceso temporal gratuito");
        try
        {
            SteamStoreOffersProvider.ParsePage(Encoding.UTF8.GetBytes("<html><body>Access denied</body></html>"), "ES");
            throw new Exception("Una página de bloqueo de Steam se aceptó como catálogo vacío.");
        }
        catch (OfferApiException error) { Check(error.Failure == OfferApiFailure.Protocol, "Steam no convierte páginas de bloqueo en catálogos vacíos"); }

        var now = DateTimeOffset.UtcNow;
        var currentStart = now.AddHours(-2).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var currentEnd = now.AddDays(5).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var upcomingStart = now.AddDays(3).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var upcomingEnd = now.AddDays(10).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var epicPromotionsJson = $$$$$"""
            {"data":{"Catalog":{"searchStore":{"elements":[
              {"id":"current-id","namespace":"current-ns","title":"Current Free Game","productSlug":"current-free","price":{"totalPrice":{"discountPrice":0,"originalPrice":1999,"currencyCode":"EUR","currencyInfo":{"decimals":2}}},"keyImages":[{"type":"OfferImageTall","url":"https://cdn1.epicgames.com/offer/current.jpg"},{"type":"OfferImageWide","url":"https://cdn1.epicgames.com/offer/current-wide.jpg"}],"promotions":{"promotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{currentStart}}}}}","endDate":"{{{{{currentEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":0}}]}]}},
              {"id":"upcoming-id","namespace":"upcoming-ns","title":"Upcoming Free Game","productSlug":"upcoming-free","price":{"totalPrice":{"discountPrice":1299,"originalPrice":1299,"currencyCode":"EUR","currencyInfo":{"decimals":2}}},"keyImages":[],"promotions":{"upcomingPromotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{upcomingStart}}}}}","endDate":"{{{{{upcomingEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":0}}]}]}},
              {"id":"f2p-id","namespace":"f2p-ns","title":"Permanent Free Game","productSlug":"permanent-free","price":{"totalPrice":{"discountPrice":0,"originalPrice":0,"currencyCode":"EUR","currencyInfo":{"decimals":2}}},"promotions":{"upcomingPromotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{upcomingStart}}}}}","endDate":"{{{{{upcomingEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":0}}]}]}},
              {"id":"partial-id","namespace":"partial-ns","title":"Not Fully Free","productSlug":"partial-free","price":{"totalPrice":{"discountPrice":0,"originalPrice":1999,"currencyCode":"EUR","currencyInfo":{"decimals":2}}},"promotions":{"promotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{currentStart}}}}}","endDate":"{{{{{currentEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":50}}]}]}}
            ]}}}}
            """;
        var epicFreeBatch = EpicOfferParsing.ParsePromotions(Encoding.UTF8.GetBytes(epicPromotionsJson), "ES", "es-ES");
        Check(epicFreeBatch.IsComplete && epicFreeBatch.Offers.Count == 2,
            "Epic incluye juegos gratis actuales y próximos pero excluye F2P y promociones parciales");
        var upcomingOffer = epicFreeBatch.Offers.Single(offer => offer.OfferId == "upcoming-ns:upcoming-id");
        Check(upcomingOffer.IsUpcoming && upcomingOffer.CurrentPrice is { MinorUnits: 0 }
            && upcomingOffer.OriginalPrice is { MinorUnits: 1299 } && upcomingOffer.Url!.Contains("/p/upcoming-free", StringComparison.Ordinal),
            "Epic conserva fechas, precio gratuito futuro y enlace del producto");
        var currentEpicOffer = epicFreeBatch.Offers.Single(offer => offer.OfferId == "current-ns:current-id");
        Check(currentEpicOffer.EffectivePromotionMode == OfferPromotionMode.TemporaryGiveaway
            && currentEpicOffer.AccessType == OfferAccessType.StoreClaim && currentEpicOffer.EndsAtUtc.HasValue,
            "Epic identifica los regalos temporales y sus fechas de disponibilidad");
        Check(currentEpicOffer.ImageUrl == "https://cdn1.epicgames.com/offer/current.jpg"
            && currentEpicOffer.HeroImageUrl == "https://cdn1.epicgames.com/offer/current-wide.jpg"
            && upcomingOffer.HeroImageUrl is null,
            "Un juego gratis de Epic guarda su imagen horizontal para rellenar la tarjeta, además de la carátula vertical");
        using (var epicFreeProvider = new EpicPromotionsOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
        {
            Check(request.RequestUri!.Query.Contains("country=ES") && request.RequestUri.Query.Contains("locale=es-ES"),
                "La consulta pública de promociones Epic usa la región y el idioma seleccionados");
            return JsonResponse(epicPromotionsJson);
        }))))
        {
            var batch = await epicFreeProvider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["epic"]), null, 1));
            Check(batch.IsComplete && batch.Offers.Count == 2, "El proveedor Epic integra las promociones gratuitas del endpoint público");
        }

        var expiredStart = now.AddDays(-10).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var expiredEnd = now.AddDays(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var epicSaleJson = $$$$$"""
            {"data":{"Catalog":{"searchStore":{"elements":[
              {"id":"sale-id","namespace":"sale-ns","title":"Epic Sale Game","productSlug":"sale-game","keyImages":[{"type":"OfferImageWide","url":"https://cdn1.epicgames.com/offer/sale.jpg"}],"price":{"totalPrice":{"discountPrice":999,"originalPrice":2499,"currencyCode":"KWD","currencyInfo":{"decimals":3}}},"promotions":{"promotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{currentStart}}}}}","endDate":"{{{{{currentEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":20}}]}]}},
              {"id":"expired-id","namespace":"sale-ns","title":"Expired Sale","productSlug":"expired-sale","keyImages":[],"price":{"totalPrice":{"discountPrice":500,"originalPrice":1000,"currencyCode":"EUR","currencyInfo":{"decimals":2}}},"promotions":{"promotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{expiredStart}}}}}","endDate":"{{{{{expiredEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":50}}]}]}},
              {"id":"f2p-id","namespace":"f2p-ns","title":"Permanent Free","productSlug":"free-game","keyImages":[],"price":{"totalPrice":{"discountPrice":0,"originalPrice":0,"currencyCode":"EUR","currencyInfo":{"decimals":2}}},"promotions":{"promotionalOffers":[{"promotionalOffers":[{"startDate":"{{{{{currentStart}}}}}","endDate":"{{{{{currentEnd}}}}}","discountSetting":{"discountType":"PERCENTAGE","discountPercentage":0}}]}]}}
            ]}}}}
            """;
        var epicSalesBatch = EpicOfferParsing.ParseStorePromotions(Encoding.UTF8.GetBytes(epicSaleJson), "ES", "es-ES");
        Check(epicSalesBatch.IsComplete && epicSalesBatch.Offers.Count == 1
            && epicSalesBatch.Offers[0].OfferId == "sale-ns:sale-id"
            && epicSalesBatch.Offers[0].CurrentPrice is { MinorUnits: 999, Currency: "KWD", FractionDigits: 3 }
            && epicSalesBatch.Offers[0].DiscountPercent == 60
            && epicSalesBatch.Offers[0].HeroImageUrl == "https://cdn1.epicgames.com/offer/sale.jpg",
            "Epic toma descuentos activos del feed, conserva decimales de moneda y excluye promociones vencidas y F2P");
        using (var epicStoreProvider = new EpicStoreOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
        {
            var uri = request.RequestUri!;
            Check(request.Method == HttpMethod.Get && uri.Host == "store-site-backend-static.ak.epicgames.com"
                && uri.AbsolutePath == "/freeGamesPromotions",
                "Los descuentos Epic usan el feed público promocional accesible");
            Check(uri.Query.Contains("country=ES") && uri.Query.Contains("locale=es-ES"),
                "Epic aplica región e idioma al consultar el feed de descuentos");
            return JsonResponse(epicSaleJson);
        }))))
        {
            var batch = await epicStoreProvider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["epic"]), null, 1));
            Check(batch.IsComplete && batch.Offers.Count == 1 && batch.Offers[0].Provider == "EpicStore",
                "El proveedor de descuentos Epic publica las rebajas encontradas en el feed");
        }

        var steamRows = new StringBuilder("<div id=\"search_result_container\">");
        for (var index = 0; index < 100; index++)
            steamRows.Append($"<a class=\"search_result_row\" href=\"https://store.steampowered.com/app/{1000 + index}/game/\"><div class=\"search_name\"><span class=\"title\">Game {index}</span></div><div class=\"discount_block\" data-price-final=\"499\" data-discount=\"50\"><div class=\"discount_original_price\">9,99€</div></div></a>");
        steamRows.Append("</div>");
        using (var steamProvider = new SteamStoreOffersProvider(new HttpClient(new OfferFakeHandler((request, _) =>
        {
            Check(request.RequestUri!.Query.Contains("specials=1") && request.RequestUri.Query.Contains("category1=998")
                && request.RequestUri.Query.Contains("cc=es"), "La búsqueda de Steam limita los resultados a ofertas de juegos de la región seleccionada");
            var content = request.RequestUri.Query.Contains("start=100") ? steamHtml : steamRows.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/html") };
        }))))
        {
            var first = await steamProvider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null, 1));
            Check(!first.IsComplete && first.NextCursor == "100" && first.Offers.Count == 100,
                "Steam conserva el cursor y todas las identidades app en un lote completo");
            var resumed = await steamProvider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(["steam"]), null, 1,
                first.NextCursor, first.Offers));
            Check(resumed.IsComplete && resumed.Offers.Count == 102,
                "Steam reanuda en el siguiente offset y combina la página final con la caché parcial");
        }
        try
        {
            EpicOfferParsing.ParseStorePromotions(Encoding.UTF8.GetBytes("{}"), "ES", "es-ES");
            throw new Exception("Una respuesta Epic con esquema inválido se aceptó como catálogo vacío.");
        }
        catch (OfferApiException error) { Check(error.Failure == OfferApiFailure.Protocol, "Epic clasifica respuestas incompletas y no simula un catálogo vacío"); }
        await Task.CompletedTask;
    }

    private static async Task RunOfferLiveChecksAsync()
    {
        var providers = new IGameOffersProvider[]
        {
            new SteamStoreOffersProvider(),
            new EpicStoreOffersProvider(),
            new EpicPromotionsOffersProvider(),
            new SteamComingSoonOffersProvider()
        };
        try
        {
            foreach (var provider in providers)
            {
                try
                {
                    var store = provider.Provider.StartsWith("Steam", StringComparison.Ordinal) ? "steam" : "epic";
                    var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>([store]), null, 1));
                    Console.WriteLine($"{provider.Provider}: {batch.State}, {batch.Offers.Count} ofertas, completo={batch.IsComplete}, cursor={batch.NextCursor ?? "ninguno"}.");
                    if (batch.Offers.FirstOrDefault(offer => offer.CoverImageUrl is not null) is { } sample)
                        Console.WriteLine($"  {batch.Offers.Count(offer => offer.CoverImageUrl is not null)} con carátula; ejemplo {sample.Title}: {sample.CoverImageUrl} | {sample.HeroImageUrl} | {sample.ImageUrl}");
                }
                catch (OfferApiException error)
                {
                    Console.WriteLine($"{provider.Provider}: no disponible ({error.Failure}).");
                }
            }
        }
        finally
        {
            foreach (var disposable in providers.OfType<IDisposable>()) disposable.Dispose();
        }
    }

    private static async Task CheckSteamFeaturedMediaAsync()
    {
        using var http = new HttpClient(new OfferFakeHandler((request, _) =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query["?input_json=".Length..]);
            using var parameters = JsonDocument.Parse(query);
            var data = parameters.RootElement.GetProperty("data_request");
            Check(data.GetProperty("include_assets").GetBoolean() && data.GetProperty("include_screenshots").GetBoolean()
                && data.GetProperty("include_reviews").GetBoolean(), "El carrusel solicita arte, capturas y reseñas para el App ID de Steam");
            var result = JsonResponse("""
                {"response":{"store_items":[{"appid":620,"name":"Portal 2",
                "assets":{"asset_url_format":"steam/apps/620/hash/${FILENAME}?t=1",
                    "main_capsule":"capsule_616x353.jpg","main_capsule_2x":"capsule_1232x706.jpg","header":"header.jpg"},
                "reviews":{"summary_language_specific":{"review_count":58,"review_score_label":"Excellent"},
                    "summary_filtered":{"review_count":100,"review_score_label":"Positive"}},
                "screenshots":{"all_ages_screenshots":[
                    {"filename":"steam/apps/620/ss_four.jpg","ordinal":4},
                    {"filename":"steam/apps/620/ss_two.jpg","ordinal":2},
                    {"filename":"steam/apps/620/ss_five.jpg","ordinal":5},
                    {"filename":"steam/apps/620/ss_first.jpg","ordinal":1},
                    {"filename":"steam/apps/621/ss_other.jpg","ordinal":0},
                    {"filename":"steam/apps/620/ss_third.jpg","ordinal":3}],
                    "mature_content_screenshots":[{"filename":"steam/apps/620/ss_mature.jpg","ordinal":0}]}
                }]}}
                """);
            result.RequestMessage = request;
            return result;
        }));
        using var steam = new SteamStoreAppSearchService(http);
        var media = await steam.GetFeaturedOfferMediaAsync(620, "ES", CancellationToken.None);
        Check(media?.StoreCapsuleUrls is { Count: 2 } capsules
            && capsules[0] == "https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/620/hash/capsule_1232x706.jpg?t=1"
            && capsules[1].EndsWith("/capsule_616x353.jpg?t=1", StringComparison.Ordinal),
            "Las cápsulas de escaparate se resuelven antes que las imágenes de biblioteca");
        Check(media?.StoreScreenshotUrls?.Select(url => new Uri(url).Segments[^1]).SequenceEqual(
            new[] { "ss_first.jpg", "ss_two.jpg", "ss_third.jpg", "ss_four.jpg" }) == true,
            "Las cuatro capturas corresponden al juego, siguen el orden de Steam y proceden de su galería pública general");
        Check(media?.ReviewSummary is { Count: 58, Label: "Excellent" }, "Se usa el resumen de reseñas del idioma de la interfaz");
    }

    private sealed class OfferFakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request, Interlocked.Increment(ref _requests)));
        }
    }

    // fails on its first call, answers (empty) afterwards
    private sealed class CountingOfferProvider(string provider) : IGameOffersProvider
    {
        public string Provider { get; } = provider;
        public int Calls { get; set; }
        public Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(++Calls == 1
                ? new OfferProviderBatch(Provider, OfferProviderState.Failed, false, [], DateTimeOffset.UtcNow, "Sin conexión.", "Network")
                : new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "No hay resultados de prueba."));
    }

    // answers a first page and leaves the rest for a later call
    private sealed class HalfReadOfferProvider(string provider) : IGameOffersProvider
    {
        public string Provider { get; } = provider;
        public Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OfferProviderBatch(Provider, OfferProviderState.Ready, false, [], DateTimeOffset.UtcNow, "Primera página.", null, "100"));
    }

    private sealed class FixedOfferProvider(string provider) : IGameOffersProvider
    {
        public string Provider { get; } = provider;
        public Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OfferProviderBatch(Provider, OfferProviderState.Empty, true, [], DateTimeOffset.UtcNow, "No hay resultados de prueba."));
    }
}
