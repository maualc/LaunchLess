using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Connectivity;
using LaunchLess.Desktop.Services.Authentication;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private string? _lastSyncPresentationKey;
    private SyncCoordinatorStatus? _lastSyncCoordinatorStatus;

    private bool CanSyncAchievementProvider(string provider) => provider switch
    {
        "Steam" => _viewModel.IsSteamConnected && !_viewModel.SteamNeedsReconnect,
        "Epic" => _viewModel.IsEpicConnected && !_viewModel.EpicNeedsReconnect,
        "GOG" => _viewModel.IsGogConnected,
        "EA" => _viewModel.IsEaConnected,
        "Ubisoft" => _viewModel.IsUbisoftConnected,
        "Xbox" => _viewModel.IsXboxConnected,
        "RetroAchievements" => _viewModel.IsRetroAchievementsConnected,
        _ => false
    };

    private Task<T> OnSyncDispatcherAsync<T>(Func<Task<T>> action) => Dispatcher.CheckAccess()
        ? action() : Dispatcher.InvokeAsync(action).Task.Unwrap();

    private async Task<int> SyncProviderLibraryAsync(string provider, CancellationToken ct, bool restoreRemoved = false)
    {
        if (Models.Game.IsPluginStore(provider) && _plugins is not null)
        {
            var report = await _plugins.SyncLibraryProviderAsync(provider["plugin:".Length..], ct);
            await _viewModel.RefreshAsync(ct, preserveGallery: true);
            return report.Total;
        }
        var webProfilesRoot = Infrastructure.AppDataPaths.WebProfilesFor(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_store.DatabasePath))!);
        var reader = new SavedStoreSessionReader(() => new System.Windows.Interop.WindowInteropHelper(this).Handle, webProfilesRoot);
        try
        {
            int count;
            switch (provider)
            {
                case "Steam":
                    count = await _viewModel.SyncSteamInBackgroundAsync(ct);
                    break;
                case "Epic": count = await _viewModel.SyncEpicInBackgroundAsync(ct); break;
                case "Amazon": count = await _viewModel.SyncAmazonLibraryAsync(ct, restoreRemoved: false); break;
                case "GOG":
                    var account = await _store.GetStorefrontAccountAsync("GOG", ct)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar GOG para actualizar la biblioteca.");
                    var gogProfile = (await _storefrontSessions.GetAsync("GOG", ct)).ProfileId;
                    var snapshot = await reader.ReadGogAsync(account.AccountId, ct, gogProfile);
                    await _viewModel.ImportAccountLibraryAsync(snapshot, ct, throwOnFailure: true, restoreRemoved: false);
                    count = snapshot.Games.Count;
                    break;
                case "Ubisoft":
                {
                    var libraryAccount = await _store.GetStorefrontAccountAsync("Ubisoft", ct)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar Ubisoft para actualizar la biblioteca.");
                    var library = await ReadUbisoftLibraryAsync(reader, libraryAccount.AccountId, ct);
                    await _viewModel.ImportAccountLibraryAsync(library, ct, throwOnFailure: true, restoreRemoved: false);
                    count = library.Games.Count;
                    break;
                }
                case "BattleNet":
                {
                    var libraryAccount = await _store.GetStorefrontAccountAsync("BattleNet", ct)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar BattleNet para actualizar la biblioteca.");
                    var library = await ReadBattleNetLibraryAsync(reader, libraryAccount.AccountId, ct);
                    await _viewModel.ImportAccountLibraryAsync(library, ct, throwOnFailure: true, restoreRemoved: restoreRemoved);
                    count = library.Games.Count;
                    break;
                }
                case "EA" or "Rockstar":
                    var otherAccount = await _store.GetStorefrontAccountAsync(provider, ct)
                        ?? throw new ProviderConnectionRequiredException($"Vuelve a conectar {provider} para actualizar la biblioteca.");
                    var otherLibrary = await reader.ReadAccountLibraryAsync(provider, otherAccount.AccountId, ct);
                    await _viewModel.ImportAccountLibraryAsync(otherLibrary, ct, throwOnFailure: true, restoreRemoved: false);
                    count = otherLibrary.Games.Count;
                    break;
                case "Xbox":
                {
                    var xboxAccount = await _store.GetStorefrontAccountAsync("Xbox", ct)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar Xbox para actualizar la biblioteca.");
                    var xboxLibrary = await ReadXboxLibraryAsync(xboxAccount.AccountId, ct);
                    await _viewModel.ImportAccountLibraryAsync(xboxLibrary, ct, throwOnFailure: true, restoreRemoved: false,
                        mediaTrigger: Services.Media.MediaRequestTrigger.Selection);
                    count = xboxLibrary.Games.Count;
                    break;
                }
                case "Itch":
                {
                    var itchAccount = await _store.GetStorefrontAccountAsync("Itch", ct)
                        ?? throw new ProviderConnectionRequiredException("Vuelve a conectar itch.io para actualizar la biblioteca.");
                    var itchLibrary = await ReadItchLibraryAsync(itchAccount.AccountId, ct);
                    await _viewModel.ImportAccountLibraryAsync(itchLibrary, ct, throwOnFailure: true, restoreRemoved: false);
                    count = itchLibrary.Games.Count;
                    break;
                }
                default: throw new InvalidOperationException("La tienda no tiene un conector de biblioteca.");
            }
            await _viewModel.RefreshConnectionCardsAsync(ct);
            var card = _viewModel.ConnectionCards.First(item => item.Provider == provider);
            card.HasOperationError = false;
            card.OperationStatus = LocalizationService.Format("Library synchronized: {0} games.", count);
            return count;
        }
        catch (Exception error) when (provider is "GOG" or "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch" && SyncFailureClassifier.Classify(error) == SyncFailureCategory.Authentication)
        {
            await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, CancellationToken.None);
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<Models.AccountLibrarySnapshot> ReadUbisoftLibraryAsync(SavedStoreSessionReader reader, string expectedAccount, CancellationToken ct)
    {
        var sessionStore = new Services.AccountLibraries.UbisoftSessionStore(_store);
        var stored = await sessionStore.GetAsync(ct);
        if (stored is not null && string.Equals(stored.UserId, expectedAccount, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
                {
                    Timeout = TimeSpan.FromSeconds(30)
                };
                var snapshot = await new Services.AccountLibraries.UbisoftAccountClient(http)
                    .ReadAsync(stored, ct, onSessionUpdated: SaveUbisoftSessionAsync);
                if (string.Equals(snapshot.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase))
                    return snapshot;
            }
            catch (Services.AccountLibraries.AccountLibrarySignInRequiredException)
            {
                InvalidateUbisoftSessionCache();
            }
        }

        return await reader.ReadAccountLibraryAsync("Ubisoft", expectedAccount, ct,
            onUbisoftSessionUpdated: SaveUbisoftSessionAsync);
    }

    private async Task<Models.AccountLibrarySnapshot> ReadBattleNetLibraryAsync(SavedStoreSessionReader reader, string expectedAccount, CancellationToken ct)
    {
        var sessionStore = new Services.AccountLibraries.BattleNetSessionStore(_store);
        var stored = await sessionStore.GetAsync(ct);
        var savedCookies = stored is not null && string.Equals(stored.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase)
            ? stored.Cookies : null;
        if (savedCookies is not null)
        {
            try
            {
                var cookies = Services.AccountLibraries.BattleNetSessionStore.CreateCookieContainer(savedCookies);
                var sent = Services.AccountLibraries.BattleNetSessionStore.ExtractFromContainer(cookies);
                using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
                {
                    CookieContainer = cookies,
                    UseCookies = true,
                    AllowAutoRedirect = false
                })
                {
                    Timeout = TimeSpan.FromSeconds(30)
                };
                var snapshot = await new Services.AccountLibraries.BattleNetAccountClient(http).ReadAsync(ct);
                if (string.Equals(snapshot.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase))
                {
                    var refreshed = Services.AccountLibraries.BattleNetSessionStore.ExtractFromContainer(cookies);
                    var merged = Services.AccountLibraries.BattleNetSessionStore.MergeRefreshedCookies(savedCookies, sent, refreshed);
                    if (merged.Count > 0) await sessionStore.SaveAsync(snapshot.AccountId, merged, ct);
                    else await sessionStore.ClearAsync(ct);
                    return snapshot;
                }
            }
            catch (Services.AccountLibraries.AccountLibrarySignInRequiredException) { }
        }

        return await reader.ReadAccountLibraryAsync(
            "BattleNet",
            expectedAccount,
            ct,
            onBattleNetCookiesUpdated: (accountId, cookies, token) => sessionStore.SaveAsync(accountId, cookies, token),
            seedBattleNetCookies: savedCookies);
    }

    private readonly SemaphoreSlim _xboxSessionGate = new(1, 1);
    private Services.Friends.XboxSession? _xboxSessionCache;

    internal void CacheXboxSession(Services.Friends.XboxSession session) => _xboxSessionCache = session;
    internal void InvalidateXboxSessionCache() => _xboxSessionCache = null;

    private Task InvalidateXboxSessionCacheAsync(CancellationToken ct)
    {
        _xboxSessionCache = null;
        return Task.CompletedTask;
    }

    private async Task<Services.Friends.XboxSession?> ReadXboxAchievementSessionAsync(CancellationToken ct)
    {
        if (await _store.GetStorefrontAccountAsync("Xbox", ct) is not { } account)
        {
            _xboxSessionCache = null;
            return null;
        }
        if (_viewModel.AccountLibraryNeedsReconnect("Xbox")
            || await _store.GetPreferenceAsync(Infrastructure.LibraryStore.AccountLibraryReconnectKey("Xbox"), ct) == "true")
            throw new ProviderConnectionRequiredException("Vuelve a conectar Xbox.");

        return await AcquireXboxSessionAsync(account.AccountId, ct);
    }

    private async Task<Services.Friends.XboxSession> AcquireXboxSessionAsync(string expectedAccount, CancellationToken ct)
    {
        await _xboxSessionGate.WaitAsync(ct);
        try
        {
            if (_xboxSessionCache is { } cached
                && string.Equals(cached.Xuid, expectedAccount, StringComparison.OrdinalIgnoreCase)
                && cached.XstsExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
                return cached;

            var sessionStore = new Services.AccountLibraries.XboxSessionStore(_store);
            var stored = await sessionStore.GetAsync(ct);
            if (stored is null || !string.Equals(stored.Xuid, expectedAccount, StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException("Vuelve a conectar Xbox para actualizar la biblioteca.");

            using var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false };
            using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var client = new Services.AccountLibraries.XboxAccountClient(http);
            Services.Friends.XboxSession fresh;
            try { fresh = await client.RefreshSessionAsync(stored.RefreshToken, ct); }
            catch (Services.AccountLibraries.AccountLibrarySignInRequiredException)
            {
                _xboxSessionCache = null;
                throw new ProviderConnectionRequiredException("La sesión de Xbox ha caducado. Vuelve a conectar Xbox.");
            }
            if (!string.Equals(fresh.Xuid, expectedAccount, StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException("La sesión guardada de Xbox pertenece a otra cuenta. Vuelve a conectar Xbox.");

            if (!string.Equals(fresh.RefreshToken, stored.RefreshToken, StringComparison.Ordinal)
                || !string.Equals(fresh.Gamertag, stored.Gamertag, StringComparison.Ordinal))
            {
                await sessionStore.SaveAsync(new Services.AccountLibraries.XboxStoredSession(fresh.Xuid, fresh.Gamertag, fresh.RefreshToken), CancellationToken.None);
            }
            _xboxSessionCache = fresh;
            return fresh;
        }
        finally
        {
            _xboxSessionGate.Release();
        }
    }

    private async Task<Models.AccountLibrarySnapshot> ReadXboxLibraryAsync(string expectedAccount, CancellationToken ct)
    {
        var session = await AcquireXboxSessionAsync(expectedAccount, ct);
        using var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false };
        using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            return await new Services.AccountLibraries.XboxAccountClient(http).ReadLibraryAsync(session, ct);
        }
        catch (Services.AccountLibraries.AccountLibrarySignInRequiredException)
        {
            _xboxSessionCache = null;
            throw new ProviderConnectionRequiredException("La sesión de Xbox ha caducado. Vuelve a conectar Xbox.");
        }
    }

    private async Task<Models.AccountLibrarySnapshot> ReadItchLibraryAsync(string expectedAccount, CancellationToken ct)
    {
        var sessionStore = new Services.AccountLibraries.ItchSessionStore(_store);
        var stored = await sessionStore.GetAsync(ct);
        if (stored is null || !string.Equals(stored.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase))
            throw new ProviderConnectionRequiredException("Vuelve a conectar itch.io para actualizar la biblioteca.");

        using var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false };
        using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var snapshot = await new Services.AccountLibraries.ItchAccountClient(http).ReadAsync(stored.ApiKey, ct, windowsOnly: stored.WindowsOnly);
            if (!string.Equals(snapshot.AccountId, expectedAccount, StringComparison.OrdinalIgnoreCase))
                throw new ProviderConnectionRequiredException("La clave guardada de itch.io pertenece a otra cuenta. Vuelve a conectar itch.io.");
            return snapshot;
        }
        catch (Services.AccountLibraries.AccountLibrarySignInRequiredException)
        {
            throw new ProviderConnectionRequiredException("La clave API de itch.io ya no es válida. Vuelve a conectar itch.io.");
        }
    }

    private void SyncCoordinator_SyncFailed(string provider, SyncFailureCategory category)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var card = _viewModel.ConnectionCards.FirstOrDefault(item => item.Provider == provider);
            if (card is null) return;
            card.HasOperationError = true;
            card.OperationStatus = LocalizationService.Format("No se pudo completar la sincronización: {0}", $"{provider} · {category}");
        }));
    }

    private void SyncCoordinator_StatusChanged(SyncCoordinatorStatus status)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) UpdateSyncPresentation(status);
        else Dispatcher.BeginInvoke(new Action(() => UpdateSyncPresentation(status)));
    }

    private void UpdateSyncPresentation(SyncCoordinatorStatus status)
    {
        if (SyncPauseToggle is not null && SyncPauseToggle.IsChecked != status.IsManuallyPaused)
            SyncPauseToggle.IsChecked = status.IsManuallyPaused;
        var trayText = LocalizationService.Translate(status.Connectivity == ConnectivityState.Unavailable
            ? "Sin conexión; sincronización pendiente"
            : status.IsWaitingForNetwork
                ? "Conexión recuperada; esperando estabilidad"
                : status.IsInMaintenance
                    ? "Biblioteca en mantenimiento"
                    : status.HasPendingManualRequest
                            ? "Sincronización manual pendiente"
                            : status.IsRunning
                                ? "Sincronizando bibliotecas y logros"
                                : status.IsManuallyPaused ? "Sincronización automática pausada" : "Sincronización lista");
        if (status.IsRunning) trayText += $" ({status.Percentage}%)";
        _trayIcon.Text = $"LaunchLess · {trayText}";
        if (_controllerWindow is not null) _controllerWindow.SyncStatus = trayText;
        var presentationKey = status.Connectivity == ConnectivityState.Unavailable ? "offline"
            : status.IsWaitingForNetwork ? "reconnecting"
            : status.IsInMaintenance ? "maintenance"
            : status.IsRunning ? "running"
            : status.IsManuallyPaused ? "paused"
            : null;
        if (presentationKey != _lastSyncPresentationKey)
        {
            var message = presentationKey switch
            {
                "offline" => "Sin conexión. Las sincronizaciones pendientes se reanudarán cuando vuelva la red.",
                "reconnecting" => "Conexión recuperada. Esperando a que se estabilice antes de sincronizar.",
                "maintenance" => "Protegiendo la biblioteca durante una operación de mantenimiento…",
                "paused" when _lastSyncCoordinatorStatus?.IsRunning == true && status.FailedJobs > 0 =>
                    LocalizationService.Format("Sincronización terminada con {0} errores. Revisa Conexiones.", status.FailedJobs),
                "paused" => "La sincronización automática está pausada.",
                "running" => "Sincronizando bibliotecas y logros…",
                _ when _lastSyncCoordinatorStatus?.IsWaitingForNetwork == true => "Conexión estable. Se revisarán las tareas pendientes.",
                _ when _lastSyncPresentationKey == "paused" => "La sincronización automática se ha reanudado.",
                _ when _lastSyncPresentationKey == "running" => status.FailedJobs > 0
                    ? LocalizationService.Format("Sincronización terminada con {0} errores. Revisa Conexiones.", status.FailedJobs)
                    : "Sincronización completada.",
                _ => null
            };
            _lastSyncPresentationKey = presentationKey;
            if (message is not null) _viewModel.SetStatusMessage(message);
        }
        if (presentationKey == "running") _viewModel.SetStatusMessage(LocalizationService.Translate("Sincronizando bibliotecas y logros…") + $" ({status.Percentage}%)");
        _lastSyncCoordinatorStatus = status;
    }

    private async Task<IAsyncDisposable> EnterBackupMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        var maintenance = await _syncCoordinator.EnterMaintenanceAsync(cancellationToken);
        try
        {
            var library = await _libraryOperationGate.EnterAsync(cancellationToken);
            return new BackupMaintenanceLease(library, maintenance);
        }
        catch
        {
            await maintenance.DisposeAsync();
            throw;
        }
    }

    private sealed class BackupMaintenanceLease(IAsyncDisposable library, IAsyncDisposable maintenance) : IAsyncDisposable
    {
        private IAsyncDisposable? _library = library;
        private IAsyncDisposable? _maintenance = maintenance;

        public async ValueTask DisposeAsync()
        {
            var libraryLease = Interlocked.Exchange(ref _library, null);
            var maintenanceLease = Interlocked.Exchange(ref _maintenance, null);
            try
            {
                if (libraryLease is not null) await libraryLease.DisposeAsync();
            }
            finally
            {
                if (maintenanceLease is not null) await maintenanceLease.DisposeAsync();
            }
        }
    }
}
