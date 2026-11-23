using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Connectivity;
using System.Net.Http;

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

        using var libraryOnly = new TemporaryLibrary(); await libraryOnly.Store.InitializeAsync();
        var libraryOnlyRuns = 0; var unsupportedAchievementRuns = 0;
        await using (var libraryOnlyCoordinator = new SyncCoordinator(libraryOnly.Store, provider => provider == "Steam",
            (_, _) => Task.FromResult(++libraryOnlyRuns), (_, _, _) => { unsupportedAchievementRuns++; return Task.FromResult(0); },
            canSyncAchievements: _ => false))
        {
            await libraryOnlyCoordinator.SyncNowAsync();
            Check(libraryOnlyRuns == 1 && unsupportedAchievementRuns == 0,
                "La biblioteca Steam puede sincronizarse aunque la sesión web no habilite logros");
        }

        using var retryLibrary = new TemporaryLibrary(); await retryLibrary.Store.InitializeAsync();
        var failures = 0;
        var retryCoordinator = new SyncCoordinator(retryLibrary.Store, provider => provider == "Steam",
            (_, _) => { failures++; throw new InvalidOperationException("network unavailable"); }, (_, _, _) => Task.FromResult(0));
        await retryCoordinator.TickAsync();
        await retryCoordinator.TickAsync();
        var failedJob = await retryLibrary.Store.GetSyncJobAsync("library", "Steam");
        Check(failures == 1 && failedJob is { State: "Failed", Attempts: 1, LastErrorCategory: "Protocol", DueAtUtc: not null }
            && failedJob.DueAtUtc > DateTimeOffset.UtcNow, "Los fallos quedan en cola con categoría y se reintentan según el intervalo configurado");

        using var offersLibrary = new TemporaryLibrary(); await offersLibrary.Store.InitializeAsync();
        await offersLibrary.Store.SetPreferenceAsync("sync.enabled", "false");
        var offerRefreshes = 0;
        await using (var offersCoordinator = new SyncCoordinator(offersLibrary.Store, _ => false,
            (_, _) => Task.FromResult(0), (_, _, _) => Task.FromResult(0),
            syncOffers: _ => Task.FromResult(++offerRefreshes)))
        {
            await offersCoordinator.TickAsync();
            Check(offerRefreshes == 1 && await offersLibrary.Store.GetSyncJobAsync("offers-refresh", "Offers") is { State: "Succeeded" },
                "Las ofertas se actualizan automáticamente aunque la sincronización de bibliotecas esté desactivada");
            await offersLibrary.Store.SetPreferenceAsync("offers.autoRefresh", "false");
            await offersCoordinator.TickAsync();
            Check(offerRefreshes == 1, "La preferencia de actualización automática de ofertas detiene su programación");
        }

        using var continuationLibrary = new TemporaryLibrary(); await continuationLibrary.Store.InitializeAsync();
        var priorOfferRun = DateTimeOffset.UtcNow.AddMinutes(-5);
        await continuationLibrary.Store.SaveSyncJobAsync("offers-refresh", "Offers", "", priorOfferRun, "Succeeded", 1, cadence: TimeSpan.FromHours(4));
        var continuationRuns = 0;
        await using (var continuationCoordinator = new SyncCoordinator(continuationLibrary.Store, _ => false,
            (_, _) => Task.FromResult(0), (_, _, _) => Task.FromResult(0),
            syncOffers: _ => Task.FromResult(++continuationRuns),
            offersNeedContinuation: _ => Task.FromResult(true)))
        {
            await continuationCoordinator.TickAsync();
            Check(continuationRuns == 1, "Los catálogos parciales continúan a los pocos minutos sin esperar al ciclo de cuatro horas");
        }

        var operationGate = new LibraryOperationGate();
        var firstLibraryLease = await operationGate.EnterAsync();
        var waitingLibraryLease = operationGate.EnterAsync();
        Check(!waitingLibraryLease.IsCompleted, "El gate de biblioteca serializa las operaciones exclusivas");
        await firstLibraryLease.DisposeAsync();
        await firstLibraryLease.DisposeAsync();
        var secondLibraryLease = await waitingLibraryLease.WaitAsync(TimeSpan.FromSeconds(5));
        await secondLibraryLease.DisposeAsync();

        using var offlineLibrary = new TemporaryLibrary(); await offlineLibrary.Store.InitializeAsync();
        await offlineLibrary.Store.SetPreferenceAsync("sync.enabled", "false");
        var offlineMonitor = new FakeConnectivityMonitor(ConnectivityState.Unavailable);
        var offlineRuns = 0;
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var offlineCoordinator = new SyncCoordinator(offlineLibrary.Store, provider => provider == "Steam",
            (_, _) => { Interlocked.Increment(ref offlineRuns); resumed.TrySetResult(); return Task.FromResult(1); },
            (_, _, _) => Task.FromResult(0), offlineMonitor, reconnectDebounce: TimeSpan.Zero);
        await offlineCoordinator.TickAsync();
        var missingOfflineJob = await offlineLibrary.Store.GetSyncJobAsync("library", "Steam");
        Check(offlineRuns == 0 && missingOfflineJob is null,
            "El arranque sin red no llama al proveedor ni crea intentos falsos");
        offlineCoordinator.IsPaused = true;
        await offlineCoordinator.SyncNowAsync();
        Check(offlineCoordinator.Status.HasPendingManualRequest, "Sincronizar ahora conserva una petición única mientras no hay red");
        Check(offlineCoordinator.CancelPendingManualSync() && !offlineCoordinator.Status.HasPendingManualRequest,
            "La petición manual pendiente se puede cancelar");
        await offlineCoordinator.SyncNowAsync();
        offlineMonitor.Set(ConnectivityState.Available);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => !offlineCoordinator.Status.IsRunning, TimeSpan.FromSeconds(5));
        Check(offlineRuns == 1 && offlineCoordinator.IsPaused && !offlineCoordinator.Status.HasPendingManualRequest,
            "La petición forzada se reanuda una vez aunque la automatización esté desactivada y pausada");

        using var interruptedLibrary = new TemporaryLibrary(); await interruptedLibrary.Store.InitializeAsync();
        var interruptedMonitor = new FakeConnectivityMonitor(ConnectivityState.Available);
        var interruptedCalls = 0;
        var firstCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveryCallStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var interruptedCoordinator = new SyncCoordinator(interruptedLibrary.Store, provider => provider == "Steam",
            async (_, ct) =>
            {
                var call = Interlocked.Increment(ref interruptedCalls);
                if (call == 1)
                {
                    firstCallStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                else recoveryCallStarted.TrySetResult();
                return 1;
            }, (_, _, _) => Task.FromResult(0), interruptedMonitor, reconnectDebounce: TimeSpan.Zero);
        var interruptedTick = interruptedCoordinator.TickAsync();
        await firstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        interruptedMonitor.Set(ConnectivityState.Unavailable);
        await interruptedTick.WaitAsync(TimeSpan.FromSeconds(5));
        var pendingJob = await interruptedLibrary.Store.GetSyncJobAsync("library", "Steam");
        Check(pendingJob is { State: "Pending", Attempts: 1, LastRunAtUtc: null, LastErrorCategory: "offline" }
            && await interruptedLibrary.ScalarAsync("SELECT COUNT(*) FROM SyncRunHistory WHERE State='Interrupted' AND ErrorCategory='offline';") == 1,
            "El corte durante una llamada conserva la fecha del último éxito y registra el trabajo como pendiente");
        interruptedMonitor.Set(ConnectivityState.Available);
        await recoveryCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(async () => (await interruptedLibrary.Store.GetSyncJobAsync("library", "Steam"))?.State == "Succeeded", TimeSpan.FromSeconds(5));
        Check(interruptedCalls == 2, "La recuperación vuelve a ejecutar una sola vez el trabajo pendiente");

        using var ignoredCancellationLibrary = new TemporaryLibrary(); await ignoredCancellationLibrary.Store.InitializeAsync();
        var ignoredCancellationMonitor = new FakeConnectivityMonitor(ConnectivityState.Available);
        var ignoredCancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseIgnoredCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ignoredCancellationCoordinator = new SyncCoordinator(ignoredCancellationLibrary.Store, provider => provider == "Steam",
            async (_, _) => { ignoredCancellationStarted.TrySetResult(); await releaseIgnoredCancellation.Task; return 1; },
            (_, _, _) => Task.FromResult(0), ignoredCancellationMonitor, reconnectDebounce: TimeSpan.Zero);
        var ignoredCancellationTick = ignoredCancellationCoordinator.TickAsync();
        await ignoredCancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ignoredCancellationMonitor.Set(ConnectivityState.Unavailable);
        await Task.Delay(20);
        releaseIgnoredCancellation.TrySetResult();
        await ignoredCancellationTick.WaitAsync(TimeSpan.FromSeconds(5));
        var ignoredCancellationJob = await ignoredCancellationLibrary.Store.GetSyncJobAsync("library", "Steam");
        Check(ignoredCancellationJob is { State: "Pending", LastErrorCategory: "offline" }
              && await ignoredCancellationLibrary.ScalarAsync("SELECT COUNT(*) FROM SyncRunHistory WHERE State='Interrupted' AND ErrorCategory='offline';") == 1,
            "Un proveedor que ignora la cancelación no publica un éxito después del corte de red");

        using var maintenanceLibrary = new TemporaryLibrary(); await maintenanceLibrary.Store.InitializeAsync();
        var maintenanceRuns = 0;
        var maintenanceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var maintenanceCoordinator = new SyncCoordinator(maintenanceLibrary.Store, provider => provider == "Steam",
            (_, _) => { Interlocked.Increment(ref maintenanceRuns); maintenanceStarted.TrySetResult(); return Task.FromResult(1); },
            (_, _, _) => Task.FromResult(0), new FakeConnectivityMonitor(ConnectivityState.Available), reconnectDebounce: TimeSpan.Zero);
        var maintenanceLease = await maintenanceCoordinator.EnterMaintenanceAsync();
        await maintenanceCoordinator.SyncNowAsync();
        Check(maintenanceRuns == 0 && maintenanceCoordinator.Status.HasPendingManualRequest,
            "El mantenimiento retiene también las peticiones forzadas");
        await maintenanceLease.DisposeAsync();
        await maintenanceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => !maintenanceCoordinator.Status.IsRunning, TimeSpan.FromSeconds(5));
        Check(maintenanceRuns == 1 && !maintenanceCoordinator.Status.IsInMaintenance,
            "Al finalizar el mantenimiento se ejecuta una vez la petición pendiente");

        using var coalescedLibrary = new TemporaryLibrary(); await coalescedLibrary.Store.InitializeAsync();
        var coalescedCalls = 0;
        var coalescedFirstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var coalescedCoordinator = new SyncCoordinator(coalescedLibrary.Store, provider => provider == "Steam",
            async (_, _) =>
            {
                if (Interlocked.Increment(ref coalescedCalls) == 1)
                {
                    coalescedFirstStarted.TrySetResult();
                    await releaseFirstCall.Task;
                }
                return 1;
            }, (_, _, _) => Task.FromResult(0));
        var initialTick = coalescedCoordinator.TickAsync();
        await coalescedFirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coalescedCoordinator.SyncNowAsync();
        await coalescedCoordinator.SyncNowAsync();
        releaseFirstCall.TrySetResult();
        await initialTick.WaitAsync(TimeSpan.FromSeconds(5));
        Check(coalescedCalls == 2, "Varias peticiones forzadas durante un tick se agrupan en una sola pasada posterior");

        using var allLibrary = new TemporaryLibrary(); await allLibrary.Store.InitializeAsync();
        var libraries = new List<string>(); var achievements = new List<string>(); var failuresReported = 0;
        await using var allCoordinator = new SyncCoordinator(allLibrary.Store,
            provider => provider is "Steam" or "Epic" or "GOG" or "Amazon",
            (provider, _) => { libraries.Add(provider); if (provider == "Epic") throw new HttpRequestException("synthetic", null, System.Net.HttpStatusCode.TooManyRequests); return Task.FromResult(1); },
            (provider, _, _) => { achievements.Add(provider); return Task.FromResult(1); },
            canSyncAchievements: provider => provider is "Steam" or "Epic" or "RetroAchievements" or "GuildWars2");
        allCoordinator.SyncFailed += (provider, category) =>
        {
            Check(provider == "Epic" && category == SyncFailureCategory.RateLimited, "El fallo identifica proveedor y límite temporal de peticiones");
            failuresReported++;
        };
        await allCoordinator.SyncNowAsync();
        Check(libraries.SequenceEqual(["Steam", "Epic", "GOG", "Amazon"])
            && achievements.SequenceEqual(["Steam", "Epic", "RetroAchievements", "GuildWars2"]),
            "Sync now incluye cuatro bibliotecas y las fuentes exclusivas de logros sin inventar bibliotecas");
        Check(failuresReported == 1 && allCoordinator.Status.FailedJobs == 1
            && await allLibrary.Store.GetSyncJobAsync("library", "Epic") is { State: "Failed", LastErrorCategory: "RateLimited" },
            "Un proveedor fallido no bloquea los siguientes ni se presenta como éxito global");
        var throttled = await allLibrary.Store.GetSyncJobAsync("library", "Epic");
        Check(throttled?.DueAtUtc == throttled?.LastRunAtUtc?.AddMinutes(5),
            "Un límite de peticiones programa un reintento corto persistente");
        await allLibrary.Store.SaveSyncJobAsync("library", "Epic", "", DateTimeOffset.UtcNow.AddMinutes(-6), "Failed", 1,
            "RateLimited", TimeSpan.FromMinutes(5));
        await allCoordinator.TickAsync();
        Check(libraries.Count == 5 && libraries[^1] == "Epic",
            "El coordinador respeta el reintento persistido en vez de esperar cuatro horas");
        Check(SyncFailureClassifier.Classify(new ProviderConnectionRequiredException("synthetic")) == SyncFailureCategory.Authentication
            && SyncFailureClassifier.Classify(new LauncherLess.Desktop.Services.AccountLibraries.AccountLibraryException("synthetic", "Http403")) == SyncFailureCategory.Authentication,
            "Steam y GOG distinguen una sesión rechazada de un fallo de protocolo");

        using var metadataLibrary = new TemporaryLibrary(); await metadataLibrary.Store.InitializeAsync();
        var metadataRuns = 0; var metadataLibraries = 0;
        await using var metadataCoordinator = new SyncCoordinator(metadataLibrary.Store, provider => provider == "Steam",
            (_, _) => Task.FromResult(++metadataLibraries), (_, _, _) => Task.FromResult(0), canSyncAchievements: _ => false,
            syncSteamMetadata: _ => Task.FromResult(++metadataRuns));
        await metadataCoordinator.TickAsync();
        await metadataLibrary.Store.SaveSyncJobAsync("metadata", "Steam", "", DateTimeOffset.UtcNow.AddMinutes(-2), "Succeeded", 1, cadence: TimeSpan.FromMinutes(1));
        await metadataCoordinator.TickAsync();
        Check(metadataRuns == 2 && metadataLibraries == 1,
            "Los metadatos continúan sin repetir la biblioteca ni esperar al intervalo de cuatro horas");

        using var epicOnlyLibrary = new TemporaryLibrary(); await epicOnlyLibrary.Store.InitializeAsync();
        var epicOnlyMetadataRuns = 0; var epicOnlyLibraries = 0;
        await using var epicOnlyCoordinator = new SyncCoordinator(epicOnlyLibrary.Store, provider => provider == "Epic",
            (_, _) => Task.FromResult(++epicOnlyLibraries), (_, _, _) => Task.FromResult(0), canSyncAchievements: _ => false,
            syncSteamMetadata: _ => Task.FromResult(++epicOnlyMetadataRuns));
        await epicOnlyCoordinator.TickAsync();
        Check(epicOnlyMetadataRuns == 1 && epicOnlyLibraries == 1,
            "Los metadatos de Steam también se importan en segundo plano cuando solo hay otras tiendas conectadas");
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("La sincronización no alcanzó el estado esperado.");
            await Task.Delay(10);
        }
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("La sincronización no alcanzó el estado esperado.");
            await Task.Delay(10);
        }
    }

    private sealed class FakeConnectivityMonitor(ConnectivityState initial) : IConnectivityMonitor
    {
        public ConnectivityState Current { get; private set; } = initial;
        public event Action<ConnectivityState>? Changed;
        public void Set(ConnectivityState state)
        {
            if (Current == state) return;
            Current = state;
            Changed?.Invoke(state);
        }
        public void Refresh() { }
        public void Dispose() => Changed = null;
    }
}
