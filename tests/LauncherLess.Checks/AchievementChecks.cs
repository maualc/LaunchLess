using LauncherLess.Desktop.Models.Achievements;
using System.IO;

internal static partial class Program
{
    private static async Task RunAchievementChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Achievement Game','Steam','steam://run/100','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','steam://run/100');
            INSERT INTO GameAchievements(GameCopyId,ExternalId,Name,Description,IsSecret) VALUES(1,'secret','Spoiler','Secret description',1);
            """);
        var legacy = await library.Store.GetAchievementViewAsync(1);
        Check(legacy.IsLegacy && legacy.Achievements.Single().Name == LauncherLess.Desktop.Services.LocalizationService.Translate("Logro oculto"), "Legado sin cuenta conserva datos y oculta secretos");
        Check((await library.Store.GetAchievementCardSummariesAsync())[1] == (0, 0, -1d), "Tarjetas excluyen progreso legado sin verificar");
        Check((await library.Store.GetProfileAsync()).AchievementsTotal == 0, "Legado excluido de métricas verificadas");
        var now = DateTimeOffset.UtcNow;
        var catalog = new AchievementCatalogSnapshot("Steam", "100", "es-ES",
            [new("first", null, "First", "First", "Description", "Description", null, null, false, true),
             new("secret", null, "Spoiler", "Spoiler", "Secret", "Secret", null, null, true, true)], true, now);
        var account = new AchievementAccount("Steam", "76561198000000001", "First profile");
        var progress = new AchievementProgressSnapshot("Steam", "100", account,
            [new("first", null, AchievementState.Unlocked, null, null, now), new("secret", null, AchievementState.Locked, null, null, null)], [], true, "Current", now);
        var snapshot = new AchievementSyncSnapshot(catalog, progress);
        await library.Store.EnsureAchievementAccountAsync(account);
        await library.Store.SaveAchievementSnapshotAsync(snapshot);
        await library.Store.SaveAchievementSnapshotAsync(snapshot);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM AchievementPlayerStates;") == 2, "Repetición no duplica estados");
        var profile = await library.Store.GetProfileAsync();
        Check(profile.AchievementsUnlocked == 1 && profile.AchievementsTotal == 2 && profile.AchievementsHundredPercentGames == 0, "Métricas completas sin falso 100 por ciento");
        var verifiedView = await library.Store.GetAchievementViewAsync(1);
        Check(verifiedView.CatalogComplete && verifiedView.ProgressComplete, "La lectura distingue catálogo y progreso completos");
        Check((await library.Store.GetAchievementCardSummariesAsync())[1] == (1, 2, 50d), "Resumen conjunto coincide con el detalle verificado");
        Check(profile.RecentAchievements.Count == 1, "Desbloqueos recientes usan fecha remota");
        await library.Store.SaveAchievementSnapshotAsync(snapshot with { Progress = progress with { IsComplete = false, States = [], Status = "Partial" } });
        var partialView = await library.Store.GetAchievementViewAsync(1);
        Check((await library.Store.GetAchievementCardSummariesAsync())[1] == (1, 2, -1d), "Resumen conjunto conserva recuentos sin inventar porcentaje parcial");
        Check(partialView.Achievements.Count(item => item.IsUnlocked) == 1 && partialView.CatalogComplete && !partialView.ProgressComplete,
            "Respuesta parcial conserva desbloqueos e informa que el progreso está incompleto");
        var second = account with { ExternalAccountId = "76561198000000002", DisplayName = "Second profile" };
        await library.Store.EnsureAchievementAccountAsync(second);
        Check((await library.Store.GetAchievementCardSummariesAsync())[1] == (0, 2, -1d), "Resumen conjunto utiliza la cuenta seleccionada");
        Check((await library.Store.GetProfileAsync()).AchievementsUnlocked == 0, "Cambio de cuenta no suma historial ajeno");
        try { await library.Store.SaveAchievementSnapshotAsync(snapshot); throw new Exception("Se aceptó cuenta anterior"); }
        catch (InvalidOperationException) { Check(true, "Resultado tardío de cuenta anterior rechazado"); }
        await library.Store.EnsureAchievementAccountAsync(account);
        var completed = progress with { States = progress.States.Select(item => item with { State = AchievementState.Unlocked, UnlockedAtUtc = now }).ToArray() };
        await library.Store.SaveAchievementSnapshotAsync(snapshot with { Progress = completed });
        Check((await library.Store.GetProfileAsync()).AchievementsHundredPercentGames == 1 && (await library.Store.GetProfileAsync()).PlatinumGames == 1, "100 por ciento Steam concede platino independiente de la tienda");
        await library.Store.DisconnectAchievementProviderAsync("Steam");
        Check((await library.Store.GetAchievementCardSummariesAsync())[1] == (2, 2, 100d), "Resumen conjunto conserva progreso de cuenta desconectada");
        Check(!(await library.Store.GetAchievementViewAsync(1)).IsConnected && (await library.Store.GetProfileAsync()).AchievementsUnlocked == 2, "Desconexión conserva perfil e historial");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        try { await library.Store.SaveAchievementSnapshotAsync(snapshot, cancellation.Token); throw new Exception("No canceló"); }
        catch (OperationCanceledException) { Check(await library.ScalarAsync("SELECT COUNT(*) FROM AchievementPlayerStates;") == 2, "Cancelación conserva estado anterior"); }
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM pragma_foreign_key_check;") == 0, "Integridad de relaciones de logros");
        using var handler = new FakeHandler((request, number) => number == 1
            ? Json("""{"data":{"Achievement":{"productAchievementsRecordBySandbox":{"sandboxId":"scope","totalAchievements":2,"achievements":[{"achievement":{"name":"first"}},{"achievement":{"name":"second"}}]}}}}""")
            : Json("""{"data":{"PlayerAchievement":{"playerAchievementGameRecordsBySandbox":{"records":[{"totalUnlocked":1,"playerAwards":[],"playerAchievements":[{"playerAchievement":{"sandboxId":"scope","epicAccountId":"account-test","achievementName":"first","unlocked":true}}]}]}}}}"""));
        using var http = new System.Net.Http.HttpClient(handler);
        using var api = new LauncherLess.Desktop.Services.Epic.EpicApiClient(http);
        var sparse = await api.GetAchievementSnapshotAsync(TestSession(), "scope");
        Check(sparse.Progress.IsComplete && sparse.Progress.States.Count == 2 && sparse.Progress.States.Count(item => item.State == AchievementState.Locked) == 1,
            "Epic disperso completa pendientes solo con contador autoritativo");
        using var steamHandler = new FakeHandler((request, number) => number == 1
            ? Json("""{"game":{"availableGameStats":{"achievements":[{"name":"one","displayName":"One","hidden":0}]}}}""")
            : Json("""{"playerstats":{"steamID":"76561198000000001","success":true,"achievements":[{"apiname":"one","achieved":1,"unlocktime":1700000000}]}}"""));
        using var steamHttp = new System.Net.Http.HttpClient(steamHandler);
        using var steam = new LauncherLess.Desktop.Services.SteamWebApiClient(steamHttp);
        var steamSnapshot = await steam.GetAchievementSnapshotAsync("synthetic", "76561198000000001", 100);
        Check(steamSnapshot.Progress.IsComplete && steamSnapshot.Progress.States.Single().State == AchievementState.Unlocked, "Steam reconcilia esquema y jugador por identificador estable");
        using var unavailableHandler = new FakeHandler((request, number) => number == 1
            ? Json("""{"game":{"availableGameStats":{"achievements":[{"name":"one","displayName":"One","hidden":0}]}}}""")
            : new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                { Content = new System.Net.Http.StringContent("""{"playerstats":{"success":false,"error":"Requested app has no stats"}}""") });
        using var unavailableHttp = new System.Net.Http.HttpClient(unavailableHandler);
        using var unavailableSteam = new LauncherLess.Desktop.Services.SteamWebApiClient(unavailableHttp);
        var unavailableSnapshot = await unavailableSteam.GetAchievementSnapshotAsync("synthetic", "76561198000000001", 100);
        Check(unavailableSnapshot.Catalog.IsComplete && unavailableSnapshot.Catalog.Definitions.Count == 1,
            "Steam 403 de progreso conserva catálogo accesible");
        Check(!unavailableSnapshot.Progress.IsComplete && unavailableSnapshot.Progress.States.Count == 0
            && unavailableSnapshot.Progress.Status == "PrivateOrUnavailable", "Steam 403 de estadísticas no inventa cero desbloqueos ni acusa clave inválida");
        using var rejectedHandler = new FakeHandler((request, number) => number == 1
            ? Json("""{"game":{"availableGameStats":{"achievements":[{"name":"one","displayName":"One","hidden":0}]}}}""")
            : new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                { Content = new System.Net.Http.StringContent("<html>Access denied. Verify your key parameter.</html>") });
        using var rejectedHttp = new System.Net.Http.HttpClient(rejectedHandler);
        using var rejectedSteam = new LauncherLess.Desktop.Services.SteamWebApiClient(rejectedHttp);
        try { await rejectedSteam.GetAchievementSnapshotAsync("synthetic", "76561198000000001", 100); throw new Exception("Se aceptó rechazo HTML de credencial"); }
        catch (InvalidOperationException exception) { Check(exception.Message.Contains("HTTP 403"), "Rechazo real de acceso Steam sigue siendo error explícito"); }
        using var privateHandler = new FakeHandler((request, number) => number == 1
            ? Json("""{"game":{"availableGameStats":{"achievements":[{"name":"one","displayName":"One","hidden":0}]}}}""")
            : new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                { Content = new System.Net.Http.StringContent("""{"playerstats":{"success":false,"error":"Profile is not public"}}""") });
        using var privateHttp = new System.Net.Http.HttpClient(privateHandler);
        using var privateSteam = new LauncherLess.Desktop.Services.SteamWebApiClient(privateHttp);
        var privateSnapshot = await privateSteam.GetAchievementSnapshotAsync("synthetic", "76561198000000001", 100);
        Check(privateSnapshot.Progress.Status == "Private", "Privacidad confirmada de Steam se distingue de juego sin estadísticas");
        await library.Store.EnsureAchievementAccountAsync(account);
        await library.Store.SaveAchievementSnapshotAsync(snapshot with { Progress = progress with { IsComplete = false, States = [], Status = "Private" } });
        var privateView = await library.Store.GetAchievementViewAsync(1);
        Check(privateView.Status.Contains("privados") && privateView.Achievements.Count(item => item.IsUnlocked) == 2,
            "Privacidad Steam conserva desbloqueos anteriores y explica acción necesaria");

        using var noProgressHandler = new FakeHandler((request, number) => number == 1
            ? Json("""{"data":{"Achievement":{"productAchievementsRecordBySandbox":{"sandboxId":"scope","totalAchievements":1,"achievements":[{"achievement":{"name":"first"}}]}}}}""")
            : Json("""{"data":{"PlayerAchievement":{"playerAchievementGameRecordsBySandbox":{"records":null}}}}"""));
        using var noProgressHttp = new System.Net.Http.HttpClient(noProgressHandler);
        using var noProgressApi = new LauncherLess.Desktop.Services.Epic.EpicApiClient(noProgressHttp);
        var noProgress = await noProgressApi.GetAchievementSnapshotAsync(TestSession(), "scope");
        Check(noProgress.Catalog.IsComplete && !noProgress.Progress.IsComplete && noProgress.Progress.Status == "NotExposed",
            "Epic records null conserva catálogo y distingue progreso no expuesto");

        using var awardHandler = new FakeHandler((request, number) => number == 1
            ? Json("""{"data":{"Achievement":{"productAchievementsRecordBySandbox":{"sandboxId":"scope","totalAchievements":1,"achievements":[{"achievement":{"name":"first","XP":250}}]}}}}""")
            : Json("""{"data":{"PlayerAchievement":{"playerAchievementGameRecordsBySandbox":{"records":[{"totalUnlocked":1,"playerAwards":[{"awardType":"PLATINUM","achievementSetId":"base","unlockedDateTime":"2026-10-26T12:00:00Z"}],"playerAchievements":[{"playerAchievement":{"sandboxId":"scope","epicAccountId":"account-test","achievementName":"first","unlocked":true}}]}]}}}}"""));
        using var awardHttp = new System.Net.Http.HttpClient(awardHandler);
        using var awardApi = new LauncherLess.Desktop.Services.Epic.EpicApiClient(awardHttp);
        var awarded = await awardApi.GetAchievementSnapshotAsync(TestSession(), "scope");
        Check(awarded.Progress.AwardsComplete && awarded.Progress.Awards.Single().AwardType == "PLATINUM", "Lector Epic conserva premio oficial con conjunto y fecha");
        using var awardsLibrary = new TemporaryLibrary();
        await awardsLibrary.Store.InitializeAsync();
        await awardsLibrary.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Synthetic award game','Epic','','2026-01-01');
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,ProviderNamespace) VALUES(1,'Epic','first','','scope'),(1,'Epic','second','','scope');
            """);
        await awardsLibrary.Store.EnsureAchievementAccountAsync(awarded.Progress.Account);
        await awardsLibrary.Store.SaveAchievementSnapshotAsync(awarded);
        await awardsLibrary.Store.SaveAchievementSnapshotAsync(awarded);
        var awardProfile = await awardsLibrary.Store.GetProfileAsync();
        Check(awardProfile.PlatinumGames == 1 && awardProfile.EpicAchievementXp == 250
            && await awardsLibrary.ScalarAsync("SELECT COUNT(*) FROM AchievementPlayerAwards;") == 1,
            "Premio y XP no se duplican por sincronización ni artefactos Epic");
        var epicCopyView = await awardsLibrary.Store.GetAchievementViewAsync(1);
        await awardsLibrary.SqlAsync("UPDATE AchievementDefinitions SET Tier='bronze',RarityPercent=1 WHERE CatalogId IN (SELECT Id FROM AchievementCatalogs WHERE Provider='Epic');");
        var epicOverview = await awardsLibrary.Store.GetConsoleTrophiesAsync();
        Check(epicOverview.Count > 0 && epicOverview.All(entry => entry.Achievement.Tier == "bronze"
            && LauncherLess.Desktop.Presentation.ConsoleTrophies.Grade(entry.Achievement) == "Bronze"),
            "Console overview preserves Epic official grades instead of reclassifying rare bronze achievements as gold");
        Check(epicCopyView.CatalogComplete && epicCopyView.ProgressComplete && epicCopyView.Awards?.Single().AwardType == "PLATINUM",
            "La vista por copia conserva el premio oficial de Epic junto con el estado de integridad");
        await awardsLibrary.SqlAsync("UPDATE AchievementSyncStates SET LastProgressSuccessUtc='2020-01-01T00:00:00Z';");
        var provider = new SnapshotAchievementProvider(awarded);
        var queue = new LauncherLess.Desktop.Services.Achievements.AchievementSyncService(awardsLibrary.Store, [provider]);
        var candidates = await awardsLibrary.Store.GetAchievementSyncCandidatesAsync();
        var imported = await queue.SyncAllAsync(candidates);
        Check(imported.Total == 1 && imported.Updated == 1 && provider.ReadCount == 1,
            "Cola importa un ámbito una sola vez para varias copias Epic");
        var cached = await queue.SyncAllAsync(candidates);
        Check(cached.Cached == 1 && provider.ReadCount == 1 && (await awardsLibrary.Store.GetProfileAsync()).PlatinumGames == 1,
            "Reimportar reutiliza progreso reciente y no duplica premios");
        var forced = await queue.SyncAllAsync(candidates, forceRefresh: true);
        Check(forced.Updated == 1 && forced.Cached == 0 && provider.ReadCount == 2
            && (await awardsLibrary.Store.GetProfileAsync()).PlatinumGames == 1,
            "La sincronización manual fuerza lectura nueva sin duplicar premios");
        var noAchievementsRequests = 0;
        using var noAchievementsHandler = new FakeHandler((request, number) =>
        {
            noAchievementsRequests++;
            if (!request.RequestUri!.AbsolutePath.Contains("GetSchemaForGame")) throw new Exception("No debe consultar progreso sin logros publicados");
            return Json("""{"game":{"gameName":"No achievements","availableGameStats":{"stats":[]}}}""");
        });
        using var noAchievementsHttp = new System.Net.Http.HttpClient(noAchievementsHandler);
        using var noAchievementsApi = new LauncherLess.Desktop.Services.SteamWebApiClient(noAchievementsHttp);
        var noAchievements = await noAchievementsApi.GetAchievementSnapshotAsync("synthetic", "76561198000000001", 100);
        Check(noAchievements.Catalog.IsComplete && noAchievements.Catalog.Status == "Unsupported"
            && noAchievements.Progress.Status == "Unsupported" && noAchievementsRequests == 1,
            "Esquema Steam sin logros evita pedir progreso ausente o HTTP 500");

        using var perGameLibrary = new TemporaryLibrary();
        await perGameLibrary.Store.InitializeAsync();
        await perGameLibrary.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(10,'First game','Steam','','2026-01-01'),(11,'Second game','Steam','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(10,10,'Steam','100','steam://run/100'),(11,11,'Steam','200','steam://run/200');
            """);
        await perGameLibrary.Store.EnsureAchievementAccountAsync(account);
        var firstCatalog = new AchievementCatalogSnapshot("Steam", "100", "en",
            [new("first-a", null, "First A", "First A", "", "", null, null, false, true),
             new("first-b", null, "First B", "First B", "", "", null, null, false, true)], true, now);
        var firstProgress = new AchievementProgressSnapshot("Steam", "100", account,
            [new("first-a", null, AchievementState.Unlocked, null, null, now), new("first-b", null, AchievementState.Locked, null, null, null)], [], true, "Current", now);
        var secondCatalog = new AchievementCatalogSnapshot("Steam", "200", "en",
            [new("second-a", null, "Second A", "Second A", "", "", null, null, false, true),
             new("second-b", null, "Second B", "Second B", "", "", null, null, false, true),
             new("second-c", null, "Second C", "Second C", "", "", null, null, false, true)], true, now);
        var secondProgress = new AchievementProgressSnapshot("Steam", "200", account,
            [new("second-a", null, AchievementState.Unlocked, null, null, now), new("second-b", null, AchievementState.Unlocked, null, null, now),
             new("second-c", null, AchievementState.Locked, null, null, null)], [], true, "Current", now);
        await perGameLibrary.Store.SaveAchievementSnapshotAsync(new(firstCatalog, firstProgress));
        await perGameLibrary.Store.SaveAchievementSnapshotAsync(new(secondCatalog, secondProgress));
        var firstGameView = await perGameLibrary.Store.GetAchievementViewAsync(10);
        var secondGameView = await perGameLibrary.Store.GetAchievementViewAsync(11);
        Check(firstGameView.Achievements.Count == 2 && firstGameView.Achievements.Count(item => item.IsUnlocked) == 1
            && secondGameView.Achievements.Count == 3 && secondGameView.Achievements.Count(item => item.IsUnlocked) == 2,
            "El resumen por copia mantiene contadores distintos y no mezcla el progreso entre juegos");

        await CheckRetroAchievementsAsync();
        await CheckAchievementV26MigrationAsync();
        await CheckGuildWars2Async();
    }

    private static async Task CheckGuildWars2Async()
    {
        const string apiKey = "synthetic-gw2-api-key";
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var rateLimitedOnce = 0;
        using var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tokeninfo", StringComparison.Ordinal))
                return Json("""{"id":"token-fixture","permissions":["account","progression"]}""");
            if (path.EndsWith("/account", StringComparison.Ordinal))
                return Json("""{"id":"gw2-account-fixture","name":"Player.1234"}""");
            if (path.EndsWith("/achievements", StringComparison.Ordinal) && request.RequestUri.Query.Contains("ids=all", StringComparison.Ordinal))
                return Json("""[{"id":1,"name":"Completed","description":"Complete this","type":"Default","icon":"https://render.guildwars2.com/completed.png","tiers":[{"count":1,"points":5}]},{"id":2,"name":"In progress","description":"Progress this","requirement":"Reach ten","type":"Default","flags":[],"tiers":[{"count":5,"points":5},{"count":10,"points":10}]}]""");
            if (path.EndsWith("/account/achievements", StringComparison.Ordinal))
            {
                if (Interlocked.Exchange(ref rateLimitedOnce, 1) == 0)
                {
                    var limited = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                    return limited;
                }
                var response = Json("""[{"id":1,"done":true,"current":1,"max":1},{"id":2,"done":false,"current":4,"max":10,"repeated":0}]""");
                response.Headers.Add("X-Page-Total", "1");
                response.Headers.Add("X-Result-Total", "2");
                return response;
            }
            throw new Exception($"Unexpected Guild Wars 2 endpoint: {request.RequestUri}");
        });
        using var http = new System.Net.Http.HttpClient(handler);
        var credentials = new LauncherLess.Desktop.Services.Achievements.GuildWars2CredentialStore(library.Store);
        var provider = new LauncherLess.Desktop.Services.Achievements.GuildWars2AchievementProvider(
            new LauncherLess.Desktop.Services.Achievements.GuildWars2ApiClient(http), credentials, library.Store);
        var account = await provider.ConnectAsync(apiKey);
        Check(account.ExternalAccountId == "gw2-account-fixture"
            && (await credentials.GetAsync())?.ApiKey == apiKey
            && await library.Store.GetPreferenceAsync("achievements.guildwars2.apiKey.protected") is { } protectedKey
            && protectedKey != apiKey,
            "Guild Wars 2 valida cuenta y permisos account/progression antes de proteger la clave");
        var service = new LauncherLess.Desktop.Services.Achievements.AchievementSyncService(library.Store, [], targetProviders: [provider]);
        var result = await service.SyncAllTitlesAsync("GuildWars2", AchievementMode.Default, forceRefresh: true);
        var history = await library.Store.GetAchievementTitleHistoryAsync("GuildWars2");
        var scoreRows = await library.ScalarAsync("SELECT COUNT(*) FROM AchievementDefinitions WHERE ScoreUnit='GW2 AP' AND ExperiencePoints IS NULL AND ScoreValue IS NOT NULL;");
        Check(result.Total == 1 && result.Updated == 1 && rateLimitedOnce == 1
            && history.Single().Unlocked == 1 && history.Single().Total == 2 && history.Single().Percent == 50d
            && scoreRows == 2
            && await library.ScalarAsync("SELECT ProgressTarget FROM AchievementPlayerStates state JOIN AchievementDefinitions d ON d.Id=state.DefinitionId WHERE d.ExternalId='2';") == 10,
            "Guild Wars 2 importa progreso paginado, conserva puntos AP separados de XP y respeta Retry-After");

        using var deniedLibrary = new TemporaryLibrary();
        await deniedLibrary.Store.InitializeAsync();
        using var deniedHandler = new FakeHandler((request, _) => Json(request.RequestUri!.AbsolutePath.EndsWith("/tokeninfo", StringComparison.Ordinal)
            ? """{"id":"token-fixture","permissions":["account"]}"""
            : "{}"));
        using var deniedHttp = new System.Net.Http.HttpClient(deniedHandler);
        var denied = new LauncherLess.Desktop.Services.Achievements.GuildWars2AchievementProvider(
            new LauncherLess.Desktop.Services.Achievements.GuildWars2ApiClient(deniedHttp),
            new LauncherLess.Desktop.Services.Achievements.GuildWars2CredentialStore(deniedLibrary.Store), deniedLibrary.Store);
        try { await denied.ConnectAsync("insufficient-scope"); throw new Exception("Se aceptó una clave GW2 sin progression"); }
        catch (LauncherLess.Desktop.Services.Achievements.AchievementProviderException exception)
        {
            Check(exception.Kind == AchievementSyncFailureKind.Permission
                && await deniedLibrary.ScalarAsync("SELECT COUNT(*) FROM ProviderAccounts WHERE Provider='GuildWars2';") == 0,
                "Guild Wars 2 rechaza claves sin permiso progression sin activar ni guardar identidad");
        }
    }

    private static async Task CheckAchievementV26MigrationAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(88,'Migration fixture','Steam','','2026-01-01'); INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(88,88,'Steam','8800','steam://run/8800');");
        var account = new AchievementAccount("Steam", "steam-migration-fixture", "Migration fixture");
        await library.Store.EnsureAchievementAccountAsync(account);
        var now = DateTimeOffset.UtcNow;
        var catalog = new AchievementCatalogSnapshot("Steam", "8800", "en",
            [new("legacy-row", null, "Legacy", "Legacy", "", "", null, null, false, true)], true, now);
        var progress = new AchievementProgressSnapshot("Steam", "8800", account,
            [new("legacy-row", null, AchievementState.Unlocked, null, null, now)], [], true, "Current", now);
        await library.Store.SaveAchievementSnapshotAsync(new(catalog, progress));

        await library.SqlAsync("""
            DROP TABLE AchievementTitleBindings;
            DROP TABLE AchievementAccountTitles;
            DROP TABLE AchievementCatalogTitles;
            DROP TABLE AchievementTitles;
            ALTER TABLE AchievementDefinitions DROP COLUMN ScoreValue;
            ALTER TABLE AchievementDefinitions DROP COLUMN ScoreUnit;
            ALTER TABLE AchievementPlayerStates RENAME TO AchievementPlayerStates_v27;
            DROP INDEX IX_AchievementPlayerStates_Account;
            CREATE TABLE AchievementPlayerStates (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                DefinitionId INTEGER NOT NULL REFERENCES AchievementDefinitions(Id) ON DELETE CASCADE,
                State TEXT NOT NULL DEFAULT 'Unknown' CHECK(State IN ('Unknown','Locked','Unlocked')),
                Progress INTEGER,
                ProgressTarget INTEGER,
                UnlockedAtUtc TEXT,
                ObservedAtUtc TEXT NOT NULL,
                UNIQUE(ProviderAccountId,DefinitionId));
            INSERT INTO AchievementPlayerStates(Id,ProviderAccountId,DefinitionId,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc)
                SELECT Id,ProviderAccountId,DefinitionId,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc
                FROM AchievementPlayerStates_v27 WHERE Mode='Default';
            DROP TABLE AchievementPlayerStates_v27;
            CREATE INDEX IX_AchievementPlayerStates_Account ON AchievementPlayerStates(ProviderAccountId,State,UnlockedAtUtc);
            ALTER TABLE AchievementSyncStates RENAME TO AchievementSyncStates_v27;
            CREATE TABLE AchievementSyncStates (
                ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                CatalogReadState TEXT NOT NULL DEFAULT 'NeverSynced',
                ProgressReadState TEXT NOT NULL DEFAULT 'NeverSynced',
                LastCatalogSuccessUtc TEXT,
                LastProgressSuccessUtc TEXT,
                LastAttemptUtc TEXT,
                LastErrorCategory TEXT,
                PRIMARY KEY(ProviderAccountId,CatalogId));
            INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,CatalogReadState,ProgressReadState,
                LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory)
                SELECT ProviderAccountId,CatalogId,CatalogReadState,ProgressReadState,
                    LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory
                FROM AchievementSyncStates_v27 WHERE Mode='Default';
            DROP TABLE AchievementSyncStates_v27;
            ALTER TABLE ProviderAccounts DROP COLUMN ConnectionRevision;
            PRAGMA user_version=26;
            """);
        await library.Store.InitializeAsync();
        Check(await library.ScalarAsync("PRAGMA user_version;") == LauncherLess.Desktop.Infrastructure.DatabaseMigrations.CurrentVersion
            && await library.ScalarAsync("SELECT COUNT(*) FROM AchievementPlayerStates WHERE Mode='Default' AND State='Unlocked';") == 1
            && await library.ScalarAsync("SELECT ConnectionRevision FROM ProviderAccounts WHERE Provider='Steam';") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='AchievementTitles';") == 1,
            "Migración desde esquema 26 preserva el progreso, añade revisión de cuenta y crea el historial de títulos");
    }

    private static async Task CheckRetroAchievementsAsync()
    {
        const string apiKey = "synthetic-ra-api-key";
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var rateLimitedOnce = 0;
        using var handler = new FakeHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("API_GetUserProfile.php", StringComparison.Ordinal))
                return Json("""{"User":"fixture-player","ULID":"ra-account-fixture","ID":123} """);
            if (path.EndsWith("API_GetUserSummary.php", StringComparison.Ordinal))
                return Json("""{"RecentlyPlayed":[{"GameID":42,"Title":"RA First Game","ConsoleID":4},{"GameID":43,"Title":"RA Second Game","ConsoleID":4}]}""");
            if (path.EndsWith("API_GetGameInfoAndUserProgress.php", StringComparison.Ordinal))
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                var gameId = query["g"];
                if (gameId == "42" && Interlocked.Exchange(ref rateLimitedOnce, 1) == 0)
                {
                    var limited = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                    return limited;
                }
                return gameId switch
                {
                    "42" => Json("""{"ID":42,"Title":"RA First Game","ParentGameID":0,"NumAchievements":2,"Achievements":{"4201":{"ID":4201,"Title":"First","Description":"First description","Points":5,"BadgeName":"00123","DateEarned":"2026-10-01 12:00:00","DateEarnedHardcore":"2026-10-02 12:00:00"},"4202":{"ID":4202,"Title":"Second","Description":"Second description","Points":10,"BadgeName":"00456","DateEarned":"2026-10-03 12:00:00","DateEarnedHardcore":"2026-10-04 12:00:00"}}}"""),
                    "43" => Json("""{"ID":43,"Title":"RA Second Game","ParentGameID":0,"NumAchievements":2,"Achievements":{"4301":{"ID":4301,"Title":"First","Description":"First description","Points":5,"BadgeName":"00789","DateEarned":null,"DateEarnedHardcore":"2026-10-05 12:00:00"},"4302":{"ID":4302,"Title":"Second","Description":"Second description","Points":10,"BadgeName":"00987","DateEarned":null,"DateEarnedHardcore":null}}}"""),
                    _ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                };
            }
            throw new Exception($"Unexpected RetroAchievements endpoint: {path}");
        });
        using var http = new System.Net.Http.HttpClient(handler);
        var credentials = new LauncherLess.Desktop.Services.Achievements.RetroAchievementsCredentialStore(library.Store);
        var ra = new LauncherLess.Desktop.Services.Achievements.RetroAchievementsAchievementProvider(
            new LauncherLess.Desktop.Services.Achievements.RetroAchievementsApiClient(http), credentials, library.Store);

        var account = await ra.ConnectAsync("fixture-player", apiKey);
        Check(account.ExternalAccountId == "ra-account-fixture"
            && await library.Store.GetPreferenceAsync("achievements.retroachievements.apiKey.protected") is { } protectedKey
            && protectedKey != apiKey
            && (await credentials.GetAsync())?.ApiKey == apiKey,
            "RetroAchievements valida la identidad y protege la clave local con DPAPI");
        var service = new LauncherLess.Desktop.Services.Achievements.AchievementSyncService(library.Store, [], targetProviders: [ra]);
        var softcore = await service.SyncAllTitlesAsync("RetroAchievements", AchievementMode.Softcore, forceRefresh: true);
        var hardcore = await service.SyncAllTitlesAsync("RetroAchievements", AchievementMode.Hardcore, forceRefresh: true);
        Check(softcore.Total == 2 && softcore.Updated == 2 && hardcore.Total == 2 && hardcore.Updated == 2
            && rateLimitedOnce == 1,
            "RetroAchievements sincroniza Softcore y Hardcore y reintenta después de un 429 según Retry-After");

        var recent = await library.Store.GetAchievementTitleHistoryAsync("RetroAchievements", AchievementMode.Softcore);
        Check(recent.Count == 2 && recent.All(item => !item.IsOwned && !item.IsInstalled)
            && recent.Any(item => item.ExternalTitleId == "42" && item.Unlocked == 2 && item.Percent == 100d)
            && recent.Any(item => item.ExternalTitleId == "43" && item.Unlocked == 0 && item.Total == 2),
            "El historial RA conserva el progreso por modalidad sin atribuir propiedad ni instalación");
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(42,'RA First Game','RetroAchievements','','2026-01-01'),(43,'RA Second Game','RetroAchievements','','2026-01-01');");
        await library.Store.BindAchievementTitleAsync("RetroAchievements", "42", "4", 42, null);
        await library.Store.BindAchievementTitleAsync("RetroAchievements", "43", "4", 43, null);
        var profile = await library.Store.GetProfileAsync();
        Check(profile.AchievementsHundredPercentGames == 1 && profile.PlatinumGames == 1,
            "RA concede un platino por juego vinculado al completar el conjunto principal en cualquier modalidad");
        var hardHistory = await library.Store.GetAchievementTitleHistoryAsync("RetroAchievements", AchievementMode.Hardcore);
        Check(hardHistory.Single(item => item.ExternalTitleId == "42").Percent == 100d
            && hardHistory.Single(item => item.ExternalTitleId == "43").Percent == 50d,
            "RetroAchievements mantiene fechas y porcentajes Hardcore separados de Softcore");
        var titleView = await library.Store.GetAchievementTitleViewAsync("RetroAchievements", "42", "4", AchievementMode.Softcore);
        Check(titleView.Achievements.Count == 2 && titleView.Achievements.All(item => item.IsUnlocked)
            && titleView.Achievements.All(item => item.MetadataLabel.Contains("puntos RetroAchievements", StringComparison.Ordinal)),
            "La consulta común abre el detalle de un título remoto y muestra su unidad de puntos");

        var context = await library.Store.GetAchievementSyncContextAsync(
            new AchievementTarget("RetroAchievements", "42", "42", "4", "RA First Game"), AchievementMode.Softcore);
        var definitions = new[]
        {
            new AchievementDefinition("4201", "main", "First", "First", "", "", null, null, false, true,
                ScoreValue: 5, ScoreUnit: "puntos RetroAchievements"),
            new AchievementDefinition("4202", "main", "Second", "Second", "", "", null, null, false, true,
                ScoreValue: 10, ScoreUnit: "puntos RetroAchievements")
        };
        var partialCatalog = new AchievementCatalogSnapshot("RetroAchievements", "42", "en", definitions, true,
            DateTimeOffset.UtcNow, SetRole: "Main", IsOfficialSet: true, EligibleForCompletion: true);
        var partialProgress = new AchievementProgressSnapshot("RetroAchievements", "42", account,
            [new("4202", "main", AchievementState.Locked, null, null, null)], [], false, "Partial",
            DateTimeOffset.UtcNow, Mode: AchievementMode.Softcore);
        await library.Store.SaveAchievementSnapshotAsync(new(partialCatalog, partialProgress, context.Target, context.ConnectionRevision));
        var afterPartial = await library.Store.GetAchievementTitleHistoryAsync("RetroAchievements", AchievementMode.Softcore);
        Check(afterPartial.Single(item => item.ExternalTitleId == "42").Unlocked == 1
            && afterPartial.Single(item => item.ExternalTitleId == "42").Percent < 0
            && afterPartial.Single(item => item.ExternalTitleId == "43").Unlocked == 0,
            "Una respuesta RA parcial actualiza los estados recibidos y no convierte los restantes en cero");
        var partialTitleView = await library.Store.GetAchievementTitleViewAsync("RetroAchievements", "42", "4", AchievementMode.Softcore);
        Check(partialTitleView.Achievements.Count(item => item.IsUnlocked) == 1 && !partialTitleView.ProgressComplete,
            "El detalle remoto refleja estados parciales y conserva los demás logros");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM AchievementDefinitions WHERE ScoreUnit='puntos RetroAchievements' AND ScoreValue IS NOT NULL AND ExperiencePoints IS NULL;") == 4,
            "Los puntos de RetroAchievements se conservan como unidad distinta de XP");

        await ra.DisconnectAsync(CancellationToken.None);
        Check(await credentials.GetAsync() is null
            && await library.ScalarAsync("SELECT COUNT(*) FROM ProviderAccounts WHERE Provider='RetroAchievements' AND IsActive=1;") == 0,
            "Desconectar RetroAchievements elimina el secreto y conserva el historial local");
    }

    private sealed class SnapshotAchievementProvider(AchievementSyncSnapshot snapshot) : LauncherLess.Desktop.Services.Achievements.IAchievementProvider
    {
        public string Provider => snapshot.Catalog.Provider;
        public int ReadCount { get; private set; }
        public bool CanHandle(LauncherLess.Desktop.Models.GameCopy copy) => copy.Store == Provider;
        public Task<AchievementSyncSnapshot> ReadAsync(LauncherLess.Desktop.Models.GameCopy copy, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); ReadCount++; return Task.FromResult(snapshot);
        }
    }
}
