using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services.Storefronts;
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
            ("https://store.epicgames.com/es-ES/p/game", "Epic"), ("https://www.gog.com/en/game/test", "GOG")
        }) Check(StorefrontNavigationService.Resolve(new Uri(url))?.Id == provider, "Enlace oficial se dirige a " + provider);
        foreach (var url in new[] { "https://gog.com.evil.invalid/", "https://epicgames.com@evil.invalid/", "https://user:secret@store.steampowered.com/", "http://www.gog.com/", "https://www.gog.com:444/", "javascript:alert(1)", "https://itad.link/test", "https://gamerpower.com/test" })
            Check(StorefrontNavigationService.Resolve(new Uri(url)) is null, "No asigna enlaces externos o inseguros a una sesión de tienda");
        Check(StorefrontDefinition.IsWebUri(new Uri("https://payments.example.invalid/")), "El flujo web puede visitar un proveedor de pago HTTPS");
        foreach (var profile in new[] { "../Steam", "a/b", "a\\b", "", "..", new string('x', 65) })
        {
            try { StorefrontSessionManager.ProfilePath("Steam", profile); throw new Exception("Se aceptó un perfil fuera de límites"); }
            catch (ArgumentException) { Check(true, "Perfil no puede escapar de su directorio"); }
        }
        using var fixture = new TemporaryLibrary(); await fixture.Store.InitializeAsync();
        var sessions = new StorefrontSessionManager(fixture.Store); await sessions.InitializeAsync();
        var running = sessions.SynchronizationToken("Epic");
        await sessions.RequireVerificationAsync("Epic");
        Check(running.IsCancellationRequested && sessions.SynchronizationToken("Epic").IsCancellationRequested, "Suspender una sesión cancela también los trabajos ya iniciados");
        Check(!sessions.CanSynchronize("Epic") && sessions.CanSynchronize("Steam"), "La suspensión se limita al proveedor afectado");
        var reopened = new StorefrontSessionManager(fixture.Store); await reopened.InitializeAsync();
        Check(!reopened.CanSynchronize("Epic"), "Reiniciar no omite una sesión pendiente de validar");
        await fixture.SqlAsync("INSERT INTO ProviderAccounts(Provider,ExternalAccountId,DisplayName,IsActive) VALUES('GOG','old-account','Anterior',1),('GOG','new-account','Nueva',0);");
        var original = await fixture.Store.CaptureStorefrontConnectionAsync("GOG", default);
        await fixture.SqlAsync("UPDATE ProviderAccounts SET IsActive=0 WHERE Provider='GOG'; UPDATE ProviderAccounts SET IsActive=1 WHERE Provider='GOG' AND ExternalAccountId='new-account';");
        await fixture.Store.RestoreStorefrontConnectionAsync(original, default);
        Check((await fixture.Store.GetStorefrontAccountAsync("GOG"))?.AccountId == "old-account", "Un fallo de activación puede restaurar la cuenta anterior sin eliminar su historial");
        var protectedValue = await fixture.Store.GetPreferenceAsync("storefront.epic.session.protected.v1");
        Check(protectedValue is not null && !protectedValue.Contains("sign-in"), "La asociación de perfil se guarda cifrada");
        await reopened.ForgetAsync("Epic", default);
        Check((await reopened.GetAsync("Epic")).AccountId is null && !reopened.CanSynchronize("Epic"), "Desconexión conserva el bloqueo hasta validar un nuevo acceso");
        Check(await fixture.ScalarAsync("SELECT COUNT(*) FROM GameCopyOwnership") == 0, "Abrir y desconectar sesiones vacías no inventa compras");
        await fixture.Store.SetPreferenceAsync("steam.webSession.protected.v1", Convert.ToBase64String(new byte[] { 1, 2, 3 }));
        var damagedLegacy = new StorefrontSessionManager(fixture.Store); await damagedLegacy.InitializeAsync();
        Check(!damagedLegacy.CanSynchronize("Steam"), "Una sesión Steam antigua ilegible exige reconexión sin impedir el arranque");
    }

    private static int RunStorefrontUiChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunStorefrontRuntimeChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} comprobaciones de tiendas y WebView2.");
            app.Shutdown(); return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); app?.Shutdown(); return 1; }
    }

    private static async Task RunStorefrontRuntimeChecksAsync()
    {
        await RunStorefrontChecksAsync();
        using var fixture = new TemporaryLibrary(); await fixture.Store.InitializeAsync();
        var sessions = new StorefrontSessionManager(fixture.Store);
        var profile = "checks-" + Guid.NewGuid().ToString("N");
        await sessions.SelectProfileAsync("Steam", profile, default);
        using var steam = new SteamWebApiClient(new HttpClient(new FakeHandler((_, _) => Json("{\"response\":{\"game_count\":0,\"games\":[]}}"))));
        using var epic = new EpicApiClient(new HttpClient(new FakeHandler((_, _) => throw new Exception("No se esperaba acceso Epic"))));
        var accounts = new StorefrontAccountService(steam, epic);
        using var view = new StorefrontBrowserView(fixture.Store, sessions, accounts, _ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);
        var desktop = new Grid(); desktop.Children.Add(view);
        var window = new Window { Title = "LauncherLess · Tiendas (comprobaciones)", Content = desktop, Width = 1280, Height = 800 };
        window.SetResourceReference(Control.BackgroundProperty, "CanvasBrush"); window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        window.Show();
        StorefrontWebViewHost? host = null;
        try
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            // Install a fully local transport before the first Navigate; no account or Internet is used.
            host = (StorefrontWebViewHost)typeof(StorefrontBrowserView).GetMethod("CreateHost", flags)!.Invoke(view, ["Steam", profile])!;
            var pages = (Dictionary<string, StorefrontWebViewHost>)typeof(StorefrontBrowserView).GetField("_pages", flags)!.GetValue(view)!;
            pages["Steam"] = host;
            var environment = await sessions.EnvironmentAsync("Steam", profile);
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
                if (initialized.IsSuccess) InstallFixture(host.View.CoreWebView2, environment);
            };
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.PageCompleted += () => loaded.TrySetResult();
            await view.EnsureInitialPageAsync();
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
            await sessions.BindAsync("Steam", profile, "76561198000000001", "Cuenta sintética", core, default);
            await sessions.ObserveAsync("Steam", core, default);
            Check(sessions.CanSynchronize("Steam"), "Cookies iguales mantienen habilitada la conexión verificada");
            communityCookie.Value = "changed-community-session"; core.CookieManager.AddOrUpdateCookie(communityCookie);
            await sessions.ObserveAsync("Steam", core, default);
            Check(!sessions.CanSynchronize("Steam"), "Cambiar solamente Steam Community también suspende la conexión compartida");
            await sessions.BindAsync("Steam", profile, "76561198000000001", "Cuenta sintética", core, default);
            cookie.Value = "different-synthetic-session"; core.CookieManager.AddOrUpdateCookie(cookie);
            await sessions.ObserveAsync("Steam", core, default);
            Check(!sessions.CanSynchronize("Steam"), "Cambiar la sesión suspende la sincronización antes de activar otra cuenta");
            var persisted = new StorefrontSessionManager(fixture.Store); await persisted.InitializeAsync();
            Check(!persisted.CanSynchronize("Steam"), "El bloqueo por cookies cambiadas sobrevive a reinicio");
            await sessions.BindAsync("Steam", profile, "76561198000000001", "Cuenta sintética", core, default);
            Check(!sessions.SynchronizationToken("Steam").IsCancellationRequested, "Activar una sesión válida habilita trabajos nuevos con un token sin cancelar");
            var candidateProfile = "checks-" + Guid.NewGuid().ToString("N");
            var candidate = (StorefrontWebViewHost)typeof(StorefrontBrowserView).GetMethod("CreateHost", flags)!.Invoke(view, ["Steam", candidateProfile])!;
            var candidates = (Dictionary<string, StorefrontWebViewHost>)typeof(StorefrontBrowserView).GetField("_candidates", flags)!.GetValue(view)!;
            candidates["Steam"] = candidate;
            typeof(StorefrontBrowserView).GetMethod("Select", flags)!.Invoke(view, [candidate]);
            var candidateEnvironment = await sessions.EnvironmentAsync("Steam", candidateProfile);
            await candidate.View.EnsureCoreWebView2Async(candidateEnvironment).WaitAsync(TimeSpan.FromSeconds(20));
            InstallFixture(candidate.View.CoreWebView2, candidateEnvironment);
            await candidate.InitializeAsync(candidate.Store.Home, default);
            await WaitStorefrontAsync(() => !candidate.Loading && candidate.View.CoreWebView2.Source == candidate.Store.Home.AbsoluteUri);
            await ((Task)typeof(StorefrontBrowserView).GetMethod("ValidateAsync", flags)!.Invoke(view, [true])!);
            Check(sessions.CanSynchronize("Steam") && (await sessions.GetAsync("Steam")).ProfileId == profile,
                "Validar un perfil provisional no sustituye ni suspende la cuenta anterior");
            await ((Task)typeof(StorefrontBrowserView).GetMethod("CancelCandidateAsync", flags)!.Invoke(view, null)!);
            Check(candidates.Count == 0 && pages["Steam"] == host && sessions.CanSynchronize("Steam"),
                "Cancelar el cambio restaura la página anterior sin perder su conexión");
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
            environments[StorefrontSessionManager.ProfilePath("Epic", delayedProfile)] = gate.Task;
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
            finally { gate.TrySetResult(epicEnvironment); WebProfileLifetime.Retire("Epic", delayedProfile); }
            var dialogProfile = "checks-" + Guid.NewGuid().ToString("N");
            using (var dialogHost = new LauncherLess.Desktop.Services.Authentication.StoreWebViewHost("Steam", dialogProfile))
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
                    var popupField = typeof(LauncherLess.Desktop.Services.Authentication.StoreWebViewHost).GetField("_popups", flags)!;
                    var dialogPopups = (System.Collections.IDictionary)popupField.GetValue(dialogHost)!;
                    await WaitStorefrontAsync(() => dialogPopups.Count == 1);
                    await WaitStorefrontAsync(() => dialogPopups.Keys.Cast<Microsoft.Web.WebView2.Wpf.WebView2>().Single().CoreWebView2 is not null);
                    await dialogCore.ExecuteScriptAsync("window.authPopup.close();");
                    await WaitStorefrontAsync(() => dialogPopups.Count == 0);
                    Check(dialog.IsVisible, "Cerrar un popup del diálogo de autenticación mantiene abierto el diálogo");
                }
                finally { dialog.Close(); }
            }
            WebProfileLifetime.Retire("Steam", dialogProfile);
            var controller = new Grid();
            desktop.Children.Remove(view); controller.Children.Add(view); window.Content = controller; view.SetControllerMode(true);
            var navigation = (WrapPanel)typeof(StorefrontBrowserView).GetField("_controls", flags)!.GetValue(view)!;
            Check(navigation.Children.OfType<Button>().Count() == 5
                && navigation.Children.OfType<Button>().All(button => button.Content is FrameworkElement && button.Width == 48
                    && !string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(button))),
                "El navegador de tiendas con mando usa cinco iconos con controles amplios y nombres accesibles");
            Check(navigation.Children.OfType<Button>().Take(3).Select(button => (button.Content as TextBlock)?.Text).SequenceEqual(new[] { "←", "→", "↻" }),
                "Tiendas en consola reutiliza los símbolos de atrás, adelante y recargar del navegador");
            await view.OpenAsync("Steam");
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
            var output = Path.Combine("artifacts", "storefront-ui"); Directory.CreateDirectory(output);
            foreach (var (width, height, controllerMode, name) in new[] { (1280d, 800d, false, "desktop-dark"), (1280d, 720d, true, "controller-dark"), (1280d, 800d, false, "desktop-light") })
            {
                if (name.EndsWith("light", StringComparison.Ordinal))
                    typeof(MainWindow).GetMethod("ApplyTheme", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["light"]);
                view.SetControllerMode(controllerMode); window.Width = width; window.Height = height;
                window.UpdateLayout(); await Task.Delay(150);
                var image = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(window);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file);
                Check(host.ActualHeight > 250 && host.ActualWidth > 900, "La página mantiene espacio útil a " + name);
            }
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
            await WaitStorefrontAsync(() => host.IsBrowserInitialized && !host.Loading);
            core = host.RequireCore();
            Check(core.Source == host.Store.Home.AbsoluteUri && host.ProfileId == profile,
                "La recuperación vuelve a Steam con el mismo perfil aislado");
            Check((await core.ExecuteScriptAsync("document.querySelector('h1')?.textContent")) == "\"Tienda de prueba\"",
                "El navegador recuperado carga y ejecuta contenido en vez de quedar vacío");
            await core.Profile.ClearBrowsingDataAsync();
        }
        finally { window.Close(); view.Dispose(); WebProfileLifetime.Retire("Steam", profile); }
    }

    private static async Task WaitStorefrontAsync(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!ready()) { if (DateTime.UtcNow >= deadline) throw new TimeoutException("WebView2 no completó la ventana de prueba."); await Task.Delay(25); }
    }
}
