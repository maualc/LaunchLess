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
    private Process? _guard;
    private int _disposing;

    private LinuxGameSession(Process process, bool isolated, LibraryStore store, long sessionId, LinuxEmulatedLaunchContext? emulation)
    {
        _process = process;
        _isolated = isolated;
        Emulation = emulation;
        LauncherExited = process.WaitForExitAsync();
        Completion = ObserveAsync(store, sessionId, _tracking.Token);
    }

    public Task<LinuxGameSessionResult> Completion { get; }
    internal Task LauncherExited { get; }
    public bool CanPause => _isolated && !Completion.IsCompleted;
    public bool IsPaused => Volatile.Read(ref _guard) is not null;
    public LinuxEmulatedLaunchContext? Emulation { get; }

    public LinuxRetroArchOverlaySession? TryCreateRetroArchOverlaySession()
    {
        if (Emulation is not { } emu || !LinuxRetroArchOverlaySession.IsRetroArchLaunch(emu.ExecutablePath, emu.Arguments))
            return null;
        return new LinuxRetroArchOverlaySession(emu, () => !Completion.IsCompleted && !_process.HasExited);
    }

    public static async Task<LinuxGameSession> StartAsync(LibraryStore store, GameCopy copy, ProcessStartInfo launch,
        CancellationToken cancellationToken = default)
    {
        var originalExe = launch.FileName;
        var originalArgs = launch.ArgumentList.ToArray();
        var originalWorkDir = launch.WorkingDirectory;
        var isolated = IsolateProcess(launch);
        var sessionId = await store.StartSessionAsync(copy.GameId, copy.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var process = Process.Start(launch) ?? throw new InvalidOperationException("The game did not start.");
            LinuxEmulatedLaunchContext? emuContext = string.Equals(copy.Store, "Emulador", StringComparison.OrdinalIgnoreCase)
                ? new LinuxEmulatedLaunchContext(originalExe, originalArgs, originalWorkDir, copy.ExternalId, process.Id, isolated)
                : null;
            return new(process, isolated, store, sessionId, emuContext);
        }
        catch
        {
            await store.FinishSessionAsync(sessionId, 0, "Failed", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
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
            if (_guard is not null) return;
            if (!CanPause || _process.HasExited) throw new InvalidOperationException("The game process group cannot be paused.");
            var group = LinuxProcfs.ReadSession(_process.Id).ToArray();
            if (_process.HasExited || !group.Any(identity => identity.Id == _process.Id))
                throw new InvalidOperationException("The original game process is unavailable.");
            _guard = await LinuxSuspensionGuard.PauseAsync(_process.Id, group, ct).ConfigureAwait(false);
            lock (_playClock) _played.Stop();
        }
        finally { _suspension.Release(); }
    }

    private async Task ResumeCoreAsync()
    {
        if (_guard is not { } guard) return;
        _guard = null;
        try { await LinuxSuspensionGuard.ResumeAsync(guard).ConfigureAwait(false); }
        finally { lock (_playClock) _played.Start(); }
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
                .TryAcquireSleepInhibitorAsync("Game session active", cancellationToken).ConfigureAwait(false);
            var elapsed = Stopwatch.StartNew();
            var nextCheckpoint = CheckpointInterval;
            var state = "Interrupted";
            try
            {
                using var timer = new PeriodicTimer(PollInterval);
                while (!_process.HasExited || (_isolated && LinuxProcfs.ReadSession(_process.Id).Any()))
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
