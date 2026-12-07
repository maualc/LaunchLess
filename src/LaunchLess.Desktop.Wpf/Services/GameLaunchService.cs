using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LaunchLess.Desktop.Services;

public sealed partial class GameLaunchService(LibraryStore store)
{
    internal Func<ProcessStartInfo, Process?> StartProtocolProcess { get; set; } = Process.Start;
    internal Func<string, bool> IsProtocolAvailable { get; set; } = ExternalClientAvailability.IsProtocolClientInstalled;
    // Steam can sit on its account chooser with the game request pending. These seams let the checks fake the client.
    internal Func<SteamClientSnapshot> ReadSteamClient { get; set; } = SteamClientProbe.Read;
    internal Func<bool> SteamExpectsAccountChooser { get; set; } = SteamClientProbe.ExpectsAccountChooser;
    internal Func<bool> FocusSteamSignIn { get; set; } = SteamClientProbe.TryFocusSignIn;
    internal TimeSpan SteamAutoSignInGrace { get; set; } = TimeSpan.FromSeconds(15);
    internal TimeSpan SteamChooserGrace { get; set; } = TimeSpan.FromSeconds(3);
    internal TimeSpan SteamResendDelay { get; set; } = TimeSpan.FromSeconds(6);
    internal TimeSpan SteamSignInTimeout { get; set; } = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _launcherSessions = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Task> _tracking = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _toolCleanupTasks = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LaunchReservation> _launchReservations = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GameLaunchSnapshot> _launches = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private static readonly TimeSpan LaunchRequestTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ProtocolHandoffTimeout = TimeSpan.FromMinutes(2);
    public event Action? SessionChanged;
    public event Action? TrackingFailed;
    public event Action<GameLaunchSnapshot>? LaunchChanged;
    public event Action<string, GameCopy>? LaunchRequested;
    public event Action<GameSessionSummary>? SessionCompleted;
    public event Action<string, IReadOnlyList<string>>? ToolWarningsRaised;
    public GameLaunchToolRunner ToolRunner { get; } = new(store);
    public const string AudioReadinessPreference = "launch.audioReadiness";
    private static readonly Func<int, bool> DefaultAudibleProcess = GameAudioActivity.IsAudible;
    internal Func<int, bool> AudibleProcess { get; set; } = DefaultAudibleProcess;

