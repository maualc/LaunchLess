using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Friends;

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
        await CheckSteamFriendAccessEdgeCasesAsync();
        CheckEpicFriendParsing();
        await CheckEpicFriendPresenceRequestsAsync();
        CheckExperimentalFriendParsing();
        await CheckEaUbisoftRockstarSourcesAsync();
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
        var customPath = await LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.SaveBytesAsync(
            store, ana.Id, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D], ".png");
        await store.SetFriendCustomAvatarPathAsync(ana.Id, customPath);
        await store.ApplyFriendListAsync("Steam", "owner", [
            new FriendIdentity("Steam", FriendA, "Ana Renamed", "https://avatars.example/a.jpg"),
            new FriendIdentity("Steam", FriendB, "Bruno")]);
        people = await store.GetFriendPeopleAsync();
        Check(people.Count == 2 && people.All(person => person.Accounts[0].ExternalId != FriendC), "Quien deja la lista sale de ella");
        ana = people.Single(person => person.Accounts[0].ExternalId == FriendA);
        Check(ana.Nickname == "Anita" && ana.IsFavorite && ana.CustomAvatarPath == customPath && File.Exists(customPath) && ana.Accounts[0].DisplayName == "Ana Renamed",
            "El apodo, el favorito y la foto personalizada se conservan al leer otra vez la lista y el nombre se actualiza");

        var replacedCustomPath = await LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.SaveBytesAsync(
            store, ana.Id, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04], ".png", customPath);
        await store.SetFriendCustomAvatarPathAsync(ana.Id, replacedCustomPath);
        Check(!File.Exists(customPath) && File.Exists(replacedCustomPath), "Reemplazar la foto personalizada elimina el archivo anterior");
        await store.SetFriendCustomAvatarPathAsync(ana.Id, null);
        LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.DeleteIfOwned(store, replacedCustomPath);
        ana = (await store.GetFriendPeopleAsync()).Single(person => person.Accounts[0].ExternalId == FriendA);
        Check(ana.CustomAvatarPath is null && !File.Exists(replacedCustomPath), "Quitar la foto personalizada limpia la ruta y el archivo");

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

    private sealed class SequenceHttpHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request, Interlocked.Increment(ref _calls)));
    }

    private static async Task CheckSteamFriendAccessEdgeCasesAsync()
    {
        // 1. Transient 401 with API key recovers on retry without falsely reporting a private friend list.
        var transientHandler = new SequenceHttpHandler((_, call) => call == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Ids("""{"friendslist":{"friends":[{"steamid":"{A}","relationship":"friend","friend_since":1700000000}]}}"""))
            });
        using (var api = new SteamWebApiClient(new HttpClient(transientHandler)))
        {
            var recovered = await api.GetFriendListAsync(null, "fake-api-key", FriendB);
            Check(recovered.Count == 1 && recovered[0].SteamId == FriendA && transientHandler.Calls == 2,
                "Un 401 transitorio en GetFriendList con clave API se reintenta y recupera la lista sin marcarla como privada");
        }

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var sessions = new SteamWebSessionStore(library.Store);
        var credentials = new SteamCredentialStore(library.Store);
        var webSession = new SteamWebSessionCandidate(FriendC, "", "synthetic-web-token", "fixture-profile");
        await sessions.SaveAsync(new SteamWebSessionValidation(webSession, []));
        await credentials.SaveAsync("fake-api-key", FriendB);

        var deniedHandler = new SequenceHttpHandler((request, _) =>
        {
            Check(request.RequestUri!.Query.Contains("key=fake-api-key&steamid=" + FriendB, StringComparison.Ordinal),
                "Amigos usa la clave de la cuenta activa aunque haya una sesión web guardada de otra cuenta");
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        using (var api = new SteamWebApiClient(new HttpClient(deniedHandler)))
        {
            var source = new SteamFriendSource(api, sessions, credentials, () => null);
            var result = await source.ReadAsync(FriendReadMode.Full, [], default);
            Check(result.State == FriendListState.Unavailable && !result.ListIncluded && deniedHandler.Calls == 2,
                "Un 401 persistente conserva la lista guardada y se muestra como un fallo de lectura");
        }

        var forbiddenHandler = new SequenceHttpHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<html>Access is denied</html>") });
        using (var api = new SteamWebApiClient(new HttpClient(forbiddenHandler)))
        {
            var source = new SteamFriendSource(api, sessions, credentials, () => null);
            var result = await source.ReadAsync(FriendReadMode.Full, [], default);
            Check(result.State == FriendListState.NeedsReconnect && forbiddenHandler.Calls == 1,
                "Un 403 con clave API sigue indicando que hay que volver a conectar Steam");
        }

        await sessions.SaveAsync(new SteamWebSessionValidation(webSession, []));
        var renewedSession = new SteamWebSessionCandidate(FriendC, "", "synthetic-renewed-token", "fixture-profile");
        var webHandler = new SequenceHttpHandler((request, _) =>
            request.RequestUri!.Query.Contains("access_token=synthetic-renewed-token", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        using (var api = new SteamWebApiClient(new HttpClient(webHandler)))
        {
            var renewals = 0;
            var source = new SteamFriendSource(api, sessions, credentials, () => (_, _) =>
            {
                renewals++;
                return Task.FromResult(new SteamWebSessionValidation(renewedSession, []));
            });
            var oldFriend = new StoredFriendAccount(1, 1, "Steam", FriendB, FriendA, "Ana", null, null, null, null, null);
            var result = await source.ReadAsync(FriendReadMode.Presence, [oldFriend], default);
            Check(result.State == FriendListState.Complete && result.OwnerAccountId == FriendC && result.ListIncluded
                && renewals == 1 && webHandler.Calls == 3 && (await sessions.GetAsync())?.AuthorizationToken == renewedSession.AuthorizationToken,
                "Una sesión web rechazada se renueva una vez y vuelve a leer los amigos de la misma cuenta");
        }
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

        // the sign-in pages of Xbox, PlayStation and Rockstar stay on their owners' domains
        Check(LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Xbox", "login.live.com")
            && LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("PlayStation", "ca.account.sony.com")
            && LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Rockstar", "signin.rockstargames.com")
            && LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Rockstar", "www.rockstargames.com")
            && !LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Xbox", "live.com.evil.example")
            && !LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("PlayStation", "playstation.com.example")
            && !LaunchLess.Desktop.Services.Authentication.StoreNavigationPolicy.IsProviderHost("Rockstar", "rockstargames.com.example"),
            "Los inicios de sesión de Xbox, PlayStation y Rockstar solo abren páginas de sus dueños");

        // EA parsing
        using (var eaPage = JsonDocument.Parse("""
            {"data":{"me":{"pd":"10001","friends":{"totalCount":2,"items":[
              {"pd":"20001","player":{"pd":"20001","displayName":"NoraEA","avatar":{"large":{"path":"https://avatars.ea.example/nora.png"}}},
               "presence":{"availability":"INGAME","gameTitle":"Mass Effect","gameSlug":"mass-effect","platform":"PC","richPresence":"Normandy"}},
              {"pd":"20002","player":{"pd":"20002","uniqueName":"LuisEA"}}
            ]}}}}
            """))
        {
            var (eaFriends, eaPresence, total, next) = EaFriendSource.ParseGraphQlPage(eaPage.RootElement, "10001");
            Check(eaFriends.Count == 2 && total == 2 && next is null
                && eaFriends[0] is { ExternalId: "20001", DisplayName: "NoraEA", AvatarUrl: "https://avatars.ea.example/nora.png" }
                && eaFriends[1] is { ExternalId: "20002", DisplayName: "LuisEA" },
                "La lista GraphQL de EA se lee con nombre y foto");
            Check(eaPresence[0] is { Availability: FriendAvailability.Playing, GameTitle: "Mass Effect", GameId: "ea-game:mass-effect", Detail: "Normandy", Platform: "PC" }
                && eaPresence[1].Availability == FriendAvailability.Unknown,
                "EA distingue amigos jugando y amigos sin estado de presencia");
        }
        using (var eaRest = JsonDocument.Parse("""{"friends":[{"friendUserId":"20003","displayName":"SaraEA","friendType":"FRIEND"},{"friendUserId":"20004","displayName":"BlockedEA","friendType":"BLOCKED"}]}"""))
        {
            var (restFriends, restPresence) = EaFriendSource.ParseRestFriends(eaRest.RootElement);
            Check(restFriends.Count == 1 && restFriends[0] is { ExternalId: "20003", DisplayName: "SaraEA" }
                && restPresence[0].Availability == FriendAvailability.Unknown,
                "El respaldo REST de EA filtra bloqueados y conserva la lista de amigos");
        }

        // Ubisoft parsing
        using (var ubiList = JsonDocument.Parse("""
            {"friends":[
              {"pid":"11111111-1111-1111-1111-111111111111","nameOnPlatform":"AlbaUbi","state":"Friends"},
              {"pid":"22222222-2222-2222-2222-222222222222","state":"Accepted"},
              {"pid":"33333333-3333-3333-3333-333333333333","nameOnPlatform":"Pendiente","state":"PendingSent"}
            ]}
            """))
        {
            var (ubiFriends, _) = UbisoftFriendSource.ParseFriends(ubiList.RootElement);
            Check(ubiFriends.Count == 2
                && ubiFriends[0] is { ExternalId: "11111111-1111-1111-1111-111111111111", DisplayName: "AlbaUbi" }
                && ubiFriends[0].AvatarUrl == "https://ubisoft-avatars.akamaized.net/11111111-1111-1111-1111-111111111111/default_256_256.png"
                && ubiFriends[1].ExternalId == "22222222-2222-2222-2222-222222222222",
                "La lista de Ubisoft ignora solicitudes pendientes y construye el avatar");
        }
        using (var ubiStatuses = JsonDocument.Parse("""
            {"onlineStatuses":[
              {"userId":"11111111-1111-1111-1111-111111111111","onlineStatus":"online","connections":[{"spaceId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","applicationName":"Trackmania","platformType":"uplay"}]},
              {"userId":"22222222-2222-2222-2222-222222222222","onlineStatus":"away"}
            ]}
            """))
        {
            var states = UbisoftFriendSource.ParseOnlineStatuses(ubiStatuses.RootElement).ToArray();
            Check(states.Length == 2
                && states[0] is { Availability: FriendAvailability.Playing, GameTitle: "Trackmania", GameId: "uplay-space:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", Platform: "PC" }
                && states[1].Availability == FriendAvailability.Away,
                "Ubisoft interpreta estados en línea, ausente y juego activo");
        }

        // Rockstar parsing
        using (var rsgPage = JsonDocument.Parse("""
            {"status":true,"rockstarAccountList":{"totalFriends":2,"rockstarAccounts":[
              {"rockstarId":900001,"name":"DiegoRSG","avatarUrl":"n/diegorsg/l","isOnline":true,"currentGame":"Red Dead Redemption 2"},
              {"rockstarId":900002,"nickname":"VeraRSG","avatarUrl":"https://a.rsg.sc/n/verarsg/l","isOnline":false}
            ]}}
            """))
        {
            var (rsgFriends, rsgPresence, total) = RockstarFriendSource.ParseFriendsPage(rsgPage.RootElement);
            Check(total == 2 && rsgFriends.Count == 2
                && rsgFriends[0] is { ExternalId: "900001", DisplayName: "DiegoRSG", AvatarUrl: "https://a.rsg.sc/n/diegorsg/l" }
                && rsgFriends[1] is { ExternalId: "900002", DisplayName: "VeraRSG", AvatarUrl: "https://a.rsg.sc/n/verarsg/l" },
                "La lista de Rockstar se lee con nombre, identificador y avatar HTTPS");
            Check(rsgPresence[0] is { Availability: FriendAvailability.Playing, GameTitle: "Red Dead Redemption 2" }
                && rsgPresence[1].Availability == FriendAvailability.Offline,
                "Rockstar interpreta presencia básica cuando está disponible");
        }
        var rsgPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"rockstarId":"777123","nickname":"YoRSG","exp":1893456000}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var (rsgAccountId, rsgName, rsgExp) = RockstarFriendSource.ParseJwtMetadata("e30." + rsgPayload + ".sig");
        Check(rsgAccountId == "777123" && rsgName == "YoRSG" && rsgExp?.Year == 2030,
            "La sesión JWT de Rockstar extrae cuenta, nombre y caducidad");
    }

    private static async Task CheckEaUbisoftRockstarSourcesAsync()
    {
        // EA: Juno GraphQL live schema (me.friends.items.player without item.pd/presence or null variables).
        using (var eaLiveSchemaHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var raw = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var body = JsonDocument.Parse(raw);
            var query = body.RootElement.GetProperty("query").GetString()!;
            Check(!body.RootElement.TryGetProperty("variables", out JsonElement _)
                && !query.Contains("presence", StringComparison.Ordinal)
                && query.Contains("psd", StringComparison.Ordinal)
                && request.Headers.UserAgent.Count == 0,
                "La consulta principal de amigos de EA usa el esquema Juno sin campos inexistentes, variables nulas ni User-Agent ajeno");
            return Json("""
                {"data":{"me":{"friends":{"items":[
                  {"player":{"pd":"20010","psd":"psd-20010","displayName":"SadieEA","uniqueName":"sadie","nickname":"","avatar":{"medium":{"path":"https://avatars.ea.example/sadie.png"}}}},
                  {"player":{"pd":"20011","psd":"psd-20011","displayName":"","uniqueName":"","nickname":"TrankEA","avatar":null}}
                ]}}}}
                """);
        })))
        {
            var ea = new EaFriendSource(_ => Task.FromResult<EaWebAccess?>(new EaWebAccess("10001", "ea-token", DateTimeOffset.UtcNow.AddMinutes(30), "psd-10001")), eaLiveSchemaHttp);
            var result = await ea.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Check(result.State == FriendListState.Complete && result.Friends.Count == 2
                && result.Friends[0] is { ExternalId: "20010", DisplayName: "SadieEA", AvatarUrl: "https://avatars.ea.example/sadie.png" }
                && result.Friends[1] is { ExternalId: "20011", DisplayName: "TrankEA" },
                "EA importa amigos con el esquema Juno real (displayName, nickname y avatar.medium.path)");
        }

        // EA: retries once on 401 and falls back from schema error to REST endpoint.
        var eaTokenCalls = 0;
        using (var eaHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.RequestUri?.Host == "service-aggregation-layer.juno.ea.com")
            {
                if (request.Headers.Authorization?.Parameter == "stale-token")
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                return Json("""{"errors":[{"message":"Cannot query field friends","extensions":{"code":"GRAPHQL_VALIDATION_FAILED"}}]}""");
            }
            if (request.RequestUri?.Host == "friends.gs.ea.com")
                return Json("""{"friends":[{"friendUserId":"20001","displayName":"NoraEA","friendType":"FRIEND"}]}""");
            throw new InvalidOperationException("Unexpected EA request: " + request.RequestUri);
        })))
        {
            var ea = new EaFriendSource(_ =>
            {
                eaTokenCalls++;
                return Task.FromResult<EaWebAccess?>(new EaWebAccess("10001", eaTokenCalls == 1 ? "stale-token" : "fresh-token", DateTimeOffset.UtcNow.AddMinutes(30)));
            }, eaHttp);
            var result = await ea.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Check(eaTokenCalls == 2 && result.State == FriendListState.Complete && result.Friends.Single().DisplayName == "NoraEA",
                "EA renueva un token caducado y recurre al respaldo REST si el esquema GraphQL cambia");
        }

        // EA: timeout does not leak raw HttpClient.Timeout text into the UI.
        using (var eaTimeoutHttp = new HttpClient(new FakeHandler((_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing."))))
        {
            var ea = new EaFriendSource(_ => Task.FromResult<EaWebAccess?>(new EaWebAccess("10001", "ea-token", DateTimeOffset.UtcNow.AddMinutes(30))), eaTimeoutHttp);
            var result = await ea.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Check(result.State == FriendListState.Unavailable && result.Message == LocalizationService.TranslateKey("FriendsStateUnavailable"),
                "Un timeout en EA devuelve el estado traducido en lugar del mensaje técnico de HttpClient");
        }

        // Ubisoft: exchanges ticket across app ids, resolves missing profile names, and degrades gracefully if onlineStatuses fails.
        using (var ubiHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var appId = request.Headers.TryGetValues("Ubi-AppId", out var values) ? values.FirstOrDefault() : null;
            if (path == "/v3/profiles/sessions")
                return Json("""{"ticket":"exchanged-ticket","sessionId":"exchanged-session","userId":"owner-ubi","expiration":"2099-01-01T00:00:00Z"}""");
            if (path == "/v2/profiles/me/friends")
            {
                if (appId == UbisoftFriendSource.FriendsApplications[0])
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                return Json("""{"friends":[{"pid":"11111111-1111-1111-1111-111111111111","state":"Friends"}]}""");
            }
            if (path == "/v3/profiles/me/friends")
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (path == "/v3/profiles")
                return Json("""{"profiles":[{"profileId":"11111111-1111-1111-1111-111111111111","nameOnPlatform":"AlbaUbi"}]}""");
            if (path == "/v1/users/onlineStatuses")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            throw new InvalidOperationException("Unexpected Ubisoft request: " + path);
        })))
        {
            var ubi = new UbisoftFriendSource(_ => Task.FromResult<LaunchLess.Desktop.Services.AccountLibraries.UbisoftWebSession?>(
                new("owner-ubi", "YoUbi", "initial-ticket", "initial-session", "remember-ticket")), ubiHttp);
            var result = await ubi.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Check(result.State == FriendListState.Complete && result.Friends.Single().DisplayName == "AlbaUbi"
                && result.Presence.Single().Availability == FriendAvailability.Unknown,
                "Ubisoft intercambia la sesión, completa nombres faltantes y conserva la lista si falla la presencia");
        }

        // Rockstar: saves bearer token via FriendCredentialStore, paginates friends and clears on disconnect.
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var credentials = new FriendCredentialStore(library.Store);
        var rsgJwtPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"rockstarId":"777123","nickname":"YoRSG","exp":4070908800}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var syntheticBearer = "eyJhbGciOiJub25lIn0." + rsgJwtPayload + ".synthetic-signature-value-12345";
        using var rsgHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            var query = request.RequestUri?.Query ?? "";
            Check(request.Headers.Authorization is { Scheme: "Bearer", Parameter: var token } && token == syntheticBearer
                && request.Headers.Contains("X-Requested-With"), "Rockstar envía el BearerToken y la cabecera X-Requested-With");
            if (query.Contains("pageIndex=0", StringComparison.Ordinal))
            {
                var page0 = string.Join(',', Enumerable.Range(1, RockstarFriendSource.PageSize)
                    .Select(i => "{\"rockstarId\":" + (900000 + i) + ",\"name\":\"Amigo" + i + "\"}"));
                return Json("{\"status\":true,\"rockstarAccountList\":{\"totalFriends\":31,\"rockstarAccounts\":[" + page0 + "]}}");
            }
            if (query.Contains("pageIndex=1", StringComparison.Ordinal))
                return Json("""{"status":true,"rockstarAccountList":{"totalFriends":31,"rockstarAccounts":[{"rockstarId":900031,"name":"Amigo31","isOnline":true}]}}""");
            throw new InvalidOperationException("Unexpected Rockstar request: " + request.RequestUri);
        }));
        var rockstar = new RockstarFriendSource(credentials, rsgHttp);
        Check((await rockstar.ReadAsync(FriendReadMode.Full, [], CancellationToken.None)).State == FriendListState.NotConnected,
            "Rockstar sin credenciales informa sin conectar");
        var saved = await rockstar.ConnectWithBearerTokenAsync(syntheticBearer, CancellationToken.None);
        Check(saved.AccountId == "777123" && saved.DisplayName == "YoRSG", "Rockstar valida y guarda la sesión protegida");
        var rsgResult = await rockstar.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
        Check(rsgResult.State == FriendListState.Complete && rsgResult.Friends.Count == 31
            && rsgResult.Presence.Single(p => p.ExternalId == "900031").Availability == FriendAvailability.Online,
            "Rockstar pagina las respuestas de 30 en 30 y reúne a todos los amigos");
        await rockstar.DisconnectAsync(CancellationToken.None);
        Check((await rockstar.ReadAsync(FriendReadMode.Full, [], CancellationToken.None)).State == FriendListState.NotConnected,
            "Desconectar Rockstar elimina sus credenciales guardadas");

        // Rockstar: silently renews a short-lived expired or 401 BearerToken via the persistent Connections session.
        var expiredExp = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        var freshExp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        var expiredJwt = "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"rockstarId":"777123","nickname":"YoRSG","exp":{{expiredExp}}}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".expired-sig-1234567890";
        var freshJwt = "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"rockstarId":"777123","nickname":"YoRSG","exp":{{freshExp}}}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".fresh-sig-1234567890";
        var renewCalls = 0;
        using (var rsgRenewHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            if (request.Headers.Authorization?.Parameter == expiredJwt)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            return Json("""{"status":true,"rockstarAccountList":{"totalFriends":1,"rockstarAccounts":[{"rockstarId":900111,"name":"RenovadoRSG","isOnline":true}]}}""");
        })))
        {
            var autoRenewRockstar = new RockstarFriendSource(credentials, rsgRenewHttp, (forceRefresh, _) =>
            {
                renewCalls++;
                return Task.FromResult<string?>(renewCalls == 1 && !forceRefresh ? expiredJwt : freshJwt);
            });
            var renewedResult = await autoRenewRockstar.ReadAsync(FriendReadMode.Full, [], CancellationToken.None);
            Check(renewCalls == 2 && renewedResult.State == FriendListState.Complete && renewedResult.Friends.Single().DisplayName == "RenovadoRSG",
                "Rockstar renueva automáticamente un BearerToken caducado o rechazado con 401 desde la sesión persistente de Conexiones");
        }

        // WebProfileLifetime: interactive windows block background profile collisions and serialize concurrent background reads.
        var syntheticProfile = Path.Combine(library.Root, "WebProfiles", "Ubisoft", "library-sign-in");
        Directory.CreateDirectory(syntheticProfile);
        using (LaunchLess.Desktop.Services.Authentication.WebProfileLifetime.AcquirePath(syntheticProfile, interactive: true))
        {
            Check(LaunchLess.Desktop.Services.Authentication.WebProfileLifetime.IsInteractiveLeased(syntheticProfile),
                "Un perfil abierto en StoreAccountWindow se marca como interactivo para evitar colisiones en segundo plano");
        }
        Check(!LaunchLess.Desktop.Services.Authentication.WebProfileLifetime.IsInteractiveLeased(syntheticProfile),
            "Al cerrar la ventana interactiva se libera la marca del perfil");
        using (var firstGate = await LaunchLess.Desktop.Services.Authentication.WebProfileLifetime.TryEnterBackgroundGateAsync(syntheticProfile, TimeSpan.FromMilliseconds(50), CancellationToken.None))
        {
            Check(firstGate is not null, "El primer lector en segundo plano obtiene el turno del perfil");
            using var secondGate = await LaunchLess.Desktop.Services.Authentication.WebProfileLifetime.TryEnterBackgroundGateAsync(syntheticProfile, TimeSpan.FromMilliseconds(50), CancellationToken.None);
            Check(secondGate is null, "Un segundo lector en segundo plano no abre el mismo perfil a la vez");
        }
    }

    private static void CheckFriendAvatarFiles()
    {
        Check(FriendAvatarCache.LooksLikeImage([0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0])
            && FriendAvatarCache.LooksLikeImage([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0])
            && !FriendAvatarCache.LooksLikeImage("<html><body>"u8), "Solo se guardan fotos que son imágenes");
        var folder = Path.Combine(Path.GetTempPath(), "LaunchLessFriends-" + Guid.NewGuid().ToString("N"));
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
        var steamMode = FriendReadMode.Presence;
        var steam = new FakeFriendSource("Steam", mode =>
        {
            steamMode = mode;
            return steamUp
                ? new FriendSourceResult("Steam", "owner", FriendListState.Complete,
                    [new FriendIdentity("Steam", FriendA, "Ana"), new FriendIdentity("Steam", FriendB, "Bruno"), new FriendIdentity("Steam", FriendC, "Carla")],
                    [new FriendPresence("Steam", FriendA, FriendAvailability.Playing, "Counter-Strike 2", "730"),
                     new FriendPresence("Steam", FriendB, FriendAvailability.Online),
                     new FriendPresence("Steam", FriendC, FriendAvailability.Offline, LastOnlineUtc: DateTimeOffset.UtcNow.AddHours(-3))],
                    mode == FriendReadMode.Full)
                : FriendSourceResult.Failed("Steam", FriendListState.Unavailable, "down");
        });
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

        steamUp = true;
        await service.RefreshAsync(lists: false);
        Check(steamMode == FriendReadMode.Full && service.Status("Steam")!.State == FriendListState.Complete,
            "Tras fallar, Steam vuelve a descargar la lista aunque el siguiente refresco sea de presencia");

        await service.SetProviderEnabledAsync("Epic", false);
        Check(service.Status("Epic")!.State == FriendListState.Disabled && ana.Providers.SequenceEqual(["Steam"]),
            "Ocultar una plataforma quita sus cuentas de la lista");
        await service.SetProviderEnabledAsync("Epic", true);
        await service.ForgetAsync();
        Check(service.TotalCount == 0, "Olvidar los amigos vacía la lista");

        // Verify ResetProviderForReconnect clears a stale PrivateList banner immediately and a forced RefreshAsync
        // requested while another provider is still refreshing is queued rather than silently dropped.
        var slowEpicGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowEpicStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var steamConnected = false;
        var steamReads = 0;
        var steamReconnect = new AsyncFakeFriendSource("Steam", _ =>
        {
            steamReads++;
            return Task.FromResult(steamConnected
                ? new FriendSourceResult("Steam", "owner", FriendListState.Complete,
                    [new FriendIdentity("Steam", FriendA, "Ana")],
                    [new FriendPresence("Steam", FriendA, FriendAvailability.Online)], true)
                : FriendSourceResult.Failed("Steam", FriendListState.PrivateList, "private"));
        });
        var slowEpic = new AsyncFakeFriendSource("Epic", async _ =>
        {
            slowEpicStarted.TrySetResult();
            await slowEpicGate.Task;
            return new FriendSourceResult("Epic", "epic-owner", FriendListState.Complete, [], [], true);
        });
        using var reconnectService = new FriendsService(library.Store, [steamReconnect, slowEpic], new FriendAvatarCache(folder, new System.Net.Http.HttpClient()));
        await reconnectService.StartAsync();
        var initialRefresh = reconnectService.RefreshAsync();
        await slowEpicStarted.Task;
        // Wait briefly for steamReconnect to fail with PrivateList while slowEpic is still running.
        for (var i = 0; i < 40 && reconnectService.Status("Steam")!.State != FriendListState.PrivateList; i++)
            await Task.Delay(25);
        Check(reconnectService.Status("Steam")!.State == FriendListState.PrivateList,
            "Steam entra en PrivateList mientras otra plataforma sigue refrescando");

        steamConnected = true;
        reconnectService.ResetProviderForReconnect("Steam");
        Check(reconnectService.Status("Steam")!.State == FriendListState.Pending && !reconnectService.Status("Steam")!.HasProblem,
            "ResetProviderForReconnect limpia inmediatamente el aviso obsoleto de lista privada");
        var queuedRefresh = reconnectService.RefreshAsync();
        slowEpicGate.TrySetResult();
        await Task.WhenAll(initialRefresh, queuedRefresh);
        Check(steamReads >= 2 && reconnectService.Status("Steam")!.State == FriendListState.Complete && reconnectService.TotalCount == 1,
            "Un RefreshAsync forzado durante otro refresco en curso se ejecuta al terminar en lugar de descartarse");
    }

    private sealed class AsyncFakeFriendSource(string provider, Func<FriendReadMode, Task<FriendSourceResult>> read) : IFriendSource
    {
        public string Provider => provider;
        public bool Experimental => false;
        public Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct) => read(mode);
    }
}
