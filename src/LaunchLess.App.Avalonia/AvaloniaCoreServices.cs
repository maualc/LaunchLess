using System.Reflection;
using System.Runtime.Versioning;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Core.Services.Plugins;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Plugins;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Unified cross-platform Core services host for the Avalonia Linux frontend.
/// Wires Steam, Epic, GOG, Xbox, itch.io, RetroAchievements, CEF storefront capture,
/// Friends, Achievements, Metadata/IGDB, Offer Price Watch, Sync Coordinator,
/// ROM folder watching, per-game launch tools, display profiles, and runtime plugins.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class AvaloniaCoreServices : IAsyncDisposable
{
    private readonly HttpClient _sharedHttp;
    private readonly EpicApiClient _epicApi;
    private readonly EpicSessionManager _epicSessions;
    private readonly CoreGogAchievementProvider _gogAchievementProvider;
    private readonly IGameMetadataProvider[] _builtInMetadataProviders;
    private readonly AvaloniaUiDispatcher _uiDispatcher;
    private readonly List<string> _registeredPluginSyncHooks = [];
    private readonly object _pluginGate = new();

    private PluginManagerService? _attachedPluginManager;
    private PluginHostClient? _attachedPluginHost;
    private bool _ownsPluginRuntime;
    private bool _started;
    private bool _disposed;

    public AvaloniaCoreServices(
        LinuxLibrarySession session,
        LinuxPlatform platform,
        ISecretProtector secrets)
        : this(session, platform, secrets, pluginManager: null, pluginHost: null)
    {
    }

    internal AvaloniaCoreServices(
        LinuxLibrarySession session,
        LinuxPlatform platform,
        ISecretProtector secrets,
        PluginManagerService? pluginManager,
        PluginHostClient? pluginHost = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Platform = platform ?? throw new ArgumentNullException(nameof(platform));
        Secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));

        var store = session.Store;
        var profileRoot = session.ProfileDataRoot;
        _uiDispatcher = new AvaloniaUiDispatcher();

        _sharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _epicApi = new EpicApiClient();
        _epicSessions = new EpicSessionManager(_epicApi, new ProtectedEpicSessionStore(store, secrets));

        SteamCredentials = new CoreSteamCredentialStore(store, secrets);
        SteamWebApi = new CoreSteamWebApiClient();
        SteamIntegration = new CoreSteamIntegrationService(store, SteamWebApi, SteamCredentials);

        AchievementIcons = new AchievementIconCache(Path.Combine(profileRoot, "Media", "Achievements"));
        RetroAchievements = new CrossPlatformRetroAchievementsService(_sharedHttp, store, secrets);
        _gogAchievementProvider = new CoreGogAchievementProvider(ReadGogWebAccessAsync, _sharedHttp);

        AchievementSync = new CoreAchievementSyncService(
            store,
            providers:
            [
                new CoreSteamAchievementProvider(SteamIntegration, SteamCredentials, new CoreSteamCommunityAchievementClient()),
                new CoreEpicAchievementProvider(_epicApi, _epicSessions),
                _gogAchievementProvider
            ],
            iconCache: AchievementIcons,
            targetProviders:
            [
                new CoreRetroAchievementsProvider(RetroAchievements)
            ]);

        FriendAvatars = new CoreFriendAvatarCache(Path.Combine(profileRoot, "Media", "Friends"));
        Friends = new CoreFriendsService(
            store,
            sources:
            [
                new CoreSteamFriendSource(SteamWebApi, SteamCredentials),
                new CoreEpicFriendSource(_epicApi, _epicSessions),
                new CoreGogFriendSource(ReadGogWebAccessAsync, _sharedHttp)
            ],
            avatars: FriendAvatars,
            dispatcher: _uiDispatcher);

        MetadataImages = new CoreMetadataImageStore(profileRoot, platform.ImageCodec);
        IgdbCredentials = new CoreIgdbCredentialStore(store, secrets);
        IgdbProvider = new CoreIgdbMetadataProvider(IgdbCredentials);
        IgdbEnrichment = new CoreIgdbEnrichmentService(store, IgdbProvider, MetadataImages, IgdbCredentials);
        StoreDetails = new CoreStoreGameDetailsService();
        RetroScraperCredentials = new RetroScraperCredentialStore(store, secrets);

        _builtInMetadataProviders =
        [
            IgdbProvider,
            new ScreenScraperMetadataProvider(_sharedHttp, RetroScraperCredentials),
            new TheGamesDbMetadataProvider(_sharedHttp, RetroScraperCredentials)
        ];
        MetadataBatch = new CrossPlatformMetadataBatchEngine(store, _builtInMetadataProviders, MetadataImages);

        OffersCache = new OffersCacheStore(Path.Combine(profileRoot, "offers-cache.db"));
        OfferPriceWatch = new CoreOfferPriceWatchService(
            store,
            OffersCache,
            new ProtectedOfferApiKey(store, secrets),
            new IsThereAnyDealOffersProvider(),
            ownsProvider: true);

        Xbox = new LinuxXboxAccountClient(_sharedHttp, store, secrets);
        StorefrontWebCapture = new CefStorefrontWebCapture(store, secrets);
        LaunchToolRunner = new LinuxGameLaunchToolRunner(store);
        DisplayProfiles = platform.DisplayProfiles as LinuxDisplayProfileBackend
            ?? new LinuxDisplayProfileBackend(LinuxGameLauncher.CreateFor(
                platform.Paths as XdgPlatformPaths ?? XdgPlatformPaths.Resolve()));

        SyncCoordinator = new CoreSyncCoordinator(store, new CoreSyncCoordinatorOptions
        {
            SteamIntegration = SteamIntegration,
            AchievementSync = AchievementSync,
            Friends = Friends,
            OfferPriceWatch = OfferPriceWatch,
            ConnectivityMonitor = platform.DeviceControls,
            StartupDelay = TimeSpan.FromSeconds(5),
            StoreHooks = BuildBuiltInStoreHooks()
        });

        RomWatcher = new LinuxRomFolderWatchService(() => SyncCoordinator.IsPausedForGame);

        if (pluginManager is not null && pluginHost is not null)
            AttachPlugins(pluginManager, pluginHost);
    }

    public LinuxLibrarySession Session { get; }
    public LinuxPlatform Platform { get; }
    public ISecretProtector Secrets { get; }
    public CoreSteamCredentialStore SteamCredentials { get; }
    public CoreSteamWebApiClient SteamWebApi { get; }
    public CoreSteamIntegrationService SteamIntegration { get; }
    public AchievementIconCache AchievementIcons { get; }
    public CrossPlatformRetroAchievementsService RetroAchievements { get; }
    public CoreAchievementSyncService AchievementSync { get; }
    public CoreFriendAvatarCache FriendAvatars { get; }
    public CoreFriendsService Friends { get; }
    public CoreMetadataImageStore MetadataImages { get; }
    public CoreIgdbCredentialStore IgdbCredentials { get; }
    public CoreIgdbMetadataProvider IgdbProvider { get; }
    public CoreIgdbEnrichmentService IgdbEnrichment { get; }
    public CoreStoreGameDetailsService StoreDetails { get; }
    public CrossPlatformMetadataBatchEngine MetadataBatch { get; private set; }
    public CoreOfferPriceWatchService OfferPriceWatch { get; }
    public CrossPlatformPluginRuntimeCoordinator? PluginRuntime { get; private set; }
    public CoreSyncCoordinator SyncCoordinator { get; }
    public LinuxXboxAccountClient Xbox { get; }
    public LinuxRomFolderWatchService RomWatcher { get; }
    public LinuxGameLaunchToolRunner LaunchToolRunner { get; }
    public LinuxDisplayProfileBackend DisplayProfiles { get; }
    public CefOffscreenRuntime CefRuntime => Platform.CefRuntime;
    public CefStorefrontWebCapture StorefrontWebCapture { get; }

    public RetroScraperCredentialStore RetroScraperCredentials { get; }
    public OffersCacheStore OffersCache { get; }

    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) return;
        _started = true;

        try
        {
            await OffersCache.InitializeAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not initialize offers cache store.", ex);
        }

        if (PluginRuntime is { } coordinator)
            WirePluginCoordinatorProviders(coordinator);
        else if (_attachedPluginManager is not null && _attachedPluginHost is not null)
            WireDirectPluginHostProviders(_attachedPluginManager, _attachedPluginHost);

        try
        {
            await Friends.StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not start CoreFriendsService.", ex);
        }

        try
        {
            await SyncCoordinator.StartAsync(runStartupSync: true, waitForStartupSync: false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not start CoreSyncCoordinator.", ex);
        }

        try
        {
            var romFolders = await Session.Store.GetRomScanFoldersAsync(ct).ConfigureAwait(false);
            RomWatcher.UpdateWatchedFolders(romFolders);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not initialize LinuxRomFolderWatchService.", ex);
        }
    }

    /// <summary>
    /// Attaches an already-initialized <see cref="CrossPlatformPluginRuntimeCoordinator"/> so only one
    /// out-of-process plugin worker runs while all Core services receive dynamic plugin providers.
    /// </summary>
    public void AttachPluginCoordinator(CrossPlatformPluginRuntimeCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_pluginGate)
        {
            DetachExistingPluginSubscriptions();
            PluginRuntime = coordinator;
            _attachedPluginManager = coordinator.Manager;
            _attachedPluginHost = coordinator.Host;
            _ownsPluginRuntime = false;
            coordinator.ProvidersChanged += OnPluginCoordinatorProvidersChanged;
        }

        Friends.AttachPluginCoordinator(coordinator);
        WirePluginCoordinatorProviders(coordinator);
    }

    internal void AttachPlugins(PluginManagerService manager, PluginHostClient host)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(host);
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_pluginGate)
        {
            if (PluginRuntime is { } existing
                && ReferenceEquals(existing.Manager, manager)
                && ReferenceEquals(existing.Host, host))
            {
                WirePluginCoordinatorProviders(existing);
                return;
            }

            DetachExistingPluginSubscriptions();
            _attachedPluginManager = manager;
            _attachedPluginHost = host;
            manager.PluginsChanged += OnDirectPluginsChanged;

            if (PluginRuntime is null)
            {
                var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
                PluginRuntime = new CrossPlatformPluginRuntimeCoordinator(
                    Session.Store,
                    Session.PluginsRoot,
                    Session.ProfileDataRoot,
                    version,
                    Secrets,
                    shell: Platform);
                _ownsPluginRuntime = true;
            }
        }

        WireDirectPluginHostProviders(manager, host);
    }

    public async Task RefreshRomWatchersAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        var romFolders = await Session.Store.GetRomScanFoldersAsync(ct).ConfigureAwait(false);
        RomWatcher.UpdateWatchedFolders(romFolders);
    }

    public Task ReleaseMemoryForTrayAsync(CancellationToken ct = default) =>
        CefRuntime.ReleaseMemoryForTrayAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_pluginGate)
            DetachExistingPluginSubscriptions();

        Friends.DetachPluginCoordinator();

        try { await SyncCoordinator.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { AppDiagnosticsLog.Warning("AvaloniaCoreServices", "SyncCoordinator dispose error.", ex); }

        if (_ownsPluginRuntime && PluginRuntime is { } ownedPlugins)
        {
            try { await ownedPlugins.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { AppDiagnosticsLog.Warning("AvaloniaCoreServices", "PluginRuntime dispose error.", ex); }
        }

        try { await CefRuntime.ShutdownAsync().ConfigureAwait(false); }
        catch (Exception ex) { AppDiagnosticsLog.Warning("AvaloniaCoreServices", "CefRuntime shutdown error.", ex); }

        RomWatcher.Dispose();
        Friends.Dispose();
        FriendAvatars.Dispose();
        AchievementSync.Dispose();
        AchievementIcons.Dispose();
        _gogAchievementProvider.Dispose();
        IgdbEnrichment.Dispose();
        IgdbProvider.Dispose();
        MetadataImages.Dispose();
        StoreDetails.Dispose();
        OfferPriceWatch.Dispose();
        SteamWebApi.Dispose();
        StorefrontWebCapture.Dispose();
        _sharedHttp.Dispose();
    }

    private IReadOnlyList<CoreSyncStoreHook> BuildBuiltInStoreHooks()
    {
        var store = Session.Store;
        var hooks = new List<CoreSyncStoreHook>
        {
            new(
                Provider: "Epic",
                CanSync: () => SafeSyncCheck(() => store.GetEpicSessionAsync().GetAwaiter().GetResult() is not null),
                SyncLibraryAsync: async ct =>
                {
                    var connection = new EpicLibraryConnection(_epicApi, _epicSessions, store);
                    var report = await connection.SyncAsync(progress: null, ct).ConfigureAwait(false);
                    return report.TotalItems;
                }),
            new(
                Provider: "Xbox",
                CanSync: () => SafeSyncCheck(() => Xbox.HasSavedSessionAsync().GetAwaiter().GetResult()),
                SyncLibraryAsync: async ct =>
                {
                    var report = await Xbox.SyncSavedAsync(ct: ct).ConfigureAwait(false);
                    return report.Total;
                }),
            new(
                Provider: "Itch",
                CanSync: () => SafeSyncCheck(() => new CrossPlatformItchClient(_sharedHttp, store, Secrets).HasSavedKeyAsync().GetAwaiter().GetResult()),
                SyncLibraryAsync: async ct =>
                {
                    var report = await new CrossPlatformItchClient(_sharedHttp, store, Secrets).SyncSavedAsync(ct).ConfigureAwait(false);
                    return report.Total;
                }),
            new(
                Provider: "RetroAchievements",
                CanSync: () => SafeSyncCheck(() => RetroAchievements.GetSavedAccountAsync().GetAwaiter().GetResult() is not null),
                SyncLibraryAsync: async ct =>
                {
                    var summary = await RetroAchievements.SyncSummaryAndHashIndexAsync(ct: ct).ConfigureAwait(false);
                    return summary.RecentGamesCount;
                },
                CanSyncAchievements: () => SafeSyncCheck(() => RetroAchievements.GetSavedAccountAsync().GetAwaiter().GetResult() is not null),
                SyncAchievementsAsync: async (force, ct) =>
                {
                    var mode = await RetroAchievements.GetPreferredModeAsync(ct).ConfigureAwait(false);
                    var batch = await AchievementSync.SyncAllTitlesAsync("RetroAchievements", mode, ct: ct, forceRefresh: force).ConfigureAwait(false);
                    return batch.Updated;
                })
        };

        // Web-captured storefronts (EA, Ubisoft, Battle.net, Rockstar) refresh via CEF when initialized.
        foreach (var provider in new[] { "EA", "Ubisoft", "BattleNet", "Rockstar" })
        {
            var p = provider;
            hooks.Add(new CoreSyncStoreHook(
                Provider: p,
                CanSync: () => SafeSyncCheck(() =>
                    CefRuntime.IsAvailable
                    && StorefrontWebCapture.GetStorefrontSessionMetadataAsync(p).GetAwaiter().GetResult() is not null),
                SyncLibraryAsync: async ct =>
                {
                    if (!CefRuntime.IsAvailable) return 0;
                    await using var webSession = await StorefrontWebCapture.OpenStorefrontSessionAsync(CefRuntime, p, ct: ct).ConfigureAwait(false);
                    var report = await StorefrontWebCapture.CaptureAndImportStorefrontAsync(p, webSession, interactive: false, ct: ct).ConfigureAwait(false);
                    return report.Total;
                }));
        }

        return hooks;
    }

    private void OnPluginCoordinatorProvidersChanged()
    {
        if (_disposed || PluginRuntime is not { } coordinator) return;
        WirePluginCoordinatorProviders(coordinator);
    }

    private void OnDirectPluginsChanged()
    {
        if (_disposed || _attachedPluginManager is not { } manager || _attachedPluginHost is not { } host) return;
        WireDirectPluginHostProviders(manager, host);
    }

    private void WirePluginCoordinatorProviders(CrossPlatformPluginRuntimeCoordinator coordinator)
    {
        // Achievements
        var achievementBridges = coordinator.GetAchievementProviders()
            .Select(p => (ICoreAchievementTargetProvider)new PluginAchievementTargetBridge(p))
            .ToArray();
        AchievementSync.SetPluginProviders(achievementBridges);

        // Metadata
        var pluginMeta = coordinator.GetMetadataProviders();
        MetadataBatch = new CrossPlatformMetadataBatchEngine(
            Session.Store,
            [.. _builtInMetadataProviders, .. pluginMeta],
            MetadataImages);

        // SyncCoordinator plugin libraries
        var libraryDefs = coordinator.GetLibraryProviderDefinitions();
        ReplacePluginSyncHooks(libraryDefs.Select(d => d.Id).ToArray(), (pluginId, ct) =>
            coordinator.SyncLibraryProviderAsync(pluginId, ct));
    }

    private void WireDirectPluginHostProviders(PluginManagerService manager, PluginHostClient host)
    {
        var loaded = host.LoadedPlugins;

        // Metadata
        var pluginMeta = loaded
            .Where(p => p.Interfaces.Contains("metadata"))
            .Select(p => (IGameMetadataProvider)new CorePluginMetadataProviderAdapter(p.PluginId, p.MetadataProviderName ?? p.PluginName, host))
            .ToArray();
        MetadataBatch = new CrossPlatformMetadataBatchEngine(
            Session.Store,
            [.. _builtInMetadataProviders, .. pluginMeta],
            MetadataImages);

        // Achievements
        var pluginAch = loaded
            .Where(p => p.Interfaces.Contains("achievements"))
            .Select(p => (ICoreAchievementTargetProvider)new PluginAchievementTargetBridge(
                new CorePluginAchievementProviderAdapter(p.PluginId, p.AchievementProviderName ?? p.PluginName, host)))
            .ToArray();
        AchievementSync.SetPluginProviders(pluginAch);

        // Friends
        var pluginFriends = loaded
            .Where(p => p.Interfaces.Contains("friends"))
            .Select(p => (ICorePluginFriendSource)new CorePluginFriendSourceAdapter(p.PluginId, p.FriendProviderName ?? p.PluginName, host))
            .ToArray();
        Friends.SetPluginSources(pluginFriends);

        // Libraries -> SyncCoordinator & ConnectionProviderRegistry
        var libraryIds = loaded
            .Where(p => p.Interfaces.Contains("library"))
            .Where(p => manager.FindPlugin(p.PluginId)?.Manifest.EffectivePermissions.AllowsCopyWrite == true)
            .Select(p => $"plugin:{p.PluginId}")
            .ToArray();

        ReplacePluginSyncHooks(libraryIds, async (pluginId, ct) =>
        {
            var snapshot = await host.InvokePluginAsync<LaunchLess.PluginSdk.PluginLibrarySnapshot>(
                pluginId, "library.read", null, isProviderCall: true, ct).ConfigureAwait(false);
            if (snapshot is null)
                return new PluginLibraryImportReport(0, 0, 0);
            return await Session.Store.ImportPluginLibraryAsync(pluginId, snapshot, ct).ConfigureAwait(false);
        });
    }

    private void ReplacePluginSyncHooks(
        string[] pluginProviderIds,
        Func<string, CancellationToken, Task<PluginLibraryImportReport>> syncAsync)
    {
        lock (_pluginGate)
        {
            foreach (var oldId in _registeredPluginSyncHooks)
                SyncCoordinator.UnregisterStoreHook(oldId);
            _registeredPluginSyncHooks.Clear();

            foreach (var providerId in pluginProviderIds)
            {
                var pluginId = providerId["plugin:".Length..];
                SyncCoordinator.RegisterStoreHook(new CoreSyncStoreHook(
                    Provider: providerId,
                    CanSync: () => true,
                    SyncLibraryAsync: async ct =>
                    {
                        var report = await syncAsync(pluginId, ct).ConfigureAwait(false);
                        return report.Total;
                    }));
                _registeredPluginSyncHooks.Add(providerId);
            }
        }

        SyncCoordinator.SetPluginProviders(pluginProviderIds);
    }

    private void DetachExistingPluginSubscriptions()
    {
        if (PluginRuntime is not null)
            PluginRuntime.ProvidersChanged -= OnPluginCoordinatorProvidersChanged;
        if (_attachedPluginManager is not null)
            _attachedPluginManager.PluginsChanged -= OnDirectPluginsChanged;
    }

    private async Task<CoreGogWebAccess?> ReadGogWebAccessAsync(CancellationToken ct)
    {
        var account = await Session.Store.GetStorefrontAccountAsync("GOG", ct).ConfigureAwait(false);
        if (account is null) return null;
        return null;
    }

    private static bool SafeSyncCheck(Func<bool> probe)
    {
        try { return probe(); }
        catch { return false; }
    }

    private sealed class PluginAchievementTargetBridge(ICorePluginAchievementProvider inner) : ICoreAchievementTargetProvider
    {
        public string Provider => inner.Provider;

        public Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct = default) =>
            inner.ReadCatalogAsync(context, ct);

        public Task<AchievementProgressSnapshot> ReadProgressAsync(
            AchievementSyncContext context,
            AchievementCatalogSnapshot catalog,
            CancellationToken ct = default) =>
            inner.ReadProgressAsync(context, catalog, ct);
    }

    private sealed class AvaloniaUiDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

        public void Post(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            Dispatcher.UIThread.Post(action);
        }

        public async Task InvokeAsync(Action action, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
                return;
            }
            await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, ct).GetTask().ConfigureAwait(false);
        }

        public IPlatformTimer CreateTimer(TimeSpan interval, Action tick)
        {
            ArgumentNullException.ThrowIfNull(tick);
            return new AvaloniaPlatformTimer(interval, tick);
        }

        private sealed class AvaloniaPlatformTimer : IPlatformTimer
        {
            private readonly DispatcherTimer _timer;
            private readonly EventHandler _handler;

            public AvaloniaPlatformTimer(TimeSpan interval, Action tick)
            {
                _timer = new DispatcherTimer { Interval = interval };
                _handler = (_, _) => tick();
                _timer.Tick += _handler;
            }

            public TimeSpan Interval
            {
                get => _timer.Interval;
                set => _timer.Interval = value;
            }

            public bool IsRunning => _timer.IsEnabled;
            public void Start() => Dispatcher.UIThread.Post(() => _timer.Start());
            public void Stop() => Dispatcher.UIThread.Post(() => _timer.Stop());

            public void Dispose()
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _timer.Stop();
                    _timer.Tick -= _handler;
                });
            }
        }
    }
}
