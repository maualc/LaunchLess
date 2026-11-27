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
    GuildWars2AchievementProvider GuildWars2,
    IAchievementReadService ReadService);

/// <summary>Single composition point for built-in achievement adapters.</summary>
public static class AchievementProviderCompositionRoot
{
    private static readonly HttpClient RetroAchievementsHttp = new();
    private static readonly HttpClient GuildWars2Http = new();
    private static readonly HttpClient StoreAchievementsHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static AchievementProviderComposition Create(LibraryStore store, SteamIntegrationService steam,
        SteamCredentialStore steamCredentials, SteamWebSessionStore steamWebSessions,
        Func<string> getSteamId, EpicApiClient epicApi, EpicSessionManager epicSessions,
        AchievementIconCache? iconCache = null,
        Func<CancellationToken, Task<GogWebAccess?>>? readGogAccess = null,
        Func<CancellationToken, Task<EaWebAccess?>>? readEaAccess = null,
        Func<CancellationToken, Task<UbisoftWebSession?>>? readUbisoftSession = null)
    {
        var retroCredentials = new RetroAchievementsCredentialStore(store);
        var retroAchievements = new RetroAchievementsAchievementProvider(
            new RetroAchievementsApiClient(RetroAchievementsHttp), retroCredentials, store);
        var guildWars2 = new GuildWars2AchievementProvider(new GuildWars2ApiClient(GuildWars2Http),
            new GuildWars2CredentialStore(store), store);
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
            legacyList.Add(new UbisoftAchievementProvider(readUbisoftSession, StoreAchievementsHttp));

        IAchievementTargetProvider[] targetProviders =
        [
            .. legacyList.Select(provider => (IAchievementTargetProvider)new LegacyAchievementTargetAdapter(provider)),
            retroAchievements,
            guildWars2
        ];
        var syncService = new AchievementSyncService(store, legacyList, iconCache, targetProviders);
        return new(syncService, syncService.Registry, retroAchievements, guildWars2,
            new LibraryAchievementReadService(store));
    }
}
