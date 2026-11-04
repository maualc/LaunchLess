using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.AccountLibraries;
using System.IO;
using System.Net;
using System.Net.Http;

internal static partial class Program
{
    private static async Task RunAccountLibraryChecksAsync()
    {
        using var gogHandler = new FakeHandler((request, _) =>
        {
            var url = request.RequestUri!;
            if (url.Host == "menu.gog.com") return Json("""{"isLoggedIn":true,"userId":"42","username":"Test"}""");
            if (url.AbsolutePath.Contains("/stats")) return Json("""{"pages":1,"_embedded":{"items":[{"game":{"id":1},"stats":{"42":{"playtime":60,"lastSession":"2026-10-28T10:00:00Z"},"99":{"playtime":99999}}}]}}""");
            return url.Query.Contains("page=1") ? Json("""{"totalPages":2,"products":[{"id":1,"title":"Shared game","image":"//images.gog.com/cover.jpg"}]}""") : Json("""{"totalPages":2,"products":[{"id":2,"title":"Other game"}]}""");
        });
        using var gogHttp = new HttpClient(gogHandler);
        var gog = await new AccountLibraryClient(gogHttp).ReadGogAsync(default);
        Check(gog.Games.Count == 2 && gog.Games[0].PlaytimeSeconds == 3600 && gog.Games[1].PlaytimeSeconds is null, "GOG pagina toda la biblioteca y convierte minutos de la cuenta correcta");
        Check(gog.Games[0].CoverUrl == "https://images.gog.com/cover.jpg", "GOG conserva portadas HTTPS");
        using var deniedHttp = new HttpClient(new FakeHandler((_, _) => Json("""{"isLoggedIn":false}""")));
        await RejectAccountAsync(() => new AccountLibraryClient(deniedHttp).ReadGogAsync(default));
        using var partialHttp = new HttpClient(new FakeHandler((request, _) => request.RequestUri!.Host == "menu.gog.com"
            ? Json("""{"isLoggedIn":true,"userId":"42","username":"Test"}""") : Json("""{"products":[]}""")));
        await RejectAccountAsync(() => new AccountLibraryClient(partialHttp).ReadGogAsync(default));

        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        var first = new AccountLibrarySnapshot("GOG", "42", "GOG account", [new("1", "Shared game", "goggalaxy://openGameView/1", 100)]);
        await library.Store.ApplyAccountLibraryAsync(first);
        var repeated = await library.Store.ApplyAccountLibraryAsync(first);
        Check(repeated.Added == 0 && repeated.Updated == 1, "Repetir GOG no duplica juegos");
        await library.SqlAsync("INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) SELECT Id,'Steam','1','steam://rungameid/1',200 FROM Games WHERE Title='Shared game';");
        var games = await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones"); var shared = games.Single();
        Check(shared.Copies.Count == 2 && shared.PlaytimeSeconds == 300, "Copias de varias tiendas comparten juego y suman sus horas");
        var session = await library.Store.StartSessionAsync(shared.Id, shared.Copies.Single(copy => copy.Store == "GOG").Id);
        await library.Store.FinishSessionAsync(session, 60, "Finished", default);
        Check((await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).Single().PlaytimeSeconds == 300 && (await library.Store.GetProfileAsync()).PlaytimeSeconds == 300, "Las sesiones locales no duplican un contador remoto GOG");
        await library.Store.ApplyAccountLibraryAsync(first with { Games = [first.Games[0] with { PlaytimeSeconds = null }] });
        Check(await library.ScalarAsync("SELECT PlaytimeSeconds FROM GameCopies WHERE Store='GOG'") == 100, "Una lectura sin horas conserva el contador de la misma cuenta");
        await library.Store.ApplyAccountLibraryAsync(first with { AccountId = "other", Games = [first.Games[0] with { PlaytimeSeconds = null }] });
        Check(await library.ScalarAsync("SELECT PlaytimeSeconds FROM GameCopies WHERE Store='GOG'") == 0 && await library.ScalarAsync("SELECT PlaytimeSeconds FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId WHERE a.ExternalAccountId='42'") == 100, "Cambiar de cuenta no reutiliza sus horas y conserva el historial");
        await RejectAccountAsync(() => library.Store.ApplyAccountLibraryAsync(first with { Games = [first.Games[0] with { LaunchUri = "file:///bad.exe" }] }));
        Check((await library.Store.GetAccountLibraryStatusAsync("GOG")).Contains("1 juegos"), "La conexión muestra el total de su cuenta");
        await library.Store.ApplyAccountLibraryAsync(first with { AccountId = "other", Games = [] });
        Check((await library.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).Count == 1 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership o JOIN ProviderAccounts a ON a.Id=o.AccountId WHERE a.ExternalAccountId='other' AND o.IsPresent=1") == 0, "Una cuenta vacía no elimina juegos guardados");

        var removed = await library.Store.RetireImportedProviderCopiesAsync("GOG");
        Check(removed == 1 && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='GOG' AND IsRetired=1") == 1
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Steam' AND IsRetired=0") == 1,
            "Retirar importaciones conserva las copias de otras plataformas");
        await library.Store.ApplyAccountLibraryAsync(first);
        Check(await library.Store.RestoreRemovedImportsAsync("GOG", "42") == 1
            && await library.ScalarAsync("SELECT IsRetired FROM GameCopies WHERE Store='GOG'") == 0,
            "La reconexión de GOG restaura las importaciones de la cuenta");

        using var steamLibrary = new TemporaryLibrary();
        await steamLibrary.Store.InitializeAsync();
        const string steamId = "76561198000000001";
        SteamOwnedGame[] steamGames = [new(101, "First", 0, null), new(102, "Second", 0, null), new(103, "Manually retired", 0, null)];
        await steamLibrary.Store.UpsertSteamGamesAsync(steamGames, steamId);
        var manualId = await steamLibrary.ScalarAsync("SELECT Id FROM GameCopies WHERE ExternalId='103'");
        await steamLibrary.Store.SetGameCopyRetiredAsync(manualId, true);
        Check(await steamLibrary.Store.RetireImportedProviderCopiesAsync("Steam") == 2, "Se retiran las importaciones activas");
        await steamLibrary.Store.UpsertSteamGamesAsync(steamGames, steamId);
        Check((await steamLibrary.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).Count == 0, "Una sincronización automática no restaura importaciones retiradas");
        Check(await steamLibrary.Store.RestoreRemovedImportsAsync("Steam", steamId) == 2, "La reconexión restaura las importaciones retiradas");
        Check((await steamLibrary.Store.GetGamesAsync("", "Todos", "Todas las colecciones")).Count == 2
            && await steamLibrary.ScalarAsync("SELECT IsRetired FROM GameCopies WHERE ExternalId='103'") == 1,
            "Los juegos reaparecen y las retiradas individuales se conservan");
        await steamLibrary.Store.RetireImportedProviderCopiesAsync("Steam");
        await steamLibrary.SqlAsync("DROP TABLE RemovedImportCopies;"); // Simulate a bulk removal made by an older version.
        Check(await steamLibrary.Store.RestoreRemovedImportsAsync("Steam", steamId) == 2
            && await steamLibrary.ScalarAsync("SELECT IsRetired FROM GameCopies WHERE ExternalId='103'") == 1,
            "Se recuperan importaciones retiradas por versiones anteriores");

        using var epicLibrary = new TemporaryLibrary();
        await epicLibrary.Store.InitializeAsync();
        await new LauncherLess.Desktop.Services.Epic.EpicSessionStore(epicLibrary.Store).SaveAsync(TestSession("epic-account"));
        var epicItem = new EpicLibraryItem("ns", "catalog", "app", "PUBLIC", null);
        var epicSnapshot = new EpicLibrarySnapshot("epic-account", [epicItem], [new EpicOwnedGame(epicItem, "Epic game", null)], new([], true), 0, 0);
        await epicLibrary.Store.ApplyEpicSnapshotAsync(epicSnapshot);
        Check(await epicLibrary.Store.RetireImportedProviderCopiesAsync("Epic") == 1, "Se retira una importación de Epic");
        await epicLibrary.Store.ApplyEpicSnapshotAsync(epicSnapshot);
        Check(await epicLibrary.Store.RestoreRemovedImportsAsync("Epic", "other-account") == 0, "No se restauran juegos de otra cuenta Epic");
        Check(await epicLibrary.Store.RestoreRemovedImportsAsync("Epic", "epic-account") == 1
            && (await epicLibrary.Store.GetGamesAsync("", "all", "Todas las colecciones")).Count == 1,
            "La reconexión de Epic recupera los juegos de la cuenta");

        var rockstarExe = Path.Combine(library.Root, "RDR2.exe"); await File.WriteAllTextAsync(rockstarExe, "fixture");
        var rockstar = InstalledLauncherScanner.ParseRockstar("Red Dead Redemption 2", library.Root, "\"C:\\Rockstar\\Launcher.exe\" -uninstall=rdr2");
        Check(rockstar is { Store: "Rockstar", ExternalId: "rdr2" } && rockstar.LaunchTarget == rockstarExe, "Rockstar valida la identidad de desinstalación y el ejecutable instalado");
        Check(InstalledLauncherScanner.ParseRockstar("Invalid", library.Root, "\"C:\\Rockstar\\Launcher.exe\" -uninstall=unknown") is null, "Rockstar rechaza identificadores desconocidos");
    }

    private static async Task RejectAccountAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidOperationException) { Check(true, "La biblioteca inválida se rechaza sin importar un vacío"); return; }
        throw new Exception("Una biblioteca inválida no se rechazó");
    }
}
