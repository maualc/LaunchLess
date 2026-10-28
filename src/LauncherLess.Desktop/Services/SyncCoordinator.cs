using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using System.Collections.Concurrent;
using System.Globalization;

namespace LauncherLess.Desktop.Services;

public sealed class SyncCoordinator(LibraryStore store, Func<string, bool> canSync,
    Func<string, CancellationToken, Task<int>> syncLibrary,
    Func<string, bool, CancellationToken, Task<int>> syncAchievements)
{
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly SemaphoreSlim _providerSlots = new(2, 2);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _providerGates = new(StringComparer.OrdinalIgnoreCase);
    public event Action<string>? ReconnectRequired;
    public event Action<string>? SyncCompleted;
    public bool IsPaused { get; set; }

    public async Task PauseAndWaitAsync(CancellationToken ct = default)
    {
        IsPaused = true;
        await _tickGate.WaitAsync(ct);
        _tickGate.Release();
    }

    public void Resume() => IsPaused = false;

    public async Task RecordManualLibrarySuccessAsync(string provider, int items, CancellationToken ct = default)
    {
        var intervalText = await store.GetPreferenceAsync("sync.intervalHours", ct) ?? "4";
        var interval = int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) && hours is 1 or 4 or 12 or 24 ? hours : 4;
        var job = await store.GetSyncJobAsync("library", provider, ct: ct);
        var now = DateTimeOffset.UtcNow; var runId = Guid.NewGuid().ToString("N");
        await store.StartSyncRunAsync(runId, "library", provider, now, ct);
        await store.FinishSyncRunAsync(runId, "Succeeded", items, null, ct);
        await store.SaveSyncJobAsync("library", provider, "", now, "Succeeded", (job?.Attempts ?? 0) + 1, cadence: TimeSpan.FromHours(interval), ct: ct);
    }

    public async Task TickAsync(bool force = false, CancellationToken ct = default)
    {
        if (IsPaused && !force) return;
        if (!force && (!bool.TryParse(await store.GetPreferenceAsync("sync.enabled", ct) ?? "true", out var enabled) || !enabled)) return;
        if (!await _tickGate.WaitAsync(0, ct)) return;
        try
        {
            var providers = new[] { "Steam", "Epic" }.Where(canSync).ToArray();
            await Task.WhenAll(providers.Select(provider => RunProviderAsync(provider, force, ct)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { }
        finally { _tickGate.Release(); }
    }

    private async Task RunProviderAsync(string provider, bool force, CancellationToken ct)
    {
        await _providerSlots.WaitAsync(ct);
        var gate = _providerGates.GetOrAdd(provider, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var intervalText = await store.GetPreferenceAsync("sync.intervalHours", ct) ?? "4";
            var interval = int.TryParse(intervalText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) && hours is 1 or 4 or 12 or 24 ? hours : 4;
            await RunJobIfDueAsync("library", provider, TimeSpan.FromHours(interval), force, token => syncLibrary(provider, token), ct);
            if (force)
                await RunJobIfDueAsync("achievements-weekly", provider, TimeSpan.FromDays(7), true,
                    token => syncAchievements(provider, true, token), ct);
            else
            {
                await RunJobIfDueAsync("achievements-daily", provider, TimeSpan.FromDays(1), false,
                    token => syncAchievements(provider, false, token), ct);
                await RunJobIfDueAsync("achievements-weekly", provider, TimeSpan.FromDays(7), false,
                    token => syncAchievements(provider, true, token), ct);
            }
        }
        finally { gate.Release(); _providerSlots.Release(); }
    }

    private async Task RunJobIfDueAsync(string kind, string provider, TimeSpan cadence, bool force,
        Func<CancellationToken, Task<int>> action, CancellationToken ct)
    {
        var job = await store.GetSyncJobAsync(kind, provider, ct: ct);
        var now = DateTimeOffset.UtcNow;
        var dueAt = job?.LastRunAtUtc?.Add(cadence) ?? job?.DueAtUtc;
        if (!force && job?.State != "Pending" && dueAt is { } due && due > now) return;
        var startedAt = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid().ToString("N");
        await store.StartSyncRunAsync(runId, kind, provider, startedAt, ct);
        await store.SaveSyncJobAsync(kind, provider, "", job?.LastRunAtUtc, "Running", (job?.Attempts ?? 0) + 1, cadence: cadence, ct: ct);
        try
        {
            var processed = await action(ct);
            await store.SaveSyncJobAsync(kind, provider, "", DateTimeOffset.UtcNow, "Succeeded", (job?.Attempts ?? 0) + 1, cadence: cadence, ct: ct);
            await store.FinishSyncRunAsync(runId, "Succeeded", processed, null, ct);
            SyncCompleted?.Invoke($"{provider} · {kind} · {processed}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await store.SaveSyncJobAsync(kind, provider, "", startedAt, "Deferred", (job?.Attempts ?? 0) + 1, "cancelled", cadence, CancellationToken.None);
            await store.FinishSyncRunAsync(runId, "Interrupted", 0, "cancelled", CancellationToken.None);
            throw;
        }
        catch (Exception error)
        {
            var needsReconnect = error is EpicApiException { Failure: EpicFailure.Authentication }
                || error.Message.Contains("Conecta", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("vuelve a conectar", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("clave Web API", StringComparison.OrdinalIgnoreCase)
                || error.Message.Contains("Steam rechazó el acceso", StringComparison.OrdinalIgnoreCase);
            var category = error is EpicApiException epic ? epic.Failure.ToString() : error.GetType().Name;
            await store.SaveSyncJobAsync(kind, provider, "", DateTimeOffset.UtcNow, needsReconnect ? "NeedsReconnect" : "Failed", (job?.Attempts ?? 0) + 1, category, cadence, CancellationToken.None);
            await store.FinishSyncRunAsync(runId, needsReconnect ? "NeedsReconnect" : "Failed", 0, category, CancellationToken.None);
            if (needsReconnect && job?.State != "NeedsReconnect") ReconnectRequired?.Invoke(provider);
        }
    }

    public async Task SyncNowAsync(CancellationToken ct = default) => await TickAsync(true, ct);
}
