using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.ViewModels;
using System.Net.Http;
using System.Windows;
using System.Windows.Data;
using System.Web;

internal static partial class Program
{
    private static int RunSyncUiChecks()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var exit = 1;
        app.Startup += async (_, _) =>
        {
            MainViewModel? vm = null;
            try
            {
                using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
                using var http = new HttpClient(new FakeHandler((request, _) =>
                {
                    var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
                    if (query["key"] == "synthetic-rejected-key" || query["access_token"] == "synthetic-expired-token")
                        return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
                    var path = request.RequestUri.AbsolutePath;
                    if (path.Contains("GetFamilyGroupForUser")) return Json("""{"response":{"family_groupid":"123"}}""");
                    if (path.Contains("GetSharedLibraryApps")) return Json("""{"response":{"apps":[{"appid":620,"name":"Shared game","rt_playtime":120}]}}""");
                    if (path.Contains("GetParentalSettings")) return Json("""{"response":{"settings":{}}}""");
                    if (path.Contains("appdetails")) return Json("""{"400":{"success":false},"620":{"success":false}}""");
                    return Json("""{"response":{"game_count":1,"games":[{"appid":400,"name":"Own game","playtime_forever":10}]}}""");
                }));
                using var api = new SteamWebApiClient(http);
                vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
                    new SteamIntegrationService(library.Store, api), new SteamCredentialStore(library.Store), library.Store.DatabasePath);
                _ = CollectionViewSource.GetDefaultView(vm.DesktopSidebarGames);
                await library.Store.UpsertSteamGamesAsync([new SteamOwnedGame(400, "Synthetic game", 0, null)], "76561198000000000");
                var offThreadChanges = 0;
                vm.DesktopSidebarGames.CollectionChanged += (_, _) => { if (!app.Dispatcher.CheckAccess()) offThreadChanges++; };
                await using var coordinator = new SyncCoordinator(library.Store, provider => provider == "Steam",
                    async (_, ct) => { await Task.Delay(10, ct); return 1; },
                    async (_, _, ct) => { await vm.RefreshAsync(ct, throwOnFailure: true); return 1; });
                await coordinator.SyncNowAsync();
                Check(offThreadChanges == 0 && vm.DesktopSidebarGames.Count == 1
                    && await library.Store.GetSyncJobAsync("achievements-weekly", "Steam") is { State: "Succeeded" },
                    "El coordinador actualiza colecciones enlazadas a WPF mediante el Dispatcher");
                await RunConnectionReplacementChecksAsync(vm, library, api);
                await RunStoredEpicActionChecksAsync(vm, library);
                vm.DesktopSidebarGames.CollectionChanged += (_, _) => throw new InvalidOperationException("synthetic-refresh-failure");
                await library.Store.UpsertSteamGamesAsync([new SteamOwnedGame(400, "Synthetic game", 0, null), new SteamOwnedGame(620, "Another game", 0, null), new SteamOwnedGame(999, "New game", 0, null)], "76561198000000000");
                await coordinator.SyncNowAsync();
                Check(coordinator.Status.FailedJobs == 1
                    && await library.Store.GetSyncJobAsync("achievements-weekly", "Steam") is { State: "Failed" },
                    "Un fallo al aplicar la biblioteca en WPF llega al coordinador y no se registra como éxito");
                exit = 0;
                Console.WriteLine($"PASS: {_checks} sync UI checks.");
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { vm?.Dispose(); app.Shutdown(); }
        };
        app.Run();
        return exit;
    }

    private static async Task RunConnectionReplacementChecksAsync(MainViewModel vm, TemporaryLibrary library, SteamWebApiClient api)
    {
        const string account = "76561198000000000";
        var candidate = new SteamWebSessionCandidate(account, "Synthetic user", "synthetic-valid-token", "synthetic-profile");
        var validation = await new SteamWebSessionService(api).VerifyAsync(candidate);
        var sessions = new SteamWebSessionStore(library.Store);
        await sessions.SaveAsync(validation);
        await vm.ReloadStorefrontConnectionAsync("Steam");
        await vm.SyncSteamLibraryAsync("synthetic-replacement-key", account);
        var credentials = new SteamCredentialStore(library.Store);
        Check(await credentials.GetApiKeyAsync() == "synthetic-replacement-key" && await sessions.GetActiveMethodAsync() == "web"
            && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership WHERE IsFamilyShared=1 AND IsPresent=1;") == 1,
            "Importar otra API mantiene la sesión web y los juegos familiares de la misma cuenta");
        await library.Store.SetPreferenceAsync("steam.libraryAuth.method", "api");
        await vm.ReloadStorefrontConnectionAsync("Steam");
        Check(await sessions.GetActiveMethodAsync() == "web", "Las conexiones guardadas por versiones anteriores recuperan el acceso familiar de la misma cuenta");
        try { await vm.SyncSteamLibraryAsync("synthetic-rejected-key", account); throw new Exception("Se aceptó una API rechazada"); }
        catch (ProviderConnectionRequiredException)
        {
            Check(await credentials.GetApiKeyAsync() == "synthetic-replacement-key" && vm.IsSteamLibraryConnected && !vm.SteamNeedsReconnect,
                "Rechazar una API nueva conserva la conexión y clave anteriores");
        }
        var expired = validation.WithCandidate(new SteamWebSessionCandidate(account, "Synthetic user", "synthetic-expired-token", "synthetic-profile"));
        await sessions.SaveAsync(expired);
        var renewals = 0;
        vm.RenewSteamSessionAsync = (_, _) => { renewals++; return Task.FromResult(validation); };
        await vm.SyncSteamInBackgroundAsync();
        Check(renewals == 1 && (await sessions.GetAsync())?.AuthorizationToken == candidate.AuthorizationToken
            && !vm.SteamNeedsReconnect, "Una sesión caducada se renueva una sola vez antes de solicitar reconexión");
        await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot("GOG", "synthetic-gog-account", "Synthetic GOG",
            [new AccountLibraryGame("123", "GOG game", "goggalaxy://openGameView/123")]));
        await vm.ReloadStorefrontConnectionAsync("GOG");
        await vm.RefreshConnectionCardsAsync();
        Check(vm.ConnectionCards.Single(card => card.Provider == "GOG").IsConnected,
            "Cargar una conexión GOG importada recupera su estado sin volver a pedir acceso");
    }

    private static async Task RunStoredEpicActionChecksAsync(MainViewModel vm, TemporaryLibrary library)
    {
        await library.SqlAsync("""
            INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('Epic','synthetic-account','Synthetic Epic',1);
            INSERT INTO Games(Title,Platform,ExecutablePath,AddedAtUtc) VALUES('Synthetic Epic game','Windows','','2026-01-01T00:00:00Z');
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,ProviderNamespace,CatalogItemId,InstallState)
                VALUES(last_insert_rowid(),'Epic','synthetic-app','com.epicgames.launcher://apps/synthetic-app','synthetic-ns','synthetic-cat','NotInstalled');
            INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId)
                SELECT a.Id,c.Id,1,'2026-01-01T00:00:00Z','synthetic-run' FROM ProviderAccounts a JOIN GameCopies c ON c.Store=a.Provider WHERE a.Provider='Epic';
            """);
        await vm.RefreshAsync(throwOnFailure: true);
        var game = vm.Games.Single(game => game.Copies.Any(copy => copy.Store == "Epic"));
        var epic = game.Copies.Single(); vm.SelectedGameCopy = epic;
        Check(game.PlaytimeLabel == LocalizationService.Translate("Horas sin datos"),
            "No presenta horas desconocidas como cero ni como nunca jugado");
        Check(vm.IsEpicInstallAction && vm.SelectedLaunchLabel == LocalizationService.Translate("Descargar con LauncherLess"),
            "Una copia Epic propia no instalada ofrece descarga integrada");
        vm.SelectedGameCopy = epic with { InstallState = "Installed", WorkingDirectory = library.Root };
        Check(!vm.IsEpicInstallAction && vm.SelectedLaunchLabel == LocalizationService.Translate("Jugar"),
            "Una copia Epic instalada ofrece jugar");

        // Missing client: action remains clickable, exposes tooltip, and raises ActionWarningRequested with MissingClientStore
        var steamGame = vm.Games.First(item => item.Copies.Any(copy => copy.Store == "Steam"));
        var steamCopy = steamGame.Copies.First(copy => copy.Store == "Steam");
        vm.SetGameInstallEnvironmentForTests(new FixtureInstallEnvironment(false));
        vm.SelectedGame = steamGame;
        vm.SelectedGameCopy = steamCopy;
        ActionWarningEventArgs? warning = null;
        EventHandler<ActionWarningEventArgs> onWarning = (_, args) => warning = args;
        vm.ActionWarningRequested += onWarning;
        try
        {
            Check(vm.LaunchGameCommand.CanExecute(null) && !string.IsNullOrWhiteSpace(vm.SelectedLaunchToolTip),
                "Sin Steam instalado el botón principal sigue interactivo y expone el motivo en el tooltip");
            await vm.LaunchGameCommand.ExecuteAsync();
            Check(warning is { MissingClientStore: "Steam" } && !string.IsNullOrWhiteSpace(warning.Message),
                "Pulsar el botón sin Steam instalado emite una advertencia dirigida al cliente ausente");
        }
        finally
        {
            vm.ActionWarningRequested -= onWarning;
        }
    }
}
