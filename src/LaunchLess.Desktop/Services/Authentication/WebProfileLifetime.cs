using LaunchLess.Desktop.Services.Storefronts;
using System.Collections.Concurrent;

namespace LaunchLess.Desktop.Services.Authentication;

/// <summary>Never remove a Chromium profile while a view still owns it, and prevent concurrent background/interactive collisions.</summary>
public static class WebProfileLifetime
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, int> Leases = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, int> InteractiveLeases = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> BackgroundGates = new(StringComparer.OrdinalIgnoreCase);

    public static IDisposable Acquire(string provider, string profile)
    {
        return AcquirePath(StorefrontSessionManager.ProfilePath(provider, profile));
    }

    internal static IDisposable AcquirePath(string path, bool interactive = false)
    {
        path = Path.GetFullPath(path);
        lock (Gate)
        {
            Pending.Remove(path);
            Pending.Remove(Path.Combine(path, "Default"));
            Leases[path] = Leases.GetValueOrDefault(path) + 1;
            if (interactive) InteractiveLeases[path] = InteractiveLeases.GetValueOrDefault(path) + 1;
        }
        return new Lease(path, interactive);
    }

    internal static bool IsInteractiveLeased(string path)
    {
        path = Path.GetFullPath(path);
        lock (Gate)
        {
            return InteractiveLeases.Any(item => item.Value > 0 && (item.Key.Equals(path, StringComparison.OrdinalIgnoreCase)
                || item.Key.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(item.Key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        }
    }

    internal static async Task<IDisposable?> TryEnterBackgroundGateAsync(string path, TimeSpan timeout, CancellationToken ct)
    {
        var normalized = Path.GetFullPath(path);
        var gate = BackgroundGates.GetOrAdd(normalized, static _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(timeout, ct).ConfigureAwait(false)) return null;
        return new GateRelease(gate);
    }

    public static void Retire(string provider, string profile) => _ = RetireAsync(provider, profile);

    public static Task RetireAsync(string provider, string profile, string? profileRoot = null)
    {
        // The legacy UDF contains newer account UDFs: only retire its Chromium Default
        // subdirectory, never the provider root or any sibling account profile.
        var path = StorefrontSessionManager.ProfilePath(provider, profile, profileRoot);
        if (profile == "default") path = Path.Combine(path, "Default");
        return RetirePathAsync(path);
    }

    // Use the validated path already owned by the browser for standalone sign-in profiles.
    internal static Task RetirePathAsync(string path)
    {
        lock (Gate) Pending.Add(path);
        return CleanupAsync(path);
    }

    private static async Task CleanupAsync(string path)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(500 * (attempt + 1));
            lock (Gate)
            {
                if (Leases.Any(item => item.Value > 0 && (item.Key.Equals(path, StringComparison.OrdinalIgnoreCase)
                    || item.Key.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(item.Key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) || !Pending.Contains(path)) return;
                // Callers supply a validated provider/profile path.
                try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); Pending.Remove(path); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private sealed class Lease(string path, bool interactive) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            string[] pending;
            lock (Gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (Leases.GetValueOrDefault(path) <= 1) Leases.Remove(path);
                else Leases[path]--;
                if (interactive)
                {
                    if (InteractiveLeases.GetValueOrDefault(path) <= 1) InteractiveLeases.Remove(path);
                    else InteractiveLeases[path]--;
                }
                pending = Pending.Where(target => target.Equals(path, StringComparison.OrdinalIgnoreCase)
                    || target.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            foreach (var target in pending) _ = CleanupAsync(target);
        }
    }

    private sealed class GateRelease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
