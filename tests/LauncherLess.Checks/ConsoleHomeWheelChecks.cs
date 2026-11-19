using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

internal static partial class Program
{
    // Console Home: the mouse wheel over the games rail moves the selection one game per notch.
    private static int RunConsoleHomeWheelChecks()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckConsoleHomeWheelAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} Console Home wheel checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app.Shutdown(); }
    }

    private static async Task CheckConsoleHomeWheelAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var launcher = Path.Combine(library.Root, "wheel-game.exe");
        await File.WriteAllBytesAsync(launcher, [0]);
        var launcherSql = launcher.Replace("'", "''", StringComparison.Ordinal);
        await library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
              (1,'Wheel One','Windows','','2026-01-01'),(2,'Wheel Two','Windows','','2026-01-01'),(3,'Wheel Three','Windows','','2026-01-01'),
              (4,'Wheel Four','Windows','','2026-01-01'),(5,'Wheel Five','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES
              (1,1,'Equipo','wheel-1','{launcherSql}'),(2,2,'Equipo','wheel-2','{launcherSql}'),(3,3,'Equipo','wheel-3','{launcherSql}'),
              (4,4,'Equipo','wheel-4','{launcherSql}'),(5,5,'Equipo','wheel-5','{launcherSql}');
            INSERT INTO Preferences(Key,Value) VALUES
              ('controller.override.Equipo.wheel-1','Full'),('controller.override.Equipo.wheel-2','Full'),('controller.override.Equipo.wheel-3','Full'),
              ('controller.override.Equipo.wheel-4','Full'),('controller.override.Equipo.wheel-5','Full');
            """);
        using var http = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(http);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, steam),
            new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { },
            offersMediaHandler: new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
            { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Field<T>(string name) => (T)typeof(ControllerWindow).GetField(name, flags)!.GetValue(window)!;
        window.Show();
        try
        {
            await Task.Delay(400);
            var profileId = await library.Store.GetActiveLocalProfileIdAsync();
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", flags)!.Invoke(window, [profileId, false])!;
            await WaitUntilAsync(() => Task.FromResult(Field<object?>("_loadingScreen") is null
                && Field<List<Button>>("_covers").Count >= 5 && Field<ScrollViewer?>("_homeGamesScrollViewer") is not null), TimeSpan.FromSeconds(30));
            await Task.Delay(800);
            var rail = Field<ScrollViewer>("_homeGamesScrollViewer");
            var items = Field<List<Button>>("_homeRailItems");
            var covers = Field<List<Button>>("_covers");
            var body = Field<ScrollViewer>("_bodyScroll");

            void Wheel(int delta) => rail.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
                { RoutedEvent = UIElement.PreviewMouseWheelEvent });
            int Focused() => System.Windows.Input.Keyboard.FocusedElement is Button button ? items.IndexOf(button) : -1;

            covers[0].Focus();
            await Task.Delay(100);
            var first = Focused();
            Check(first >= 0, "La primera portada de Inicio tiene el foco antes de girar la rueda");
            var bodyOffset = body.VerticalOffset;

            Wheel(-120);
            await Task.Delay(100);
            Check(Focused() == first + 1, "Girar la rueda hacia abajo pasa al juego siguiente");
            Wheel(-120);
            Wheel(-120);
            await Task.Delay(100);
            Check(Focused() == first + 3, "Cada paso de la rueda avanza un juego");
            Wheel(120);
            await Task.Delay(100);
            Check(Focused() == first + 2, "Girar la rueda hacia arriba vuelve al juego anterior");
            Wheel(-40);
            Wheel(-40);
            await Task.Delay(100);
            Check(Focused() == first + 2, "Un giro fino de la rueda o del touchpad no salta hasta sumar un paso");
            Wheel(-40);
            await Task.Delay(100);
            Check(Focused() == first + 3, "Los giros finos suman un paso completo");
            Wheel(-120 * 20);
            await Task.Delay(100);
            Check(Focused() == items.Count - 1, "La rueda se detiene en el último juego");
            Wheel(120 * 40);
            await Task.Delay(100);
            Check(Focused() == 0, "La rueda se detiene en el primer elemento de la barra");
            Check(Math.Abs(body.VerticalOffset - bodyOffset) < .5, "La rueda sobre la barra no desplaza la página");
        }
        finally { window.Close(); }
    }
}
