using System.Diagnostics;

namespace LauncherLess.Desktop.Services;

public sealed partial class GameLaunchService
{
    private async Task TrackProtocolGameAsync(Models.GameCopy copy, LaunchReservation reservation, CancellationToken ct)
    {
        var observer = new GameInstallationProcessObserver(copy.WorkingDirectory, reservation.RequestedAtUtcTicks);
        var readiness = new GameWindowReadiness(reservation.GameTitle);
        var clock = Stopwatch.StartNew();
        TimeSpan? emptySince = null, windowGoneSince = null;
        var reachedGame = false;
        GameProcessEvidence? latest = null;
        GameProcessEvidence? readyEvidence = null;
        GameLaunchState? lastState = null;
        Publish(reservation, GameLaunchState.WaitingForGame, LocalizationService.TranslateKey("GameLaunchWaitingForGame"));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var processes = observer.Scan();
            var evidence = processes.OrderByDescending(item => item.WindowHandle != 0 && GameWindowReadiness.IsMainGameWindow(item.WindowHandle, reservation.GameTitle))
                .ThenByDescending(item => item.WindowHandle != 0).FirstOrDefault();
            // Minimizing a live game is not closing it; retain its actual HWND for Resume.
            var readyWindowAlive = readyEvidence is not null && IsWindowOwnedBy(readyEvidence);
            if (readyWindowAlive && evidence is { WindowHandle: 0 }) evidence = readyEvidence;
            if (evidence is not null)
            {
                reservation.MarkObserved();
                emptySince = null;
                var hasWindow = readyWindowAlive || processes.Any(item => item.WindowHandle != 0 && GameWindowReadiness.IsMainGameWindow(item.WindowHandle, reservation.GameTitle));
                if (hasWindow) windowGoneSince = null;
                else if (reachedGame) windowGoneSince ??= clock.Elapsed;
                // A launcher/helper may outlive its game's window. Do not leave the cover stuck on it.
                if (windowGoneSince is { } gone && clock.Elapsed - gone >= TimeSpan.FromSeconds(8))
                {
                    Publish(reservation, GameLaunchState.Ended, LocalizationService.TranslateKey("GameLaunchEnded"), latest);
                    return;
                }
                var state = readiness.IsReady(evidence) ? GameLaunchState.Running : GameLaunchState.GameObserved;
                if (state == GameLaunchState.Running) { reachedGame = true; readyEvidence = evidence; }
                if (latest != evidence || lastState != state)
                {
                    if (state == GameLaunchState.Running)
                        Publish(reservation, GameLaunchState.WindowAvailable, LocalizationService.TranslateKey("GameLaunchWindowAvailable"), evidence);
                    Publish(reservation, state, LocalizationService.TranslateKey(state == GameLaunchState.Running ? "GameLaunchRunning" : "GameLaunchObserved"), evidence);
                    latest = evidence;
                    lastState = state;
                }
            }
            else if (reachedGame)
            {
                emptySince ??= clock.Elapsed;
                if (clock.Elapsed - emptySince >= TimeSpan.FromSeconds(1))
                {
                    Publish(reservation, GameLaunchState.Ended, LocalizationService.TranslateKey("GameLaunchEnded"), latest);
                    return;
                }
            }
            if (!reachedGame && clock.Elapsed >= ProtocolHandoffTimeout)
            {
                Publish(reservation, GameLaunchState.TimedOut, LocalizationService.TranslateKey("GameLaunchProtocolTimedOut"), latest);
                return;
            }
            // Provider hours stay authoritative. This observer never creates a PlaySession.
            await Task.Delay(500, ct);
        }
    }
}
