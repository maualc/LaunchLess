using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task CheckGameLaunchSceneAsync(TemporaryLibrary library, MainViewModel vm)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var artPath = Path.Combine(library.Root, "launch-art.png");
        var logoPath = Path.Combine(library.Root, "launch-logo.png");
        WriteLaunchFixture(artPath, false);
        WriteLaunchFixture(logoPath, true);
        await vm.RefreshAsync();
        var game = vm.Games.First() with { MetadataBackgroundPath = artPath, MetadataLogoPath = logoPath };
        vm.Games[vm.Games.IndexOf(vm.Games.First())] = game;
        var snapshot = new GameLaunchSnapshot("launch-scene-fixture", game.Id, 1, "fixture", game.Title,
            GameLaunchState.Requested, DateTimeOffset.UtcNow);
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await Task.Delay(1000);
            var changed = typeof(ControllerWindow).GetMethod("LauncherLaunchChanged", flags)!;
            var overlayField = typeof(ControllerWindow).GetField("_launchOverlay", flags)!;
            var shell = (FrameworkElement)typeof(ControllerWindow).GetField("_shell", flags)!.GetValue(window)!;
            changed.Invoke(window, [snapshot]);
            var scene = (GameLaunchScene)overlayField.GetValue(window)!;
            var cover = (GameLaunchCoverWindow)typeof(ControllerWindow).GetField("_launchCoverWindow", flags)!.GetValue(window)!;
            await Task.Delay(150);
            window.UpdateLayout();
            var bounds = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(window).Handle).Bounds;
            var scale = PresentationSource.FromVisual(cover)!.CompositionTarget!.TransformToDevice;
            Check(Math.Abs(scene.ActualWidth * scale.M11 - bounds.Width) < 2
                && Math.Abs(scene.ActualHeight * scale.M22 - bounds.Height) < 2 && cover.Topmost && !cover.ShowActivated,
                "Una ventana independiente cubre todo el monitor, sobre la barra de tareas y sin robar foco");
            var exterior = new Window { Width = 400, Height = 250, Topmost = true, ShowActivated = false, ShowInTaskbar = false };
            exterior.Show();
            try
            {
                await Task.Delay(250);
                Check(IsLaunchCoverAbove(cover, exterior), "Una ventana exterior topmost queda por debajo de la pantalla de lanzamiento");
            }
            finally { exterior.Close(); }
            Check(!shell.IsEnabled, "La biblioteca no recibe acciones detrás de la pantalla de lanzamiento");
            foreach (var state in new[] { GameLaunchState.WaitingForClient, GameLaunchState.WaitingForGame, GameLaunchState.GameObserved, GameLaunchState.Running })
            {
                changed.Invoke(window, [snapshot with { State = state }]);
                Check(ReferenceEquals(scene, overlayField.GetValue(window)),
                    $"{state} sin ventana conserva la pantalla y no reinicia la escena");
            }
            changed.Invoke(window, [snapshot with { State = GameLaunchState.WaitingForAccount, Detail = "Choose an account" }]);
            Check(ReferenceEquals(scene, overlayField.GetValue(window)) && !cover.Topmost,
                "Mientras el cliente espera una cuenta la pantalla de espera deja de ser topmost para no tapar su ventana");
            changed.Invoke(window, [snapshot with { State = GameLaunchState.WaitingForGame }]);
            Check(ReferenceEquals(scene, overlayField.GetValue(window)) && cover.Topmost,
                "Al elegir cuenta la pantalla de espera vuelve a cubrir el monitor");
            var images = Descendants(scene).OfType<Image>().ToArray();
            Check(images.Count(image => image.Source is BitmapSource) == 2, "La escena muestra el fondo y el logo del juego");
            var logo = images.Single(image => image.Source is BitmapSource bitmap && bitmap.PixelWidth < 1000);
            var center = logo.TranslatePoint(new Point(logo.ActualWidth / 2, logo.ActualHeight / 2), scene);
            Check(Math.Abs(center.X - scene.ActualWidth / 2) < 1 && Math.Abs(center.Y - scene.ActualHeight / 2) < 1,
                "El logo del título queda centrado en ambos ejes");
            var output = Environment.GetEnvironmentVariable("LAUNCHERLESS_LAUNCH_REVIEW");
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                SaveLaunchCapture(scene, Path.Combine(output, "console-launch.png"));
            }
            changed.Invoke(window, [snapshot with { State = GameLaunchState.TimedOut, Detail = "Synthetic startup timeout" }]);
            Check(overlayField.GetValue(window) is null && !cover.IsVisible && shell.IsEnabled,
                "Un arranque agotado cierra la pantalla y vuelve al inicio sin quedarse bloqueado");
            snapshot = snapshot with { LaunchId = "dismiss-attempt" };
            changed.Invoke(window, [snapshot]);
            typeof(ControllerWindow).GetMethod("DismissLaunchOverlayByUser", flags)!.Invoke(window, null);
            changed.Invoke(window, [snapshot with { State = GameLaunchState.WaitingForGame }]);
            Check(overlayField.GetValue(window) is null && shell.IsEnabled, "Ocultar la espera restaura la biblioteca y no se reabre con el siguiente estado");
            snapshot = snapshot with { LaunchId = "next-attempt" };
            changed.Invoke(window, [snapshot]);
            Check(overlayField.GetValue(window) is GameLaunchScene, "Un nuevo intento vuelve a mostrar su pantalla");
            changed.Invoke(window, [snapshot with { State = GameLaunchState.Ended }]);
            Check(overlayField.GetValue(window) is null && shell.IsEnabled, "Al terminar desaparece la pantalla y se restaura la biblioteca");

            snapshot = snapshot with { LaunchId = "focus-rejected" };
            changed.Invoke(window, [snapshot]);
            changed.Invoke(window, [snapshot with { State = GameLaunchState.WindowAvailable,
                Process = new GameProcessEvidence(-1, 0, "fixture", 1, false) }]);
            Check(overlayField.GetValue(window) is null && window.WindowState == WindowState.Minimized,
                "La espera se cierra aunque Windows rechace el foco del juego");
            changed.Invoke(window, [snapshot with { State = GameLaunchState.Running }]);
            Check(overlayField.GetValue(window) is null, "Un rechazo de foco no vuelve a abrir la espera");
            changed.Invoke(window, [snapshot with { State = GameLaunchState.Ended }]);

            var fallback = new GameLaunchScene(null, "A long game title without downloaded artwork", false, () => { }, () => { });
            fallback.Measure(new Size(1080, 700));
            fallback.Arrange(new Rect(0, 0, 1080, 700));
            fallback.UpdateLayout();
            Check(Descendants(fallback).OfType<TextBlock>().Any(text => text.Visibility == Visibility.Visible && text.Text.Contains("without downloaded")),
                "Sin imágenes se conserva el nombre legible sobre negro");
            if (!string.IsNullOrEmpty(output)) SaveLaunchCapture(fallback, Path.Combine(output, "missing-artwork.png"));
            fallback.Dispose();

            var dispatch = vm.GameLauncher.StartProtocolProcess;
            vm.GameLauncher.ReadSteamClient = () => new SteamClientSnapshot(null, true, 1);
            try
            {
                vm.GameLauncher.StartProtocolProcess = _ =>
                {
                    var start = new System.Diagnostics.ProcessStartInfo(SessionFixtureExecutable) { UseShellExecute = false };
                    start.ArgumentList.Add("--window-session-fixture");
                    start.ArgumentList.Add(game.Title);
                    return System.Diagnostics.Process.Start(start);
                };
                var copy = new GameCopy(77, game.Id, "Steam", "fixture", "steam://rungameid/77", "", AppContext.BaseDirectory, 0, null,
                    InstallState: "Installed");
                await vm.GameLauncher.LaunchAsync(game, copy);
                await Task.Delay(700);
                Check(overlayField.GetValue(window) is not null, "El splash de otro proceso sigue oculto bajo la pantalla independiente");
                await Task.Delay(9000);
                Check(overlayField.GetValue(window) is not null && window.WindowState != WindowState.Minimized,
                    "La espera sigue cubriendo el monitor durante un intervalo de arranque sin ninguna ventana de más de ocho segundos");
                await WaitUntilAsync(() => Task.FromResult(window.WindowState == WindowState.Minimized), TimeSpan.FromSeconds(20));
                Check(overlayField.GetValue(window) is null, "La ventana real del juego recibe el relevo y se cierra la pantalla de espera");
                await Task.Delay(10000);
                Check(vm.GameLauncher.HasActiveGameSession && overlayField.GetValue(window) is null && window.WindowState == WindowState.Minimized,
                    "Minimizar el juego durante más de ocho segundos no finaliza la sesión ni reabre la espera");
                await vm.GameLauncher.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
                await WaitUntilAsync(() => Task.FromResult(window.WindowState != WindowState.Minimized), TimeSpan.FromSeconds(5));
                Check(overlayField.GetValue(window) is null && shell.IsEnabled
                    && Equals(typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window), "Inicio"),
                    "Al cerrar el juego real de prueba vuelve Inicio y no reaparece la pantalla de espera");
            }
            finally { vm.GameLauncher.StartProtocolProcess = dispatch; }
        }
        finally { window.Close(); }

        var desktop = new MainWindow(library.DatabasePath)
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        desktop.Show();
        try
        {
            await desktop.Initialization.WaitAsync(TimeSpan.FromSeconds(30));
            var changed = typeof(MainWindow).GetMethod("MainGameLaunchChanged", flags)!;
            var statusField = typeof(MainWindow).GetField("_gameLaunchStatusWindow", flags)!;
            changed.Invoke(desktop, [snapshot with { State = GameLaunchState.Requested }]);
            var status = (Window)statusField.GetValue(desktop)!;
            Check(status.Content is GameLaunchScene && status.Topmost && !status.ShowInTaskbar,
                "Desktop usa una pantalla independiente que permanece por encima de las otras ventanas");
            changed.Invoke(desktop, [snapshot with { State = GameLaunchState.Running }]);
            Check(ReferenceEquals(status, statusField.GetValue(desktop)) && status.IsVisible,
                "Desktop sigue esperando cuando el proceso no tiene ventana");
            changed.Invoke(desktop, [snapshot with { State = GameLaunchState.Ended }]);
            Check(statusField.GetValue(desktop) is null && !status.IsVisible,
                "Desktop retira la escena cuando termina el lanzamiento");
            await CheckLaunchWindowReadinessAsync();
        }
        finally
        {
            typeof(MainWindow).GetField("_allowExit", flags)!.SetValue(desktop, true);
            typeof(MainWindow).GetField("_sessionsStopped", flags)!.SetValue(desktop, true);
            desktop.Close();
        }
    }

    private static int RunWindowSessionFixture(string title)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var splash = new Window { Width = 400, Height = 230, WindowStyle = WindowStyle.None,
            Background = Brushes.DarkSlateBlue, Content = new TextBlock { Text = "Synthetic startup splash", FontSize = 24 } };
        Window? game = null;
        var hideSplash = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        hideSplash.Tick += (_, _) => { hideSplash.Stop(); splash.Close(); };
        var start = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10500) };
        start.Tick += (_, _) =>
        {
            start.Stop();
            game = new Window { Width = 600, Height = 330, Title = title, Background = Brushes.DarkGreen };
            game.Show();
        };
        var minimize = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(24) };
        minimize.Tick += (_, _) => { minimize.Stop(); if (game is not null) game.WindowState = WindowState.Minimized; };
        var restore = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(34) };
        restore.Tick += (_, _) => { restore.Stop(); if (game is not null) game.WindowState = WindowState.Normal; };
        var close = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(37) };
        close.Tick += (_, _) => { close.Stop(); game?.Close(); app.Shutdown(); };
        splash.Show();
        hideSplash.Start();
        start.Start();
        minimize.Start();
        restore.Start();
        close.Start();
        app.Run();
        return 0;
    }

    private static bool IsLaunchCoverAbove(Window cover, Window exterior)
    {
        var coverHandle = new System.Windows.Interop.WindowInteropHelper(cover).Handle;
        var exteriorHandle = new System.Windows.Interop.WindowInteropHelper(exterior).Handle;
        for (var current = LaunchGetTopWindow(0); current != 0; current = LaunchGetWindow(current, 2))
        {
            if (current == coverHandle) return true;
            if (current == exteriorHandle) return false;
        }
        return false;
    }

    private static async Task CheckLaunchWindowReadinessAsync()
    {
        var splash = new Window { Width = 400, Height = 230, Title = "Startup Game", WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false };
        splash.Show();
        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(splash).Handle;
            Check(!GameWindowReadiness.IsMainGameWindow(handle, "Startup Game"), "Un splash con el mismo título del juego no libera la pantalla de lanzamiento");
        }
        finally { splash.Close(); }
        var game = new Window { Width = 500, Height = 300, Title = "Synthetic windowed game", ShowActivated = false, ShowInTaskbar = false };
        game.Show();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var evidence = new GameProcessEvidence(process.Id, process.StartTime.ToUniversalTime().Ticks,
            process.MainModule!.FileName!, new System.Windows.Interop.WindowInteropHelper(game).Handle, false);
        var readiness = new GameWindowReadiness(game.Title);
        Check(!readiness.IsReady(evidence), "La primera ventana transitoria no se considera lista inmediatamente");
        await Task.Delay(2200);
        Check(!readiness.IsReady(evidence), "El título del juego no permite saltar la espera a los dos segundos");
        await Task.Delay(10000);
        Check(readiness.IsReady(evidence), "Un juego en ventana estable y receptivo también puede mostrarse");
        var returned = false;
        var returnedWhileStarting = false;
        using var watch = new GameLaunchLifetimeWatch(() => returned = true);
        using var startupWatch = new GameLaunchLifetimeWatch(() => returnedWhileStarting = true);
        startupWatch.Observe(new("startup-gap", 1, 1, "fixture", "Fixture", GameLaunchState.GameObserved, DateTimeOffset.UtcNow, Process: evidence));
        watch.Observe(new("window-lifetime", 1, 1, "fixture", "Fixture", GameLaunchState.Running, DateTimeOffset.UtcNow, Process: evidence));
        game.Close();
        await WaitUntilAsync(() => Task.FromResult(returned), TimeSpan.FromSeconds(11));
        Check(returned, "Cerrar la ventana devuelve al inicio aunque su proceso auxiliar siga vivo");
        Check(!returnedWhileStarting, "El cierre de una ventana de arranque no se confunde con el cierre de un juego ya listo");
        var config = new Window { Width = 500, Height = 300, Title = "Synthetic game Configuration", ShowActivated = false, ShowInTaskbar = false };
        config.Show();
        try
        {
            Check(!GameWindowReadiness.IsMainGameWindow(new System.Windows.Interop.WindowInteropHelper(config).Handle, "Synthetic game"),
                "Un diálogo de configuración con título y bordes no se considera el juego listo");
        }
        finally { config.Close(); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetTopWindow")]
    private static extern nint LaunchGetTopWindow(nint window);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindow")]
    private static extern nint LaunchGetWindow(nint window, uint command);

    private static void SaveLaunchCapture(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)element.ActualWidth, (int)element.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static void WriteLaunchFixture(string path, bool logo)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            if (logo)
            {
                var text = new FormattedText("SYNTHETIC GAME", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), 66, Brushes.White, 1);
                drawing.DrawText(text, new Point(24, 36));
            }
            else
            {
                drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(28, 53, 76)), null, new Rect(0, 0, 1600, 900));
                drawing.DrawEllipse(new SolidColorBrush(Color.FromRgb(193, 111, 65)), null, new Point(1200, 390), 480, 650);
            }
        }
        var bitmap = new RenderTargetBitmap(logo ? 1000 : 1600, logo ? 160 : 900, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
