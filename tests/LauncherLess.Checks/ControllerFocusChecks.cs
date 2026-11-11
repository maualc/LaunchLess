using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunControllerHomeFocusChecks(bool navigationOnly = false, bool accessibilityOnly = false, bool entryAnimationOnly = false, bool backgroundOnly = false, bool browserLifecycleOnly = false, bool screenshotsOnly = false)
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunControllerHomeFocusChecksAsync(navigationOnly, accessibilityOnly, entryAnimationOnly, backgroundOnly, browserLifecycleOnly, screenshotsOnly);
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} comprobaciones de {(screenshotsOnly ? "capturas en Inicio" : browserLifecycleOnly ? "ciclo de vida del navegador" : backgroundOnly ? "fondos de consola" : entryAnimationOnly ? "animación de entrada en consola" : accessibilityOnly ? "accesibilidad en consola" : navigationOnly ? "navegación entre Perfil y Ajustes" : "foco de carátulas en Inicio")}.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task RunControllerHomeFocusChecksAsync(bool navigationOnly, bool accessibilityOnly, bool entryAnimationOnly, bool backgroundOnly, bool browserLifecycleOnly, bool screenshotsOnly)
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        if (accessibilityOnly) await library.Store.SetPreferenceAsync(ConsoleAccessibilitySettings.TextScaleKey, "150");
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Focus One','Windows','','2026-01-01'),(2,'Focus Two','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Equipo','focus-one',''),(2,2,'Equipo','focus-two','');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Equipo.focus-one','Full'),('controller.override.Equipo.focus-two','Full');
            """);
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steam = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        if (screenshotsOnly)
        {
            await CheckConsoleHomeScreenshotsAsync(library, vm);
            return;
        }
        if (entryAnimationOnly)
        {
            await CheckControllerEntryAnimationAsync(library.Store, vm);
            return;
        }
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { });
        if (accessibilityOnly)
        {
            var shell = (FrameworkElement)typeof(ControllerWindow).GetField("_shell",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
            Check(shell.Visibility == Visibility.Hidden, "La consola espera las preferencias antes de mostrar texto");
            shell.IsVisibleChanged += (_, _) =>
            {
                if (shell.IsVisible) Check(window.FontSize == 36,
                    "El primer contenido visible ya tiene el tamaño guardado al 150%");
            };
        }
        window.Show();
        try
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            if (browserLifecycleOnly)
            {
                await CheckControllerBrowserLifecycleAsync(window, library.Root);
                return;
            }
            var coversField = typeof(ControllerWindow).GetField("_covers", flags)!;
            await WaitUntilAsync(() => Task.FromResult(((System.Collections.IList)coversField.GetValue(window)!).Count == 2), TimeSpan.FromSeconds(10));
            await Task.Delay(180);

            if (backgroundOnly)
            {
                await CheckControllerBackgroundAsync(window, library.Store, vm, library.DatabasePath);
                return;
            }

            if (accessibilityOnly)
            {
                await CheckControllerAccessibilityAsync(window, flags);
                return;
            }

            if (navigationOnly)
            {
                await CheckControllerNavigationFocusAsync(window, flags);
                return;
            }

            var covers = ((System.Collections.IList)coversField.GetValue(window)!).Cast<Button>().ToArray();
            covers[0].Focus();
            await Task.Delay(150);
            typeof(ControllerWindow).GetMethod("Input", flags)!.Invoke(window, [ControllerAction.Right]);
            await Task.Delay(35);
            window.UpdateLayout();

            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, covers[1]),
                "Mover a la derecha enfoca la portada siguiente");
            var scale = ((TransformGroup)covers[1].RenderTransform).Children.OfType<ScaleTransform>().Single();
            Check(scale.HasAnimatedProperties && scale.ScaleX is > 1 and < 1.25,
                "La portada de destino se observa a mitad de la animación de selección");
            CheckFocusFrameMatches(covers[1], window, flags, "durante la ampliación");

            await Task.Delay(160);
            window.UpdateLayout();
            Check(Math.Abs(scale.ScaleX - 1.25) < .001, "La portada alcanza su escala seleccionada");
            CheckFocusFrameMatches(covers[1], window, flags, "al terminar la ampliación");
            Check(!(bool)typeof(ControllerWindow).GetField("_homeCoverFocusFollowActive", flags)!.GetValue(window)!,
                "El seguimiento del marco termina junto con la animación de la portada");
        }
        finally
        {
            window.Close();
            await vm.Downloads.DisposeAsync();
        }
    }

    private static async Task CheckControllerNavigationFocusAsync(ControllerWindow window,
        System.Reflection.BindingFlags flags)
    {
        var navigation = (Dictionary<string, Button>)typeof(ControllerWindow).GetField("_navButtons", flags)!.GetValue(window)!;
        var screen = typeof(ControllerWindow).GetField("_screen", flags)!;
        var scroll = (ScrollViewer)typeof(ControllerWindow).GetField("_bodyScroll", flags)!.GetValue(window)!;
        for (var round = 0; round < 3; round++)
        {
            foreach (var destination in new[] { "Perfil", "Ajustes" })
            {
                var previousOffset = scroll.VerticalOffset;
                Check(navigation[destination].Focus(), $"El botón {destination} recibe foco antes del clic");
                if (Equals(screen.GetValue(window), "Perfil"))
                    Check(Math.Abs(scroll.VerticalOffset - previousOffset) < .01,
                        "Enfocar la navegación superior no desplaza el contenido de Perfil");
                navigation[destination].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await Task.Delay(180);
                window.UpdateLayout();
                Check(Equals(screen.GetValue(window), destination) && window.IsVisible,
                    $"La navegación con foco abre {destination} sin cerrar la ventana (vuelta {round + 1})");

                if (destination == "Perfil")
                {
                    var search = (Button)typeof(ControllerWindow).GetField("_searchButton", flags)!.GetValue(window)!;
                    Check(search.Focus(), "Buscar recibe foco fuera del contenido desplazable de Perfil");
                }
            }
        }
    }

    private static void CheckFocusFrameMatches(Button cover, ControllerWindow window,
        System.Reflection.BindingFlags flags, string phase)
    {
        var root = (FrameworkElement)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
        var expected = cover.TransformToAncestor(root).TransformBounds(new Rect(cover.RenderSize));
        expected.Inflate(3, 3);
        var actual = (Rect)typeof(ControllerWindow).GetField("_focusRect", flags)!.GetValue(window)!;
        var focusTarget = typeof(ControllerWindow).GetField("_focusTarget", flags)!.GetValue(window);
        var frame = (Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
        var rendered = new Rect(Canvas.GetLeft(frame), Canvas.GetTop(frame), frame.Width, frame.Height);
        Check(ReferenceEquals(focusTarget, cover), "El destino del marco es la portada enfocada " + phase);
        Check(Math.Abs(actual.Left - expected.Left) < .75 && Math.Abs(actual.Top - expected.Top) < .75
            && Math.Abs(actual.Width - expected.Width) < .75 && Math.Abs(actual.Height - expected.Height) < .75,
            "La geometría calculada del marco coincide con la portada " + phase);
        Check(Math.Abs(rendered.Left - expected.Left) < .75 && Math.Abs(rendered.Top - expected.Top) < .75
            && Math.Abs(rendered.Width - expected.Width) < .75 && Math.Abs(rendered.Height - expected.Height) < .75,
            $"El marco visible coincide con la portada {phase}: expected {expected}, got {rendered}");
    }

}
