using System.Diagnostics;
using System.Globalization;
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
    private int _disposing;

    private LinuxGameSession(Process process, bool isolated, LibraryStore store, long sessionId)
    {
        Completion = ObserveAsync(process, isolated, store, sessionId, _tracking.Token);
    }

    public Task<LinuxGameSessionResult> Completion { get; }

    public static async Task<LinuxGameSession> StartAsync(LibraryStore store, GameCopy copy, ProcessStartInfo launch,
        CancellationToken cancellationToken = default)
    {
        var isolated = IsolateProcess(launch);
        var sessionId = await store.StartSessionAsync(copy.GameId, copy.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var process = Process.Start(launch) ?? throw new InvalidOperationException("The game did not start.");
            return new(process, isolated, store, sessionId);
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

    private static async Task<LinuxGameSessionResult> ObserveAsync(Process process, bool isolated, LibraryStore store,
        long sessionId, CancellationToken cancellationToken)
    {
        using (process)
        {
            var elapsed = Stopwatch.StartNew();
            var nextCheckpoint = CheckpointInterval;
            var state = "Interrupted";
            try
            {
                using var timer = new PeriodicTimer(PollInterval);
                while (!process.HasExited || (isolated && HasSessionProcesses(process.Id)))
                {
                    if (elapsed.Elapsed >= nextCheckpoint)
                    {
                        await store.CheckpointSessionAsync(sessionId, (long)elapsed.Elapsed.TotalSeconds, cancellationToken).ConfigureAwait(false);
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

            var seconds = (long)elapsed.Elapsed.TotalSeconds;
            await store.FinishSessionAsync(sessionId, seconds, state, CancellationToken.None).ConfigureAwait(false);
            return new(state, seconds);
        }
    }

    private static bool HasSessionProcesses(int session)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        Span<Range> fields = stackalloc Range[5];
        foreach (var directory in Directory.EnumerateDirectories("/proc", "*", options))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var start = stat.LastIndexOf(')') + 1;
                var values = stat.AsSpan(start).TrimStart();
                var count = values.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries);
                if (count < 5 || values[fields[0]] is "Z" or "X") continue;
                if (int.TryParse(values[fields[3]], NumberStyles.None, CultureInfo.InvariantCulture, out var memberSession)
                    && memberSession == session) return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0) return;
        _tracking.Cancel();
        try { await Completion.ConfigureAwait(false); }
        finally { _tracking.Dispose(); }
    }
}
