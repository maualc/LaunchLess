using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services.Friends;

internal static partial class Program
{
    // The unified friends list: what the library keeps (lists, nicknames, joins), how each platform's answers are read and how the
    // list shows states and games. Synthetic data only; no network.
    private static int RunFriendsChecks()
    {
        try
        {
            LocalizationService.SetLanguage("es-ES");
            CheckFriendsAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} friends checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private const string FriendA = "76561198000000001", FriendB = "76561198000000002", FriendC = "76561198000000003";
    private const string EpicFriend = "0123456789abcdef0123456789abcdef";

    private static string Ids(string json) =>
        json.Replace("{A}", FriendA).Replace("{B}", FriendB).Replace("{C}", FriendC).Replace("{E}", EpicFriend);

    private static async Task CheckFriendsAsync()
    {
        await CheckFriendStoreAsync();
        CheckSteamFriendParsing();
        CheckEpicFriendParsing();
        await CheckEpicFriendPresenceRequestsAsync();
        CheckExperimentalFriendParsing();
        CheckFriendAvatarFiles();
        await CheckFriendsServiceAsync();
    }

    private static async Task CheckFriendStoreAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('FriendPeople','FriendAccounts');") == 2,
            "La migración crea las tablas de amigos");
        var store = library.Store;
        await store.ApplyFriendListAsync("Steam", "owner", [
            new FriendIdentity("Steam", FriendA, "Ana", "https://avatars.example/a.jpg"),
            new FriendIdentity("Steam", FriendB, "Bruno"),
            new FriendIdentity("Steam", FriendC, "Carla")]);
        var people = await store.GetFriendPeopleAsync();
        Check(people.Count == 3 && people.All(person => person.Accounts.Count == 1), "Cada amigo nuevo es una persona de la lista");

        var ana = people.Single(person => person.Accounts[0].ExternalId == FriendA);
        await store.SetFriendNicknameAsync(ana.Id, "  Anita  ");
        await store.SetFriendFavoriteAsync(ana.Id, true);
        await store.ApplyFriendListAsync("Steam", "owner", [
            new FriendIdentity("Steam", FriendA, "Ana Renamed", "https://avatars.example/a.jpg"),
            new FriendIdentity("Steam", FriendB, "Bruno")]);
        people = await store.GetFriendPeopleAsync();
        Check(people.Count == 2 && people.All(person => person.Accounts[0].ExternalId != FriendC), "Quien deja la lista sale de ella");
        ana = people.Single(person => person.Accounts[0].ExternalId == FriendA);
        Check(ana.Nickname == "Anita" && ana.IsFavorite && ana.Accounts[0].DisplayName == "Ana Renamed",
            "El apodo y el favorito se conservan al leer otra vez la lista y el nombre se actualiza");

        await store.SetFriendAvatarPathAsync(ana.Accounts[0].Id, "https://avatars.example/a.jpg", @"C:\avatar.img");
        await store.ApplyFriendListAsync("Steam", "owner", [
            new FriendIdentity("Steam", FriendA, "Ana Renamed", "https://avatars.example/a2.jpg"),
            new FriendIdentity("Steam", FriendB, "Bruno")]);
        ana = (await store.GetFriendPeopleAsync()).Single(person => person.Accounts[0].ExternalId == FriendA);
        Check(ana.Accounts[0].AvatarPath is null && ana.Accounts[0].AvatarUrl == "https://avatars.example/a2.jpg",
            "Una foto nueva sustituye la guardada");

        await store.ApplyFriendListAsync("Epic", "epic-owner", [new FriendIdentity("Epic", EpicFriend, "AnaEpic")]);
        var epic = (await store.GetFriendPeopleAsync()).Single(person => person.Accounts[0].Provider == "Epic");
        await store.MergeFriendPeopleAsync(ana.Id, epic.Id);
        people = await store.GetFriendPeopleAsync();
        var merged = people.Single(person => person.Id == ana.Id);
        Check(people.Count == 2 && merged.Accounts.Count == 2 && merged.Nickname == "Anita",
            "Unir dos amigos deja una persona con las dos cuentas y su apodo");

        await store.ApplyFriendListAsync("Epic", "epic-owner", [new FriendIdentity("Epic", EpicFriend, "AnaEpic2")]);
        merged = (await store.GetFriendPeopleAsync()).Single(person => person.Id == ana.Id);
        Check(merged.Accounts.Count == 2, "Leer otra plataforma no separa las cuentas unidas");

        await store.SeparateFriendAccountAsync(merged.Accounts.Single(account => account.Provider == "Epic").Id);
        people = await store.GetFriendPeopleAsync();
        Check(people.Count == 3 && people.Single(person => person.Id == ana.Id).Accounts.Count == 1
            && people.Single(person => person.Id == ana.Id).Nickname == "Anita", "Separar una cuenta la deja como persona propia");