    // Read once per launch. The choice belongs to this PC (not to a profile) and is on unless switched off.
    private async Task<GameWindowReadiness> CreateReadinessAsync(string gameTitle)
    {
        string? stored = null;
        try { stored = await store.GetPreferenceAsync(AudioReadinessPreference); }
        catch (Exception error) when (error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
        var useAudio = !string.Equals(stored, "false", StringComparison.OrdinalIgnoreCase);
        if (!useAudio) return new GameWindowReadiness(gameTitle);
        if (ReferenceEquals(AudibleProcess, DefaultAudibleProcess))
        {
            var meter = new GameAudioActivity.SessionMeter();
            return new GameWindowReadiness(gameTitle, meter.IsAudible, meter);
        }
        return new GameWindowReadiness(gameTitle, AudibleProcess);
    }
    public bool HasActiveGameSession => !_launcherSessions.IsEmpty;
    public bool IsGameSessionActive(long gameId) => _launches.Values.Any(launch => launch.GameId == gameId && !launch.IsTerminal);
    public GameLaunchSnapshot? LatestLaunch => _launches.Values.OrderByDescending(launch => launch.UpdatedAtUtc).FirstOrDefault();
    public GameLaunchSnapshot? ActiveGameLaunch => _launches.Values
        .Where(launch => launch.State is GameLaunchState.GameObserved or GameLaunchState.WindowAvailable or GameLaunchState.Running)
        .Where(launch => launch.Process is { } process && IsSameProcess(process))
        .OrderByDescending(launch => launch.UpdatedAtUtc).FirstOrDefault();

    internal bool HasOverlayTarget => _launches.Values.Any(CanShowOverlay);

    internal void SetLaunchForTesting(GameLaunchSnapshot snapshot)
    {
        _launches[snapshot.LaunchId] = snapshot;
        if (LaunchChanged is { } handlers)
            foreach (Action<GameLaunchSnapshot> handler in handlers.GetInvocationList())
                try { handler(snapshot); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("GameLaunchService", "GameLaunchService suppressed exception", diagnosticError); }
    }

    internal bool IsOverlayWindow(nint window)
    {
        if (window == 0) return false;
        foreach (var (_, launch) in _launches)
            if (CanShowOverlay(launch) && launch.Process is { } process
                && MatchesOverlayWindow(process, window, verifyProcess: false))
                return true;
        return false;
    }

    internal GameLaunchSnapshot? FindOverlayTarget(nint foregroundWindow)
    {
        if (foregroundWindow == 0) return null;
        foreach (var (_, launch) in _launches)
        {
            if (!CanShowOverlay(launch) || launch.Process is not { } process) continue;
            if (!MatchesOverlayWindow(process, foregroundWindow, verifyProcess: true)) continue;
            if (process.WindowHandle != foregroundWindow && IsWindow(foregroundWindow) && IsWindowVisible(foregroundWindow))
                return launch with { Process = process with { WindowHandle = foregroundWindow } };
            return launch;
        }
        return null;
    }

    private static bool MatchesOverlayWindow(GameProcessEvidence process, nint window, bool verifyProcess)
    {
        if (window == 0) return false;
        if (process.WindowHandle == window)
            return !verifyProcess || IsWindowOwnedBy(process);

        const uint getOwner = 4;
        for (var current = GetWindow(window, getOwner); current != 0; current = GetWindow(current, getOwner))
        {
            if (current == process.WindowHandle)
                return IsWindowVisible(window) && (!verifyProcess || IsWindowOwnedBy(process));
        }

        if (process.ProcessId == 0 || process.ProcessId == Environment.ProcessId) return false;
        if (!IsWindow(window) || !IsWindowVisible(window)) return false;
        _ = GetWindowThreadProcessId(window, out var windowPid);
        return windowPid == process.ProcessId && (!verifyProcess || IsSameProcess(process));
    }

    private static bool CanShowOverlay(GameLaunchSnapshot launch) =>
        launch.State is GameLaunchState.WindowAvailable or GameLaunchState.Running
        && launch.Process is { WindowHandle: not 0 };

    public Task WhenIdleAsync() => Task.WhenAll(_tracking.Values.Concat(_toolCleanupTasks.Values).ToArray());
    public async Task StopTrackingAsync()
    {
        ReleaseAndStopPauses();
        _shutdown.Cancel();
        await WhenIdleAsync();
        await ToolRunner.CompleteAllActiveSessionsAsync(runPostExit: false);
    }

    private void QueueToolSessionCleanup(string launchId, bool runPostExit)
    {
        var task = Task.Run(() => ToolRunner.CompleteSessionAsync(launchId, runPostExit: runPostExit));
        _toolCleanupTasks[launchId] = task;
        _ = task.ContinueWith(_ => _toolCleanupTasks.TryRemove(launchId, out var _), TaskScheduler.Default);
    }

    private async Task RunPreLaunchToolsWithWarningsAsync(string launchId, Game game, GameCopy copy, CancellationToken ct)
    {
        var warnings = await ToolRunner.RunPreLaunchAndCompanionsAsync(launchId, game, copy, ct);
        if (warnings.Count > 0 && ToolWarningsRaised is { } handlers)
        {
            foreach (Action<string, IReadOnlyList<string>> handler in handlers.GetInvocationList())
            {
                try { handler(game.Title, warnings); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("GameLaunchService", "GameLaunchService suppressed warning handler exception", diagnosticError); }
            }
        }
    }

    // Called after the terminal state is published, so a failed total lookup never holds the launch cover. Handlers run on the
    // tracking task; the UI marshals what it shows.
    private async Task RaiseSessionCompletedAsync(LaunchReservation reservation, long durationSeconds, bool persisted)
    {
        if (SessionCompleted is null) return;
        long? total = null;
        if (persisted)
        {
            try { total = await store.GetGamePlaytimeForProfileAsync(reservation.GameId, reservation.ProfileId, CancellationToken.None); }
            catch (Exception error) when (error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
        }
        var summary = new GameSessionSummary(reservation.Id, reservation.GameId, reservation.ProfileId, reservation.GameTitle,
            Math.Max(0, durationSeconds), total, persisted);
        foreach (Action<GameSessionSummary> handler in SessionCompleted.GetInvocationList())
            try { handler(summary); }
            catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("GameLaunchService", "GameLaunchService suppressed exception", diagnosticError); }
    }

    private void Publish(LaunchReservation reservation, GameLaunchState state, string? detail = null,
        GameProcessEvidence? process = null)
    {
        var now = DateTimeOffset.UtcNow;
        _launches.TryGetValue(reservation.Id, out var previous);
        var snapshot = new GameLaunchSnapshot(reservation.Id, reservation.GameId, reservation.CopyId,
            reservation.ProfileId, reservation.GameTitle, state, now, detail, process)
        {
            ObservedAtUtc = previous?.ObservedAtUtc ?? (process is null ? null : now),
            Store = reservation.Store,
            Emulation = reservation.Emulation
        };
        _launches[reservation.Id] = snapshot;
        if (snapshot.IsTerminal || previous?.Process is { } oldProcess && process is { } newProcess
            && (oldProcess.ProcessId != newProcess.ProcessId || oldProcess.CreationTimeUtcTicks != newProcess.CreationTimeUtcTicks))
            ResumePausedGame(snapshot.LaunchId);
        if (_launches.Count > 64)
            foreach (var old in _launches.Values.Where(item => item.IsTerminal)
                         .OrderBy(item => item.UpdatedAtUtc).Take(_launches.Count - 64))
            {
                _launches.TryRemove(old.LaunchId, out _);
                lock (_quickResumeGate) _quickResume.Remove(old.LaunchId);
            }
        if (snapshot.IsTerminal && state != GameLaunchState.TimedOut)
            QueueToolSessionCleanup(snapshot.LaunchId, runPostExit: state == GameLaunchState.Ended);
        if (LaunchChanged is { } handlers)
            foreach (Action<GameLaunchSnapshot> handler in handlers.GetInvocationList())
                try { handler(snapshot); }
                catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("GameLaunchService", "GameLaunchService suppressed exception", diagnosticError); }
    }

