using LauncherLess.Desktop;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunTrayMemoryChecks()
    {
        Application? app = null;
        try
        {
            LocalizationService.SetLanguage("es-ES");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunTrayMemoryChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} comprobaciones de memoria en la bandeja.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app?.Shutdown(); }
    }

    private static async Task RunTrayMemoryChecksAsync()
    {
        CheckTrimmerReturnsLargeObjectMemory();

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        var imagePath = Path.Combine(library.Root, "tray-memory.png");
        await WritePngAsync(imagePath);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var livesOnlyInTray = typeof(MainWindow).GetProperty("LivesOnlyInTray", flags)!;
        var window = new MainWindow(library.DatabasePath) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            bool InTray() => (bool)livesOnlyInTray.GetValue(window)!;
            Check(!InTray(), "Una ventana visible no cuenta como residente solo en la bandeja");

            await PreparedImageCache.PreloadAsync(imagePath, 32, CancellationToken.None);
            Check(PreparedImageCache.RetainedBytes > 0, "La caché de imágenes retiene la portada decodificada de la prueba");

            // Showing the window again before the delay ends cancels the release.
            window.Close();
            Check(!window.IsVisible && InTray(), "Cerrar la ventana la oculta y la deja solo en la bandeja");
            await Task.Delay(1000);
            window.Show();
            Check(!InTray(), "Mostrar de nuevo la ventana desde la bandeja deja de contarla como oculta");
            await Task.Delay(6000);
            Check(PreparedImageCache.RetainedBytes > 0, "Volver a mostrar la ventana antes del plazo no vacía las imágenes que usa");

            // Staying hidden releases what only served the screen nobody sees.
            window.Close();
            await WaitUntilAsync(() => PreparedImageCache.RetainedBytes == 0, TimeSpan.FromSeconds(12));
            Check(PreparedImageCache.RetainedBytes == 0, "Tras unos segundos en la bandeja se sueltan las imágenes decodificadas retenidas");

            // The window still comes back working: the images are decoded again on demand.
            window.Show();
            await Task.Delay(200);
            await PreparedImageCache.PreloadAsync(imagePath, 32, CancellationToken.None);
            Check(window.IsVisible && PreparedImageCache.RetainedBytes > 0,
                "La ventana restaurada desde la bandeja vuelve a decodificar sus imágenes");

            // GameDescription WebView2 must not stay alive when returning to Library Home, minimizing, or hiding to tray.
            var shouldShowDescription = typeof(MainWindow).GetMethod("ShouldShowDesktopDescription", flags)!;
            Check(!(bool)shouldShowDescription.Invoke(window, null)!,
                "La descripción WebView2 permanece desactivada en el inicio de Biblioteca");

            // Returning from a Desktop-launched game must not pop MainWindow over an open ControllerWindow.
            var openControllerMode = typeof(MainWindow).GetMethod("OpenControllerMode", flags)!;
            var returnHome = typeof(MainWindow).GetMethod("ReturnHomeAfterGameLaunch", flags)!;
            var launchLifetimeField = typeof(MainWindow).GetField("_launchLifetime", flags)!;
            var controllerWindowField = typeof(MainWindow).GetField("_controllerWindow", flags)!;
            launchLifetimeField.SetValue(window, new GameLaunchLifetimeWatch(() => { }));
            openControllerMode.Invoke(window, [false]);
            var controller = (ControllerWindow?)controllerWindowField.GetValue(window);
            Check(controller is not null && launchLifetimeField.GetValue(window) is null,
                "Abrir Modo consola cancela el vigilante de lanzamiento de Escritorio");
            window.Hide();
            returnHome.Invoke(window, null);
            Check(!window.IsVisible,
                "ReturnHomeAfterGameLaunch no vuelve a mostrar Escritorio encima de Modo consola");
            controller?.Close();
            await WaitUntilAsync(() => controllerWindowField.GetValue(window) is null, TimeSpan.FromSeconds(10));
            Check(SdlGamepadBackend.SharedRefCountForTesting == 0,
                "Cerrar Modo consola libera el backend compartido de SDL3");

            // Ambient background stops rendering whenever its host window is minimized or hidden.
            var ambientHost = new Window { Width = 320, Height = 180, Left = -10000, Top = -10000, ShowInTaskbar = false };
            var ambient = new ConsoleAmbientBackground { StyleId = "black-stars", PauseWhenWindowInactive = false };
            ambientHost.Content = ambient;
            ambient.SetPlaybackEnabled(true);
            ambientHost.Show();
            try
            {
                await WaitUntilAsync(() => ambient.IsAnimatingForTesting, TimeSpan.FromSeconds(5));
                Check(ambient.IsAnimatingForTesting, "El fondo animado de consola se activa cuando su ventana está visible");
                ambientHost.WindowState = WindowState.Minimized;
                await WaitUntilAsync(() => !ambient.IsAnimatingForTesting, TimeSpan.FromSeconds(5));
                Check(!ambient.IsAnimatingForTesting, "El fondo animado se pausa automáticamente al minimizar su ventana");
                ambientHost.WindowState = WindowState.Normal;
                await WaitUntilAsync(() => ambient.IsAnimatingForTesting, TimeSpan.FromSeconds(5));
                ambientHost.Hide();
                await WaitUntilAsync(() => !ambient.IsAnimatingForTesting, TimeSpan.FromSeconds(5));
                Check(!ambient.IsAnimatingForTesting, "El fondo animado se pausa automáticamente al ocultar su ventana");
            }
            finally
            {
                ambient.Dispose();
                ambientHost.Close();
            }
        }
        finally
        {
            typeof(MainWindow).GetField("_allowExit", flags)!.SetValue(window, true);
            typeof(MainWindow).GetField("_sessionsStopped", flags)!.SetValue(window, true);
            window.Close();
        }
    }

    private static void CheckTrimmerReturnsLargeObjectMemory()
    {
        // A large buffer that was touched and then dropped is the memory a closed window leaves behind after its background work.
        var buffer = new byte[96 * 1024 * 1024];
        for (var offset = 0; offset < buffer.Length; offset += 4096) buffer[offset] = 1;
        var holding = Environment.WorkingSet;
        GC.KeepAlive(buffer);
        buffer = null;

        MemoryTrimmer.Trim();
        var afterTrim = Environment.WorkingSet;
        Check(holding - afterTrim > 64L * 1024 * 1024,
            $"Recortar la memoria devuelve a Windows el buffer grande ya liberado ({holding / 1048576} MiB -> {afterTrim / 1048576} MiB)");
    }
}
