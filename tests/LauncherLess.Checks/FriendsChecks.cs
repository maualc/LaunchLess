using System.IO;
using System.Text.Json;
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
        using var seen = JsonDocument.Parse(Ids("""{"{E}":[{"namespace":"_","last_online":"2026-11-01T10:00:00.000Z"},{"namespace":"Fortnite","last_online":"2026-11-02T10:00:00.000Z"}]}"""));
        Check(EpicApiClient.ParseLastOnline(seen.RootElement)[EpicFriend] == new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero),
            "La última conexión de Epic es la más reciente de sus espacios");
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
