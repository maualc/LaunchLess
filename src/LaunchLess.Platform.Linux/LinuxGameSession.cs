using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxGameSessionResult(string State, long DurationSeconds);

[SupportedOSPlatform("linux")]
public sealed class LinuxGameSession : IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(10);
    private readonly CancellationTokenSource _tracking = new();
    private readonly SemaphoreSlim _suspension = new(1, 1);
    private readonly object _playClock = new();
    private readonly Stopwatch _played = Stopwatch.StartNew();
    private readonly Process? _process;
    private readonly int _rootPid;
    private readonly ulong _rootStartTime;
    private readonly int _rootSessionId;
    private readonly string? _steamAppId;
    private readonly string? _steamInstallDirectory;
    private readonly bool _isolated;
    private readonly string? _runtimeDirectory;
    private readonly string? _scopeUnit;
    private readonly string? _ownCgroup;
    private string? _cgroupDirectory;
    private Process? _guard;
    private bool _cgroupFrozen;
    private int _disposing;
    private static int _systemdUserScopeSupport = -1; // -1 unknown, 0 unsupported, 1 supported

    private LinuxGameSession(Process process, bool isolated, LibraryStore store, long sessionId, GameCopy copy,
        LinuxEmulatedLaunchContext? emulation, string? runtimeDirectory, string? scopeUnit, string? ownCgroup, string? cgroupDirectory)
    {
        _process = process;
        _rootPid = process.Id;
        var rootIdentity = LinuxProcfs.ReadProcess(process.Id);
        _rootStartTime = rootIdentity?.StartTime ?? 0;
        _rootSessionId = rootIdentity?.Session ?? process.Id;
        _isolated = isolated;
        _runtimeDirectory = runtimeDirectory;
        _scopeUnit = scopeUnit;
        _ownCgroup = ownCgroup;
        _cgroupDirectory = cgroupDirectory;
        GameId = copy.GameId;
        GameCopyId = copy.Id;
        SessionKey = $"copy:{copy.Id}:{sessionId}";
        Emulation = emulation;
        LauncherExited = process.WaitForExitAsync();
        Completion = ObserveAsync(store, sessionId, _tracking.Token);
    }

    private LinuxGameSession(LinuxProcessInfo observedRoot, LibraryStore store, long sessionId, GameCopy copy,
        string? steamAppId, string installDirectory, string? runtimeDirectory, string? cgroupDirectory)
    {
        _process = null;
        _rootPid = observedRoot.Pid;
        _rootStartTime = observedRoot.StartTime;
        _rootSessionId = observedRoot.Session;
        _steamAppId = steamAppId;
        _steamInstallDirectory = installDirectory;
        var currentSession = LinuxProcfs.ReadProcess(Environment.ProcessId)?.Session ?? -1;
        _isolated = observedRoot.Session > 1 && observedRoot.Session != currentSession;
        _runtimeDirectory = runtimeDirectory;
        _cgroupDirectory = cgroupDirectory;
        GameId = copy.GameId;
        GameCopyId = copy.Id;
        SessionKey = $"steam:{copy.Id}:{sessionId}";
        IsObservedSteamSession = true;
        LauncherExited = Task.CompletedTask;
        Completion = ObserveSteamAsync(store, sessionId, _tracking.Token);
    }

    public long GameId { get; }
    public long GameCopyId { get; }
    public string SessionKey { get; }
    public bool IsObservedSteamSession { get; }
    public Task<LinuxGameSessionResult> Completion { get; }
    internal Task LauncherExited { get; }
    public bool CanPause => (_isolated || ResolveScopeCgroupDirectory() is not null) && !Completion.IsCompleted;
    public bool IsPaused => _cgroupFrozen || Volatile.Read(ref _guard) is not null;
    internal bool IsCgroupFrozen => _cgroupFrozen;
    internal string? CgroupDirectory => ResolveScopeCgroupDirectory();
    public TimeSpan ElapsedPlayed { get { lock (_playClock) return _played.Elapsed; } }
    public LinuxEmulatedLaunchContext? Emulation { get; }

    public static bool HasQuickResumeBlockingProcess(IReadOnlyList<LinuxProcessInfo> tree) =>
        LinuxSuspensionGuard.HasQuickResumeBlockingProcess(tree);

    public bool IsQuickResumeBlockedByAntiCheat(out string? blockingProcess)
    {
        var tree = LinuxProcfs.EnrichIdentities(EnumerateTrackedIdentities());
        return LinuxSuspensionGuard.HasQuickResumeBlockingProcess(tree, out blockingProcess);
    }

    public IReadOnlyList<int> GetTrackedProcessIds()
    {
        var tracked = EnumerateTrackedIdentities();
        if (tracked.Count > 0) return tracked.Select(p => p.Id).ToArray();
        if (_process is null) return [];
        try { return _process.HasExited ? [] : [_process.Id]; }
        catch (InvalidOperationException) { return []; }
    }

    public LinuxRetroArchOverlaySession? TryCreateRetroArchOverlaySession()
    {
        if (Emulation is not { } emu || !LinuxRetroArchOverlaySession.IsRetroArchLaunch(emu.ExecutablePath, emu.Arguments))
            return null;
        return new LinuxRetroArchOverlaySession(emu, () => !Completion.IsCompleted && (_process is null || !_process.HasExited));
    }

    public static async Task<LinuxGameSession> StartAsync(LibraryStore store, GameCopy copy, ProcessStartInfo launch,
        CancellationToken cancellationToken = default, string? runtimeDirectory = null)
    {
        var originalExe = launch.FileName;
        var originalArgs = launch.ArgumentList.ToArray();
        var originalWorkDir = launch.WorkingDirectory;
        var scopeUnit = TryWrapSystemdScope(launch, copy.Id);
        var isolated = scopeUnit is null && IsolateProcess(launch);
        var ownCgroup = scopeUnit is not null ? LinuxProcfs.TryFindCgroupDirectory(Environment.ProcessId) : null;
        var sessionId = await store.StartSessionAsync(copy.GameId, copy.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var process = Process.Start(launch) ?? throw new InvalidOperationException("The game did not start.");
            var cgroupDir = scopeUnit is not null
                ? await WaitForScopeCgroupDirectoryAsync(process, scopeUnit, ownCgroup, cancellationToken).ConfigureAwait(false)
                : null;
            LinuxEmulatedLaunchContext? emuContext = string.Equals(copy.Store, "Emulador", StringComparison.OrdinalIgnoreCase)
                ? new LinuxEmulatedLaunchContext(originalExe, originalArgs, originalWorkDir, copy.ExternalId, process.Id, isolated || cgroupDir is not null)
                : null;
            return new(process, isolated, store, sessionId, copy, emuContext, runtimeDirectory, scopeUnit, ownCgroup, cgroupDir);
        }
        catch
        {
            await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Watches <c>/proc</c> for up to <paramref name="discoveryTimeout"/> (default 60 seconds) for a Steam-launched game
    /// process running inside <paramref name="installDirectory"/> or tagged with <c>SteamAppId=&lt;copy.ExternalId&gt;</c>
    /// in <c>/proc/&lt;pid&gt;/environ</c>, then records playtime and enables Quick Resume / Force Quit.
    /// Returns <see langword="null"/> if no matching game process starts before the timeout.
    /// </summary>
    public static async Task<LinuxGameSession?> StartSteamObservationAsync(
        LibraryStore store,
        GameCopy copy,
        string installDirectory,
        CancellationToken ct = default,
        TimeSpan? discoveryTimeout = null,
        string? runtimeDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(copy);

        var timeout = discoveryTimeout ?? TimeSpan.FromSeconds(60);
        var appId = string.Equals(copy.Store, "Steam", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(copy.ExternalId)
            ? copy.ExternalId.Trim()
            : null;
        var deadline = DateTimeOffset.UtcNow + timeout;
        LinuxProcessInfo? discovered = null;

        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var matches = LinuxProcfs.FindProcessesMatchingSteamGame(appId, installDirectory);
            if (matches.Count > 0)
            {
                discovered = matches.OrderBy(p => p.StartTime).First();
                break;
            }
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        if (discovered is null) return null;

        var sessionId = await store.StartSessionAsync(copy.GameId, copy.Id, ct).ConfigureAwait(false);
        var ownCgroup = LinuxProcfs.TryFindCgroupDirectory(Environment.ProcessId);
        var gameCgroup = LinuxProcfs.TryFindCgroupDirectory(discovered.Pid);
        // Only treat a Steam game's cgroup as freezable when it differs from LaunchLess's own cgroup (dedicated app scope).
        var safeCgroup = !string.IsNullOrWhiteSpace(gameCgroup) && !string.Equals(gameCgroup, ownCgroup, StringComparison.Ordinal)
            ? gameCgroup : null;

        return new LinuxGameSession(discovered, store, sessionId, copy, appId, installDirectory, runtimeDirectory, safeCgroup);
    }

    internal static string? TryWrapSystemdScope(ProcessStartInfo launch, long copyId, bool forceDisable = false)
    {
        if (forceDisable || !CanUseSystemdUserScope()) return null;
        const string systemdRun = "/usr/bin/systemd-run";
        var unit = $"launchless-game-{copyId}-{Guid.NewGuid().ToString("N")[..8]}.scope";
        var executable = launch.FileName;
        var arguments = launch.ArgumentList.ToArray();
        launch.FileName = systemdRun;
        launch.ArgumentList.Clear();
        launch.ArgumentList.Add("--user");
        launch.ArgumentList.Add("--scope");
        launch.ArgumentList.Add("--quiet");
        launch.ArgumentList.Add($"--unit={unit}");
        launch.ArgumentList.Add("--");
        launch.ArgumentList.Add(executable);
        foreach (var argument in arguments) launch.ArgumentList.Add(argument);
        return unit;
    }

    private static bool CanUseSystemdUserScope()
    {
        var cached = Volatile.Read(ref _systemdUserScopeSupport);
        if (cached >= 0) return cached == 1;
        var supported = ProbeSystemdUserScope();
        Volatile.Write(ref _systemdUserScopeSupport, supported ? 1 : 0);
        return supported;
    }

    private static bool ProbeSystemdUserScope()
    {
        if (File.Exists("/.flatpak-info")) return false;
        const string systemdRun = "/usr/bin/systemd-run";
        const string trueBin = "/bin/true";
        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!File.Exists(systemdRun) || !File.Exists(trueBin) || string.IsNullOrWhiteSpace(xdgRuntime)
            || !Directory.Exists(Path.Combine(xdgRuntime, "systemd"))
            || (!File.Exists(Path.Combine(xdgRuntime, "bus"))
                && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))))
            return false;
        try
        {
            var probe = new ProcessStartInfo(systemdRun)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            probe.ArgumentList.Add("--user");
            probe.ArgumentList.Add("--scope");
            probe.ArgumentList.Add("--quiet");
            probe.ArgumentList.Add("--");
            probe.ArgumentList.Add(trueBin);
            using var proc = Process.Start(probe);
            if (proc is null) return false;
            if (!proc.WaitForExit(2000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<string?> WaitForScopeCgroupDirectoryAsync(Process process, string scopeUnit, string? ownCgroup, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var candidate = FindScopeCgroupDirectory(process, scopeUnit, ownCgroup);
            if (candidate is not null) return candidate;
            bool exited;
            try { exited = process.HasExited; }
            catch (InvalidOperationException) { exited = true; }
            if (exited) break;
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
        return FindScopeCgroupDirectory(process, scopeUnit, ownCgroup);
    }

    private static string? FindScopeCgroupDirectory(Process? process, string scopeUnit, string? ownCgroup)
    {
        if (process is not null)
        {
            try
            {
                if (!process.HasExited
                    && LinuxProcfs.TryFindCgroupDirectory(process.Id) is { } procCgroup
                    && !string.Equals(procCgroup, ownCgroup, StringComparison.Ordinal)
                    && procCgroup.EndsWith(scopeUnit, StringComparison.Ordinal))
                {
                    return procCgroup;
                }
            }
            catch (InvalidOperationException) { }
        }
        return LinuxProcfs.TryFindScopeCgroupDirectory(scopeUnit, ownCgroup);
    }

    private string? ResolveScopeCgroupDirectory()
    {
        if (_cgroupDirectory is not null) return _cgroupDirectory;
        if (_scopeUnit is null) return null;
        var found = FindScopeCgroupDirectory(_process, _scopeUnit, _ownCgroup);
        if (found is not null) _cgroupDirectory = found;
        return found;
    }

    private static bool IsolateProcess(ProcessStartInfo launch)
    {
        const string setsid = "/usr/bin/setsid";
        if (!File.Exists(setsid)) return false;
        var executable = launch.FileName;
        var arguments = launch.ArgumentList.ToArray();
        launch.FileName = setsid;
        launch.ArgumentList.Clear();
        launch.ArgumentList.Add("--wait");
        launch.ArgumentList.Add("--");
        launch.ArgumentList.Add(executable);
        foreach (var argument in arguments) launch.ArgumentList.Add(argument);
        return true;
    }

    public async Task SetPausedAsync(bool paused, CancellationToken ct = default)
    {
        await _suspension.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposing) != 0) return;
            if (!paused)
            {
                await ResumeCoreAsync().ConfigureAwait(false);
                return;
            }
            if (_cgroupFrozen || _guard is not null) return;
            if (!CanPause || IsRootProcessExited()) throw new InvalidOperationException("The game process group cannot be paused.");

            var group = EnumerateTrackedIdentities();
            if (group.Count == 0)
                throw new InvalidOperationException("The game process group is unavailable.");

            var enriched = LinuxProcfs.EnrichIdentities(group);
            if (LinuxSuspensionGuard.HasQuickResumeBlockingProcess(enriched, out var antiCheat))
                throw new InvalidOperationException($"Quick Resume is blocked while anti-cheat ({antiCheat}) is running.");

            if (ResolveScopeCgroupDirectory() is { } cgroupDir && LinuxSuspensionGuard.TrySetCgroupFrozen(cgroupDir, frozen: true))
            {
                _cgroupFrozen = true;
                PersistPausedState(group);
                lock (_playClock) _played.Stop();
                return;
            }

            var targetSession = _process is not null ? _process.Id : _rootSessionId;
            if (_process is not null && (_process.HasExited || !group.Any(identity => identity.Id == _process.Id)))
                throw new InvalidOperationException("The original game process is unavailable.");
            var sessionMembers = group.Where(identity => identity.Session == targetSession).ToArray();
            if (sessionMembers.Length == 0)
                throw new InvalidOperationException("The game process session cannot be paused safely.");

            _guard = await LinuxSuspensionGuard.PauseAsync(targetSession, sessionMembers, ct).ConfigureAwait(false);
            PersistPausedState(sessionMembers);
            lock (_playClock) _played.Stop();
        }
        finally { _suspension.Release(); }
    }

    public async Task<bool> ForceQuitAsync(TimeSpan? gracePeriod = null, CancellationToken ct = default)
    {
        var timeout = gracePeriod ?? TimeSpan.FromSeconds(4);
        await _suspension.WaitAsync(ct).ConfigureAwait(false);
        try { await ResumeCoreAsync().ConfigureAwait(false); }
        finally { _suspension.Release(); }

        var processes = EnumerateTrackedIdentities();
        if (processes.Count > 0)
            LinuxSuspensionGuard.SendTerminateOrKill(processes, forceKill: false);
        else if (_process is not null && !_process.HasExited)
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !Completion.IsCompleted)
        {
            if (IsRootProcessExited() && EnumerateTrackedIdentities().Count == 0)
                return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        var survivors = EnumerateTrackedIdentities();
        if (survivors.Count > 0)
            LinuxSuspensionGuard.SendTerminateOrKill(survivors, forceKill: true);
        if (_process is not null && !_process.HasExited)
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        return true;
    }

    private bool IsRootProcessExited()
    {
        if (_process is not null)
        {
            try { return _process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
        var current = LinuxProcfs.ReadProcess(_rootPid);
        return current is null || current.Value.StartTime != _rootStartTime || current.Value.State is 'Z' or 'X';
    }

    private IReadOnlyList<LinuxProcessIdentity> EnumerateTrackedIdentities()
    {
        if (ResolveScopeCgroupDirectory() is { } cgroupDir)
        {
            var cgroupProcs = LinuxProcfs.ReadCgroupProcesses(cgroupDir)
                .Where(p => p.Id != Environment.ProcessId)
                .ToArray();
            if (cgroupProcs.Length > 0) return cgroupProcs;
        }
        if (IsObservedSteamSession)
        {
            var byPid = new Dictionary<int, LinuxProcessIdentity>();
            if (!IsRootProcessExited())
            {
                foreach (var p in LinuxProcfs.ReadProcessTree(_rootPid))
                    byPid[p.Id] = p;
            }
            if (_isolated && _rootSessionId > 1)
            {
                foreach (var p in LinuxProcfs.ReadSession(_rootSessionId))
                    byPid.TryAdd(p.Id, p);
            }
            if (byPid.Count == 0)
            {
                foreach (var p in LinuxProcfs.FindProcessesMatchingSteamGame(_steamAppId, _steamInstallDirectory))
                    byPid.TryAdd(p.Pid, new LinuxProcessIdentity(p.Pid, p.Session, p.StartTime, p.State, p.ParentId, p.CommandName));
            }
            return byPid.Values.ToArray();
        }
        if (_isolated && _process is not null)
        {
            var session = LinuxProcfs.ReadSession(_process.Id).ToArray();
            if (session.Length > 0) return session;
        }
        if (_process is null) return [];
        try { return _process.HasExited ? [] : LinuxProcfs.ReadProcessTree(_process.Id); }
        catch (InvalidOperationException) { return []; }
    }

    private void PersistPausedState(IReadOnlyList<LinuxProcessIdentity> group)
    {
        if (string.IsNullOrWhiteSpace(_runtimeDirectory)) return;
        var entries = group.Select(p => new LinuxPausedStateEntry(p.Id, p.StartTime, _cgroupFrozen ? _cgroupDirectory : null)).ToArray();
        LinuxSuspensionGuard.SavePausedState(_runtimeDirectory, entries);
    }

    private void ClearPausedState()
    {
        if (!string.IsNullOrWhiteSpace(_runtimeDirectory))
            LinuxSuspensionGuard.SavePausedState(_runtimeDirectory, []);
    }

    private async Task ResumeCoreAsync()
    {
        if (_cgroupFrozen)
        {
            _cgroupFrozen = false;
            try { _ = LinuxSuspensionGuard.TrySetCgroupFrozen(_cgroupDirectory, frozen: false); }
            finally
            {
                ClearPausedState();
                lock (_playClock) _played.Start();
            }
            return;
        }

        if (_guard is not { } guard) return;
        _guard = null;
        try { await LinuxSuspensionGuard.ResumeAsync(guard).ConfigureAwait(false); }
        finally
        {
            ClearPausedState();
            lock (_playClock) _played.Start();
        }
    }

    private long ReadPlayedSeconds()
    {
        lock (_playClock) return (long)_played.Elapsed.TotalSeconds;
    }

    private async Task<LinuxGameSessionResult> ObserveAsync(LibraryStore store, long sessionId, CancellationToken cancellationToken)
    {
        var process = _process ?? throw new InvalidOperationException("Process session has no root process.");
        using (process)
        {
            await using var sleepInhibitor = await LinuxShellIntegration
                .TryAcquireBestSleepInhibitorAsync("Game session active", cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.StartNew();
            var nextCheckpoint = CheckpointInterval;
            var state = "Interrupted";
            try
            {
                using var timer = new PeriodicTimer(PollInterval);
                while (!process.HasExited || ((_isolated || ResolveScopeCgroupDirectory() is not null) && EnumerateTrackedIdentities().Count > 0))
                {
                    if (elapsed.Elapsed >= nextCheckpoint)
                    {
                        await store.CheckpointSessionAsync(sessionId, ReadPlayedSeconds(), cancellationToken).ConfigureAwait(false);
                        nextCheckpoint = elapsed.Elapsed + CheckpointInterval;
                    }
                    await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
                }
                state = process.ExitCode != 0 && elapsed.Elapsed < TimeSpan.FromSeconds(2) ? "Failed" : "Finished";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                AppDiagnosticsLog.Warning("LinuxGameSession", "Game session tracking ended", error);
            }

            var seconds = ReadPlayedSeconds();
            await store.FinishSessionAsync(sessionId, seconds, state, CancellationToken.None).ConfigureAwait(false);
            return new(state, seconds);
        }
    }

    private async Task<LinuxGameSessionResult> ObserveSteamAsync(LibraryStore store, long sessionId, CancellationToken cancellationToken)
    {
        await using var sleepInhibitor = await LinuxShellIntegration
            .TryAcquireBestSleepInhibitorAsync("Steam game session active", cancellationToken).ConfigureAwait(false);
        var elapsed = Stopwatch.StartNew();
        var nextCheckpoint = CheckpointInterval;
        var state = "Interrupted";
        var consecutiveMisses = 0;
        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            while (true)
            {
                if (!IsRootProcessExited() || EnumerateTrackedIdentities().Count > 0)
                {
                    consecutiveMisses = 0;
                }
                else
                {
                    // Allow brief handoff between a Steam launcher stub and the real game binary (~2s grace).
                    consecutiveMisses++;
                    if (consecutiveMisses >= 4) break;
                }

                if (elapsed.Elapsed >= nextCheckpoint)
                {
                    await store.CheckpointSessionAsync(sessionId, ReadPlayedSeconds(), cancellationToken).ConfigureAwait(false);
                    nextCheckpoint = elapsed.Elapsed + CheckpointInterval;
                }
                await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
            }
            state = "Finished";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            AppDiagnosticsLog.Warning("LinuxGameSession", "Steam game session tracking ended", error);
        }

        var seconds = ReadPlayedSeconds();
        await store.FinishSessionAsync(sessionId, seconds, state, CancellationToken.None).ConfigureAwait(false);
        return new(state, seconds);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        await _suspension.WaitAsync().ConfigureAwait(false);
        try { await ResumeCoreAsync().ConfigureAwait(false); }
        finally
        {
            _suspension.Release();
            _tracking.Cancel();
            try { await Completion.ConfigureAwait(false); }
            finally { _tracking.Dispose(); }
        }
    }
}

/// <summary>
/// Tracks multiple concurrent and Quick-Resume-paused <see cref="LinuxGameSession"/> instances so users can
/// suspend Game A, launch and play Game B, and seamlessly switch between or terminate any tracked session.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxGameSessionRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<long, LinuxGameSession> _sessions = new();
    private long _lastFocusedCopyId;

    public event Action? SessionsChanged;

    public IReadOnlyList<LinuxGameSession> ActiveSessions =>
        _sessions.Values.Where(s => !s.Completion.IsCompleted).ToArray();

    public IReadOnlyList<LinuxGameSession> PausedSessions =>
        _sessions.Values.Where(s => !s.Completion.IsCompleted && s.IsPaused).ToArray();

    public LinuxGameSession? PrimarySession
    {
        get
        {
            var focusedId = Volatile.Read(ref _lastFocusedCopyId);
            if (focusedId > 0 && _sessions.TryGetValue(focusedId, out var focused)
                && !focused.Completion.IsCompleted && !focused.IsPaused)
                return focused;
            return _sessions.Values.FirstOrDefault(s => !s.Completion.IsCompleted && !s.IsPaused)
                ?? _sessions.Values.FirstOrDefault(s => !s.Completion.IsCompleted);
        }
    }

    public void Register(LinuxGameSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessions[session.GameCopyId] = session;
        Volatile.Write(ref _lastFocusedCopyId, session.GameCopyId);
        RaiseChanged();

        _ = session.Completion.ContinueWith(_ =>
        {
            if (_sessions.TryGetValue(session.GameCopyId, out var current) && ReferenceEquals(current, session))
            {
                _sessions.TryRemove(session.GameCopyId, out var _);
                RaiseChanged();
            }
        }, TaskScheduler.Default);
    }

    public bool TryGetSession(long gameCopyId, out LinuxGameSession? session)
    {
        if (_sessions.TryGetValue(gameCopyId, out var found) && !found.Completion.IsCompleted)
        {
            session = found;
            return true;
        }
        session = null;
        return false;
    }

    public async Task PauseAllActiveExceptAsync(long? keepGameCopyId = null, CancellationToken ct = default)
    {
        var changed = false;
        foreach (var session in ActiveSessions)
        {
            if (keepGameCopyId is { } keep && session.GameCopyId == keep) continue;
            if (session.IsPaused || !session.CanPause) continue;
            await session.SetPausedAsync(true, ct).ConfigureAwait(false);
            changed = true;
        }
        if (changed) RaiseChanged();
    }

    public async Task ResumeSessionAsync(long gameCopyId, bool pauseOthers = true, CancellationToken ct = default)
    {
        if (!TryGetSession(gameCopyId, out var target) || target is null)
            throw new InvalidOperationException("No active session found for this game.");
        if (pauseOthers)
            await PauseAllActiveExceptAsync(gameCopyId, ct).ConfigureAwait(false);
        if (target.IsPaused)
            await target.SetPausedAsync(false, ct).ConfigureAwait(false);
        Volatile.Write(ref _lastFocusedCopyId, gameCopyId);
        RaiseChanged();
    }

    public async Task<bool> ForceQuitSessionAsync(long gameCopyId, TimeSpan? gracePeriod = null, CancellationToken ct = default)
    {
        if (!TryGetSession(gameCopyId, out var target) || target is null) return false;
        var result = await target.ForceQuitAsync(gracePeriod, ct).ConfigureAwait(false);
        RaiseChanged();
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        var snapshot = _sessions.Values.ToArray();
        _sessions.Clear();
        foreach (var session in snapshot)
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { AppDiagnosticsLog.Warning("LinuxGameSessionRegistry", "Failed disposing game session.", error); }
        }
    }

    private void RaiseChanged()
    {
        try { SessionsChanged?.Invoke(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("LinuxGameSessionRegistry", "SessionsChanged handler failed.", error); }
    }
}
