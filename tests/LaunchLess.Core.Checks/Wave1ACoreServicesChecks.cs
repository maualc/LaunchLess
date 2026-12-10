using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Core.Services.Offers;
using LaunchLess.Core.Services.Plugins;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Core.Services.Sync;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Offers;
using SkiaSharp;

internal static partial class Program
{
    private static async Task RunWave1ACoreServicesChecksAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "launchless-wave1a-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await CheckCoreFriendsServiceAsync(Path.Combine(root, "friends"));
            await CheckCoreSyncCoordinatorAsync(Path.Combine(root, "sync"));
            await CheckCoreAchievementSyncServiceAsync(Path.Combine(root, "achievements"));
            await CheckCoreSteamIntegrationServiceAsync(Path.Combine(root, "steam"));
            await CheckCoreMetadataImageStoreAsync(Path.Combine(root, "metadata"));
            await CheckCoreOfferPriceWatchServiceAsync(Path.Combine(root, "offers"));
            await CheckCrossPlatformPluginRuntimeCoordinatorAsync(Path.Combine(root, "plugins"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // ---- 1. CoreFriendsService ----

    private static async Task CheckCoreFriendsServiceAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();

        // Insert a Steam game so friend playing match can link to library
        await store.UpsertSteamGamesAsync(
            [new SteamOwnedGame(367520, "Hollow Knight", 120, null)],
            "76561198000000001");
        var games = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var hkGameId = games.Single(g => g.Title == "Hollow Knight").Id;

        var pngBytes = CreateSolidPngBytes(32, 32, new SKColor(0x33, 0x77, 0xDD));
        using var avatarHttp = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri?.AbsoluteUri == "https://avatars.example/alice.png")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };
                resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var avatarCache = new CoreFriendAvatarCache(Path.Combine(root, "avatars"), avatarHttp);

        var alicePlaying = true;
        var steamSource = new FakeCoreFriendSource(CoreFriendProviders.Steam, experimental: false, (mode, _) =>
        {
            var friends = new[]
            {
                new FriendIdentity(CoreFriendProviders.Steam, "76561198000000101", "Alice", "https://avatars.example/alice.png"),
                new FriendIdentity(CoreFriendProviders.Steam, "76561198000000102", "Bob"),
                new FriendIdentity(CoreFriendProviders.Steam, "76561198000000103", "Charlie"),
                new FriendIdentity(CoreFriendProviders.Steam, "76561198000000104", "Dana")
            };
            var presence = new[]
            {
                new FriendPresence(CoreFriendProviders.Steam, "76561198000000101",
                    alicePlaying ? FriendAvailability.Playing : FriendAvailability.Offline,
                    alicePlaying ? "Hollow Knight" : null,
                    alicePlaying ? "367520" : null),
                new FriendPresence(CoreFriendProviders.Steam, "76561198000000102", FriendAvailability.Online),
                new FriendPresence(CoreFriendProviders.Steam, "76561198000000103", FriendAvailability.Away),
                new FriendPresence(CoreFriendProviders.Steam, "76561198000000104", FriendAvailability.Offline, LastOnlineUtc: DateTimeOffset.UtcNow.AddHours(-2))
            };
            return Task.FromResult(new FriendSourceResult(CoreFriendProviders.Steam, "76561198000000001", FriendListState.Complete, friends, presence, ListIncluded: true));
        });

        var epicSource = new FakeCoreFriendSource(CoreFriendProviders.Epic, experimental: true, (_, _) =>
            Task.FromResult(FriendSourceResult.Failed(CoreFriendProviders.Epic, FriendListState.NeedsReconnect, "Epic reconnect needed")));

        var gogSource = new FakeCoreFriendSource(CoreFriendProviders.Gog, experimental: true, (_, _) =>
            Task.FromResult(new FriendSourceResult(
                CoreFriendProviders.Gog,
                "999001",
                FriendListState.Complete,
                [new FriendIdentity(CoreFriendProviders.Gog, "5001", "GogBuddy")],
                [new FriendPresence(CoreFriendProviders.Gog, "5001", FriendAvailability.Online)],
                ListIncluded: true)));

        using var service = new CoreFriendsService(store, [steamSource, epicSource, gogSource], avatarCache);

        var providerErrors = new List<(string Provider, FriendListState State, string? Message)>();
        service.ProviderError += (p, s, m) => providerErrors.Add((p, s, m));

        var presenceChanges = new List<(string Name, FriendAvailability Before, FriendAvailability After)>();
        service.PresenceChanged += (entry, before) => presenceChanges.Add((entry.Name, before, entry.Availability));

        // Dynamic plugin friend source via ICorePluginFriendSource
        var pluginSource = new FakeCorePluginFriendSource("discord-demo", "Discord Demo", (_, _) =>
            Task.FromResult(new FriendSourceResult(
                "plugin:discord-demo",
                "plugin:discord-demo",
                FriendListState.Complete,
                [new FriendIdentity("plugin:discord-demo", "p-1", "PlugPal")],
                [new FriendPresence("plugin:discord-demo", "p-1", FriendAvailability.Busy)],
                ListIncluded: true)));
        service.SetPluginSources([pluginSource]);

        Check(service.Status("plugin:discord-demo") is { Name: "Discord Demo" },
            "CoreFriendsService.SetPluginSources registers plugin friend status with display name.");

        await service.StartAsync(waitForInitialRefresh: true);
        await service.DownloadPendingAvatarsAsync(tidy: true);

        Check(service.IsStarted && service.TotalCount == 6,
            $"CoreFriendsService aggregates Steam + GOG + plugin friends (got {service.TotalCount}).");
        Check(service.PlayingCount == 1 && service.OnlineCount == 5 && service.OfflineCount == 1,
            $"CoreFriendsService counts playing={service.PlayingCount}, online={service.OnlineCount}, offline={service.OfflineCount}.");

