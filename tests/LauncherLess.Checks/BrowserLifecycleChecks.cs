using LauncherLess.Desktop;
using Microsoft.Web.WebView2.Core;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

internal static partial class Program
{
    private static async Task CheckControllerBrowserLifecycleAsync(ControllerWindow window, string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object Field(string name) => typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
        void Set(string name, object value) => typeof(ControllerWindow).GetField(name, flags)!.SetValue(window, value);
        object? Invoke(string name, params object?[] args) => typeof(ControllerWindow).GetMethod(name, flags)!.Invoke(window, args);

        const string profileTag = "quick-profile-card:";
        IEnumerable<Button> Profiles() => ControllerDescendants(window).OfType<Button>()
            .Where(button => (button.Tag as string)?.StartsWith(profileTag, StringComparison.Ordinal) == true);
        await WaitUntilAsync(() => Task.FromResult(Profiles().Any()), TimeSpan.FromSeconds(10));
        await (Task)Invoke("EnterConsoleProfileAsync", ((string)Profiles().First().Tag)[profileTag.Length..], false)!;
        await WaitUntilAsync(() => Task.FromResult(Field("_entryOverlay") is null && Field("_loadingScreen") is null),
            TimeSpan.FromSeconds(10));

        var tabs = (IList)Field("_browserTabs");
        var strip = (StackPanel)Field("_browserTabStrip");
        var pages = (Grid)Field("_browserPages");
        var newTab = (Button)Field("_browserNewTabButton");
        // Never read or write the user's browser session or WebView2 profile.
        Set("_browserSessionPath", Path.Combine(root, "browser-session.bin"));
        for (var round = 0; round < 3; round++)
        {
            await (Task)Invoke("CreateBrowserTabAsync", null, false, 0)!;
            await (Task)Invoke("CreateBrowserTabAsync", null, false, 0)!;
            Check(tabs.Count == 2 && strip.Children.Count == 3 && ReferenceEquals(strip.Children[^1], newTab),
                $"Reabrir el navegador conserva las pestañas delante del botón más (vuelta {round + 1})");
            Invoke("SelectBrowserTab", tabs[0], false);
            if (round == 0)
            {
                Invoke("SetBrowserReadyState", true);
                var active = tabs[0]!;
                var background = tabs[1]!;
                var loading = active.GetType().GetProperty("IsLoading")!;
                FrameworkElement Indicator(object tab) =>
                    (FrameworkElement)tab.GetType().GetProperty("LoadingIndicator")!.GetValue(tab)!;
                loading.SetValue(active, true);
                loading.SetValue(background, true);
                Invoke("UpdateBrowserStatus");
                Check(Indicator(active).Visibility == Visibility.Visible && Indicator(background).Visibility == Visibility.Visible
                    && ((FrameworkElement)Field("_browserStatusCard")).Visibility == Visibility.Collapsed,
                    "La carga se muestra en cada pestaña, incluida la de fondo, sin cubrir la página");
                loading.SetValue(active, false);
                Invoke("UpdateBrowserStatus");
                Check(Indicator(active).Visibility == Visibility.Collapsed && Indicator(background).Visibility == Visibility.Visible,
                    "Completar una navegación solo detiene el indicador de su pestaña");
            }
            var previousTabs = tabs.Cast<object>().ToArray();
            Invoke("ReleaseControllerBrowser");
            Check(tabs.Count == 0 && pages.Children.Count == 0 && previousTabs.All(tab => (bool)tab.GetType().GetProperty("IsDisposed")!.GetValue(tab)!),
                "Salir libera todos los controles de las pestañas");
            Check(strip.Children.Count == 1 && ReferenceEquals(strip.Children[0], newTab),
                "Salir conserva el botón más para la próxima apertura");
            Invoke("DisposeControllerBrowser");
            Check(strip.Children.Count == 1 && ReferenceEquals(strip.Children[0], newTab),
                "Repetir la limpieza conserva la estructura del navegador");
        }

        // Exercise real WebView2 initialization after release with an isolated profile.
        for (var round = 0; round < 2; round++)
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, $"browser-profile-{round}"));
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
            Set("_screen", "Navegador");
            typeof(ControllerWindow).GetMethod("Render", flags, null, Type.EmptyTypes, null)!.Invoke(window, null);
            await (Task)Invoke("CreateBrowserTabAsync", null, true, 0)!;
            var tab = tabs[0]!;
            tab.GetType().GetProperty("Url")!.SetValue(tab, ""); // No network navigation required.
            Set("_browserEnvironment", environment);
            Set("_browserSessionLoaded", true);
            try
            {
                await ((Task)Invoke("InitializeControllerBrowserAsync", Field("_browserInitializationGeneration"))!).WaitAsync(TimeSpan.FromSeconds(30));
                Check((bool)tab.GetType().GetProperty("IsInitialized")!.GetValue(tab)! && (bool)Field("_browserReady") && !(bool)Field("_browserStartupFailed"),
                    $"WebView2 vuelve a funcionar después de liberar el navegador (vuelta {round + 1})");
                if (round == 0)
                {
                    var tabView = (Microsoft.Web.WebView2.Wpf.WebView2CompositionControl)tab.GetType().GetProperty("View")!.GetValue(tab)!;
                    Check(tabView.FocusVisualStyle is null
                        && (bool)Invoke("IsWebViewFocusTarget", tabView)!
                        && !(bool)Invoke("IsWebViewFocusTarget", newTab)!,
                        "La página web del navegador elimina el estilo de foco WPF y se excluye del marco exterior de consola");
                    await CheckBrowserPageTypingAsync(window, tabView, root);
                    var sessions = new LauncherLess.Desktop.Services.Storefronts.StorefrontSessionManager(
                        new LauncherLess.Desktop.Infrastructure.LibraryStore(Path.Combine(root, "storefront-focus.db")),
                        Path.Combine(root, "storefront-profiles"));
                    using var storefrontHost = new LauncherLess.Desktop.Services.Storefronts.StorefrontWebViewHost(sessions, "Steam", "focus-check");
                    Check(storefrontHost.FocusVisualStyle is null && storefrontHost.View.FocusVisualStyle is null
                        && (bool)Invoke("IsWebViewFocusTarget", storefrontHost.View)!,
                        "La vista web de Tiendas elimina el estilo de foco WPF y se excluye del marco exterior de consola");
                }
            }
            finally
            {
                Invoke("ReleaseControllerBrowser");
                await exited.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
        }
    }

    private static async Task CheckBrowserPageTypingAsync(ControllerWindow window, Microsoft.Web.WebView2.Wpf.WebView2CompositionControl view, string root)
    {
        var core = view.CoreWebView2;
        const string host = "keyboard.launcherless.test";
        var folder = Directory.CreateDirectory(Path.Combine(root, "browser-keyboard-fixture")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "index.html"), """<!doctype html><input id="search" type="search">""");
        core.SetVirtualHostNameToFolderMapping(host, folder, CoreWebView2HostResourceAccessKind.DenyCors);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void PageLoaded(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess) loaded.TrySetResult();
        }
        core.NavigationCompleted += PageLoaded;
        try
        {
            core.Navigate($"https://{host}/index.html");
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { core.NavigationCompleted -= PageLoaded; }

        window.Activate();
        window.UpdateLayout();
        view.Focus();
        await core.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", """{"enabled":true}""");
        await core.ExecuteScriptAsync("document.getElementById('search').focus()");
        await WaitUntilAsync(async () => await core.ExecuteScriptAsync(
            "document.hasFocus() && document.activeElement?.id === 'search'") == "true", TimeSpan.FromSeconds(5));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(ControllerWindow).GetMethod("ShowBrowserKeyboard", flags)!.Invoke(window, [false]);
        var handleKey = typeof(ControllerWindow).GetMethod("HandleBrowserPhysicalKey", flags)!;
        bool Press(Key key) => (bool)handleKey.Invoke(window, [new KeyEventArgs(
            Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, Environment.TickCount, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent }])!;
        Check(Press(Key.Right), "Las flechas seleccionan una tecla en el teclado de la página web");

        var typingReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void ReportTyping(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (args.TryGetWebMessageAsString() == """{"type":"textFieldTyping"}""") typingReported.TrySetResult();
        }
        core.WebMessageReceived += ReportTyping;
        try
        {
            await WaitUntilAsync(async () =>
            {
                if (typingReported.Task.IsCompleted) return true;
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                    """{"type":"keyDown","key":"m","code":"KeyM","text":"m","windowsVirtualKeyCode":77}""");
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
                    """{"type":"keyUp","key":"m","code":"KeyM","windowsVirtualKeyCode":77}""");
                return typingReported.Task.IsCompleted;
            }, TimeSpan.FromSeconds(5));
            Check(await core.ExecuteScriptAsync("document.getElementById('search').value.includes('m')") == "true" && !Press(Key.Enter),
                "Tras escribir en el campo de una página real, Intro vuelve a llegar a la página");
        }
        finally { core.WebMessageReceived -= ReportTyping; }
    }
}
