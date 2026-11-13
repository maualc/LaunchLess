using LauncherLess.Desktop.Services;
using System.Net.Http;
using System.Web;

internal static partial class Program
{
    private static async Task RunSteamFamilyChecksAsync()
    {
        const string account = "76561198000000000";
        var shared = """{"response":{"apps":[{"appid":620,"name":"Duplicate","rt_playtime":9999},{"appid":400,"name":"Shared game","rt_playtime":120,"rt_last_played":1700000000,"owner_steamids":["76561198000000002"]},{"appid":400,"name":"Shared game"},{"appid":500,"name":"Private game","exclude_reason":4}]}}""";
        var familyResponse = shared;
        var membershipResponse = """{"response":{"family_groupid":"123"}}""";
        var parentalResponse = """{"response":{"settings":{"is_enabled":false}}}""";
        string? familyResult = null;
        var familyOnly = false;
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Check(query["access_token"] == "synthetic-family-token" && query["key"] is null, "Familias usa la sesión oficial sin clave API");
            if (request.RequestUri.AbsolutePath.Contains("GetOwnedGames"))
                return Json(familyOnly ? """{"response":{"game_count":0}}"""
                    : """{"response":{"game_count":1,"games":[{"appid":620,"name":"Portal 2","playtime_forever":10}]}}""");
            if (request.RequestUri.AbsolutePath.Contains("GetFamilyGroupForUser"))
                return Json(membershipResponse);
            if (request.RequestUri.AbsolutePath.Contains("GetParentalSettings")) return Json(parentalResponse);
            Check(query["family_groupid"] == "123" && query["steamid"] == account
                && query["include_excluded"] == "false" && query["include_non_games"] == "false", "Consulta juegos familiares disponibles para la cuenta conectada");
            var response = Json(familyResponse);
            if (familyResult is not null) response.Headers.Add("X-eresult", familyResult);
            return response;
        }));
        using var api = new SteamWebApiClient(http);
        var games = await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
        Check(games.Count == 2 && games.Single(game => game.AppId == 620).PlaytimeSeconds == 600,
            "Combina juegos propios y familiares sin duplicar ni sobrescribir las horas propias");
        Check(games.Single(game => game.AppId == 400) is { PlaytimeSeconds: 7200, LastPlayedAtUtc: not null, IsFamilyShared: true },
            "Convierte minutos familiares a segundos y conserva su procedencia");
        Check(games.Single(game => game.AppId == 400).OwnerSteamIds!.SequenceEqual(["76561198000000002"])
            && !games.Single(game => game.AppId == 620).IsFamilyShared, "Conserva propietarios familiares y prioriza la propiedad propia");
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.UpsertSteamGamesAsync(games, account);
        await library.Store.UpsertSteamGamesAsync(games, account);
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam'") == 2,
            "Sincronizar familias repetidamente conserva una copia por juego");
        var copies = (await library.Store.GetGamesAsync("", "includingHidden", LauncherLess.Desktop.Infrastructure.LibraryStore.AllCollectionsId))
            .SelectMany(game => game.Copies).ToArray();
        Check(copies.Single(copy => copy.ExternalId == "400").OwnershipStatus == "SharedAccount"
            && copies.Single(copy => copy.ExternalId == "620").OwnershipStatus == "CurrentAccount", "La biblioteca distingue juegos familiares y propios");
        familyOnly = true;
        games = await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
        Check(games.Count == 2, "Importa la biblioteca familiar aunque la cuenta no tenga compras propias");
        familyOnly = false;
        familyResponse = """{"response":{}}""";
        games = await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
        Check(games.Count == 1 && games[0].AppId == 620, "Una familia vacía sin apps conserva los juegos propios");
        familyResponse = """{"response":{"apps":[]}}""";
        Check((await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account)).Count == 1,
            "Una lista familiar vacía explícita conserva los juegos propios");
        membershipResponse = """{"response":{"is_not_member_of_any_group":true}}""";
        Check((await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account)).Count == 1,
            "Una cuenta sin familia sigue importando su biblioteca");
        membershipResponse = """{"response":{"family_groupid":"123"}}""";
        familyResponse = shared;
        parentalResponse = """{"response":{"settings":{"is_enabled":true,"applist_base_id":1,"applist_custom":[{"appid":620,"is_allowed":true}]}}}""";
        games = await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
        Check(games.Count == 1 && games[0].AppId == 620, "Los controles parentales filtran también los juegos familiares");
        parentalResponse = """{"response":{"settings":{"is_enabled":true,"applist_base_id":0,"applist_base":[{"appid":620,"is_allowed":false}],"applist_custom":[{"appid":620,"is_allowed":true}]}}}""";
        Check((await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account)).Count == 2,
            "Las excepciones parentales personalizadas prevalecen sobre la lista base");
        parentalResponse = """{"response":{"settings":{"is_enabled":false}}}""";
        familyResponse = """{"response":{"apps":{}}}""";
        try
        {
            await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account);
            throw new Exception("Se aceptó una biblioteca familiar incompleta");
        }
        catch (InvalidOperationException error)
        {
            Check(error.Message.Contains("familiar incompleta"), "Una respuesta familiar incompleta aborta antes de guardar la biblioteca");
        }
        familyResponse = """{"response":{}}""";
        familyResult = "15";
        try { await api.GetOwnedGamesWithAccessTokenAsync("synthetic-family-token", account); throw new Exception("Se aceptó un error de servicio como familia vacía"); }
        catch (ProviderConnectionRequiredException) { Check(true, "Un HTTP 200 con EResult fallido no vacía la biblioteca familiar"); }
        familyResult = null;
        await library.Store.UpsertSteamGamesAsync([games.Single(game => game.AppId == 620)], account);
        copies = (await library.Store.GetGamesAsync("", "includingHidden", LauncherLess.Desktop.Infrastructure.LibraryStore.AllCollectionsId)).SelectMany(game => game.Copies).ToArray();
        Check(copies.Single(copy => copy.ExternalId == "400").OwnershipStatus == "Missing"
            && copies.Single(copy => copy.ExternalId == "400").PlaytimeSeconds == 7200,
            "Retirar acceso familiar conserva el juego y sus horas sin anunciar disponibilidad");
        Check(!(await library.Store.GetAchievementSyncCandidatesAsync()).Any(copy => copy.ExternalId == "400"),
            "La sincronización de logros omite juegos que ya no están disponibles para la cuenta");
        var communityRequests = 0;
        using var communityHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            communityRequests++;
            Check(request.RequestUri!.AbsolutePath.Contains(account, StringComparison.Ordinal), "Steam Community recibe el SteamID64 completo");
            return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { RequestMessage = request };
        }));
        var community = new LauncherLess.Desktop.Services.Achievements.SteamCommunityAchievementClient(communityHttp);
        var communitySession = new LauncherLess.Desktop.Services.Authentication.SteamWebSessionCandidate(account, "Synthetic", "synthetic-token", "synthetic-profile",
            [new() { Name = "steamLoginSecure", Value = "synthetic-cookie", Domain = ".steamcommunity.com" }]);
        try { await community.GetAchievementSnapshotAsync(communitySession, 400); throw new Exception("Se aceptó una sesión rechazada"); }
        catch (ProviderConnectionRequiredException)
        {
            Check(communityRequests == 1, "Un SteamID64 válido supera la validación y una sesión rechazada solicita reconexión");
        }
        using var legacy = new TemporaryLibrary(); await legacy.Store.InitializeAsync();
        await legacy.Store.UpsertSteamGamesAsync([new(620, "Legacy own game", 600, null)], account);
        await legacy.SqlAsync("ALTER TABLE GameCopyOwnership DROP COLUMN IsFamilyShared; ALTER TABLE GameCopyOwnership DROP COLUMN OwnerSteamIds; PRAGMA user_version=28;");
        await legacy.Store.InitializeAsync();
        Check(await legacy.ScalarAsync("SELECT PlaytimeSeconds FROM GameCopyOwnership") == 600
            && await legacy.ScalarAsync("SELECT IsFamilyShared FROM GameCopyOwnership") == 0,
            "Migrar una biblioteca anterior conserva horas y no inventa propiedad familiar");
        var retryRequests = 0;
        using var retryHttp = new HttpClient(new FakeHandler((_, _) =>
        {
            if (++retryRequests == 3) return Json("""{"response":{"game_count":0}}""");
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        }));
        using var retryApi = new SteamWebApiClient(retryHttp);
        Check((await retryApi.GetOwnedGamesAsync("synthetic-key", account)).Count == 0 && retryRequests == 3,
            "Steam respeta Retry-After y recupera fallos temporales con un máximo de tres consultas");
        var longThrottleRequests = 0;
        using var throttleHttp = new HttpClient(new FakeHandler((_, _) =>
        {
            longThrottleRequests++;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return response;
        }));
        using var throttleApi = new SteamWebApiClient(throttleHttp);
        try { await throttleApi.GetOwnedGamesAsync("synthetic-key", account); throw new Exception("Se ignoró el límite de peticiones"); }
        catch (HttpRequestException error)
        {
            Check(longThrottleRequests == 1 && SyncFailureClassifier.Classify(error) == SyncFailureCategory.RateLimited,
                "Un bloqueo largo vuelve a la cola sin inmovilizar la ventana de conexión");
        }
    }
}
