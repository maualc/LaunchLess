using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Services.Offers;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunOfferChecksAsync()
    {
        using (var document = JsonDocument.Parse("{\"amount\":0,\"amountInt\":0,\"currency\":\"EUR\"}"))
        {
            var zero = OfferMoney.FromApi(document.RootElement);
            Check(zero is { MinorUnits: 0, Currency: "EUR", FractionDigits: 2 }, "Precio cero válido y distinto de precio ausente");
        }
        using (var document = JsonDocument.Parse("{\"amount\":1.234,\"currency\":\"EUR\"}"))
            Check(OfferMoney.FromApi(document.RootElement) is null, "Precio con precisión no representable rechazado sin redondeo");
        using (var document = JsonDocument.Parse("{\"amount\":-1,\"amountInt\":-100,\"currency\":\"EUR\"}"))
            Check(OfferMoney.FromApi(document.RootElement) is null, "Precio negativo rechazado como dato de proveedor inválido");

        var gamerJson = """
            [
              {"id":1,"title":"PC game","type":"game","platforms":"PC, Steam","worth":"$9.99","thumbnail":"https://www.gamerpower.com/images/game.jpg","instructions":"Consulta el acceso","gamerpower_url":"https://www.gamerpower.com/giveaway/pc-game","end_date":"N/A"},
              {"id":2,"title":"In-game items","type":"loot","platforms":"PC"},
              {"id":3,"title":"Playtest","type":"beta","platforms":"PC"},
              {"id":4,"title":"Console game","type":"game","platforms":"PS5"}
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
            Check(batch.IsComplete && batch.Offers.Count == 1, "GamerPower filtra botín, betas y consolas");
            Check(batch.Offers[0].CurrentPrice is null && batch.Offers[0].ReferenceWorth == "$9.99", "El valor de referencia no se convierte en precio local");
            Check(batch.Offers[0].AccessType == OfferAccessType.Unknown && batch.Offers[0].SourceName == "GamerPower", "GamerPower no afirma que la promoción sea una clave o un claim directo");
        }
        using (var provider = new GamerPowerOffersProvider(new HttpClient(new OfferFakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Created)))))
        {
            var batch = await provider.FetchAsync(new GameOffersRequest("ES", new HashSet<string>(), null));
            Check(batch.IsComplete && batch.State == OfferProviderState.Empty && batch.Offers.Count == 0, "HTTP 201 de GamerPower es una respuesta vacía correcta");
        }

        Check(IsThereAnyDealOffersProvider.MapStore("Humble Store") == "humble"
            && IsThereAnyDealOffersProvider.MapStore("Fanatical") == "fanatical"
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

        var temp = Path.Combine(Path.GetTempPath(), "LauncherLess-offers-" + Guid.NewGuid().ToString("N"));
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
                Check(Convert.ToInt32(await legacyVersion.ExecuteScalarAsync()) == 2,
                    "La caché de ofertas existente se migra sin perder sus instantáneas");
            }

            var cache = new OffersCacheStore(Path.Combine(temp, "offers.db"));
            await cache.InitializeAsync();
            await using (var schemaConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cache.DatabasePath }.ToString()))
            {
                await schemaConnection.OpenAsync();
                await using var schemaCommand = schemaConnection.CreateCommand();
                schemaCommand.CommandText = "PRAGMA user_version;";
                Check(Convert.ToInt32(await schemaCommand.ExecuteScalarAsync()) == 2, "La caché nueva instala el esquema de observaciones y notificaciones");
            }
            var offer = parsed[0] with { ObservedAtUtc = DateTimeOffset.UtcNow };
            await cache.SaveCompleteSnapshotAsync("IsThereAnyDeal", "deals:ES:steam", DateTimeOffset.UtcNow, [offer]);
            await cache.RecordAttemptAsync("IsThereAnyDeal", "deals:ES:steam", DateTimeOffset.UtcNow, "Failed", "Service");
            var snapshots = await cache.GetSnapshotsAsync();
            Check(snapshots.Count == 1 && snapshots[0].Offers.Single().Title == "Sample Game", "Un fallo de sincronización conserva la última caché completa");
            Check(snapshots[0].Offers.Single().CurrentPrice is { MinorUnits: 0 }, "La caché conserva el precio numérico cero");

            var freeCalls = 0;
            var freeFeedJson = "[{\"id\":12,\"title\":\"Free Sample\",\"type\":\"game\",\"platforms\":\"PC, Steam\",\"gamerpower_url\":\"https://www.gamerpower.com/giveaway/free-sample\"}]";
            using var freeProvider = new GamerPowerOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
                Interlocked.Increment(ref freeCalls) == 1 ? JsonResponse(freeFeedJson) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
            using var dealsProvider = new IsThereAnyDealOffersProvider(new HttpClient(new OfferFakeHandler((_, _) =>
                throw new InvalidOperationException("ITAD must not be called without a key."))));
            var catalog = new OffersCatalogService(cache, new IsThereAnyDealCredentialStore(temp), freeProvider, dealsProvider);
            await catalog.InitializeAsync();
            var initialFeed = await catalog.RefreshAsync("ES", new HashSet<string>(["steam", "epic", "gog", "humble", "fanatical"]));
            Check(initialFeed.SuccessfulProviders == 1 && !initialFeed.HadFailures && initialFeed.Feed.Offers.Single().Title == "Free Sample",
                "El catálogo combina la promoción disponible con ITAD opcional sin clave");
            var failedRefresh = await catalog.RefreshAsync("ES", new HashSet<string>(["steam", "epic", "gog", "humble", "fanatical"]));
            Check(failedRefresh.HadFailures && failedRefresh.Feed.Offers.Single().Title == "Free Sample",
                "Un proveedor caído conserva en el catálogo la última lista completa");
            Check(failedRefresh.Feed.StatusMessage.Contains("se conserva", StringComparison.OrdinalIgnoreCase),
                "La vista de catálogo explica que sigue mostrando resultados guardados");
            catalog.Dispose();

            var library = new LibraryStore(Path.Combine(temp, "library.db"));
            await library.InitializeAsync();
            Check(DatabaseMigrations.CurrentVersion == 10, "Migración de biblioteca a la versión 10");
            await library.SetOfferTrackedAsync(offer, true);
            var tracked = (await library.GetTrackedOffersAsync()).Single();
            Check(tracked.IsWatched && !tracked.NotificationsEnabled && tracked.TargetPrice is null, "El seguimiento se crea con notificaciones desactivadas y sin precio objetivo");
            var target = new OfferMoney(1500, "EUR", 2);
            await library.SaveOfferWatchSettingsAsync("IsThereAnyDeal", offer.OfferId, "ES", target, notificationsEnabled: true);
            var rule = (await library.GetOfferWatchRulesAsync()).Single();
            Check(rule.TargetPrice == target && rule.NotificationsEnabled, "La regla guarda el precio objetivo en unidades menores y la preferencia explícita");

            var fixtureExecutable = Path.Combine(AppContext.BaseDirectory, "LauncherLess.Checks.exe");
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

    private sealed class OfferFakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request, Interlocked.Increment(ref _requests)));
        }
    }
}
