using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Authentication;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Storefronts;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Models.Epic;
using System.IO;
using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using System.Web;

internal static partial class Program
{
    private static async Task RunStoreAuthenticationChecksAsync()
    {
        var providers = ConnectionProviderRegistry.All;
        Check(providers.Select(provider => provider.Id).Distinct(StringComparer.Ordinal).Count() == providers.Count
            && providers.Where(provider => provider.ConnectionAvailable).Select(provider => provider.Id)
                .SequenceEqual(["Steam", "Epic", "GOG", "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Amazon", "Itch"])
            && !providers.Any(provider => !provider.ConnectionAvailable),
            "El catálogo ofrece conexión para los proveedores con importación de cuenta");
        foreach (var id in new[] { "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Itch" })
        {
            var provider = providers.Single(provider => provider.Id == id);
            Check(provider.Capabilities.Has(StorefrontCapability.LocalInstallDiscovery | StorefrontCapability.AccountLibrary)
                && provider.CanOpenClient, $"{id} ofrece detección local, biblioteca de cuenta y cliente oficial");
        }
        var battleNetProvider = providers.Single(provider => provider.Id == "BattleNet");
        var battleNetCard = new LaunchLess.Desktop.ViewModels.ConnectionCardViewModel(
            battleNetProvider.Id, battleNetProvider.Name, battleNetProvider.LogoAsset, battleNetProvider.Capabilities);
        var previousConnection = new LaunchLess.Desktop.Models.AccountLibrarySummary(true, true, "Test", 1, null) { ExternalAccountId = "fixture-account" };
        battleNetCard.Update(connected: false, needsReconnect: true, previousConnection);
        Check(battleNetCard.CanSyncLibrary, "Battle.net vuelve a intentar la sesión de una cuenta activa tras un aviso de reconexión");
        battleNetCard.Update(connected: false, needsReconnect: false, previousConnection with { IsActive = false });
        Check(!battleNetCard.CanSyncLibrary, "Battle.net respeta una desconexión explícita");
        Check(EpicApiClient.ParseAuthorizationCode("{\"authorizationCode\":\"abcdefghijklmnop\"}") == "abcdefghijklmnop",
            "Epic acepta la respuesta JSON completa del navegador");
        try
        {
            EpicApiClient.ParseAuthorizationCode("{\"authorizationCode\":null,\"sid\":null}");
            throw new Exception("Se aceptó un código Epic nulo");
        }
        catch (EpicApiException error)
        {
            Check(error.Failure == EpicFailure.Authentication && error.Message.Contains("inicio de sesión", StringComparison.OrdinalIgnoreCase),
                "Un código Epic nulo indica que hay que completar el inicio de sesión");
        }
        Check(StoreNavigationPolicy.Classify("Epic", new Uri("https://www.epicgames.com/id/login")) == StoreNavigationDecision.AllowOfficialPage,
            "Acceso Epic de dominio oficial permitido");
        Check(StoreNavigationPolicy.Classify("Epic", new Uri("https://epicgames.com.example.invalid/id/login")) == StoreNavigationDecision.Reject,
            "Dominio Epic parecido rechazado");
        Check(StoreNavigationPolicy.Classify("Steam", new Uri("http://store.steampowered.com/login")) == StoreNavigationDecision.Reject,
            "Login Steam sin HTTPS rechazado");
        Check(StoreNavigationPolicy.Classify("GOG", new Uri("https://user:pass@www.gog.com/account")) == StoreNavigationDecision.Reject,
            "URI con usuario y contraseña rechazado");
        Check(StoreNavigationPolicy.Classify("Epic", new Uri("https://accounts.google.com/signin")) == StoreNavigationDecision.OpenVerifiedFederatedPopup
            && StoreNavigationPolicy.Classify("GOG", new Uri("https://login.microsoftonline.com/")) == StoreNavigationDecision.Reject,
            "Identidad federada permitida solo para proveedores configurados");
        Check(StoreNavigationPolicy.Classify("GOG", new Uri("https://accounts.google.com/signin")) == StoreNavigationDecision.OpenVerifiedFederatedPopup
            && !StoreWebViewHost.RequiresExternalBrowser("GOG", new Uri("https://accounts.google.com/signin"))
            && StoreNavigationPolicy.Classify("Steam", new Uri("https://accounts.google.com/signin")) == StoreNavigationDecision.Reject,
            "Google integrado en GOG y Steam mantiene su acceso oficial");
        Check(StoreNavigationPolicy.Classify("Epic", new Uri("http://localhost/launcher/authorized?code=abcdefghijklmnop"), EpicAuthorizationCapture.IsCallbackUri)
                == StoreNavigationDecision.CaptureAuthorization,
            "Retorno local de Epic capturado");
        Check(StoreNavigationPolicy.Classify("Epic", new Uri("http://localhost.evil.invalid/launcher/authorized?code=abcdefghijklmnop"), EpicAuthorizationCapture.IsCallbackUri)
                == StoreNavigationDecision.Reject,
            "Retorno local con host falso rechazado");

        Check(EpicAuthorizationCapture.TryGetCode(new Uri("http://localhost/launcher/authorized?code=abcdefghijklmnop"), out var epicCode)
            && epicCode == "abcdefghijklmnop", "Código de callback Epic parseado");
        Check(!EpicAuthorizationCapture.TryGetCode(new Uri("http://localhost/launcher/authorized?code=abcdefghijklmnop&code=qrstuvwxyzabcdef"), out _),
            "Códigos Epic duplicados rechazados");
        Check(!EpicAuthorizationCapture.TryGetCode(new Uri("http://localhost/other?code=abcdefghijklmnop"), out _),
            "Ruta de retorno Epic incorrecta rechazada");
        Check(!EpicAuthorizationCapture.TryGetCode(new Uri("http://localhost:8080/launcher/authorized?code=abcdefghijklmnop"), out _),
            "Puerto local Epic no esperado rechazado");
        Check(!EpicAuthorizationCapture.TryGetCodeFromRedirectResponse(new Uri("https://www.epicgames.com/id/api/other"), "{\"authorizationCode\":\"abcdefghijklmnop\"}", out _),
            "Respuesta JSON fuera de la ruta Epic prevista rechazada");
        Check(EpicAuthorizationCapture.TryGetCodeFromLoginPage(
                new Uri("https://www.epicgames.com/id/login?responseType=code"),
                "{\"redirectUrl\":\"https:\\/\\/localhost\\/launcher\\/authorized?code=abcdefghijklmnop\"}", out var pageCode)
            && pageCode == "abcdefghijklmnop", "Respuesta de login Epic analizada solo en la página de acceso prevista");
        Check(!EpicAuthorizationCapture.TryGetCodeFromLoginPage(
                new Uri("https://www.epicgames.com/id/login?responseType=code"),
                "{\"redirectUrl\":\"https://attacker.invalid/localhost/launcher/authorized?code=abcdefghijklmnop\"}", out _),
            "No acepta rutas localhost incluidas dentro de otro dominio");

        const string steamId = "76561198000000000";
        const string sessionToken = "synthetic-web-session-token-0123456789";
        var parsed = SteamWebSessionParser.Parse(
            "{\"logged_in\":true,\"steamid\":\"" + steamId + "\",\"account_name\":\"TestUser\"}",
            "{\"webapi_token\":\"" + sessionToken + "\"}", "candidate-test");
        Check(parsed.State == SteamWebSessionParseState.LoggedInWithToken && parsed.Candidate?.AccountId == steamId,
            "Sesión Steam parseada e identidad validada");
        Check(parsed.Candidate?.DisplayName == "TestUser" && parsed.Candidate.ToString() is not null
            && !parsed.Candidate.ToString()!.Contains(sessionToken, StringComparison.Ordinal), "Candidato Steam no imprime el secreto");
        Check(SteamWebSessionParser.Parse("{\"logged_in\":false}", "{}", "candidate-test").State == SteamWebSessionParseState.NotLoggedIn,
            "Perfil Steam anónimo no se toma como conexión");
        Check(SteamWebSessionParser.Parse("{\"logged_in\":\"yes\"}", "{}", "candidate-test").State == SteamWebSessionParseState.PageFormatChanged,
            "Cambio de formato Steam queda pendiente");

        const string cookieJwt = "eyAidHlwIjogIkpXVCIsICJhbGciOiAiRWREU0EiIH0.eyAic3ViIjogIjc2NTYxMTk4MDAwMDAwMDAwIiB9.sig0123456789";
        var parsedFromCookie = SteamWebSessionParser.Parse(
            "{\"logged_in\":true,\"steamid\":\"" + steamId + "\",\"account_name\":\"TestUser\"}",
            "{\"shoppingcart\":null,\"wishlist_item_count\":32}",
            "candidate-test",
            steamId + "%7C%7C" + cookieJwt);
        Check(parsedFromCookie.State == SteamWebSessionParseState.LoggedInWithToken
            && parsedFromCookie.Candidate?.AccountId == steamId
            && parsedFromCookie.Candidate.AuthorizationToken == cookieJwt,
            "Cuando Steam omite webapi_token en data-store_user_config, se extrae el token de la cookie steamLoginSecure (%7C%7C)");

        var parsedFromPipeCookie = SteamWebSessionParser.Parse(
            "{\"logged_in\":true,\"accountid\":39734272,\"persona_name\":\"PipeUser\"}",
            string.Empty,
            "candidate-test",
            steamId + "||" + cookieJwt);
        Check(parsedFromPipeCookie.State == SteamWebSessionParseState.LoggedInWithToken
            && parsedFromPipeCookie.Candidate?.AccountId == steamId
            && parsedFromPipeCookie.Candidate.DisplayName == "PipeUser"
            && parsedFromPipeCookie.Candidate.AuthorizationToken == cookieJwt,
            "Cookie steamLoginSecure con separador || y accountid de 32 bits se resuelve a SteamID64 válido");

        var mismatchedCookie = SteamWebSessionParser.Parse(
            "{\"logged_in\":true,\"steamid\":\"" + steamId + "\",\"account_name\":\"TestUser\"}",
            "{}",
            "candidate-test",
            "76561198000000099%7C%7C" + cookieJwt);
        Check(mismatchedCookie.State == SteamWebSessionParseState.InvalidToken,
            "Cookie steamLoginSecure de otra cuenta Steam se rechaza");

        Check(SteamWebSessionParser.VerifyCommunityIdentityPayload(
                "{\"ssr\":\"\",\"userInfo\":\"{\\\"logged_in\\\":true,\\\"steamid\\\":\\\"" + steamId + "\\\"}\"}",
                steamId),
            "La verificación de Steam Community acepta data-userinfo cuando #valve-ssr-data no está presente");
        Check(SteamWebSessionParser.VerifyCommunityIdentityPayload(
                "{\"ssr\":\"{\\\"UserConfig\\\":{\\\"logged_in\\\":true,\\\"steamid\\\":\\\"" + steamId + "\\\"}}\",\"userInfo\":\"\"}",
                steamId),
            "La verificación de Steam Community sigue aceptando #valve-ssr-data");
        Check(!SteamWebSessionParser.VerifyCommunityIdentityPayload(
                "{\"ssr\":\"\",\"userInfo\":\"{\\\"logged_in\\\":true,\\\"steamid\\\":\\\"76561198000000099\\\"}\"}",
                steamId),
            "La verificación de Steam Community rechaza una cuenta distinta");

        SteamWebSessionValidation? verifiedSession = null;
        using (var api = new SteamWebApiClient(new HttpClient(new FakeHandler((request, _) =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Check(query["access_token"] == sessionToken && query["key"] is null, "Steam biblioteca usa access_token aislado");
            if (request.RequestUri.AbsolutePath.Contains("GetFamilyGroupForUser"))
                return Json("""{"response":{"is_not_member_of_any_group":true}}""");
            if (request.RequestUri.AbsolutePath.Contains("GetParentalSettings")) return Json("""{"response":{"settings":{}}}""");
            return Json("{\"response\":{\"game_count\":1,\"games\":[{\"appid\":620,\"name\":\"Portal 2\",\"playtime_forever\":10}]}}");
        }))))
        {
            var candidate = parsed.Candidate!;
            verifiedSession = await new SteamWebSessionService(api).VerifyAsync(candidate);
            Check(verifiedSession.GameCount == 1 && verifiedSession.PlaytimeAvailable && !verifiedSession.AchievementsAvailable,
                "Biblioteca Steam comprobada; logros quedan sin verificar");
            Check(verifiedSession.Capabilities.Achievements.State == LaunchLess.Desktop.Models.Authentication.StoreCapabilityState.NotVerified,
                "Capacidad de logros Steam marcada como no verificada");
        }

