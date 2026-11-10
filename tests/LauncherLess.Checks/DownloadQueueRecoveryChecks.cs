using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Downloads;
using LauncherLess.Desktop.Services.Epic;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;

internal static partial class Program
{
    private static async Task RunDownloadQueueRecoveryChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var api = new EpicApiClient();
        var sessions = new EpicSessionManager(api, new EpicSessionStore(library.Store));
        var runner = new NeverDownloadRunner();
        var saveCalls = 0;
        var validationCalls = 0;
        var executionCalls = 0;
        var persistedStates = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        Task PersistAsync(DownloadJob job, CancellationToken _)
        {
            if (Interlocked.Increment(ref saveCalls) == 1) throw new SqliteException("database is locked", 5);
            persistedStates[job.Id] = job.State;
            return Task.CompletedTask;
        }
        Task<DownloadJobValidation> ValidateAsync(DownloadJob _, CancellationToken __)
        {
            Interlocked.Increment(ref validationCalls);
            return Task.FromResult(new DownloadJobValidation(DownloadJobReadiness.Ready));
        }
        Task ExecuteAsync(DownloadJob job, CancellationToken _)
        {
            Interlocked.Increment(ref executionCalls);
            job.State = "Completed";
            persistedStates[job.Id] = job.State;
            return Task.CompletedTask;
        }

        await using var queue = new DownloadQueueManager(library.Store, sessions, null, runner, PersistAsync, ValidateAsync, ExecuteAsync);
        var job = new DownloadJob("storage-recovery-fixture", 1, 1, "Epic", "synthetic", "Synthetic recovery fixture",
            library.Root, Path.Combine(library.Root, "Synthetic game"), "en-US");
        var jobs = (ConcurrentDictionary<string, DownloadJob>)typeof(DownloadQueueManager)
            .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue)!;
        jobs[job.Id] = job;
        queue.JobChanged += _ => throw new InvalidOperationException("Synthetic observer failure.");

        var workerMethod = typeof(DownloadQueueManager).GetMethod("WorkerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var worker = Task.Run(async () => await (Task)workerMethod.Invoke(queue, null)!);
        typeof(DownloadQueueManager).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(queue, worker);
        typeof(DownloadQueueManager).GetMethod("SignalWorker", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(queue, null);

        await WaitUntilAsync(() => queue.HasStorageIssue, TimeSpan.FromSeconds(5));
        Check(queue.StorageState == DownloadQueueStorageState.TemporarilyUnavailable && job.State == "Queued",
            "A temporary write failure pauses the worker and restores the unstarted job to its queued state");
        Check(validationCalls == 1 && runner.Calls == 0,
            "The download engine does not start before the queue state is durably stored");

        await queue.RetryStorageAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => job.State == "Completed", TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => persistedStates.TryGetValue(job.Id, out var state) && state == "Completed", TimeSpan.FromSeconds(5));
        Check(!queue.HasStorageIssue && validationCalls == 2 && executionCalls == 1 && runner.Calls == 0,
            "Manual recovery executes the synthetic download exactly once");
        Check(persistedStates.TryGetValue(job.Id, out var persistedState) && persistedState == "Completed",
            "Recovery persists the final job state before the worker returns to its idle wait");

        Check(DownloadQueueManager.ClassifyStorageError(new IOException("temporary")) == DownloadQueueStorageState.TemporarilyUnavailable,
            "Filesystem availability failures are classified as temporary");
        Check(DownloadQueueManager.ClassifyStorageError(new UnauthorizedAccessException("read only")) == DownloadQueueStorageState.PersistentFailure,
            "Storage permission failures are classified as persistent");
        Check(DownloadQueueManager.ClassifyStorageError(new SqliteException("database locked", 5)) == DownloadQueueStorageState.TemporarilyUnavailable
            && DownloadQueueManager.ClassifyStorageError(new SqliteException("database full", 13)) == DownloadQueueStorageState.PersistentFailure,
            "SQLite busy and full failures receive different recovery states");

        await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Check(worker.IsCompleted && !worker.IsFaulted, "The recovered worker closes cleanly even when a job observer throws");

        Task FailPersistenceAsync(DownloadJob _, CancellationToken __) =>
            Task.FromException(new SqliteException("database is locked", 5));
        Task<DownloadJobValidation> ReadyAsync(DownloadJob _, CancellationToken __) =>
            Task.FromResult(new DownloadJobValidation(DownloadJobReadiness.Ready));
        await using var interruptedQueue = new DownloadQueueManager(library.Store, sessions, null,
            new NeverDownloadRunner(), FailPersistenceAsync, ReadyAsync);
        jobs = (ConcurrentDictionary<string, DownloadJob>)typeof(DownloadQueueManager)
            .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(interruptedQueue)!;
        jobs["storage-close-fixture"] = new DownloadJob("storage-close-fixture", 2, 2, "Epic", "synthetic-close",
            "Synthetic close fixture", library.Root, Path.Combine(library.Root, "Close fixture"), "en-US");
        var interruptedWorkerMethod = typeof(DownloadQueueManager).GetMethod("WorkerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var interruptedWorker = Task.Run(async () => await (Task)interruptedWorkerMethod.Invoke(interruptedQueue, null)!);
        typeof(DownloadQueueManager).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(interruptedQueue, interruptedWorker);
        typeof(DownloadQueueManager).GetMethod("SignalWorker", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(interruptedQueue, null);
        await WaitUntilAsync(() => interruptedQueue.HasStorageIssue, TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => jobs["storage-close-fixture"].State == "Queued", TimeSpan.FromSeconds(5));
        try { await interruptedQueue.CancelAsync("storage-close-fixture"); }
        catch (DownloadQueueStorageException) { }
        Check(jobs["storage-close-fixture"].State == "Canceled" && interruptedQueue.HasStorageIssue,
            "Canceling while storage is unavailable keeps the canceled state pending for recovery");
        await interruptedQueue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Check(interruptedWorker.IsCompleted && !interruptedWorker.IsFaulted,
            "Closing while storage recovery is waiting cancels the worker and releases its resources");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("A synthetic download queue condition did not settle in time.");
            await Task.Delay(10);
        }
    }

    private sealed class NeverDownloadRunner : IDownloadEngineProcessRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public long MaxDownloadBytesPerSecond { get; private set; }
        public void SetMaxDownloadBytesPerSecond(long bytesPerSecond) => MaxDownloadBytesPerSecond = bytesPerSecond;
        public Task<int> RunAsync(string engine, IReadOnlyList<string> arguments, string profileDirectory,
            Func<EngineProgress, Task>? progress = null, CancellationToken ct = default, StringBuilder? standardOutput = null,
            Action<System.Diagnostics.Process>? processStarted = null, StringBuilder? standardError = null, bool useDownloadProxy = false)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("The synthetic recovery check must never launch a download engine.");
        }
    }
}
