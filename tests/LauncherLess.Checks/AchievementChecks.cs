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
        Check(profile.RecentAchievements.Count == 1, "Desbloqueos recientes usan fecha remota");
        await library.Store.SaveAchievementSnapshotAsync(snapshot with { Progress = progress with { IsComplete = false, States = [], Status = "Partial" } });
        Check((await library.Store.GetAchievementViewAsync(1)).Achievements.Count(item => item.IsUnlocked) == 1, "Respuesta parcial conserva desbloqueos");
        var second = account with { ExternalAccountId = "76561198000000002", DisplayName = "Second profile" };
        await library.Store.EnsureAchievementAccountAsync(second);
        Check((await library.Store.GetProfileAsync()).AchievementsUnlocked == 0, "Cambio de cuenta no suma historial ajeno");
        try { await library.Store.SaveAchievementSnapshotAsync(snapshot); throw new Exception("Se aceptó cuenta anterior"); }
        catch (InvalidOperationException) { Check(true, "Resultado tardío de cuenta anterior rechazado"); }
        await library.Store.EnsureAchievementAccountAsync(account);
        var completed = progress with { States = progress.States.Select(item => item with { State = AchievementState.Unlocked, UnlockedAtUtc = now }).ToArray() };
        await library.Store.SaveAchievementSnapshotAsync(snapshot with { Progress = completed });
        Check((await library.Store.GetProfileAsync()).AchievementsHundredPercentGames == 1 && (await library.Store.GetProfileAsync()).PlatinumGames == 0, "100 por ciento Steam no concede premio platino");
        await library.Store.DisconnectAchievementProviderAsync("Steam");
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
    }
}
