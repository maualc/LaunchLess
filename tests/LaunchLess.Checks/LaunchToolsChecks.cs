using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Diagnostics;
using System.IO;

internal static partial class Program
{
    private static async Task RunLaunchToolsChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ll-tools-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var store = new LibraryStore(Path.Combine(tempRoot, "library.db"));
            await store.InitializeAsync();

            var fakeExe = Path.Combine(tempRoot, "game.exe");
            await File.WriteAllTextAsync(fakeExe, "stub");
            var gameId = await store.SaveGameAsync(new GameDraft("Companion Test Game", "PC", fakeExe, "", tempRoot, null, "", ""));
            var game = (await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single(g => g.Id == gameId);
            var copy = game.Copies.First();

            // 1. Safe env var validation blocks dangerous variables & parses valid ones
            var validEnv = GameLaunchToolRunner.ParseEnvironmentLines("MY_GAME_FLAG=1\nSDL_VIDEODRIVER=windows", out var validErr);
            Check(validErr is null && validEnv.Count == 2, "ParseEnvironmentLines acepta variables seguras");
            var blockedEnv = GameLaunchToolRunner.ParseEnvironmentLines("PATH=C:\\evil", out var blockedErr);
            Check(blockedEnv.Count == 0 && !string.IsNullOrWhiteSpace(blockedErr), "ParseEnvironmentLines bloquea variable peligrosa PATH");

            var psi = new ProcessStartInfo { FileName = fakeExe, Arguments = "--base", UseShellExecute = false };
            GameLaunchToolRunner.ApplyOverridesToStartInfo(psi, new GameLaunchOverrides(gameId, "--extra", validEnv, DateTimeOffset.UtcNow));
            Check(psi.Arguments == "--base --extra" && psi.Environment["MY_GAME_FLAG"] == "1",
                "ApplyOverridesToStartInfo aplica argumentos extra y variables aisladas al proceso hijo");

            // 2. Placeholder expansion without shell
            var expanded = GameLaunchToolRunner.ExpandPlaceholders("--dir \"{gameDir}\" --exe \"{exePath}\" --title \"{gameTitle}\"", game, copy);
            Check(expanded.Contains(tempRoot, StringComparison.OrdinalIgnoreCase)
                && expanded.Contains(fakeExe, StringComparison.OrdinalIgnoreCase)
                && expanded.Contains("Companion Test Game", StringComparison.Ordinal),
                "ExpandPlaceholders sustituye {gameDir}, {exePath} y {gameTitle}");

            // 3. SQLite v43 CRUD for tools and overrides
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var preMarker = Path.Combine(tempRoot, "pre-ran.txt");
            var postMarker = Path.Combine(tempRoot, "post-ran.txt");
            var preTool = await store.SaveGameLaunchToolAsync(new GameLaunchTool(
                "", gameId, null, "Pre Hook", cmdExe, $"/c echo ok > \"{preMarker}\"", tempRoot,
                GameLaunchToolPhase.PreLaunch, WaitForExit: true, TimeoutSeconds: 10,
                FailurePolicy: GameLaunchToolFailurePolicy.AbortLaunch, AutoCloseOnGameExit: false, IsEnabled: true, SortOrder: 1));
            var companionTool = await store.SaveGameLaunchToolAsync(new GameLaunchTool(
                "", gameId, null, "Companion Idle", Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1", tempRoot,
                GameLaunchToolPhase.Companion, WaitForExit: false, TimeoutSeconds: 10,
                FailurePolicy: GameLaunchToolFailurePolicy.WarnAndContinue, AutoCloseOnGameExit: true, IsEnabled: true, SortOrder: 2));
            var postTool = await store.SaveGameLaunchToolAsync(new GameLaunchTool(
                "", gameId, null, "Post Hook", cmdExe, $"/c echo done > \"{postMarker}\"", tempRoot,
                GameLaunchToolPhase.PostExit, WaitForExit: true, TimeoutSeconds: 10,
                FailurePolicy: GameLaunchToolFailurePolicy.WarnAndContinue, AutoCloseOnGameExit: false, IsEnabled: true, SortOrder: 3));

            await store.SaveGameLaunchOverridesAsync(new GameLaunchOverrides(gameId, "--windowed", validEnv, DateTimeOffset.UtcNow));
            var loadedTools = await store.GetGameLaunchToolsAsync(gameId);
            var loadedOverrides = await store.GetGameLaunchOverridesAsync(gameId);
            Check(loadedTools.Count == 3 && loadedOverrides?.ExtraArguments == "--windowed" && loadedOverrides.EnvironmentVariables.Count == 2,
                "SQLite v43 persiste herramientas y overrides por juego");

            // 4. End-to-end PreLaunch -> Companion -> AutoClose -> PostExit + session log
            var logStore = new GameLaunchSessionLogStore();
            var runner = new GameLaunchToolRunner(store, logStore);
            var launchId = "check-launch-1";
            var warnings = await runner.RunPreLaunchAndCompanionsAsync(launchId, game, copy);
            Check(warnings.Count == 0 && File.Exists(preMarker), "PreLaunch se ejecuta y completa antes del inicio del juego");

            await runner.CompleteSessionAsync(launchId, runPostExit: true);
            Check(File.Exists(postMarker), "PostExit se ejecuta al finalizar la sesión");
            var log = logStore.GetLatestLogForGame(gameId);
            Check(log is not null && log.Events.Any(e => e.Phase == GameLaunchToolPhase.PreLaunch && e.Succeeded)
                && log.Events.Any(e => e.Phase == GameLaunchToolPhase.Companion && e.Succeeded)
                && log.Events.Any(e => e.Phase == GameLaunchToolPhase.PostExit && e.Succeeded),
                "El registro de sesión guarda eventos de PreLaunch, Companion y PostExit");

            // 5. AbortLaunch failure policy prevents launch when pre-launch fails
            await store.SaveGameLaunchToolAsync(preTool with { Arguments = "/c exit 5", FailurePolicy = GameLaunchToolFailurePolicy.AbortLaunch });
            var aborted = false;
            try { await runner.RunPreLaunchAndCompanionsAsync("check-launch-abort", game, copy); }
            catch (InvalidOperationException) { aborted = true; }
            Check(aborted, "Política AbortLaunch cancela el inicio si el hook PreLaunch devuelve error");

            // 6. WarnAndContinue allows launch to proceed when pre-launch fails
            await store.SaveGameLaunchToolAsync(preTool with { Arguments = "/c exit 5", FailurePolicy = GameLaunchToolFailurePolicy.WarnAndContinue });
            await store.SetGameLaunchToolEnabledAsync(companionTool.Id, false);
            var warnList = await runner.RunPreLaunchAndCompanionsAsync("check-launch-warn", game, copy);
            Check(warnList.Count == 1, "Política WarnAndContinue registra aviso y deja continuar el inicio");
            await runner.CompleteSessionAsync("check-launch-warn", runPostExit: false);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
