using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Friends;
using System.Net.Http;

namespace LaunchLess.Desktop.Services.Achievements;

public sealed record AchievementProviderComposition(
    AchievementSyncService SyncService,
    AchievementProviderRegistry Registry,
    RetroAchievementsAchievementProvider RetroAchievements,
    IAchievementReadService ReadService,
    RetroAchievementsApiClient RetroAchievementsApi,
    RetroAchievementsCredentialStore RetroAchievementsCredentials);

/// <summary>Single composition point for built-in achievement adapters.</summary>
public static class AchievementProviderCompositionRoot
{
    private static readonly HttpClient RetroAchievementsHttp = new();
    private static readonly HttpClient StoreAchievementsHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static AchievementProviderComposition Create(LibraryStore store, SteamIntegrationService steam,
        SteamCredentialStore steamCredentials, SteamWebSessionStore steamWebSessions,
        Func<string> getSteamId, EpicApiClient epicApi, EpicSessionManager epicSessions,
        AchievementIconCache? iconCache = null,
        Func<CancellationToken, Task<GogWebAccess?>>? readGogAccess = null,
        Func<CancellationToken, Task<EaWebAccess?>>? readEaAccess = null,
        Func<CancellationToken, Task<UbisoftWebSession?>>? readUbisoftSession = null,
        Func<UbisoftWebSession, CancellationToken, Task>? saveUbisoftSession = null,
        Func<CancellationToken, Task>? invalidateUbisoftSession = null,
        Func<CancellationToken, Task<XboxSession?>>? readXboxSession = null,
        Func<CancellationToken, Task>? invalidateXboxSession = null)
    {
        var retroCredentials = new RetroAchievementsCredentialStore(store);
        var retroApi = new RetroAchievementsApiClient(RetroAchievementsHttp);
        var retroAchievements = new RetroAchievementsAchievementProvider(retroApi, retroCredentials, store);
        var legacyList = new List<IAchievementProvider>
        {
            new SteamAchievementProvider(steam, steamCredentials, steamWebSessions,
                new SteamCommunityAchievementClient(), getSteamId),
            new EpicAchievementProvider(epicApi, epicSessions)
        };
        if (readGogAccess is not null)
            legacyList.Add(new GogAchievementProvider(readGogAccess, StoreAchievementsHttp));
        if (readEaAccess is not null)
            legacyList.Add(new EaAchievementProvider(readEaAccess, StoreAchievementsHttp));
        if (readUbisoftSession is not null)
            legacyList.Add(new UbisoftAchievementProvider(readUbisoftSession, StoreAchievementsHttp, saveUbisoftSession, invalidateUbisoftSession));
        if (readXboxSession is not null)
            legacyList.Add(new XboxAchievementProvider(readXboxSession, StoreAchievementsHttp, invalidateXboxSession));

        IAchievementTargetProvider[] targetProviders =
        [
            .. legacyList.Select(provider => (IAchievementTargetProvider)new LegacyAchievementTargetAdapter(provider)),
            retroAchievements
        ];
        var syncService = new AchievementSyncService(store, legacyList, iconCache, targetProviders);
        return new(syncService, syncService.Registry, retroAchievements,
            new LibraryAchievementReadService(store), retroApi, retroCredentials);
    }
}
