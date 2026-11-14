using System.Diagnostics;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static async Task RunProtocolLaunchChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var game = await AddSessionFixtureAsync(library, "", "Protocol fixture");
        var copy = game.Copies.Single() with
        {
            Store = "Steam", ExternalId = "123", InstallState = "Installed",
            LaunchTarget = "steam://rungameid/123"
        };
        var states = new List<GameLaunchSnapshot>();
        var launcher = new GameLaunchService(library.Store)
        {
            // The fixture replaces only protocol dispatch; observation is the production implementation.
            StartProtocolProcess = _ => Process.Start(new ProcessStartInfo(SessionFixtureExecutable)
                { Arguments = "--session-fixture-parent 3500", UseShellExecute = false, CreateNoWindow = true })
        };
        launcher.LaunchChanged += snapshot => { lock (states) states.Add(snapshot); };
        await launcher.LaunchAsync(game, copy);
        await WaitUntilAsync(() => Task.FromResult(launcher.ActiveGameLaunch?.Process is not null), TimeSpan.FromSeconds(6));
        Check(launcher.LatestLaunch?.State == GameLaunchState.GameObserved,
            "El protocolo observa al hijo del juego aunque el proceso despachador termine");
        Check(launcher.ActiveGameLaunch!.Process!.ProcessId != Environment.ProcessId,
            "El observador no confunde un proceso ya abierto con el juego recién iniciado");
        await Task.Delay(4500);
        Check(launcher.LatestLaunch?.State == GameLaunchState.GameObserved && launcher.HasActiveGameSession,
            "La salida del bootstrap sin ventana real no cancela la espera de un posible proceso sucesor");
        await launcher.StopTrackingAsync();
        Check(launcher.LatestLaunch?.State == GameLaunchState.Interrupted && !launcher.HasActiveGameSession,
            "Cancelar el seguimiento finaliza la espera sin dejar una sesión activa");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM PlaySessions") == 0,
            "La observación de Steam no suma sesiones locales a las horas del proveedor");
        lock (states) Check(states.All(state => state.State != GameLaunchState.WindowAvailable),
            "Un proceso sin ventana nunca provoca el relevo de la pantalla");

        var requested = DateTimeOffset.UtcNow.UtcTicks;
        var observer = new GameInstallationProcessObserver(library.Root, requested);
        using var outside = Process.Start(new ProcessStartInfo(SessionFixtureExecutable)
            { Arguments = "--session-fixture 1500", UseShellExecute = false, CreateNoWindow = true })!;
        await Task.Delay(200);
        Check(observer.Scan().Count == 0, "Un programa ajeno a la carpeta de instalación no cuenta como juego");
        await outside.WaitForExitAsync();
    }
}
