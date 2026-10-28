using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;

internal static partial class Program
{
    private static async Task RunSyncChecksAsync()
    {
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "true");
        await library.Store.SetPreferenceAsync("sync.intervalHours", "1");
        var libraryRuns = 0; var achievementRuns = new List<bool>();
        var coordinator = new SyncCoordinator(library.Store, provider => provider == "Steam",
            (_, _) => Task.FromResult(++libraryRuns), (_, full, _) => { achievementRuns.Add(full); return Task.FromResult(1); });
        await coordinator.TickAsync();
        Check(libraryRuns == 1 && achievementRuns.SequenceEqual([false, true]), "La cola programa biblioteca, logros recientes diarios y barrido semanal");
        var libraryJob = await library.Store.GetSyncJobAsync("library", "Steam");
        Check(libraryJob is { State: "Succeeded", Attempts: 1, DueAtUtc: not null } && libraryJob.DueAtUtc > DateTimeOffset.UtcNow, "La cola persiste estado, intentos y próxima ejecución");
        await coordinator.TickAsync();
        Check(libraryRuns == 1 && achievementRuns.Count == 2, "Las tareas completadas respetan su próxima ejecución");
        coordinator.IsPaused = true;
        await coordinator.TickAsync();
        Check(libraryRuns == 1, "La pausa detiene la sincronización automática");
        await coordinator.SyncNowAsync();
        Check(libraryRuns == 2 && achievementRuns.Count == 3 && achievementRuns[^1], "Sincronizar ahora omite la pausa y fuerza biblioteca y logros completos");
        Check(await library.ScalarAsync("SELECT COUNT(*) FROM SyncRunHistory WHERE State='Succeeded';") == 5, "Cada trabajo deja un registro recuperable de ejecución");

        using var retryLibrary = new TemporaryLibrary(); await retryLibrary.Store.InitializeAsync();
        var failures = 0;
        var retryCoordinator = new SyncCoordinator(retryLibrary.Store, provider => provider == "Steam",
            (_, _) => { failures++; throw new InvalidOperationException("network unavailable"); }, (_, _, _) => Task.FromResult(0));
        await retryCoordinator.TickAsync();
        await retryCoordinator.TickAsync();
        var failedJob = await retryLibrary.Store.GetSyncJobAsync("library", "Steam");
        Check(failures == 1 && failedJob is { State: "Failed", Attempts: 1, LastErrorCategory: "InvalidOperationException" }, "Los fallos quedan en cola con categoría y se reintentan según el intervalo configurado");
    }
}
