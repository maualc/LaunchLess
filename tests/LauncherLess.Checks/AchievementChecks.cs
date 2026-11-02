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
        Check(legacy.IsLegacy && legacy.Achievements.Single().Name == "Logro oculto", "Legado sin cuenta conserva datos y oculta secretos");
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
        await awardsLibrary.Store.SaveAchievementSnapshotAsync(awarded);
        await awardsLibrary.Store.SaveAchievementSnapshotAsync(awarded);
        var awardProfile = await awardsLibrary.Store.GetProfileAsync();
        Check(awardProfile.PlatinumGames == 1 && awardProfile.EpicAchievementXp == 250
            && await awardsLibrary.ScalarAsync("SELECT COUNT(*) FROM AchievementPlayerAwards;") == 1,
            "Premio y XP no se duplican por sincronización ni artefactos Epic");
        var epicCopyView = await awardsLibrary.Store.GetAchievementViewAsync(1);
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
