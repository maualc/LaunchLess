using System.IO;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Services.Achievements;

internal static partial class Program
{
    private static async Task RunSteamRarityChecksAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Fixture','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','');
            """);
        var now = DateTimeOffset.UtcNow;
        var account = new AchievementAccount("Steam", "fixture", "Fixture");
        await library.Store.EnsureAchievementAccountAsync(account);
        var snapshot = new AchievementSyncSnapshot(
            new("Steam", "100", "en-US", [
                new("earned", null, "Earned", "Earned", "", "", null, null, false, true),
                new("locked", null, "Locked", "Locked", "", "", null, null, false, true),
                new("known", null, "Known", "Known", "", "", null, null, false, true, RarityPercent: 50)
            ], true, now),
            new("Steam", "100", account, [
                new("earned", null, AchievementState.Unlocked, null, null, now),
                new("locked", null, AchievementState.Locked, null, null, null),
                new("known", null, AchievementState.Locked, null, null, null)
            ], [], true, "Current", now));
        await library.Store.SaveAchievementSnapshotAsync(snapshot);
        var before = await library.Store.GetAchievementViewAsync(1);
        var freshness = await library.ScalarAsync("SELECT COUNT(*) FROM AchievementSyncStates WHERE ProgressReadState='Current';");
        Check((await library.Store.GetSteamCatalogsMissingRarityAsync()).Count == 1, "Older Steam catalogs with fresh progress still request missing rarity");
        var offPageRequests = 0;
        using (var offPage = new System.Net.Http.HttpClient(new FakeHandler((_, _) => { offPageRequests++; return Json("{}"); })))
        {
            await SteamAchievementRarity.BackfillAsync(library.Store, client: offPage, appIds: new HashSet<uint> { 200 });
            Check(offPageRequests == 0, "Preparing a visible page never requests rarity for an off-page game");
        }
        using (var unavailable = new System.Net.Http.HttpClient(new FakeHandler((_, _) => new(System.Net.HttpStatusCode.ServiceUnavailable))))
        {
            var failed = await SteamAchievementRarity.BackfillAsync(library.Store, client: unavailable);
            Check(failed == (0, 1) && (await library.Store.GetAchievementViewAsync(1)).Achievements.Single(item => item.ExternalId == "earned").RarityPercent is null,
                "Unavailable global metadata keeps missing rarity unknown and retryable");
        }
        using var http = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("""
            {"achievementpercentages":{"achievements":[
                {"name":"earned","percent":"4.9"},
                {"name":"locked","percent":25},
                {"name":"known","percent":99},
                {"name":"not-in-catalog","percent":1}
            ]}}
            """)));
        var result = await SteamAchievementRarity.BackfillAsync(library.Store, client: http);
        var after = await library.Store.GetAchievementViewAsync(1);
        Check(result == (2, 0), "Public metadata fills the two missing definitions without reimporting achievements");
        Check(after.Achievements.Single(item => item.ExternalId == "known").RarityPercent == 50, "Backfill preserves existing rarity metadata");
        Check(after.Achievements.Single(item => item.ExternalId == "earned").RarityPercent == 4.9,
            "Percentages join through Steam's stable achievement API name");
        Check(before.Achievements.Select(item => (item.ExternalId, item.State, item.UnlockedAtUtc))
                .SequenceEqual(after.Achievements.Select(item => (item.ExternalId, item.State, item.UnlockedAtUtc)))
            && after.AccountId == before.AccountId && after.LastSyncedAtUtc == before.LastSyncedAtUtc,
            "Rarity repair leaves account, unlocks, dates and synchronization timestamp unchanged");
        Check(freshness == await library.ScalarAsync("SELECT COUNT(*) FROM AchievementSyncStates WHERE ProgressReadState='Current';"),
            "Rarity repair does not invalidate authoritative progress freshness");
        Check(await SteamAchievementRarity.BackfillAsync(library.Store, client: http) == (0, 0), "Completed rarity catalogs need no further requests");
    }

    private static async Task<int> FillLocalSteamRarityAsync()
    {
        var database = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db");
        if (!File.Exists(database)) throw new FileNotFoundException("LauncherLess library not found.");
        var result = await SteamAchievementRarity.BackfillAsync(new LibraryStore(database));
        Console.WriteLine($"Steam rarity: {result.Updated} definitions updated; {result.Pending} catalogs still missing metadata.");
        return 0;
    }
}
