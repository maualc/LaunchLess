using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Epic;
using System.Net.Http;

namespace LauncherLess.Desktop.Services.Achievements;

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

    public static AchievementProviderComposition Create(LibraryStore store, SteamIntegrationService steam,
        SteamCredentialStore steamCredentials, SteamWebSessionStore steamWebSessions,
        Func<string> getSteamId, EpicApiClient epicApi, EpicSessionManager epicSessions,
        AchievementIconCache? iconCache = null)
    {
        var retroCredentials = new RetroAchievementsCredentialStore(store);
        var retroAchievements = new RetroAchievementsAchievementProvider(
            new RetroAchievementsApiClient(RetroAchievementsHttp), retroCredentials, store);
        var guildWars2 = new GuildWars2AchievementProvider(new GuildWars2ApiClient(GuildWars2Http),
            new GuildWars2CredentialStore(store), store);
        IAchievementProvider[] legacy =
        [
            new SteamAchievementProvider(steam, steamCredentials, steamWebSessions,
                new SteamCommunityAchievementClient(), getSteamId),
            new EpicAchievementProvider(epicApi, epicSessions)
        ];
        IAchievementTargetProvider[] targetProviders =
        [
            new LegacyAchievementTargetAdapter(legacy[0]),
            new LegacyAchievementTargetAdapter(legacy[1]),
            retroAchievements,
            guildWars2
        ];
        var syncService = new AchievementSyncService(store, legacy, iconCache, targetProviders);
        return new(syncService, syncService.Registry, retroAchievements, guildWars2,
            new LibraryAchievementReadService(store));
    }
}
