using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Diagnostics;
using System.IO;

internal static partial class Program
{
    private static string SessionFixtureExecutable => Path.Combine(AppContext.BaseDirectory, "LauncherLess.Checks.exe");

    private static int RunSessionFixture(string[] args)
    {
        var milliseconds = int.Parse(args[1]);
        if (args[0] == "--session-fixture-parent")
        {
            var start = new ProcessStartInfo(SessionFixtureExecutable) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--session-fixture"); start.ArgumentList.Add(milliseconds.ToString());
            Process.Start(start)?.Dispose(); return 0;
        }
        if (args.Length > 2) File.WriteAllText(args[2], Environment.ProcessId.ToString());
        Thread.Sleep(milliseconds); return 0;
    }

    private static async Task<Game> AddSessionFixtureAsync(TemporaryLibrary library, string arguments, string title = "Session fixture")
    {
        await library.Store.SaveGameAsync(new(title, "Windows", SessionFixtureExecutable, arguments, AppContext.BaseDirectory, null, "", ""));
        return (await library.Store.GetGamesAsync(title, "all", "Todas las colecciones")).Single();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > timeout) throw new Exception("La sesión no cambió de estado dentro del tiempo esperado");
            await Task.Delay(100);
        }
    }

    private static async Task RunLocalSessionChecksAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        var pidPath = Path.Combine(library.Root, "direct game.pid");
        var game = await AddSessionFixtureAsync(library, $"--session-fixture 7500 \"{pidPath}\"");
        var launcher = new GameLaunchService(library.Store); var notifications = 0;
        launcher.SessionChanged += () => Interlocked.Increment(ref notifications);
        await launcher.LaunchAsync(game, game.Copies.Single());
        var expectedProfile = await library.Store.GetActiveLocalProfileIdAsync();
        var requested = launcher.LatestLaunch;
        Check(requested is { LaunchId.Length: > 0 } && requested.GameId == game.Id
            && requested.GameCopyId == game.Copies.Single().Id && requested.ProfileId == expectedProfile,
            "El snapshot conserva la identidad del lanzamiento y el perfil capturado");
        await WaitUntilAsync(() => Task.FromResult(File.Exists(pidPath)
            && launcher.ActiveGameLaunch?.Process is not null), TimeSpan.FromSeconds(5));
        var observedPid = int.Parse(await File.ReadAllTextAsync(pidPath));
        Check(launcher.ActiveGameLaunch?.Process?.ProcessId == observedPid,
            "El proceso observado queda asociado a su PID y hora de creación");
        try { await launcher.LaunchAsync(game, game.Copies.Single()); throw new Exception("Se registraron dos sesiones del mismo lanzamiento"); }
        catch (InvalidOperationException) { Check(true, "Un segundo clic no duplica la sesión local"); }
        await WaitUntilAsync(async () => await library.ScalarAsync("SELECT COALESCE(MAX(DurationSeconds),0) FROM PlaySessions WHERE State='Running'") >= 5, TimeSpan.FromSeconds(12));
        var active = (await library.Store.GetGamesAsync("", "all", "Todas las colecciones")).Single();
        var profile = await library.Store.GetProfileAsync();
        Check(active.PlaytimeSeconds >= 5 && active.Copies.Single().PlaytimeSeconds == active.PlaytimeSeconds, "El tiempo de una sesión activa aparece en el juego y su copia");
        Check(profile.PlaytimeSeconds == active.PlaytimeSeconds && profile.SessionsTotal == 1 && profile.HoursTotalLabel != "0 h", "El perfil incluye el tiempo y la sesión en curso sin redondear una partida corta a cero horas");
        await launcher.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(12));
        var duration = await library.ScalarAsync("SELECT DurationSeconds FROM PlaySessions WHERE State='Finished'");
        Check(duration is >= 7 and < 10 && notifications >= 3
            && launcher.LatestLaunch?.State == GameLaunchState.Ended,
            "Cerrar el proceso guarda su duración real, finaliza el snapshot y notifica la actualización final");

        var child = await AddSessionFixtureAsync(library, "--session-fixture-parent 3500", "Child session fixture");
        await launcher.LaunchAsync(child, child.Copies.Single());
        await launcher.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(12));
        var childSeconds = await library.ScalarAsync($"SELECT DurationSeconds FROM PlaySessions WHERE GameId={child.Id} AND State='Finished'");
        Check(childSeconds is >= 3 and < 6, "El tiempo continúa cuando el ejecutable inicial deja un proceso hijo del juego");

        var start = new ProcessStartInfo(SessionFixtureExecutable) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--session-fixture-parent"); start.ArgumentList.Add("4500");
        using (var parent = Process.Start(start) ?? throw new InvalidOperationException("No se pudo iniciar la prueba de proceso hijo."))
        {
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var tree = new LocalProcessTree(parent, AppContext.BaseDirectory);
            await tree.ObserveAsync(_ => Task.CompletedTask, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(8));
            Check(tree.ElapsedSeconds >= 2, "Se reconoce al hijo aunque la observación comience después de la salida del padre");
        }

        var interruptedPidPath = Path.Combine(library.Root, "session worker.pid");
        var interrupted = await AddSessionFixtureAsync(library, $"--session-fixture 4500 \"{interruptedPidPath}\"", "Interrupted fixture");
        var stopping = new GameLaunchService(library.Store);
        await stopping.LaunchAsync(interrupted, interrupted.Copies.Single());
        await WaitUntilAsync(() => Task.FromResult(File.Exists(interruptedPidPath)), TimeSpan.FromSeconds(5));
        using var process = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(interruptedPidPath)));
        await Task.Delay(2100); await stopping.StopTrackingAsync();
        Check(await library.ScalarAsync($"SELECT DurationSeconds FROM PlaySessions WHERE GameId={interrupted.Id} AND State='Interrupted'") >= 2 && !process.HasExited,
            "Detener LauncherLess interrumpe el snapshot y guarda tiempo sin cerrar el juego");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        var broken = Path.Combine(library.Root, "not-a-game.exe"); await File.WriteAllTextAsync(broken, "invalid executable");
        await library.Store.SaveGameAsync(new("Broken fixture", "Windows", broken, "", library.Root, null, "", ""));
        var bad = (await library.Store.GetGamesAsync("Broken fixture", "all", "Todas las colecciones")).Single();
        try { await launcher.LaunchAsync(bad, bad.Copies.Single()); throw new Exception("Se inició un archivo inválido"); }
        catch (System.ComponentModel.Win32Exception)
        {
            Check(await library.ScalarAsync($"SELECT COUNT(*) FROM PlaySessions WHERE GameId={bad.Id} AND (State='Running' OR DurationSeconds > 0)") == 0
                && launcher.LatestLaunch?.State == GameLaunchState.Failed,
                "Un lanzamiento fallido queda visible en el snapshot sin sumar tiempo ni dejar una sesión activa");
        }
    }

    private static async Task RunLocalSessionUiChecksAsync(LauncherLess.Desktop.MainWindow window,
        LauncherLess.Desktop.ViewModels.MainViewModel vm, TemporaryLibrary library)
    {
        var fixture = await AddSessionFixtureAsync(library, "--session-fixture 7500", "Live session UI fixture");
        await vm.RefreshAsync();
        var visibleGames = vm.GalleryRows.Sum(row => row.Games.Count);
        vm.SelectLibraryGameCommand.Execute(vm.Games.Single(game => game.Id == fixture.Id));
        var total = vm.Profile.PlaytimeSeconds;
        vm.LaunchGameCommand.Execute(null);
        await WaitUntilAsync(() => Task.FromResult(vm.SelectedGame?.Id == fixture.Id && vm.SelectedGame.PlaytimeSeconds >= 5), TimeSpan.FromSeconds(15));
        if (vm.Profile.PlaytimeSeconds < total + 5 || vm.SelectedGameCopy!.PlaytimeSeconds < 5
            || vm.GalleryRows.Sum(row => row.Games.Count) != visibleGames)
            throw new Exception("El progreso activo no actualiza perfil/copia o pierde juegos de la galería virtualizada");
        await WaitUntilAsync(async () => await library.ScalarAsync($"SELECT COUNT(*) FROM PlaySessions WHERE GameId={fixture.Id} AND State='Finished'") == 1
            && vm.SelectedGame?.PlaytimeSeconds >= 7, TimeSpan.FromSeconds(12));
        if (vm.SelectedGame!.PlaytimeSeconds >= 10) throw new Exception("La actualización final añade la espera de sondeo al tiempo del juego");
        Console.WriteLine("PASS: native WPF live session updates game, copy and profile without F5; final exit refresh preserves the virtualized gallery.");
    }

    private static async Task RunSessionWindowCloseSetupAsync(LauncherLess.Desktop.MainWindow window,
        LauncherLess.Desktop.ViewModels.MainViewModel vm, TemporaryLibrary library)
    {
        var pidPath = Path.Combine(library.Root, "closing worker.pid");
        var fixture = await AddSessionFixtureAsync(library, $"--session-fixture 4500 \"{pidPath}\"", "Closing UI fixture");
        await vm.RefreshAsync();
        vm.SelectLibraryGameCommand.Execute(vm.Games.Single(game => game.Id == fixture.Id));
        vm.LaunchGameCommand.Execute(null);
        await WaitUntilAsync(() => Task.FromResult(File.Exists(pidPath)), TimeSpan.FromSeconds(5));
        await Task.Delay(2100);
    }
}
