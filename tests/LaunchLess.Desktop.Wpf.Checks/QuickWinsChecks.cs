using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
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
        await CheckAppUpdaterAsync();
        CheckDiagnosticsLogAndInteractiveNotifications();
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

        // Case 3b: Overlapping or back-to-back launches on a client started by LaunchLess must still auto-close once the last game exits.
        closedStores.Clear();
        running.Remove("Epic");
        var epicCopyTwo = new GameCopy(12, 3, "Epic", "epic-2", "com.epicgames.launcher://apps/b", "", "", 0, null);
        autoClose.NoteLaunchStarting("launch-overlap-1", epicCopy);
        running.Add("Epic");
        autoClose.NoteLaunchStarting("launch-overlap-2", epicCopyTwo);
        await autoClose.HandleLaunchChangedAsync(new GameLaunchSnapshot("launch-overlap-1", 1, 10, "p1", "Game", GameLaunchState.Ended, DateTimeOffset.UtcNow));
        Check(closedStores.Count == 0,
            "No cierra el cliente mientras queda otro juego de esa tienda ejecutándose");
        await autoClose.HandleLaunchChangedAsync(new GameLaunchSnapshot("launch-overlap-2", 3, 12, "p1", "Game 3", GameLaunchState.Ended, DateTimeOffset.UtcNow));
        Check(closedStores.SequenceEqual(["Epic"]),
            "Tras cerrar el segundo juego solapado, auto-cierre conserva la propiedad y cierra el cliente que inició LaunchLess");

        // Case 4: Verify store shutdown plans follow reliable full-close rules.
        Check(ExternalClientAutoCloseService.TryGetShutdownPlan("Steam", out var steamPlan)
            && steamPlan.GracefulShutdownArguments == "-shutdown"
            && steamPlan.GracefulWaitMs >= 8000
            && steamPlan.TerminationProcesses.Any(rule => rule.ProcessName == "steam" && rule.KillTree)
            && steamPlan.TerminationProcesses.Any(rule => rule.ProcessName == "steamwebhelper"),
            "Steam usa -shutdown con espera real y respaldo de cierre completo de árbol y helpers");

        Check(ExternalClientAutoCloseService.TryGetShutdownPlan("GOG", out var gogPlan)
            && gogPlan.GracefulShutdownArguments == "/command=shutdown"
            && gogPlan.TerminationProcesses.Any(rule => rule.ProcessName == "GalaxyClient" && rule.KillTree),
            "GOG Galaxy usa /command=shutdown con respaldo de cierre completo");

        Check(ExternalClientAutoCloseService.TryGetShutdownPlan("EA", out var eaPlan)
            && eaPlan.DetectionProcesses.All(rule => !rule.ProcessName.Equals("EABackgroundService", StringComparison.OrdinalIgnoreCase))
            && eaPlan.TerminationProcesses.Any(rule => rule.ProcessName == "EADesktop" && rule.KillTree),
            "EA app excluye EABackgroundService de la detección previa y cierra el árbol de EADesktop");

        Check(ExternalClientAutoCloseService.TryGetShutdownPlan("BattleNet", out var bnetPlan)
            && bnetPlan.TerminationProcesses.Single(rule => rule.ProcessName == "Agent").RequiredPathFragments is { Length: > 0 } bnetFragments
            && ExternalClientAutoCloseService.MatchesRequiredPath(@"C:\ProgramData\Battle.net\Agent\Agent.exe", bnetFragments)
            && !ExternalClientAutoCloseService.MatchesRequiredPath(@"C:\Tools\Agent.exe", bnetFragments),
            "Battle.net solo cierra Agent.exe cuando pertenece a Battle.net o Blizzard");

        Check(ExternalClientAutoCloseService.TryGetShutdownPlan("Rockstar", out var rockstarPlan)
            && rockstarPlan.DetectionProcesses.Single(rule => rule.ProcessName == "Launcher").RequiredPathFragments is { Length: > 0 } rockstarFragments
            && ExternalClientAutoCloseService.MatchesRequiredPath(@"C:\Program Files\Rockstar Games\Launcher\Launcher.exe", rockstarFragments)
            && !ExternalClientAutoCloseService.MatchesRequiredPath(@"C:\OtherGame\Launcher.exe", rockstarFragments),
            "Rockstar filtra Launcher.exe por ruta para evitar falsos positivos con otros lanzadores");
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

        // Ensure a preferred LaunchLess-Setup-*.exe asset without digest does not inherit an earlier .exe asset's digest.
        var multiAssetJson = """
            {
              "tag_name": "v0.16.1",
              "name": "LaunchLess 0.16.1",
              "body": "",
              "html_url": "https://github.com/maualc/LaunchLess/releases/tag/v0.16.1",
              "assets": [
                {
                  "name": "helper-tool.exe",
                  "browser_download_url": "https://github.com/maualc/LaunchLess/releases/download/v0.16.1/helper-tool.exe",
                  "size": 123,
                  "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                },
                {
                  "name": "LaunchLess-Setup-0.16.1.exe",
                  "browser_download_url": "https://github.com/maualc/LaunchLess/releases/download/v0.16.1/LaunchLess-Setup-0.16.1.exe",
                  "size": 456
                }
              ]
            }
            """;
        using var multiAssetHttp = new HttpClient(new StubHttpHandler(_ => QuickWinJsonResponse(multiAssetJson)));
        using var multiAssetUpdater = new AppUpdateService(library.Root, multiAssetHttp);
        var multiAssetCheck = await multiAssetUpdater.CheckForUpdatesAsync("0.15.6");
        Check(multiAssetCheck.LatestRelease is { InstallerFileName: "LaunchLess-Setup-0.16.1.exe", ExpectedSha256: null },
            "Elegir LaunchLess-Setup-*.exe reinicia el SHA-256 si el activo preferido no publica digest");
    }

    private static void CheckDiagnosticsLogAndInteractiveNotifications()
    {
        AppDiagnosticsLog.Clear();
        var raw = "Authorization: Bearer eyJhbGciOi.secret123 rm_v1 t=ubi-remember-secret Ubi_v1 t=ubi-ticket-secret api_key=MYSECRETKEY \"refresh_token\":\"ref-999\" C:\\Users\\ExampleUser\\AppData\\Local\\LaunchLess";
        var sanitized = AppDiagnosticsLog.Sanitize(raw);
        Check(!sanitized.Contains("eyJhbGciOi", StringComparison.Ordinal)
            && !sanitized.Contains("ubi-remember-secret", StringComparison.Ordinal)
            && !sanitized.Contains("ubi-ticket-secret", StringComparison.Ordinal)
            && !sanitized.Contains("MYSECRETKEY", StringComparison.Ordinal)
            && !sanitized.Contains("ref-999", StringComparison.Ordinal)
            && !sanitized.Contains("ExampleUser", StringComparison.Ordinal)
            && sanitized.Contains("[REDACTED]", StringComparison.Ordinal)
            && sanitized.Contains("<user>", StringComparison.Ordinal),
            "AppDiagnosticsLog redacta tokens, tickets de Ubisoft, claves API y nombres de usuario");

        for (var i = 0; i < AppDiagnosticsLog.MaxEntries + 25; i++)
            AppDiagnosticsLog.Info("TestRing", $"Entry {i} token=secret_{i}");
        var snapshot = AppDiagnosticsLog.Snapshot();
        Check(snapshot.Count == AppDiagnosticsLog.MaxEntries
            && snapshot[0].Message.StartsWith("Entry 25 ", StringComparison.Ordinal)
            && !snapshot[^1].Message.Contains("secret_", StringComparison.Ordinal),
            "AppDiagnosticsLog mantiene un anillo acotado FIFO con entradas sanitizadas");

        var report = AppDiagnosticsLog.ExportReport("0.15.7", @"C:\Users\ExampleUser\AppData\Local\LaunchLess");
        Check(report.Contains("AppVersion: 0.15.7", StringComparison.Ordinal)
            && !report.Contains("ExampleUser", StringComparison.Ordinal)
            && !report.Contains("secret_", StringComparison.Ordinal),
            "El informe de diagnóstico exportado incluye metadatos y nunca expone secretos ni rutas personales");

        // Verify interactive notification OnClick + DismissCurrent behavior.
        var center = new InAppNotificationCenter();
        var clicked = false;
        var now = DateTimeOffset.UtcNow;
        center.Enqueue(new InAppNotification("app-update-0.16.0", InAppNotificationKind.Notice, "Update", "Body")
        {
            ActionHint = "Click to install",
            OnClick = () => clicked = true
        }, now);
        var shown = center.Pump(now, canShow: true);
        Check(shown is { OnClick: not null, ActionHint: "Click to install" },
            "InAppNotification conserva ActionHint y OnClick al mostrarse");
        center.DismissCurrent();
        shown!.OnClick!();
        Check(center.Current is null && clicked,
            "DismissCurrent cierra la notificación interactiva inmediatamente y ejecuta la acción");
    }

    private static HttpResponseMessage QuickWinJsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
