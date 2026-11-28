using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunQuickWinsChecksAsync()
    {
        await CheckBacklogStatusesAndNotesAsync();
        await CheckExternalClientAutoCloseAsync();
        await CheckHowLongToBeatAsync();
        await CheckSteamGridDbAsync();
        await CheckAppUpdaterAsync();
    }

    private static async Task CheckBacklogStatusesAndNotesAsync()
    {
        using var library = new TemporaryLibrary();
        await library.SqlAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "v2.sql")));
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Hades','Steam','steam://rungameid/1145360','2026-01-01T00:00:00Z'),
              (2,'Hollow Knight','GOG','C:\Games\HK\hk.exe','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES
              (1,1,'Steam','1145360','steam://rungameid/1145360',3600),
              (2,2,'GOG','123','C:\Games\HK\hk.exe',7200);
            """);
        await library.Store.InitializeAsync();

        Check(await library.ScalarAsync("PRAGMA user_version;") == DatabaseMigrations.CurrentVersion,
            "La migración v34 actualiza el esquema correctamente");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='GameHowLongToBeat';") == 1,
            "La migración v34 crea la tabla GameHowLongToBeat");

        // Backlog statuses
        await library.Store.SetGameCompletionStatusAsync(1, GameCompletionStatus.Playing);
        await library.Store.SetGameCompletionStatusAsync(2, GameCompletionStatus.Beaten);
        var games = await library.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        Check(games.Single(g => g.Id == 1).CompletionStatus == GameCompletionStatus.Playing,
            "El estado Jugando se persiste y se lee al cargar la biblioteca");
        Check(games.Single(g => g.Id == 2).CompletionStatus == GameCompletionStatus.Beaten,
            "El estado Completado se persiste y se lee al cargar la biblioteca");
        var counts = await library.Store.GetCompletionStatusCountsAsync();
        Check(counts[GameCompletionStatus.Playing] == 1 && counts[GameCompletionStatus.Beaten] == 1,
            "El recuento de estados de backlog refleja la biblioteca del perfil activo");
        Check(GameCompletionStatus.Normalize("invalid-value") == GameCompletionStatus.None,
            "Un estado de backlog desconocido se normaliza de forma segura a None");

        // Per-game notes
        var emptyNote = await library.Store.GetGameNoteAsync(1);
        Check(!emptyNote.HasContent && emptyNote.UpdatedAtUtc is null,
            "Un juego sin notas devuelve contenido vacío sin fecha");
        var savedNote = await library.Store.SaveGameNoteAsync(1, "[ ] Derrotar a Hades\n[x] Desbloquear aspecto");
        Check(savedNote.HasContent && savedNote.UpdatedAtUtc is not null,
            "Guardar una nota registra contenido y fecha");
        var reloadedNote = await library.Store.GetGameNoteAsync(1);
        Check(reloadedNote.Content == savedNote.Content,
            "La nota personal se recupera íntegra desde SQLite");

        var noteOversizeRejected = false;
        try { await library.Store.SaveGameNoteAsync(1, new string('x', GameNote.MaximumLength + 1)); }
        catch (ArgumentException) { noteOversizeRejected = true; }
        Check(noteOversizeRejected, "Las notas rechazan contenidos que superan el límite de 64 KB");

        // SteamGridDb source allowed in GameMetadataMedia
        var syntheticPng = Path.Combine(library.Root, "sgdb.png");
        await File.WriteAllBytesAsync(syntheticPng, [137, 80, 78, 71]);
        var escaped = syntheticPng.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES(1,'Cover','{escaped}','SteamGridDb',0,'2026-01-01T00:00:00Z');");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM GameMetadataMedia WHERE GameId=1 AND Source='SteamGridDb';") == 1,
            "GameMetadataMedia acepta el origen SteamGridDb tras la migración v34");

        // ViewModel backlog filtering & note roundtrip
        var launcher = new GameLaunchService(library.Store);
        using var steamHttp = new HttpClient();
        var steam = new SteamIntegrationService(library.Store, new SteamWebApiClient(steamHttp));
        var vm = new LaunchLess.Desktop.ViewModels.MainViewModel(library.Store, launcher, steam, new SteamCredentialStore(library.Store), library.DatabasePath);
        try
        {
            await vm.RefreshAsync();
            vm.SelectedFilter = LaunchLess.Desktop.ViewModels.MainViewModel.CompletionStatusFilterPrefix + GameCompletionStatus.Playing;
            await vm.RefreshAsync();
            Check(vm.Games.Count == 1 && vm.Games[0].Id == 1,
                "El filtro de biblioteca por estado de backlog muestra solo los juegos en ese estado");
            vm.SelectedFilter = "all";
            await vm.RefreshAsync();
            Check(vm.Games.Count == 2, "Volver al filtro Todos restaura la biblioteca completa");
        }
        finally { vm.Dispose(); }
    }

    private static async Task CheckExternalClientAutoCloseAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var launcher = new GameLaunchService(library.Store);
        using var autoClose = new ExternalClientAutoCloseService(library.Store, launcher);

        var defaults = await autoClose.LoadSettingsAsync();
        Check(!defaults.Enabled && defaults.DelaySeconds == 15 && defaults.OnlyIfStartedByLaunchLess
            && defaults.EnabledStores.Contains("Epic") && !defaults.EnabledStores.Contains("Steam"),
            "El auto-cierre de clientes empieza desactivado con retardo seguro de 15 s");

        await autoClose.SaveSettingsAsync(new ExternalClientAutoCloseSettings(
            Enabled: true,
            DelaySeconds: 0,
            OnlyIfStartedByLaunchLess: true,
            EnabledStores: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Epic", "EA" }));

        var closedStores = new List<string>();
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        autoClose.IsStoreClientRunning = store => running.Contains(store);
        autoClose.DelayAsync = (_, _) => Task.CompletedTask;
        autoClose.CloseStoreClientAsync = (store, _) =>
        {
            closedStores.Add(store);
            running.Remove(store);
            return Task.FromResult(true);
        };

        var epicCopy = new GameCopy(10, 1, "Epic", "epic-1", "com.epicgames.launcher://apps/a", "", "", 0, null);
        // Case 1: Epic was NOT running before launch -> LaunchLess opens it -> should auto-close on Ended.
        autoClose.NoteLaunchStarting("launch-1", epicCopy);
        running.Add("Epic");
        await autoClose.HandleLaunchChangedAsync(new GameLaunchSnapshot("launch-1", 1, 10, "p1", "Game", GameLaunchState.Ended, DateTimeOffset.UtcNow));
        Check(closedStores.SequenceEqual(["Epic"]),
            "El auto-cierre cierra un cliente abierto por LaunchLess al finalizar la sesión");

        // Case 2: EA was ALREADY running before launch -> OnlyIfStartedByLaunchLess=true -> must NOT close.
        closedStores.Clear();
        running.Add("EA");
        var eaCopy = new GameCopy(11, 2, "EA", "ea-1", "origin2://game/launch", "", "", 0, null);
        autoClose.NoteLaunchStarting("launch-2", eaCopy);
        await autoClose.HandleLaunchChangedAsync(new GameLaunchSnapshot("launch-2", 2, 11, "p1", "Game 2", GameLaunchState.Ended, DateTimeOffset.UtcNow));
        Check(closedStores.Count == 0,
            "No cierra clientes que ya estaban abiertos antes de iniciar el juego");

        // Case 3: Managed Legendary install must never trigger official Epic client closure.
        var managedEpicCopy = epicCopy with { InstallBackend = "Legendary" };
        autoClose.NoteLaunchStarting("launch-3", managedEpicCopy);
        running.Add("Epic");
        await autoClose.HandleLaunchChangedAsync(new GameLaunchSnapshot("launch-3", 1, 10, "p1", "Game", GameLaunchState.Ended, DateTimeOffset.UtcNow));
        Check(closedStores.Count == 0,
            "Las instalaciones gestionadas por LaunchLess no cierran clientes externos");
    }

    private static async Task CheckHowLongToBeatAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Celeste','Steam','steam://rungameid/504230','2026-01-01T00:00:00Z');");

        var requests = 0;
        var handler = new StubHttpHandler(req =>
        {
            requests++;
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/search/site/init")
                return QuickWinJsonResponse("""{"token":"test-token"}""");
            if (req.Method != HttpMethod.Post || req.RequestUri!.AbsolutePath != "/api/search/site"
                || !req.Headers.TryGetValues("x-auth-token", out var tokens) || !tokens.SequenceEqual(["test-token"]))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return QuickWinJsonResponse("""
                {
                  "data": [
                    { "game_id": 42818, "game_name": "Celeste", "comp_main": 28800, "comp_plus": 43200, "comp_100": 144000 },
                    { "game_id": 99999, "game_name": "Celeste Classic", "comp_main": 1800, "comp_plus": 2400, "comp_100": 3600 }
                  ]
                }
                """);
        });

        using var http = new HttpClient(handler);
        using var hltb = new HowLongToBeatService(library.Store, http);
        var fetched = await hltb.GetOrFetchAsync(1, "Celeste");
        Check(fetched is not null && fetched.HltbGameId == "42818" && fetched.MainStoryMinutes == 480
            && fetched.MainExtraMinutes == 720 && fetched.CompletionistMinutes == 2400,
            "HowLongToBeat elige la mejor coincidencia y convierte segundos a minutos");

        var requestsBeforeCache = requests;
        var cached = await hltb.GetOrFetchAsync(1, "Celeste", forceRefresh: false);
        Check(cached is not null && cached.MainStoryMinutes == 480 && requests == requestsBeforeCache,
            "HowLongToBeat reutiliza la caché local en SQLite sin repetir peticiones HTTP");
    }

    private static async Task CheckSteamGridDbAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var credentials = new SteamGridDbCredentialStore(library.Store);
        Check(!await credentials.HasKeyAsync(), "SteamGridDB inicia sin clave API configurada");

        await credentials.SaveAsync("sgdb_secret_key_1234567890");
        Check(await credentials.HasKeyAsync() && await credentials.GetKeyAsync() == "sgdb_secret_key_1234567890",
            "La clave API de SteamGridDB se protege y recupera mediante DPAPI");
        var rawStored = await library.Store.GetPreferenceAsync("metadata.steamgriddb.apiKey.protected");
        Check(rawStored is not null && !rawStored.Contains("sgdb_secret_key", StringComparison.Ordinal),
            "La clave API de SteamGridDB nunca se guarda en texto plano en SQLite");

        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/api/v2/search/autocomplete/", StringComparison.Ordinal))
                return QuickWinJsonResponse("""{"success":true,"data":[{"id":5254,"name":"Hades","release_date":1600300800,"verified":true}]}""");
            if (req.RequestUri.AbsolutePath.StartsWith("/api/v2/grids/game/5254", StringComparison.Ordinal))
                return QuickWinJsonResponse("""
                    {"success":true,"data":[
                      {"id":101,"url":"https://cdn2.steamgriddb.com/grid/abc.png","thumb":"https://cdn2.steamgriddb.com/thumb/abc.jpg","width":600,"height":900,"style":"alternate","author":{"name":"artist"}},
                      {"id":102,"url":"https://cdn2.steamgriddb.com/grid/ignored.webp","thumb":"https://cdn2.steamgriddb.com/thumb/ignored.webp","width":600,"height":900,"style":"alternate","author":{"name":"artist"}}
                    ]}
                    """);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var sgdb = new SteamGridDbService(credentials, http);
        var games = await sgdb.SearchGamesAsync("Hades");
        Check(games.Count == 1 && games[0].Id == 5254 && games[0].ReleaseYear == 2020,
            "SteamGridDB interpreta correctamente la búsqueda de juegos");
        var assets = await sgdb.GetAssetsAsync(5254, MetadataImageRole.Cover);
        Check(assets.Count == 1 && assets[0].Id == 101 && assets[0].Url.EndsWith(".png", StringComparison.Ordinal),
            "SteamGridDB filtra activos incompatibles y conserva imágenes PNG/JPG válidas");
    }

    private static async Task CheckAppUpdaterAsync()
    {
        Check(AppUpdateService.CompareVersions("0.15.7", "0.15.6") > 0,
            "El comparador de versiones detecta una versión patch superior");
        Check(AppUpdateService.CompareVersions("0.15.6", "0.15.6-beta1") > 0,
            "Una versión estable se considera más reciente que su beta");
        Check(AppUpdateService.CompareVersions("v1.0.0", "0.15.6") > 0,
            "El comparador ignora el prefijo v de GitHub");
        Check(AppUpdateService.IsAllowedDownloadUri("https://github.com/maualc/LaunchLess/releases/download/v0.16.0/LaunchLess-Setup-0.16.0.exe")
            && AppUpdateService.IsAllowedDownloadUri("https://objects.githubusercontent.com/file.exe")
            && !AppUpdateService.IsAllowedDownloadUri("https://evil.example.com/LaunchLess-Setup-0.16.0.exe")
            && !AppUpdateService.IsAllowedDownloadUri("http://github.com/maualc/LaunchLess/releases/download/v0.16.0/setup.exe"),
            "El actualizador solo permite descargas HTTPS desde servidores oficiales de GitHub");

        var fakePe = Encoding.ASCII.GetBytes("MZ_SYNTHETIC_INSTALLER_PAYLOAD_FOR_TEST");
        var fakeSha = Convert.ToHexString(SHA256.HashData(fakePe)).ToLowerInvariant();
        var releaseJson = $$"""
            {
              "tag_name": "v0.16.0",
              "name": "LaunchLess 0.16.0",
              "body": "Notas de prueba",
              "html_url": "https://github.com/maualc/LaunchLess/releases/tag/v0.16.0",
              "published_at": "2026-11-28T12:00:00Z",
              "assets": [
                {
                  "name": "LaunchLess-Setup-0.16.0.exe",
                  "browser_download_url": "https://github.com/maualc/LaunchLess/releases/download/v0.16.0/LaunchLess-Setup-0.16.0.exe",
                  "size": {{fakePe.Length}},
                  "digest": "sha256:{{fakeSha}}"
                }
              ]
            }
            """;

        using var library = new TemporaryLibrary();
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                return QuickWinJsonResponse(releaseJson);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakePe) };
        });

        using var http = new HttpClient(handler);
        using var updater = new AppUpdateService(library.Root, http);
        var check = await updater.CheckForUpdatesAsync("0.15.6");
        Check(check.UpdateAvailable && check.LatestRelease is { Version: "0.16.0", InstallerFileName: "LaunchLess-Setup-0.16.0.exe" },
            "El comprobador detecta una nueva versión con instalador desde GitHub Releases");

        var downloaded = await updater.DownloadInstallerAsync(check.LatestRelease!);
        Check(File.Exists(downloaded) && new FileInfo(downloaded).Length == fakePe.Length,
            "La descarga verifica la cabecera PE y el hash SHA-256 antes de publicar el instalador");

        var badHashRejected = false;
        try { await updater.DownloadInstallerAsync(check.LatestRelease! with { ExpectedSha256 = new string('0', 64) }); }
        catch (InvalidDataException) { badHashRejected = true; }
        Check(badHashRejected, "Un instalador con SHA-256 incorrecto es rechazado");

        using var notFoundHttp = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var notFoundUpdater = new AppUpdateService(library.Root, notFoundHttp);
        var noReleaseCheck = await notFoundUpdater.CheckForUpdatesAsync("0.15.6");
        Check(!noReleaseCheck.UpdateAvailable && noReleaseCheck.LatestRelease is null,
            "GitHub Releases 404 sin versiones publicadas se interpreta como sin actualizaciones en lugar de fallar");

        using var listFallbackHttp = new HttpClient(new StubHttpHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : QuickWinJsonResponse($"[{releaseJson}]")));
        using var listFallbackUpdater = new AppUpdateService(library.Root, listFallbackHttp);
        var fallbackCheck = await listFallbackUpdater.CheckForUpdatesAsync("0.15.6");
        Check(fallbackCheck.UpdateAvailable && fallbackCheck.LatestRelease is { Version: "0.16.0" },
            "Si /releases/latest devuelve 404, el comprobador consulta la lista de releases como respaldo");
    }

    private static HttpResponseMessage QuickWinJsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
