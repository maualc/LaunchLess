using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.AccountLibraries;
using LauncherLess.Desktop.Services;
using System.IO;
using System.Net;
using System.Net.Http;

internal static partial class Program
{
    private static async Task RunAccountLibraryChecksAsync()
    {
        var attempt = NileAuthentication.CreateAttempt();
        var loginQuery = System.Web.HttpUtility.ParseQueryString(attempt.LoginUri.Query);
        Check(attempt.LoginUri.Host == "amazon.com" && loginQuery["openid.oa2.code_challenge_method"] == "S256"
            && loginQuery["openid.oa2.code_challenge"]?.Length == 43, "Amazon usa PKCE con una tentativa aislada");
        Check(NileAuthentication.TryReadAuthorizationCode(new Uri("https://www.amazon.com/?openid.oa2.authorization_code=synthetic-code"), out var authCode)
            && authCode == "synthetic-code", "Se captura la respuesta Amazon esperada");
        Check(!NileAuthentication.TryReadAuthorizationCode(new Uri("https://amazon.com.attacker.invalid/?openid.oa2.authorization_code=bad"), out _)
            && !NileAuthentication.TryReadAuthorizationCode(new Uri("https://www.amazon.com/?openid.oa2.authorization_code=a&openid.oa2.authorization_code=b"), out _),
            "Se rechazan retornos Amazon falsos y códigos duplicados");
        using (var amazonHttp = new HttpClient(new FakeHandler((request, _) =>
        {
            Check(request.RequestUri!.AbsoluteUri == "https://api.amazon.com/auth/register" && request.Method == HttpMethod.Post,
                "El código Amazon se envía en el cuerpo HTTPS al servicio oficial");
            var body = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var serial = body.RootElement.GetProperty("registration_data").GetProperty("device_serial").GetString();
            return Json(System.Text.Json.JsonSerializer.Serialize(new { response = new { success = new {
                extensions = new { customer_info = new { user_id = "amazon-account", given_name = "Test" }, device_info = new { device_serial_number = serial } },
                tokens = new { bearer = new { access_token = "synthetic-access", refresh_token = "synthetic-refresh" } }
            } } }));
        })))
        {
            var registration = await new NileAuthentication(amazonHttp).RegisterAsync(attempt, authCode);
            Check(registration.AccountId == "amazon-account" && registration.DisplayName == "Test"
                && !registration.ToString()!.Contains("synthetic", StringComparison.Ordinal),
                "Se verifica identidad de Amazon sin exponer tokens en la representación del resultado");
            var protectedArchive = NileProfileArchive.CreateProtectedCandidate(registration);
            Check(!System.Text.Encoding.UTF8.GetString(protectedArchive).Contains("synthetic-refresh", StringComparison.Ordinal),
                "El perfil candidato de Nile está protegido antes de persistirse");
            var plainArchive = System.Security.Cryptography.ProtectedData.Unprotect(protectedArchive,
                System.Text.Encoding.UTF8.GetBytes("LauncherLess/DownloadEngineProfile/v1"), System.Security.Cryptography.DataProtectionScope.CurrentUser);
            using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(plainArchive));
            using var userEntry = archive.GetEntry("nile/current_user.json")!.Open();
            using var user = System.Text.Json.JsonDocument.Parse(userEntry);
            Check(user.RootElement.GetProperty("user_id").GetString() == "amazon-account"
                && archive.Entries.Count == 2 && archive.Entries.Any(entry => entry.FullName.EndsWith(".enc", StringComparison.Ordinal)),
                "El perfil candidato contiene la identidad y el archivo cifrado esperados por Nile");
            using var encryptedEntry = archive.Entries.Single(entry => entry.FullName.EndsWith(".enc", StringComparison.Ordinal)).Open();
            using var encryptedBuffer = new MemoryStream();
            encryptedEntry.CopyTo(encryptedBuffer);
            var encrypted = encryptedBuffer.ToArray();
            var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("amazon-account"));
            using var aes = System.Security.Cryptography.Aes.Create();
            aes.Key = key;
            var iv = aes.DecryptEcb(encrypted.AsSpan(0, 16), System.Security.Cryptography.PaddingMode.None);
            var decrypted = aes.DecryptCbc(encrypted.AsSpan(16), iv, System.Security.Cryptography.PaddingMode.PKCS7);
            using var profileJson = System.Text.Json.JsonDocument.Parse(decrypted);
            Check(profileJson.RootElement.GetProperty("tokens").GetProperty("bearer").GetProperty("refresh_token").GetString() == "synthetic-refresh",
                "El perfil usa el formato AES compatible con Nile");
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(decrypted);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(plainArchive);
        }
        using (var badAmazonHttp = new HttpClient(new FakeHandler((_, _) => Json("""{"response":{"success":{"extensions":{"customer_info":{"user_id":"another","given_name":"Test"},"device_info":{"device_serial_number":"wrong"}},"tokens":{"bearer":{"access_token":"private-access","refresh_token":"private-refresh"}}}}}"""))))
        {
            try { await new NileAuthentication(badAmazonHttp).RegisterAsync(attempt, authCode); throw new Exception("Se aceptó otra identidad de dispositivo"); }
            catch (InvalidOperationException error)
            {
                Check(!error.Message.Contains("private-", StringComparison.Ordinal), "Se rechaza otra sesión sin exponer credenciales");
            }
        }
        var amazon = NileLibraryParser.Parse("""[{"product":{"id":"product-1","title":"Amazon game"}}]""");
        Check(amazon.Count == 1 && amazon[0].ProductId == "product-1" && amazon[0].Title == "Amazon game",
            "Nile conserva la identidad y el título del producto");
        var amazonArt = NileLibraryParser.Parse("""[{"product":{"id":"product-1","title":"Amazon game","productDetail":{"details":{"backgroundUrl2":"http://invalid.test/art"},"iconUrl":"https://images.example.test/art.png"}}}]""");
        Check(amazonArt.Single().CoverUrl == "https://images.example.test/art.png", "La portada Amazon usa una alternativa HTTPS válida");
        Check(NileLibraryParser.Parse("[]").Count == 0, "Nile admite una biblioteca vacía explícita");
        using (var amazonLibrary = new TemporaryLibrary())
        {
            await amazonLibrary.Store.InitializeAsync();
            var snapshot = new AccountLibrarySnapshot("Amazon", "account-1", "Amazon user", [new("game-1", "Amazon game", "nile://launch/game-1")]);
            await amazonLibrary.Store.ApplyAmazonAccountLibraryAsync(snapshot, [1, 2, 3]);
            Check(await amazonLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Amazon' AND ExternalId='game-1'") == 1
                && await amazonLibrary.Store.GetDownloadEngineProfileAccountIdAsync("Nile") == "account-1",
                "La biblioteca Amazon y el perfil se activan para la misma cuenta");
            await amazonLibrary.Store.ApplyAmazonAccountLibraryAsync(snapshot, [4, 5, 6]);
            Check(await amazonLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Amazon'") == 1,
                "La sincronización repetida de Amazon no duplica copias");
            Check(await amazonLibrary.Store.RetireImportedProviderCopiesAsync("Amazon") == 1
                && await amazonLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Amazon' AND IsRetired=1") == 1,
                "Amazon permite retirar importaciones conservando la ficha y el historial");
            await amazonLibrary.Store.ApplyAmazonAccountLibraryIfUnchangedAsync(snapshot, [4, 5, 6], [4, 5, 6], restoreRemoved: false);
            Check(await amazonLibrary.ScalarAsync("SELECT IsRetired FROM GameCopies WHERE Store='Amazon'") == 1,
                "La sincronización automática Amazon respeta las importaciones retiradas por el usuario");
            await amazonLibrary.Store.ApplyAmazonAccountLibraryAsync(snapshot, [4, 5, 6]);
            Check(await amazonLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Amazon' AND IsRetired=0") == 1
                && await amazonLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Amazon'") == 1,
                "Volver a conectar Amazon restaura la importación retirada sin duplicarla");
            try
            {
                await amazonLibrary.Store.ApplyAmazonAccountLibraryIfUnchangedAsync(snapshot with { AccountId = "account-2" }, [7], [1, 2, 3]);
                throw new Exception("Se sobrescribió un perfil Amazon actualizado durante la sincronización");
            }
            catch (InvalidOperationException)
            {
                Check(await amazonLibrary.Store.GetDownloadEngineProfileAccountIdAsync("Nile") == "account-1",
                    "Un perfil Amazon modificado durante la sincronización no se sobrescribe");
            }
            try
            {
                await amazonLibrary.Store.ApplyAmazonAccountLibraryAsync(snapshot with { AccountId = "account-2", Games = [new("", "Invalid", "nile://launch/invalid")] }, [7]);
                throw new Exception("Se aceptó una biblioteca Amazon inválida");
            }
            catch (InvalidOperationException)
            {
                Check(await amazonLibrary.Store.GetDownloadEngineProfileAccountIdAsync("Nile") == "account-1",
                    "Una biblioteca inválida conserva el perfil de la cuenta anterior");
            }
        }
        foreach (var invalid in new[] { "", "{}", "[{}]", "[{\"product\":{\"id\":\"1\"}}]", "[{\"product\":{\"id\":\"../unsafe\",\"title\":\"A\"}}]", "[{\"product\":{\"id\":\"1\",\"title\":\"A\"}},{\"product\":{\"id\":\"1\",\"title\":\"B\"}}]" })
        {
            try { NileLibraryParser.Parse(invalid); throw new Exception("Se aceptó una biblioteca Nile incompleta"); }
            catch (InvalidOperationException) { Check(true, "Nile rechaza una biblioteca inválida"); }
        }
        using var gogHandler = new FakeHandler((request, _) =>
        {
            var url = request.RequestUri!;
            if (url.Host == "menu.gog.com") return Json("""{"isLoggedIn":true,"userId":"42","username":"Test"}""");
            if (url.AbsolutePath.Contains("/stats")) return Json("""{"pages":1,"_embedded":{"items":[{"game":{"id":1},"stats":{"42":{"playtime":60,"lastSession":"2026-10-28T10:00:00Z"},"99":{"playtime":99999}}}]}}""");
            return url.Query.Contains("page=1")
                ? Json("""{"totalPages":2,"products":[{"id":1,"title":"Shared game","image":"//images.gog.com/cover.jpg"}]}""")
                : Json("""{"totalPages":2,"products":[{"id":2,"title":"Other game","image":"//images-1.gog-statics.com/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}""");
        });
        using var gogHttp = new HttpClient(gogHandler);
        var gog = await new AccountLibraryClient(gogHttp).ReadGogAsync(default);
        Check(gog.Games.Count == 2 && gog.Games[0].PlaytimeSeconds == 3600 && gog.Games[1].PlaytimeSeconds is null, "GOG pagina toda la biblioteca y convierte minutos de la cuenta correcta");
        Check(gog.Games[0].CoverUrl == "https://images.gog.com/cover.jpg" && gog.Games[1].CoverUrl is null, "GOG conserva portadas HTTPS válidas y descarta enlaces sin extensión");
        using var deniedHttp = new HttpClient(new FakeHandler((_, _) => Json("""{"isLoggedIn":false}""")));
        await RejectAccountAsync(() => new AccountLibraryClient(deniedHttp).ReadGogAsync(default));
        using var partialHttp = new HttpClient(new FakeHandler((request, _) => request.RequestUri!.Host == "menu.gog.com"
            ? Json("""{"isLoggedIn":true,"userId":"42","username":"Test"}""") : Json("""{"products":[]}""")));
        await RejectAccountAsync(() => new AccountLibraryClient(partialHttp).ReadGogAsync(default));

        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        using var eaLibrary = new TemporaryLibrary(); await eaLibrary.Store.InitializeAsync();
        var eaRoot = Path.Combine(eaLibrary.Root, "EA Game"); Directory.CreateDirectory(eaRoot);
        var eaExe = Path.Combine(eaRoot, "Game.exe"); await File.WriteAllTextAsync(eaExe, "fixture");
        var eaIcon = Path.Combine(eaRoot, "Game.ico"); await File.WriteAllTextAsync(eaIcon, "fixture");
        var eaEntry = new InstalledStoreScanner.InstalledApplicationEntry(
            "EA.Game.123", "Electronic Arts Inc.", "EA Test Game", eaRoot, "uninstall.exe", $"\"{eaExe}\",0");
        var eaImport = EaInstalledGameScanner.Parse(eaEntry);
        Check(eaImport is { Store: "EA", ExternalId: "ea:EA.Game.123", Name: "EA Test Game" } && eaImport.LaunchTarget == eaExe,
            "EA usa la identidad de desinstalación y solo acepta un ejecutable dentro de la instalación");
        Check(EaInstalledGameScanner.Parse(new InstalledStoreScanner.InstalledApplicationEntry(
            "EA.app", "Electronic Arts", "EA app", eaRoot, "", $"\"{eaExe}\",0")) is null
            && EaInstalledGameScanner.Parse(new InstalledStoreScanner.InstalledApplicationEntry(
                "EA.Game.bad", "Electronic Arts", "Bad game", eaRoot, "", "C:\\outside.exe")) is null,
            "EA no importa el cliente ni ejecutables externos a la carpeta del juego");
        Check(EaInstalledGameScanner.Parse(eaEntry with { DisplayIcon = $"\"{eaIcon}\"" }) is null,
            "EA no trata un icono como ejecutable del juego");
        Check(EaInstalledGameScanner.Parse(eaEntry, InstalledStoreScanner.NormalizeInstallDirectories([eaRoot])) is null,
            "EA no atribuye a su tienda una carpeta ya detectada por Steam, Epic o GOG");
        var eaReport = await eaLibrary.Store.UpsertInstalledGamesAsync([eaImport!]);
        var eaRepeat = await eaLibrary.Store.UpsertInstalledGamesAsync([eaImport!]);
        Check(eaReport.AddedGames == 1 && eaRepeat.UpdatedCopies == 1
            && await eaLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='EA' AND ExternalId='ea:EA.Game.123'") == 1,
            "La detección repetida de instalaciones EA conserva una copia estable");
        using var ubiLibrary = new TemporaryLibrary(); await ubiLibrary.Store.InitializeAsync();
        var ubiRoot = Path.Combine(ubiLibrary.Root, "Ubisoft Game"); Directory.CreateDirectory(ubiRoot);
        var ubiClientRoot = Path.Combine(ubiLibrary.Root, "Ubisoft Client"); Directory.CreateDirectory(ubiClientRoot);
        var ubiClient = Path.Combine(ubiClientRoot, "upc.exe"); await File.WriteAllTextAsync(ubiClient, "fixture");
        var ubiExe = Path.Combine(ubiRoot, "TestGame.exe"); await File.WriteAllTextAsync(ubiExe, "fixture");
        var ubiEntry = new InstalledStoreScanner.InstalledApplicationEntry(
            "Uplay Install 42", "Ubisoft Entertainment", "Test Game", ubiRoot,
            $"\"{ubiClient}\" uplay://uninstall/42", $"\"{ubiExe}\"");
        var ubiImport = UbisoftInstalledGameScanner.Parse(ubiEntry);
        Check(ubiImport is { Store: "Ubisoft", ExternalId: "uplay:42", Name: "Test Game" } && ubiImport.LaunchTarget == ubiExe,
            "Ubisoft valida el id de desinstalación y limita el ejecutable a la carpeta registrada");
        Check(UbisoftInstalledGameScanner.Parse(ubiEntry with { UninstallString = $"\"{ubiClient}\" uplay://uninstall/43" }) is null
            && UbisoftInstalledGameScanner.Parse(ubiEntry with { Publisher = "Steam" }) is null
            && UbisoftInstalledGameScanner.Parse(ubiEntry with { DisplayIcon = "C:\\outside.exe" }) is null,
            "Ubisoft descarta ids discordantes, otros publicadores y ejecutables fuera de la instalación");
        Check(UbisoftInstalledGameScanner.Parse(ubiEntry, InstalledStoreScanner.NormalizeInstallDirectories([ubiRoot])) is null,
            "Ubisoft no atribuye a su cuenta una carpeta ya detectada por Steam, Epic o GOG");
        var ubiReport = await ubiLibrary.Store.UpsertInstalledGamesAsync([ubiImport!]);
        var ubiRepeat = await ubiLibrary.Store.UpsertInstalledGamesAsync([ubiImport!]);
        Check(ubiReport.AddedGames == 1 && ubiRepeat.UpdatedCopies == 1
            && await ubiLibrary.ScalarAsync("SELECT COUNT(*) FROM GameCopies WHERE Store='Ubisoft' AND ExternalId='uplay:42'") == 1,
            "La detección repetida de Ubisoft conserva una copia estable");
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
        var rockstarClientDirectory = Path.Combine(library.Root, "Rockstar Games", "Launcher"); Directory.CreateDirectory(rockstarClientDirectory);
        var rockstarClient = Path.Combine(rockstarClientDirectory, "Launcher.exe"); await File.WriteAllTextAsync(rockstarClient, "fixture");
        var rockstarCommand = $"\"{rockstarClient}\" -uninstall=rdr2";
        var rockstar = InstalledLauncherScanner.ParseRockstar("Red Dead Redemption 2", library.Root, rockstarCommand);
        Check(rockstar is { Store: "Rockstar", ExternalId: "rdr2" } && rockstar.LaunchTarget == rockstarExe, "Rockstar valida la identidad de desinstalación y el ejecutable instalado");
        var rockstarEntry = new InstalledStoreScanner.InstalledApplicationEntry("RDR2", "Rockstar Games", "Red Dead Redemption 2", library.Root, rockstarCommand, "");
        Check(InstalledLauncherScanner.ParseRockstar(rockstarEntry) is not null
            && InstalledLauncherScanner.ParseRockstar(rockstarEntry with { Publisher = "Steam" }) is null,
            "Rockstar requiere el publicador correcto antes de importar una copia local");
        Check(InstalledLauncherScanner.ParseRockstar("Invalid", library.Root, $"\"{rockstarClient}\" -uninstall=unknown") is null
            && InstalledLauncherScanner.ParseRockstar("Red Dead Redemption 2", library.Root, $"\"{Path.Combine(rockstarClientDirectory, "missing.exe")}\" -uninstall=rdr2") is null,
            "Rockstar rechaza identificadores desconocidos y desinstaladores que no existen");
        Check(InstalledLauncherScanner.ParseRockstar("Red Dead Redemption 2", library.Root, rockstarCommand, [library.Root]) is null,
            "Rockstar no crea una licencia local cuando la misma ruta pertenece a Steam o Epic");
    }

    private static async Task RejectAccountAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidOperationException) { Check(true, "La biblioteca inválida se rechaza sin importar un vacío"); return; }
        throw new Exception("Una biblioteca inválida no se rechazó");
    }
}
