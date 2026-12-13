using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Core.Services.Media;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Core.Services.Plugins;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Models.Offers;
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
    private readonly EpicCatalogCache _epicCatalogCache;
    private LinuxDownloadQueue? _downloads;
    private readonly CoreGogAchievementProvider _gogAchievementProvider;
    private readonly CoreXboxAchievementProvider _xboxAchievementProvider;
    private readonly CoreEaAchievementProvider _eaAchievementProvider;
    private readonly CoreUbisoftAchievementProvider _ubisoftAchievementProvider;
    private readonly IGameMetadataProvider[] _builtInMetadataProviders;
    private readonly AvaloniaUiDispatcher _uiDispatcher;
    private readonly List<string> _registeredPluginSyncHooks = [];
    private readonly object _pluginGate = new();
    private readonly object _offersStateGate = new();
    private OffersPreparedState? _cachedOffersState;
    private string? _activeOfferCountry;

    internal sealed record OffersPreparedState(
        string Country,
        OfferFeedSnapshot Feed,
        OfferEditorialSnapshot? Editorial,
        IReadOnlyList<OfferTrackedProduct> TrackedOffers,
        DateTimeOffset LoadedAtUtc);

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
        platform.CefRuntime.ConfigureUiThreadDispatcher(
            action => global::Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask(),
            action => global::Avalonia.Threading.Dispatcher.UIThread.Post(action, global::Avalonia.Threading.DispatcherPriority.Background));

        _sharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _epicApi = new EpicApiClient();
        _epicSessions = new EpicSessionManager(_epicApi, new ProtectedEpicSessionStore(store, secrets));

        SteamCredentials = new CoreSteamCredentialStore(store, secrets);
        SteamWebApi = new CoreSteamWebApiClient();
        SteamIntegration = new CoreSteamIntegrationService(store, SteamWebApi, SteamCredentials);

        Xbox = new LinuxXboxAccountClient(_sharedHttp, store, secrets);
        StorefrontWebCapture = new CefStorefrontWebCapture(store, secrets);
        FriendCredentials = new CoreFriendCredentialStore(store, secrets);

        AchievementIcons = new AchievementIconCache(Path.Combine(profileRoot, "Media", "Achievements"));
        RetroAchievements = new CrossPlatformRetroAchievementsService(_sharedHttp, store, secrets);
        _gogAchievementProvider = new CoreGogAchievementProvider(ReadGogWebAccessAsync, _sharedHttp);
        _xboxAchievementProvider = new CoreXboxAchievementProvider(ReadXboxSessionAsync, _sharedHttp);
        _eaAchievementProvider = new CoreEaAchievementProvider(ReadEaWebAccessAsync, _sharedHttp);
        _ubisoftAchievementProvider = new CoreUbisoftAchievementProvider(
            ReadUbisoftWebSessionAsync,
            _sharedHttp,
            SaveUbisoftWebSessionAsync);

        AchievementSync = new CoreAchievementSyncService(
            store,
            providers:
            [
                new CoreSteamAchievementProvider(SteamIntegration, SteamCredentials, new CoreSteamCommunityAchievementClient()),
                new CoreEpicAchievementProvider(_epicApi, _epicSessions),
                _gogAchievementProvider,
                _xboxAchievementProvider,
                _eaAchievementProvider,
                _ubisoftAchievementProvider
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
                new CoreSteamFriendSource(SteamWebApi, SteamCredentials, RenewSteamWebSessionAsync),
                new CoreEpicFriendSource(_epicApi, _epicSessions),
                new CoreGogFriendSource(ReadGogWebAccessAsync, _sharedHttp),
                new CoreXboxFriendSource(ReadXboxSessionAsync, _sharedHttp),
                new CoreEaFriendSource(ReadEaWebAccessAsync, _sharedHttp),
                new CoreUbisoftFriendSource(ReadUbisoftWebSessionAsync, _sharedHttp, SaveUbisoftWebSessionAsync),
                new CoreRockstarFriendSource(FriendCredentials, _sharedHttp, ReadRockstarBearerTokenAsync),
                new CorePlayStationFriendSource(FriendCredentials, _sharedHttp)
            ],
            avatars: FriendAvatars,
            dispatcher: _uiDispatcher);
        SteamComparison = new CoreSteamLibraryComparisonService(store, SteamWebApi, SteamCredentials, Friends);

        _epicCatalogCache = new EpicCatalogCache(Path.Combine(profileRoot, "Media", "Epic"));
        MetadataImages = new CoreMetadataImageStore(profileRoot, platform.ImageCodec);
        MediaGallery = new CoreMediaGalleryService(store, profileRoot, epicArtworkLookup: ResolveEpicCopyArtworkAsync);
        IgdbCredentials = new CoreIgdbCredentialStore(store, secrets);
        IgdbProvider = new CoreIgdbMetadataProvider(IgdbCredentials);
        IgdbEnrichment = new CoreIgdbEnrichmentService(store, IgdbProvider, MetadataImages, IgdbCredentials);
        StoreDetails = new CoreStoreGameDetailsService();
        HowLongToBeat = new HowLongToBeatService(store);
        HowLongToBeatIndex = new HowLongToBeatLibraryIndex(store);
        SteamGameNews = new SteamGameNewsService();
        DetailsCache = new LocalDetailsDiskCache(profileRoot);
        LinuxPlayability = new LinuxPlayabilityService(store, Path.Combine(profileRoot, "Cache"), _sharedHttp);
        RetroScraperCredentials = new RetroScraperCredentialStore(store, secrets);

        _builtInMetadataProviders =
        [
            IgdbProvider,
            new ScreenScraperMetadataProvider(_sharedHttp, RetroScraperCredentials),
            new TheGamesDbMetadataProvider(_sharedHttp, RetroScraperCredentials)
        ];
        MetadataBatch = new CrossPlatformMetadataBatchEngine(store, _builtInMetadataProviders, MetadataImages);

        // Unified offers database shared by Desktop Offers, Console Offers, Price Watch, and CoreSyncCoordinator (matches Windows offers.db).
        OffersCache = new OffersCacheStore(Path.Combine(profileRoot, "offers.db"));
        OfferCredentials = new ProtectedOfferApiKey(store, secrets);
        var sharedItad = new IsThereAnyDealOffersProvider();
        OffersCatalog = new OffersCatalogService(
            OffersCache,
            OfferCredentials,
            new GamerPowerOffersProvider(),
            sharedItad,
            new GogOffersProvider(),
            new PartnerCatalogOffersProvider("gmg"),
            new PartnerCatalogOffersProvider("humble"),
            new SteamStoreOffersProvider(),
            new EpicStoreOffersProvider(),
            new EpicPromotionsOffersProvider(),
            new XboxStoreOffersProvider(),
            new XboxGamePassOffersProvider(),
            new PlayStationStoreOffersProvider(),
            new SteamComingSoonOffersProvider());
        try { OfferEditorialSelector = new OfferEditorialSelector(OfferPopularityCatalog.LoadBuiltIn()); }
        catch { OfferEditorialSelector = null; }
        OffersCatalog.FeedUpdated += OnOffersCatalogFeedUpdated;
        OfferPriceWatch = new CoreOfferPriceWatchService(
            store,
            OffersCache,
            OfferCredentials,
            sharedItad,
            ownsProvider: false);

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
            StoreHooks = BuildBuiltInStoreHooks(),
            CanSyncAchievements = CanSyncProviderAchievementsOnLinux,
            SyncOffersAsync = SyncOffersCatalogAsync,
            OffersNeedContinuationAsync = OffersNeedContinuationAsync,
            SyncSteamMetadataAsync = SyncSteamAndIgdbMetadataAsync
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
    public CoreSteamLibraryComparisonService SteamComparison { get; }
    public CoreFriendCredentialStore FriendCredentials { get; }
    public AchievementIconCache AchievementIcons { get; }
    public CrossPlatformRetroAchievementsService RetroAchievements { get; }
    public CoreAchievementSyncService AchievementSync { get; }
    public CoreFriendAvatarCache FriendAvatars { get; }
    public CoreFriendsService Friends { get; }
    public CoreMetadataImageStore MetadataImages { get; }
    public CoreMediaGalleryService MediaGallery { get; }
    public CoreIgdbCredentialStore IgdbCredentials { get; }
    public CoreIgdbMetadataProvider IgdbProvider { get; }
    public CoreIgdbEnrichmentService IgdbEnrichment { get; }
    public CoreStoreGameDetailsService StoreDetails { get; }
    public HowLongToBeatService HowLongToBeat { get; }
    public HowLongToBeatLibraryIndex HowLongToBeatIndex { get; }
    public SteamGameNewsService SteamGameNews { get; }
    internal LocalDetailsDiskCache DetailsCache { get; }
    public LinuxPlayabilityService LinuxPlayability { get; }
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
    public ProtectedOfferApiKey OfferCredentials { get; }
    public OffersCatalogService OffersCatalog { get; }
    public OfferEditorialSelector? OfferEditorialSelector { get; }

    internal OffersPreparedState? CachedOffersState
    {
        get { lock (_offersStateGate) return _cachedOffersState; }
    }

    public static readonly IReadOnlySet<string> DefaultOfferStores = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "steam", "epic", "gog", "gmg", "humble", "xbox", "playstation" };

    public void AttachDownloadQueue(LinuxDownloadQueue? downloads) => _downloads = downloads;

    public async Task NotifyAccountConnectedAsync(string provider, CancellationToken ct = default)
    {
        if (string.Equals(provider, "Epic", StringComparison.OrdinalIgnoreCase))
        {
            try { await _epicSessions.InvalidateAsync(ct).ConfigureAwait(false); } catch { }
            if (_downloads is not null)
            {
                try { await _downloads.EpicSessions.InvalidateAsync(ct).ConfigureAwait(false); } catch { }
            }
        }
        Friends.ResetProviderForReconnect(provider);
        try
        {
            using var refreshTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            refreshTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await Friends.RefreshAsync(lists: true, refreshTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", $"Friends refresh after {provider} connect failed.", ex);
        }

        if (!_disposed && AchievementSync.IsProviderAvailable(provider))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await SyncCoordinator.SyncDomainAsync(CoreSyncDomain.Achievements, force: true, providerFilter: provider).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    AppDiagnosticsLog.Warning("AvaloniaCoreServices", $"Achievement sync after {provider} connect failed.", ex);
                }
            });
        }
    }

    public async Task<string> GetPreferredOfferCountryAsync(CancellationToken ct = default)
    {
        var stored = await Session.Store.GetPreferenceAsync("offers.country", ct).ConfigureAwait(false);
        return IsThereAnyDealOffersProvider.NormalizeCountry(stored ?? LocalizationService.ProviderRegion.TwoLetterISORegionName);
    }

    internal async Task<OffersPreparedState> WarmOffersCacheAsync(string? preferredCountry = null, CancellationToken ct = default)
    {
        await OffersCatalog.InitializeAsync(ct).ConfigureAwait(false);
        var country = !string.IsNullOrWhiteSpace(preferredCountry)
            ? IsThereAnyDealOffersProvider.NormalizeCountry(preferredCountry)
            : await GetPreferredOfferCountryAsync(ct).ConfigureAwait(false);

        lock (_offersStateGate)
            _activeOfferCountry = country;

        var feedTask = OffersCatalog.ReadCachedAsync(country, DefaultOfferStores, ct);
        var trackedTask = Session.Store.GetTrackedOffersAsync(ct);
        await Task.WhenAll(feedTask, trackedTask).ConfigureAwait(false);

        var feed = feedTask.Result;
        var tracked = trackedTask.Result;
        return StorePreparedOffersState(country, feed, tracked);
    }

    internal OffersPreparedState UpdateCachedOffersFeed(
        string country,
        OfferFeedSnapshot feed,
        IReadOnlyList<OfferTrackedProduct>? tracked = null)
    {
        var normalized = IsThereAnyDealOffersProvider.NormalizeCountry(country);
        IReadOnlyList<OfferTrackedProduct> resolvedTracked;
        lock (_offersStateGate)
        {
            _activeOfferCountry = normalized;
            resolvedTracked = tracked ?? _cachedOffersState?.TrackedOffers ?? [];
        }
        return StorePreparedOffersState(normalized, feed, resolvedTracked);
    }

    internal void UpdateCachedTrackedOffers(IReadOnlyList<OfferTrackedProduct> tracked)
    {
        lock (_offersStateGate)
        {
            if (_cachedOffersState is { } existing)
                _cachedOffersState = existing with { TrackedOffers = tracked };
        }
    }

    private OffersPreparedState StorePreparedOffersState(
        string country,
        OfferFeedSnapshot feed,
        IReadOnlyList<OfferTrackedProduct> tracked)
    {
        OfferEditorialSnapshot? editorial = null;
        if (feed.Offers.Count > 0 && OfferEditorialSelector is { } selector)
        {
            try { editorial = selector.Select(feed.Offers, null, DateTimeOffset.UtcNow); }
            catch { editorial = null; }
        }
        var prepared = new OffersPreparedState(country, feed, editorial, tracked, DateTimeOffset.UtcNow);
        lock (_offersStateGate)
        {
            _activeOfferCountry = country;
            _cachedOffersState = prepared;
        }
        return prepared;
    }

    private void OnOffersCatalogFeedUpdated(OfferFeedSnapshot feed)
    {
        if (_disposed) return;
        string country;
        IReadOnlyList<OfferTrackedProduct> tracked;
        lock (_offersStateGate)
        {
            country = _activeOfferCountry
                ?? _cachedOffersState?.Country
                ?? IsThereAnyDealOffersProvider.NormalizeCountry(LocalizationService.ProviderRegion.TwoLetterISORegionName);
            tracked = _cachedOffersState?.TrackedOffers ?? [];
        }
        // Compute editorial snapshot off the caller thread when large so UI stays responsive.
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            StorePreparedOffersState(country, feed, tracked);
        });
    }

    internal static IReadOnlyList<string> GetOfferCoverImageCandidates(GameOffer? offer, OfferTrackedProduct? saved = null)
    {
        var urls = new List<string>(3);
        void AddIfHttps(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw)
                && Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && !urls.Contains(uri.AbsoluteUri, StringComparer.Ordinal))
            {
                urls.Add(uri.AbsoluteUri);
            }
        }
        AddIfHttps(offer?.CoverImageUrl);
        AddIfHttps(offer?.ImageUrl);
        AddIfHttps(offer?.HeroImageUrl);
        AddIfHttps(saved?.Presentation?.CoverImageUrl);
        AddIfHttps(saved?.Presentation?.ImageUrl);
        AddIfHttps(saved?.Presentation?.HeroImageUrl);
        return urls;
    }

    internal static IReadOnlyList<string> GetOfferHeroImageCandidates(GameOffer offer)
    {
        var urls = new List<string>(3);
        void AddIfHttps(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw)
                && Uri.TryCreate(raw, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && !urls.Contains(uri.AbsoluteUri, StringComparer.Ordinal))
            {
                urls.Add(uri.AbsoluteUri);
            }
        }
        AddIfHttps(offer.HeroImageUrl);
        AddIfHttps(offer.ImageUrl);
        AddIfHttps(offer.CoverImageUrl);
        return urls;
    }

    internal static IReadOnlyList<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)> CollectInitialOfferArtworkBatch(
        OffersPreparedState state,
        int catalogPageSize = 50)
    {
        var items = new List<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(IReadOnlyList<string> candidates, int decodeWidth)
        {
            if (candidates.Count == 0) return;
            var key = $"{decodeWidth}|{candidates[0]}";
            if (seen.Add(key))
                items.Add((candidates, decodeWidth, false));
        }

        if (state.Editorial is { } editorial)
        {
            foreach (var offer in editorial.Featured
                .Concat(editorial.TemporaryGiveaways.Take(2))
                .Concat(editorial.PopularDiscounts.Take(2))
                .DistinctBy(o => o.StableKey, StringComparer.OrdinalIgnoreCase)
                .Take(4))
            {
                Add(GetOfferHeroImageCandidates(offer), 960);
            }

            foreach (var offer in editorial.PopularDiscounts.Take(10)
                .Concat(editorial.HighestDiscounts.Take(10))
                .Concat(editorial.TemporaryGiveaways.Take(10)))
            {
                Add(GetOfferCoverImageCandidates(offer), 320);
            }
        }

        var pageCount = Math.Clamp(catalogPageSize, 1, 50);
        foreach (var offer in state.Feed.Offers.Take(pageCount))
            Add(GetOfferCoverImageCandidates(offer), 320);

        return items;
    }

    private async Task<int> SyncOffersCatalogAsync(CancellationToken ct)
    {
        var country = await GetPreferredOfferCountryAsync(ct).ConfigureAwait(false);
        await OffersCatalog.InitializeAsync(ct).ConfigureAwait(false);
        var result = await OffersCatalog.RefreshAsync(country, DefaultOfferStores, ct, forceRefresh: false).ConfigureAwait(false);
        UpdateCachedOffersFeed(country, result.Feed);
        return result.Feed.Offers.Count;
    }

    private async Task<bool> OffersNeedContinuationAsync(CancellationToken ct)
    {
        var country = await GetPreferredOfferCountryAsync(ct).ConfigureAwait(false);
        await OffersCatalog.InitializeAsync(ct).ConfigureAwait(false);
        var cached = await OffersCatalog.ReadCachedAsync(country, DefaultOfferStores, ct).ConfigureAwait(false);
        return cached.Offers.Count == 0 || await OffersCatalog.HasMissingStoreSourceCacheAsync(country, DefaultOfferStores, ct).ConfigureAwait(false);
    }

    public async Task StartAsync(
        CancellationToken ct = default,
        bool waitForInitialFriendsRefresh = false,
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) return;
        _started = true;

        if (PluginRuntime is { } coordinator)
            WirePluginCoordinatorProviders(coordinator);
        else if (_attachedPluginManager is not null && _attachedPluginHost is not null)
            WireDirectPluginHostProviders(_attachedPluginManager, _attachedPluginHost);

        // Run local DB warmups (offers.db, HLTB index, ROM folders) in parallel with bounded Friends startup.
        var offersTask = Task.Run(async () =>
        {
            try
            {
                var prefCountry = prefetchedPreferences?.GetValueOrDefault("offers.country");
                var state = await WarmOffersCacheAsync(prefCountry, ct).ConfigureAwait(false);
                if (state.Feed.Offers.Count > 0)
                {
                    // Fast disk-only preload of top Featured + Editorial + Page 1 offer images into LRU memory.
                    using var preloadBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    preloadBudget.CancelAfter(TimeSpan.FromMilliseconds(900));
                    var batch = CollectInitialOfferArtworkBatch(state, catalogPageSize: 24);
                    await AvaloniaArtworkCache.PreloadBatchAsync(batch, allowNetwork: false, preloadBudget.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not initialize offers cache store.", ex);
            }
        }, ct);

        var hltbTask = Task.Run(async () =>
        {
            try { await HowLongToBeatIndex.LoadAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not load HowLongToBeat index.", ex);
            }
        }, ct);

        var friendsTask = Task.Run(async () =>
        {
            try
            {
                await Friends.StartAsync(
                    ct,
                    waitForInitialRefresh: waitForInitialFriendsRefresh,
                    initialRefreshTimeout: TimeSpan.FromMilliseconds(1500),
                    prefetchedPreferences: prefetchedPreferences).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not start CoreFriendsService.", ex);
            }
        }, ct);

        var romTask = Task.Run(async () =>
        {
            try
            {
                var romFolders = await Session.Store.GetRomScanFoldersAsync(ct).ConfigureAwait(false);
                RomWatcher.UpdateWatchedFolders(romFolders);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not initialize LinuxRomFolderWatchService.", ex);
            }
        }, ct);

        var playabilityTask = Task.Run(async () =>
        {
            try
            {
                await LinuxPlayability.InitializeAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not initialize LinuxPlayabilityService.", ex);
            }
        }, ct);

        await Task.WhenAll(offersTask, hltbTask, friendsTask, romTask, playabilityTask).ConfigureAwait(false);

        try
        {
            await SyncCoordinator.StartAsync(runStartupSync: true, waitForStartupSync: false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLog.Warning("AvaloniaCoreServices", "Could not start CoreSyncCoordinator.", ex);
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
        _xboxAchievementProvider.Dispose();
        _eaAchievementProvider.Dispose();
        _ubisoftAchievementProvider.Dispose();
        IgdbEnrichment.Dispose();
        IgdbProvider.Dispose();
        MetadataImages.Dispose();
        MediaGallery.Dispose();
        StoreDetails.Dispose();
        HowLongToBeat.Dispose();
        SteamGameNews.Dispose();
        LinuxPlayability.Dispose();
        OffersCatalog.FeedUpdated -= OnOffersCatalogFeedUpdated;
        OfferPriceWatch.Dispose();
        OffersCatalog.Dispose();
        SteamWebApi.Dispose();
        StorefrontWebCapture.Dispose();
        _epicCatalogCache.Dispose();
        _sharedHttp.Dispose();
    }

    private async Task<int> SyncSteamAndIgdbMetadataAsync(CancellationToken ct)
    {
        var totalUpdated = 0;
        try
        {
            var steamReport = await SteamIntegration.EnrichLibraryMetadataAsync(
                new SteamSyncReport(0, 0, 0, 0), ct, batchSize: 30).ConfigureAwait(false);
            totalUpdated += steamReport.MetadataGamesUpdated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        try
        {
            var igdbReport = await IgdbEnrichment.EnrichLibraryMetadataAsync(batchSize: 8, ct: ct).ConfigureAwait(false);
            totalUpdated += igdbReport.Updated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        return totalUpdated;
    }

    private async Task<bool> ResolveEpicCopyArtworkAsync(GameCopy copy, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(copy.ProviderNamespace) || string.IsNullOrWhiteSpace(copy.CatalogItemId))
            return false;

        var appName = !string.IsNullOrWhiteSpace(copy.ArtifactId) ? copy.ArtifactId : copy.ExternalId;
        if (string.IsNullOrWhiteSpace(appName))
            return false;

        EpicSession session;
        try
        {
            session = await _epicSessions.GetValidAsync(ct: ct).ConfigureAwait(false);
        }
        catch (EpicApiException)
        {
            return false;
        }

        var item = new EpicLibraryItem(copy.ProviderNamespace, copy.CatalogItemId, appName, "PUBLIC", copy.SourceTitle);
        EpicCatalogItem? catalog;
        try
        {
            catalog = await _epicCatalogCache.GetCatalogAsync(_epicApi, session, item, ct).ConfigureAwait(false);
        }
        catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
        {
            try
            {
                session = await _epicSessions.GetValidAsync(forceRenewal: true, ct: ct, rejectedAccessToken: session.AccessToken).ConfigureAwait(false);
                catalog = await _epicCatalogCache.GetCatalogAsync(_epicApi, session, item, ct).ConfigureAwait(false);
            }
            catch (EpicApiException)
            {
                return false;
            }
        }
        catch (EpicApiException)
        {
            return false;
        }

        if (catalog is null || catalog.Images.Count == 0)
            return false;

        var title = catalog.Title.Length > 0 ? catalog.Title : copy.SourceTitle;
        var owned = new EpicOwnedGame(item, title, catalog.ManagedBy, catalog);
        var update = await _epicCatalogCache.GetMediaAsync(owned, ct).ConfigureAwait(false);
        if (update.CoverUrl is null && update.BackgroundUrl is null
            && update.CoverPath is null && update.BackgroundPath is null)
            return false;

        try
        {
            await Session.Store.ApplyEpicEnrichmentAsync(session.AccountId, times: null, [update], ct).ConfigureAwait(false);
            return update.CoverPath is not null || update.CoverUrl is not null
                || update.BackgroundPath is not null || update.BackgroundUrl is not null;
        }
        catch (EpicApiException)
        {
            return false;
        }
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
                },
                CanSyncAchievements: () => SafeSyncCheck(() => store.GetEpicSessionAsync().GetAwaiter().GetResult() is not null)),
            new(
                Provider: "Xbox",
                CanSync: () => SafeSyncCheck(() => Xbox.HasSavedSessionAsync().GetAwaiter().GetResult()),
                SyncLibraryAsync: async ct =>
                {
                    var report = await Xbox.SyncSavedAsync(ct: ct).ConfigureAwait(false);
                    return report.Total;
                },
                CanSyncAchievements: () => SafeSyncCheck(() => Xbox.HasSavedSessionAsync().GetAwaiter().GetResult())),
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

        foreach (var provider in new[] { "GOG", "Amazon" })
        {
            hooks.Add(new CoreSyncStoreHook(
                Provider: provider,
                CanSync: () => _downloads is not null && SafeSyncCheck(() =>
                    store.GetStorefrontAccountAsync(provider).GetAwaiter().GetResult() is not null),
                SyncLibraryAsync: async ct =>
                {
                    var downloads = _downloads ?? throw new InvalidOperationException("Download services are unavailable.");
                    var report = await downloads.SyncStoreAsync(provider, ct).ConfigureAwait(false);
                    return report.Total;
                }));
        }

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
                },
                CanSyncAchievements: () => AchievementSync.IsProviderAvailable(p) && SafeSyncCheck(() =>
                    StorefrontWebCapture.GetStorefrontSessionMetadataAsync(p).GetAwaiter().GetResult() is not null)));
        }

        return hooks;
    }

    private bool CanSyncProviderAchievementsOnLinux(string provider)
    {
        if (!AchievementSync.IsProviderAvailable(provider))
            return false;
        var store = Session.Store;
        return provider switch
        {
            "Steam" => SafeSyncCheck(() =>
                CoreSteamCredentialStore.IsValidSteamId64(store.GetPreferenceAsync(CoreSteamCredentialStore.SteamIdPreferenceKey).GetAwaiter().GetResult())
                || !string.IsNullOrWhiteSpace(store.GetPreferenceAsync(CoreSteamCredentialStore.WebSessionPreferenceKey).GetAwaiter().GetResult())),
            "Epic" => SafeSyncCheck(() => store.GetEpicSessionAsync().GetAwaiter().GetResult() is not null),
            "GOG" => SafeSyncCheck(() => store.GetStorefrontAccountAsync("GOG").GetAwaiter().GetResult() is not null),
            "Xbox" => SafeSyncCheck(() => Xbox.HasSavedSessionAsync().GetAwaiter().GetResult()),
            "EA" or "Ubisoft" => SafeSyncCheck(() => StorefrontWebCapture.GetStorefrontSessionMetadataAsync(provider).GetAwaiter().GetResult() is not null),
            "RetroAchievements" => SafeSyncCheck(() => RetroAchievements.GetSavedAccountAsync().GetAwaiter().GetResult() is not null),
            _ => true
        };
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

    private async Task<CoreSteamWebSession?> RenewSteamWebSessionAsync(CoreSteamWebSession current, CancellationToken ct)
    {
        // Reload from persisted credentials first in case CEF/Connections refreshed the session.
        var latest = await SteamCredentials.GetWebSessionAsync(ct).ConfigureAwait(false);
        if (latest is not null
            && string.Equals(latest.AccountId, current.AccountId, StringComparison.Ordinal)
            && !string.Equals(latest.AuthorizationToken, current.AuthorizationToken, StringComparison.Ordinal))
        {
            return latest;
        }
        return null;
    }

    private async Task<CoreGogWebAccess?> ReadGogWebAccessAsync(CancellationToken ct)
    {
        if (_downloads is not { } downloads) return null;
        var token = await downloads.TryGetGogAccessTokenAsync(ct).ConfigureAwait(false);
        if (token is not { } valid) return null;
        return new CoreGogWebAccess(valid.AccountId, valid.AccessToken, valid.ExpiresAtUtc);
    }

    private async Task<CoreXboxSession?> ReadXboxSessionAsync(CancellationToken ct)
    {
        var saved = await Xbox.GetSavedSessionAsync(ct).ConfigureAwait(false);
        if (saved is null) return null;

        try
        {
            var refreshed = await Xbox.RefreshSessionAsync(saved.RefreshToken, ct).ConfigureAwait(false);
            if (!string.Equals(refreshed.RefreshToken, saved.RefreshToken, StringComparison.Ordinal)
                || !string.Equals(refreshed.Gamertag, saved.Gamertag, StringComparison.Ordinal))
            {
                await Xbox.SaveSessionAsync(refreshed, CancellationToken.None).ConfigureAwait(false);
            }

            return new CoreXboxSession(
                refreshed.Xuid,
                refreshed.Gamertag,
                refreshed.UserHash,
                refreshed.XstsToken,
                refreshed.XstsExpiresAtUtc,
                refreshed.RefreshToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new UnauthorizedAccessException(ex.Message, ex);
        }
    }

    private async Task<CoreEaWebAccess?> ReadEaWebAccessAsync(CancellationToken ct)
    {
        var saved = await StorefrontWebCapture.GetSavedEaSessionAsync(ct).ConfigureAwait(false);
        if (saved is null || saved.Cookies.Count == 0) return null;

        var cookies = new CookieContainer();
        var now = DateTimeOffset.UtcNow;
        foreach (var cookie in saved.Cookies)
        {
            if (string.IsNullOrWhiteSpace(cookie.Name) || (cookie.ExpiresUtc is { } exp && exp <= now))
                continue;
            try
            {
                cookies.Add(new Cookie(
                    cookie.Name,
                    cookie.Value,
                    string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path,
                    cookie.Domain));
            }
            catch (CookieException) { }
        }

        using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://accounts.ea.com/connect/auth?client_id=ORIGIN_JS_SDK&response_type=token&redirect_uri=nucleus:rest&prompt=none");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException("The EA session expired. Reconnect EA.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"EA returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, ct).ConfigureAwait(false);
        var root = document.RootElement;
        var token = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("access_token", out var tokenEl)
            && tokenEl.ValueKind == JsonValueKind.String
            ? tokenEl.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(token))
            throw new UnauthorizedAccessException("The EA session expired. Reconnect EA.");

        var expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt64(out var seconds) && seconds > 0
            ? Math.Clamp(seconds, 60, 3600)
            : 1800;
        return new CoreEaWebAccess(saved.AccountId, token, DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    private async Task<CoreUbisoftWebSession?> ReadUbisoftWebSessionAsync(CancellationToken ct)
    {
        var saved = await StorefrontWebCapture.GetSavedUbisoftSessionAsync(ct).ConfigureAwait(false);
        if (saved is null) return null;
        return new CoreUbisoftWebSession(
            saved.UserId,
            saved.Name,
            saved.Ticket,
            saved.SessionId,
            saved.RememberMeTicket,
            saved.ExpiresAtUtc);
    }

    private Task SaveUbisoftWebSessionAsync(CoreUbisoftWebSession updated, CancellationToken ct) =>
        StorefrontWebCapture.SaveUbisoftSessionAsync(
            new LinuxUbisoftWebSession(
                updated.UserId,
                updated.Name,
                updated.Ticket,
                updated.SessionId,
                updated.RememberMeTicket,
                updated.ExpiresAtUtc),
            ct);

    private async Task<string?> ReadRockstarBearerTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var saved = await StorefrontWebCapture.GetSavedRockstarSessionAsync(ct).ConfigureAwait(false);
        if (saved is null || string.IsNullOrWhiteSpace(saved.BearerToken))
            return null;
        if (saved.ExpiresAtUtc is { } exp && exp <= DateTimeOffset.UtcNow.AddMinutes(1))
            return null;
        return saved.BearerToken;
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
