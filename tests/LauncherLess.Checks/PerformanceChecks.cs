using System.Diagnostics;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static async Task RunPerformanceChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<1000)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) SELECT x,'Game '||x,'Windows','','2026-01-01' FROM n;
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) SELECT Id,Id,'Equipo',CAST(Id AS TEXT),'' FROM Games;
            INSERT INTO Preferences(Key,Value) SELECT 'controller.override.Equipo.'||Id,'Full' FROM Games;
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<20000)
            INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State)
            SELECT (x%1000)+1,(x%1000)+1,'2026-01-01T12:00:00+00:00','2026-01-01T13:00:00+00:00',3600,'Finished' FROM n;
            """);
        var controller = new ControllerLibraryService(library.Store);
        async Task Measure(string name, Func<Task> operation)
        {
            await operation();
            var totals = new List<double>(); var submissions = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var watch = Stopwatch.StartNew(); var task = operation(); submissions.Add(watch.Elapsed.TotalMilliseconds);
                await task; totals.Add(watch.Elapsed.TotalMilliseconds);
            }
            totals.Sort(); submissions.Sort();
            Console.WriteLine($"{name}: median total={totals[2]:F2} ms; caller occupied before await={submissions[2]:F2} ms");
        }
        await Measure("Controller library (1000 games / 20000 sessions)", async () =>
        {
            var games = await controller.LoadAsync(true, new("current", "Library"));
            Check(games.Count == 1000 && games.Sum(game => game.PlaytimeSeconds) == 72000000, "Performance fixture preserves games and playtime");
        });
        await Measure("Profile", async () => { await library.Store.GetProfileAsync(); });
    }
}
