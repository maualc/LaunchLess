using System.Diagnostics;

namespace LaunchLess.Desktop.Services;

public sealed partial class GameLaunchService
{
    // These games keep their own playtime, so nothing is stored here: the summary is the time observed from the game's window
    // to the moment its processes were last seen (the 1 s and 8 s waits before "Ended" are not counted).
    private Task RaiseProtocolSessionAsync(LaunchReservation reservation, TimeSpan? runningSince, TimeSpan endedAt)
    {
        if (runningSince is not { } started || endedAt <= started) return Task.CompletedTask;
        return RaiseSessionCompletedAsync(reservation, ActivePlaySeconds(reservation.Id, (long)(endedAt - started).TotalSeconds), persisted: false);
    }

    private enum SteamSignInResult { Ready, ReadyAfterPrompt, Abandoned }

    // Steam keeps the requested game pending while its account chooser is open. Wait for the person instead of counting that
    // time against the start timeout, and say so: the launch cover must give way to Steam's window meanwhile.
    private async Task<SteamSignInResult> WaitForSteamSignInAsync(LaunchReservation reservation, CancellationToken ct)
    {
        var grace = SteamExpectsAccountChooser() ? SteamChooserGrace : SteamAutoSignInGrace;
        var clock = Stopwatch.StartNew();
        bool prompted = false, focused = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var steam = ReadSteamClient();
            if (steam.IsSignedIn) return prompted ? SteamSignInResult.ReadyAfterPrompt : SteamSignInResult.Ready;
            if (clock.Elapsed >= SteamSignInTimeout) return SteamSignInResult.Abandoned;
            if (!steam.IsRunning)
            {
                // Closed while asking, or never opened: nobody is choosing an account, so the normal start timeout applies.
                if (prompted) return SteamSignInResult.Abandoned;
                if (clock.Elapsed >= grace) return SteamSignInResult.Ready;
            }
            else if (!prompted && clock.Elapsed >= grace)
            {
                prompted = true;
                Publish(reservation, GameLaunchState.WaitingForAccount, LocalizationService.TranslateKey("GameLaunchWaitingForAccount"));
            }
            if (prompted && !focused)
            {
                try { focused = FocusSteamSignIn(); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            await Task.Delay(250, ct);
        }
    }

    // The URL that was pending when Steam started is not always acted on once the account is chosen. Send it again, once, if no
    // game process shows up; Steam ignores a request for a game that is already starting.
    private async Task ResendSteamLaunchIfIdleAsync(Models.GameCopy copy, GameInstallationProcessObserver observer, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < SteamResendDelay)
        {
            if (observer.Scan().Count > 0) return;
            await Task.Delay(500, ct);
        }
        StartProtocolProcess(SteamClientProbe.CreateLaunch(copy.LaunchTarget, ReadSteamClient().ExecutablePath))?.Dispose();
    }

    private async Task TrackProtocolGameAsync(Models.GameCopy copy, LaunchReservation reservation, CancellationToken ct)
    {
        var observer = new GameInstallationProcessObserver(copy.WorkingDirectory, reservation.RequestedAtUtcTicks);
        if (copy.Store == "Steam")
        {
            var signIn = await WaitForSteamSignInAsync(reservation, ct);
            if (signIn == SteamSignInResult.Abandoned)
            {
                Publish(reservation, GameLaunchState.TimedOut, LocalizationService.TranslateKey("GameLaunchProtocolTimedOut"));
                return;
            }
            if (signIn == SteamSignInResult.ReadyAfterPrompt) await ResendSteamLaunchIfIdleAsync(copy, observer, ct);
        }
        using var readiness = await CreateReadinessAsync(reservation.GameTitle);
        var clock = Stopwatch.StartNew();
        TimeSpan? emptySince = null, windowGoneSince = null, runningSince = null;
        TimeSpan lastSeen = TimeSpan.Zero;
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
                lastSeen = clock.Elapsed;
                var hasWindow = readyWindowAlive || processes.Any(item => item.WindowHandle != 0 && GameWindowReadiness.IsMainGameWindow(item.WindowHandle, reservation.GameTitle));
                if (hasWindow) windowGoneSince = null;
                else if (reachedGame) windowGoneSince ??= clock.Elapsed;
                // A launcher/helper may outlive its game's window. Do not leave the cover stuck on it.
                if (windowGoneSince is { } gone && clock.Elapsed - gone >= TimeSpan.FromSeconds(8))
                {
                    Publish(reservation, GameLaunchState.Ended, LocalizationService.TranslateKey("GameLaunchEnded"), latest);
                    await RaiseProtocolSessionAsync(reservation, runningSince, gone);
                    return;
                }
                var state = readiness.IsReady(evidence) ? GameLaunchState.Running : GameLaunchState.GameObserved;
                if (state == GameLaunchState.Running) { reachedGame = true; readyEvidence = evidence; runningSince ??= clock.Elapsed; }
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
                    await RaiseProtocolSessionAsync(reservation, runningSince, lastSeen);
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
