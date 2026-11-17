internal static partial class Program
{
    private static async Task RunEpicRecentChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
                (1,'Steam game','Windows','','2026-01-01'),(2,'Epic game','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds,LastPlayedAtUtc) VALUES
                (1,1,'Steam','steam','',300,'2026-01-01T00:00:00Z'),(2,2,'Epic','epic','',600,NULL);
            """);
        Check(!(await library.Store.GetProfileAsync()).RecentlyPlayed.Any(game => game.Id == 2), "Las horas de Epic no inventan una fecha de partida");
        await library.Store.RecordEpicLaunchAsync(2, 2);
        var games = await library.Store.GetGamesAsync("", "all", "Todas las colecciones");
        Check(games.Single(game => game.Id == 2).LastPlayedAtUtc.HasValue, "La biblioteca recibe la fecha de inicio de Epic");
        Check(games.Where(game => game.LastPlayedAtUtc.HasValue).OrderByDescending(game => game.LastPlayedAtUtc).Select(game => game.Id).SequenceEqual(new long[] { 2, 1 }),
            "Recientes de biblioteca mezcla Epic y Steam por fecha de partida");
        var profile = await library.Store.GetProfileAsync();
        Check(profile.RecentlyPlayed.Count == 0 && profile.PlaytimeSeconds == 900 && profile.SessionsTotal == 0,
            "Registrar el lanzamiento no duplica horas ni inventa sesiones locales");
        var steamLastPlayed = games.Single(game => game.Id == 1).LastPlayedAtUtc;
        await library.Store.RecordEpicLaunchAsync(1, 2);
        await library.Store.RecordEpicLaunchAsync(1, 1);
        Check((await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single(game => game.Id == 1).LastPlayedAtUtc == steamLastPlayed,
            "El registro de Epic no modifica otra copia ni otro juego");
    }
}