        using (var api = new SteamWebApiClient(new HttpClient(new FakeHandler((_, _) => Json("{\"response\":{\"games\":[]}}")))))
        {
            try { await api.GetOwnedGamesWithAccessTokenAsync(sessionToken, steamId); throw new Exception("Se aceptó una respuesta incompleta de Steam"); }
            catch (InvalidOperationException exception) { Check(exception.Message.Contains("incompleto", StringComparison.OrdinalIgnoreCase), "Biblioteca Steam incompleta rechazada"); }
        }
        using (var api = new SteamWebApiClient(new HttpClient(new FakeHandler((_, _) => Json("{\"response\":{\"game_count\":1,\"games\":[{\"appid\":620,\"name\":\"Portal 2\"}]}}")))))
        {
            try { await api.GetOwnedGamesWithAccessTokenAsync(sessionToken, steamId); throw new Exception("Se aceptó una respuesta sin horas"); }
            catch (InvalidOperationException exception) { Check(exception.Message.Contains("horas", StringComparison.OrdinalIgnoreCase), "Capacidad de horas requiere datos completos por juego"); }
        }
        using (var api = new SteamWebApiClient(new HttpClient(new FakeHandler((_, _) => Json("{\"response\":{\"game_count\":1,\"games\":[{\"appid\":0,\"name\":\"Juego\",\"playtime_forever\":0}]}}")))))
        {
            try { await api.GetOwnedGamesWithAccessTokenAsync(sessionToken, steamId); throw new Exception("Se aceptó un juego incompleto"); }
            catch (InvalidOperationException exception) { Check(exception.Message.Contains("juego incompleto", StringComparison.OrdinalIgnoreCase), "No descarta en silencio elementos incompletos de la biblioteca"); }
        }