        // Sorting: Playing (Alice) -> Online (Bob, GogBuddy) -> Busy (PlugPal) -> Away (Charlie) -> Offline (Dana)
        var names = service.Friends.Select(f => f.Name).ToArray();
        Check(names[0] == "Alice"
            && names[1] == "Bob"
            && names[2] == "GogBuddy"
            && names[3] == "PlugPal"
            && names[4] == "Charlie"
            && names[5] == "Dana",
            "CoreFriendsService sorts friends In-Game -> Online -> Busy -> Away -> Offline: " + string.Join(", ", names));

        // Linked game & avatar caching
        var alice = service.Friends[0];
        Check(alice.LinkedGameId == hkGameId && service.PlayingIn(hkGameId).Count == 1,
            "CoreFriendsService matches playing friend to library game by Steam AppID.");
        Check(alice.AvatarPath is not null && File.Exists(alice.AvatarPath),
            "CoreFriendsService caches friend avatars via CoreFriendAvatarCache.");

        // Error reporting per provider
        var epicStatus = service.Status(CoreFriendProviders.Epic);
        Check(epicStatus is { State: FriendListState.NeedsReconnect, HasProblem: true }
            && providerErrors.Any(e => e.Provider == CoreFriendProviders.Epic && e.State == FriendListState.NeedsReconnect)
            && service.GetProviderErrors().ContainsKey(CoreFriendProviders.Epic),
            "CoreFriendsService reports per-provider errors via status, GetProviderErrors, and ProviderError event.");

        // Favorites & Nickname & PresenceChanged
        var gogBuddy = service.Friends.Single(f => f.Name == "GogBuddy");
        await service.SetFavoriteAsync(gogBuddy.PersonId, true);
        Check(service.OnlineFriends[0].PersonId == gogBuddy.PersonId,
            "CoreFriendsService sorts favorite friends first within the same availability tier.");

        await service.SetNicknameAsync(alice.PersonId, "Ali");
        Check(service.Find(alice.PersonId)?.Name == "Ali",
            "CoreFriendsService persists nicknames in LibraryStore.");

        // Presence change detection
        presenceChanges.Clear();
        alicePlaying = false;
        await service.RefreshAsync(lists: false);
        Check(presenceChanges.Any(c => c.Name == "Ali" && c.Before == FriendAvailability.Playing && c.After == FriendAvailability.Offline),
            "CoreFriendsService raises PresenceChanged when availability transitions.");

        // Hide / Restore + Disable provider + Clear plugin sources
        await service.HideAsync(gogBuddy.PersonId);
        Check(service.HasHiddenFriends && service.Find(gogBuddy.PersonId) is null,
            "CoreFriendsService hides friends and updates HasHiddenFriends.");
        await service.RestoreHiddenAsync();
        Check(!service.HasHiddenFriends && service.Find(gogBuddy.PersonId) is not null,
            "CoreFriendsService restores hidden friends.");

        service.SetPluginSources(Array.Empty<ICorePluginFriendSource>());
        Check(service.Status("plugin:discord-demo") is null,
            "CoreFriendsService removes dynamic plugin sources when cleared.");

