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
    private readonly Process _process;
    private readonly bool _isolated;
    private readonly string? _runtimeDirectory;
    private readonly string? _cgroupDirectory;
    private Process? _guard;
    private bool _cgroupFrozen;
    private int _disposing;

    private LinuxGameSession(Process process, bool isolated, LibraryStore store, long sessionId,
        LinuxEmulatedLaunchContext? emulation, string? runtimeDirectory, string? cgroupDirectory)
    {
        _process = process;
        _isolated = isolated;
        _runtimeDirectory = runtimeDirectory;
        _cgroupDirectory = cgroupDirectory;
        Emulation = emulation;
        LauncherExited = process.WaitForExitAsync();
        Completion = ObserveAsync(store, sessionId, _tracking.Token);
    }

    public Task<LinuxGameSessionResult> Completion { get; }
    internal Task LauncherExited { get; }
    public bool CanPause => (_isolated || _cgroupDirectory is not null) && !Completion.IsCompleted;
    public bool IsPaused => _cgroupFrozen || Volatile.Read(ref _guard) is not null;
    public TimeSpan ElapsedPlayed { get { lock (_playClock) return _played.Elapsed; } }
    public LinuxEmulatedLaunchContext? Emulation { get; }

    public IReadOnlyList<int> GetTrackedProcessIds()
    {
        var tracked = EnumerateTrackedIdentities();
        if (tracked.Count > 0) return tracked.Select(p => p.Id).ToArray();
        try { return _process.HasExited ? [] : [_process.Id]; }
        catch (InvalidOperationException) { return []; }
    }

    public LinuxRetroArchOverlaySession? TryCreateRetroArchOverlaySession()
    {
        if (Emulation is not { } emu || !LinuxRetroArchOverlaySession.IsRetroArchLaunch(emu.ExecutablePath, emu.Arguments))
            return null;
        return new LinuxRetroArchOverlaySession(emu, () => !Completion.IsCompleted && !_process.HasExited);
    }

    public static async Task<LinuxGameSession> StartAsync(LibraryStore store, GameCopy copy, ProcessStartInfo launch,
        CancellationToken cancellationToken = default, string? runtimeDirectory = null)
    {
        var originalExe = launch.FileName;
        var originalArgs = launch.ArgumentList.ToArray();
        var originalWorkDir = launch.WorkingDirectory;
        var scopeUnit = TryWrapSystemdScope(launch, copy.Id);
        var isolated = scopeUnit is not null || IsolateProcess(launch);
        var sessionId = await store.StartSessionAsync(copy.GameId, copy.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var process = Process.Start(launch) ?? throw new InvalidOperationException("The game did not start.");
            var cgroupDir = scopeUnit is not null ? LinuxProcfs.TryFindCgroupDirectory(process.Id) : null;
            LinuxEmulatedLaunchContext? emuContext = string.Equals(copy.Store, "Emulador", StringComparison.OrdinalIgnoreCase)
                ? new LinuxEmulatedLaunchContext(originalExe, originalArgs, originalWorkDir, copy.ExternalId, process.Id, isolated)
                : null;
            return new(process, isolated, store, sessionId, emuContext, runtimeDirectory, cgroupDir);
        }
        catch
        {
            await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    internal static string? TryWrapSystemdScope(ProcessStartInfo launch, long copyId, bool forceDisable = false)
    {
        if (forceDisable || File.Exists("/.flatpak-info")) return null;
        const string systemdRun = "/usr/bin/systemd-run";
        var xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!File.Exists(systemdRun) || string.IsNullOrWhiteSpace(xdgRuntime)
            || !Directory.Exists(Path.Combine(xdgRuntime, "systemd")))
            return null;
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
            if (!CanPause || _process.HasExited) throw new InvalidOperationException("The game process group cannot be paused.");

            var group = EnumerateTrackedIdentities();
            if (_cgroupDirectory is not null && LinuxSuspensionGuard.TrySetCgroupFrozen(_cgroupDirectory, frozen: true))
            {
                _cgroupFrozen = true;
                PersistPausedState(group);
                lock (_playClock) _played.Stop();
                return;
            }

            if (_process.HasExited || !group.Any(identity => identity.Id == _process.Id))
                throw new InvalidOperationException("The original game process is unavailable.");
            _guard = await LinuxSuspensionGuard.PauseAsync(_process.Id, group, ct).ConfigureAwait(false);
            PersistPausedState(group);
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
        else if (!_process.HasExited)
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }

        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline && !Completion.IsCompleted)
        {
            if (_process.HasExited && EnumerateTrackedIdentities().Count == 0)
                return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        var survivors = EnumerateTrackedIdentities();
        if (survivors.Count > 0)
            LinuxSuspensionGuard.SendTerminateOrKill(survivors, forceKill: true);
        if (!_process.HasExited)
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        return true;
    }

    private IReadOnlyList<LinuxProcessIdentity> EnumerateTrackedIdentities()
    {
        if (_cgroupDirectory is not null)
        {
            var cgroupProcs = LinuxProcfs.ReadCgroupProcesses(_cgroupDirectory);
            if (cgroupProcs.Count > 0) return cgroupProcs;
        }
        if (_isolated)
        {
            var session = LinuxProcfs.ReadSession(_process.Id).ToArray();
            if (session.Length > 0) return session;
        }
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
        using (_process)
        {
            await using var sleepInhibitor = await LinuxShellIntegration
                .TryAcquireBestSleepInhibitorAsync("Game session active", cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.StartNew();
            var nextCheckpoint = CheckpointInterval;
            var state = "Interrupted";
            try
            {
                using var timer = new PeriodicTimer(PollInterval);
                while (!_process.HasExited || ((_isolated || _cgroupDirectory is not null) && EnumerateTrackedIdentities().Count > 0))
                {
                    if (elapsed.Elapsed >= nextCheckpoint)
                    {
                        await store.CheckpointSessionAsync(sessionId, ReadPlayedSeconds(), cancellationToken).ConfigureAwait(false);
                        nextCheckpoint = elapsed.Elapsed + CheckpointInterval;
                    }
                    await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
                }
                state = _process.ExitCode != 0 && elapsed.Elapsed < TimeSpan.FromSeconds(2) ? "Failed" : "Finished";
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
