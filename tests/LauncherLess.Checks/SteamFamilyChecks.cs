using LauncherLess.Desktop.Services;
using System.Net.Http;
using System.Web;

internal static partial class Program
{
    private static async Task RunSteamFamilyChecksAsync()
    {
        const string account = "76561198000000000";
        var shared = """{"response":{"apps":[{"appid":620,"name":"Duplicate","rt_playtime":9999},{"appid":400,"name":"Shared game","rt_playtime":120,"rt_last_played":1700000000},{"appid":400,"name":"Shared game"},{"appid":500,"name":"Private game","exclude_reason":4}]}}""";
        var familyResponse = shared;
        var familyOnly = false;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Check(query["access_token"] == "synthetic-family-token" && query["key"] is null, "Familias usa la sesión oficial sin clave API");
            if (request.RequestUri.AbsolutePath.Contains("GetOwnedGames"))
                return Json(familyOnly ? """{"response":{"game_count":0}}"""
                    : """{"response":{"game_count":1,"games":[{"appid":620,"name":"Portal 2","playtime_forever":10}]}}""");
            if (request.RequestUri.AbsolutePath.Contains("GetFamilyGroupForUser"))
                return Json("""{"response":{"family_groupid":"123"}}""");
            Check(query["family_groupid"] == "123" && query["steamid"] == account
                && query["include_excluded"] == "false" && query["include_non_games"] == "false", "Consulta juegos familiares disponibles para la cuenta conectada");
            return Json(familyResponse);
        }));
        using var api = new SteamWebApiClient(http);
        var games = await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
        Check(games.Count == 2 && games.Single(game => game.AppId == 620).PlaytimeSeconds == 600,
            "Combina juegos propios y familiares sin duplicar ni sobrescribir las horas propias");
        Check(games.Single(game => game.AppId == 400) is { PlaytimeSeconds: 120, LastPlayedAtUtc: not null },
            "Importa horas y última partida de la biblioteca familiar");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.UpsertSteamGamesAsync(games, account);
        await library.Store.UpsertSteamGamesAsync(games, account);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam'") == 2,
            "Sincronizar familias repetidamente conserva una copia por juego");
        familyOnly = true;
        games = await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
        Check(games.Count == 2, "Importa la biblioteca familiar aunque la cuenta no tenga compras propias");
        familyResponse = """{"response":{}}""";
        try
        {
            await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
            throw new Exception("Se aceptó una biblioteca familiar incompleta");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message.Contains("familiar incompleta"), "Una respuesta familiar incompleta aborta antes de guardar la biblioteca");
        }
    }
}
