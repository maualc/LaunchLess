using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.IO;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Services.Media;

public enum MediaWorkClass { ProviderQuery, ImageTransfer, HeavyMedia }
public enum MediaJobState { Queued, Running, Paused, Completed, Failed, Cancelled }

public sealed record MediaWorkProgress(long BytesCompleted, long? TotalBytes = null, string? Stage = null);
public sealed record MediaJobSnapshot(
    string Id, string Title, GameMediaKind Kind, MediaNetworkOperation Operation, MediaRequestTrigger Trigger,
    MediaJobState State, long BytesCompleted, long? TotalBytes, string? Stage, string? ErrorMessage,
    bool CanCancel, bool CanRetry, int Attempt, DateTimeOffset UpdatedAtUtc)
{
    public string StatusLabel => LocalizationService.TranslateKey(State switch
    {
        MediaJobState.Queued => "MediaJobStatusQueued",
        MediaJobState.Running => "MediaJobStatusRunning",
        MediaJobState.Paused => "MediaJobStatusPaused",
        MediaJobState.Completed => "MediaJobStatusCompleted",
        MediaJobState.Failed => "MediaJobStatusFailed",
        _ => "MediaJobStatusCancelled"
    });
    public string? DisplayStage => Stage is null ? null : Stage.StartsWith("MediaJobStage", StringComparison.Ordinal)
        ? LocalizationService.TranslateKey(Stage) : LocalizationService.Translate(Stage);
    public string? DisplayErrorMessage => ErrorMessage is null ? null : LocalizationService.TranslateKey(ErrorMessage);

    public double ProgressPercent => TotalBytes is > 0 ? Math.Clamp(BytesCompleted * 100d / TotalBytes.Value, 0, 100)
        : State == MediaJobState.Completed ? 100 : 0;
}
public sealed record MediaJobTicket<T>(string Id, Task<T> Completion);