        await store.ApplyFriendListAsync("Steam", "another-owner", [new FriendIdentity("Steam", FriendC, "Carla")]);
        people = await store.GetFriendPeopleAsync();
        Check(people.Count(person => person.Accounts.Any(account => account.Provider == "Steam")) == 1
            && people.Any(person => person.Accounts.Any(account => account.ExternalId == FriendC && account.OwnerAccountId == "another-owner")),
            "Otra cuenta de Steam sustituye a los amigos de la anterior");

        await store.SetFriendLastOnlineAsync("Steam", new Dictionary<string, DateTimeOffset> { [FriendC] = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero) });
        await store.SetFriendLastOnlineAsync("Steam", new Dictionary<string, DateTimeOffset> { [FriendC] = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero) });
        var carla = (await store.GetFriendPeopleAsync()).Single(person => person.Accounts[0].ExternalId == FriendC);
        Check(carla.Accounts[0].LastOnlineUtc == new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero), "La última conexión solo avanza");

        await store.RemoveFriendsAsync("Epic");
        Check((await store.GetFriendPeopleAsync()).All(person => person.Accounts.All(account => account.Provider != "Epic")), "Olvidar una plataforma quita sus amigos");
        await store.RemoveFriendsAsync(null);
        Check((await store.GetFriendPeopleAsync()).Count == 0 && await library.ScalarAsync("SELECT COUNT(*) FROM FriendPeople;") == 0,
            "Olvidar todo deja la lista vacía");
    }

    private static void CheckSteamFriendParsing()
    {
        using (var list = JsonDocument.Parse(Ids("""{"friendslist":{"friends":[{"steamid":"{A}","relationship":"friend","friend_since":1700000000},{"steamid":"bad","relationship":"friend"}]}}""")))
        {
            var friends = SteamWebApiClient.ParseFriendList(list);
            Check(friends.Count == 1 && friends[0].SteamId == FriendA && friends[0].FriendSinceUtc == DateTimeOffset.FromUnixTimeSeconds(1700000000),
                "La lista de Steam se lee y descarta identificadores no válidos");
        }
        using (var empty = JsonDocument.Parse("{}")) Check(SteamWebApiClient.ParseFriendList(empty).Count == 0, "Una cuenta sin amigos devuelve una lista vacía");
        using (var service = JsonDocument.Parse(Ids("""{"response":{"friendslist":{"friends":[{"ulfriendid":"{A}","efriendrelationship":3},{"ulfriendid":"{B}","efriendrelationship":2}]}}}""")))
        {
            var friends = SteamWebApiClient.ParseFriendsListService(service);
            Check(friends.Count == 1 && friends[0].SteamId == FriendA, "El servicio de amigos deja fuera solicitudes y bloqueados");
        }
        using var summaries = JsonDocument.Parse(Ids("""
            {"response":{"players":[
              {"steamid":"{A}","personaname":"Ana","avatarfull":"https://avatars.example/a_full.jpg","personastate":1,"communityvisibilitystate":3,"gameid":"730","gameextrainfo":"Counter-Strike 2"},
              {"steamid":"{B}","personaname":"Bruno","personastate":3,"communityvisibilitystate":3},
              {"steamid":"{C}","personaname":"Carla","personastate":0,"communityvisibilitystate":1}
            ]}}
            """));
        var parsed = SteamWebApiClient.ParsePlayerSummaries(summaries);
        var states = parsed.Select(SteamFriendSource.ToPresence).ToDictionary(presence => presence.ExternalId);
        Check(states[FriendA].Availability == FriendAvailability.Playing && states[FriendA].GameTitle == "Counter-Strike 2" && states[FriendA].GameId == "730",
            "Un amigo de Steam en un juego aparece jugando a ese juego");
        Check(states[FriendB].Availability == FriendAvailability.Away, "Ausente en Steam se muestra ausente");
        Check(states[FriendC].Availability == FriendAvailability.Unknown, "Un perfil privado no se da por desconectado");
        using (var links = JsonDocument.Parse(Ids("""
            {"response":{"accounts":[
              {"public_data":{"steamid":"{A}","visibility_state":3,"profile_state":1,"sha_digest_avatar":"AAECAwQFBgcICQoLDA0ODxAREhM=","persona_name":"Ana","profile_url":"ana_m"},
               "private_data":{"persona_state":1,"game_id":"730","game_extra_info":"Counter-Strike 2","last_seen_online":1763600000}},
              {"public_data":{"steamid":"{B}","visibility_state":3,"sha_digest_avatar":"AAAAAAAAAAAAAAAAAAAAAAAAAAA=","persona_name":"Bruno","profile_url":""},
               "private_data":{"persona_state":0,"last_logoff_time":1763500000}}
            ]}}
            """)))
        {
            var details = SteamWebApiClient.ParsePlayerLinkDetails(links);
            var anaState = SteamFriendSource.ToPresence(details[0]);
            Check(details[0].AvatarUrl == "https://avatars.steamstatic.com/000102030405060708090a0b0c0d0e0f10111213_full.jpg"
                && details[0].ProfileUrl == "https://steamcommunity.com/id/ana_m/" && anaState is { Availability: FriendAvailability.Playing, GameTitle: "Counter-Strike 2" },
                "Los perfiles de la sesión web de Steam dan foto, perfil y juego");
            Check(details[1].AvatarUrl!.Contains("fef49e7fa7e1997310d705b2a6158ff8dc1cdfeb") && details[1].ProfileUrl!.EndsWith("/profiles/" + FriendB + "/")
                && SteamFriendSource.ToPresence(details[1]) is { Availability: FriendAvailability.Offline, LastOnlineUtc: not null },
                "Sin foto propia se usa la de Steam por defecto y se sabe cuándo estuvo en línea");
        }
        using (var achievements = JsonDocument.Parse("""{"playerstats":{"steamID":"1","gameName":"Game","achievements":[{"apiname":"a","achieved":1},{"apiname":"b","achieved":0},{"apiname":"c","achieved":1}],"success":true}}"""))
            Check(SteamWebApiClient.ParseAchievementCount(achievements) == (2, 3), "Los logros de un amigo se cuentan para compararlos");
        using (var hidden = JsonDocument.Parse("""{"playerstats":{"error":"Profile is not public","success":false}}"""))
            Check(SteamWebApiClient.ParseAchievementCount(hidden) is null, "Un perfil que oculta sus logros no da números");
    }

    private static void CheckEpicFriendParsing()
    {
        using (var summary = JsonDocument.Parse(Ids("""{"friends":[{"accountId":"{E}","alias":"","created":"2025-01-02T03:04:05.000Z","favorite":false},{"accountId":"nope"}],"incoming":[],"blocklist":[]}""")))
        {
            var friends = EpicApiClient.ParseFriendSummary(summary.RootElement);
            Check(friends.Count == 1 && friends[0].AccountId == EpicFriend && friends[0].FriendSinceUtc?.Year == 2025, "La lista de Epic se lee de su resumen");
        }
        using (var accounts = JsonDocument.Parse(Ids("""[{"id":"{E}","displayName":"","externalAuths":{"psn":{"externalDisplayName":"AnaPS","avatar":"https://images.example/a.png"}}}]""")))
        {
            var account = EpicApiClient.ParseAccounts(accounts.RootElement).Single();
            Check(account.Name == "AnaPS" && account.Avatar == "https://images.example/a.png",
                "Una cuenta de Epic sin nombre propio toma el de su cuenta vinculada");
        }
        using (var presence = JsonDocument.Parse(Ids("""
            [{"circle":"friends","presences":[{"accountId":"{E}","status":"online","perNs":[{"ns":"Fortnite","productId":"fortnite","appId":"Fortnite","status":"online","activity":{"value":"Battle Royale"},"conns":[]}]}]}]
            """)))
        {
            var state = EpicApiClient.ParsePresence(presence.RootElement).Single();
            var friend = EpicFriendSource.ToPresence(state, null);
            Check(friend.Availability == FriendAvailability.Playing && friend.GameTitle == "Fortnite" && friend.Detail == "Battle Royale",
                "Un amigo de Epic en Fortnite aparece jugando con su actividad");
        }
        using (var away = JsonDocument.Parse(Ids("""[{"circle":"friends","presences":[{"accountId":"{E}","status":"away","perNs":[]}]}]""")))
            Check(EpicFriendSource.ToPresence(EpicApiClient.ParsePresence(away.RootElement).Single(), null).Availability == FriendAvailability.Away,
                "Ausente en Epic se muestra ausente");
        using (var playingAway = JsonDocument.Parse(Ids("""
            [{"circle":"friends","presences":[{"accountId":"{E}","status":"xa","perNs":[
              {"ns":"_","status":"online","activity":{"value":"In the launcher"}},
              {"ns":"11111111111111111111111111111111","productId":"prod-fn","appId":"fixture-app","status":"xa",
               "props":{"EOS_ProductName":"Fortnite"},"activity":{"value":"Battle Royale"}}
            ]}]}]
            """)))
        {
            var friend = EpicFriendSource.ToPresence(EpicApiClient.ParsePresence(playingAway.RootElement).Single(), null);
            Check(friend is { Availability: FriendAvailability.Playing, GameTitle: "Fortnite", GameId: "11111111111111111111111111111111", Detail: "Battle Royale" },
                "Epic conserva el juego de la sesión activa aunque el estado general sea ausente");
        }
        using (var playingLauncher = JsonDocument.Parse(Ids("""
            [{"circle":"friends","presences":[{"accountId":"{E}","status":"online","perNs":[
              {"ns":"Fortnite","status":"offline"},
              {"ns":"_","status":"online","props":{"bIsPlaying":"false"},"conns":[
                {"runningApp":{"displayName":"Epic Games Launcher","id":"launcher"}},
                {"props":{"running_app_name":"Hades II","running_app_id":"hades-fixture"}}
              ]}
            ]}]}]
            """)))
        {
            var friend = EpicFriendSource.ToPresence(EpicApiClient.ParsePresence(playingLauncher.RootElement).Single(), null);
            Check(friend is { Availability: FriendAvailability.Playing, GameTitle: "Hades II", GameId: "hades-fixture" },
                "Epic identifica la aplicación en ejecución en las propiedades del launcher e ignora una sesión desconectada");
        }
        using (var idleLauncher = JsonDocument.Parse(Ids("""
            [{"circle":"friends","presences":[{"accountId":"{E}","status":"online","perNs":[
              {"ns":"_","appId":"launcher","props":{"EOS_ProductName":"Epic Games Launcher","bIsPlaying":"false"}}
            ]}]}]
            """)))
            Check(EpicFriendSource.ToPresence(EpicApiClient.ParsePresence(idleLauncher.RootElement).Single(), null) is
                { Availability: FriendAvailability.Online, GameTitle: null }, "Epic abierto sin un juego se muestra en línea");
        using (var emptyFriends = JsonDocument.Parse("""[{"circle":"friends"}]"""))
            Check(EpicApiClient.ParsePresence(emptyFriends.RootElement).Count == 0,
                "Un círculo de amigos de Epic sin campo presences se lee como vacío");
        using (var perNsOnline = JsonDocument.Parse(Ids("""
            [{"circle":"friends","presences":[{"accountId":"{E}","status":"offline","perNs":[
              {"ns":"_","status":"online","props":{"bIsPlaying":"false"}}
            ]}]}]
            """)))
            Check(EpicFriendSource.ToPresence(EpicApiClient.ParsePresence(perNsOnline.RootElement).Single(), null).Availability == FriendAvailability.Online,
                "Un espacio activo en Epic prevalece sobre un estado superior desconectado");
        using var seen = JsonDocument.Parse(Ids("""{"{E}":[{"namespace":"_","last_online":"2026-11-01T10:00:00.000Z"},{"namespace":"Fortnite","last_online":"2026-11-02T10:00:00.000Z"}]}"""));
        Check(EpicApiClient.ParseLastOnline(seen.RootElement)[EpicFriend] == new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero),
            "La última conexión de Epic es la más reciente de sus espacios");
    }

    private static async Task CheckEpicFriendPresenceRequestsAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var vault = new EpicSessionStore(library.Store);
        using (var http = new HttpClient(new FakeHandler((request, _) => request.RequestUri?.AbsolutePath switch
        {
            var path when path?.EndsWith("/summary", StringComparison.Ordinal) == true =>
                Json(Ids("""{"friends":[{"accountId":"{E}"}]}""")),
            "/account/api/public/account" => Json(Ids("""[{"id":"{E}","displayName":"Fixture Epic"}]""")),
            var path when path?.EndsWith("/last-online", StringComparison.Ordinal) == true => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            var path when path?.EndsWith("/presence", StringComparison.Ordinal) == true => Json(Ids("""
                [{"circle":"friends","presences":[{"accountId":"0123456789ABCDEF0123456789ABCDEF","status":"online","perNs":[
                  {"ns":"fixture","productId":"fixture","props":{"EOS_ProductName":"Hades II"}}
                ]}]}]
                """)),
            _ => throw new InvalidOperationException("Unexpected Epic request.")
        })))
        {
            using var api = new EpicApiClient(http);
            using var sessions = new EpicSessionManager(api, vault);
            await sessions.SaveAsync(TestSession());
            var result = await new EpicFriendSource(api, sessions).ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Check(result.State == FriendListState.Complete && result.Friends.Single().DisplayName == "Fixture Epic"
                && result.Presence.Single() is { ExternalId: EpicFriend, Availability: FriendAvailability.Playing, GameTitle: "Hades II" },
                "Un rechazo del historial de conexiones no impide importar ni mostrar la presencia actual de Epic");
        }

        // When the launcher client receives 403 on presence, exchange for the desktop store client, cache it, and refresh on 401.
        var options = new EpicApiOptions();
        var exchangeCount = 0;
        var tokenCount = 0;
        var activePresenceToken = "";
        var revokeFirstPresenceToken = false;
        using var exchangeHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var auth = request.Headers.Authorization;
            if (path.EndsWith("/summary", StringComparison.Ordinal))
                return Json(Ids("""{"friends":[{"accountId":"{E}"}]}"""));
            if (path == "/account/api/public/account")
                return Json(Ids("""[{"id":"{E}","displayName":"Fixture Epic"}]"""));
            if (path.EndsWith("/last-online", StringComparison.Ordinal))
                return Json(Ids("""{"{E}":[{"namespace":"_","last_online":"2026-11-22T10:00:00.000Z"}]}"""));
            if (path == "/account/api/oauth/exchange")
            {
                Check(auth is { Scheme: "Bearer", Parameter: "access-test" }
                    && request.RequestUri!.Query.Contains("consumingClientId=" + options.PresenceClientId, StringComparison.Ordinal),
                    "El intercambio de presencia usa la sesión principal y solicita el cliente de presencia");
                exchangeCount++;
                return Json($$"""{"code":"exch-{{exchangeCount}}","expiresInSeconds":300}""");
            }
            if (path == "/account/api/oauth/token")
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Check(auth?.Scheme == "Basic" && auth.Parameter == options.PresenceClientAuthorization
                    && body.Contains("grant_type=exchange_code", StringComparison.Ordinal)
                    && body.Contains($"exchange_code=exch-{exchangeCount}", StringComparison.Ordinal),
                    "El canje de presencia autentica con el cliente de escritorio y el código obtenido");
                tokenCount++;
                activePresenceToken = $"presence-token-{tokenCount}";
                return Json($$"""{"account_id":"account-test","displayName":"Cuenta de prueba","access_token":"{{activePresenceToken}}","expires_in":7200}""");
            }
            if (path.EndsWith("/presence", StringComparison.Ordinal))
            {
                if (auth?.Parameter == "access-test") return new HttpResponseMessage(HttpStatusCode.Forbidden);
                if (revokeFirstPresenceToken && auth?.Parameter == "presence-token-1")
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                if (auth?.Parameter == activePresenceToken)
                    return Json(Ids("""
                        [{"circle":"friends","presences":[{"accountId":"{E}","status":"online","perNs":[
                          {"ns":"fixture","productId":"fixture","status":"online","props":{"EOS_ProductName":"Hades II"}}
                        ]}]}]
                        """));
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }
            throw new InvalidOperationException("Unexpected Epic request: " + path);
        }));
        using var exchangeApi = new EpicApiClient(exchangeHttp, options);
        using var exchangeSessions = new EpicSessionManager(exchangeApi, vault);
        await exchangeSessions.SaveAsync(TestSession());
        var source = new EpicFriendSource(exchangeApi, exchangeSessions);

        var first = await source.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
        Check(first.State == FriendListState.Complete && exchangeCount == 1 && tokenCount == 1
            && first.Presence.Single() is { ExternalId: EpicFriend, Availability: FriendAvailability.Playing, GameTitle: "Hades II" },
            "Ante un 403 en presencia, Epic intercambia la sesión y lee el estado de los amigos");

        var second = await source.ReadAsync(FriendReadMode.Presence,
            [new StoredFriendAccount(1, 1, FriendProviders.Epic, "account-test", EpicFriend, "Fixture Epic", null, null, null, null, null)],
            CancellationToken.None);
        Check(second.State == FriendListState.Complete && exchangeCount == 1 && tokenCount == 1
            && second.Presence.Single() is { ExternalId: EpicFriend, Availability: FriendAvailability.Playing, GameTitle: "Hades II" },
            "La sesión de presencia de Epic se reutiliza en memoria sin repetir el intercambio");

        revokeFirstPresenceToken = true;
        var third = await source.ReadAsync(FriendReadMode.Presence,
            [new StoredFriendAccount(1, 1, FriendProviders.Epic, "account-test", EpicFriend, "Fixture Epic", null, null, null, null, null)],
            CancellationToken.None);
        Check(third.State == FriendListState.Complete && exchangeCount == 2 && tokenCount == 2
            && third.Presence.Single() is { ExternalId: EpicFriend, Availability: FriendAvailability.Playing, GameTitle: "Hades II" },
            "Si caduca el token de presencia de Epic se renueva con un nuevo intercambio sin romper la sesión principal");

        // Switching to another account does not reuse the cached presence token of the previous account.
        var otherAccountPresenceAuth = "";
        using var switchHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/presence", StringComparison.Ordinal))
            {
                otherAccountPresenceAuth = request.Headers.Authorization?.Parameter ?? "";
                if (path.Contains("account-a", StringComparison.Ordinal) && otherAccountPresenceAuth == "access-a")
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                return Json("""[{"circle":"friends","presences":[]}]""");
            }
            if (path == "/account/api/oauth/exchange") return Json("""{"code":"exch-a","expiresInSeconds":300}""");
            if (path == "/account/api/oauth/token") return Json("""{"account_id":"account-a","displayName":"A","access_token":"presence-a","expires_in":7200}""");
            throw new InvalidOperationException("Unexpected Epic request: " + path);
        }));
        using var switchApi = new EpicApiClient(switchHttp, options);
        await switchApi.GetFriendPresenceAsync(new EpicSession { AccountId = "account-a", DisplayName = "A", AccessToken = "access-a", RefreshToken = "r", ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1) });
        await switchApi.GetFriendPresenceAsync(new EpicSession { AccountId = "account-b", DisplayName = "B", AccessToken = "access-b", RefreshToken = "r", ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1) });
        Check(otherAccountPresenceAuth == "access-b", "Cambiar de cuenta de Epic no reutiliza el token de presencia de la anterior");
    }

    private static void CheckExperimentalFriendParsing()
    {
        // GOG
        using (var access = JsonDocument.Parse("""{"isLoggedIn":true,"userId":"48600000000000001","username":"me","accessToken":"token-value","accessTokenExpires":3500}"""))
            Check(GogFriendSource.ParseWebAccess(access.RootElement) is { UserId: "48600000000000001", AccessToken: "token-value" } gog
                && gog.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(50), "La sesión web de GOG da la cuenta y su acceso");
        using (var loggedOut = JsonDocument.Parse("""{"isLoggedIn":false}"""))
            Check(GogFriendSource.ParseWebAccess(loggedOut.RootElement) is null, "Sin sesión en GOG no hay acceso");
        using (var gogFriends = JsonDocument.Parse("""{"items":[{"user_id":"48600000000000002","username":"clara.gog","is_employee":false,"images":{"medium":"https://images.gog.com/a_avm.jpg","medium_2x":"https://images.gog.com/a_avm2.jpg"}},{"user_id":"x"}]}"""))
        {
            var friends = GogFriendSource.ParseFriends(gogFriends.RootElement);
            Check(friends.Count == 1 && friends[0].DisplayName == "clara.gog" && friends[0].AvatarUrl == "https://images.gog.com/a_avm2.jpg"
                && friends[0].ProfileUrl == "https://www.gog.com/u/clara.gog", "La lista de GOG se lee con nombre, foto y perfil");
        }
        using (var statuses = JsonDocument.Parse("""{"items":[{"data":{},"client_id":"46755278331571209","user_id":"48600000000000002"}],"limit":250,"total_count":1}"""))
            Check(GogFriendSource.ParseOnline(statuses.RootElement).SequenceEqual(["48600000000000002"]), "GOG dice quién está en línea");

        // Xbox
        Check(XboxAuthorization.TryGetCode(new Uri("https://login.live.com/oauth20_desktop.srf?code=M.C123&lc=1034"), out var xboxCode) && xboxCode == "M.C123"
            && !XboxAuthorization.TryGetCode(new Uri("https://evil.example/oauth20_desktop.srf?code=x"), out _), "El código de Xbox solo se acepta de su página de retorno");
        using (var xsts = JsonDocument.Parse("""{"IssueInstant":"2026-11-20T10:00:00Z","NotAfter":"2026-11-21T02:00:00Z","Token":"xsts","DisplayClaims":{"xui":[{"gtg":"Me","xid":"2533274900000000","uhs":"123"}]}}"""))
        {
            var session = XboxFriendSource.ParseXsts(xsts.RootElement, "refresh");
            Check(session is { Xuid: "2533274900000000", Gamertag: "Me", UserHash: "123", XstsToken: "xsts" }, "La autorización de Xbox da la cuenta y su clave");
        }
        using (var people = JsonDocument.Parse("""
            {"people":[
              {"xuid":"2533274900000001","displayName":"Sofi","gamertag":"Sofi Vela","modernGamertag":"Sofi Vela","displayPicRaw":"https://images-eds-ssl.xboxlive.com/image?url=abc&format=png",
               "presenceState":"Online","presenceText":"Hades II","presenceDetails":[{"IsBroadcasting":false,"Device":"WindowsOneCore","PresenceText":"Hades II","State":"Active","TitleId":"1234","IsGame":true,"RichPresenceText":"Tartarus"}]},
              {"xuid":"2533274900000002","gamertag":"BrunoXP","presenceState":"Offline","presenceText":"Last seen 2h ago","lastSeenDateTimeUtc":"2026-11-20T08:00:00Z"}
            ]}
            """))
        {
            var (friends, presence) = XboxFriendSource.ParsePeople(people.RootElement);
            Check(friends.Count == 2 && friends[0].DisplayName == "Sofi Vela" && friends[0].AvatarUrl!.Contains("w=208")
                && friends[0].ProfileUrl == "https://www.xbox.com/play/user/Sofi%20Vela", "La lista de Xbox se lee con gamertag, foto y perfil");
            Check(presence[0] is { Availability: FriendAvailability.Playing, GameTitle: "Hades II", GameId: "1234", Detail: "Tartarus", Platform: "PC" }
                && presence[1] is { Availability: FriendAvailability.Offline, LastOnlineUtc: not null }, "Xbox dice a qué juega cada amigo y cuándo estuvo en línea");
        }

        // PlayStation
        Check(PlayStationAuthorization.TryGetCode(new Uri("com.scee.psxandroid.scecompcall://redirect/?code=v3.ABC&cid=1"), out var psCode) && psCode == "v3.ABC",
            "El código de PlayStation se lee de la vuelta a su aplicación");
        using (var ids = JsonDocument.Parse("""{"friends":["1000000000000000001","1000000000000000002","bad"],"totalItemCount":2}"""))
        {
            var (accounts, next) = PlayStationFriendSource.ParseFriendIds(ids.RootElement);
            Check(accounts.Count == 2 && next is null, "La lista de PlayStation da los identificadores de las cuentas");
        }
        using (var profiles = JsonDocument.Parse("""{"profiles":[{"onlineId":"elena_ps","avatars":[{"size":"s","url":"https://psn-rsc.prod.dl.playstation.net/a_s.png"},{"size":"xl","url":"https://psn-rsc.prod.dl.playstation.net/a_xl.png"}]}]}"""))
        {
            var profile = PlayStationFriendSource.ParseProfiles(profiles.RootElement, ["1000000000000000001"]).Single();
            Check(profile.Id == "1000000000000000001" && profile.Profile.OnlineId == "elena_ps" && profile.Profile.Avatar!.EndsWith("a_xl.png"),
                "Los perfiles de PlayStation dan el nombre y la foto más grande");
        }
        using (var presences = JsonDocument.Parse("""
            {"basicPresences":[
              {"accountId":"1000000000000000001","availability":"availableToPlay","primaryPlatformInfo":{"onlineStatus":"online","platform":"PS5","lastOnlineDate":"2026-11-20T10:00:00.000Z"},
               "gameTitleInfoList":[{"npTitleId":"PPSA00001_00","titleName":"Astro Bot","format":"PS5","launchPlatform":"PS5"}]},
              {"accountId":"1000000000000000002","availability":"unavailable","primaryPlatformInfo":{"onlineStatus":"offline","platform":"PS4","lastOnlineDate":"2026-11-19T10:00:00.000Z"}}
            ]}
            """))
        {
            var states = PlayStationFriendSource.ParsePresences(presences.RootElement).ToArray();
            Check(states[0] is { Availability: FriendAvailability.Playing, GameTitle: "Astro Bot", Platform: "PS5" }
                && states[1] is { Availability: FriendAvailability.Offline, LastOnlineUtc: not null }, "PlayStation dice a qué juega cada amigo y en qué consola");
        }
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"sub":"1000000000000000099"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Check(PlayStationFriendSource.AccountFromToken("e30." + payload + ".sig") == "1000000000000000099", "La cuenta de PlayStation se lee de su sesión");

        // the sign-in pages of both stay on their owners' domains
        Check(LauncherLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Xbox", "login.live.com")
            && LauncherLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("PlayStation", "ca.account.sony.com")
            && !LauncherLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Xbox", "live.com.evil.example")
            && !LauncherLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("PlayStation", "playstation.com.example"),
            "Los inicios de sesión de Xbox y PlayStation solo abren páginas de sus dueños");
    }

    private static void CheckFriendAvatarFiles()
    {
        Check(FriendAvatarCache.LooksLikeImage([0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0])
            && FriendAvatarCache.LooksLikeImage([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0])
            && !FriendAvatarCache.LooksLikeImage("<html><body>"u8), "Solo se guardan fotos que son imágenes");
        var folder = Path.Combine(Path.GetTempPath(), "LauncherLessFriends-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new FriendAvatarCache(folder, new System.Net.Http.HttpClient());
            Directory.CreateDirectory(folder);
            var kept = cache.PathFor("https://avatars.example/a.jpg");
            var unused = cache.PathFor("https://avatars.example/old.jpg");
            File.WriteAllBytes(kept, [1]);
            File.WriteAllBytes(unused, [1]);
            cache.RemoveUnused([kept]);
            Check(File.Exists(kept) && !File.Exists(unused), "Las fotos que nadie usa se borran");
            Check(cache.EnsureAsync("http://avatars.example/a.jpg", CancellationToken.None).GetAwaiter().GetResult() is null,
                "Una foto sin HTTPS no se descarga");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private sealed class FakeFriendSource(string provider, Func<FriendReadMode, FriendSourceResult> read) : IFriendSource
    {
        public string Provider { get; } = provider;
        public bool Experimental => false;
        public int Reads { get; private set; }
        public Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(read(mode));
        }
    }

    private static async Task CheckFriendsServiceAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Counter-Strike 2','Windows','','2026-01-01');
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,WorkingDirectory) VALUES(1,'Steam','730','steam://rungameid/730','');
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(2,'Hades II','Windows','','2026-01-01');
            """);
        var steamUp = true;
        var steam = new FakeFriendSource("Steam", mode => steamUp
            ? new FriendSourceResult("Steam", "owner", FriendListState.Complete,
                [new FriendIdentity("Steam", FriendA, "Ana"), new FriendIdentity("Steam", FriendB, "Bruno"), new FriendIdentity("Steam", FriendC, "Carla")],
                [new FriendPresence("Steam", FriendA, FriendAvailability.Playing, "Counter-Strike 2", "730"),
                 new FriendPresence("Steam", FriendB, FriendAvailability.Online),
                 new FriendPresence("Steam", FriendC, FriendAvailability.Offline, LastOnlineUtc: DateTimeOffset.UtcNow.AddHours(-3))],
                mode == FriendReadMode.Full)
            : FriendSourceResult.Failed("Steam", FriendListState.Unavailable, "down"));
        var epic = new FakeFriendSource("Epic", mode => new FriendSourceResult("Epic", "epic-owner", FriendListState.Complete,
            [new FriendIdentity("Epic", EpicFriend, "Dani")],
            [new FriendPresence("Epic", EpicFriend, FriendAvailability.Playing, "Hades II", "Hades2")], mode == FriendReadMode.Full));
        var folder = Path.Combine(library.Root, "Media", "Friends");
        using var service = new FriendsService(library.Store, [steam, epic], new FriendAvatarCache(folder, new System.Net.Http.HttpClient()));
        await service.StartAsync();
        Check(service.TotalCount == 0 && service.Status("Xbox")!.State == FriendListState.NotConnected, "Sin lecturas no hay amigos y Xbox sin conectar no aparece");

        await service.RefreshAsync();
        Check(service.TotalCount == 4 && service.PlayingCount == 2 && service.OnlineCount == 3, "La lista une Steam y Epic con sus estados");
        var ana = service.Friends.Single(friend => friend.PrimaryName == "Ana");
        Check(ana.IsPlaying && ana.LinkedGameId == 1 && ana.ActivityText == "Jugando a Counter-Strike 2" && ana.Providers.SequenceEqual(["Steam"]),
            "El juego de un amigo se enlaza con la copia de Steam de la biblioteca");
        Check(service.PlayingIn(1).SequenceEqual([ana]) && service.PlayingIn(3).Count == 0, "La página de un juego sabe qué amigos están jugando a él");
        var dani = service.Friends.Single(friend => friend.PrimaryName == "Dani");
        Check(dani.LinkedGameId == 2, "Sin identificador común, el juego se enlaza por su título");
        var carla = service.Friends.Single(friend => friend.PrimaryName == "Carla");
        Check(!carla.IsOnline && carla.ActivityText == "En línea hace 3 h", "Un amigo desconectado muestra cuándo estuvo en línea");
        Check(service.Friends.Take(2).All(friend => friend.IsPlaying) && service.OfflineFriends.Single() == carla,
            "Los que juegan van primero y los desconectados al final");

        await service.SetNicknameAsync(ana.PersonId, "Anita");
        Check(service.Find(ana.PersonId)!.Name == "Anita" && ReferenceEquals(service.Find(ana.PersonId), ana) && ana.OtherNames == "Ana",
            "El apodo se muestra en lugar del nombre, con el nombre de la plataforma debajo");
        await service.MergeAsync(ana.PersonId, dani.PersonId);
        Check(service.TotalCount == 3 && ana.Accounts.Count == 2 && ana.Providers.SequenceEqual(["Steam", "Epic"]),
            "Unir a dos amigos deja una persona con las marcas de las dos plataformas");

        await service.HideAsync(ana.PersonId);
        Check(service.HasHiddenFriends && service.TotalCount == 2 && service.Find(ana.PersonId) is null,
            "Quitar un amigo lo oculta con todas sus cuentas");
        await service.RefreshAsync();
        Check(service.TotalCount == 2 && (await library.Store.GetFriendPeopleAsync()).Single(person => person.Id == ana.PersonId).IsHidden,
            "Una lectura nueva de las plataformas conserva el amigo oculto");
        await service.RestoreHiddenAsync();
        ana = service.Find(ana.PersonId)!;
        Check(!service.HasHiddenFriends && service.TotalCount == 3 && ana.Name == "Anita" && ana.Accounts.Count == 2,
            "Restaurar amigos recupera los apodos y cuentas vinculadas");

        steamUp = false;
        await service.RefreshAsync();
        Check(service.TotalCount == 3 && service.Status("Steam")!.State == FriendListState.Unavailable
            && service.Friends.Single(friend => friend.PrimaryName == "Bruno").Availability == FriendAvailability.Unknown,
            "Si Steam falla se conserva la lista y su estado pasa a desconocido");

        await service.SetProviderEnabledAsync("Epic", false);
        Check(service.Status("Epic")!.State == FriendListState.Disabled && ana.Providers.SequenceEqual(["Steam"]),
            "Ocultar una plataforma quita sus cuentas de la lista");
        await service.ForgetAsync();
        Check(service.TotalCount == 0, "Olvidar los amigos vacía la lista");
    }
}
