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
            ReadSteamClient = () => new SteamClientSnapshot(null, true, 1),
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

        await RunSteamAccountChooserChecksAsync(library, game, copy);

        // Missing Steam / Epic client must fail immediately before trying to start any protocol process
        var dispatchedWhenMissing = 0;
        var missingClientLauncher = new GameLaunchService(library.Store)
        {
            ReadSteamClient = () => new SteamClientSnapshot(null, false, 0),
            IsProtocolAvailable = _ => false,
            StartProtocolProcess = _ => { dispatchedWhenMissing++; return null; }
        };
        try
        {
            await missingClientLauncher.LaunchAsync(game, copy);
            throw new Exception("Se permitió iniciar un juego de Steam instalado sin cliente");
        }
        catch (InvalidOperationException ex)
        {
            Check(dispatchedWhenMissing == 0 && ex.Message.Contains("Steam", StringComparison.OrdinalIgnoreCase),
                "Un juego de Steam marcado como instalado falla al instante con aviso claro si falta Steam");
        }

        var installedEpic = copy with
        {
            Store = "Epic",
            ExternalId = "artifact",
            InstallState = "Installed",
            LaunchTarget = "com.epicgames.launcher://apps/artifact?action=launch"
        };
        try
        {
            await missingClientLauncher.LaunchAsync(game, installedEpic);
            throw new Exception("Se permitió iniciar un juego de Epic instalado sin cliente");
        }
        catch (InvalidOperationException ex)
        {
            Check(dispatchedWhenMissing == 0 && ex.Message.Contains("Epic", StringComparison.OrdinalIgnoreCase),
                "Un juego de Epic no gestionado falla al instante con aviso claro si falta Epic Games Launcher");
        }
    }

    // Steam open on its account chooser with the game request pending: LauncherLess must say so, wait without timing out,
    // and make sure the game starts once an account is chosen.
    private static async Task RunSteamAccountChooserChecksAsync(TemporaryLibrary library, Game game, GameCopy copy)
    {
        var signedIn = false;
        var starts = new List<ProcessStartInfo>();
        var focused = 0;
        var states = new List<GameLaunchState>();
        var launcher = new GameLaunchService(library.Store)
        {
            ReadSteamClient = () => new SteamClientSnapshot(null, true, signedIn ? 7u : 0u),
            SteamExpectsAccountChooser = () => true,
            FocusSteamSignIn = () => { focused++; return true; },
            SteamChooserGrace = TimeSpan.FromMilliseconds(300),
            SteamResendDelay = TimeSpan.FromMilliseconds(1200),
            // Steam accepts the request while it shows the chooser, but starts nothing until the account is chosen.
            StartProtocolProcess = start =>
            {
                lock (starts) starts.Add(start);
                if (!signedIn) return null;
                return Process.Start(new ProcessStartInfo(SessionFixtureExecutable)
                    { Arguments = "--session-fixture-parent 3500", UseShellExecute = false, CreateNoWindow = true });
            }
        };
        launcher.LaunchChanged += snapshot => { lock (states) states.Add(snapshot.State); };
        await launcher.LaunchAsync(game, copy);
        await WaitUntilAsync(() => Task.FromResult(launcher.LatestLaunch?.State == GameLaunchState.WaitingForAccount), TimeSpan.FromSeconds(5));
        Check(launcher.LatestLaunch?.State == GameLaunchState.WaitingForAccount && focused > 0,
            "Con el selector de cuentas de Steam abierto se avisa y se trae su ventana al frente");
        await Task.Delay(2500);
        Check(launcher.LatestLaunch?.State == GameLaunchState.WaitingForAccount && launcher.HasActiveGameSession,
            "Esperar a que se elija una cuenta no agota el tiempo de arranque");
        signedIn = true;
        await WaitUntilAsync(() => Task.FromResult(launcher.ActiveGameLaunch?.Process is not null), TimeSpan.FromSeconds(10));
        Check(launcher.ActiveGameLaunch?.Process is not null, "Al elegir cuenta se reenvía el juego y se observa su proceso");
        lock (starts)
            Check(starts.Count == 2 && starts[1].FileName == copy.LaunchTarget,
                "El juego se pide de nuevo una sola vez cuando Steam no lo había iniciado");
        await launcher.StopTrackingAsync();

        // A client that signs in on its own never asks the person anything and never gets a second request.
        var automatic = 0;
        var quiet = new GameLaunchService(library.Store)
        {
            ReadSteamClient = () => new SteamClientSnapshot(null, true, 7),
            StartProtocolProcess = _ => { automatic++; return null; }
        };
        var quietStates = new List<GameLaunchState>();
        quiet.LaunchChanged += snapshot => { lock (quietStates) quietStates.Add(snapshot.State); };
        await quiet.LaunchAsync(game, copy);
        await Task.Delay(1500);
        await quiet.StopTrackingAsync();
        lock (quietStates)
            Check(automatic == 1 && !quietStates.Contains(GameLaunchState.WaitingForAccount),
                "Un Steam con sesión iniciada recibe una sola petición y no muestra el aviso de cuenta");

        var withClient = SteamClientProbe.CreateLaunch("steam://rungameid/123", Environment.ProcessPath);
        Check(withClient.FileName == Environment.ProcessPath && !withClient.UseShellExecute
                && withClient.ArgumentList.SequenceEqual(["-silent", "steam://rungameid/123"]),
            "Con cliente de Steam conocido se inicia en silencio con la dirección del juego");
        var withoutClient = SteamClientProbe.CreateLaunch("steam://rungameid/123", null);
        Check(withoutClient.FileName == "steam://rungameid/123" && withoutClient.UseShellExecute,
            "Sin cliente de Steam conocido se usa el protocolo registrado");
        var foreign = SteamClientProbe.CreateLaunch("https://example.com/", Environment.ProcessPath);
        Check(foreign.UseShellExecute && foreign.ArgumentList.Count == 0,
            "Una dirección que no es de Steam nunca se pasa como argumento al cliente");
    }
}