public sealed class MediaTransientException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
    : IOException(message, innerException)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class MediaWorkQueue : IAsyncDisposable
{
    private const int MaximumRetainedJobs = 100;
    private readonly MediaPolicyService _policy;
    private readonly Func<bool> _hasActiveGameSession;
    private readonly object _lifecycleGate = new();
    private readonly ConcurrentDictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _workers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _providerQueries = new(2, 2);
    private readonly SemaphoreSlim _imageTransfers = new(2, 2);
    private readonly SemaphoreSlim _heavyMedia = new(1, 1);
    private readonly SemaphoreSlim _trailerStreams = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private int _pauseHeavyWorkWhileGameRuns = 1;
    private int _disposed;

    public event Action? JobsChanged;
    public bool PauseHeavyWorkWhileGameRuns => Volatile.Read(ref _pauseHeavyWorkWhileGameRuns) != 0;

    public MediaWorkQueue(MediaPolicyService policy, Func<bool>? hasActiveGameSession = null)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _hasActiveGameSession = hasActiveGameSession ?? (() => false);
    }

    public IReadOnlyList<MediaJobSnapshot> GetJobs() => _jobs.Values.Select(entry => entry.Snapshot)
        .OrderByDescending(job => job.State is MediaJobState.Queued or MediaJobState.Running or MediaJobState.Paused)
        .ThenByDescending(job => job.UpdatedAtUtc).Take(MaximumRetainedJobs).ToArray();

    public async Task<MediaJobTicket<T>> EnqueueAsync<T>(string title, GameMediaKind kind, MediaNetworkOperation operation,
        MediaRequestTrigger trigger, MediaWorkClass workClass,
        Func<IProgress<MediaWorkProgress>, CancellationToken, Task<T>> execute, CancellationToken cancellationToken = default)
    {
        CancellationToken shutdownToken;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            shutdownToken = _shutdown.Token;
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(execute);
        var id = Guid.NewGuid().ToString("N");
        async Task<object?> ExecuteObject(IProgress<MediaWorkProgress> progress, CancellationToken token) => await execute(progress, token);
        var entry = new JobEntry(id, title, kind, operation, trigger, workClass, ExecuteObject,
            CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, cancellationToken), cancellationToken);
        var decision = await _policy.AdmitAsync(kind, operation, trigger, () => _jobs[id] = entry, cancellationToken);
        if (!decision.Allowed)
        {
            entry.Cancellation.Dispose();
            throw new MediaPolicyDeniedException(decision.Reason);
        }
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _jobs.TryRemove(id, out _);
                entry.Dispose();
                throw new ObjectDisposedException(nameof(MediaWorkQueue));
            }
            StartLocked(entry, null, _shutdown.Token);
        }
        PublishChanged();
        PruneHistory();
        return new MediaJobTicket<T>(id, AwaitResult<T>(entry.Completion.Task));
    }

    public async Task<bool> CancelAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_jobs.TryGetValue(id, out var entry) || !entry.Snapshot.CanCancel) return false;
        entry.RequestCancellation();
        await Task.Yield();
        return true;
    }

    public async Task<bool> RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_jobs.TryGetValue(id, out var entry) || !entry.Snapshot.CanRetry) return false;
        var decision = await _policy.EvaluateAsync(entry.Kind, entry.Operation, entry.Trigger, cancellationToken);
        if (!decision.Allowed) throw new MediaPolicyDeniedException(decision.Reason);
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!entry.TryPrepareRetry(_shutdown.Token, out var delay)) return false;
            StartLocked(entry, delay, _shutdown.Token);
        }
        PublishChanged();
        return true;
    }

    public Task<T> WaitForCurrentAttemptAsync<T>(string id)
    {
        if (!_jobs.TryGetValue(id, out var entry)) throw new KeyNotFoundException("No existe el trabajo multimedia.");
        return AwaitResult<T>(entry.Completion.Task);
    }

    public void CancelCategory(MediaContentCategory category, MediaRequestTrigger? trigger = null,
        MediaNetworkOperation? operation = null)
    {
        foreach (var entry in _jobs.Values)
        {
            var job = entry.Snapshot;
            if (MediaPolicyService.CategoryFor(entry.Kind) != category
                || trigger is not null && job.Trigger != trigger
                || operation is not null && job.Operation != operation
                || !job.CanCancel) continue;
            entry.RequestCancellation();
        }
        PublishChanged();
    }

    public void CancelCategoryNetworkWork(MediaContentCategory category, MediaRequestTrigger? trigger = null)
    {
        foreach (var entry in _jobs.Values)
        {
            var job = entry.Snapshot;
            if (MediaPolicyService.CategoryFor(entry.Kind) != category
                || job.Operation == MediaNetworkOperation.LocalProcessing
                || trigger is not null && job.Trigger != trigger
                || !job.CanCancel) continue;
            entry.RequestCancellation();
        }
        PublishChanged();
    }

    public void CancelAllNetworkWork()
    {
        foreach (var entry in _jobs.Values)
            if (entry.Snapshot.Operation != MediaNetworkOperation.LocalProcessing && entry.Snapshot.CanCancel)
                entry.RequestCancellation();
        PublishChanged();
    }

    public void SetPauseHeavyWorkWhileGameRuns(bool value)
    {
        Volatile.Write(ref _pauseHeavyWorkWhileGameRuns, value ? 1 : 0);
        NotifyGameSessionChanged();
    }

    public void NotifyGameSessionChanged()
    {
        var changed = false;
        lock (_lifecycleGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var pause = PauseHeavyWorkWhileGameRuns && _hasActiveGameSession();
            foreach (var entry in _jobs.Values.Where(entry => entry.WorkClass == MediaWorkClass.HeavyMedia))
            {
                if (pause && entry.Snapshot.State == MediaJobState.Running)
                    changed |= entry.RequestPauseForGame();
                else if (!pause && entry.TryResumeAfterGame())
                {
                    changed = true;
                    StartLocked(entry, null, _shutdown.Token);
                }
            }
        }
        if (changed) PublishChanged();
    }

    private void StartLocked(JobEntry entry, TimeSpan? retryDelay, CancellationToken shutdownToken)
    {
        var task = Task.Run(() => RunAsync(entry, retryDelay, shutdownToken));
        _workers[entry.Id] = task;
        _ = task.ContinueWith(_ => ((ICollection<KeyValuePair<string, Task>>)_workers).Remove(new(entry.Id, task)),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunAsync(JobEntry entry, TimeSpan? retryDelay, CancellationToken shutdownToken)
    {
        var token = entry.Cancellation.Token;
        var gate = entry.WorkClass switch
        {
            MediaWorkClass.ProviderQuery => _providerQueries,
            MediaWorkClass.ImageTransfer => _imageTransfers,
            MediaWorkClass.HeavyMedia when entry.Kind == GameMediaKind.Trailer
                && entry.Operation == MediaNetworkOperation.Streaming => _trailerStreams,
            _ => _heavyMedia
        };
        var acquired = false;
        try
        {
            if (retryDelay is { } delay && delay > TimeSpan.Zero) await Task.Delay(delay, token);
            while (true)
            {
                while (entry.WorkClass == MediaWorkClass.HeavyMedia && PauseHeavyWorkWhileGameRuns && _hasActiveGameSession())
                {
                    entry.SetState(MediaJobState.Paused, stage: "MediaJobStageWaitingForGame");
                    PublishChanged();
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                }
                await gate.WaitAsync(token); acquired = true;
                if (entry.WorkClass != MediaWorkClass.HeavyMedia || !PauseHeavyWorkWhileGameRuns || !_hasActiveGameSession()) break;
                gate.Release(); acquired = false;
            }
            token.ThrowIfCancellationRequested(); shutdownToken.ThrowIfCancellationRequested();
            var decision = await _policy.EvaluateAsync(entry.Kind, entry.Operation, entry.Trigger, token);
            if (!decision.Allowed)
            {
                entry.RequestCancellation(userInitiated: false);
                throw new OperationCanceledException(decision.Reason, token);
            }
            entry.SetState(MediaJobState.Running, stage: null);
            PublishChanged();
            var progress = new InlineProgress(value =>
            {
                entry.SetProgress(value);
                PublishChanged();
            });
            var result = await entry.Execute(progress, token);
            token.ThrowIfCancellationRequested();
            entry.SetCompleted(result);
            PublishChanged();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || shutdownToken.IsCancellationRequested)
        {
            if (entry.TryRequeueAfterGamePause(shutdownToken))
            {
                PublishChanged();
                if (!PauseHeavyWorkWhileGameRuns || !_hasActiveGameSession())
                {
                    lock (_lifecycleGate)
                    {
                        if (Volatile.Read(ref _disposed) == 0 && entry.TryResumeAfterGame())
                            StartLocked(entry, null, _shutdown.Token);
                    }
                }
                return;
            }
            entry.SetCancelled();
            entry.Completion.TrySetCanceled(token.IsCancellationRequested ? token : shutdownToken);
            PublishChanged();
        }
        catch (Exception error)
        {
            entry.SetFailed(error, IsTransient(error));
            entry.Completion.TrySetException(error);
            PublishChanged();
        }
        finally
        {
            if (acquired) gate.Release();
            if (entry.Snapshot.State is MediaJobState.Completed or MediaJobState.Failed or MediaJobState.Cancelled)
                entry.Cancellation.Dispose();
        }
    }

    private static bool IsTransient(Exception error) => error switch
    {
        MediaTransientException => true,
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } => true,
        HttpRequestException { StatusCode: { } status } when (int)status >= 500 => true,
        HttpIOException => true,
        OperationCanceledException => true,
        TimeoutException => true,
        _ => false
    };

    private static async Task<T> AwaitResult<T>(Task<object?> result) => (T)(await result)!;

    private sealed class InlineProgress(Action<MediaWorkProgress> report) : IProgress<MediaWorkProgress>
    {
        public void Report(MediaWorkProgress value) => report(value);
    }

    private void PublishChanged()
    {
        try { JobsChanged?.Invoke(); }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MediaWorkQueue", "MediaWorkQueue suppressed exception", diagnosticError); }
    }

    private void PruneHistory()
    {
        var overflow = _jobs.Count - MaximumRetainedJobs;
        if (overflow <= 0) return;
        foreach (var entry in _jobs.Values.Where(entry => entry.Snapshot.State is MediaJobState.Completed or MediaJobState.Failed or MediaJobState.Cancelled)
                     .OrderBy(entry => entry.Snapshot.UpdatedAtUtc).Take(overflow))
            if (_jobs.TryRemove(entry.Id, out _)) entry.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Task[] workers;
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            workers = _workers.Values.ToArray();
        }
        _shutdown.Cancel();
        foreach (var entry in _jobs.Values)
        {
            if (entry.Snapshot.CanCancel) entry.RequestCancellation();
        }
        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) { }
        foreach (var entry in _jobs.Values) entry.Dispose();
        _shutdown.Dispose();
        _providerQueries.Dispose(); _imageTransfers.Dispose(); _heavyMedia.Dispose();
        _trailerStreams.Dispose();
    }

    private sealed class JobEntry
    {
        private readonly object _sync = new();
        private readonly MediaWorkClass _workClass;
        private readonly Func<IProgress<MediaWorkProgress>, CancellationToken, Task<object?>> _execute;
        private readonly CancellationToken _externalCancellation;
        private MediaJobSnapshot _snapshot;
        private int _attempt = 1;
        private TimeSpan? _retryAfter;
        private TaskCompletionSource<object?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource _cancellation;
        private bool _pauseRequestedForGame;
        private bool _pausedByGame;
        private bool _userCancellationRequested;

        public string Id { get; }
        public GameMediaKind Kind { get; }
        public MediaNetworkOperation Operation { get; }
        public MediaRequestTrigger Trigger { get; }
        public MediaWorkClass WorkClass => _workClass;
        public TaskCompletionSource<object?> Completion { get { lock (_sync) return _completion; } }
        public CancellationTokenSource Cancellation { get { lock (_sync) return _cancellation; } }
        public MediaJobSnapshot Snapshot { get { lock (_sync) return _snapshot; } }
        public Func<IProgress<MediaWorkProgress>, CancellationToken, Task<object?>> Execute => _execute;

        public JobEntry(string id, string title, GameMediaKind kind, MediaNetworkOperation operation, MediaRequestTrigger trigger,
            MediaWorkClass workClass, Func<IProgress<MediaWorkProgress>, CancellationToken, Task<object?>> execute,
            CancellationTokenSource cancellation, CancellationToken externalCancellation)
        {
            Id = id; Kind = kind; Operation = operation; Trigger = trigger; _workClass = workClass; _execute = execute;
            _cancellation = cancellation; _externalCancellation = externalCancellation;
            _snapshot = new MediaJobSnapshot(id, title, kind, operation, trigger, MediaJobState.Queued, 0, null, null, null, true, false, 1, DateTimeOffset.UtcNow);
        }

        public void RequestCancellation(bool userInitiated = true)
        {
            CancellationTokenSource cancellation;
            var completePausedCancellation = false;
            lock (_sync)
            {
                if (userInitiated) _userCancellationRequested = true;
                _pauseRequestedForGame = false;
                cancellation = _cancellation;
                if (_pausedByGame)
                {
                    _pausedByGame = false;
                    _snapshot = _snapshot with { State = MediaJobState.Cancelled, Stage = null, ErrorMessage = null,
                        CanCancel = false, CanRetry = false, UpdatedAtUtc = DateTimeOffset.UtcNow };
                    _completion.TrySetCanceled(cancellation.Token);
                    completePausedCancellation = true;
                }
            }
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            if (completePausedCancellation) cancellation.Dispose();
        }

        public bool RequestPauseForGame()
        {
            CancellationTokenSource cancellation;
            lock (_sync)
            {
                if (_snapshot.State != MediaJobState.Running || _userCancellationRequested || _pauseRequestedForGame) return false;
                _pauseRequestedForGame = true;
                _snapshot = _snapshot with { State = MediaJobState.Paused, Stage = "MediaJobStagePausedForGame",
                    UpdatedAtUtc = DateTimeOffset.UtcNow, CanCancel = true };
                cancellation = _cancellation;
            }
            try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            return true;
        }

        public bool TryRequeueAfterGamePause(CancellationToken shutdown)
        {
            CancellationTokenSource previous;
            lock (_sync)
            {
                if (!_pauseRequestedForGame || _userCancellationRequested || _externalCancellation.IsCancellationRequested
                    || shutdown.IsCancellationRequested || _snapshot.State is MediaJobState.Completed or MediaJobState.Failed or MediaJobState.Cancelled)
                    return false;
                _pauseRequestedForGame = false;
                _pausedByGame = true;
                previous = _cancellation;
                _cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown, _externalCancellation);
                _snapshot = _snapshot with { State = MediaJobState.Paused, Stage = "MediaJobStagePausedForGame",
                    UpdatedAtUtc = DateTimeOffset.UtcNow, CanCancel = true, CanRetry = false };
            }
            previous.Dispose();
            return true;
        }

        public bool TryResumeAfterGame()
        {
            lock (_sync)
            {
                if (!_pausedByGame || _userCancellationRequested || _externalCancellation.IsCancellationRequested) return false;
                _pausedByGame = false;
                _snapshot = _snapshot with { State = MediaJobState.Queued, Stage = null, UpdatedAtUtc = DateTimeOffset.UtcNow,
                    CanCancel = true, CanRetry = false };
                return true;
            }
        }

        public void SetState(MediaJobState state, string? stage)
        {
            lock (_sync) _snapshot = _snapshot with { State = state, Stage = stage, UpdatedAtUtc = DateTimeOffset.UtcNow, CanCancel = state is MediaJobState.Queued or MediaJobState.Running or MediaJobState.Paused };
        }

        public void SetProgress(MediaWorkProgress progress)
        {
            lock (_sync)
                _snapshot = _snapshot with
                {
                    BytesCompleted = Math.Max(0, progress.BytesCompleted), TotalBytes = progress.TotalBytes is > 0 ? progress.TotalBytes : null,
                    Stage = progress.Stage, UpdatedAtUtc = DateTimeOffset.UtcNow
                };
        }

        public void SetCompleted(object? result)
        {
            lock (_sync)
            {
                _snapshot = _snapshot with { State = MediaJobState.Completed, Stage = null, ErrorMessage = null, CanCancel = false, CanRetry = false, UpdatedAtUtc = DateTimeOffset.UtcNow };
                _completion.TrySetResult(result);
            }
        }

        public void SetCancelled()
        {
            lock (_sync) _snapshot = _snapshot with { State = MediaJobState.Cancelled, Stage = null, ErrorMessage = null, CanCancel = false, CanRetry = false, UpdatedAtUtc = DateTimeOffset.UtcNow };
        }

        public void SetFailed(Exception error, bool canRetry)
        {
            lock (_sync)
            {
                _retryAfter = error is MediaTransientException transient ? transient.RetryAfter : null;
                _snapshot = _snapshot with { State = MediaJobState.Failed, Stage = null,
                    ErrorMessage = error is MediaPolicyDeniedException ? "MediaJobPolicyDenied" : "MediaJobGenericError",
                    CanCancel = false, CanRetry = canRetry && _attempt < 3, UpdatedAtUtc = DateTimeOffset.UtcNow };
            }
        }

        public bool TryPrepareRetry(CancellationToken shutdown, out TimeSpan? delay)
        {
            lock (_sync)
            {
                delay = null;
                if (!_snapshot.CanRetry || _snapshot.State != MediaJobState.Failed || _attempt >= 3) return false;
                delay = _retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, _attempt - 1));
                delay = TimeSpan.FromMilliseconds(Math.Clamp(delay.Value.TotalMilliseconds, 0, TimeSpan.FromMinutes(1).TotalMilliseconds));
                _attempt++;
                _retryAfter = null;
                _cancellation.Dispose();
                _cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown, _externalCancellation);
                _userCancellationRequested = false;
                _pauseRequestedForGame = false;
                _pausedByGame = false;
                _completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _snapshot = _snapshot with { State = MediaJobState.Queued, BytesCompleted = 0, TotalBytes = null, Stage = "MediaJobStageRetrying", ErrorMessage = null,
                    CanCancel = true, CanRetry = false, Attempt = _attempt, UpdatedAtUtc = DateTimeOffset.UtcNow };
                return true;
            }
        }

        public void Dispose()
        {
            lock (_sync) _cancellation.Dispose();
        }
    }
}
