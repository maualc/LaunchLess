using LauncherLess.Desktop;
using Microsoft.Web.WebView2.Core;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Windows.Controls;

internal static partial class Program
{
    private static async Task CheckControllerBrowserLifecycleAsync(ControllerWindow window, string root)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object Field(string name) => typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
        void Set(string name, object value) => typeof(ControllerWindow).GetField(name, flags)!.SetValue(window, value);
        object? Invoke(string name, params object?[] args) => typeof(ControllerWindow).GetMethod(name, flags)!.Invoke(window, args);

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
}