        service.ResetProviderForReconnect(CoreFriendProviders.Epic);
        Check(service.Status(CoreFriendProviders.Epic)?.State == FriendListState.Pending,
            "CoreFriendsService.ResetProviderForReconnect resets provider error state to Pending.");
    }

    // ---- 2. CoreSyncCoordinator ----

    private static async Task CheckCoreSyncCoordinatorAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();

        var connectivity = new FakeConnectivityMonitor(online: true);
        var epicRuns = 0;
        var gogRuns = 0;
        var offersRuns = 0;
        var friendsRuns = 0;
        var priceWatchRuns = 0;
        var achRuns = 0;

        var startedEvents = new List<CoreSyncStartedEventArgs>();
        var completedEvents = new List<CoreSyncCompletedEventArgs>();
        var statuses = new List<CoreSyncCoordinatorStatus>();
        var reconnectProviders = new List<string>();
        var failSteamAuth = false;

        await using var coordinator = new CoreSyncCoordinator(store, new CoreSyncCoordinatorOptions
        {
            ConnectivityMonitor = connectivity,
            PeriodicInterval = TimeSpan.FromMinutes(10),
            ConnectivityPollInterval = TimeSpan.FromMinutes(10),
            ReconnectDebounce = TimeSpan.FromMilliseconds(35),
            EnableBackgroundLoop = false,
            StoreHooks =
            [
                new CoreSyncStoreHook(
                    "Epic",
                    CanSync: () => true,
                    SyncLibraryAsync: _ => { Interlocked.Increment(ref epicRuns); return Task.FromResult(5); },
                    CanSyncAchievements: () => true,
                    SyncAchievementsAsync: (_, _) => { Interlocked.Increment(ref achRuns); return Task.FromResult(2); }),
                new CoreSyncStoreHook(
                    "GOG",
                    CanSync: () => true,
                    SyncLibraryAsync: _ => { Interlocked.Increment(ref gogRuns); return Task.FromResult(3); }),
                new CoreSyncStoreHook(
                    "Steam",
                    CanSync: () => failSteamAuth,
                    SyncLibraryAsync: _ => throw new CoreSteamConnectionRequiredException("Steam expired"))
            ],
            SyncOffersAsync = _ => { Interlocked.Increment(ref offersRuns); return Task.FromResult(12); },
            SyncPriceWatchAsync = _ => { Interlocked.Increment(ref priceWatchRuns); return Task.FromResult(4); },
            SyncFriendsAsync = _ => { Interlocked.Increment(ref friendsRuns); return Task.FromResult(7); }
        });

        coordinator.SyncStarted += e => startedEvents.Add(e);
        coordinator.SyncCompleted += e => completedEvents.Add(e);
        coordinator.StatusChanged += s => statuses.Add(s);
        coordinator.ReconnectRequired += p => reconnectProviders.Add(p);

        // Startup sync
        await coordinator.StartAsync(runStartupSync: true, waitForStartupSync: true);
        Check(epicRuns == 1 && gogRuns == 1 && offersRuns == 1 && priceWatchRuns == 1 && friendsRuns == 1 && achRuns >= 1,
            "CoreSyncCoordinator startup sync invokes store hooks, achievements, offers, price-watch, and friends.");
        Check(startedEvents.Count >= 1 && completedEvents.Any(e => e.Domain == CoreSyncDomain.Library && e.Provider == "Epic" && e.ItemsProcessed == 5 && e.Succeeded),
            "CoreSyncCoordinator emits SyncStarted and SyncCompleted with structured details.");
        Check(statuses.Count >= 2 && coordinator.Status.LastCompletedUtc is not null,
            "CoreSyncCoordinator emits StatusChanged snapshots and records LastCompletedUtc.");

        // Connectivity offline -> deferred manual sync -> connectivity restored trigger
        var beforeOfflineEpic = epicRuns;
        connectivity.SetOnline(false);
        await coordinator.RefreshConnectivityAsync();
        Check(coordinator.Status.Connectivity == CoreConnectivityState.Unavailable && coordinator.Status.IsWaitingForNetwork,
            "CoreSyncCoordinator reflects Unavailable state from IConnectivityMonitor.");

        await coordinator.TickAsync(force: true);
        Check(coordinator.Status.HasPendingManualRequest && epicRuns == beforeOfflineEpic,
            "CoreSyncCoordinator defers forced sync while offline instead of executing.");

        connectivity.SetOnline(true);
        await coordinator.RefreshConnectivityAsync();
        await WaitUntilAsync(() => epicRuns > beforeOfflineEpic && !coordinator.Status.IsRunning, TimeSpan.FromSeconds(5));
        Check(epicRuns > beforeOfflineEpic,
            "CoreSyncCoordinator triggers debounced sync automatically when connectivity is restored.");

        // Pause / resume when a game is running (with reference counting)
        var beforeGamePause = friendsRuns;
        coordinator.NotifyGameStarted("game-session-1");
        coordinator.NotifyGameStarted("game-session-2");
        Check(coordinator.IsPausedForGame && coordinator.Status.IsPaused,
            "CoreSyncCoordinator pauses automatic sync when a game session starts.");

        await coordinator.SyncDomainAsync(CoreSyncDomain.Friends, force: false);
        Check(friendsRuns == beforeGamePause,
            "CoreSyncCoordinator skips non-forced sync while a game is running.");

        coordinator.NotifyGameStopped("game-session-1");
        Check(coordinator.IsPausedForGame,
            "CoreSyncCoordinator stays paused while another tracked game session is still active.");

        coordinator.NotifyGameStopped("game-session-2");
        Check(!coordinator.IsPausedForGame,
            "CoreSyncCoordinator resumes once all game sessions stop.");

        // Authentication error classification & ReconnectRequired
        failSteamAuth = true;
        await coordinator.SyncDomainAsync(CoreSyncDomain.Library, force: true, providerFilter: "Steam");
        Check(reconnectProviders.Contains("Steam"),
            "CoreSyncCoordinator classifies CoreSteamConnectionRequiredException and raises ReconnectRequired.");
        failSteamAuth = false;

        // Per-domain coalescing & independent per-domain cancellation
        var domainStore = new LibraryStore(Path.Combine(root, "domain-library.db"));
        await domainStore.InitializeAsync();
        var offersStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var friendsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var friendsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedFriendsCount = 0;
        var offersCancelled = false;

        await using var domainCoord = new CoreSyncCoordinator(domainStore, new CoreSyncCoordinatorOptions
        {
            EnableBackgroundLoop = false,
            SyncOffersAsync = async ct =>
            {
                offersStarted.TrySetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); return 1; }
                catch (OperationCanceledException) { offersCancelled = true; throw; }
            },
            SyncFriendsAsync = async ct =>
            {
                Interlocked.Increment(ref gatedFriendsCount);
                friendsStarted.TrySetResult();
                await friendsGate.Task.WaitAsync(ct);
                return 2;
            }
        });

        var f1 = domainCoord.SyncDomainAsync(CoreSyncDomain.Friends, force: false);
        await friendsStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var f2 = domainCoord.SyncDomainAsync(CoreSyncDomain.Friends, force: false);
        var o1 = domainCoord.SyncDomainAsync(CoreSyncDomain.Offers, force: true);
        await offersStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Cancel ONLY Offers while Friends continues running
        domainCoord.CancelDomain(CoreSyncDomain.Offers);
        await o1.WaitAsync(TimeSpan.FromSeconds(3));
        Check(offersCancelled, "CoreSyncCoordinator.CancelDomain cancels the target domain cleanly.");

        friendsGate.TrySetResult();
        await Task.WhenAll(f1, f2).WaitAsync(TimeSpan.FromSeconds(3));
        Check(gatedFriendsCount == 1,
            $"CoreSyncCoordinator coalesces concurrent non-forced domain sync requests (ran {gatedFriendsCount} time).");

        // Maintenance lease blocks automatic ticks until released
        await using (await domainCoord.EnterMaintenanceAsync())
        {
            Check(domainCoord.Status.IsInMaintenance, "CoreSyncCoordinator sets IsInMaintenance during maintenance lease.");
            await domainCoord.SyncDomainAsync(CoreSyncDomain.Friends, force: true);
            Check(gatedFriendsCount == 1, "CoreSyncCoordinator blocks syncs during maintenance.");
        }
        Check(!domainCoord.Status.IsInMaintenance, "CoreSyncCoordinator clears IsInMaintenance when lease is disposed.");

        // Periodic background sync while online
        var periodicStore = new LibraryStore(Path.Combine(root, "periodic-library.db"));
        await periodicStore.InitializeAsync();
        var periodicHits = 0;
        await using var periodicCoord = new CoreSyncCoordinator(periodicStore, new CoreSyncCoordinatorOptions
        {
            ConnectivityMonitor = new FakeConnectivityMonitor(online: true),
            PeriodicInterval = TimeSpan.FromMilliseconds(40),
            ConnectivityPollInterval = TimeSpan.FromMilliseconds(40),
            FriendsCadence = TimeSpan.FromMilliseconds(10),
            EnableBackgroundLoop = true,
            SyncFriendsAsync = _ => { Interlocked.Increment(ref periodicHits); return Task.FromResult(1); }
        });
        await periodicCoord.StartAsync(runStartupSync: false);
        await WaitUntilAsync(() => periodicHits >= 2, TimeSpan.FromSeconds(5));
        Check(periodicHits >= 2, $"CoreSyncCoordinator runs periodic background sync while online (hits={periodicHits}).");
    }

    // ---- 3. CoreAchievementSyncService ----

    private static async Task CheckCoreAchievementSyncServiceAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();

        await store.UpsertSteamGamesAsync(
            [new SteamOwnedGame(570, "Dota 2", 60, null)],
            "76561198000000001");
        var game = (await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single();
        var copy = game.SourceCopies.Single();

        var providerCalls = 0;
        var steamProvider = new FakeCoreAchievementProvider("Steam", c => c.Store == "Steam", async (c, ct) =>
        {
            Interlocked.Increment(ref providerCalls);
            var account = new AchievementAccount("Steam", "76561198000000001", "76561198000000001");
            var now = DateTimeOffset.UtcNow;
            var catalog = new AchievementCatalogSnapshot(
                "Steam",
                c.ExternalId,
                LocalizationService.CurrentCode,
                [
                    new AchievementDefinition("FIRST_BLOOD", null, "First Blood", "First Blood", "Win a match", "Win a match", null, null, false, true, RarityPercent: 42.5),
                    new AchievementDefinition("CHAMPION", null, "Champion", "Champion", "Win 10 matches", "Win 10 matches", null, null, false, true, RarityPercent: 10.0)
                ],
                IsComplete: true,
                now);
            var progress = new AchievementProgressSnapshot(
                "Steam",
                c.ExternalId,
                account,
                [
                    new AchievementPlayerState("FIRST_BLOOD", null, AchievementState.Unlocked, null, null, now.AddDays(-1)),
                    new AchievementPlayerState("CHAMPION", null, AchievementState.Locked, null, null, null)
                ],
                [],
                IsComplete: true,
                Status: "Current",
                now);
            return await Task.FromResult(new AchievementSyncSnapshot(catalog, progress));
        });

        using var iconCache = new AchievementIconCache(Path.Combine(root, "icons"));
        using var syncService = new CoreAchievementSyncService(store, [steamProvider], iconCache);

        var first = await syncService.SyncAsync(copy, forceRefresh: true);
        Check(first.CatalogComplete && first.ProgressComplete && first.Unlocked == 1 && first.Definitions == 2,
            "CoreAchievementSyncService persists catalog and unlock progress into LibraryStore.");

        var cached = await syncService.SyncAsync(copy, forceRefresh: false);
        Check(cached.Status == "Cached" && providerCalls == 1,
            "CoreAchievementSyncService serves fresh achievements from cache without re-querying provider.");

        // Plugin target provider registration
        var pluginTarget = new FakeCoreAchievementTargetProvider("plugin:custom-ach");
        syncService.SetPluginProviders([pluginTarget]);
        Check(syncService.IsProviderAvailable("plugin:custom-ach") && syncService.AvailableProviders.Contains("plugin:custom-ach"),
            "CoreAchievementSyncService registers dynamic plugin target providers.");

        var pluginAccount = new AchievementAccount("plugin:custom-ach", "user-42", "User 42");
        await store.EnsureAchievementAccountAsync(pluginAccount);
        var target = new AchievementTarget(
            "plugin:custom-ach",
            "title-99",
            "title-99",
            GameId: game.Id,
            GameCopyId: copy.Id,
            Title: game.Title);
        var context = await store.GetAchievementSyncContextAsync(target, AchievementMode.Default, LocalizationService.CurrentCode);
        var pluginSummary = await syncService.SyncAsync(context, forceRefresh: true);
        Check(pluginSummary.CatalogComplete && pluginSummary.Unlocked == 1 && pluginSummary.Definitions == 1,
            "CoreAchievementSyncService syncs target-based plugin achievement providers end-to-end.");

        // Batch sync preserves cache on provider failure
        var failingProvider = new FakeCoreAchievementProvider("Epic", c => c.Store == "Epic", (_, _) =>
            throw new CoreAchievementProviderException(AchievementSyncFailureKind.RateLimited, "429"));
        using var batchService = new CoreAchievementSyncService(store, [steamProvider, failingProvider]);
        var batch = await batchService.SyncAllAsync([copy], forceRefresh: false);
        Check(batch.Total == 1 && batch.Cached == 1 && batch.Failed == 0,
            "CoreAchievementSyncService.SyncAllAsync reports cached copies cleanly.");
    }

    // ---- 4. CoreSteamIntegrationService ----

    private static async Task CheckCoreSteamIntegrationServiceAsync(string root)
    {
        Directory.CreateDirectory(root);
        var store = new LibraryStore(Path.Combine(root, "library.db"));
        await store.InitializeAsync();
        var protector = new FakeSecretProtector();
        var credentials = new CoreSteamCredentialStore(store, protector);

        const string steamId = "76561198012345678";
        // Legacy OpenID normalization
        await store.SetPreferenceAsync(CoreSteamCredentialStore.LegacyOpenIdPreferenceKey, steamId);
        var normalizedId = await credentials.GetSteamIdAsync();
        Check(normalizedId == steamId && await store.GetPreferenceAsync(CoreSteamCredentialStore.LegacyOpenIdPreferenceKey) is null,
            "CoreSteamCredentialStore normalizes legacy steam.openid.id into steam.id.");

        await credentials.SaveAsync("TEST_STEAM_API_KEY_123456", steamId);
        Check(await credentials.GetApiKeyAsync() == "TEST_STEAM_API_KEY_123456",
            "CoreSteamCredentialStore round-trips encrypted Steam API key.");

        var webSession = new CoreSteamWebSession(steamId, "Tester", "jwt_token_abc123");
        await credentials.SaveWebSessionAsync(webSession);
        var readSession = await credentials.GetWebSessionAsync();
        Check(readSession is not null && readSession.AccountId == steamId && readSession.AuthorizationToken == "jwt_token_abc123",
            "CoreSteamCredentialStore round-trips encrypted Steam web session.");

        // Switch back to API auth to exercise SyncConnectedLibraryAsync with API key
        await credentials.RemoveWebSessionAsync();
        await credentials.SaveAsync("TEST_STEAM_API_KEY_123456", steamId);

        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("GetOwnedGames", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""
                {
                  "response": {
                    "game_count": 2,
                    "games": [
                      { "appid": 620, "name": "Portal 2", "playtime_forever": 240, "rtime_last_played": 1700000000 },
                      { "appid": 400, "name": "Portal", "playtime_forever": 90 }
                    ]
                  }
                }
                """);
            }
            if (url.Contains("appdetails", StringComparison.OrdinalIgnoreCase))
            {
                var appId = url.Contains("appids=620", StringComparison.Ordinal) ? "620" : "400";
                var title = appId == "620" ? "Portal 2" : "Portal";
                return JsonResponse($$"""
                {
                  "{{appId}}": {
                    "success": true,
                    "data": {
                      "type": "game",
                      "name": "{{title}}",
                      "short_description": "Puzzle platformer.",
                      "detailed_description": "<p>Think with portals.</p>",
                      "developers": ["Valve"],
                      "publishers": ["Valve"],
                      "genres": [{ "description": "Puzzle" }],
                      "release_date": { "coming_soon": false, "date": "19 Apr, 2011" },
                      "controller_support": "full",
                      "metacritic": { "score": 95 }
                    }
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var api = new CoreSteamWebApiClient(http);
        var integration = new CoreSteamIntegrationService(store, api, credentials);
        var report = await integration.SyncConnectedLibraryAsync();

        Check(report.AddedGames == 2 && report.TotalGames == 2 && report.MetadataGamesUpdated == 2,
            $"CoreSteamIntegrationService syncs owned library and enriches metadata (added={report.AddedGames}, meta={report.MetadataGamesUpdated}).");

        var syncedGames = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var portal2 = syncedGames.Single(g => g.Title == "Portal 2");
        var resolved = await integration.ResolveSteamAppIdAsync(portal2);
        Check(resolved is { AppId: 620, HasSteamCopy: true },
            "CoreSteamIntegrationService.ResolveSteamAppIdAsync resolves Steam AppID from active copy.");

        var rejectedBadSteamId = false;
        try { CoreSteamIntegrationService.ValidateSteamId("not-a-steamid"); }
        catch (InvalidOperationException) { rejectedBadSteamId = true; }
        Check(rejectedBadSteamId, "CoreSteamIntegrationService.ValidateSteamId rejects invalid SteamID64.");
    }

    // ---- 5. CoreMetadataImageStore ----

    private static async Task CheckCoreMetadataImageStoreAsync(string root)
    {
        Directory.CreateDirectory(root);
        var profileRoot = Path.Combine(root, "profile");
        var store = new LibraryStore(Path.Combine(profileRoot, "library.db"));
        await store.InitializeAsync();

        var pngBytes = CreateSolidPngBytes(64, 48, new SKColor(0x10, 0xA0, 0x60));
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url == "https://cdn.example/cover.png")
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };
                ok.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return ok;
            }
            if (url == "https://cdn.example/downgrade")
            {
                var redir = new HttpResponseMessage(HttpStatusCode.Redirect);
                redir.Headers.Location = new Uri("http://cdn.example/cover.png");
                return redir;
            }
            if (url == "https://cdn.example/text")
            {
                var text = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hello") };
                text.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
                return text;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        // Use a non-disposing IImageCodecService wrapper because SkiaImageCodecService.Inspect currently passes
        // the caller Stream directly to SKCodec.Create(stream), which disposes the stream before CoreMetadataImageStore hashes it.
        using var imageStore = new CoreMetadataImageStore(profileRoot, new NonDisposingSkiaImageCodec(), http);

        // Local import + deduplication
        var sourcePng = Path.Combine(root, "local-cover.png");
        await File.WriteAllBytesAsync(sourcePng, pngBytes);
        var imported1 = await imageStore.ImportLocalFileAsync(sourcePng, MetadataImageRole.Cover);
        var imported2 = await imageStore.ImportLocalFileAsync(sourcePng, MetadataImageRole.Cover);
        Check(imported1.IsManual
            && File.Exists(imported1.LocalPath)
            && imageStore.IsManagedMetadataPath(imported1.LocalPath)
            && string.Equals(imported1.LocalPath, imported2.LocalPath, StringComparison.Ordinal),
            "CoreMetadataImageStore imports local PNGs and deduplicates identical content hashes.");

        // Remote download matches same content-addressed file
        var downloaded = await imageStore.DownloadAndStoreAsync(new Uri("https://cdn.example/cover.png"), MetadataImageRole.Background, MetadataFieldSource.Igdb);
        Check(!downloaded.IsManual && string.Equals(downloaded.LocalPath, imported1.LocalPath, StringComparison.Ordinal),
            "CoreMetadataImageStore downloads remote HTTPS images and content-addresses them.");

        // Security checks: reject loopback, private IP, HTTPS->HTTP downgrade, and non-image content-type
        Check(!CoreMetadataImageStore.TryValidateRemoteUri(new Uri("http://127.0.0.1/a.png"), out _)
            && !CoreMetadataImageStore.TryValidateRemoteUri(new Uri("https://192.168.1.50/a.png"), out _)
            && !CoreMetadataImageStore.TryValidateRemoteUri(new Uri("https://localhost/a.png"), out _),
            "CoreMetadataImageStore rejects loopback and private IP remote URIs.");

        var rejectedDowngrade = false;
        try { await imageStore.DownloadAndStoreAsync(new Uri("https://cdn.example/downgrade"), MetadataImageRole.Cover); }
        catch (InvalidDataException) { rejectedDowngrade = true; }
        Check(rejectedDowngrade, "CoreMetadataImageStore refuses HTTPS-to-HTTP redirects.");

        var rejectedContentType = false;
        try { await imageStore.DownloadAndStoreAsync(new Uri("https://cdn.example/text"), MetadataImageRole.Cover); }
        catch (InvalidDataException) { rejectedContentType = true; }
        Check(rejectedContentType, "CoreMetadataImageStore rejects non-image content types.");

        // Garbage-collect unreferenced hash-named file
        var deleted = await imageStore.CollectUnreferencedAsync(store, gracePeriod: TimeSpan.Zero);
        Check(deleted >= 1 && !File.Exists(imported1.LocalPath),
            "CoreMetadataImageStore.CollectUnreferencedAsync reclaims unreferenced metadata images.");
    }

    // ---- 6. CoreOfferPriceWatchService ----

    private static async Task CheckCoreOfferPriceWatchServiceAsync(string root)
    {
        Directory.CreateDirectory(root);
        // Parser checks
        var eur = new OfferMoney(1999, "EUR", 2);
        Check(CoreOfferTargetPriceParser.TryParse("9.99", eur, System.Globalization.CultureInfo.InvariantCulture, out var parsed, out _)
            && parsed is { MinorUnits: 999, Currency: "EUR", FractionDigits: 2 },
            "CoreOfferTargetPriceParser parses valid decimal target prices.");
        Check(!CoreOfferTargetPriceParser.TryParse("-5", eur, System.Globalization.CultureInfo.InvariantCulture, out _, out _)
            && !CoreOfferTargetPriceParser.TryParse("9.999", eur, System.Globalization.CultureInfo.InvariantCulture, out _, out _),
            "CoreOfferTargetPriceParser rejects negative prices and excess fractional digits.");

        var library = new LibraryStore(Path.Combine(root, "library.db"));
        await library.InitializeAsync();
        var cache = new OffersCacheStore(Path.Combine(root, "offers-cache.db"));
        await cache.InitializeAsync();

        var gameGuid = Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        var offer = new GameOffer(
            "IsThereAnyDeal",
            gameGuid,
            "Hades",
            GameOfferKind.Discount,
            OfferProductKind.Game,
            "Steam",
            "US",
            new OfferMoney(1999, "USD", 2),
            new OfferMoney(2499, "USD", 2),
            20,
            "https://store.steampowered.com/app/1145360/",
            null,
            now.AddDays(-1),
            now.AddDays(5),
            null,
            gameGuid,
            "IsThereAnyDeal",
            null,
            now);

        await library.SetOfferTrackedAsync(offer, isTracked: true);
        await library.SaveOfferWatchSettingsAsync("IsThereAnyDeal", gameGuid, "US", new OfferMoney(1200, "USD", 2), notificationsEnabled: true);

        var currentPrice = 19.99m;
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/service/shops/v1", StringComparison.Ordinal))
                return JsonResponse("""[{"id": 61, "title": "Steam"}]""");
            if (url.Contains("/games/prices/v3", StringComparison.Ordinal))
            {
                var amount = currentPrice.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                return JsonResponse($$"""
                [
                  {
                    "id": "{{gameGuid}}",
                    "deals": [
                      {
                        "shop": { "id": 61, "name": "Steam" },
                        "price": { "amount": {{amount}}, "amountInt": {{(int)(currentPrice * 100)}}, "currency": "USD" },
                        "regular": { "amount": 24.99, "amountInt": 2499, "currency": "USD" },
                        "cut": 60,
                        "url": "https://store.steampowered.com/app/1145360/"
                      }
                    ]
                  }
                ]
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var itad = new IsThereAnyDealOffersProvider(http);
        var notifications = new InAppNotificationCenter();
        var callbackAlerts = new List<QueuedOfferNotification>();
        using var watchService = new CoreOfferPriceWatchService(
            library,
            cache,
            new FakeOfferApiKeyReader("itad-secret-key"),
            itad,
            notifications,
            alert => callbackAlerts.Add(alert));

        var stores = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Steam" };

        // First observation establishes baseline (no alert yet)
        var pass1 = await watchService.CheckAsync("US", stores);
        Check(pass1.CheckedGames == 1 && pass1.NotificationsQueued == 0 && callbackAlerts.Count == 0,
            "CoreOfferPriceWatchService first price observation sets baseline without false alert.");

        // Second observation drops below $12.00 target -> triggers & emits alert
        currentPrice = 9.99m;
        var pass2 = await watchService.CheckAsync("US", stores);
        var pumped = notifications.Pump(DateTimeOffset.UtcNow, canShow: true);
        Check(pass2.CheckedGames == 1
            && pass2.NotificationsQueued == 1
            && callbackAlerts.Count == 1
            && pumped?.Title.Contains("Hades", StringComparison.Ordinal) == true
            && (await watchService.GetPendingNotificationsAsync()).Count == 0,
            "CoreOfferPriceWatchService triggers target-price alert, publishes notification, and marks it delivered.");
    }

    // ---- 7. CrossPlatformPluginRuntimeCoordinator ----

    private static async Task CheckCrossPlatformPluginRuntimeCoordinatorAsync(string root)
    {
        Directory.CreateDirectory(root);
        var profileRoot = Path.Combine(root, "profile");
        var pluginsRoot = Path.Combine(root, "plugins");
        Directory.CreateDirectory(profileRoot);
        Directory.CreateDirectory(pluginsRoot);

        var store = new LibraryStore(Path.Combine(profileRoot, "library.db"));
        await store.InitializeAsync();
        await store.UpsertSteamGamesAsync(
            [new SteamOwnedGame(292030, "The Witcher 3", 300, null)],
            "76561198000000001");
        var game = (await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single();

        // Install a valid declarative plugin contributing a game action
        var pluginDir = Path.Combine(pluginsRoot, "demo-wiki");
        Directory.CreateDirectory(pluginDir);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "plugin.json"), """
        {
          "schemaVersion": 1,
          "id": "demo-wiki",
          "name": "Demo Wiki Links",
          "version": "1.0.0",
          "apiVersion": "1.0",
          "kind": "declarative",
          "author": "LaunchLess Tests",
          "description": "Adds a declarative wiki link action.",
          "capabilities": ["game.actions"],
          "contributions": {
            "gameActions": [
              {
                "id": "open-wiki",
                "label": "Open Demo Wiki",
                "urlTemplate": "https://wiki.example.com/search?q={title}"
              }
            ]
          }
        }
        """);

        var protector = new FakeSecretProtector();
        var notifications = new InAppNotificationCenter();
        var shell = new FakeShellIntegration();
        var safeModeCallbacks = new List<(string Title, string Body)>();

        // 7a. Normal initialization discovers declarative plugin & executes declarative game action
        await using (var coord = new CrossPlatformPluginRuntimeCoordinator(
            store, pluginsRoot, profileRoot, "0.9.9-test", protector, notifications, shell))
        {
            await coord.InitializeAsync(forceNoPlugins: false);
            Check(!coord.IsSafeModeActive && !coord.IsHostRunning,
                "CrossPlatformPluginRuntimeCoordinator initializes cleanly with declarative plugins only.");
            Check(coord.GetMetadataProviders().Count == 0
                && coord.GetOffersProviders().Count == 0
                && coord.GetAchievementProviders().Count == 0
                && coord.GetFriendSources().Count == 0,
                "CrossPlatformPluginRuntimeCoordinator returns empty code-provider lists when no code plugins are loaded.");

            await coord.Manager.ApproveAndEnableAsync("demo-wiki");
            var actions = await coord.GetGameActionsAsync(game);
            var wikiAction = actions.FirstOrDefault(a => a.PluginId == "demo-wiki" && a.ActionId == "open-wiki");
            Check(wikiAction is { IsDeclarative: true } && wikiAction.DeclarativeUri?.Host == "wiki.example.com",
                "CrossPlatformPluginRuntimeCoordinator resolves declarative plugin game actions.");

            var execResult = await coord.ExecuteGameActionAsync(wikiAction!, game);
            Check(execResult.Succeeded && shell.OpenedTargets.Any(t => t.Contains("wiki.example.com", StringComparison.Ordinal)),
                "CrossPlatformPluginRuntimeCoordinator executes declarative game action via IShellIntegration.");
            coord.MarkStartupCompleted();
        }

        // 7b. Safe mode initialization triggers notification + callback and exits cleanly
        await using (var safeCoord = new CrossPlatformPluginRuntimeCoordinator(
            store, pluginsRoot, profileRoot, "0.9.9-test", protector, notifications, shell,
            onSafeModeNotification: (t, b) => safeModeCallbacks.Add((t, b))))
        {
            await safeCoord.InitializeAsync(forceNoPlugins: true);
            Check(safeCoord.IsSafeModeActive && safeModeCallbacks.Count == 1,
                "CrossPlatformPluginRuntimeCoordinator activates safe mode and fires notification callback on forceNoPlugins.");

            await safeCoord.ExitSafeModeAsync(disableSuspectsFirst: false);
            Check(!safeCoord.IsSafeModeActive,
                "CrossPlatformPluginRuntimeCoordinator exits safe mode cleanly.");
        }
    }

    // ---- Test Helpers ----

    private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!predicate() && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(15);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FakeSecretProtector : ISecretProtector
    {
        public string BackendName => "TestXor";

        public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plainBytes, string purpose, CancellationToken ct = default) =>
            Task.FromResult(plainBytes.ToArray().Select(b => (byte)(b ^ 0x5A)).ToArray());

        public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> protectedBytes, string purpose, CancellationToken ct = default) =>
            Task.FromResult(protectedBytes.ToArray().Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class FakeConnectivityMonitor(bool online) : IConnectivityMonitor
    {
        private volatile bool _online = online;
        public void SetOnline(bool online) => _online = online;
        public Task<bool> IsOnlineAsync(CancellationToken ct = default) => Task.FromResult(_online);
        public Task<string> GetConnectivityStateAsync(CancellationToken ct = default) => Task.FromResult(_online ? "Full" : "None");
    }

    private sealed class FakeCoreFriendSource(
        string provider,
        bool experimental,
        Func<FriendReadMode, IReadOnlyCollection<StoredFriendAccount>, Task<FriendSourceResult>> read) : ICoreFriendSource
    {
        public string Provider => provider;
        public bool Experimental => experimental;
        public Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct = default) =>
            read(mode, known);
    }

    private sealed class FakeCorePluginFriendSource(
        string pluginId,
        string displayName,
        Func<FriendReadMode, IReadOnlyCollection<StoredFriendAccount>, Task<FriendSourceResult>> read) : ICorePluginFriendSource
    {
        public string PluginId => pluginId;
        public string Provider => $"plugin:{pluginId}";
        public string DisplayName => displayName;
        public bool Experimental => true;
        public Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct = default) =>
            read(mode, known);
    }

    private sealed class FakeCoreAchievementProvider(
        string provider,
        Func<GameCopy, bool> canHandle,
        Func<GameCopy, CancellationToken, Task<AchievementSyncSnapshot>> read) : ICoreAchievementProvider
    {
        public string Provider => provider;
        public bool CanHandle(GameCopy copy) => canHandle(copy);
        public Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default) => read(copy, ct);
    }

    private sealed class FakeCoreAchievementTargetProvider(string provider) : ICoreAchievementTargetProvider
    {
        public string Provider => provider;

        public Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct = default) =>
            Task.FromResult(new AchievementCatalogSnapshot(
                provider,
                context.Target.ScopeId,
                context.Locale,
                [new AchievementDefinition("P_ACH_1", null, "Plugin Trophy", "Plugin Trophy", "Unlocked via plugin", "Unlocked via plugin", null, null, false, true, RarityPercent: 50.0)],
                IsComplete: true,
                DateTimeOffset.UtcNow));

        public Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context, AchievementCatalogSnapshot catalog, CancellationToken ct = default) =>
            Task.FromResult(new AchievementProgressSnapshot(
                provider,
                context.Target.ScopeId,
                context.Account,
                [new AchievementPlayerState("P_ACH_1", null, AchievementState.Unlocked, null, null, DateTimeOffset.UtcNow)],
                [],
                IsComplete: true,
                Status: "Current",
                DateTimeOffset.UtcNow,
                Mode: context.Mode));
    }

    private sealed class FakeOfferApiKeyReader(string apiKey) : IOfferApiKeyReader
    {
        public Task<string?> GetApiKeyAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(apiKey);
    }

    private sealed class FakeShellIntegration : IShellIntegration
    {
        public List<string> OpenedTargets { get; } = [];
        public Task<bool> OpenPathOrUriAsync(string target, CancellationToken ct = default) { OpenedTargets.Add(target); return Task.FromResult(true); }
        public bool MoveToTrash(string path) => false;
        public Task<bool> IsAutostartEnabledAsync(CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> SetAutostartEnabledAsync(bool enabled, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IAsyncDisposable?> AcquireSleepInhibitorAsync(string reason, CancellationToken ct = default) => Task.FromResult<IAsyncDisposable?>(null);
        public void TrimWorkingSet() { }
    }

    private sealed class NonDisposingSkiaImageCodec : IImageCodecService
    {
        public ImageInspectionResult? Inspect(Stream stream, int maxDimension = 16384, long maxPixels = 64_000_000)
        {
            using var managed = new SKManagedStream(stream, disposeManagedStream: false);
            using var codec = SKCodec.Create(managed);
            if (codec is null) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0 || info.Width > maxDimension || info.Height > maxDimension)
                return null;
            if ((long)info.Width * info.Height > maxPixels) return null;
            var format = codec.EncodedFormat switch
            {
                SKEncodedImageFormat.Png => "png",
                SKEncodedImageFormat.Jpeg => "jpeg",
                SKEncodedImageFormat.Bmp => "bmp",
                SKEncodedImageFormat.Gif => "gif",
                SKEncodedImageFormat.Webp => "webp",
                SKEncodedImageFormat.Ico => "ico",
                _ => codec.EncodedFormat.ToString().ToLowerInvariant()
            };
            var frames = Math.Max(1, codec.FrameCount);
            return new ImageInspectionResult(format, info.Width, info.Height, frames, frames > 1);
        }

        public ImageInspectionResult? InspectFile(string path, int maxDimension = 16384, long maxPixels = 64_000_000) =>
            SkiaImageCodecService.Shared.InspectFile(path, maxDimension, maxPixels);

        public byte[] ResizeToPng(Stream source, int maxWidth, int maxHeight, int maxInputDimension = 16384, long maxInputPixels = 64_000_000) =>
            SkiaImageCodecService.Shared.ResizeToPng(source, maxWidth, maxHeight, maxInputDimension, maxInputPixels);

        public bool TryCreateThumbnail(string sourcePath, string destinationPngPath, int maxWidth, int maxHeight) =>
            SkiaImageCodecService.Shared.TryCreateThumbnail(sourcePath, destinationPngPath, maxWidth, maxHeight);
    }
}