    private static bool IsSameProcess(GameProcessEvidence evidence)
    {
        try
        {
            using var process = Process.GetProcessById(evidence.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == evidence.CreationTimeUtcTicks
                && string.Equals(Path.GetFullPath(LocalProcessTree.ReadExecutablePath(checked((uint)evidence.ProcessId)) ?? ""),
                    Path.GetFullPath(evidence.ExecutablePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal bool IsActiveLaunchProcess(string launchId, GameProcessEvidence evidence) =>
        _launches.TryGetValue(launchId, out var current) && !current.IsTerminal
        && current.Process is { } process && process.ProcessId == evidence.ProcessId
        && process.CreationTimeUtcTicks == evidence.CreationTimeUtcTicks && IsSameProcess(evidence);

    private static bool IsWindowOwnedBy(GameProcessEvidence evidence)
    {
        if (evidence.WindowHandle == 0 || !IsWindow(evidence.WindowHandle) || !IsWindowVisible(evidence.WindowHandle)) return false;
        _ = GetWindowThreadProcessId(evidence.WindowHandle, out var processId);
        return processId == evidence.ProcessId && IsSameProcess(evidence);
    }

    public bool TryFocusActiveGame(out string message)
    {
        return TryFocusGame(ActiveGameLaunch?.LaunchId ?? "", out message);
    }

    internal bool TryFocusGame(string launchId, out string message)
    {
        var evidence = _launches.TryGetValue(launchId, out var launch) && !launch.IsTerminal ? launch.Process : null;
        if (evidence is null || !IsWindowOwnedBy(evidence))
        {
            message = LocalizationService.TranslateKey("GameLaunchWindowNotIdentified");
            return false;
        }
        ResumePausedGame(launchId);
        if (IsIconic(evidence.WindowHandle)) _ = ShowWindow(evidence.WindowHandle, 9);
        if (!SetForegroundWindow(evidence.WindowHandle))
        {
            message = LocalizationService.TranslateKey("GameLaunchFocusRejected");
            return false;
        }
        message = "";
        return true;
    }

    // Retry handoff off the UI thread, then guard only the launcher's own
    // accidental foreground grabs. Never fight a user switching to an unrelated app.
    internal Task HandOverToGameAsync(string launchId, nint launcherWindow) => Task.Run(async () =>
    {
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (!_launches.TryGetValue(launchId, out var launch) || launch.IsTerminal || IsQuickResumePaused(launchId)
                    || launch.Process is not { } evidence || !IsWindowOwnedBy(evidence)) return;
                if (GetForegroundWindow() == evidence.WindowHandle || TryFocusGame(launchId, out _)) break;
                await Task.Delay(250, _shutdown.Token);
            }
            for (var tick = 0; tick < 30; tick++)
            {
                await Task.Delay(500, _shutdown.Token);
                if (!_launches.TryGetValue(launchId, out var launch) || launch.IsTerminal || IsQuickResumePaused(launchId)
                    || launch.Process is not { } evidence || !IsWindowOwnedBy(evidence)) return;
                if (GetForegroundWindow() == launcherWindow) TryFocusGame(launchId, out _);
            }
        }
        catch (OperationCanceledException) { }
    });

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

    public Task<GameCloseResult> RequestNormalCloseActiveGameAsync(CancellationToken cancellationToken = default) =>
        RequestNormalCloseGameAsync(ActiveGameLaunch?.LaunchId ?? "", cancellationToken);

    internal async Task<GameCloseResult> RequestNormalCloseGameAsync(string launchId, CancellationToken cancellationToken = default)
    {
        if (!BeginGameClose(launchId)) return GameCloseResult.StillRunning;
        try { return await CloseGameCoreAsync(launchId, cancellationToken); }
        finally { EndGameClose(launchId); }
    }

    private async Task<GameCloseResult> CloseGameCoreAsync(string launchId, CancellationToken cancellationToken)
    {
        var evidence = _launches.TryGetValue(launchId, out var launch) && !launch.IsTerminal ? launch.Process : null;
        if (evidence is null || !IsSameProcess(evidence)) return GameCloseResult.ProcessNotIdentified;
        if (evidence.IsElevated) return GameCloseResult.Elevated;
        if (!IsWindowOwnedBy(evidence)) return GameCloseResult.WindowUnavailable;
        ResumePausedGame(launchId);
        if (!PostMessage(evidence.WindowHandle, 0x0010, 0, 0)) return GameCloseResult.AccessDenied;
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSameProcess(evidence)) return GameCloseResult.Closed;
            await Task.Delay(150, cancellationToken);
        }
        return IsSameProcess(evidence) ? GameCloseResult.StillRunning : GameCloseResult.Closed;
    }

    public GameCloseResult ForceCloseActiveGame() =>
        ForceCloseGame(ActiveGameLaunch?.LaunchId ?? "");

    internal GameCloseResult ForceCloseGame(string launchId)
    {
        var evidence = _launches.TryGetValue(launchId, out var launch) && !launch.IsTerminal ? launch.Process : null;
        if (evidence is null || !IsSameProcess(evidence)) return GameCloseResult.ProcessNotIdentified;
        if (evidence.IsElevated) return GameCloseResult.Elevated;
        try
        {
            using var process = Process.GetProcessById(evidence.ProcessId);
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != evidence.CreationTimeUtcTicks
                || !string.Equals(Path.GetFullPath(LocalProcessTree.ReadExecutablePath(checked((uint)evidence.ProcessId)) ?? ""),
                    Path.GetFullPath(evidence.ExecutablePath), StringComparison.OrdinalIgnoreCase))
                return GameCloseResult.ProcessNotIdentified;
            process.Kill(entireProcessTree: false);
            return GameCloseResult.Closed;
        }
        catch (System.ComponentModel.Win32Exception) { return GameCloseResult.AccessDenied; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        { return GameCloseResult.Failed; }
    }

    private void QueueProtocolTimeout(string reservationKey, LaunchReservation reservation)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ProtocolHandoffTimeout, _shutdown.Token);
                if (!reservation.HasTracking)
                    Publish(reservation, GameLaunchState.TimedOut,
                        LocalizationService.TranslateKey("GameLaunchProtocolTimedOut"));
            }
            catch (OperationCanceledException) { }
            finally { RemoveReservation(reservationKey, reservation); }
        });
        _tracking[reservation.CopyId] = task;
        _ = task.ContinueWith(_ => ((ICollection<KeyValuePair<long, Task>>)_tracking).Remove(new(reservation.CopyId, task)), TaskScheduler.Default);
    }

    private void QueueTracking(long copyId, string reservationKey, LaunchReservation reservation,
        Func<CancellationToken, Task> action, CancellationToken ct)
    {
        var task = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            try { await action(linked.Token); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                Publish(reservation, GameLaunchState.Interrupted,
                    LocalizationService.TranslateKey("GameLaunchInterrupted"));
            }
            catch (Exception)
            {
                Publish(reservation, GameLaunchState.Failed, LocalizationService.TranslateKey("GameLaunchTrackingFailed"));
                TrackingFailed?.Invoke();
            }
            finally
            {
                if (_launches.TryGetValue(reservation.Id, out var snapshot) && !snapshot.IsTerminal
                    && snapshot.State != GameLaunchState.Running)
                    Publish(reservation, GameLaunchState.TimedOut,
                        LocalizationService.TranslateKey("GameLaunchTimedOut"));
                ((ICollection<KeyValuePair<long, string>>)_launcherSessions).Remove(new(copyId, reservation.Id));
                RemoveReservation(reservationKey, reservation);
                SessionChanged?.Invoke();
            }
        });
        _tracking[copyId] = task;
        _ = task.ContinueWith(_ => ((ICollection<KeyValuePair<long, Task>>)_tracking).Remove(new(copyId, task)), TaskScheduler.Default);
    }
    public async Task LaunchAsync(Game game, GameCopy copy, CancellationToken cancellationToken = default, string? profileId = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (copy.IsRetired) throw new InvalidOperationException("Esta copia se ha retirado. Restáurala antes de iniciarla.");
        var capturedProfileId = profileId ?? await store.GetActiveLocalProfileIdAsync(cancellationToken);
        var (reservationKey, reservation) = ReserveLaunch(game, copy, capturedProfileId);
        LaunchRequested?.Invoke(reservation.Id, copy);
        Publish(reservation, GameLaunchState.Requested, LocalizationService.TranslateKey("GameLaunchRequested"));
        try { await LaunchReservedAsync(game, copy, cancellationToken, reservationKey, reservation); }
        catch
        {
            Publish(reservation, GameLaunchState.Failed, LocalizationService.TranslateKey("GameLaunchRequestFailed"));
            RemoveReservation(reservationKey, reservation);
            throw;
        }
    }

    public async Task LaunchManagedAsync(Game game, GameCopy copy, Func<string, Task> launch, string? profileId = null)
    {
        _shutdown.Token.ThrowIfCancellationRequested();
        if (copy.IsRetired) throw new InvalidOperationException("Esta copia se ha retirado. Restáurala antes de iniciarla.");
        var capturedProfileId = profileId ?? await store.GetActiveLocalProfileIdAsync(_shutdown.Token);
        var (reservationKey, reservation) = ReserveLaunch(game, copy, capturedProfileId);
        LaunchRequested?.Invoke(reservation.Id, copy);
        Publish(reservation, GameLaunchState.Requested, LocalizationService.TranslateKey("GameLaunchRequested"));
        try
        {
            if (!copy.IsInstalled)
                throw new InvalidOperationException("LaunchLess no gestiona esta instalación.");
            await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, _shutdown.Token);
            Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
            await launch(reservation.Id);
            if (!reservation.HasTracking)
            {
                reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
                Publish(reservation, GameLaunchState.WaitingForGame,
                    LocalizationService.TranslateKey("GameLaunchWaitingForGame"));
                QueueProtocolTimeout(reservationKey, reservation);
            }
        }
        catch
        {
            Publish(reservation, GameLaunchState.Failed, LocalizationService.TranslateKey("GameLaunchRequestFailed"));
            RemoveReservation(reservationKey, reservation);
            throw;
        }
    }

    // An EA, Ubisoft, Battle.net, Xbox or itch.io game known from the account only: its client opens it (and installs it when needed).
    private static bool IsClientLibraryUri(GameCopy copy) =>
        copy.Store is "EA" or "Ubisoft" or "BattleNet" or "Itch" && !File.Exists(copy.LaunchTarget)
        && Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var uri) && uri.Scheme == Infrastructure.LibraryStore.LaunchScheme(copy.Store);

    // A Battle.net game installed on this computer starts through the client, which hands it over to the game's process.
    private static bool IsBattleNetClientLaunch(GameCopy copy) =>
        copy.Store == "BattleNet" && copy.IsInstalled && copy.Arguments.StartsWith("--exec=", StringComparison.Ordinal)
        && Path.GetFileName(copy.LaunchTarget).Equals("Battle.net.exe", StringComparison.OrdinalIgnoreCase);

    // An itch.io game installed by the official client launches headlessly via itch-setup --appname itch --run-game <id>.
    private static bool IsItchSetupLaunch(GameCopy copy) =>
        copy.Store == "Itch" && copy.IsInstalled
        && copy.Arguments.Contains("--run-game", StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(copy.LaunchTarget).Equals("itch-setup.exe", StringComparison.OrdinalIgnoreCase);

    private async Task LaunchReservedAsync(Game game, GameCopy copy, CancellationToken cancellationToken,
        string reservationKey, LaunchReservation reservation)
    {
        if (copy.Store == "Steam" && !copy.IsInstalled)
        {
            if (!uint.TryParse(copy.ExternalId, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var appId) || appId == 0)
                throw new InvalidOperationException("El identificador de Steam no es válido. Vuelve a sincronizar la biblioteca.");
            if (!IsProtocolAvailable("steam")) throw new InvalidOperationException("Instala o abre el cliente oficial de Steam para instalar este juego.");
            Process.Start(new ProcessStartInfo($"steam://install/{appId}") { UseShellExecute = true })?.Dispose();
            reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
            Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
            QueueProtocolTimeout(reservationKey, reservation);
            return;
        }
        if (copy.Store == "GOG" && !File.Exists(copy.LaunchTarget) || IsClientLibraryUri(copy))
        {
            var scheme = Infrastructure.LibraryStore.LaunchScheme(copy.Store)!;
            if (!Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var uri) || uri.Scheme != scheme)
                throw new InvalidOperationException("La dirección de la tienda no es válida. Vuelve a sincronizar la cuenta.");
            if (!IsProtocolAvailable(scheme)) throw new InvalidOperationException($"Instala o abre el cliente oficial de {copy.DisplayLabel} para iniciar o instalar el juego.");
            if (copy.IsInstalled)
                await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, cancellationToken);
            Process.Start(new ProcessStartInfo(copy.LaunchTarget) { UseShellExecute = true })?.Dispose();
            reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
            Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
            QueueProtocolTimeout(reservationKey, reservation);
            return;
        }
        if (copy.Store == "Xbox")
        {
            if (AccountLibraries.XboxInstalledGameScanner.TryExtractAumid(copy.LaunchTarget, out var aumid))
            {
                await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, cancellationToken);
                Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
                StartProtocolProcess(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{aumid}") { UseShellExecute = true })?.Dispose();
                reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
                if (!string.IsNullOrWhiteSpace(copy.WorkingDirectory) && Directory.Exists(copy.WorkingDirectory))
                {
                    reservation.TryAttachTracking();
                    _launcherSessions.TryAdd(copy.Id, reservation.Id);
                    QueueTracking(copy.Id, reservationKey, reservation,
                        ct => TrackProtocolGameAsync(copy, reservation, ct), cancellationToken);
                }
                else QueueProtocolTimeout(reservationKey, reservation);
                return;
            }
            if (!File.Exists(copy.LaunchTarget))
            {
                var storeId = !string.IsNullOrWhiteSpace(copy.CatalogItemId)
                    && copy.CatalogItemId.Length is >= 10 and <= 16
                    && copy.CatalogItemId.All(char.IsAsciiLetterOrDigit)
                    ? copy.CatalogItemId : null;
                var target = storeId is not null
                    ? (AccountLibraries.XboxInstalledGameScanner.IsXboxAppInstalled()
                        ? $"ms-xbox-store://pdp/?productId={storeId}"
                        : $"ms-windows-store://pdp/?productId={storeId}")
                    : "xbox://";
                if (target == "xbox://" && !AccountLibraries.XboxInstalledGameScanner.IsXboxAppInstalled())
                    throw new InvalidOperationException("Instala o abre la aplicación oficial de Xbox para iniciar o instalar este juego.");
                StartProtocolProcess(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
                reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
                Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
                QueueProtocolTimeout(reservationKey, reservation);
                return;
            }
        }
        if (IsItchSetupLaunch(copy))
        {
            if (!_launcherSessions.TryAdd(copy.Id, reservation.Id)) throw new InvalidOperationException("Ya se está registrando una sesión de este juego.");
            try
            {
                await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, cancellationToken);
                Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
                StartProtocolProcess(new ProcessStartInfo(copy.LaunchTarget, copy.Arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(copy.LaunchTarget) ?? Environment.CurrentDirectory
                })?.Dispose();
                reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
                if (Directory.Exists(copy.WorkingDirectory))
                {
                    reservation.TryAttachTracking();
                    QueueTracking(copy.Id, reservationKey, reservation,
                        ct => TrackDirectorySessionGameAsync(game, copy, reservation, ct), cancellationToken);
                }
                else
                {
                    ((ICollection<KeyValuePair<long, string>>)_launcherSessions).Remove(new(copy.Id, reservation.Id));
                    QueueProtocolTimeout(reservationKey, reservation);
                }
                return;
            }
            catch
            {
                ((ICollection<KeyValuePair<long, string>>)_launcherSessions).Remove(new(copy.Id, reservation.Id));
                throw;
            }
        }
        if (copy.Store == "Rockstar")
        {
            var launcher = AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher();
            if (launcher is null) throw new FileNotFoundException("No se encuentra Rockstar Games Launcher. Instálalo o vuelve a abrir su cliente oficial.");
            if (!File.Exists(copy.LaunchTarget) || !Directory.Exists(copy.WorkingDirectory))
            {
                if (Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var rockstarUri) && rockstarUri.Scheme == "rockstar")
                {
                    var openClient = new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(launcher)! };
                    using var clientProcess = Process.Start(openClient) ?? throw new InvalidOperationException("Windows no pudo abrir Rockstar Games Launcher.");
                    reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
                    Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
                    QueueProtocolTimeout(reservationKey, reservation);
                    return;
                }
                throw new FileNotFoundException("No se encuentra la instalación de Rockstar. Vuelve a buscar los juegos instalados.");
            }
            if (!_launcherSessions.TryAdd(copy.Id, reservation.Id)) throw new InvalidOperationException("Ya se está registrando una sesión de este juego.");
            try
            {
                await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, cancellationToken);
                var start = new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(launcher)! };
                start.ArgumentList.Add("-launchTitleInFolder"); start.ArgumentList.Add(copy.WorkingDirectory);
                using var launched = Process.Start(start) ?? throw new InvalidOperationException("Windows no pudo abrir Rockstar Games Launcher.");
                reservation.SetDeadline(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(90));
                Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
                QueueTracking(copy.Id, reservationKey, reservation, ct => TrackRockstarGameAsync(game, copy, reservation, ct), cancellationToken);
                return;
            }
            catch
            {
                ((ICollection<KeyValuePair<long, string>>)_launcherSessions).Remove(new(copy.Id, reservation.Id));
                throw;
            }
        }
        if (copy.Store is "Steam" or "Epic" || IsBattleNetClientLaunch(copy))
        {
            string? steamExecutable = null;
            if (copy.Store == "Steam")
            {
                var steamClient = ReadSteamClient();
                steamExecutable = steamClient.ExecutablePath;
                var steamExecutableReady = !string.IsNullOrWhiteSpace(steamExecutable) && File.Exists(steamExecutable);
                if (!steamExecutableReady && !steamClient.IsRunning && !IsProtocolAvailable("steam"))
                    throw new InvalidOperationException("Instala o abre el cliente oficial de Steam para iniciar este juego.");
            }
            if (copy.Store == "Epic")
            {
                if (!IsProtocolAvailable("com.epicgames.launcher")) throw new InvalidOperationException("Instala o abre el cliente oficial de Epic Games para iniciar o instalar este juego.");
                if (copy.IsInstalled && (!Uri.TryCreate(copy.LaunchTarget, UriKind.Absolute, out var uri) || uri.Scheme != "com.epicgames.launcher")) throw new InvalidOperationException("La dirección de inicio de Epic no es válida. Vuelve a sincronizar el juego.");
            }
            if (copy.IsInstalled)
                await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, cancellationToken);
            Publish(reservation, GameLaunchState.WaitingForClient, LocalizationService.TranslateKey("GameLaunchWaitingForClient"));
            var launcherProcess = StartProtocolProcess(copy.Store == "Steam"
                ? SteamClientProbe.CreateLaunch(copy.LaunchTarget, steamExecutable)
                : copy.Store == "BattleNet"
                ? new ProcessStartInfo(copy.LaunchTarget, copy.Arguments)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(copy.LaunchTarget) ?? Environment.CurrentDirectory
                }
                : new ProcessStartInfo
                {
                    FileName = copy.Store == "Epic" && !copy.IsInstalled ? "com.epicgames.launcher://library" : copy.LaunchTarget,
                    UseShellExecute = true
                });
            launcherProcess?.Dispose();
            if (copy.Store == "Epic" && copy.IsInstalled)
            {
                // Epic's imported hours have no last-played date. Remember the launch
                // without adding a local session on top of the provider's playtime.
                await store.RecordEpicLaunchAsync(game.Id, copy.Id, cancellationToken);
                SessionChanged?.Invoke();
            }
            reservation.SetDeadline(DateTimeOffset.UtcNow + ProtocolHandoffTimeout);
            if (Directory.Exists(copy.WorkingDirectory) && copy.IsInstalled)
            {
                reservation.TryAttachTracking();
                _launcherSessions.TryAdd(copy.Id, reservation.Id);
                QueueTracking(copy.Id, reservationKey, reservation,
                    ct => TrackProtocolGameAsync(copy, reservation, ct), cancellationToken);
            }
            else QueueProtocolTimeout(reservationKey, reservation);
            return;
        }

        var effectiveLaunchTarget = copy.LaunchTarget;
        var effectiveArgumentsTemplate = copy.Arguments;
        var effectiveWorkingDir = copy.WorkingDirectory;
        var effectiveRomPath = copy.ExternalId;
        long? effectiveEmulatorProfileId = null;
        Models.Emulation.EmulatorProfile? effectiveEmulatorProfile = null;
        string? effectiveSystemKey = null;
        Models.Emulation.RomGameExtras? effectiveRomExtras = null;

        if (copy.Store == "Emulador")
        {
            var (emulated, profile, system) = await store.ResolveEmulatedCopyAsync(copy, cancellationToken);
            effectiveRomPath = emulated.ExternalId;
            effectiveLaunchTarget = emulated.LaunchTarget;
            effectiveArgumentsTemplate = emulated.Arguments;
            effectiveWorkingDir = emulated.WorkingDirectory;
            effectiveEmulatorProfileId = profile?.Id;
            effectiveEmulatorProfile = profile;
            effectiveSystemKey = system;
            effectiveRomExtras = await store.GetRomGameExtrasAsync(copy.Id, cancellationToken);

            if (!File.Exists(effectiveRomPath))
                throw new FileNotFoundException("No encuentro la ROM. Edita el juego para seleccionar su ubicación actual.", effectiveRomPath);

            var activePresetKey = Services.Emulation.EmulatorPresetCatalog.MatchPresetByExecutable(effectiveLaunchTarget)?.PresetKey ?? profile?.PresetKey;
            if (Services.Emulation.RomArchiveExtractorService.ShouldExtractBeforeLaunch(effectiveRomPath, activePresetKey))
            {
                var extractor = new Services.Emulation.RomArchiveExtractorService();
                var extracted = await extractor.ExtractPrimaryRomAsync(effectiveRomPath, system, cancellationToken);
                effectiveRomPath = extracted.ExtractedFilePath;
            }
            if (profile is not null)
            {
                try { await Services.Emulation.EmulatorSaveManagerService.RegisterEmulatorSaveTargetsForGameAsync(store, game.Id, profile, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { AppDiagnosticsLog.Warning("GameLaunchService", "Save target auto-registration skipped.", ex); }
            }
        }

        if (!File.Exists(effectiveLaunchTarget))
        {
            throw new FileNotFoundException("No encuentro el ejecutable o emulador. Edita el juego para actualizar su ruta.", effectiveLaunchTarget);
        }

        if (!_launcherSessions.TryAdd(copy.Id, reservation.Id)) throw new InvalidOperationException("Ya se está registrando una sesión de este juego.");
        Process? process = null;
        long sessionId = 0;
        try
        {
            await RunPreLaunchToolsWithWarningsAsync(reservation.Id, game, copy, cancellationToken);
            var overrides = await store.GetGameLaunchOverridesAsync(game.Id, cancellationToken);
            var startInfo = new ProcessStartInfo
            {
                FileName = effectiveLaunchTarget,
                Arguments = copy.Store == "Emulador" ? "" : effectiveArgumentsTemplate,
                WorkingDirectory = Directory.Exists(effectiveWorkingDir)
                    ? effectiveWorkingDir
                    : Path.GetDirectoryName(effectiveLaunchTarget) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = false
            };
            GameLaunchToolRunner.ApplyOverridesToStartInfo(startInfo, overrides);
            if (copy.Store == "Emulador")
            {
                var extra = LaunchArguments.Tokenize(startInfo.Arguments);
                startInfo.Arguments = "";
                IReadOnlyList<string> launchArgs = LaunchArguments.ForRom(effectiveArgumentsTemplate, effectiveRomPath).Concat(extra).ToArray();
                if (effectiveEmulatorProfile is not null)
                {
                    var layerDoc = await Services.Emulation.EmulatorLayeredConfigService.LoadAsync(store, cancellationToken);
                    var resolvedLayers = Services.Emulation.EmulatorLayeredConfigService.Resolve(
                        layerDoc,
                        effectiveEmulatorProfile.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        effectiveSystemKey,
                        copy.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (!string.IsNullOrWhiteSpace(effectiveRomExtras?.ShaderPresetPath)
                        && string.IsNullOrWhiteSpace(resolvedLayers.Effective.ShaderPresetPath))
                    {
                        resolvedLayers = resolvedLayers with
                        {
                            Effective = resolvedLayers.Effective with { ShaderPresetPath = effectiveRomExtras.ShaderPresetPath }
                        };
                    }
                    string? bezelCfg = null;
                    if (!string.IsNullOrWhiteSpace(effectiveRomExtras?.BezelPath) && File.Exists(effectiveRomExtras.BezelPath))
                    {
                        var bezelDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "Bezels");
                        bezelCfg = await Services.Emulation.RetroArchShaderCatalogService
                            .EnsureBezelOverlayCfgAsync(effectiveRomExtras.BezelPath, bezelDir, cancellationToken);
                    }
                    var tempCfgDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "LayeredConfigs");
                    launchArgs = Services.Emulation.EmulatorLayeredConfigService.ApplyToLaunchArguments(
                        effectiveEmulatorProfile, resolvedLayers, tempCfgDir, launchArgs, bezelCfg);
                }
                foreach (var argument in launchArgs)
                    startInfo.ArgumentList.Add(argument);
            }
            process = Process.Start(startInfo);

            if (process is null)
            {
                throw new InvalidOperationException("Windows no pudo iniciar el juego.");
            }

            if (copy.Store == "Emulador")
                reservation.Emulation = new EmulatedLaunchEvidence(effectiveRomPath, effectiveLaunchTarget, startInfo.WorkingDirectory,
                    startInfo.ArgumentList.ToArray(), effectiveEmulatorProfileId, process.Id);

            sessionId = await store.StartSessionAsync(game.Id, copy.Id, null, null, cancellationToken, reservation.ProfileId);
            var directory = startInfo.WorkingDirectory;
            var launchedProcess = process!;
            var tree = new LocalProcessTree(launchedProcess, directory);
            reservation.MarkObserved();
            Publish(reservation, GameLaunchState.GameObserved,
                LocalizationService.TranslateKey("GameLaunchObserved"));
            QueueTracking(copy.Id, reservationKey, reservation,
                ct => TrackSessionAsync(launchedProcess, tree, sessionId, reservation, ct), cancellationToken);
            process = null;
            SessionChanged?.Invoke();
        }
        catch
        {
            ((ICollection<KeyValuePair<long, string>>)_launcherSessions).Remove(new(copy.Id, reservation.Id));
            if (sessionId != 0) await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None);
            process?.Dispose();
            Publish(reservation, GameLaunchState.Failed, LocalizationService.TranslateKey("GameLaunchFailed"));
            SessionChanged?.Invoke();
            throw;
        }
    }

    public void ObserveManagedLaunch(Game game, GameCopy copy, Process launcherProcess, string accountExternalId,
        string libraryIdentity, string reservationId)
    {
        var reservationKey = ReservationKey(copy);
        if (!_launchReservations.TryGetValue(reservationKey, out var reservation))
        {
            launcherProcess.Dispose();
            TrackingFailed?.Invoke();
            return;
        }
        if (reservation.IsExpired(DateTimeOffset.UtcNow))
        {
            Publish(reservation, GameLaunchState.TimedOut, LocalizationService.TranslateKey("GameLaunchTimedOut"));
            RemoveReservation(reservationKey, reservation);
            launcherProcess.Dispose();
            TrackingFailed?.Invoke();
            return;
        }
        if (!string.Equals(reservation.Id, reservationId, StringComparison.Ordinal))
        {
            launcherProcess.Dispose();
            TrackingFailed?.Invoke();
            return;
        }
        if (!reservation.TryAttachTracking()) { launcherProcess.Dispose(); return; }
        if (!_launcherSessions.TryAdd(copy.Id, reservation.Id))
        {
            Publish(reservation, GameLaunchState.Failed, LocalizationService.TranslateKey("GameLaunchRequestFailed"));
            RemoveReservation(reservationKey, reservation); launcherProcess.Dispose(); return;
        }
        LocalProcessTree tree;
        try { tree = new LocalProcessTree(launcherProcess, copy.WorkingDirectory); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            launcherProcess.Dispose(); ((ICollection<KeyValuePair<long, string>>)_launcherSessions).Remove(new(copy.Id, reservation.Id));
            Publish(reservation, GameLaunchState.Failed, LocalizationService.TranslateKey("GameLaunchTrackingFailed"));
            RemoveReservation(reservationKey, reservation); TrackingFailed?.Invoke(); return;
        }
        Publish(reservation, GameLaunchState.WaitingForGame,
            LocalizationService.TranslateKey("GameLaunchWaitingForGame"));
        QueueTracking(copy.Id, reservationKey, reservation,
            ct => TrackManagedSessionAsync(game, copy, launcherProcess, tree, accountExternalId, libraryIdentity, reservation, ct), CancellationToken.None);
    }

    private (string Key, LaunchReservation Reservation) ReserveLaunch(Game game, GameCopy copy, string profileId)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _launchReservations)
            if (entry.Value.IsExpired(now)) RemoveReservation(entry.Key, entry.Value);

        var key = ReservationKey(copy);
        var reservation = new LaunchReservation(now, now + LaunchRequestTimeout, profileId, game, copy);
        if (!_launchReservations.TryAdd(key, reservation))
            throw new InvalidOperationException("Ya hay una solicitud de inicio activa para esta copia.");
        return (key, reservation);
    }

    private static string ReservationKey(GameCopy copy)
    {
        var copyIdentity = string.IsNullOrWhiteSpace(copy.StableId)
            ? $"{copy.Store}|{copy.ExternalId}|{copy.Id}"
            : copy.StableId;
        return $"{copy.LibraryIdentity ?? "legacy"}|{copyIdentity}";
    }

    private void RemoveReservation(string key, LaunchReservation reservation) =>
        ((System.Collections.Generic.ICollection<KeyValuePair<string, LaunchReservation>>)_launchReservations)
            .Remove(new(key, reservation));

    private sealed class LaunchReservation(DateTimeOffset requestedAtUtc, DateTimeOffset expiresAtUtc, string profileId, Game game, GameCopy copy)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string ProfileId { get; } = profileId;
        public long GameId { get; } = game.Id;
        public long CopyId { get; } = copy.Id;
        public string Store { get; } = copy.Store;
        public string GameTitle { get; } = game.Title;
        public EmulatedLaunchEvidence? Emulation { get; set; }
        public long RequestedAtUtcTicks { get; } = requestedAtUtc.UtcDateTime.Ticks;
        private long _expiresAtTicks = expiresAtUtc.UtcDateTime.Ticks;
        private int _trackingAttached;
        public bool HasTracking => Volatile.Read(ref _trackingAttached) != 0;
        public bool IsExpired(DateTimeOffset now) => !HasTracking && Interlocked.Read(ref _expiresAtTicks) is var ticks
            && ticks != long.MaxValue && ticks <= now.UtcDateTime.Ticks;
        public void SetDeadline(DateTimeOffset deadline) => Interlocked.Exchange(ref _expiresAtTicks, deadline.UtcDateTime.Ticks);
        public bool TryAttachTracking() => Interlocked.CompareExchange(ref _trackingAttached, 1, 0) == 0;
        public void MarkObserved() => Interlocked.Exchange(ref _expiresAtTicks, long.MaxValue);
    }

    private async Task TrackDirectorySessionGameAsync(Game game, GameCopy copy, LaunchReservation reservation, CancellationToken ct)
    {
        try
        {
            var observer = new GameInstallationProcessObserver(copy.WorkingDirectory, reservation.RequestedAtUtcTicks);
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < ProtocolHandoffTimeout)
            {
                ct.ThrowIfCancellationRequested();
                var evidence = observer.Scan().FirstOrDefault();
                if (evidence is not null)
                {
                    Process? process = null;
                    try
                    {
                        process = Process.GetProcessById(evidence.ProcessId);
                        if (!process.HasExited)
                        {
                            var tree = new LocalProcessTree(process, copy.WorkingDirectory);
                            var session = await store.StartSessionAsync(game.Id, copy.Id, null, null, ct, reservation.ProfileId);
                            reservation.MarkObserved();
                            Publish(reservation, GameLaunchState.GameObserved,
                                LocalizationService.TranslateKey("GameLaunchObserved"));
                            SessionChanged?.Invoke();
                            await TrackSessionAsync(process, tree, session, reservation, ct);
                            return;
                        }
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        process?.Dispose();
                    }
                }
                await Task.Delay(500, ct);
            }
            Publish(reservation, GameLaunchState.TimedOut,
                LocalizationService.TranslateKey("GameLaunchProtocolTimedOut"));
        }
        catch (OperationCanceledException) { }
    }

    private async Task TrackRockstarGameAsync(Game game, GameCopy copy, LaunchReservation reservation, CancellationToken ct)
    {
        try
        {
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(90))
            {
                foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(copy.LaunchTarget)))
                {
                    var selected = false;
                    try
                    {
                        if (!string.Equals(process.MainModule?.FileName, copy.LaunchTarget, StringComparison.OrdinalIgnoreCase)) continue;
                        if (process.StartTime.ToUniversalTime().Ticks < reservation.RequestedAtUtcTicks) continue;
                        var tree = new LocalProcessTree(process, copy.WorkingDirectory);
                        var session = await store.StartSessionAsync(game.Id, copy.Id, null, null, ct, reservation.ProfileId);
                        reservation.MarkObserved();
                        Publish(reservation, GameLaunchState.GameObserved,
                            LocalizationService.TranslateKey("GameLaunchObserved"));
                        SessionChanged?.Invoke();
                        selected = true; await TrackSessionAsync(process, tree, session, reservation, ct); return;
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    finally { if (!selected) process.Dispose(); }
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            Publish(reservation, GameLaunchState.TimedOut,
                LocalizationService.TranslateKey("GameLaunchRockstarTimedOut"));
        }
        catch (OperationCanceledException) { }
    }

    private async Task TrackSessionAsync(Process process, LocalProcessTree tree, long sessionId,
        LaunchReservation reservation, CancellationToken cancellationToken)
    {
        using (process)
        {
            var state = "Finished";
            GameProcessEvidence? latestEvidence = null;
            using var readiness = await CreateReadinessAsync(reservation.GameTitle);
            bool? wasReady = null;
            try
            {
                await tree.ObserveAsync(async seconds =>
                {
                    await store.CheckpointSessionAsync(sessionId, ActivePlaySeconds(reservation.Id, seconds), cancellationToken);
                    SessionChanged?.Invoke();
                }, cancellationToken, processObserved: evidence =>
                {
                    var ready = readiness.IsReady(evidence);
                    if (latestEvidence == evidence && wasReady == ready) return;
                    latestEvidence = evidence;
                    wasReady = ready;
                    if (ready)
                    {
                        Publish(reservation, GameLaunchState.WindowAvailable,
                            LocalizationService.TranslateKey("GameLaunchWindowAvailable"), evidence);
                        Publish(reservation, GameLaunchState.Running,
                            LocalizationService.TranslateKey("GameLaunchRunning"), evidence);
                    }
                    else Publish(reservation, GameLaunchState.GameObserved,
                        LocalizationService.TranslateKey("GameLaunchObserved"), evidence);
                });
            }
            catch (OperationCanceledException)
            {
                state = "Interrupted";
            }
            catch (InvalidOperationException)
            {
                state = "Interrupted";
                TrackingFailed?.Invoke();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                state = "Interrupted";
                TrackingFailed?.Invoke();
            }
            finally
            {
                var played = ActivePlaySeconds(reservation.Id, tree.ElapsedSeconds);
                await store.FinishSessionAsync(sessionId, played, state, CancellationToken.None);
                Publish(reservation, state == "Finished" ? GameLaunchState.Ended : GameLaunchState.Interrupted,
                    state == "Finished" ? LocalizationService.TranslateKey("GameLaunchEnded")
                        : LocalizationService.TranslateKey("GameLaunchInterrupted"),
                    latestEvidence);
                SessionChanged?.Invoke();
                if (state == "Finished") await RaiseSessionCompletedAsync(reservation, played, persisted: true);
            }
        }
    }

    private async Task TrackManagedSessionAsync(Game game, GameCopy copy, Process launcherProcess,
        LocalProcessTree tree, string accountExternalId, string libraryIdentity, LaunchReservation reservation,
        CancellationToken cancellationToken)
    {
        using (launcherProcess)
        {
            long sessionId = 0;
            var state = "Finished";
            var observedGame = false;
            GameProcessEvidence? latestEvidence = null;
            using var readiness = await CreateReadinessAsync(reservation.GameTitle);
            bool? wasReady = null;
            try
            {
                await tree.ObserveAsync(async seconds =>
                {
                    if (sessionId != 0) await store.CheckpointSessionAsync(sessionId, ActivePlaySeconds(reservation.Id, seconds), cancellationToken);
                    SessionChanged?.Invoke();
                }, cancellationToken, async () =>
                {
                    observedGame = true;
                    sessionId = await store.StartSessionAsync(game.Id, copy.Id, accountExternalId, libraryIdentity,
                        cancellationToken, reservation.ProfileId);
                    reservation.MarkObserved();
                    Publish(reservation, GameLaunchState.GameObserved,
                        LocalizationService.TranslateKey("GameLaunchObserved"));
                    SessionChanged?.Invoke();
                }, waitForGameDescendant: true, startupTimeout: TimeSpan.FromMinutes(2),
                    processObserved: evidence =>
                    {
                        var ready = readiness.IsReady(evidence);
                        if (latestEvidence == evidence && wasReady == ready) return;
                        latestEvidence = evidence;
                        wasReady = ready;
                        if (ready)
                        {
                            Publish(reservation, GameLaunchState.WindowAvailable,
                                LocalizationService.TranslateKey("GameLaunchWindowAvailable"), evidence);
                            Publish(reservation, GameLaunchState.Running,
                                LocalizationService.TranslateKey("GameLaunchRunning"), evidence);
                        }
                        else Publish(reservation, GameLaunchState.GameObserved,
                            LocalizationService.TranslateKey("GameLaunchObserved"), evidence);
                    });
            }
            catch (OperationCanceledException)
            {
                state = "Interrupted";
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                state = "Interrupted";
                TrackingFailed?.Invoke();
            }
            finally
            {
                if (sessionId != 0)
                {
                    var played = ActivePlaySeconds(reservation.Id, tree.ElapsedSeconds);
                    await store.FinishSessionAsync(sessionId, played, state, CancellationToken.None);
                    Publish(reservation, state == "Finished" ? GameLaunchState.Ended : GameLaunchState.Interrupted,
                        state == "Finished" ? LocalizationService.TranslateKey("GameLaunchEnded")
                            : LocalizationService.TranslateKey("GameLaunchInterrupted"),
                        latestEvidence);
                    SessionChanged?.Invoke();
                    if (state == "Finished") await RaiseSessionCompletedAsync(reservation, played, persisted: true);
                }
                else if (!observedGame)
                    Publish(reservation, GameLaunchState.TimedOut,
                        LocalizationService.TranslateKey("GameLaunchGameNotObserved"));
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
}