        await RunSteamFamilyChecksAsync();
        var coordinator = new StoreAuthenticationCoordinator();
        var first = coordinator.TryBegin("Steam");
        Check(first is not null && coordinator.TryBegin("Steam") is null, "Solo un inicio Steam simultáneo");
        var epicAttempt = coordinator.TryBegin("Epic");
        Check(epicAttempt is not null, "Epic tiene un bloqueo de login independiente");
        var firstToken = first!.Token;
        await first!.DisposeAsync();
        Check(firstToken.IsCancellationRequested, "Cerrar un intento cancela las operaciones asociadas");
        await epicAttempt!.DisposeAsync();
        var authorizationGate = new StoreAuthorizationCaptureGate();
        var concurrentClaims = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(authorizationGate.TryClaim)));
        Check(concurrentClaims.Count(claimed => claimed) == 1 && authorizationGate.IsClaimed,
            "Retornos Epic repetidos solo permiten un canje por intento");
        authorizationGate.Reset();
        Check(authorizationGate.TryClaim(), "Reiniciar el acceso permite una nueva autorización");

        var folder = Path.Combine(Path.GetTempPath(), "LaunchLess-StoreAuth-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LibraryStore(Path.Combine(folder, "library.db"));
            await store.InitializeAsync();
            var sessionStore = new SteamWebSessionStore(store);
            var apiCredentials = new SteamCredentialStore(store);
            await apiCredentials.SaveAsync("synthetic-api-key", "76561198000000001");
            Check(await apiCredentials.GetApiKeyAsync() == "synthetic-api-key", "Clave API avanzada sigue cifrada y recuperable");
            await sessionStore.SaveAsync(verifiedSession!);
            var protectedValue = await store.GetPreferenceAsync(SteamWebSessionStore.PreferenceName);
            Check(protectedValue is not null && !protectedValue.Contains(sessionToken, StringComparison.Ordinal), "Token Steam cifrado en preferencias");
            Check(await sessionStore.GetActiveMethodAsync() == "web", "Método Steam web activado en la misma escritura");
            Check(await apiCredentials.GetSteamIdAsync() == "76561198000000001", "Conectar la cuenta web no reasocia la clave API existente");
            Check((await sessionStore.GetAsync())?.AuthorizationToken == sessionToken, "Token Steam protegido se puede recuperar");
            await apiCredentials.SaveAsync("synthetic-replacement-key", steamId);
            Check(await apiCredentials.GetApiKeyAsync() == "synthetic-replacement-key" && await sessionStore.GetActiveMethodAsync() == "web",
                "Sustituir la API de la misma cuenta conserva el método web y sus familias");
            await apiCredentials.SaveAsync("synthetic-other-account-key", "76561198000000001");
            Check(await sessionStore.GetActiveMethodAsync() == "api" && (await sessionStore.GetAsync())?.AccountId == steamId,
                "La API de otra cuenta no reutiliza una sesión familiar ajena");
            await sessionStore.RemoveAllAsync();
            Check(await store.GetPreferenceAsync(SteamWebSessionStore.PreferenceName) is null
                && await store.GetPreferenceAsync("steam.apiKey.protected") is null, "Desconectar elimina ambas credenciales");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                if (File.Exists(Path.Combine(folder, "library.db") + suffix)) File.Delete(Path.Combine(folder, "library.db") + suffix);
        }
    }
}
