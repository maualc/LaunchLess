using System.Collections.Concurrent;

namespace LauncherLess.Desktop.Services.Authentication;

public sealed class StoreAuthenticationCoordinator
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _providerLocks = new(StringComparer.OrdinalIgnoreCase);

    public StoreAuthenticationAttempt? TryBegin(string provider, CancellationToken parentToken = default)
    {
        var gate = _providerLocks.GetOrAdd(provider, static _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0)) return null;
        try
        {
            return new StoreAuthenticationAttempt(Guid.NewGuid(), CancellationTokenSource.CreateLinkedTokenSource(parentToken), gate);
        }
        catch
        {
            gate.Release();
            throw;
        }
    }
}

public sealed class StoreAuthenticationAttempt : IAsyncDisposable
{
    private SemaphoreSlim? _gate;

    internal StoreAuthenticationAttempt(Guid id, CancellationTokenSource cancellation, SemaphoreSlim gate)
    {
        Id = id;
        Cancellation = cancellation;
        _gate = gate;
    }

    public Guid Id { get; }
    public CancellationTokenSource Cancellation { get; }
    public CancellationToken Token => Cancellation.Token;
    public bool IsCurrent => _gate is not null && !Token.IsCancellationRequested;

    public async ValueTask DisposeAsync()
    {
        var gate = Interlocked.Exchange(ref _gate, null);
        if (gate is null) return;
        try { await Cancellation.CancelAsync(); } catch (ObjectDisposedException) { }
        Cancellation.Dispose();
        gate.Release();
    }
}
