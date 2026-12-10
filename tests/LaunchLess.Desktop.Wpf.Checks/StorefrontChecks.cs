using LaunchLess.Desktop;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task RunStorefrontChecksAsync()
    {
        foreach (var (url, provider) in new[]
        {
            ("https://store.steampowered.com/app/10/", "Steam"), ("https://steamcommunity.com/my/", "Steam"),
            ("https://store.epicgames.com/es-ES/p/game", "Epic"), ("https://www.gog.com/en/game/test", "GOG"),
            ("https://store.playstation.com/es-es/pages/latest", "PlayStation"), ("https://www.xbox.com/es-ES/games/browse", "Xbox")
        }) Check(StorefrontNavigationService.Resolve(new Uri(url))?.Id == provider, "Enlace oficial se dirige a " + provider);
        foreach (var url in new[] { "https://gog.com.evil.invalid/", "https://epicgames.com@evil.invalid/", "https://user:secret@store.steampowered.com/", "http://www.gog.com/", "https://www.gog.com:444/", "javascript:alert(1)", "https://itad.link/test", "https://gamerpower.com/test" })
            Check(StorefrontNavigationService.Resolve(new Uri(url)) is null, "No asigna enlaces externos o inseguros a una sesión de tienda");
        Check(StorefrontNavigationService.Resolve(new Uri("https://account.microsoft.com/")) is null
            && StorefrontNavigationService.Resolve(new Uri("https://www.playstation.com/")) is null,
            "Los enlaces generales de cuenta y marca no se asignan a las tiendas nuevas");
        Check(StorefrontDefinition.IsWebUri(new Uri("https://payments.example.invalid/")), "El flujo web puede visitar un proveedor de pago HTTPS");
        foreach (var profile in new[] { "../Steam", "a/b", "a\\b", "", "..", new string('x', 65) })
        {
            try { StorefrontSessionManager.ProfilePath("Steam", profile); throw new Exception("Se aceptó un perfil fuera de límites"); }
            catch (ArgumentException) { Check(true, "Perfil no puede escapar de su directorio"); }
        }
        using var fixture = new TemporaryLibrary(); await fixture.Store.InitializeAsync();
        var webProfileRoot = Path.Combine(fixture.Root, "WebProfiles");
        var sessions = new StorefrontSessionManager(fixture.Store, webProfileRoot); await sessions.InitializeAsync();
        await sessions.SelectProfileAsync("Epic", "shopping-test", default);
        var reopened = new StorefrontSessionManager(fixture.Store, webProfileRoot); await reopened.InitializeAsync();
        Check((await reopened.GetAsync("Epic")).ProfileId == "shopping-test", "El perfil de compras se conserva al reiniciar");
        await fixture.SqlAsync("INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('GOG','old-account','Anterior',1),('GOG','new-account','Nueva',0);");
        var original = await fixture.Store.CaptureStorefrontConnectionAsync("GOG", default);
        await fixture.SqlAsync("UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='GOG'; UPDATE ProviderAccounts SET IsActive=1 WHERE Provider='GOG' AND ExternalAccountId='new-account';");
        await fixture.Store.RestoreStorefrontConnectionAsync(original, default);
        Check((await fixture.Store.GetStorefrontAccountAsync("GOG"))?.AccountId == "old-account", "Un fallo de activación puede restaurar la cuenta anterior sin eliminar su historial");
        var protectedValue = await fixture.Store.GetPreferenceAsync("storefront.epic.session.protected.v1");
        Check(protectedValue is not null && !protectedValue.Contains("shopping-test"), "La asociación de perfil se guarda cifrada");
        Check(await fixture.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership") == 0, "Las sesiones de compras no inventan compras");
        await fixture.Store.SetPreferenceAsync("steam.webSession.protected.v1", Convert.ToBase64String(new byte[] { 1, 2, 3 }));
        var damagedLegacy = new StorefrontSessionManager(fixture.Store, webProfileRoot); await damagedLegacy.InitializeAsync();
        Check((await damagedLegacy.GetAsync("Steam")).ProfileId == "default", "Una sesión antigua ilegible no impide abrir la tienda");
    }

    private static int RunStorefrontUiChecks(bool renderingOnly = false)
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            Exception? failure = null;
            app.Startup += async (_, _) =>
            {
                try { await RunStorefrontRuntimeChecksAsync(renderingOnly); }
                catch (Exception error) { failure = error; }
                finally { app.Shutdown(); }
            };
            app.Run();
            if (failure is not null) throw failure;
            Console.WriteLine($"PASS: {_checks} comprobaciones de tiendas y WebView2.");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); app?.Shutdown(); return 1; }
    }

    private static async Task RunStorefrontRuntimeChecksAsync(bool renderingOnly)
    {
        await RunStorefrontChecksAsync();
        using var fixture = new TemporaryLibrary(); await fixture.Store.InitializeAsync();
        var webProfileRoot = Path.Combine(fixture.Root, "WebProfiles");
        var sessions = new StorefrontSessionManager(fixture.Store, webProfileRoot);
        var profile = "checks-" + Guid.NewGuid().ToString("N");
        await sessions.SelectProfileAsync("Steam", profile, default);
        using var steam = new SteamWebApiClient(new HttpClient(new FakeHandler((request, _) =>
            request.RequestUri?.AbsolutePath.Contains("GetFamilyGroupForUser", StringComparison.Ordinal) == true
                ? Json("{\"response\":{\"is_not_member_of_any_group\":true}}")
                : request.RequestUri?.AbsolutePath.Contains("GetParentalSettings", StringComparison.Ordinal) == true
                    ? Json("{\"response\":{\"settings\":{\"is_enabled\":false}}}")
                    : Json("{\"response\":{\"game_count\":0,\"games\":[]}}"))));
        using var epic = new EpicApiClient(new HttpClient(new FakeHandler((_, _) => throw new Exception("No se esperaba acceso Epic"))));
        var accounts = new StorefrontAccountService(steam, epic);
        using var view = new StorefrontBrowserView(sessions) { AllowInactiveWindowInput = true };
        var desktop = new Grid(); desktop.Children.Add(view);
        var window = new Window { Title = "LaunchLess · Tiendas (comprobaciones)", Content = desktop, Width = 1280, Height = 800 };
        window.SetResourceReference(Control.BackgroundProperty, "CanvasBrush"); window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        window.Show();
        StorefrontWebViewHost? host = null;
        try
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var selectors = (StackPanel)typeof(StorefrontBrowserView).GetField("_selectors", flags)!.GetValue(view)!;
            foreach (var controllerMode in new[] { false, true })
            {
                view.SetControllerMode(controllerMode);
                window.UpdateLayout();
                var buttons = selectors.Children.OfType<Button>().ToArray();
                object?[] expected = controllerMode
                    ? ["Steam", "Epic", "GOG", "PlayStation", "Xbox", "Amazon"]
                    : ["Steam", "Epic", "GOG", "Ubisoft", "Xbox", null];
                Check(buttons.Select(button => button.Tag).SequenceEqual(expected),
                    "La barra presenta los accesos de cada modo en el orden esperado");
                Check(buttons.Where(button => button.Tag is string and not "Amazon")
                    .All(button => button.IsVisible && button.IsEnabled
                        && button.Content is Viewbox { Child: System.Windows.Shapes.Path { Data.Bounds.IsEmpty: false } }),
                    "Los accesos directos muestran los iconos de las tiendas");
                Viewbox amazon;
                if (controllerMode)
                {
                    amazon = (Viewbox)buttons.Single(button => Equals(button.Tag, "Amazon")).Content;
                }
                else
                {
                    var more = buttons[^1];
                    more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var menu = more.ContextMenu;
                    Check(menu.IsOpen && menu.PlacementTarget == more, "Los tres puntos abren el desplegable anclado a la barra");
                    var items = menu.Items.OfType<MenuItem>().ToArray();
                    Check(items.Select(item => item.Header).SequenceEqual(["Amazon Games", "Battle.net", "Rockstar Store", "EA", "PlayStation Store"]),
                        "Las demás tiendas aparecen en el desplegable");
                    Check(items.Skip(1).All(item => item.Icon is Viewbox { Child: System.Windows.Shapes.Path { Data.Bounds.IsEmpty: false } }),
                        "El desplegable muestra el icono de cada tienda");
                    amazon = (Viewbox)items[0].Icon;
                    menu.IsOpen = false;
                }
                var mark = (Border)amazon.Child;
                var image = (System.Windows.Media.Imaging.BitmapSource)((ImageBrush)mark.OpacityMask).ImageSource;
                var stride = (image.PixelWidth * image.Format.BitsPerPixel + 7) / 8;
                var pixels = new byte[stride * image.PixelHeight];
                image.CopyPixels(pixels, stride, 0);
                var rendered = new System.Windows.Media.Imaging.RenderTargetBitmap(1280, 800, 96, 96, PixelFormats.Pbgra32);
                rendered.Render(desktop);
                Check(image.PixelWidth > 0 && image.PixelHeight > 0 && pixels.Any(value => value != 0),
                    $"El icono Amazon se decodifica y la barra de tiendas se dibuja en modo {(controllerMode ? "consola" : "escritorio")}");
            }
            view.SetControllerMode(false);
            if (renderingOnly) return;
            // Install a fully local transport before the first Navigate; no account or Internet is used.
            host = (StorefrontWebViewHost)typeof(StorefrontBrowserView).GetMethod("CreateHost", flags)!.Invoke(view, ["Steam", profile])!;
            var pages = (Dictionary<string, StorefrontWebViewHost>)typeof(StorefrontBrowserView).GetField("_pages", flags)!.GetValue(view)!;
            pages["Steam"] = host;
            var environment = await sessions.EnvironmentAsync("Steam", profile);
            var coreInitialization = "pending";
            void InstallFixture(CoreWebView2 target, CoreWebView2Environment env)
            {
                target.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                target.WebResourceRequested += (_, e) =>
                {
                    var html = "<!doctype html><meta charset=utf-8><body style='background:#202b3b;color:#e7ecf2;font:20px Segoe UI;padding:30px'><h1>Tienda de prueba</h1><p>Catálogo local · ninguna compra real</p><input aria-label='Buscar juegos' placeholder='Buscar juegos'><button onclick=\"window.testPopup=window.open('about:blank')\">Abrir pago de prueba</button></body>";
                    var uri = new Uri(e.Request.Uri);
                    if (uri.Host == "store.steampowered.com")
                        html += "<div id='application_config' data-userinfo='{&quot;logged_in&quot;:true,&quot;steamid&quot;:&quot;76561198000000001&quot;,&quot;account_name&quot;:&quot;Cuenta sintética&quot;}' data-store_user_config='{&quot;webapi_token&quot;:&quot;synthetic-web-token-123456&quot;}'></div>";
                    if (uri.Host == "steamcommunity.com")
                        html += "<script id='valve-ssr-data' type='application/json'>{\"UserConfig\":{\"logged_in\":true,\"steamid\":\"76561198000000001\"}}</script>";
                    e.Response = env.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)), 200, "OK", "Content-Type: text/html; charset=utf-8");
                };
            }
            host.View.CoreWebView2InitializationCompleted += (_, initialized) =>
            {
                coreInitialization = initialized.IsSuccess ? "success" : initialized.InitializationException?.GetType().Name ?? "failed without exception";
                if (initialized.IsSuccess) InstallFixture(host.View.CoreWebView2, environment);
            };
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.PageCompleted += () => loaded.TrySetResult();
            await view.EnsureInitialPageAsync();
            if (host.Failed || !host.IsBrowserInitialized)
            {
                var notice = (TextBlock)typeof(StorefrontBrowserView).GetField("_notice", flags)!.GetValue(view)!;
                throw new InvalidOperationException($"WebView2 no inicializó la tienda sintética: {notice.Text}; loaded={host.View.IsLoaded}; visible={host.View.IsVisible}; size={host.View.ActualWidth:F0}x{host.View.ActualHeight:F0}; coreEvent={coreInitialization}");
            }
            var core = host.View.CoreWebView2;
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(core.Source == "https://store.steampowered.com/", "La vista común carga la tienda con perfil aislado");
            Check(host.IsBrowserInitialized, "Reabrir una vista Steam vacía completa su inicialización y asigna la portada");
            var address = (TextBox)typeof(StorefrontBrowserView).GetField("_address", flags)!.GetValue(view)!;
            Check(address.Text == host.Store.Home.AbsoluteUri, "Steam muestra el enlace de la tienda en la barra de direcciones");
            Check(!core.Settings.AreDevToolsEnabled && !core.Settings.IsPasswordAutosaveEnabled, "La página no dispone de herramientas ni autoguardado de contraseñas");
            var communityCookie = core.CookieManager.CreateCookie("steamLoginSecure", "synthetic-community-session", "steamcommunity.com", "/"); communityCookie.IsSecure = true;
            core.CookieManager.AddOrUpdateCookie(communityCookie);
            var validated = await accounts.ValidateAsync(host, false, default);
            Check(validated.AccountId == "76561198000000001" && validated.Steam?.AchievementsAvailable == true, "La validación integra biblioteca Steam y Community de la misma identidad");
            await StorefrontAccountService.NavigateAsync(core, host.Store.Home, default);
            var cookie = core.CookieManager.CreateCookie("steamLoginSecure", "synthetic-session", "store.steampowered.com", "/"); cookie.IsSecure = true;
            core.CookieManager.AddOrUpdateCookie(cookie);
            await fixture.SqlAsync("INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('Steam','76561198000000001','Library account',1);");
            var libraryConnection = await fixture.Store.GetStorefrontAccountAsync("Steam");
            cookie.Value = "shopping-account-changed"; core.CookieManager.AddOrUpdateCookie(cookie);
            await view.OpenAsync("Steam");
            await WaitStorefrontAsync(() => !host.Loading);
            Check(await fixture.Store.GetStorefrontAccountAsync("Steam") == libraryConnection,
                "Tiendas no sustituye la cuenta de biblioteca");
            await core.ExecuteScriptAsync("window.testPopup=window.open('about:blank');");
            await WaitStorefrontAsync(() => host.HasPopup && host.ActiveView.CoreWebView2 is not null);
            await core.ExecuteScriptAsync("window.testPopup.document.write('<h1>Pago de prueba</h1><input id=code>'); window.testPopup.document.close();");
            Check(await host.ActiveView.CoreWebView2.ExecuteScriptAsync("!!window.opener") == "true", "La ventana de pago conserva opener y el entorno original");
            host.ClosePopup();
            Check(!host.HasPopup && host.ActiveView == host.View, "Cerrar pago devuelve la página original sin reenviar formularios");
            var sourceBeforeOAuth = core.Source;
            await core.ExecuteScriptAsync("window.testPopup=window.open('about:blank');");
            await WaitStorefrontAsync(() => host.HasPopup && host.ActiveView.CoreWebView2 is not null);
            await core.ExecuteScriptAsync("window.testPopup.close();");
            await WaitStorefrontAsync(() => !host.HasPopup);
            Check(window.IsVisible, "El cierre OAuth conserva visible la ventana de la aplicación");
            Check(host.ActiveView == host.View, "El cierre OAuth devuelve el control a la tienda original");
            Check(core.Source == sourceBeforeOAuth, "El cierre OAuth conserva la dirección de la tienda original");
            var delayedProfile = "checks-" + Guid.NewGuid().ToString("N");
            await sessions.SelectProfileAsync("Epic", delayedProfile, default);
            var delayedHost = (StorefrontWebViewHost)typeof(StorefrontBrowserView).GetMethod("CreateHost", flags)!.Invoke(view, ["Epic", delayedProfile])!;
            pages["Epic"] = delayedHost;
            var epicEnvironment = await sessions.EnvironmentAsync("Epic", delayedProfile);
            var environments = (Dictionary<string, Task<CoreWebView2Environment>>)typeof(StorefrontSessionManager).GetField("_environments", flags)!.GetValue(sessions)!;
            var gate = new TaskCompletionSource<CoreWebView2Environment>(TaskCreationOptions.RunContinuationsAsynchronously);
            environments[StorefrontSessionManager.ProfilePath("Epic", delayedProfile, Path.Combine(fixture.Root, "WebProfiles"))] = gate.Task;
            delayedHost.View.CoreWebView2InitializationCompleted += (_, initialized) =>
            {
                if (initialized.IsSuccess) InstallFixture(delayedHost.View.CoreWebView2, epicEnvironment);
            };
            try
            {
                var olderOpen = view.OpenAsync("Epic");
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                Check(!olderOpen.IsCompleted, "La prueba mantiene pendiente la creación de otro navegador");
                await view.OpenAsync("Steam");
                gate.TrySetResult(epicEnvironment);
                await olderOpen.WaitAsync(TimeSpan.FromSeconds(20));
                Check(view.SelectedProvider == "Steam" && host.IsBrowserInitialized,
                    "Una carga anterior que termina tarde no sustituye a la tienda seleccionada");
                await view.EnsureInitialPageAsync();
                Check(view.SelectedProvider == "Steam", "La apertura automática no interfiere con una selección explícita");
            }
            finally { gate.TrySetResult(epicEnvironment); await WebProfileLifetime.RetireAsync("Epic", delayedProfile, webProfileRoot); }
            var dialogProfile = "checks-" + Guid.NewGuid().ToString("N");
            using (var dialogHost = new LaunchLess.Desktop.Services.Authentication.StoreWebViewHost("Steam", dialogProfile, webProfileRoot))
            {
                var dialog = new Window { Content = dialogHost, Width = 900, Height = 650 };
                dialog.Show();
                try
                {
                    dialogHost.Browser.CoreWebView2InitializationCompleted += (_, initialized) =>
                    {
                        if (initialized.IsSuccess) InstallFixture(dialogHost.Browser.CoreWebView2, dialogHost.Browser.CoreWebView2.Environment);
                    };
                    await dialogHost.InitializeAsync(host.Store.Home);
                    var dialogCore = dialogHost.Browser.CoreWebView2;
                    await WaitStorefrontAsync(() => dialogCore.Source == host.Store.Home.AbsoluteUri);
                    await dialogCore.ExecuteScriptAsync("window.authPopup=window.open('about:blank');");
                    var popupField = typeof(LaunchLess.Desktop.Services.Authentication.StoreWebViewHost).GetField("_popups", flags)!;
                    var dialogPopups = (System.Collections.IDictionary)popupField.GetValue(dialogHost)!;
                    await WaitStorefrontAsync(() => dialogPopups.Count == 1);
                    await WaitStorefrontAsync(() => dialogPopups.Keys.Cast<Microsoft.Web.WebView2.Wpf.WebView2>().Single().CoreWebView2 is not null);
                    await dialogCore.ExecuteScriptAsync("window.authPopup.close();");
                    await WaitStorefrontAsync(() => dialogPopups.Count == 0);
                    Check(dialog.IsVisible, "Cerrar un popup del diálogo de autenticación mantiene abierto el diálogo");
                }
                finally { dialog.Close(); }
            }
            await WebProfileLifetime.RetireAsync("Steam", dialogProfile, webProfileRoot);
            var epicAuthProfile = "checks-" + Guid.NewGuid().ToString("N");
            using (var authHost = new StoreWebViewHost("Epic", epicAuthProfile, webProfileRoot))
            {
                var authWindow = new Window { Content = authHost, Width = 900, Height = 650 };
                authWindow.Show();
                try
                {
                    authHost.Browser.CoreWebView2InitializationCompleted += (_, ready) =>
                    {
                        if (ready.IsSuccess) InstallFixture(authHost.Browser.CoreWebView2, authHost.Browser.CoreWebView2.Environment);
                    };
                    var externalRequests = 0;
                    authHost.ExternalAuthenticationRequired += () => externalRequests++;
                    Uri? epicCallback = null;
                    authHost.AuthorizationRedirected += uri => epicCallback = uri;
                    var popupOfficialCompleted = false;
                    authHost.OfficialPageCompleted += page => popupOfficialCompleted |= page != authHost.Browser.CoreWebView2;
                    await authHost.InitializeAsync(new Uri("https://www.epicgames.com/id/login"), EpicAuthorizationCapture.IsCallbackUri);
                    var authCore = authHost.Browser.CoreWebView2;
                    await WaitStorefrontAsync(() => authCore.Source.Contains("/id/login"));
                    var popupField = typeof(StoreWebViewHost).GetField("_popups", flags)!;
                    var popups = (Dictionary<Microsoft.Web.WebView2.Wpf.WebView2, Window>)popupField.GetValue(authHost)!;
                    await authCore.ExecuteScriptAsync("window.authPopup=window.open('about:blank');");
                    await WaitStorefrontAsync(() => popups.Count == 1 && popups.Keys.Single().CoreWebView2 is not null);
                    var googlePopup = popups.Keys.Single();
                    InstallFixture(googlePopup.CoreWebView2, authCore.Environment);
                    googlePopup.CoreWebView2.Navigate("https://accounts.google.com/signin");
                    await WaitStorefrontAsync(() => googlePopup.CoreWebView2.Source.Contains("accounts.google.com"));
                    Check(externalRequests == 0 && authWindow.IsVisible, "El acceso Google de Epic se mantiene en el navegador integrado");
                    googlePopup.CoreWebView2.Navigate("https://www.epicgames.com/id/login?google-return=1");
                    await WaitStorefrontAsync(() => googlePopup.CoreWebView2.Source.Contains("google-return=1") && popupOfficialCompleted);
                    Check(popupOfficialCompleted, "El retorno Epic en el popup conserva la sesión compartida");
                    googlePopup.CoreWebView2.Navigate("https://localhost/launcher/authorized?code=abcdefghijklmnop");
                    await WaitStorefrontAsync(() => epicCallback is not null);
                    Check(EpicAuthorizationCapture.TryGetCode(epicCallback!, out var popupCode) && popupCode == "abcdefghijklmnop",
                        "La autorización de Epic se captura desde el popup sin salir de la aplicación");
                    authHost.CloseAuthenticationPopups();
                    await WaitStorefrontAsync(() => popups.Count == 0);
                    Check(authWindow.IsVisible, "Al recibir la autorización se cierra el popup y se conserva el diálogo principal");
                    await authCore.ExecuteScriptAsync("location.href='https://login.live.com/oauth20_authorize.srf';");
                    await WaitStorefrontAsync(() => popups.Count == 1 && popups.Keys.Single().CoreWebView2 is not null);
                    var federated = popups.Keys.Single();
                    InstallFixture(federated.CoreWebView2, authCore.Environment);
                    await WaitStorefrontAsync(() => federated.CoreWebView2.Source.Contains("login.live.com"));
                    Check(authCore.Source.Contains("epicgames.com"), "El proveedor federado abre su ventana sin sustituir el diálogo Epic");
                    federated.CoreWebView2.Navigate("https://www.epicgames.com/id/login?returned=1");
                    await WaitStorefrontAsync(() => popups.Count == 0 && authCore.Source.Contains("returned=1"));
                    Check(true, "El retorno federado reanuda el acceso en el diálogo principal");
                    await authCore.ExecuteScriptAsync("window.open('about:blank');");
                    await WaitStorefrontAsync(() => popups.Count == 1 && popups.Keys.Single().CoreWebView2 is not null);
                    var officialPopup = popups.Keys.Single();
                    InstallFixture(officialPopup.CoreWebView2, authCore.Environment);
                    officialPopup.CoreWebView2.Navigate("https://www.epicgames.com/id/api/redirect");
                    await WaitStorefrontAsync(() => popupOfficialCompleted);
                    Check(popupOfficialCompleted, "Las páginas oficiales completadas en popup también notifican al capturador Epic");
                }
                finally { authWindow.Close(); }
            }
            await WebProfileLifetime.RetireAsync("Epic", epicAuthProfile, webProfileRoot);
            var gogAuthProfile = "checks-" + Guid.NewGuid().ToString("N");
            using (var gogHost = new StoreWebViewHost("GOG", gogAuthProfile, webProfileRoot))
            {
                var gogWindow = new Window { Content = gogHost, Width = 900, Height = 650 };
                gogWindow.Show();
                try
                {
                    gogHost.Browser.CoreWebView2InitializationCompleted += (_, ready) =>
                    {
                        if (ready.IsSuccess) InstallFixture(gogHost.Browser.CoreWebView2, gogHost.Browser.CoreWebView2.Environment);
                    };
                    var externalRequests = 0;
                    gogHost.ExternalAuthenticationRequired += () => externalRequests++;
                    await gogHost.InitializeAsync(new Uri("https://www.gog.com/account/"));
                    var gogCore = gogHost.Browser.CoreWebView2;
                    await WaitStorefrontAsync(() => gogCore.Source.Contains("gog.com"));
                    var popupField = typeof(StoreWebViewHost).GetField("_popups", flags)!;
                    var popups = (Dictionary<Microsoft.Web.WebView2.Wpf.WebView2, Window>)popupField.GetValue(gogHost)!;
                    await gogCore.ExecuteScriptAsync("window.open('about:blank');");
                    await WaitStorefrontAsync(() => popups.Count == 1 && popups.Keys.Single().CoreWebView2 is not null);
                    var popup = popups.Keys.Single();
                    InstallFixture(popup.CoreWebView2, gogCore.Environment);
                    popup.CoreWebView2.Navigate("https://accounts.google.com/signin");
                    await WaitStorefrontAsync(() => popup.CoreWebView2.Source.Contains("accounts.google.com"));
                    Check(externalRequests == 0 && gogWindow.IsVisible, "El acceso Google de GOG permanece integrado");
                    popup.CoreWebView2.Navigate("https://www.gog.com/account/?returned=1");
                    await WaitStorefrontAsync(() => popup.CoreWebView2.Source.Contains("returned=1"));
                    Check(externalRequests == 0, "El retorno a GOG usa el perfil compartido de acceso");
                }
                finally { gogWindow.Close(); }
            }
            await WebProfileLifetime.RetireAsync("GOG", gogAuthProfile, webProfileRoot);
            var controller = new Grid();
            desktop.Children.Remove(view); controller.Children.Add(view); window.Content = controller; view.SetControllerMode(true);
            var navigation = (WrapPanel)typeof(StorefrontBrowserView).GetField("_controls", flags)!.GetValue(view)!;
            Check(navigation.Children.OfType<Button>().Count() == 5
                && navigation.Children.OfType<Button>().All(button => button.Content is Viewbox { Child: Grid } && button.Width == 48 && button.MinHeight == 48
                    && !string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(button))),
                "El navegador de tiendas con mando usa cinco iconos compactos y nombres accesibles");
            Check(navigation.Children.OfType<Button>().Select(button => button.Tag as string).SequenceEqual(new[] { "Atrás", "Adelante", "Recargar / detener", "Inicio", "Abrir fuera" })
                && navigation.Children.OfType<Button>().All(button => ((Grid)((Viewbox)button.Content).Child).Children.OfType<System.Windows.Shapes.Path>().Any(path => path.Data is not null)),
                "Tiendas en consola conserva las acciones e iconos vectoriales del navegador");
            await view.OpenAsync("Steam");
            window.Activate(); await Task.Delay(100); window.UpdateLayout();
            var backControl = navigation.Children.OfType<Button>().First();
            var nativeClicks = 0;
            RoutedEventHandler clickedChrome = (_, _) => nativeClicks++;
            backControl.Click += clickedChrome;
            typeof(StorefrontBrowserView).GetField("_pointer", flags)!.SetValue(view,
                backControl.TranslatePoint(new Point(backControl.ActualWidth / 2, backControl.ActualHeight / 2), view));
            typeof(StorefrontBrowserView).GetField("_toolbar", flags)!.SetValue(view, false);
            view.HandleSample(new ControllerSample([ControllerAction.Confirm], 0, 0, 0, 0, 0, 0));
            view.HandleSample(ControllerSample.Empty);
            Check(nativeClicks == 1, "El puntero virtual puede pulsar Atrás en la barra nativa de tiendas");
            backControl.Click -= clickedChrome;

            Check(host.View.CoreWebView2 == core && core.Source == host.Store.Home.AbsoluteUri,
                "Entrar en Tiendas en consola conserva la instancia de Steam y su dirección");
            Check(host.View.CoreWebView2 == core, "Cambiar a mando conserva exactamente la página y el carrito");
            view.HandleAction(ControllerAction.Context);
            view.HandleAction(ControllerAction.Search);
            Check(view.KeyboardVisible, "El mando abre el teclado de la página");
            view.HandleAction(ControllerAction.Back);
            Check(!view.KeyboardVisible, "Volver cierra primero el teclado");
            var nativeControllerWindow = new Window { Width = 1280, Height = 720 };
            controller.Children.Remove(view);
            nativeControllerWindow.Content = view;
            nativeControllerWindow.Show(); window.Hide();
            try
            {
                await view.OpenAsync("Steam");
                await host.View.CoreWebView2.ExecuteScriptAsync("document.body.setAttribute('data-rehosted','yes');");
                Check(await host.View.CoreWebView2.ExecuteScriptAsync("document.body.getAttribute('data-rehosted')") == "\"yes\"",
                    "Steam sigue operativo al mover Tiendas a otra ventana nativa");
            }
            finally
            {
                nativeControllerWindow.Content = null;
                controller.Children.Add(view);
                window.Show(); nativeControllerWindow.Close();
            }
            var output = Path.Combine(Path.GetTempPath(), "LaunchLess.Checks", "storefront-ui-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(output);
            try
            {
                foreach (var (width, height, controllerMode, name) in new[] { (1280d, 800d, false, "desktop-dark"), (1280d, 720d, true, "controller-dark") })
                {
                    view.SetControllerMode(controllerMode); window.Width = width; window.Height = height;
                    window.UpdateLayout(); await Task.Delay(150);
                    var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file);
                    Check(host.ActualHeight > 250 && host.ActualWidth > 900, "La página mantiene espacio útil a " + name);
                }
            }
            finally { try { Directory.Delete(output, recursive: true); } catch { } }
            var pageBefore = core.Source;
            await core.ExecuteScriptAsync("location.href='file:///C:/Windows/win.ini';"); await Task.Delay(100);
            Check(core.Source == pageBefore, "La navegación de archivos locales está bloqueada");
            var browserExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            core.ProcessFailed += (_, failure) =>
            {
                if (failure.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) browserExited.TrySetResult();
            };
            // This process belongs solely to the generated checks-* UDF above.
            using (var browserProcess = System.Diagnostics.Process.GetProcessById((int)core.BrowserProcessId)) browserProcess.Kill();
            await browserExited.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Check(host.Failed && !host.IsBrowserInitialized, "Un proceso WebView2 terminado deja de considerarse listo");
            var previousHost = host;
            var reload = navigation.Children.OfType<Button>().Single(button => Equals(button.Tag, "Recargar / detener"));
            reload.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            host = pages["Steam"];
            Check(!ReferenceEquals(previousHost, host) && previousHost.IsDisposed, "Recargar sustituye el navegador perdido antes de usarlo");
            host.View.CoreWebView2InitializationCompleted += (_, initialized) =>
            {
                if (initialized.IsSuccess) InstallFixture(host.View.CoreWebView2, host.View.CoreWebView2.Environment);
            };
            await WaitStorefrontAsync(() => host.IsBrowserInitialized && !host.Loading && host.RequireCore().Source == host.Store.Home.AbsoluteUri);
            core = host.RequireCore();
            Check(core.Source == host.Store.Home.AbsoluteUri && host.ProfileId == profile,
                "La recuperación vuelve a Steam con el mismo perfil aislado");
            Check((await core.ExecuteScriptAsync("document.querySelector('h1')?.textContent")) == "\"Tienda de prueba\"",
                "El navegador recuperado carga y ejecuta contenido en vez de quedar vacío");
            await core.Profile.ClearBrowsingDataAsync();
        }
        finally
        {
            window.Close();
            view.Dispose();
            sessions.Dispose();
            await WebProfileLifetime.RetireAsync("Steam", profile, webProfileRoot);
        }
    }

    private static async Task WaitStorefrontAsync(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!ready()) { if (DateTime.UtcNow >= deadline) throw new TimeoutException("WebView2 no completó la ventana de prueba."); await Task.Delay(25); }
    }
}
